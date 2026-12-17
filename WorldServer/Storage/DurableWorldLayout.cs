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
        NativeLampSocketsV1 = 2,
        RescueNativeEffectsV1 = 4,
        NativeWallsV1 = 8,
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
        private const string NativeLampSockets = "NATIVE-LAMP-SOCKETS-1\n";
        private const string RescueEffects = "DURABLE-RESCUE-NATIVE-EFFECTS-1\n";
        private const string NativeWalls = "NATIVE-WALLS-1\n";
        private const DurableWorldFeatures Known = DurableWorldFeatures.RescueV1 |
            DurableWorldFeatures.NativeLampSocketsV1 | DurableWorldFeatures.RescueNativeEffectsV1 |
            DurableWorldFeatures.NativeWallsV1;

        internal static byte[] Encode(DurableWorldFeatures features)
        {
            if ((features & ~Known) != 0 ||
                ((features & DurableWorldFeatures.NativeWallsV1) != 0 &&
                 (features & DurableWorldFeatures.NativeLampSocketsV1) == 0) || ((features & DurableWorldFeatures.RescueNativeEffectsV1) != 0 &&
                (features & DurableWorldFeatures.RescueV1) == 0))
                throw new InvalidDataException("Unknown or incomplete required durable world feature.");
            return Encoding.ASCII.GetBytes(Baseline +
                ((features & DurableWorldFeatures.RescueV1) != 0 ? Rescue : "") +
                ((features & DurableWorldFeatures.NativeLampSocketsV1) != 0 ? NativeLampSockets : "") +
                ((features & DurableWorldFeatures.RescueNativeEffectsV1) != 0 ? RescueEffects : "") +
                ((features & DurableWorldFeatures.NativeWallsV1) != 0 ? NativeWalls : ""));
        }

        internal static DurableWorldFeatures Decode(byte[] marker)
        {
            string stamp = Encoding.ASCII.GetString(marker ?? Array.Empty<byte>());
            if (stamp == Baseline) return DurableWorldFeatures.None;
            if (stamp == Baseline + Rescue) return DurableWorldFeatures.RescueV1;
            if (stamp == Baseline + NativeLampSockets) return DurableWorldFeatures.NativeLampSocketsV1;
            if (stamp == Baseline + Rescue + NativeLampSockets)
                return DurableWorldFeatures.RescueV1 | DurableWorldFeatures.NativeLampSocketsV1;
            if (stamp == Baseline + Rescue + RescueEffects)
                return DurableWorldFeatures.RescueV1 | DurableWorldFeatures.RescueNativeEffectsV1;
            if (stamp == Baseline + Rescue + NativeLampSockets + RescueEffects)
                return Known & ~DurableWorldFeatures.NativeWallsV1;
            if (stamp == Baseline + NativeLampSockets + NativeWalls)
                return DurableWorldFeatures.NativeLampSocketsV1 | DurableWorldFeatures.NativeWallsV1;
            if (stamp == Baseline + Rescue + NativeLampSockets + NativeWalls)
                return Known & ~DurableWorldFeatures.RescueNativeEffectsV1;
            if (stamp == Baseline + Rescue + NativeLampSockets + RescueEffects + NativeWalls) return Known;
            throw new InvalidDataException("Unsupported or damaged required durable world features.");
        }
    }
}
