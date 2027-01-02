using System;
using System.Globalization;
using System.IO;

namespace StreamTweak
{
    /// <summary>
    /// Evaluates whether a Windows Firewall rule permits inbound TCP traffic to the
    /// StreamTweak bridge port (default 47998).
    /// </summary>
    public static class BridgeFirewallRuleMatcher
    {
        private const int NetFwRuleDirIn = 1;
        private const int NetFwActionAllow = 1;
        private const int NetFwProtocolTcp = 6;
        private const int NetFwProtocolAny = 256;

        public static bool IsInboundTcpBridgeAllowed(
            bool enabled,
            int direction,
            int action,
            int protocol,
            string? localPorts,
            string? applicationName,
            string currentExePath,
            int port = 47998,
            string? serviceName = null)
        {
            if (!enabled || direction != NetFwRuleDirIn || action != NetFwActionAllow)
                return false;
            if (protocol != NetFwProtocolTcp && protocol != NetFwProtocolAny)
                return false;
            if (!string.IsNullOrWhiteSpace(serviceName))
                return false;

            bool wildcardApp = string.IsNullOrWhiteSpace(applicationName) || applicationName.Trim() == "*";
            bool wildcardPort = string.IsNullOrWhiteSpace(localPorts) || localPorts.Trim() == "*";
            if (wildcardApp && wildcardPort)
                return false;

            if (!ApplicationMatches(applicationName, currentExePath))
                return false;

            return PortListCovers(localPorts, port);
        }

        private static bool ApplicationMatches(string? applicationName, string currentExePath)
        {
            if (string.IsNullOrWhiteSpace(applicationName) || applicationName.Trim() == "*")
                return true;

            string expanded = Environment.ExpandEnvironmentVariables(applicationName.Trim());
            if (!string.IsNullOrWhiteSpace(currentExePath))
            {
                try
                {
                    return string.Equals(
                        Path.GetFullPath(expanded),
                        Path.GetFullPath(currentExePath),
                        StringComparison.OrdinalIgnoreCase);
                }
                catch
                {
                    return string.Equals(expanded, currentExePath, StringComparison.OrdinalIgnoreCase);
                }
            }

            return string.Equals(Path.GetFileName(expanded), "StreamTweakUI.exe", StringComparison.OrdinalIgnoreCase)
                && expanded.EndsWith(@"\StreamTweakUI.exe", StringComparison.OrdinalIgnoreCase);
        }

        public static bool PortListCovers(string? localPorts, int port)
        {
            if (string.IsNullOrWhiteSpace(localPorts) || localPorts.Trim() == "*")
                return true;

            foreach (string raw in localPorts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (raw == "*")
                    return true;
                int dash = raw.IndexOf('-');
                if (dash > 0)
                {
                    if (int.TryParse(raw.AsSpan(0, dash), NumberStyles.Integer, CultureInfo.InvariantCulture, out int low) &&
                        int.TryParse(raw.AsSpan(dash + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int high) &&
                        low <= port && port <= high)
                        return true;
                }
                else if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int exact) && exact == port)
                {
                    return true;
                }
            }
            return false;
        }
    }
}
