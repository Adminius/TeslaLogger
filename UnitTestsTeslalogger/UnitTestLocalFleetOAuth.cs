using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TeslaLogger;

namespace UnitTestsTeslalogger
{
    [TestClass]
    public class UnitTestLocalFleetOAuth
    {
        private const string VinA = "TEST0000000000001", VinB = "TEST0000000000002";
        private sealed class FakeTesla : HttpMessageHandler
        {
            internal readonly List<string> Calls = new List<string>();
            internal bool FailToken, FailVehicles, InvalidTokens;
            internal string CodeForm, Authorization;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Calls.Add(request.RequestUri.ToString());
                if (request.Method == HttpMethod.Post)
                {
                    CodeForm = await request.Content.ReadAsStringAsync();
                    return new HttpResponseMessage(FailToken ? HttpStatusCode.BadRequest : HttpStatusCode.OK)
                    { Content = new StringContent(InvalidTokens ? "{}" : "{\"access_token\":\"test-access\",\"refresh_token\":\"test-refresh\",\"expires_in\":3600}") };
                }
                Authorization = request.Headers.Authorization?.ToString();
                return new HttpResponseMessage(FailVehicles ? HttpStatusCode.Unauthorized : HttpStatusCode.OK)
                { Content = new StringContent("{\"response\":[{\"vin\":\"" + VinA + "\",\"display_name\":\"One\"},{\"vin\":\"" + VinB + "\",\"display_name\":\"Two\"},{\"resource_type\":\"solar\"}]}") };
            }
        }
        private static LocalFleetOAuth.Settings Configuration() => new LocalFleetOAuth.Settings
        {
            ClientId = "test-client", ClientSecret = "test-secret", Audience = "https://fleet-api.prd.eu.vn.cloud.tesla.com",
            RedirectUri = "https://fleet.example.com/tesla/auth/callback", AdminUrl = "http://logger.example.com:8888/admin/password_local.php"
        };
        private static JObject Start(LocalFleetOAuth service, int id = -1) => JObject.FromObject(service.Start(id));
        private static string State(JObject start) => System.Web.HttpUtility.ParseQueryString(new Uri((string)start["url"]).Query)["state"];
        private static int Persist(int id, LocalFleetOAuth.Vehicle vehicle, LocalFleetOAuth.Tokens tokens, bool free) => 42;

