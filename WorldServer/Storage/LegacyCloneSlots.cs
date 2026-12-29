using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Clones made before protocol 154 sit at 1000..9999, where ship mods place their own hulls.
    // Items and Mod API state name a ship by VesselId; only the links below name it by slot.
    internal static class LegacyCloneSlots
    {
        internal static bool IsLegacy(VesselRecord vessel) =>
            vessel != null && vessel.IsDynamicClone && vessel.BoatIndex < BoatSlots.CloneStart;

        internal static bool CanMove(WorldDatabase db) =>
            db.Vessels.Values.Any(IsLegacy) && db.AllocateClonedBoatIndex() != 0;

        // Runs after WAL replay and before a checkpoint, so no saved operation keeps an old slot.
        internal static Dictionary<ushort, ushort> Move(WorldDatabase db)
        {
            var moved = new Dictionary<ushort, ushort>();
            foreach (var vessel in db.Vessels.Values.Where(IsLegacy).OrderBy(v => v.BoatIndex).ToArray())
            {
                ushort slot = db.AllocateClonedBoatIndex();
                if (slot == 0) break; // No free block: the rest keep working where they are.
                if (db.VesselByBoatIndex.TryGetValue(vessel.BoatIndex, out Guid mapped) && mapped == vessel.VesselId)
                    db.VesselByBoatIndex.Remove(vessel.BoatIndex);
                moved[vessel.BoatIndex] = slot;
                vessel.BoatIndex = slot;
                db.VesselByBoatIndex[slot] = vessel.VesselId;
            }
            if (moved.Count == 0) return moved;

            foreach (var vessel in db.Vessels.Values)
                foreach (var mooring in vessel.Moorings)
                    if (mooring != null && mooring.IsVesselTarget && moved.TryGetValue(mooring.TargetBoatIndex, out ushort target))
                        mooring.TargetBoatIndex = target;

            foreach (var player in db.Players.Values)
                if (moved.TryGetValue(player.SupportBoatIndex, out ushort support))
                    player.SupportBoatIndex = support;

            foreach (var item in db.Items.Values)
            {
                item.SceneKey = MoveParent(item.SceneKey, moved);
                item.LastConfirmedSceneKey = MoveParent(item.LastConfirmedSceneKey, moved);
                if (item.NativeWall is NativeWallMountMark mark && moved.TryGetValue(mark.Boat, out ushort hull))
                    item.NativeWall = new NativeWallMountMark(mark.Frame, mark.Vessel, mark.Generation, mark.Item,
                        mark.Prefab, mark.MountedLifecycle, hull, mark.HullPrefab);
            }

            foreach (string key in db.Sidecars.Keys.Where(k => k.StartsWith(RentalLease.Prefix, StringComparison.Ordinal)).ToArray())
            {
                var lease = RentalLease.Decode(db.Sidecars[key]);
                if (!moved.TryGetValue(lease.Boat, out ushort rented)) continue;
                lease.Boat = rented;
                db.Sidecars[key] = lease.Encode();
            }
            return moved;
        }

        // An imported item can stand on a ship only through "parent:<slot>" in its scene key.
        private static string MoveParent(string key, Dictionary<ushort, ushort> moved)
        {
            const string parent = "parent:";
            if (string.IsNullOrEmpty(key) || key.IndexOf(parent, StringComparison.Ordinal) < 0) return key;
            string[] parts = key.Split(';');
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i].Trim();
                if (part.StartsWith(parent, StringComparison.Ordinal) &&
                    ushort.TryParse(part.Substring(parent.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort slot) &&
                    moved.TryGetValue(slot, out ushort target))
                    parts[i] = parent + target.ToString(CultureInfo.InvariantCulture);
            }
            return string.Join(";", parts);
        }
    }
}
