using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace SailwindCoop.WorldServer
{
    internal static class DirectGuestScope
    {
        internal readonly struct Subnet
        {
            internal readonly IPAddress Address;
            internal readonly int PrefixLength;
            internal Subnet(IPAddress address, int prefixLength) { Address = address; PrefixLength = prefixLength; }
        }

        private static IPAddress Normalize(IPAddress address) => address?.IsIPv4MappedToIPv6 == true ? address.MapToIPv4() : address;

        private static bool Private(byte[] a) => a.Length == 16 ? (a[0] & 0xfe) == 0xfc :
            a[0] == 10 || (a[0] == 172 && (a[1] & 0xf0) == 16) || (a[0] == 192 && a[1] == 168) ||
            (a[0] == 169 && a[1] == 254);

        // A null inventory means that no read has succeeded yet. An empty inventory is authoritative.
        internal static bool IsLocal(IPAddress source, IReadOnlyList<Subnet> adapters)
        {
            source = Normalize(source);
            if (source == null) return false;
            if (IPAddress.IsLoopback(source) || source.IsIPv6LinkLocal) return true;
            var bytes = source.GetAddressBytes();
            if (adapters == null) return Private(bytes);
            foreach (var adapter in adapters)
            {
                var ip = Normalize(adapter.Address);
                if (ip == null || ip.AddressFamily != source.AddressFamily) continue;
                int prefix = adapter.PrefixLength;
                if (adapter.Address.IsIPv4MappedToIPv6 && prefix >= 96) prefix -= 96;
                var network = ip.GetAddressBytes();
                if (prefix <= 0 || prefix > bytes.Length * 8 ||
                    (prefix < 8 && (!Private(network) || !Private(bytes)))) continue;
                int count = prefix >> 3, remainder = prefix & 7, i = 0;
                for (; i < count && network[i] == bytes[i]; i++) { }
                if (i == count && (remainder == 0 || ((network[i] ^ bytes[i]) >> (8 - remainder)) == 0)) return true;
            }
            return false;
        }
    }
}