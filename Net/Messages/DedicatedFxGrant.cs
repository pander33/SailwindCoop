using System;
using System.IO;

namespace SailwindCoop.Net
{
    // Optional trailer on a positive EconomyAuthority grant, after a reliable,
    // ordered market baseline. Older clients only inspect payload[0]. The
    // sidecar already contains these absolute queues; never replay as deltas.
    internal sealed class DedicatedFxGrant
    {
        private const uint Tag = 0x31584645; // EFX1
        private const int Length = 1 + 4 + 8 + 4 + 8 * 8;
        internal readonly ulong Revision;
        internal readonly int Day;
        private readonly double[] _cargo = new double[4], _shops = new double[4];

        private DedicatedFxGrant(ulong revision, int day) { Revision = revision; Day = day; }

        internal static byte[] Encode(ulong revision, int day, double[] cargo, double[] shops)
        {
            if (day < 0 || cargo?.Length != 4 || shops?.Length != 4) return new byte[] { 1 };
            using (var stream = new MemoryStream(Length))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write((byte)1);
                writer.Write(Tag);
                writer.Write(revision);
                writer.Write(day);
                foreach (var values in new[] { cargo, shops })
                    foreach (var value in values)
                    {
                        if (!Finite(value)) return new byte[] { 1 };
                        writer.Write(value);
                    }
                return stream.ToArray();
            }
        }

        internal static DedicatedFxGrant Read(byte[] payload)
        {
            if (payload?.Length != Length || payload[0] != 1) return null;
            using (var reader = new BinaryReader(new MemoryStream(payload, false)))
            {
                reader.ReadByte();
                if (reader.ReadUInt32() != Tag) return null;
                var grant = new DedicatedFxGrant(reader.ReadUInt64(), reader.ReadInt32());
                if (grant.Day < 0) return null;
                foreach (var values in new[] { grant._cargo, grant._shops })
                    for (int i = 0; i < values.Length; i++)
                    {
                        values[i] = reader.ReadDouble();
                        if (!Finite(values[i])) return null;
                    }
                return grant;
            }
        }

        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        // Only deltas ordered after the grant or local deltas not yet acknowledged
        // can be added while waiting for EO to initialize its native arrays.
        internal bool Overlay(double[] cargo, double[] shops)
        {
            int nc = cargo?.Length ?? 0, ns = shops?.Length ?? 0;
            if (nc > 4 || ns > 4) return false;
            for (int i = 0; i < nc; i++) if (!Finite(_cargo[i] + cargo[i])) return false;
            for (int i = 0; i < ns; i++) if (!Finite(_shops[i] + shops[i])) return false;
            for (int i = 0; i < nc; i++) _cargo[i] += cargo[i];
            for (int i = 0; i < ns; i++) _shops[i] += shops[i];
            return true;
        }

        internal bool Replace(int day, double[] cargo, double[] shops)
        {
            if (day != Day || cargo?.Length != 4 || shops?.Length != 4 || ReferenceEquals(cargo, shops)) return false;
            Array.Copy(_cargo, cargo, 4);
            Array.Copy(_shops, shops, 4);
            return true;
        }
    }
}
