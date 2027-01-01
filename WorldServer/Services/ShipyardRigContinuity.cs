using System;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // An empty string is not an authoritative bare hull: SE 0.13.1 writes "|0.13.1"
    // even after removing every sail. Keep older, opaque nonempty entries intact too.
    internal static class ShipyardRigContinuity
    {
        internal const string AdapterNeeded = "This world contains saved Shipyard Expansion rigs. Enable Shipyard Expansion before joining.";

        internal static bool HasStoredRig(VesselRecord vessel) =>
            vessel != null && !string.IsNullOrEmpty(vessel.ModRig);

        internal static bool WorldNeedsAdapter(WorldDatabase world)
        {
            foreach (VesselRecord vessel in world.Vessels.Values)
                if (HasStoredRig(vessel)) return true;
            return false;
        }

        internal static bool HasAdapter(WorldClientSession session) =>
            session != null && (session.ModFeatures & ModFeatures.ShipyardExpansion) != 0;

        internal static bool CanSimulate(WorldClientSession session, VesselRecord vessel) =>
            !HasStoredRig(vessel) || HasAdapter(session);

        internal static bool CompleteCapture(VesselRecord vessel, RefitBody order, bool adapterExpected = false) =>
            (order.ModRig?.Length ?? 0) <= RefitBody.MaxModRigChars &&
            (!(adapterExpected || HasStoredRig(vessel)) || !string.IsNullOrEmpty(order.ModRig));

        internal static bool ValidLayout(RefitBody refit)
        {
            int colors = refit.CustomColors?.Length ?? 0;
            if (!Finite(refit.HullDamage) || !Finite(refit.WaterLevel) ||
                (refit.Parts?.Length ?? 0) > VesselManifestDto.MaxParts ||
                colors != 0 && colors < RefitBody.HullColorSlots || colors > VesselManifestDto.MaxColors ||
                (refit.ModRig?.Length ?? 0) > RefitBody.MaxModRigChars ||
                (refit.Sails?.Length ?? 0) > VesselManifestDto.MaxSails) return false;
            foreach (var sail in refit.Sails ?? Array.Empty<NetSailConfiguration>())
                if (sail == null || !Finite(sail.Height) || !Finite(sail.MinAngle) || !Finite(sail.MaxAngle) ||
                    !Finite(sail.Health) || !Finite(sail.ScaleY) || !Finite(sail.ScaleZ)) return false;
            return true;
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        internal static uint NextGeneration(uint current) => current == uint.MaxValue ? 1u : current + 1u;

        // Native 1.0.7 reports 100 rather than the stored health. Hull repairs/cleaning
        // do not repair sails. Only retain it if the entire installed sail configuration
        // still identifies the same rig, never by ordinal or prefab alone.
        internal static bool RetainSailHealth(VesselRecord old, RefitStateMsg order, NetSailConfiguration[] sails)
        {
            if (!(order.Repair || order.Clean) || !HasStoredRig(old) || old.ModRig != order.ModRig ||
                !SameParts(old.PartLayout, order.Parts) || old.Sails == null || sails.Length != old.Sails.Length)
                return false;
            for (int i = 0; i < sails.Length; i++)
            {
                var a = old.Sails[i]; var b = sails[i];
                if (a == null || b == null || a.Prefab != b.Prefab || a.Mast != b.Mast || a.Color != b.Color ||
                    a.Height != b.Height || a.MinAngle != b.MinAngle || a.MaxAngle != b.MaxAngle ||
                    a.ScaleY != b.ScaleY || a.ScaleZ != b.ScaleZ)
                    return false;
            }
            bool changed = false;
            for (int i = 0; i < sails.Length; i++)
            {
                float retained = old.Sails[i].Health;
                if (sails[i].Health == 100f && retained != 100f && !float.IsNaN(retained) && !float.IsInfinity(retained))
                {
                    sails[i].Health = retained;
                    changed = true;
                }
            }
            return changed;
        }

        private static bool SameParts(int[] a, int[] b)
        {
            if ((a?.Length ?? 0) != (b?.Length ?? 0)) return false;
            for (int i = 0; i < (a?.Length ?? 0); i++) if (a[i] != b[i]) return false;
            return true;
        }
    }
}
