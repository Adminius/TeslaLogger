using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using TeslaLogger;

namespace UnitTestsTeslalogger
{
    [TestClass]
    [DoNotParallelize]
    public class UnitTestTelemetryOAuthRouting
    {
        [DataTestMethod]
        [DataRow("", "ZMQ", "https://fleet.example.com:4443", "client", "TelemetryServerURL")]
        [DataRow("tcp://telemetry:5284", " ", "https://fleet.example.com:4443", "client", "TelemetryServerType")]
        [DataRow("tcp://telemetry:5284", "ZMQ", "", "client", "TeslaHttpProxyURL")]
        [DataRow("tcp://telemetry:5284", "ZMQ", "https://fleet.example.com:4443", " ", "TelemetryClientID")]
        public void MissingLocalParameterIsNamed(string url, string type, string proxy, string client, string missing)
        {
            var error = Assert.ThrowsException<ArgumentException>(() =>
                TelemetrySettings.ValidateLocalFleetConfiguration(url, type, proxy, client));
            StringAssert.Contains(error.Message, missing);
            Assert.IsFalse(error.Message.Contains("https://fleet.example.com"));
        }

        [TestMethod]
        public void CompleteLocalConfigurationIsAccepted()
        {
            TelemetrySettings.ValidateLocalFleetConfiguration("tcp://telemetry:5284", "ZMQ",
                "https://fleet.example.com:4443", "local-client");
        }

        [DataTestMethod]
        [DataRow("wss://example.com/ws", "https://fleet.example.com:4443")]
        [DataRow("tcp://telemetry", "https://fleet.example.com:4443")]
        [DataRow("tcp://telemetry:5284", "http://fleet.example.com:4443")]
        public void InvalidLocalEndpointsAreRejected(string url, string proxy)
        {
            Assert.ThrowsException<ArgumentException>(() =>
                TelemetrySettings.ValidateLocalFleetConfiguration(url, "ZMQ", proxy, "client"));
        }

        [DataTestMethod]
        [DataRow("WS", "local-client-left-over", false)]
        [DataRow("WS", "", false)]
        [DataRow("KAFKA", "local-client-left-over", false)]
        [DataRow("ZMQ", "local-client", true)]
        [DataRow("ZMQ", "", true)] // Must fail locally, never fall back to the hosted flow.
        public void OnlyZmqSelectsLocalOAuth(string serverType, string clientId, bool expected)
        {
            string oldType = Environment.GetEnvironmentVariable("TelemetryServerType");
            string oldClient = Environment.GetEnvironmentVariable("TelemetryClientID");
            try
            {
                Environment.SetEnvironmentVariable("TelemetryServerType", serverType);
                Environment.SetEnvironmentVariable("TelemetryClientID", clientId);
                Assert.AreEqual(expected, TelemetrySettings.UseLocalFleetOAuth);
                if (!expected)
                    TelemetrySettings.ValidateForStartup();
            }
            finally
            {
                Environment.SetEnvironmentVariable("TelemetryServerType", oldType);
                Environment.SetEnvironmentVariable("TelemetryClientID", oldClient);
            }
        }
    }
}
