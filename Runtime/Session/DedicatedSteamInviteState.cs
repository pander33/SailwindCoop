using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    // One authenticated connection, not a server bookmark. A reconnect always creates a new snapshot.
    internal sealed class DedicatedSteamInviteSnapshot
    {
        internal readonly string Connect;
        internal DedicatedSteamInviteSnapshot(string connect) => Connect = connect;
    }

    /// <summary>Session-scoped invitation and Rich Presence retry policy, independent of Unity and Steam.</summary>
    internal sealed class DedicatedSteamInviteState
    {
        // Steam's string buffer is 256 bytes including the terminating NUL.
        private const int SteamStringBytes = 256;
        private const int MaxInitAttempts = 4;
        private const float PublishRetrySeconds = 5f;
        private int _initAttempts;
        private float _nextInitAt;
        private float _nextPublishAt;
        private float _nextExplicitRetryAt;
        private bool _published;

        internal DedicatedSteamInviteSnapshot Current { get; private set; }

        internal void Arm(bool allowed, string publicEndpoint, int port, int protocol)
        {
            if (Current != null)
                throw new InvalidOperationException("Release the previous Steam invitation before rearming.");
            if (!allowed || !TryFormatPublicConnect(publicEndpoint, port, protocol, out string connect))
                return;
            Current = new DedicatedSteamInviteSnapshot(connect);
            _initAttempts = 0;
            _nextInitAt = _nextPublishAt = _nextExplicitRetryAt = 0f;
            _published = false;
        }

        internal void Release(Action<DedicatedSteamInviteSnapshot> clear)
        {
            DedicatedSteamInviteSnapshot previous = Current;
            Current = null;
            if (previous != null) clear(previous);
        }

        internal bool IsCurrent(DedicatedSteamInviteSnapshot snapshot) =>
            snapshot != null && ReferenceEquals(snapshot, Current);

        internal bool RetryInit(float now)
        {
            if (Current == null || now < _nextExplicitRetryAt) return false;
            _nextExplicitRetryAt = now + PublishRetrySeconds;
            _initAttempts = 0;
            _nextInitAt = now;
            return true;
        }

        internal bool Tick(float now, bool steamReady, Func<bool> ensureSteam, Func<DedicatedSteamInviteSnapshot, bool> publish)
        {
            if (Current == null) return false;
            if (!steamReady)
            {
                _published = false;
                if (_initAttempts >= MaxInitAttempts || now < _nextInitAt) return false;
                _nextInitAt = now + (2f * (1 << _initAttempts));
                _initAttempts++;
                if (!ensureSteam()) return false;
            }
            if (!_published && now >= _nextPublishAt)
            {
                _nextPublishAt = now + PublishRetrySeconds;
                _published = publish(Current);
            }
            return true;
        }

        internal static bool TryFormatPublicConnect(string endpoint, int defaultPort, int protocol, out string connect)
        {
            connect = "";
            if (string.IsNullOrWhiteSpace(endpoint)) return false;
            string host = endpoint.Trim(' ');
            foreach (char c in host)
            {
                if (char.IsWhiteSpace(c) || char.IsControl(c) || c == '"' || c == '\'') return false;
            }
            // The documented setting is a hostname/IP without a port, but allow an exact port
            // override if an operator uses one. Reject malformed ports rather than guessing.
            string raw;
            if (host.StartsWith("[", StringComparison.Ordinal))
            {
                int end = host.IndexOf(']');
                if (end < 0 || !IPAddress.TryParse(host.Substring(1, end - 1), out IPAddress bracketed) ||
                    bracketed.AddressFamily != AddressFamily.InterNetworkV6)
                    return false;
                raw = end == host.Length - 1 ? host + ":" + defaultPort : host;
            }
            else if (host.IndexOf(':') != host.LastIndexOf(':'))
            {
                raw = "[" + host + "]:" + defaultPort;
            }
            else
            {
                raw = host.IndexOf(':') < 0 ? host + ":" + defaultPort : host;
            }
            if (!SteamJoinLink.TryParseTarget(SteamJoinLink.Token + " srv:" + raw, out JoinLinkTarget parsed) ||
                parsed.Kind != JoinLinkTargetKind.DedicatedServer || !IsPublicHost(parsed.Host))
                return false;

            string canonical = SteamJoinLink.FormatServer(parsed.Host, parsed.Port);
            // The dedicated marker carries the same address for older friend-list readers.
            if (Encoding.UTF8.GetByteCount(protocol + "|srv:" + canonical) >= SteamStringBytes)
                return false;
            connect = canonical;
            return true;
        }

        private static bool IsPublicHost(string host)
        {
            if (!IPAddress.TryParse(host, out IPAddress ip))
            {
                // Reachability and DNS are left to the client. Never fall back to a
                // private connected address or advertise an explicitly local name.
                string name = host.TrimEnd('.');
                return name.IndexOf('.') >= 0 &&
                       !name.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) &&
                       !name.EndsWith(".local", StringComparison.OrdinalIgnoreCase) &&
                       !name.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) &&
                       !name.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase);
            }

            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip)) return false;
            byte[] b = ip.GetAddressBytes();
            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                // Conservatively require a global-unicast literal, never a scoped IPv6 address.
                return ip.ScopeId == 0 && (b[0] & 0xE0) == 0x20;
            }
            if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
            return b[0] != 0 && b[0] != 10 && b[0] < 224 &&
                   !(b[0] == 100 && (b[1] & 0xC0) == 0x40) &&
                   !(b[0] == 169 && b[1] == 254) &&
                   !(b[0] == 172 && (b[1] & 0xF0) == 16) &&
                   !(b[0] == 192 && b[1] == 168);
        }
    }

    /// <summary>Tracks the source of the shared Steam keys. Only the current owner can clear them.</summary>
    internal sealed class DedicatedSteamPresenceLease
    {
        private object _owner;

        internal bool HasOwner => _owner != null;
        internal bool ClearPending { get; private set; }

        internal void Claim(object owner)
        {
            _owner = owner;
            ClearPending = false;
        }

        internal bool Release(object owner)
        {
            if (owner == null || !ReferenceEquals(_owner, owner)) return false;
            ClearPending = true;
            return true;
        }

        internal void Invalidate() => Claim(null);
    }
}
