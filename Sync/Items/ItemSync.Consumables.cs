using System;
using SailwindCoop.ModApi;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        // The numeric range alone never opts an unrelated prefab into this integration.
        private static bool IsConsumableItem(ShipItem item, int prefab) =>
            item != null && ((ModConsumable.IsPrefab(prefab) &&
            item.GetType().FullName == "SailwindSignalFlares.FlareSupply") ||
            ModApiRuntime.IsWorldContentItem(prefab, item)) && PrefabIndexOf(item) == prefab;

        // Same-slot WorldContent items (e.g. standalone scrolls) still need
        // server-authoritative rendering when a member rolls/releases them.
        // Their purchase/amount/health remain behind the existing receipt fence.
        private static void TryApplyWorldContentScrollPresentation(ItemEntry entry, ItemDetails details,
            bool freshHolderState)
        {
            if (details?.HasScroll == true &&
                ModApiRuntime.CanMirrorWorldContentScroll(entry.PrefabIndex, entry.Item, freshHolderState))
                ItemComponents.ApplyInstruments(entry.Item, new ItemDetails
                {
                    HasScroll = true, ScrollOpen = details.ScrollOpen, ScrollPage = details.ScrollPage
                });
        }

        private static int ConsumableBoxCapacity(int prefab) =>
            ModConsumable.IsPrefab(prefab) && prefab < ModConsumable.FirstUnit
                ? ModConsumable.Capacity : ModApiRuntime.WorldContentBoxCapacity(prefab);

        internal static bool HasConsumableTemplate(int prefab)
        {
            var directory = PrefabsDirectory.instance?.directory;
            return prefab >= 0 && directory != null && prefab < directory.Length &&
                   directory[prefab] != null && IsConsumableItem(directory[prefab].GetComponent<ShipItem>(), prefab);
        }

        // One explicit host receipt, one vanilla instance ID. Do not trigger generic client
        // authoring or the leader's automatic broadcast while attaching a Dedicated grant.
        private ItemEntry TrackConsumable(ShipItem item, int id, int prefab)
        {
            if (id <= 0 || _tombstones.Contains(id) || _localClaimed.Contains(id) ||
                !IsConsumableItem(item, prefab) || !item.gameObject.activeInHierarchy ||
                _destroyingItems.Contains(item) || !HasStableIdentity(item) || InstanceIdOf(item) != id ||
                _byItem.ContainsKey(item) || _byInstanceId.ContainsKey(id) || _items.Count > ushort.MaxValue)
                return null;
            ShipItemRegistry.Add(item);
            var entry = BindClientSpawn(item, id, prefab, confirmedGrant: true);
            if (entry == null || entry.Item != item) return null;
            if (!_receivingClientLifecycle) FinishClientLifecycle();
            RecordHostSharedId(id);
            return entry;
        }

        // Only called by the bridge while consuming an unclaimed, validated receipt for this session.
        internal bool TryBindConsumable(uint grantedId, GameObject obj, int expectedPrefab)
        {
            if (!SessionGateway.IsDedicatedPlaying || !_baselineReady || grantedId == 0 ||
                grantedId > int.MaxValue || obj == null || !HasConsumableTemplate(expectedPrefab)) return false;
            var item = obj.GetComponent<ShipItem>();
            var save = obj.GetComponent<SaveablePrefab>();
            int id = (int)grantedId;
            if (!IsConsumableItem(item, expectedPrefab) || save == null || !item.sold ||
                item.amount != Math.Max(1, ConsumableBoxCapacity(expectedPrefab)) ||
                save.instanceId != 0 || _byItem.ContainsKey(item) || _byInstanceId.ContainsKey(id) ||
                _tombstones.Contains(id) || _localClaimed.Contains(id) ||
                SaveablePrefab.existingInstanceIds?.Contains(id) == true) return false;
            var ledger = SessionGateway.IsDedicatedPlaying ? Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger : null;
            if (ledger?.IsTombstoned(grantedId) == true) return false;
            save.instanceId = id;
            var entry = TrackConsumable(item, id, expectedPrefab);
            if (entry == null) { save.instanceId = 0; return false; }
            ledger?.TryAcceptSnapshot(grantedId, 1, 0, 0, isBaseline: true);
            // The caller now invokes RegisterToSave, then vanilla PickUpItem. The normal
            // pickup/drop hooks operate on the assigned ID rather than authoring a copy.
            return true;
        }

        // Dedicated actor receives a receipt; all other recipients receive native lifecycle
        // messages. Replaying a receipt must not consume again or replenish a partially used box.
        internal void ApplyConsumableReceipt(uint modId, ModConsumable.Request request, ModConsumable.Reply reply)
        {
            if (!SessionGateway.IsDedicatedPlaying || request == null || reply == null || !reply.Success ||
                request.Id != reply.Id) return;
            bool legacy = modId == ModConsumable.ModId;
            if (legacy ? !ModConsumable.TryValidate(request, out _, out _) :
                !ModApiRuntime.ResolveWorldContent(modId, request, out _)) return;
            if (request.Op == 1)
            {
                if (!legacy) return; // Server sends the buyer and observers the same authoritative ShopTaken.
                // The buyer gets only a receipt. Start the same real-time shelf replay
                // as the other clients before retiring the display in the mod callback.
                if (ModConsumable.TryGetShelfPosition(request, out var shelf))
                    ShopSync.Instance?.OnShopTaken(new ShopTakenMsg { PrefabIndex = request.PrefabIndex,
                        Pos = shelf, RemainingMs = ModConsumable.RestockMs }, null);
                return;
            }
            int id = (int)request.SourceId;
            var source = HostLookup(id, request.PrefabIndex);
            if (request.Op == 2)
            {
                if (source != null && IsConsumableItem(source.Item, request.PrefabIndex) &&
                    reply.Remaining == request.ExpectedAmount - 1)
                    source.Item.amount = Mathf.Min(source.Item.amount, reply.Remaining);
                return;
            }
            if (request.Op != 3 || (source != null && !IsConsumableItem(source.Item, request.PrefabIndex))) return;
            if (_byInstanceId.ContainsKey(id) && source == null) return;
            RemoveConsumedProjection(id, source);
        }

        private void RemoveConsumedProjection(int id, ItemEntry entry)
        {
            _tombstones.Add(id);
            _pendingStates.Remove(id);
            _pendingSpawns.Remove(id);
            _restoringItems.Remove(id);
            _pendingDedicatedBootstrapSpawns.Remove(id);
            _hostIds.Remove(id);
            _lastKnownSharedIds.Remove(id);
            _localClaimed.Remove(id);
            _pendingBeltProjections.Remove(id);
            _serverBeltIds.Remove(id);
            _saveIdentity.Remove(id);
            _lastLoadedSaveIdentity.Remove(id);
            _spawnWait.Remove(id);
            ItemOwnership.Forget((uint)id);
            ItemDedicatedBridge.RecordDedicatedDespawn(id);
            ForgetRetiredCargoAge(id);
            RemoveCachedLocalItem(id);
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
                if (entry != null) DestroyClientEntry(entry, id);
        }

        // Consume direct server updates here, before the ordinary shore/boat restore path
        // flattens a held grant into a loose world item or moves a box on a rolling deck.
        private bool ApplyDedicatedConsumableSnapshot(SpawnObjectMsg msg)
        {
            if (msg.AuthorRequester == 0 || msg.AuthorRequestId != 0 ||
                (msg.Frame != CoordFrame.World && !(msg.Frame == CoordFrame.Boat && msg.HolderNetId == 0 &&
                  ConsumableBoxCapacity(msg.PrefabIndex) > 0 && msg.BoatIndex != 0)) ||
                !HasConsumableTemplate(msg.PrefabIndex)) return false;
            if (!_baselineReady || !CoordSpace.Ready) return false;
            int id = msg.InstanceId;
            if (_byInstanceId.TryGetValue(id, out var existing))
            {
                if (!IsConsumableItem(existing.Item, msg.PrefabIndex)) return true;
                int capacity = ConsumableBoxCapacity(msg.PrefabIndex);
                if (capacity > 0 && msg.Amount >= 0 && msg.Amount <= capacity)
                    existing.Item.amount = Mathf.Min(existing.Item.amount, msg.Amount);
                existing.Revision = Math.Max(existing.Revision, msg.Revision);
                ObservePendingDropScalarOnly(existing,msg.Revision);
                return true;
            }
            if (msg.HolderNetId == 0) return false; // unknown box: restore an ordinary world copy
            if (msg.HolderNetId != msg.AuthorRequester || !msg.Sold) return true;
            using (InteractionContext.Begin(InteractionSource.Baseline))
            {
                var spawned = SpawnClientItem(id, msg.PrefabIndex, msg.Frame, msg.BoatIndex,
                    msg.Pos, msg.Rot, msg.Amount, msg.Health, true, false);
                if (spawned == null) return false;
                var entry = TrackConsumable(spawned, id, msg.PrefabIndex);
                if (entry == null)
                {
                    _destroyingItems.Add(spawned);
                    UnityEngine.Object.Destroy(spawned.gameObject);
                    return false;
                }
                entry.Revision = Math.Max(entry.Revision, msg.Revision);
                SetHolder(entry, msg.HolderNetId);
                EnterRemoteHeldVisual(spawned, "confirmed consumable");
                if (ItemOwnership.HasRecord(id)) ItemOwnership.Refresh();
            }
            return true;
        }
    }
}
