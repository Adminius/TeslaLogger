using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using MySql.Data.MySqlClient;

namespace TeslaLogger
{
    internal static class LocalFleetFieldCatalog
    {
        private const string Source = "https://raw.githubusercontent.com/teslamotors/fleet-telemetry/main/protos/vehicle_data.proto";
        private static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        internal sealed record Field(int Id, string Name, bool Selectable);

        internal static Field[] Read(bool refresh)
        {
            using var connection = new MySqlConnection(DBHelper.DBConnectionstring);
            connection.Open();
            using var schema = new MySqlCommand(@"CREATE TABLE IF NOT EXISTS telemetry_fields (
                field_id INT NOT NULL PRIMARY KEY,
                name VARCHAR(128) CHARACTER SET ascii COLLATE ascii_bin NOT NULL UNIQUE,
                selectable BOOLEAN NOT NULL
            ) ENGINE=InnoDB", connection);
            schema.ExecuteNonQuery();

            var stored = ReadFields(connection, null);
            if (!refresh && stored.Count > 0)
                return stored.Where(field => field.Selectable).ToArray();

            Field[] incoming;
            try
            {
                incoming = Parse(http.GetStringAsync(Source).GetAwaiter().GetResult());
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException)
            {
                throw new InvalidOperationException("Could not download Tesla's field catalog from GitHub. Try again.");
            }

            using var transaction = connection.BeginTransaction();
            stored = ReadFields(connection, transaction);
            if (!refresh && stored.Count > 0)
                return stored.Where(field => field.Selectable).ToArray();

            var byId = stored.ToDictionary(field => field.Id);
            var byName = stored.ToDictionary(field => field.Name, StringComparer.Ordinal);
            foreach (Field field in incoming)
            {
                if ((byId.TryGetValue(field.Id, out Field existingId) && existingId.Name != field.Name) ||
                    (byName.TryGetValue(field.Name, out Field existingName) && existingName.Id != field.Id))
                    throw new InvalidOperationException($"Tesla field catalog conflict for {field.Name} ({field.Id}). The previous catalog was kept.");
            }

            using var disable = new MySqlCommand("UPDATE telemetry_fields SET selectable=0 WHERE selectable=1", connection, transaction);
            disable.ExecuteNonQuery();
            using var write = new MySqlCommand(@"INSERT INTO telemetry_fields (field_id,name,selectable)
                VALUES (@id,@name,@selectable) ON DUPLICATE KEY UPDATE selectable=VALUES(selectable)", connection, transaction);
            write.Parameters.Add("@id", MySqlDbType.Int32);
            write.Parameters.Add("@name", MySqlDbType.VarChar);
            write.Parameters.Add("@selectable", MySqlDbType.Byte);
            foreach (Field field in incoming)
            {
                write.Parameters["@id"].Value = field.Id;
                write.Parameters["@name"].Value = field.Name;
                write.Parameters["@selectable"].Value = field.Selectable ? 1 : 0;
                write.ExecuteNonQuery();
            }
            transaction.Commit();
            return incoming.Where(field => field.Selectable).ToArray();
        }

        private static List<Field> ReadFields(MySqlConnection connection, MySqlTransaction transaction)
        {
            using var query = new MySqlCommand("SELECT field_id,name,selectable FROM telemetry_fields ORDER BY field_id" +
                (transaction == null ? "" : " FOR UPDATE"), connection, transaction);
            using var reader = query.ExecuteReader();
            var fields = new List<Field>();
            while (reader.Read())
                fields.Add(new Field(reader.GetInt32(0), reader.GetString(1), reader.GetBoolean(2)));
            return fields;
        }

        internal static Field[] Parse(string proto)
        {
            string clean = Regex.Replace(proto, @"/\*[\s\S]*?\*/|//[^\r\n]*", "");
            var block = Regex.Match(clean, @"(?m)^\s*enum\s+Field\s*\{([^}]*)\}");
            if (!block.Success)
                throw new InvalidOperationException("Tesla's proto does not contain enum Field.");
            var fields = new List<Field>();
            var ids = new HashSet<int>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (string entry in block.Groups[1].Value.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(entry)) continue;
                if (Regex.IsMatch(entry, @"^\s*(reserved\b|option\b)")) continue;
                var match = Regex.Match(entry, @"^\s*([A-Za-z_][A-Za-z0-9_]{0,127})\s*=\s*(\d+)\s*(?:\[[^\]]*\])?\s*$");
                if (!match.Success || !int.TryParse(match.Groups[2].Value, out int id))
                    throw new InvalidOperationException("Tesla's enum Field contains an unsupported definition.");
                string name = match.Groups[1].Value;
                if (!ids.Add(id) || !names.Add(name))
                    throw new InvalidOperationException("Tesla's enum Field contains duplicate IDs or names.");
                bool selectable = id != 0 && name != "Unknown" &&
                    !name.StartsWith("Experimental", StringComparison.Ordinal) &&
                    !name.StartsWith("Deprecated", StringComparison.Ordinal);
                fields.Add(new Field(id, name, selectable));
            }
            if (!fields.Any(field => field.Selectable))
                throw new InvalidOperationException("Tesla's enum Field contains no selectable fields.");
            return fields.ToArray();
        }
    }
}

