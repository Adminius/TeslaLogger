using System;
using System.Collections.Generic;

namespace TeslaLogger
{
    internal static class TelemetrySettings
    {
        internal static string TelemetryServerURL => GetValue(
            nameof(TelemetryServerURL), ApplicationSettings.Default.TelemetryServerURL);

        internal static string TelemetryServerType => GetValue(
            nameof(TelemetryServerType), ApplicationSettings.Default.TelemetryServerType);

        internal static string TeslaHttpProxyURL => GetValue(
            nameof(TeslaHttpProxyURL), ApplicationSettings.Default.TeslaHttpProxyURL);

        internal static string TelemetryClientID => GetValue(
            nameof(TelemetryClientID), ApplicationSettings.Default.TelemetryClientID);

        // A leftover local client ID must never change the hosted WS token flow.
        internal static bool UseLocalFleetOAuth => TelemetryServerType == "ZMQ";

        internal static void ValidateForStartup()
        {
            // WS must keep its existing configuration and hosted OAuth behavior.
            if (UseLocalFleetOAuth)
                ValidateLocalFleetConfiguration(TelemetryServerURL, TelemetryServerType,
                    TeslaHttpProxyURL, TelemetryClientID);
        }

        internal static void ValidateLocalFleetConfiguration(string serverUrl, string serverType,
            string proxyUrl, string clientId)
        {
            var missing = new List<string>();
            if (string.IsNullOrWhiteSpace(serverUrl)) missing.Add(nameof(TelemetryServerURL));
            if (string.IsNullOrWhiteSpace(serverType)) missing.Add(nameof(TelemetryServerType));
            if (string.IsNullOrWhiteSpace(proxyUrl)) missing.Add(nameof(TeslaHttpProxyURL));
            if (string.IsNullOrWhiteSpace(clientId)) missing.Add(nameof(TelemetryClientID));
            if (missing.Count > 0)
                throw new ArgumentException("Incomplete ZMQ configuration. Required: " + string.Join(", ", missing));

            if (serverType != "ZMQ")
                throw new ArgumentException("Local Fleet configuration requires TelemetryServerType=ZMQ.");
            if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out Uri server) ||
                server.Scheme != "tcp" || string.IsNullOrWhiteSpace(server.Host) || server.Port < 1)
                throw new ArgumentException("TelemetryServerURL requires tcp://HOST:PORT for ZMQ.");
            if (!Uri.TryCreate(proxyUrl, UriKind.Absolute, out Uri proxy) ||
                proxy.Scheme != "https" || string.IsNullOrWhiteSpace(proxy.Host))
                throw new ArgumentException("TeslaHttpProxyURL requires an absolute HTTPS URL.");
        }

        internal static void LogOverrides()
        {
            foreach (string name in new[] { nameof(TelemetryServerURL), nameof(TelemetryServerType), nameof(TeslaHttpProxyURL), nameof(TelemetryClientID) })
            {
                string configured = (string)ApplicationSettings.Default[name];
                string value = GetValue(name, configured);
                string environmentValue = Environment.GetEnvironmentVariable(name);
                string defaultValue = Convert.ToString(ApplicationSettings.Default.Properties[name].DefaultValue);
                if (string.IsNullOrWhiteSpace(environmentValue) && string.Equals(value, defaultValue, StringComparison.Ordinal))
                    continue;

                string source = string.IsNullOrWhiteSpace(environmentValue) ? "configuration" : "environment";
                if (name.EndsWith("URL", StringComparison.Ordinal) && Uri.TryCreate(value, UriKind.Absolute, out Uri uri))
                {
                    // Never log URL credentials, query parameters or fragments.
                    value = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
                }
                else if (name.EndsWith("URL", StringComparison.Ordinal))
                {
                    value = "<invalid URL>";
                }
                Logfile.Log($"Configuration: {name}={value?.Replace("\r", "").Replace("\n", "")} (source: {source})");
            }
        }
        private static string GetValue(string name, string fallback)
        {
            string value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(value) ? fallback : value;
        }
    }
}
