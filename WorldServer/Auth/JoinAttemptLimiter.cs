using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace SailwindCoop.WorldServer
{
    // Counts wrong secrets per client address (IPv6 per /64). Loopback is exempt: Embedded guests
    // over Steam Relay all arrive from it. Used from the server tick only.
    internal sealed class JoinAttemptLimiter
    {
        internal const int MaxFailures = 5;
        internal const long WindowMs = 600000;
        internal const int MaxTracked = 4096;
        internal const string BlockedText = "Too many failed attempts from this address. Try again in 10 minutes.";

        private struct Record
        {
            public long StartedAtMs;
            public int Failures;
        }

        private readonly Dictionary<string, Record> _records = new Dictionary<string, Record>();

        internal bool IsBlocked(string endpoint, long nowMs) =>
            TryGetKey(endpoint, out string key) && _records.TryGetValue(key, out Record record) &&
            nowMs - record.StartedAtMs < WindowMs && record.Failures >= MaxFailures;

        internal void RecordFailure(string endpoint, long nowMs)
        {
            if (!TryGetKey(endpoint, out string key)) return;
            bool known = _records.TryGetValue(key, out Record record);
            if (!known && _records.Count >= MaxTracked) RemoveOldest();
            if (!known || nowMs - record.StartedAtMs >= WindowMs)
                record = new Record { StartedAtMs = nowMs };
            record.Failures++;
            _records[key] = record;
        }

        internal void RecordSuccess(string endpoint)
        {
            if (TryGetKey(endpoint, out string key)) _records.Remove(key);
        }

        private void RemoveOldest()
        {
            string oldest = null;
            long startedAt = long.MaxValue;
            foreach (var pair in _records)
            {
                if (pair.Value.StartedAtMs >= startedAt) continue;
                startedAt = pair.Value.StartedAtMs;
                oldest = pair.Key;
            }
            if (oldest != null) _records.Remove(oldest);
        }

        // The address without its port. False for loopback, which is never limited.
        internal static bool TryGetKey(string endpoint, out string key)
        {
            key = null;
            if (string.IsNullOrWhiteSpace(endpoint) || WorldServerHost.IsLoopbackEndpoint(endpoint)) return false;
            string host = endpoint.Trim();
            if (host[0] == '[')
            {
                int close = host.IndexOf(']');
                host = close > 0 ? host.Substring(1, close - 1) : host;
            }
            else
            {
                int colon = host.IndexOf(':');
                if (colon > 0 && colon == host.LastIndexOf(':')) host = host.Substring(0, colon);
            }
            if (!IPAddress.TryParse(host, out IPAddress ip))
            {
                key = host;
                return true;
            }
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                byte[] bytes = ip.GetAddressBytes();
                for (int i = 8; i < bytes.Length; i++) bytes[i] = 0;
                ip = new IPAddress(bytes);
            }
            key = ip.ToString();
            return true;
        }
    }
}
