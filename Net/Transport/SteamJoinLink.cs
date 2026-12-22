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
        EmbeddedRelay = 3,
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
        public const string RelayPrefix = "relay:";

        internal static bool IsCompatiblePresence(string presence, string connect,
            int classicVersion, int dedicatedVersion, out bool hosting, out bool dedicated, out JoinLinkTarget server)
        {
            string token = presence ?? "";
            server = default;
            int separator = token.IndexOf('|');
            string suffix = separator < 0 ? "" : token.Substring(separator + 1);
            if (separator >= 0) token = token.Substring(0, separator);
            bool taggedServer = suffix.StartsWith(ServerPrefix, StringComparison.OrdinalIgnoreCase);
            bool taggedRelay = suffix.StartsWith(RelayPrefix, StringComparison.OrdinalIgnoreCase);
            dedicated = taggedServer || taggedRelay;
            if (taggedServer)
            {
                if ((TryParseTarget(suffix.Substring(ServerPrefix.Length), out JoinLinkTarget tagged) ||
                     TryParseTarget(Token + " " + suffix, out tagged)) &&
                    tagged.Kind == JoinLinkTargetKind.DedicatedServer)
                    server = tagged;
            }
            else if (taggedRelay)
            {
                if ((TryParseTarget(suffix.Substring(RelayPrefix.Length), out JoinLinkTarget taggedRel) ||
                     TryParseTarget(Token + " " + suffix, out taggedRel)) &&
                    taggedRel.Kind == JoinLinkTargetKind.EmbeddedRelay)
                    server = taggedRel;
            }
            if (!server.IsValid)
            {
                // Both the Dedicated/Relay presence tag and the connect target identify the mode.
                // A broken server or relay address is still a WorldServer advertisement, not a P2P invite,
                // and an explicit presence tag never cross-falls back to the opposite target kind.
                bool parsed = TryParseTarget(connect, out JoinLinkTarget fallback, out bool advertisesDedicated);
                dedicated |= advertisesDedicated;
                bool allowServer = !taggedRelay;
                bool allowRelay = !taggedServer;
                if (parsed && ((allowServer && fallback.Kind == JoinLinkTargetKind.DedicatedServer) ||
                    (allowRelay && fallback.Kind == JoinLinkTargetKind.EmbeddedRelay)))
                    server = fallback;
            }
            hosting = token.Length != 0;
            int expected = dedicated ? dedicatedVersion : classicVersion;
            return (!dedicated || server.IsValid) &&
                string.Equals(token, expected.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        internal static bool TryResolveFriend(bool hosting, bool compatible, bool dedicated,
            ulong friendId, string address, int port, out JoinLinkTarget target)
        {
            target = default;
            return hosting && compatible && dedicated && port > 0 && port <= 65535 &&
                   TryFormatServer(address, port, out _, out target);
        }

        internal static bool TryResolveRelayFriend(bool hosting, bool compatible, bool dedicated,
            ulong friendId, JoinLinkTarget advertised, out JoinLinkTarget target)
        {
            target = default;
            if (!hosting || !compatible || !dedicated || friendId == 0UL ||
                friendId.ToString(CultureInfo.InvariantCulture).Length != 17 ||
                advertised.Kind != JoinLinkTargetKind.EmbeddedRelay || advertised.HostSteamId != friendId ||
                (uint)advertised.Port > ushort.MaxValue)
                return false;
            target = new JoinLinkTarget
            {
                Kind = JoinLinkTargetKind.EmbeddedRelay,
                HostSteamId = friendId,
                Port = advertised.Port,
            };
            return true;
        }

        public static string Format(ulong hostSteamId)
        {
            return Token + " " + hostSteamId.ToString(CultureInfo.InvariantCulture);
        }

        public static string FormatEmbeddedRelay(ulong hostSteamId, int virtualPort = 0)
        {
            string digits = hostSteamId.ToString(CultureInfo.InvariantCulture);
            if (hostSteamId == 0UL || digits.Length != 17)
                throw new ArgumentOutOfRangeException(nameof(hostSteamId), "Host SteamID64 must be a 17-digit non-zero identifier.");
            if (virtualPort < 0 || virtualPort > ushort.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(virtualPort), "Virtual port must be between 0 and 65535.");
            return virtualPort == 0
                ? Token + " " + RelayPrefix + digits
                : Token + " " + RelayPrefix + digits + ":" + virtualPort.ToString(CultureInfo.InvariantCulture);
        }

        public static string FormatServer(string host, int port)
        {
            if (string.IsNullOrWhiteSpace(host))
                throw new ArgumentException("Host must not be empty.", nameof(host));
            if (port < 1 || port > 65535)
                throw new ArgumentOutOfRangeException(nameof(port), "Port must be between 1 and 65535.");

            if (!TryFormatServer(host, port, out string link, out _))
                throw new ArgumentException("Invalid server endpoint.", nameof(host));
            return link;
        }

        // PublicEndpoint may already contain the externally forwarded UDP port. A bare
        // IPv6 literal never carries a port override; only [address]:port does.
        public static bool TryFormatServer(string endpoint, int defaultPort, out string link, out JoinLinkTarget target)
        {
            link = "";
            target = default;
            if (string.IsNullOrWhiteSpace(endpoint)) return false;
            string host = endpoint.Trim(' ');
            if (host.StartsWith("steam:", StringComparison.OrdinalIgnoreCase)) return false;
            foreach (char c in host)
                if (char.IsWhiteSpace(c) || char.IsControl(c) || c == '"' || c == '\'') return false;

            string fallback = ":" + defaultPort.ToString(CultureInfo.InvariantCulture);
            string raw;
            if (host[0] == '[')
            {
                int end = host.IndexOf(']');
                if (end <= 1 || host.IndexOf('[', 1) >= 0) return false;
                string inside = host.Substring(1, end - 1);
                if (!IPAddress.TryParse(inside, out IPAddress bracketed) ||
                    bracketed.AddressFamily != AddressFamily.InterNetworkV6) return false;
                raw = end == host.Length - 1 ? host + fallback : host;
            }
            else if (host.IndexOf(':') != host.LastIndexOf(':'))
                raw = "[" + host + "]" + fallback;
            else
                raw = host.IndexOf(':') < 0 ? host + fallback : host;

            if (!TryParseServerEndpoint(raw, out target)) return false;
            string canonical = target.Host.IndexOf(':') < 0 ? target.Host : "[" + target.Host + "]";
            link = Token + " " + ServerPrefix + canonical + ":" + target.Port.ToString(CultureInfo.InvariantCulture);
            return true;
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
            => TryParseTarget(connect, out target, out _);

        private static bool TryParseTarget(string connect, out JoinLinkTarget target, out bool advertisesDedicated)
        {
            target = default;
            advertisesDedicated = false;
            connect = TrimQuotes(connect);
            if (string.IsNullOrEmpty(connect)) return false;
            return TryParseTarget(
                connect.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries),
                out target, out advertisesDedicated);
        }

        public static bool TryParseTarget(string[] args, out JoinLinkTarget target)
            => TryParseTarget(args, out target, out _);

        private static bool TryParseTarget(string[] args, out JoinLinkTarget target, out bool advertisesDedicated)
        {
            target = default;
            advertisesDedicated = false;
            if (args == null) return false;

            for (int i = 0; i + 1 < args.Length; i++)
            {
                string token = TrimQuotes(args[i]);
                if (!string.Equals(token, Token, StringComparison.OrdinalIgnoreCase)) continue;
                string value = TrimQuotes(args[i + 1]);
                if (string.IsNullOrEmpty(value)) return false;

                if (value.StartsWith(ServerPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    advertisesDedicated = true;
                    return TryParseServerEndpoint(value.Substring(ServerPrefix.Length), out target);
                }

                if (value.StartsWith(RelayPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    advertisesDedicated = true;
                    return TryParseRelayEndpoint(value.Substring(RelayPrefix.Length), out target);
                }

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

            if (!TryNormalizeLinkHost(ref host)) return false;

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

        private static bool TryParseRelayEndpoint(string raw, out JoinLinkTarget target)
        {
            target = default(JoinLinkTarget);
            raw = TrimQuotes(raw);
            if (string.IsNullOrWhiteSpace(raw)) return false;

            string accountText = raw;
            int virtualPort = 0;
            int colon = raw.IndexOf(':');
            if (colon >= 0)
            {
                if (colon != raw.LastIndexOf(':') || colon == 0 || colon + 1 >= raw.Length) return false;
                accountText = raw.Substring(0, colon);
                string portText = raw.Substring(colon + 1);
                if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out virtualPort) ||
                    virtualPort < 0 || virtualPort > ushort.MaxValue ||
                    portText != virtualPort.ToString(CultureInfo.InvariantCulture))
                    return false;
            }
            if (accountText.Length != 17 || accountText[0] == '0') return false;
            if (!ulong.TryParse(accountText, NumberStyles.None, CultureInfo.InvariantCulture, out ulong host) ||
                host == 0UL || accountText != host.ToString(CultureInfo.InvariantCulture))
                return false;

            target = new JoinLinkTarget
            {
                Kind = JoinLinkTargetKind.EmbeddedRelay,
                HostSteamId = host,
                Port = virtualPort,
            };
            return true;
        }
    }
}

#if !HEADLESS_SERVER
namespace SailwindCoop.Net
{
    // One warm Steam invitation for an explicitly waiting UI/session. Neither accepting an invite
    // in the overlay nor storing its destination starts a connection or grants WorldServer access.
    // Main-thread only, like SteamLink. The receiver closes its window on cancel/menu departure.
    internal sealed class EmbeddedRelayInvitations
    {
        internal sealed class Window
        {
            internal readonly ulong Recipient;
            private readonly Func<bool> _displayScopeCurrent;
            internal bool DisplayOnly => _displayScopeCurrent != null;

            internal Window(ulong recipient, Func<bool> displayScopeCurrent = null)
            { Recipient = recipient; _displayScopeCurrent = displayScopeCurrent; }

            internal bool HasCurrentScope()
            {
                if (!DisplayOnly) return true;
                try { return _displayScopeCurrent(); }
                catch { return false; } // A stale advisory view must not interrupt the Steam callback pump.
            }
        }

        // A displayed destination is not permission to dial. It remains scoped to the same
        // receiver/menu even after the inbox has been consumed and cannot be taken again.
        internal sealed class Review
        {
            internal readonly Window Receiver;
            internal readonly EmbeddedSteamRelayTarget Target;
            internal Review(Window receiver, EmbeddedSteamRelayTarget target)
            { Receiver = receiver; Target = target; }
        }

        private Window _window;
        private EmbeddedSteamRelayTarget _pending;
        private Review _review;
        internal bool IsWaiting => _window != null;

        internal Window Open(ulong recipient)
        {
            Reset();
            if (recipient == 0) return null;
            return _window = new Window(recipient);
        }

        // A preview never takes over a potentially playable receiver and cannot return a join handoff.
        internal Window OpenDisplayOnly(ulong recipient, Func<bool> scopeCurrent)
        {
            if (recipient == 0 || scopeCurrent == null || (_window != null && !_window.DisplayOnly)) return null;
            Reset();
            var window = _window = new Window(recipient, scopeCurrent);
            return IsCurrent(window, recipient) ? window : null;
        }

        internal void Close(Window window)
        {
            if (window != null && ReferenceEquals(window, _window)) Reset();
        }

        internal bool ObserveAccount(ulong recipient)
        {
            var window = _window;
            if (window == null) return false;
            if (recipient == window.Recipient && window.HasCurrentScope()) return ReferenceEquals(window, _window);
            Close(window);
            return false;
        }

        internal bool Capture(ulong recipient, ulong invitingAccount, JoinLinkTarget parsed, ref JoinLinkTarget pendingDedicated)
        {
            if (!ObserveAccount(recipient) || _review != null || parsed.Kind != JoinLinkTargetKind.EmbeddedRelay ||
                invitingAccount == recipient || invitingAccount != parsed.HostSteamId ||
                !EmbeddedSteamRelayTarget.TryCreate(invitingAccount, parsed.Port, out var target))
                return false;
            if (_window.DisplayOnly)
            {
                // Both callback orders preserve a real Dedicated join. A display-only choice
                // cannot hide one that is already queued but not yet seen by the normal menu.
                if (pendingDedicated.Kind == JoinLinkTargetKind.DedicatedServer)
                {
                    Reset();
                    return false;
                }
            }
            else pendingDedicated = default; // Only a receiver that can hand off may supersede.
            _pending = target;
            return true;
        }

        internal bool IsCurrent(Window window, ulong recipient) =>
            window != null && ReferenceEquals(window, _window) && ObserveAccount(recipient);

        internal bool IsCurrentReview(Review review, ulong recipient) =>
            review != null && ReferenceEquals(review, _review) && IsCurrent(review.Receiver, recipient);

        internal bool TryReview(Window window, ulong recipient, out Review review)
        {
            review = null;
            if (window?.DisplayOnly != true || !IsCurrent(window, recipient) || _review != null || !_pending.IsValid) return false;
            _review = review = new Review(window, _pending);
            _pending = default;
            return true;
        }

#if EMBEDDED_HOST_PREVIEW
        // Explicit click on the exact displayed receipt. Ordinary callbacks, refresh and plain TryTake
        // cannot use this handoff. A queued Dedicated invite invalidates the receiver in either order.
        internal bool TryConfirm(Review displayed, ulong recipient, out EmbeddedSteamRelayTarget target)
        {
            target = default;
            if (!IsCurrentReview(displayed, recipient) || !ReferenceEquals(_review, displayed)) return false;
            target = displayed.Target;
            Reset();
            return true;
        }
#endif

        internal bool TryTake(Window window, ulong recipient, out EmbeddedSteamRelayTarget target)
        {
            target = default;
            if (window == null || window.DisplayOnly || !IsCurrent(window, recipient) || !_pending.IsValid) return false;
            target = _pending;
            Reset(); // Continuing/reconnecting belongs to EmbeddedRelayClient, not this inbox.
            return true;
        }

        // A real UDP join cancels a preview even before the first Relay choice or after it was displayed.
        internal void DiscardPending()
        {
            if (_window?.DisplayOnly == true) Reset();
            else _pending = default;
        }

        internal void Reset() { _window = null; _pending = default; _review = null; }
    }
}
#endif
