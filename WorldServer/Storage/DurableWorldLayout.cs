using System;
using System.IO;
using System.Text;

namespace SailwindCoop.WorldServer
{
    [Flags]
    public enum DurableWorldFeatures : byte
    {
        None = 0,
        RescueV1 = 1,
        // Bit 2 is reserved for the native fixture writer and its independent reader.
    }

    /// <summary>
    /// Required features must be admitted by the reader before replay. Opcode IDs alone are not
    /// a downgrade guard: older replay routers treated unknown extension kinds as optional.
    /// </summary>
    internal static class DurableWorldLayout
    {
        internal const string FeatureSidecar = "wst8_features";
        internal const int MaxMarkerBytes = 256;
        private const string Baseline = "WST8\n";
        private const string Rescue = "DURABLE-RESCUE-1\n";

        internal static byte[] Encode(DurableWorldFeatures features)
        {
            if ((features & ~DurableWorldFeatures.RescueV1) != 0)
                throw new InvalidDataException("Unknown required durable world feature.");
            return Encoding.ASCII.GetBytes(Baseline + ((features & DurableWorldFeatures.RescueV1) != 0 ? Rescue : ""));
        }

        internal static DurableWorldFeatures Decode(byte[] marker)
        {
            string stamp = Encoding.ASCII.GetString(marker ?? Array.Empty<byte>());
            if (stamp == Baseline) return DurableWorldFeatures.None;
            if (stamp == Baseline + Rescue) return DurableWorldFeatures.RescueV1;
            throw new InvalidDataException("Unsupported or damaged required durable world features.");
        }
    }
}
