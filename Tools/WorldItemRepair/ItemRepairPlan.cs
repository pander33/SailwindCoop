using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Tools
{
    /// <summary>
    /// Finds what the 0.20.2 deck cache bug left in a world. That version gave every item on a deck a new
    /// number when the ship was unloaded and came back, so contents stayed in crates that no longer exist,
    /// some items were saved twice, and hook links point to items that are gone.
    /// Reads only. Every correction is an ordinary admin operation, see Program.
    /// </summary>
    internal sealed class ItemRepairPlan
    {
        internal const float SamePlace = .15f, SameCrate = .5f, SameAngle = 5f;
        // The highest shore item of the surveyed live world stood at 45 m.
        internal const float Sky = 300f;

        internal sealed class Move
        {
            internal uint Item, Crate;      // Crate 0: to a deck, or ashore when Vessel is empty
            internal Guid Vessel;
            internal int Port = -1;
            internal string Why;
        }

        internal readonly List<Move> Moves = new List<Move>();
        /// <summary>The copy to throw away and the original that stays.</summary>
        internal readonly List<KeyValuePair<uint, uint>> Duplicates = new List<KeyValuePair<uint, uint>>();
        /// <summary>Releasing these numbers from their hooks drops only links that cannot be right.</summary>
        internal readonly List<uint> Unhook = new List<uint>();
        internal readonly List<string> Notes = new List<string>();

        internal static ItemRepairPlan Build(WorldDatabase db)
        {
            var plan = new ItemRepairPlan();
            var live = db.Items.Values.Where(i => i != null && i.Placement != ItemPlacementKind.Tombstone).OrderBy(i => i.ItemId).ToList();
            var filled = new HashSet<uint>(live.Where(i => i.ParentItemId != 0).Select(i => i.ParentItemId));
            var bonds = ReadBonds(db);

            // Contents first: a crate that gets its contents back is no longer an empty copy.
            foreach (var group in live.Where(i => i.Placement == ItemPlacementKind.Container && i.ParentItemId != 0 && !Alive(db, i.ParentItemId))
                .GroupBy(i => i.ParentItemId))
            {
                db.Items.TryGetValue(group.Key, out var dead);
                var spare = dead == null ? new List<ItemRecord>() : live.Where(i => i.PrefabIndex == dead.PrefabIndex && i.ParentItemId == 0 &&
                    i.Placement == dead.PlacementBefore() && i.VesselId == dead.VesselId && !filled.Contains(i.ItemId) &&
                    (i.LocalPos - dead.LocalPos).magnitude < SameCrate).OrderBy(i => (i.LocalPos - dead.LocalPos).sqrMagnitude).ToList();
                uint crate = spare.Count > 0 ? spare[0].ItemId : 0u;
                if (crate != 0) filled.Add(crate);
                else plan.Notes.Add($"no replacement for crate {group.Key}: its contents go to the deck or the nearest pier");
                Guid vessel = dead?.VesselId ?? group.First().VesselId;
                foreach (var item in group)
                    plan.Moves.Add(crate != 0
                        ? new Move { Item = item.ItemId, Crate = crate, Why = "contents of deleted crate " + group.Key }
                        : Loose(db, item, vessel, dead?.LocalPos ?? item.LocalPos, "contents of deleted crate " + group.Key));
            }

            foreach (var deck in live.Where(i => i.Placement == ItemPlacementKind.VesselDeck && i.ParentItemId == 0).GroupBy(i => (i.VesselId, i.PrefabIndex)))
            {
                var left = deck.ToList();
                for (int a = 0; a < left.Count; a++)
                    for (int b = left.Count - 1; b > a; b--)
                    {
                        if ((left[a].LocalPos - left[b].LocalPos).magnitude >= SamePlace || Quaternion.Angle(left[a].LocalRot, left[b].LocalRot) >= SameAngle) continue;
                        ItemRecord x = left[a], y = left[b];
                        // The bug created the copy as nobody's item. What belongs to somebody or to a mission stays.
                        ItemRecord copy = Nobodys(x) != Nobodys(y) ? (Nobodys(x) ? x : y) : !Nobodys(x) ? null
                            : x.ItemRevision != y.ItemRevision ? (x.ItemRevision < y.ItemRevision ? x : y) : y;
                        if (copy == null || filled.Contains(copy.ItemId))
                        {
                            plan.Notes.Add($"left alone: {x.ItemId} and {y.ItemId} (item {x.PrefabIndex}) are in one place, but neither is certainly a copy");
                            continue;
                        }
                        plan.Duplicates.Add(new KeyValuePair<uint, uint>(copy.ItemId, copy == x ? y.ItemId : x.ItemId));
                        left.Remove(copy);
                        if (copy == x) { a--; break; }
                    }
            }

            foreach (var item in live.Where(i => i.Placement == ItemPlacementKind.WorldShore && i.ParentItemId == 0 && i.LocalPos.y > Sky))
            {
                // A tool torn off its hook goes back to the ship of the hook.
                var hook = bonds.Where(b => b.Item == item.ItemId && Alive(db, b.Hook)).Select(b => db.Items[b.Hook]).FirstOrDefault();
                plan.Moves.Add(Loose(db, item, hook?.VesselId ?? Guid.Empty, item.LocalPos, $"{item.LocalPos.y:0} m above the sea"));
            }

            foreach (var bond in bonds)
            {
                bool hook = Alive(db, bond.Hook), item = Alive(db, bond.Item);
                // Release by the dead number; a dead number never holds a second, valid link.
                if (!hook) plan.Unhook.Add(bond.Hook);
                else if (!item) plan.Unhook.Add(bond.Item);
                else if (db.Items[bond.Hook].VesselId != db.Items[bond.Item].VesselId) plan.Unhook.Add(bond.Item);
            }
            return plan;
        }

        private static bool Alive(WorldDatabase db, uint id) =>
            db.Items.TryGetValue(id, out var item) && item != null && item.Placement != ItemPlacementKind.Tombstone;

        private static bool Nobodys(ItemRecord i) => i.AccessMode == ItemAccessMode.Public && i.OwnerPlayerId == Guid.Empty &&
            i.OwnerCrewId == Guid.Empty && i.MissionIndex < 0;

        private static Move Loose(WorldDatabase db, ItemRecord item, Guid vessel, Vector3 at, string why)
        {
            if (vessel != Guid.Empty && db.Vessels.TryGetValue(vessel, out var ship) && ship != null)
            {
                if (!ship.IsStored) return new Move { Item = item.ItemId, Vessel = vessel, Why = why };
                at = ship.RealPos;
            }
            return new Move
            {
                Item = item.ItemId, Why = why,
                Port = WorldPortCatalog.Ports.OrderBy(p => (p.X - at.x) * (p.X - at.x) + (p.Z - at.z) * (p.Z - at.z)).First().PortIndex
            };
        }

        internal struct Bond { internal uint Hook, Item; }

        // ServerModCompatCoordinator.SaveHooks: magic, count, then one row per link.
        internal static List<Bond> ReadBonds(WorldDatabase db)
        {
            var bonds = new List<Bond>();
            if (!db.Sidecars.TryGetValue(ServerModCompatCoordinator.SidecarHooksHangMore, out byte[] blob) || blob == null) return bonds;
            using (var r = new BinaryReader(new MemoryStream(blob, false)))
            {
                r.ReadUInt32();
                for (int left = r.ReadInt32(); left > 0; left--)
                {
                    byte kind = r.ReadByte(); r.ReadBoolean(); r.ReadUInt16();
                    int hook = r.ReadInt32(); r.ReadInt32();
                    int item = r.ReadInt32(); r.ReadInt32();
                    if (kind == (byte)SailwindCoop.Net.HookAttachmentKind.Item) bonds.Add(new Bond { Hook = (uint)hook, Item = (uint)item });
                }
            }
            return bonds;
        }
    }

    internal static class DeadItem
    {
        // A despawn keeps the last place of an item, only its kind of placement is overwritten.
        internal static ItemPlacementKind PlacementBefore(this ItemRecord dead) =>
            dead.VesselId != Guid.Empty ? ItemPlacementKind.VesselDeck : ItemPlacementKind.WorldShore;
    }
}
