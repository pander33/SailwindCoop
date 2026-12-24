using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // One instance per bound host. The owner tick schedules at most one read; no timers keep a stopped host alive.
    internal sealed class EmbeddedDirectGuestSources
    {
        private readonly Func<DirectGuestScope.Subnet[]> _read;
        private readonly Func<long> _now;
        private readonly Action<string> _log;
        private DirectGuestScope.Subnet[] _snapshot;
        private long _nextRead;
        private int _reading;
        private readonly Dictionary<IPAddress,long> _logged = new Dictionary<IPAddress,long>();
        internal bool InternetOpen { get; set; }
        internal bool HasSnapshot => Volatile.Read(ref _snapshot) != null;
        internal bool IsRefreshing => Volatile.Read(ref _reading) != 0;

        internal EmbeddedDirectGuestSources(Func<DirectGuestScope.Subnet[]> read, Func<long> now, Action<string> log)
        { _read = read; _now = now; _log = log; }

        internal static EmbeddedDirectGuestSources Create(Action<string> log) =>
            new EmbeddedDirectGuestSources(ReadAdapters, () => (long)(Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency)), log);

        internal void Refresh()
        {
            long now = _now();
            if (now < _nextRead || Interlocked.CompareExchange(ref _reading, 1, 0) != 0) return;
            _nextRead = now + 30000;
            Task.Run(() =>
            {
                try { var next = _read(); if (next != null) Volatile.Write(ref _snapshot, next); }
                catch (Exception) { /* Keep the last complete snapshot on failure. */ }
                finally { Volatile.Write(ref _reading, 0); }
            });
        }

        internal bool Classify(IPAddress address, int port, out EmbeddedGuestAdmission.GuestTransportLease lease)
        {
            lease = default;
            if (address == null || port <= 0 || port > ushort.MaxValue) return false;
            var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            bool Allowed() => InternetOpen || DirectGuestScope.IsLocal(ip, Volatile.Read(ref _snapshot)) || Refused(ip);
            if (!Allowed()) return false;
            lease = new EmbeddedGuestAdmission.GuestTransportLease(false, Allowed, Allowed);
            return true;
        }

        private bool Refused(IPAddress address)
        {
            long now = _now();
            if (_logged.TryGetValue(address, out var until) && now < until) return false;
            if (_logged.Count >= 256)
            {
                var expired = new List<IPAddress>();
                foreach (var e in _logged) if (now >= e.Value) expired.Add(e.Key);
                foreach (var e in expired) _logged.Remove(e);
                if (_logged.Count >= 256) return false; // Floods cannot displace live limits or grow memory.
            }
            _logged[address] = now + 60000;
            byte[] bytes = address.GetAddressBytes();
            string masked = bytes.Length == 4 ? bytes[0] + "." + bytes[1] + "." + bytes[2] + ".x" :
                string.Format("{0:x2}{1:x2}:{2:x2}{3:x2}:{4:x2}{5:x2}:…", bytes[0],bytes[1],bytes[2],bytes[3],bytes[4],bytes[5]);
            _log?.Invoke("Direct guest refused: " + masked + " (internet access is closed).");
            return false;
        }

        private static DirectGuestScope.Subnet[] ReadAdapters()
        {
            var list = new List<DirectGuestScope.Subnet>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                var props = nic.GetIPProperties();
                foreach (var info in props.UnicastAddresses)
                {
                    var ip = info.Address;
                    if (IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal) continue;
                    int bits;
                    if (ip.AddressFamily == AddressFamily.InterNetwork)
                    {
                        var mask = info.IPv4Mask;
                        if (mask == null) continue;
                        bits = MaskBits(mask.GetAddressBytes());
                    }
                    else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
                        bits = PrefixV6(info, props);
                    else continue;
                    if (bits > 0) list.Add(new DirectGuestScope.Subnet(ip, bits));
                }
            }
            return list.ToArray();
        }

        private static int MaskBits(byte[] mask)
        {
            int bits = 0; bool zero = false;
            foreach (byte value in mask)
                for (int bit = 7; bit >= 0; bit--)
                    if ((value & (1 << bit)) == 0) zero = true;
                    else if (zero) return -1;
                    else bits++;
            return bits;
        }

        // net46 does not expose PrefixLength. Use the OS unicast row on Windows (also on Unity Mono).
        [StructLayout(LayoutKind.Explicit, Size = 80)]
        private struct UnicastRow
        {
            [FieldOffset(0)] public ushort Family;
            [FieldOffset(8)] public ulong First;
            [FieldOffset(16)] public ulong Second;
            [FieldOffset(24)] public uint ScopeId;
            [FieldOffset(40)] public uint IfIndex;
            [FieldOffset(60)] public byte OnLinkPrefixLength;
        }
        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern uint GetUnicastIpAddressEntry(ref UnicastRow row);

        private static int PrefixV6(UnicastIPAddressInformation info, IPInterfaceProperties props)
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
            {
                var length = typeof(UnicastIPAddressInformation).GetProperty("PrefixLength", BindingFlags.Public | BindingFlags.Instance);
                if (length == null) throw new NotSupportedException("No IPv6 prefix provider.");
                return (int)length.GetValue(info, null);
            }
            var ip = info.Address; var bytes = ip.GetAddressBytes();
            var row = new UnicastRow { Family = 23, First = BitConverter.ToUInt64(bytes, 0), Second = BitConverter.ToUInt64(bytes, 8),
                ScopeId = (uint)ip.ScopeId, IfIndex = (uint)props.GetIPv6Properties().Index };
            var error = GetUnicastIpAddressEntry(ref row);
            if (error != 0) throw new NetworkInformationException((int)error);
            return row.OnLinkPrefixLength;
        }
    }
}