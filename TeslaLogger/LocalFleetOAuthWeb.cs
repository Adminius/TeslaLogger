using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using MySql.Data.MySqlClient;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TeslaLogger
{
    internal static class LocalFleetOAuthWeb
    {
        private static readonly object gate = new object();
        private static LocalFleetOAuth service;
        private static readonly HttpClient http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(30) };
        private static LocalFleetOAuth Service
        {
            get
            {
                lock (gate) return service ??= new LocalFleetOAuth(LocalFleetOAuth.Settings.FromEnvironment(), http);
            }
        }
        internal static bool Handles(string path) => path.StartsWith("/localfleet/", StringComparison.Ordinal) || path == "/tesla/auth/callback";
        internal static void Handle(HttpListenerRequest request, HttpListenerResponse response)
        {
            response.Headers["Cache-Control"] = "no-store";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers["X-Content-Type-Options"] = "nosniff";
            object result;
            try
            {
                if (request.Url.AbsolutePath == "/localfleet/mode" && request.HttpMethod == "GET")
                {
                    // No OAuth configuration or service initialization needed for visibility.
                    Json(response, Mode());
                    return;
                }
                if (!TelemetrySettings.UseLocalFleetOAuth)
                {
                    response.StatusCode = 404;
                    Json(response, new { error = "Local Telemetry requires ZMQ." });
                    return;
                }
                string path = request.Url.AbsolutePath;
                if (path == "/tesla/auth/callback")
                {
                    if (request.HttpMethod != "GET") { response.StatusCode = 405; Json(response, new { error = "GET required." }); return; }
                    string target = Service.Complete(request.QueryString["state"], request.QueryString["code"], request.QueryString["error"]).GetAwaiter().GetResult();
                    response.Redirect(target);
                    response.Close();
                    return;
                }
                if (request.HttpMethod != "POST") { response.StatusCode = 405; Json(response, new { error = "POST required." }); return; }
                if (request.ContentLength64 < 0 || request.ContentLength64 > (path == "/localfleet/telemetry" ? 65536 : 4096))
                { response.StatusCode = 413; Json(response, new { error = "Invalid request size." }); return; }
                using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
                var body = JObject.Parse(reader.ReadToEnd());
                int id = (int?)body["id"] ?? -1;
                switch (path)
                {
                    case "/localfleet/telemetry":
                        if (!LocalFleetTelemetryConfig.Authorized(request.Headers["X-Fleet-Telemetry-Admin"]))
                        {
                            response.StatusCode = 403;
                            result = new { error = "Telemetry Config requires the private admin key." };
                        }
                        else
                            result = LocalFleetTelemetryConfig.Execute(id, (string)body["action"], body["fields"] as JObject);
                        break;
                    case "/localfleet/config":
                        LocalFleetOAuth.Settings.FromEnvironment().Validate();
                        result = new { enabled = true };
                        break;
                    case "/localfleet/start": result = Service.Start(id); break;
                    case "/localfleet/status": result = Service.Status((string)body["handle"], id); break;
                    case "/localfleet/save":
                        int savedId = Service.Save((string)body["handle"], id, (string)body["vin"],
                            (bool?)body["freesuc"] ?? false, Persist);
                        // Persistence has completed: a restart failure must not turn a
                        // consumed login into a misleading failed-save response.
                        bool restarted = true;
                        try
                        {
                            var car = Car.GetCarByID(savedId);
                            if (car != null) car.Restart("Local Fleet credentials changed", 0);
                            else
                            {
                                var rows = DBHelper.GetCarDT(savedId);
                                if (rows?.Rows.Count > 0) Program.StartCarThread(rows.Rows[0]);
                            }
                        }
                        catch (Exception) { restarted = false; Logfile.Log("Local Fleet credentials saved; restart TeslaLogger to activate them."); }
                        result = new { id = savedId, restarted };
                        break;
                    default: response.StatusCode = 404; result = new { error = "Not found." }; break;
                }
                Json(response, result);
            }
            catch (InvalidOperationException ex)
            {
                response.StatusCode = 400;
                Json(response, new { error = ex.Message });
            }
            catch (Exception)
            {
                response.StatusCode = 400;
                Json(response, new { error = "Local Telemetry request failed. Check configuration or start login again." });
            }
        }
        internal static object Mode() => new { enabled = TelemetrySettings.UseLocalFleetOAuth };
        private static void Json(HttpListenerResponse response, object value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value));
            response.ContentType = "application/json; charset=utf-8";
            response.ContentLength64 = bytes.Length;
            response.OutputStream.Write(bytes, 0, bytes.Length);
            response.Close();
        }
        // A single transaction writes both tokens. Do not use SQLTracer here:
        // tracing parameter values could disclose credentials.
        internal static int Persist(int id, LocalFleetOAuth.Vehicle vehicle, LocalFleetOAuth.Tokens tokens, bool freesuc)
            => PersistTo(DBHelper.DBConnectionstring, id, vehicle, tokens, freesuc);
        internal static int PersistTo(string connectionString, int id, LocalFleetOAuth.Vehicle vehicle, LocalFleetOAuth.Tokens tokens, bool freesuc, Func<string, string> encrypt = null)
        {
            encrypt ??= Encrypt;
            using var connection = new MySqlConnection(connectionString);
            connection.Open();
            using var transaction = connection.BeginTransaction(System.Data.IsolationLevel.Serializable);
            using (var check = new MySqlCommand("SELECT id, vin FROM cars WHERE id=@id OR vin=@vin FOR UPDATE", connection, transaction))
            {
                check.Parameters.AddWithValue("@id", id);
                check.Parameters.AddWithValue("@vin", vehicle.Vin);
                using var rows = check.ExecuteReader();
                bool found = false;
                while (rows.Read())
                {
                    if (id == -1) throw new InvalidOperationException("Vehicle already exists. Open its Local Telemetry link to renew authorization.");
                    if (rows.GetInt32(0) == id && rows.GetString(1) == vehicle.Vin) found = true;
                    else throw new InvalidOperationException("Selected vehicle does not match the existing vehicle.");
                }
                if (id != -1 && !found) throw new InvalidOperationException("Selected vehicle does not match the existing vehicle.");
            }
            bool create = id == -1;
            if (create)
            {
                using var next = new MySqlCommand("SELECT GREATEST(COALESCE((SELECT MAX(id) FROM cars),0), COALESCE((SELECT MAX(carid) FROM pos),0)) + 1", connection, transaction);
                id = Convert.ToInt32(next.ExecuteScalar());
            }
            string sql = create
                ? "INSERT INTO cars (id, vin, display_name, tesla_name, tesla_password, freesuc, tesla_token, refresh_token, tesla_token_expire, fleetAPI) VALUES (@id,@vin,@name,'','',@free,@access,@refresh,@expiry,1)"
                : "UPDATE cars SET tesla_token=@access, refresh_token=@refresh, tesla_token_expire=@expiry, freesuc=@free, fleetAPI=1 WHERE id=@id AND vin=@vin";
            using var command = new MySqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@vin", vehicle.Vin);
            command.Parameters.AddWithValue("@name", (vehicle.Name.Length > 45 ? vehicle.Name.Substring(0, 45) : vehicle.Name));
            command.Parameters.AddWithValue("@free", freesuc ? 1 : 0);
            command.Parameters.AddWithValue("@access", encrypt(tokens.Access));
            command.Parameters.AddWithValue("@refresh", encrypt(tokens.Refresh));
            command.Parameters.AddWithValue("@expiry", tokens.RefreshAt);
            command.ExecuteNonQuery();
            transaction.Commit();
            return id;
        }
        internal static string Encrypt(string token)
        {
            string passphrase = StringCipher.GetPassPhrase();
            if (string.IsNullOrWhiteSpace(passphrase)) throw new InvalidOperationException("TeslaLogger encryption key is unavailable.");
            return "encrypted:" + StringCipher.Encrypt(token, passphrase);
        }
        internal static void PersistRefresh(int id, string previousRefresh, LocalFleetOAuth.Tokens tokens)
            => PersistRefreshTo(DBHelper.DBConnectionstring, id, previousRefresh, tokens);
        internal static void PersistRefreshTo(string connectionString, int id, string previousRefresh, LocalFleetOAuth.Tokens tokens, Func<string, string> encrypt = null, Func<string, string> decrypt = null)
        {
            encrypt ??= Encrypt;
            decrypt ??= StringCipher.Decrypt;
            using var connection = new MySqlConnection(connectionString);
            connection.Open();
            using var transaction = connection.BeginTransaction();
            using (var check = new MySqlCommand("SELECT refresh_token FROM cars WHERE id=@id FOR UPDATE", connection, transaction))
            {
                check.Parameters.AddWithValue("@id", id);
                string current = decrypt(Convert.ToString(check.ExecuteScalar()));
                if (current != previousRefresh) throw new InvalidOperationException("Credentials changed during refresh.");
            }
            using var command = new MySqlCommand("UPDATE cars SET tesla_token=@access, refresh_token=@refresh, tesla_token_expire=@expiry WHERE id=@id", connection, transaction);
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@access", encrypt(tokens.Access));
            command.Parameters.AddWithValue("@refresh", encrypt(tokens.Refresh));
            command.Parameters.AddWithValue("@expiry", tokens.RefreshAt);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
    }
}
