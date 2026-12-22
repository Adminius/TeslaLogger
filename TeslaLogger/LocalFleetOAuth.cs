using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace TeslaLogger
{
    // Tokens never leave this process. The admin PHP session holds a separate
    // capability; the public callback state cannot be used to read/save tokens.
    internal sealed class LocalFleetOAuth
    {
        internal const string TokenEndpoint = "https://fleet-auth.prd.vn.cloud.tesla.com/oauth2/v3/token";
        internal const string Scopes = "openid offline_access user_data vehicle_device_data vehicle_location vehicle_cmds vehicle_charging_cmds";
        internal sealed class Settings
        {
            internal string ClientId, ClientSecret, Audience, RedirectUri, AdminUrl;
            internal void Validate()
            {
                if (string.IsNullOrWhiteSpace(ClientId) || string.IsNullOrWhiteSpace(ClientSecret))
                    throw new InvalidOperationException("Configure TelemetryClientID and FleetOAuthClientSecret.");
                if (Audience != "https://fleet-api.prd.eu.vn.cloud.tesla.com" &&
                    Audience != "https://fleet-api.prd.na.vn.cloud.tesla.com")
                    throw new InvalidOperationException("FleetOAuthAudience must be the EU or NA Tesla Fleet API base URL.");
                if (!Uri.TryCreate(RedirectUri, UriKind.Absolute, out var callback) || callback.Scheme != "https" ||
                    callback.AbsolutePath != "/tesla/auth/callback" || callback.Query.Length != 0 ||
                    callback.Fragment.Length != 0 || callback.UserInfo.Length != 0)
                    throw new InvalidOperationException("FleetOAuthRedirectUri requires HTTPS and /tesla/auth/callback.");
                if (!Uri.TryCreate(AdminUrl, UriKind.Absolute, out var admin) ||
                    (admin.Scheme != "https" && admin.Scheme != "http") ||
                    admin.AbsolutePath != "/admin/password_local.php" || admin.Query.Length != 0 ||
                    admin.Fragment.Length != 0 || admin.UserInfo.Length != 0)
                    throw new InvalidOperationException("FleetOAuthAdminUrl must point to /admin/password_local.php without query parameters.");
            }
            internal static Settings FromEnvironment() => new Settings
            {
                ClientId = TelemetrySettings.TelemetryClientID,
                ClientSecret = Environment.GetEnvironmentVariable("FleetOAuthClientSecret"),
                Audience = Environment.GetEnvironmentVariable("FleetOAuthAudience") ?? "https://fleet-api.prd.eu.vn.cloud.tesla.com",
                RedirectUri = Environment.GetEnvironmentVariable("FleetOAuthRedirectUri"),
                AdminUrl = Environment.GetEnvironmentVariable("FleetOAuthAdminUrl")
            };
        }

        internal sealed class Vehicle
        {
            public string Vin { get; set; }
            public string Name { get; set; }
        }
        internal sealed class Tokens
        {
            internal string Access, Refresh;
            internal DateTime RefreshAt;
        }
        private sealed class Flow
        {
            internal string State, Handle, Error;
            internal int CarId;
            internal DateTime Deadline;
            internal bool CallbackUsed;
            internal Tokens Tokens;
            internal Vehicle[] Vehicles;
        }
        private readonly object gate = new object();
        private readonly Dictionary<string, Flow> flows = new Dictionary<string, Flow>();
        private readonly HttpClient http;
        private readonly Settings settings;
        private readonly Func<DateTime> now;
        internal LocalFleetOAuth(Settings settings, HttpClient http, Func<DateTime> now = null)
        {
            settings.Validate();
            this.settings = settings;
            this.http = http;
            this.now = now ?? (() => DateTime.UtcNow);
        }
        private static string RandomKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        internal static async Task<Tokens> Refresh(HttpClient http, string clientId, string refresh, DateTime now)
        {
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token", ["client_id"] = clientId, ["refresh_token"] = refresh
            });
            using var response = await http.PostAsync(TokenEndpoint, form).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException("Tesla token refresh failed. Sign in again if authorization expired.");
            try
            {
                var json = JObject.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                string access = (string)json["access_token"], nextRefresh = (string)json["refresh_token"];
                int lifetime = (int?)json["expires_in"] ?? 0;
                if (string.IsNullOrWhiteSpace(access) || string.IsNullOrWhiteSpace(nextRefresh) || lifetime < 60)
                    throw new InvalidOperationException();
                return new Tokens { Access = access, Refresh = nextRefresh,
                    RefreshAt = now.AddSeconds(lifetime - Math.Min(1200, lifetime / 2)) };
            }
            catch (Exception) { throw new InvalidOperationException("Tesla returned an invalid token response."); }
        }
        private void Prune()
        {
            foreach (string key in flows.Where(x => x.Value.Deadline <= now()).Select(x => x.Key).ToArray())
                flows.Remove(key);
        }
        internal object Start(int carId)
        {
            if (carId != -1 && carId <= 0) throw new InvalidOperationException("Invalid vehicle ID.");
            lock (gate)
            {
                Prune();
                if (flows.Count >= 100) throw new InvalidOperationException("Too many pending logins. Try again later.");
                var flow = new Flow { Handle = RandomKey(), State = RandomKey(), CarId = carId, Deadline = now().AddMinutes(15) };
                flows.Add(flow.Handle, flow);
                string url = "https://auth.tesla.com/oauth2/v3/authorize?response_type=code&client_id=" + Uri.EscapeDataString(settings.ClientId) +
                    "&redirect_uri=" + Uri.EscapeDataString(settings.RedirectUri) + "&scope=" + Uri.EscapeDataString(Scopes) +
                    "&state=" + flow.State + "&prompt=login";
                return new { handle = flow.Handle, url };
            }
        }
        internal async Task<string> Complete(string state, string code, string error)
        {
            Flow flow;
            lock (gate)
            {
                Prune();
                flow = flows.Values.SingleOrDefault(x => x.State == state && !x.CallbackUsed);
                if (flow == null) throw new InvalidOperationException("Login expired or callback already used. Start again.");
                flow.CallbackUsed = true;
            }
            if (!string.IsNullOrEmpty(error) || string.IsNullOrWhiteSpace(code))
            {
                lock (gate) flow.Error = error == "access_denied"
                    ? "Tesla sign-in was cancelled. No credentials were saved. Please try again."
                    : "Tesla did not complete sign-in. No credentials were saved. Please try again.";
                return settings.AdminUrl + "?id=" + flow.CarId;
            }
            try
            {
                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code", ["client_id"] = settings.ClientId,
                    ["client_secret"] = settings.ClientSecret, ["code"] = code,
                    ["audience"] = settings.Audience, ["redirect_uri"] = settings.RedirectUri
                });
                using var response = await http.PostAsync(TokenEndpoint, form).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException();
                var json = JObject.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                string access = (string)json["access_token"], refresh = (string)json["refresh_token"];
                int lifetime = (int?)json["expires_in"] ?? 0;
                if (string.IsNullOrWhiteSpace(access) || string.IsNullOrWhiteSpace(refresh) || lifetime < 60)
                    throw new InvalidOperationException();
                using var request = new HttpRequestMessage(HttpMethod.Get, settings.Audience + "/api/1/vehicles");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
                using var vehiclesResponse = await http.SendAsync(request).ConfigureAwait(false);
                if (!vehiclesResponse.IsSuccessStatusCode) throw new InvalidOperationException();
                var array = JObject.Parse(await vehiclesResponse.Content.ReadAsStringAsync().ConfigureAwait(false))["response"] as JArray;
                if (array == null) throw new InvalidOperationException();
                var vehicles = array.Where(v => ((string)v["vin"])?.Length == 17)
                    .Select(v => new Vehicle { Vin = (string)v["vin"], Name = (string)v["display_name"] ?? "" }).ToArray();
                lock (gate)
                {
                    flow.Tokens = new Tokens { Access = access, Refresh = refresh,
                        RefreshAt = now().AddSeconds(lifetime - Math.Min(1200, lifetime / 2)) };
                    flow.Vehicles = vehicles;
                    // A short-lived access token also bounds the selection window.
                    flow.Deadline = new[] { flow.Deadline, now().AddSeconds(lifetime - 30) }.Min();
                }
            }
            catch (Exception)
            {
                // Neither Tesla response bodies nor exception URLs may reach logs/browser.
                lock (gate) flow.Error = "Tesla login or vehicle lookup failed. Check app permissions and start again.";
            }
            return settings.AdminUrl + "?id=" + flow.CarId;
        }
        private Flow Get(string handle, int carId)
        {
            Prune();
            if (handle == null || !flows.TryGetValue(handle, out var flow) || flow.CarId != carId)
                throw new InvalidOperationException("Login expired. Start again.");
            if (flow.Error != null) throw new InvalidOperationException(flow.Error);
            return flow;
        }
        internal object Status(string handle, int carId)
        {
            lock (gate)
            {
                var flow = Get(handle, carId);
                return new { ready = flow.Tokens != null, vehicles = flow.Vehicles ?? Array.Empty<Vehicle>(),
                    keyUrl = "https://www.tesla.com/_ak/" + new Uri(settings.RedirectUri).Host };
            }
        }
        internal int Save(string handle, int carId, string vin, bool freeSupercharging, Func<int, Vehicle, Tokens, bool, int> persist)
        {
            lock (gate)
            {
                var flow = Get(handle, carId);
                var vehicle = flow.Vehicles?.SingleOrDefault(v => v.Vin == vin);
                if (flow.Tokens == null || vehicle == null)
                    throw new InvalidOperationException("Select a vehicle from the authorized account.");
                int savedId = persist(carId, vehicle, flow.Tokens, freeSupercharging);
                flows.Remove(handle); // One selection per login; never share a refresh chain between cars.
                return savedId;
            }
        }
    }
}