        [TestMethod]
        public async Task LoginListsAllVehiclesWithoutDisclosingTokensAndSavesSelectedVin()
        {
            var fake = new FakeTesla();
            var service = new LocalFleetOAuth(Configuration(), new HttpClient(fake));
            var start = Start(service);
            Assert.AreNotEqual((string)start["handle"], State(start));
            string target = await service.Complete(State(start), "test-code", null);
            Assert.AreEqual("http://logger.example.com:8888/admin/password_local.php?id=-1", target);
            var status = JObject.FromObject(service.Status((string)start["handle"], -1));
            Assert.IsTrue((bool)status["ready"]);
            Assert.AreEqual(2, ((JArray)status["vehicles"]).Count);
            Assert.IsFalse(status.ToString().Contains("test-access"));
            Assert.IsFalse(status.ToString().Contains("test-refresh"));
            Assert.AreEqual(LocalFleetOAuth.TokenEndpoint, fake.Calls[0]);
            Assert.AreEqual("https://fleet-api.prd.eu.vn.cloud.tesla.com/api/1/vehicles", fake.Calls[1]);
            Assert.AreEqual("Bearer test-access", fake.Authorization);
            StringAssert.Contains(fake.CodeForm, "grant_type=authorization_code");
            StringAssert.Contains(fake.CodeForm, "client_secret=test-secret");
            Assert.AreEqual(42, service.Save((string)start["handle"], -1, VinB, true, (id, car, tokens, free) =>
            {
                Assert.AreEqual(VinB, car.Vin);
                Assert.AreEqual("test-access", tokens.Access);
                Assert.AreEqual("test-refresh", tokens.Refresh);
                Assert.IsTrue(free);
                return 42;
            }));
            Assert.ThrowsException<InvalidOperationException>(() => service.Status((string)start["handle"], -1));
        }
        [TestMethod]
        public async Task CallbackStateCannotReadOrSaveAndCallbackCannotBeReplayed()
        {
            var fake = new FakeTesla();
            var service = new LocalFleetOAuth(Configuration(), new HttpClient(fake));
            var start = Start(service, 7);
            await service.Complete(State(start), "code", null);
            Assert.ThrowsException<InvalidOperationException>(() => service.Status(State(start), 7));
            Assert.ThrowsException<InvalidOperationException>(() => service.Save(State(start), 7, VinA, false, Persist));
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => service.Complete(State(start), "code", null));
            Assert.AreEqual(2, fake.Calls.Count);
        }
        [TestMethod]
        public async Task WrongIdAndUnauthorizedVinCannotReachPersistence()
        {
            var service = new LocalFleetOAuth(Configuration(), new HttpClient(new FakeTesla()));
            var start = Start(service, 7);
            await service.Complete(State(start), "code", null);
            Assert.ThrowsException<InvalidOperationException>(() => service.Status((string)start["handle"], 8));
            Assert.ThrowsException<InvalidOperationException>(() => service.Save((string)start["handle"], 8, VinA, false, Persist));
            Assert.ThrowsException<InvalidOperationException>(() => service.Save((string)start["handle"], 7, "OTHER000000000001", false, Persist));
            int saved = service.Save((string)start["handle"], 7, VinA, false, (id, car, tokens, free) => { Assert.AreEqual(7, id); return id; });
            Assert.AreEqual(7, saved);
        }
        [TestMethod]
        public async Task ExpiredFlowAndUnknownStatePerformNoExchange()
        {
            var time = new DateTime(2026, 10, 30, 12, 0, 0, DateTimeKind.Utc);
            var fake = new FakeTesla();
            var service = new LocalFleetOAuth(Configuration(), new HttpClient(fake), () => time);
            var start = Start(service);
            time = time.AddMinutes(16);
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => service.Complete(State(start), "code", null));
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => service.Complete("wrong-state", "code", null));
            Assert.ThrowsException<InvalidOperationException>(() => service.Status((string)start["handle"], -1));
            Assert.AreEqual(0, fake.Calls.Count);
        }
        [DataTestMethod]
        [DataRow(true, false, false)]
        [DataRow(false, true, false)]
        [DataRow(false, false, true)]
        public async Task TeslaFailureDoesNotAllowSave(bool failToken, bool failVehicles, bool invalidTokens)
        {
            var fake = new FakeTesla { FailToken = failToken, FailVehicles = failVehicles, InvalidTokens = invalidTokens };
            var service = new LocalFleetOAuth(Configuration(), new HttpClient(fake));
            var start = Start(service);
            await service.Complete(State(start), "code", null);
            Assert.ThrowsException<InvalidOperationException>(() => service.Save((string)start["handle"], -1, VinA, false, Persist));
            var error = Assert.ThrowsException<InvalidOperationException>(() => service.Status((string)start["handle"], -1));
            Assert.IsFalse(error.Message.Contains("test-secret"));
        }
        [TestMethod]
        public async Task DeniedConsentDoesNotExchangeTokens()
        {
            var fake = new FakeTesla();
            var service = new LocalFleetOAuth(Configuration(), new HttpClient(fake));
            var start = Start(service);
            await service.Complete(State(start), null, "access_denied");
            var error = Assert.ThrowsException<InvalidOperationException>(() => service.Status((string)start["handle"], -1));
            StringAssert.Contains(error.Message, "cancelled");
            Assert.AreEqual(0, fake.Calls.Count);
        }
        [DataTestMethod]
        [DoNotParallelize]
        [DataRow("ZMQ", true)]
        [DataRow("WS", false)]
        [DataRow("KAFKA", false)]
        [DataRow("zmq", false)]
        public void VisibilityUsesEffectiveModeWithoutOAuthConfiguration(string mode, bool expected)
        {
            string previousMode = Environment.GetEnvironmentVariable("TelemetryServerType");
            string previousSecret = Environment.GetEnvironmentVariable("FleetOAuthClientSecret");
            try
            {
                Environment.SetEnvironmentVariable("TelemetryServerType", mode);
                Environment.SetEnvironmentVariable("FleetOAuthClientSecret", null);
                Assert.AreEqual(expected, (bool)JObject.FromObject(LocalFleetOAuthWeb.Mode())["enabled"]);
            }
            finally
            {
                Environment.SetEnvironmentVariable("TelemetryServerType", previousMode);
                Environment.SetEnvironmentVariable("FleetOAuthClientSecret", previousSecret);
            }
        }
        [TestMethod]
        public async Task FailedDatabaseWriteLeavesLoginAvailableForRetry()
        {
            var service = new LocalFleetOAuth(Configuration(), new HttpClient(new FakeTesla()));
            var start = Start(service);
            await service.Complete(State(start), "code", null);
            Assert.ThrowsException<ApplicationException>(() => service.Save((string)start["handle"], -1, VinA, false,
                (id, car, tokens, free) => throw new ApplicationException("database unavailable")));
            Assert.AreEqual(42, service.Save((string)start["handle"], -1, VinA, false, Persist));
        }
        [TestMethod]
        public void RejectUntrustedEndpointsAndCallbackQueries()
        {
            var settings = Configuration();
            settings.Audience = "https://attacker.example";
            Assert.ThrowsException<InvalidOperationException>(() => settings.Validate());
            settings = Configuration(); settings.RedirectUri += "?return=untrusted";
            Assert.ThrowsException<InvalidOperationException>(() => settings.Validate());
            settings = Configuration(); settings.AdminUrl = "https://logger.example/admin/password.php";
            Assert.ThrowsException<InvalidOperationException>(() => settings.Validate());
            settings = Configuration(); settings.ClientSecret = "";
            Assert.ThrowsException<InvalidOperationException>(() => settings.Validate());
        }
        [TestMethod]
        public async Task RefreshUsesServerEndpointAndReturnsBothRotatedTokens()
        {
            var fake = new FakeTesla();
            DateTime time = new DateTime(2026, 10, 30, 12, 0, 0, DateTimeKind.Utc);
            var tokens = await LocalFleetOAuth.Refresh(new HttpClient(fake), "test-client", "previous-refresh", time);
            Assert.AreEqual(LocalFleetOAuth.TokenEndpoint, fake.Calls[0]);
            StringAssert.Contains(fake.CodeForm, "grant_type=refresh_token");
            StringAssert.Contains(fake.CodeForm, "refresh_token=previous-refresh");
            Assert.AreEqual("test-access", tokens.Access);
            Assert.AreEqual("test-refresh", tokens.Refresh);
            Assert.AreEqual(time.AddMinutes(40), tokens.RefreshAt);
        }
        [TestMethod]
        public async Task RefreshFailureDoesNotDiscloseTeslaResponse()
        {
            var fake = new FakeTesla { FailToken = true };
            var error = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
                LocalFleetOAuth.Refresh(new HttpClient(fake), "test-client", "previous-refresh", DateTime.UtcNow));
            Assert.IsFalse(error.Message.Contains("test-access"));
            Assert.IsFalse(error.Message.Contains("test-refresh"));
        }
        [TestMethod]
        [DoNotParallelize]
        public void ExplicitFleetSelectionDoesNotChangeLegacyDiscovery()
        {
            string previous = Environment.GetEnvironmentVariable("TelemetryServerType");
            try
            {
                Environment.SetEnvironmentVariable("TelemetryServerType", "ZMQ");
                Assert.IsFalse(WebHelper.ShouldAutomaticallyAddVehicle(true));
                Assert.IsTrue(WebHelper.ShouldAutomaticallyAddVehicle(false));
                Environment.SetEnvironmentVariable("TelemetryServerType", "WS");
                Assert.IsTrue(WebHelper.ShouldAutomaticallyAddVehicle(true));
            }
            finally { Environment.SetEnvironmentVariable("TelemetryServerType", previous); }
        }
        [TestMethod]
        public void BoundNumberOfPendingLogins()
        {
            var service = new LocalFleetOAuth(Configuration(), new HttpClient(new FakeTesla()));
            for (int i = 0; i < 100; i++) Start(service);
            Assert.ThrowsException<InvalidOperationException>(() => Start(service));
        }
    }
}
