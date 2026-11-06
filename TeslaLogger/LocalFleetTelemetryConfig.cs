using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using MySql.Data.MySqlClient;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TeslaLogger
{
    internal static class LocalFleetTelemetryConfig
    {
        private static readonly object gate = new object();
        private static readonly HttpClient http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(20) };
        private static readonly Lazy<JObject> recommended = new Lazy<JObject>(() => JObject.Parse(Resource("TelemetryRecommended.json")));

        private static string Resource(string name)
        {
            using var stream = typeof(LocalFleetTelemetryConfig).Assembly.GetManifestResourceStream("TeslaLogger." + name);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        internal static bool Authorized(string provided)
        {
            string expected = Environment.GetEnvironmentVariable("FleetTelemetryAdminKey");
            return !string.IsNullOrWhiteSpace(expected) && provided != null &&
                CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(provided));
        }

        internal static object Execute(int id, string action, JObject fields)
        {
            lock (gate)
            {
                var car = ReadCar(id);
                string key = $"LocalFleetTelemetryConfig:{id}";
                int read = KVS.Get(key, out string json);
                if (read != KVS.SUCCESS && read != KVS.NOT_FOUND)
                    throw new InvalidOperationException("Could not read saved telemetry settings.");

                var state = read == KVS.SUCCESS ? JObject.Parse(json) : new JObject();
                if ((string)state["vin"] != car.Vin)
                    state = new JObject { ["version"] = 1, ["vin"] = car.Vin };

                string hostname = Environment.GetEnvironmentVariable("FleetTelemetryHostname");
                string caPath = Environment.GetEnvironmentVariable("FleetTelemetryCaFile");
                bool configured = Uri.CheckHostName(hostname ?? "") == UriHostNameType.Dns &&
                    int.TryParse(Environment.GetEnvironmentVariable("FleetTelemetryPort"), out int port) && port > 0 && port <= 65535 &&
                    !string.IsNullOrWhiteSpace(caPath) && File.Exists(caPath);
                string pairingUrl = Uri.TryCreate(Environment.GetEnvironmentVariable("FleetOAuthRedirectUri"), UriKind.Absolute, out Uri redirect)
                    ? "https://tesla.com/_ak/" + redirect.IdnHost : null;

                var catalog = LocalFleetFieldCatalog.Read(action == "refresh_catalog");
                var allowed = new HashSet<string>(catalog.Select(field => field.Name), StringComparer.Ordinal);
                var profile = new JObject(recommended.Value.Properties().Where(field => allowed.Contains(field.Name)));
                JObject draft = (JObject)state["draft"] ?? (JObject)profile.DeepClone();
                string status = null;
                JObject preview = null;
                switch (action)
                {
                    case "refresh_catalog":
                        status = "Field catalog updated.";
                        break;
                    case "load":
                        break;
                    case "status":
                        var remote = Request(HttpMethod.Get, car.Token, "/api/1/vehicles/" + car.Vin + "/fleet_telemetry_config", null, true);
                        status = (remote?["config"] is JObject ? (bool?)remote["synced"] : null) switch
                        {
                            true => "Applied by vehicle.",
                            false => "Accepted by Tesla; waiting for vehicle.",
                            _ => "No telemetry configuration reported by Tesla."
                        };
                        break;
                    case "save":
                        draft = Validate(fields, allowed);
                        state["draft"] = draft;
                        Save(key, state);
                        status = "Draft saved.";
                        break;
                    case "preview":
                    case "send":
                        draft = Validate(fields, allowed);
                        if (!configured)
                            throw new InvalidOperationException("Configure the public telemetry hostname, port and CA file on TeslaLogger.");
                        string ca = File.ReadAllText(caPath);
                        if (!ca.Contains("-----BEGIN CERTIFICATE-----") || ca.Contains("PRIVATE KEY"))
                            throw new InvalidOperationException("The telemetry CA file must contain public PEM certificates.");
                        preview = new JObject
                        {
                            ["vins"] = new JArray(car.Vin),
                            ["config"] = new JObject
                            {
                                ["hostname"] = hostname,
                                ["port"] = int.Parse(Environment.GetEnvironmentVariable("FleetTelemetryPort"), CultureInfo.InvariantCulture),
                                ["ca"] = ca,
                                ["fields"] = draft.DeepClone()
                            }
                        };
                        if (action == "preview") break;
                        state["draft"] = draft;
                        Save(key, state);
                        JObject result = Request(HttpMethod.Post, car.Token, "/api/1/vehicles/fleet_telemetry_config", preview);
                        if (result["skipped_vehicles"] is JObject skipped && skipped.HasValues)
                        {
                            foreach (string reason in new[] { "missing_key", "unsupported_firmware", "unsupported_hardware", "max_configs" })
                                if (skipped[reason]?.HasValues == true)
                                    throw new InvalidOperationException(reason == "missing_key"
                                        ? "Tesla rejected the configuration. Pair the virtual key and try again."
                                        : "Tesla rejected the configuration: " + reason + ".");
                            throw new InvalidOperationException("Tesla skipped this vehicle.");
                        }
                        if ((int?)result["updated_vehicles"] != 1)
                            throw new InvalidOperationException("Tesla did not confirm the configuration update. Check status before retrying.");
                        state["lastAccepted"] = new JObject
                        {
                            ["atUtc"] = DateTime.UtcNow,
                            ["hostname"] = hostname,
                            ["port"] = preview["config"]["port"].DeepClone(),
                            ["fields"] = draft.DeepClone()
                        };
                        try { Save(key, state); }
                        catch (InvalidOperationException)
                        {
                            throw new InvalidOperationException("Tesla accepted the configuration, but its local record could not be saved. Check status before retrying.");
                        }
                        status = "Accepted by Tesla; waiting for vehicle.";
                        preview = null;
                        break;
                    default:
                        throw new InvalidOperationException("Unknown telemetry configuration action.");
                }
                return new { vin = car.Vin, hostname, configured, pairingUrl, catalog = catalog.Select(field => new { id = field.Id, name = field.Name }),
                    recommended = profile, missingRecommended = recommended.Value.Properties().Select(field => field.Name).Where(name => !allowed.Contains(name)), unavailableDraft = draft.Properties().Select(field => field.Name).Where(name => !allowed.Contains(name)), draft, lastAccepted = state["lastAccepted"], status, preview };
            }
        }

        private static void Save(string key, JObject state)
        {
            if (KVS.InsertOrUpdate(key, state.ToString(Formatting.None)) != KVS.SUCCESS &&
                (KVS.Get(key, out string current) != KVS.SUCCESS || !JToken.DeepEquals(JObject.Parse(current), state)))
                throw new InvalidOperationException("Could not save telemetry settings.");
        }

        private static (string Vin, string Token) ReadCar(int id)
        {
            using var connection = new MySqlConnection(DBHelper.DBConnectionstring);
            connection.Open();
            using var query = new MySqlCommand("SELECT vin, tesla_token FROM cars WHERE id=@id AND fleetAPI=1", connection);
            query.Parameters.AddWithValue("@id", id);
            using var reader = query.ExecuteReader();
            if (id <= 0 || !reader.Read() || reader.IsDBNull(0) || reader.IsDBNull(1))
                throw new InvalidOperationException("Save the vehicle using Local Telemetry first.");
            string vin = reader.GetString(0);
            if (!System.Text.RegularExpressions.Regex.IsMatch(vin, @"\A[A-HJ-NPR-Z0-9]{17}\z"))
                throw new InvalidOperationException("The saved vehicle VIN is invalid.");
            return (vin, reader.GetString(1));
        }

        private static JObject Request(HttpMethod method, string encryptedToken, string path, JObject payload, bool allowMissing = false)
        {
            string token = StringCipher.Decrypt(encryptedToken);
            if (string.IsNullOrEmpty(token))
                throw new InvalidOperationException("Sign in with Tesla using Local Telemetry first.");
            using var request = new HttpRequestMessage(method, TelemetrySettings.TeslaHttpProxyURL.TrimEnd('/') + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (payload != null)
                request.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
            using var response = http.SendAsync(request).GetAwaiter().GetResult();
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    throw new InvalidOperationException("Tesla authorization expired or was rejected. Check Local Telemetry sign-in.");
                if (response.StatusCode == HttpStatusCode.Forbidden)
                    throw new InvalidOperationException("Tesla denied access. Check vehicle permissions and location authorization.");
                throw new InvalidOperationException($"Tesla rejected the request (HTTP {(int)response.StatusCode}).");
            }
            string raw = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            return JObject.Parse(raw)["response"] as JObject ??
                throw new InvalidOperationException("Unexpected response from Tesla. Check status before retrying.");
        }

        private static JObject Validate(JObject fields, HashSet<string> allowed)
        {
            if (fields == null || !fields.HasValues)
                throw new InvalidOperationException("Enable at least one telemetry field.");
            foreach (JProperty field in fields.Properties())
            {
                if (!allowed.Contains(field.Name) || !(field.Value is JObject options))
                    throw new InvalidOperationException("Unknown telemetry field.");
                if (!ValidSeconds(options["interval_seconds"]))
                    throw new InvalidOperationException(field.Name + ": enter a positive whole interval in seconds.");
                foreach (JProperty option in options.Properties())
                {
                    if (option.Name == "interval_seconds") continue;
                    if (option.Name == "resend_interval_seconds" && ValidSeconds(option.Value)) continue;
                    if (option.Name == "minimum_delta" &&
                        (option.Value.Type == JTokenType.Integer || option.Value.Type == JTokenType.Float) &&
                        double.IsFinite((double)option.Value) && (double)option.Value > 0) continue;
                    throw new InvalidOperationException(field.Name + ": invalid field option.");
                }
            }
            return fields;
        }

        private static bool ValidSeconds(JToken value) => value?.Type == JTokenType.Integer &&
            long.TryParse(value.ToString(), out long seconds) && seconds > 0 && seconds <= int.MaxValue;
    }
}
