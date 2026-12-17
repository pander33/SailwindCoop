using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SailwindCoop.WorldServer
{
    internal enum NativeSocketKind : byte { None, VanillaLamp }
    internal enum NativeLampSocketAction : byte { AttachFromHand = 1, DetachToHand = 2 }

    // Only the canonical IDs and version witnesses are represented here. The
    // session adapter must authenticate the actor and exact applied vessel
    // lease before asking for a plan. The native joint cannot mint world IDs.
    internal readonly struct NativeLampSocketChange
    {
        internal readonly NativeLampSocketAction Action;
        internal readonly Guid Vessel;
        internal readonly uint Generation, Item, Hook, ItemRevision, HookRevision, ItemLife, HookLife;
        internal readonly int ItemPrefab, HookPrefab;
        internal const byte Format = 1;
        internal const int EncodedLength = 54;

        internal NativeLampSocketChange(NativeLampSocketAction action, Guid vessel, uint generation,
            uint item, int itemPrefab, uint itemRevision, uint itemLife,
            uint hook, int hookPrefab, uint hookRevision, uint hookLife)
        {
            Action = action; Vessel = vessel; Generation = generation;
            Item = item; ItemPrefab = itemPrefab; ItemRevision = itemRevision; ItemLife = itemLife;
            Hook = hook; HookPrefab = hookPrefab; HookRevision = hookRevision; HookLife = hookLife;
        }

        internal bool IsWellFormed =>
            (Action == NativeLampSocketAction.AttachFromHand || Action == NativeLampSocketAction.DetachToHand) &&
            Vessel != Guid.Empty && Generation != 0 && Item > 0 && Item <= int.MaxValue &&
            Hook > 0 && Hook <= int.MaxValue && Item != Hook && NativeLampSocketCatalog.Matches(HookPrefab, ItemPrefab) &&
            ItemRevision > 0 && ItemRevision < uint.MaxValue && ItemLife > 0 && ItemLife < uint.MaxValue &&
            HookRevision > 0 && HookRevision < uint.MaxValue && HookLife > 0 && HookLife < uint.MaxValue;

        internal byte[] Encode()
        {
            if (!IsWellFormed) throw new InvalidDataException("Invalid native lamp socket change.");
            using (var stream = new MemoryStream(EncodedLength))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(Format);
                writer.Write((byte)Action);
                writer.Write(Vessel.ToByteArray());
                writer.Write(Generation);
                writer.Write(Item); writer.Write(ItemPrefab); writer.Write(ItemRevision); writer.Write(ItemLife);
                writer.Write(Hook); writer.Write(HookPrefab); writer.Write(HookRevision); writer.Write(HookLife);
                return stream.ToArray();
            }
        }

        internal static bool TryDecode(byte[] wire, out NativeLampSocketChange change)
        {
            change = default;
            if (wire == null || wire.Length != EncodedLength || wire[0] != Format) return false;
            using (var stream = new MemoryStream(wire, false))
            using (var reader = new BinaryReader(stream))
            {
                reader.ReadByte();
                change = new NativeLampSocketChange((NativeLampSocketAction)reader.ReadByte(),
                    new Guid(reader.ReadBytes(16)), reader.ReadUInt32(),
                    reader.ReadUInt32(), reader.ReadInt32(), reader.ReadUInt32(), reader.ReadUInt32(),
                    reader.ReadUInt32(), reader.ReadInt32(), reader.ReadUInt32(), reader.ReadUInt32());
                return change.IsWellFormed;
            }
        }
    }

    internal static class NativeLampSocketPlacement
    {
        // Keep planning and checkpoint validation bounded. This is intentionally
        // a sparse deck-only vertical; it does not pretend to model arbitrary
        // stove, furniture, shore, or mod fixture behavior.
        internal const int MaxActive = 4096;
        private const int MaxPlanningItems = 32768;

        internal static bool TryPlan(WorldDatabase db, Guid actor, NativeLampSocketChange change,
            out ItemRecord next)
        {
            next = null;
            if (db == null || !db.IsDurableCommandWorld || !change.IsWellFormed || actor == Guid.Empty ||
                !db.Players.ContainsKey(actor) || db.Items.Count > MaxPlanningItems ||
                !db.Vessels.TryGetValue(change.Vessel, out var vessel) || vessel == null || vessel.IsStored ||
                vessel.VesselId != change.Vessel || vessel.Generation != change.Generation ||
                !db.Items.TryGetValue(change.Item, out var item) || !db.Items.TryGetValue(change.Hook, out var hook) ||
                !MatchesEndpoint(item, change.Item, change.ItemPrefab, change.ItemRevision, change.ItemLife, change.Vessel) ||
                !MatchesEndpoint(hook, change.Hook, change.HookPrefab, change.HookRevision, change.HookLife, change.Vessel) ||
                !IsMountedDeckHook(hook) || item.Nailed)
                return false;

            bool attaching = change.Action == NativeLampSocketAction.AttachFromHand;
            int active = 0;
            foreach (var row in db.Items.Values)
            {
                if (row == null || row.Placement == ItemPlacementKind.Tombstone) continue;
                if (row.ItemId != item.ItemId && (row.ParentItemId == hook.ItemId || row.ParentItemId == item.ItemId ||
                    row.Placement == ItemPlacementKind.PlayerHand && row.HolderPlayerId == actor))
                    return false;
                if (row.NativeSocket == NativeSocketKind.VanillaLamp) active++;
            }
            if (attaching)
            {
                if (active >= MaxActive || item.NativeSocket != NativeSocketKind.None ||
                    item.Placement != ItemPlacementKind.PlayerHand || item.HolderPlayerId != actor ||
                    item.ParentItemId != 0 || item.SlotKey != 0 || !string.IsNullOrEmpty(item.SceneKey))
                    return false;
            }
            else if (!MatchesAttached(item, hook) || item.NativeSocket != NativeSocketKind.VanillaLamp)
                return false;

            next = item.Clone();
            next.Placement = attaching ? ItemPlacementKind.Fixture : ItemPlacementKind.PlayerHand;
            next.NativeSocket = attaching ? NativeSocketKind.VanillaLamp : NativeSocketKind.None;
            next.ParentItemId = attaching ? hook.ItemId : 0;
            next.HolderPlayerId = attaching ? Guid.Empty : actor;
            next.SlotKey = 0;
            next.SceneKey = "";
            next.LastConfirmedKind = SupportAnchorKind.Vessel;
            next.LastConfirmedVesselId = hook.VesselId;
            next.LastConfirmedSceneKey = "";
            next.LastConfirmedPos = hook.LocalPos;
            next.LastConfirmedRot = hook.LocalRot;
            // A staged replica can wait at the known native hook. Its final
            // attachment geometry comes only from the actual joint.
            next.LocalPos = hook.LocalPos;
            next.LocalRot = hook.LocalRot;
            next.ItemRevision = change.ItemRevision + 1;
            next.LifecycleRevision = change.ItemLife + 1;
            next.LastLoosePose = default;
            return true;
        }

        internal static bool MatchesAttached(ItemRecord item, ItemRecord hook) =>
            item != null && hook != null && item.ItemId != 0 && item.ItemId != hook.ItemId &&
            item.VesselId != Guid.Empty && item.VesselId == hook.VesselId &&
            NativeLampSocketCatalog.Matches(hook.PrefabIndex, item.PrefabIndex) &&
            item.IsSold && item.MissionIndex < 0 && !item.Nailed &&
            item.Placement == ItemPlacementKind.Fixture && item.HolderPlayerId == Guid.Empty &&
            item.ParentItemId == hook.ItemId && item.SlotKey == 0 && string.IsNullOrEmpty(item.SceneKey) &&
            IsMountedDeckHook(hook);

        private static bool IsMountedDeckHook(ItemRecord hook) =>
            hook.IsSold && hook.MissionIndex < 0 && hook.Nailed && hook.NativeSocket == NativeSocketKind.None &&
            hook.Placement == ItemPlacementKind.VesselDeck && hook.HolderPlayerId == Guid.Empty &&
            hook.ParentItemId == 0 && hook.SlotKey == 0 && string.IsNullOrEmpty(hook.SceneKey) &&
            WorldServerHost.IsFinite(hook.LocalPos) && WorldServerHost.IsFinite(hook.LocalRot);

        private static bool MatchesEndpoint(ItemRecord item, uint id, int prefab, uint revision, uint life, Guid vessel) =>
            item != null && item.ItemId == id && item.PrefabIndex == prefab && item.ItemRevision == revision &&
            item.LifecycleRevision == life && item.VesselId == vessel && item.IsSold && item.MissionIndex < 0;
    }
}
