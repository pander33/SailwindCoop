using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    internal enum JoinTransport { Lan, Steam }

    internal sealed class JoinTarget
    {
        public readonly JoinTransport Transport;
        /// <summary>LAN: an IP address or a host name. Steam: the host's SteamID64.</summary>
        public readonly string Address;
        public readonly int Port;
        public readonly string PlayerName;
        /// <summary>Steam: the host's display name when it is known; empty otherwise.</summary>
        public readonly string HostName;
        public readonly bool IsDedicated;

        public JoinTarget(JoinTransport transport, string address, int port, string playerName, string hostName = "", bool isDedicated = false)
        {
            Transport = transport;
            Address = address ?? "";
            Port = port;
            PlayerName = playerName;
            HostName = hostName ?? "";
            IsDedicated = isDedicated;
        }

        /// <summary>What the player is shown: where this join goes.</summary>
        public string Label => (IsDedicated ? "[Dedicated] " : "") +
            (Transport == JoinTransport.Steam
                ? (HostName.Length > 0 ? HostName : "Steam " + Address)
                : JoinPreferences.FormatEndpoint(Address, Port));

        public bool SameHost(JoinTarget other)
        {
            return other != null && Transport == other.Transport && Port == other.Port &&
                   IsDedicated == other.IsDedicated &&
                   string.Equals(Address, other.Address, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static class JoinPreferences
    {
        public static bool TryParseLan(string addressText, string portText, string playerName, out JoinTarget target)
        {
            target = null;
            string address = string.IsNullOrWhiteSpace(addressText) ? "127.0.0.1" : addressText.Trim();
            if (address.StartsWith("[", StringComparison.Ordinal))
            {
                int end = address.IndexOf(']');
                if (end < 0) return false;
                if (end + 1 < address.Length)
                {
                    if (address[end + 1] != ':') return false;
                    portText = address.Substring(end + 2);
                }
                address = address.Substring(1, end - 1);
            }
            else if (address.IndexOf(':') >= 0 && address.IndexOf(':') == address.LastIndexOf(':'))
            {
                int separator = address.IndexOf(':');
                portText = address.Substring(separator + 1);
                address = address.Substring(0, separator);
            }
            if (!TryNormalizeHost(address, out address)) return false;
            int port;
            if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535)
                return false;

            target = new JoinTarget(JoinTransport.Lan, address, port,
                string.IsNullOrWhiteSpace(playerName) ? "Player" : playerName.Trim());
            return true;
        }

        // An IP address or a DNS name: the transport resolves names, so "localhost" and a dynamic
        // DNS name are as good as digits. IPAddress.TryParse alone also takes "1" and "192.168.1"
        // (shorthand for 0.0.0.1 and 192.168.0.1), which is a typo, not an address.
        internal static bool TryNormalizeHost(string text, out string host)
        {
            host = text;
            if (string.IsNullOrEmpty(text)) return false;
            bool digitsAndDots = true;
            foreach (char c in text)
                if (c != '.' && (c < '0' || c > '9')) { digitsAndDots = false; break; }
            IPAddress parsed;
            if (digitsAndDots)
            {
                if (text.Split('.').Length != 4 || !IPAddress.TryParse(text, out parsed)) return false;
                host = parsed.ToString();
                return true;
            }
            if (text.IndexOf(':') >= 0)
            {
                if (!IPAddress.TryParse(text, out parsed) || parsed.AddressFamily != AddressFamily.InterNetworkV6) return false;
                host = parsed.ToString();
                return true;
            }
            return Uri.CheckHostName(text) == UriHostNameType.Dns;
        }

        public static string FormatEndpoint(string address, int port)
        {
            address = address ?? "";
            return (address.IndexOf(':') >= 0 ? "[" + address + "]" : address) + ":" + port.ToString(CultureInfo.InvariantCulture);
        }

        internal static string StripQuotesAndLineBreaks(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string clean = text.Replace("\r", "").Replace("\n", "").Trim();
            while (clean.Length >= 2)
            {
                char q = clean[0];
                if ((q != '"' && q != '\'') ||
                    clean[clean.Length - 1] != q ||
                    clean.IndexOf(q, 1) != clean.Length - 1)
                    break;
                clean = clean.Substring(1, clean.Length - 2).Trim();
            }
            return clean;
        }

        /// <summary>
        /// Universal single-field parser accepting IP, IP:port, DNS hostnames, 17-digit SteamID64,
        /// <c>steam:&lt;id&gt;[:port]</c>, <c>srv:&lt;host&gt;[:port]</c>, or a pasted <c>+sailwind_coop_join ...</c> invite link.
        /// </summary>
        public static bool TryParseUniversal(string inputText, string defaultPortText, string playerName, out JoinTarget target)
        {
            target = null;
            string raw = StripQuotesAndLineBreaks(inputText);
            string cleanPlayer = string.IsNullOrWhiteSpace(playerName) ? "Player" : playerName.Trim();
            int fallbackPort = int.TryParse(defaultPortText, NumberStyles.None, CultureInfo.InvariantCulture, out int dp) && dp >= 1 && dp <= 65535
                ? dp
                : 7777;

            if (raw.Length == 0 || string.Equals(raw, "this PC", StringComparison.OrdinalIgnoreCase))
                raw = "127.0.0.1";

            // 1. Pasted Steam connect string (+sailwind_coop_join <id> or +sailwind_coop_join srv:<host>:<port>)
            if (raw.IndexOf(SteamJoinLink.Token, StringComparison.OrdinalIgnoreCase) >= 0 &&
                SteamJoinLink.TryParseTarget(raw, out JoinLinkTarget linkTarget) && linkTarget.IsValid)
            {
                if (linkTarget.Kind == JoinLinkTargetKind.DedicatedServer)
                {
                    if (!string.IsNullOrEmpty(linkTarget.Host) &&
                        linkTarget.Host.StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!TryParseSteam(linkTarget.Host.Substring(6), cleanPlayer, out JoinTarget steamLinkTarget))
                            return false;
                        target = new JoinTarget(JoinTransport.Steam, steamLinkTarget.Address, linkTarget.Port, cleanPlayer, "", isDedicated: true);
                        return true;
                    }
                    if (!TryNormalizeHost(linkTarget.Host, out string normHost))
                        return false;
                    target = new JoinTarget(JoinTransport.Lan, normHost, linkTarget.Port, cleanPlayer, "", isDedicated: true);
                    return true;
                }
                // Peer-only invites name a player, not the standalone server they are playing on.
                return false;
            }

            // 2. Explicit srv:<host>[:port] (including srv:steam:<id>[:port] / srv:[steam:<id>][:port])
            if (raw.StartsWith(SteamJoinLink.ServerPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string rest = StripQuotesAndLineBreaks(raw.Substring(SteamJoinLink.ServerPrefix.Length));
                if (rest.Length == 0) return false;
                if (rest.StartsWith("[", StringComparison.Ordinal))
                {
                    int closeBracket = rest.IndexOf(']');
                    if (closeBracket <= 1) return false;
                    string inner = rest.Substring(1, closeBracket - 1).Trim();
                    string tail = rest.Substring(closeBracket + 1).Trim();
                    int dedPort = fallbackPort;
                    if (tail.Length > 0)
                    {
                        if (tail[0] != ':' || !int.TryParse(tail.Substring(1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out dedPort) || dedPort < 1 || dedPort > 65535)
                            return false;
                    }
                    if (inner.StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!TryParseSteam(inner.Substring(6), cleanPlayer, out JoinTarget steamDed))
                            return false;
                        target = new JoinTarget(JoinTransport.Steam, steamDed.Address, dedPort, cleanPlayer, "", isDedicated: true);
                        return true;
                    }
                }
                else if (rest.StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
                {
                    string afterSteam = rest.Substring(6).Trim();
                    int dedPort = fallbackPort;
                    int colon = afterSteam.IndexOf(':');
                    if (colon >= 0)
                    {
                        string portPart = afterSteam.Substring(colon + 1).Trim();
                        afterSteam = afterSteam.Substring(0, colon).Trim();
                        if (!int.TryParse(portPart, NumberStyles.None, CultureInfo.InvariantCulture, out dedPort) || dedPort < 1 || dedPort > 65535)
                            return false;
                    }
                    if (!TryParseSteam(afterSteam, cleanPlayer, out JoinTarget steamDed))
                        return false;
                    target = new JoinTarget(JoinTransport.Steam, steamDed.Address, dedPort, cleanPlayer, "", isDedicated: true);
                    return true;
                }
                if (!TryParseLan(rest, fallbackPort.ToString(CultureInfo.InvariantCulture), cleanPlayer, out JoinTarget srvLan))
                    return false;
                target = new JoinTarget(JoinTransport.Lan, srvLan.Address, srvLan.Port, cleanPlayer, "", isDedicated: true);
                return true;
            }

            // 3. Explicit steam:<17-digit SteamID>[:port] dedicated / bubble host over Steam relay
            if (raw.StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
            {
                string rest = raw.Substring(6).Trim();
                int port = fallbackPort;
                int colon = rest.IndexOf(':');
                if (colon >= 0)
                {
                    string portPart = rest.Substring(colon + 1).Trim();
                    rest = rest.Substring(0, colon).Trim();
                    if (!int.TryParse(portPart, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535)
                        return false;
                }
                if (!TryParseSteam(rest, cleanPlayer, out JoinTarget steamDed))
                    return false;
                target = new JoinTarget(JoinTransport.Steam, steamDed.Address, port, cleanPlayer, "", isDedicated: true);
                return true;
            }

            // 4. A manually entered Steam ID is a server relay address, never a peer join.
            if (TryParseSteam(raw, cleanPlayer, out JoinTarget steam))
            {
                target = new JoinTarget(JoinTransport.Steam, steam.Address, fallbackPort, cleanPlayer, "", isDedicated: true);
                return true;
            }

            // 5. Standard IPv4, [IPv6], or DNS domain with optional :port (defaults to fallbackPort = 7777)
            if (!TryParseLan(raw, fallbackPort.ToString(CultureInfo.InvariantCulture), cleanPlayer, out JoinTarget lan))
                return false;
            target = new JoinTarget(JoinTransport.Lan, lan.Address, lan.Port, cleanPlayer, "", isDedicated: true);
            return true;
        }

        public static bool TryParseSteam(string idText, string playerName, out JoinTarget target)
        {
            target = null;
            string text = (idText ?? "").Trim();
            ulong id;
            if (text.Length != 17 || !ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) || id == 0UL)
                return false;
            target = new JoinTarget(JoinTransport.Steam, id.ToString(CultureInfo.InvariantCulture), 0,
                string.IsNullOrWhiteSpace(playerName) ? "Player" : playerName.Trim());
            return true;
        }

        /// <summary>The one address a LAN guest is told to type. A PC with a VPN and virtual switches
        /// has four or five, and a list of them is a riddle, not an address. In order: the interface
        /// the host is bound to (a loopback bind is reachable from this PC alone); a cable or Wi-Fi
        /// adapter that has a gateway (<paramref name="networkAddresses"/>), which is the home or
        /// office network; the address the system sends from (<paramref name="routedAddress"/>);
        /// any other adapter. The routed address is not first on purpose: with a VPN that takes all
        /// traffic it is the tunnel's own end (measured: 172.18.0.1 of a sing-box tunnel beside
        /// 192.168.0.40 on Wi-Fi), where nobody can connect.</summary>
        public static string HostAddress(string listenIp, IEnumerable<string> networkAddresses, string routedAddress,
                                         IEnumerable<string> otherAddresses, int port)
        {
            IPAddress bound;
            if (IPAddress.TryParse((listenIp ?? "").Trim(), out bound) &&
                !bound.Equals(IPAddress.Any) && !bound.Equals(IPAddress.IPv6Any))
            {
                return IPAddress.IsLoopback(bound) ? FormatEndpoint(bound.ToString(), port) + " (this PC only)"
                                                   : FormatEndpoint(bound.ToString(), port);
            }
            string best = Likeliest(networkAddresses);
            if (best == null && !string.IsNullOrWhiteSpace(routedAddress)) best = routedAddress.Trim();
            if (best == null) best = Likeliest(otherAddresses);
            return best != null ? FormatEndpoint(best, port) : FormatEndpoint("127.0.0.1", port) + " (this PC only)";
        }

        private static string Likeliest(IEnumerable<string> addresses)
        {
            string best = null;
            int bestRank = int.MaxValue;
            if (addresses != null)
                foreach (string address in addresses)
                {
                    if (string.IsNullOrEmpty(address)) continue;
                    int rank = AddressRank(address);
                    if (rank < bestRank) { best = address; bestRank = rank; }
                }
            return best;
        }

        // Home routers first, then the other private ranges, then anything else; an address the
        // system gave itself for want of a network (169.254) comes last.
        private static int AddressRank(string address)
        {
            if (address.StartsWith("192.168.", StringComparison.Ordinal)) return 0;
            if (address.StartsWith("10.", StringComparison.Ordinal)) return 1;
            string[] parts = address.Split('.');
            int second;
            if (parts.Length == 4 && parts[0] == "172" && int.TryParse(parts[1], out second) && second >= 16 && second <= 31) return 2;
            return address.StartsWith("169.254.", StringComparison.Ordinal) ? 4 : 3;
        }

        /// <summary>The part of a <see cref="HostAddress"/> row that goes to the clipboard.</summary>
        public static string EndpointOf(string row)
        {
            int space = (row ?? "").IndexOf(' ');
            return space < 0 ? row ?? "" : row.Substring(0, space);
        }
    }
}
