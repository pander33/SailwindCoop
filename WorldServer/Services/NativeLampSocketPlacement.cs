using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SailwindCoop.WorldServer
{
    internal enum NativeSocketKind : byte { None, VanillaLamp }
    internal static class NativeLampSocketPlacement
    {
        // Keep planning and checkpoint validation bounded. This is intentionally
        // a sparse deck/typed-wall path; it does not pretend to model arbitrary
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
                !IsMountedHook(hook) || item.Nailed ||
                hook.NativeWall.HasValue && !NativeWallPlacementPlanner.TryResolveMount(db, hook.ItemId, hook.NativeWall, out _))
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
            next.NativeSocketReleaseRevision = attaching ? 0u : next.ItemRevision;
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
            IsMountedHook(hook);

        // A newly witnessed wall root is already fixed by its WalkCol.
        // Vanilla CreateJoint requires a free socket, not an extra nail.
        // Loose, unmarked deck hooks still require the original nail proof.
        private static bool IsMountedHook(ItemRecord hook) =>
            hook.IsSold && hook.MissionIndex < 0 && hook.NativeSocket == NativeSocketKind.None &&
            (hook.Placement == ItemPlacementKind.VesselDeck && hook.Nailed && !hook.NativeWall.HasValue ||
             hook.Placement == ItemPlacementKind.Fixture && hook.NativeWall.HasValue) &&
            hook.HolderPlayerId == Guid.Empty &&
            hook.ParentItemId == 0 && hook.SlotKey == 0 && string.IsNullOrEmpty(hook.SceneKey) &&
            WorldServerHost.IsFinite(hook.LocalPos) && WorldServerHost.IsFinite(hook.LocalRot);

        private static bool MatchesEndpoint(ItemRecord item, uint id, int prefab, uint revision, uint life, Guid vessel) =>
            item != null && item.ItemId == id && item.PrefabIndex == prefab && item.ItemRevision == revision &&
            item.LifecycleRevision == life && item.VesselId == vessel && item.IsSold && item.MissionIndex < 0;
    }
}
