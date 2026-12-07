using System;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace SailwindCoop.Runtime
{
    internal struct ConnectionHint
    {
        public string Text;
        public bool SuggestSteam;
    }

    /// <summary>Produces actionable next-step guidance when joining or staying connected fails.</summary>
    internal static class ConnectionHints
    {
        public static ConnectionHint Explain(
            JoinTransport transport,
            string address,
            int port,
            string joinFailure,
            string lastDisconnectReason,
            bool steamAvailable)
        {
            string msg = ((joinFailure ?? "") + " " + (lastDisconnectReason ?? "")).ToLowerInvariant();
            if (IsSelfExplanatory(msg))
                return default(ConnectionHint);

            if (transport == JoinTransport.Steam)
                return ExplainSteam(msg);

            return ExplainLan(address, port, steamAvailable);
        }

        private static bool IsSelfExplanatory(string msg)
        {
            return msg.Contains("protocol") ||
                   msg.Contains("version") ||
                   msg.Contains("game build") ||
                   msg.Contains("full") ||
                   msg.Contains("locked") ||
                   msg.Contains("removed by the host") ||
                   msg.Contains("removed by host") ||
                   msg.Contains("different world");
        }

        private static ConnectionHint ExplainSteam(string msg)
        {
            if (msg.Contains("friend"))
            {
                return new ConnectionHint
                {
                    Text = "The host enabled 'Friends only' on Steam. Make sure you are Steam friends or ask the host to turn it off.",
                    SuggestSteam = false
                };
            }

            if (msg.Contains("not running") || msg.Contains("unavailable") || msg.Contains("init"))
            {
                return new ConnectionHint
                {
                    Text = "Make sure the Steam client is running on both PCs, or switch to the LAN tab.",
                    SuggestSteam = false
                };
            }

            if (msg.Contains("timeout") || msg.Contains("timed out") || msg.Contains("failed") || msg.Contains("lost"))
            {
                return new ConnectionHint
                {
                    Text = "Could not reach the host over Steam. Confirm the host is in Sailwind and has started hosting.",
                    SuggestSteam = false
                };
            }

            return default(ConnectionHint);
        }

        private static ConnectionHint ExplainLan(string address, int port, bool steamAvailable)
        {
            string portText = port.ToString(CultureInfo.InvariantCulture);
            AddressKind kind = ClassifyAddress(address);

            switch (kind)
            {
                case AddressKind.Loopback:
                    return new ConnectionHint
                    {
                        Text = "Check that another copy of Sailwind on this PC is hosting on UDP port " + portText + ".",
                        SuggestSteam = false
                    };
                case AddressKind.VpnOrCgnat:
                    return new ConnectionHint
                    {
                        Text = "This looks like a VPN or virtual tunnel address. Verify both PCs are in the same VPN network and UDP port " + portText + " is allowed through the firewall.",
                        SuggestSteam = steamAvailable
                    };
                case AddressKind.PrivateLan:
                    return new ConnectionHint
                    {
                        Text = "Check that both PCs are on the same local network, UDP port " + portText + " is allowed in Windows Firewall, and the host started hosting.",
                        SuggestSteam = steamAvailable
                    };
                default:
                    return new ConnectionHint
                    {
                        Text = "Direct internet joins require UDP port " + portText + " forwarded on the host's router (NAT). Steam P2P works without port forwarding.",
                        SuggestSteam = steamAvailable
                    };
            }
        }

        private enum AddressKind
        {
            Loopback,
            VpnOrCgnat,
            PrivateLan,
            PublicOrDns
        }

        private static AddressKind ClassifyAddress(string address)
        {
            string addr = (address ?? "").Trim();
            if (addr.StartsWith("[", StringComparison.Ordinal) && addr.EndsWith("]", StringComparison.Ordinal) && addr.Length > 2)
                addr = addr.Substring(1, addr.Length - 2).Trim();

            if (string.Equals(addr, "localhost", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(addr, "::1", StringComparison.Ordinal) ||
                addr.StartsWith("127.", StringComparison.Ordinal))
            {
                return AddressKind.Loopback;
            }

            IPAddress ip;
            if (!IPAddress.TryParse(addr, out ip))
                return AddressKind.PublicOrDns;

            if (IPAddress.IsLoopback(ip))
                return AddressKind.Loopback;

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = ip.GetAddressBytes();
                if ((b[0] == 172 && b[1] == 18) ||
                    (b[0] == 100 && b[1] >= 64 && b[1] <= 127))
                {
                    return AddressKind.VpnOrCgnat;
                }

                if (b[0] == 10 ||
                    (b[0] == 192 && b[1] == 168) ||
                    (b[0] == 172 && b[1] >= 16 && b[1] <= 31))
                {
                    return AddressKind.PrivateLan;
                }
            }

            return AddressKind.PublicOrDns;
        }
    }
}
