using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    internal enum KemySinkInput : byte { Click = 1, LookedKettle = 2 }
    internal enum KemySinkVessel : byte { Bottle, Kettle, Soup }

    /// <summary>The native 1.8.0 sink routes, evaluated on the host's two current vessels.</summary>
    internal static class KemySinkTransfer
    {
        internal const float CabinetCapacity = 60f;
        internal const int Water = 1;
        private const int LastNativeLiquid = 13; // LiquidType.whiteTea, Sailwind 1.0.5
        internal static bool IsSinkPrefab(int prefab) => prefab == 488 || prefab == 496 || prefab == 497;
        internal static bool EligibleRevisions(uint expectedSink, uint expectedHeld, uint currentSink, uint currentHeld) =>
            expectedSink != 0 && expectedHeld != 0 && expectedSink == currentSink && expectedHeld == currentHeld;

        // Both Harmony entry points are called for one physical click. Do not coalesce
        // different pairs or later legitimate inputs, or key on the entry point itself.
        internal sealed class FrameInputs
        {
            private int _frame = -1;
            private readonly HashSet<long> _pairs = new HashSet<long>();

            internal bool Take(int frame, int sink, int held)
            {
                if (frame != _frame) { _pairs.Clear(); _frame = frame; }
                return _pairs.Add(((long)sink << 32) | (uint)held);
            }
        }

        internal readonly struct Contents
        {
            internal readonly float Volume, Capacity, Heat;
            internal readonly int Liquid;
            internal Contents(float volume, float capacity, int liquid = 0, float heat = 0)
            { Volume = volume; Capacity = capacity; Liquid = liquid; Heat = heat; }
        }

        internal readonly struct Pair
        {
            internal readonly Contents Sink, Held;
            internal Pair(Contents sink, Contents held) { Sink = sink; Held = held; }
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private static bool Valid(Contents value) =>
            Finite(value.Volume) && Finite(value.Capacity) && Finite(value.Heat) &&
            value.Capacity > 0f && value.Volume >= 0f && value.Volume <= value.Capacity &&
            value.Liquid >= 0 && value.Liquid <= LastNativeLiquid &&
            (value.Volume == 0f || value.Liquid != 0);

        private static bool CanReceive(Contents to, Contents from) =>
            to.Volume < to.Capacity && from.Volume > 0f &&
            (to.Volume == 0f || to.Liquid == from.Liquid);

        internal static bool TryPlan(Contents sink, Contents held, KemySinkVessel vessel, KemySinkInput input,
            out Pair result)
        {
            result = default(Pair);
            if (sink.Capacity != CabinetCapacity || !Valid(sink) || !Valid(held) ||
                (input != KemySinkInput.Click && input != KemySinkInput.LookedKettle) ||
                (input == KemySinkInput.LookedKettle && vessel != KemySinkVessel.Kettle)) return false;

            if (vessel == KemySinkVessel.Bottle)
            {
                // With a bottle/mug/keg, native click first tries to deposit. If the
                // cabinet has no space, it can instead top up the held bottle.
                if (CanReceive(sink, held))
                {
                    float moved = Math.Min(held.Volume, sink.Capacity - sink.Volume);
                    float remaining = held.Volume - moved;
                    result = new Pair(new Contents(sink.Volume + moved, sink.Capacity, held.Liquid),
                        new Contents(remaining, held.Capacity, remaining == 0f ? 0 : held.Liquid));
                    return true;
                }
                if (!CanReceive(held, sink)) return false;
                result = Take(sink, held, Math.Min(sink.Volume, held.Capacity - held.Volume), held.Heat);
                return true;
            }

            // Pots never deposit or receive other drinks. Native FillWater has whole free units,
            // not a rounded target; the available quantity may itself be fractional.
            if ((vessel != KemySinkVessel.Kettle && vessel != KemySinkVessel.Soup) ||
                sink.Liquid != Water || !CanReceive(held, sink)) return false;
            float poured = Math.Min(sink.Volume, (float)Math.Floor(held.Capacity - held.Volume));
            if (poured <= 0f) return false;
            float heat = vessel == KemySinkVessel.Kettle
                ? held.Heat - held.Heat * (poured / held.Capacity)
                : held.Heat;
            result = Take(sink, held, poured, heat);
            return true;
        }

        private static Pair Take(Contents sink, Contents held, float amount, float heat)
        {
            float remaining = sink.Volume - amount;
            return new Pair(new Contents(remaining, sink.Capacity, remaining == 0f ? 0 : sink.Liquid),
                new Contents(held.Volume + amount, held.Capacity, sink.Liquid, heat));
        }
    }
}
