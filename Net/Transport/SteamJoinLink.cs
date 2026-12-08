using System;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace SailwindCoop.Net
{
    public enum JoinLinkTargetKind : byte
    {
        None = 0,
        SteamPeer = 1,
        DedicatedServer = 2,
    }

    public struct JoinLinkTarget
    {
        public JoinLinkTargetKind Kind;
        public ulong HostSteamId;
        public string Host;
        public int Port;

        public bool IsValid => Kind != JoinLinkTargetKind.None;
    }

    /// <summary>
    /// The text a host publishes in the Steam rich presence key <c>connect</c>. With it Steam shows
    /// "Join Game" next to the host in the friends list and lets the host send "Invite to Game".
    /// Steam hands the text back in one of two ways: to a running game through a callback, and to a
    /// game it has to start as command line arguments. Both are parsed here. No Steamworks types.
    /// </summary>
    public static class SteamJoinLink
    {
        public const string Token = "+sailwind_coop_join";
        public const string ServerPrefix = "srv:";

        public static string Format(ulong hostSteamId)
        {
            return Token + " " + hostSteamId.ToString(CultureInfo.InvariantCulture);
        }

        public static string FormatServer(string host, int port)
        {
            if (string.IsNullOrWhiteSpace(host))
                throw new ArgumentException("Host must not be empty.", nameof(host));
            if (port < 1 || port > 65535)
                throw new ArgumentOutOfRangeException(nameof(port), "Port must be between 1 and 65535.");

            string trimmed = host.Trim();
            for (int i = 0; i < trimmed.Length; i++)
            {
                if (char.IsWhiteSpace(trimmed[i]))
                    throw new ArgumentException("Host must not contain whitespace.", nameof(host));
            }

            string endpoint = trimmed.IndexOf(':') >= 0 && !trimmed.StartsWith("[", StringComparison.Ordinal)
                ? "[" + trimmed + "]"
                : trimmed;

            return Token + " " + ServerPrefix + endpoint + ":" + port.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>The host's SteamID64 from a connect string, or 0 when it is not a Steam P2P target.</summary>
        public static ulong Parse(string connect)
        {
            if (TryParseTarget(connect, out JoinLinkTarget target) && target.Kind == JoinLinkTargetKind.SteamPeer)
                return target.HostSteamId;
            return 0UL;
        }

        /// <summary>The host's SteamID64 from command line arguments, or 0 when it is not a Steam P2P target.</summary>
        public static ulong Parse(string[] args)
        {
            if (TryParseTarget(args, out JoinLinkTarget target) && target.Kind == JoinLinkTargetKind.SteamPeer)
                return target.HostSteamId;
            return 0UL;
        }

        public static bool TryParseTarget(string connect, out JoinLinkTarget target)
        {
            target = default(JoinLinkTarget);
            connect = TrimQuotes(connect);
            if (string.IsNullOrEmpty(connect)) return false;
            return TryParseTarget(
                connect.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries),
                out target);
        }

        public static bool TryParseTarget(string[] args, out JoinLinkTarget target)
        {
            target = default(JoinLinkTarget);
            if (args == null) return false;

            for (int i = 0; i + 1 < args.Length; i++)
            {
                string token = TrimQuotes(args[i]);
                if (!string.Equals(token, Token, StringComparison.OrdinalIgnoreCase)) continue;
                string value = TrimQuotes(args[i + 1]);
                if (string.IsNullOrEmpty(value)) return false;

                if (value.StartsWith(ServerPrefix, StringComparison.OrdinalIgnoreCase))
                    return TryParseServerEndpoint(value.Substring(ServerPrefix.Length), out target);

                // An individual account id is 17 digits; anything else is not a host we can reach.
                if (value.Length != 17) return false;
                if (ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong host) && host != 0UL)
                {
                    target = new JoinLinkTarget
                    {
                        Kind = JoinLinkTargetKind.SteamPeer,
                        HostSteamId = host,
                    };
                    return true;
                }
                return false;
            }
            return false;
        }

        private static string TrimQuotes(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string trimmed = text.Trim();
            while (trimmed.Length >= 2)
            {
                char q = trimmed[0];
                if ((q != '"' && q != '\'') ||
                    trimmed[trimmed.Length - 1] != q ||
                    trimmed.IndexOf(q, 1) != trimmed.Length - 1)
                    break;
                trimmed = trimmed.Substring(1, trimmed.Length - 2).Trim();
            }
            return trimmed;
        }

        private static bool TryParseServerEndpoint(string raw, out JoinLinkTarget target)
        {
            target = default(JoinLinkTarget);
            raw = TrimQuotes(raw);
            if (string.IsNullOrWhiteSpace(raw)) return false;

            string host;
            string portStr;
            if (raw[0] == '[')
            {
                int closeBracket = raw.IndexOf(']');
                if (closeBracket <= 1 || closeBracket + 2 >= raw.Length || raw[closeBracket + 1] != ':')
                    return false;
                host = raw.Substring(1, closeBracket - 1);
                portStr = raw.Substring(closeBracket + 2);
            }
            else if (raw.StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
            {
                int colon = raw.LastIndexOf(':');
                if (colon <= 6 || colon + 1 >= raw.Length)
                    return false;
                host = raw.Substring(0, colon);
                portStr = raw.Substring(colon + 1);
            }
            else
            {
                int colon = raw.IndexOf(':');
                if (colon <= 0 || colon != raw.LastIndexOf(':') || colon + 1 >= raw.Length)
                    return false;
                host = raw.Substring(0, colon);
                portStr = raw.Substring(colon + 1);
            }

            host = TrimQuotes(host);
            if (string.IsNullOrWhiteSpace(host)) return false;
            for (int i = 0; i < host.Length; i++)
            {
                char c = host[i];
                if (char.IsWhiteSpace(c) || c == '/' || c == '\\' || c == '@' || c == '?' || c == '#')
                    return false;
            }

            if (host.StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
            {
                string rawId = host.Substring(6).Trim();
                if (rawId.Length != 17 || !ulong.TryParse(rawId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong sid) || sid == 0UL)
                    return false;
                host = "steam:" + rawId;
            }
            else if (!TryNormalizeLinkHost(ref host))
            {
                return false;
            }

            if (!int.TryParse(portStr.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port))
                return false;
            if (port < 1 || port > 65535)
                return false;

            target = new JoinLinkTarget
            {
                Kind = JoinLinkTargetKind.DedicatedServer,
                Host = host,
                Port = port,
            };
            return true;
        }

        private static bool TryNormalizeLinkHost(ref string host)
        {
            bool digitsAndDots = true;
            for (int i = 0; i < host.Length; i++)
            {
                char c = host[i];
                if (c != '.' && (c < '0' || c > '9')) { digitsAndDots = false; break; }
            }
            IPAddress parsed;
            if (digitsAndDots)
            {
                if (host.Split('.').Length != 4 || !IPAddress.TryParse(host, out parsed)) return false;
                host = parsed.ToString();
                return true;
            }
            if (host.IndexOf(':') >= 0)
            {
                if (!IPAddress.TryParse(host, out parsed) || parsed.AddressFamily != AddressFamily.InterNetworkV6) return false;
                host = parsed.ToString();
                return true;
            }
            return Uri.CheckHostName(host) == UriHostNameType.Dns;
        }
    }
}
