using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;

namespace SailwindCoop.Sync
{
    internal static class LegacyBoatCargoHooks
    {
        // Replace only the matching single native call in the range-cache paths. Do not patch
        // normal save/load, sinking recovery, or callers from other mods.
        internal static IEnumerable<CodeInstruction> BindPack(IEnumerable<CodeInstruction> stream)
            => Bind(stream, nameof(SaveablePrefab.PrepareSaveData), Type.EmptyTypes, nameof(Prepare));
        internal static IEnumerable<CodeInstruction> BindUnpack(IEnumerable<CodeInstruction> stream)
            => Bind(stream, nameof(SaveablePrefab.Load), new[] { typeof(SavePrefabData) }, nameof(Load));
        private static IEnumerable<CodeInstruction> Bind(IEnumerable<CodeInstruction> stream, string name, Type[] args, string hook)
        {
            var code = new List<CodeInstruction>(stream);
            var native = AccessTools.DeclaredMethod(typeof(SaveablePrefab), name, args);
            var wrap = AccessTools.DeclaredMethod(typeof(LegacyBoatCargoHooks), hook);
            int i = native == null ? -1 : code.FindIndex(ins => ins.Calls(native));
            if (i < 0 || wrap == null || code.FindIndex(i + 1, ins => ins.Calls(native)) >= 0)
                throw new InvalidOperationException("Unrecognized boat item cache: " + name);
            code[i].opcode = OpCodes.Call;
            code[i].operand = wrap; // retain the original instruction's labels and exception boundaries
            return code;
        }

        private static SavePrefabData Prepare(SaveablePrefab save)
        {
            var row = save.PrepareSaveData();
            try { ItemSync.Instance?.RememberPackedMission(save, row); }
            catch (Exception e) { Plugin.Logger?.LogWarning("[ItemSync] Could not retain boat cargo hint: " + e.Message); }
            return row;
        }

        private static void Load(SaveablePrefab save, SavePrefabData row)
        {
            if (SessionGateway.IsDedicatedActive && ItemSync.Instance is ItemSync sync &&
                sync.TryRestorePackedMission(save, row, out int slot))
            {
                int original = row.itemMissionIndex;
                row.itemMissionIndex = slot;
                try { save.Load(row); } // RegisterGood reads the slot before the next item-registry scan
                finally { row.itemMissionIndex = original; }
            }
            else save.Load(row); // leave solo, Classic, modern exact and local native saves untouched
        }
    }

    public sealed partial class ItemSync
    {
        private readonly LegacyBoatCargoCache<LegacyMissionAdvertisement> _legacyDeck = new LegacyBoatCargoCache<LegacyMissionAdvertisement>();

        private static LegacyCargoScope LegacyScope()
        {
            var coop = Runtime.CoopBehaviour.Instance;
            var ded = coop?.Dedicated;
            return !SessionGateway.IsDedicatedPlaying || ded == null || ded.SupportsCanonicalMissionAcceptV1 ||
                MissionSync.Instance?.HasExactCargoProjection == true ? default :
                new LegacyCargoScope(ded.SessionId, ded.WorldEpoch, ded.LatestCrewRoster?.CrewId ?? Guid.Empty,
                    coop.Authority?.ActiveBubbleId ?? 0, coop.Authority?.ActiveBubbleEpoch ?? 0);
        }

        private bool LegacyCargoStillBound(int id, int prefab, LegacyMissionAdvertisement proof)
        {
            var missions = MissionSync.Instance;
            var hint = proof;
            return hint != null && missions?.HasLegacyCargoJournal(Runtime.CoopBehaviour.Instance?.Dedicated) == true &&
                !_tombstones.Contains(id) && !_localClaimed.Contains(id) &&
                !ItemOwnership.HasMissionAttribution(id) &&
                missions.ResolveDedicatedMissionSlot(id, null, prefab, ref hint) == proof.Slot && ReferenceEquals(hint, proof);
        }

        internal void RememberPackedMission(SaveablePrefab save, SavePrefabData row)
        {
            if (!_hasLegacyMissionHints || row == null || !_byInstanceId.TryGetValue(row.instanceId, out var e) ||
                e.LegacyMission == null || e.PrefabIndex != row.prefabIndex || !IsCurrentItemEntry(e) ||
                !ReferenceEquals(e.Item.GetComponent<SaveablePrefab>(), save)) return;
            var scope = LegacyScope();
            if (scope.Matches(e.LegacyScope) && LegacyCargoStillBound(e.InstanceId, e.PrefabIndex, e.LegacyMission))
                _legacyDeck.Pack(row, e.InstanceId, e.PrefabIndex, scope, e.LegacyMission);
        }

        internal bool TryRestorePackedMission(SaveablePrefab save, SavePrefabData row, out int slot)
        {
            slot = -1;
            if (row == null) return false;
            bool marked = _legacyDeck.IsMarked(row);
            var missionsSync = MissionSync.Instance;
            var ded = Runtime.CoopBehaviour.Instance?.Dedicated;
            // Only a current journal with no exact membership establishes the legacy fallback.
            // In particular, do not sanitize native rows on exact servers with canonical acceptance off.
            if (!marked && (row.itemMissionIndex < 0 || missionsSync?.HasLegacyCargoJournal(ded) != true ||
                !SessionGateway.IsBubbleMember(_net) || !_hostIds.Contains(row.instanceId))) return false;
            try
            {
                if (save == null || row.prefabIndex != save.prefabIndex)
                { _legacyDeck.Forget(row.instanceId); return true; }
                int candidate;
                if (marked)
                {
                    _legacyDeck.Unpack(row, row.instanceId, save.prefabIndex, LegacyScope(), save.GetComponent<ShipItem>(),
                        LegacyCargoStillBound, out var proof);
                    candidate = proof?.Slot ?? -1;
                }
                else
                {
                    LegacyMissionAdvertisement none = null;
                    candidate = missionsSync.ResolveDedicatedMissionSlot(row.instanceId, null, save.prefabIndex, ref none);
                }
                // A marked but expired row cannot authenticate a newly reused ID, even if a
                // current authority advertises that ID. Let the normal replica projection handle it.
                var missions = PlayerMissions.missions;
                if (candidate >= 0 && missions != null && candidate < missions.Length && missions[candidate] != null)
                    slot = candidate;
            }
            catch (Exception e)
            {
                _legacyDeck.Forget(row.instanceId);
                Plugin.Logger?.LogWarning("[ItemSync] Could not verify streamed mission cargo: " + e.Message);
            }
            return true; // on uncertainty the item still loads, but not as a mission good
        }

        private bool BindMaterializedLegacy(ItemEntry entry, ShipItem item)
        {
            // No inheritance by instanceId. A previously marked native replica needs a refresh
            // even if its proof was revoked after native Load but before this registry scan.
            var scope = _legacyDeck.Count == 0 ? default : LegacyScope();
            entry.LegacyMission = _legacyDeck.Materialize(item, entry.InstanceId, entry.PrefabIndex, scope,
                LegacyCargoStillBound, out bool restored);
            entry.LegacyScope = scope;
            if (entry.LegacyMission != null) _hasLegacyMissionHints = true;
            return restored;
        }

        private void ClearLegacyMissionContinuations()
        {
            _legacyDeck.Clear();
            if (_hasLegacyMissionHints) foreach (var e in _items) e.LegacyMission = null;
            _hasLegacyMissionHints = false;
        }

        private void ReviveTombstone(int id)
        {
            if (_tombstones.Remove(id)) _legacyDeck.Forget(id);
        }
    }
}
