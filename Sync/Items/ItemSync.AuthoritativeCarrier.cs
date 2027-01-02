using System;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        internal bool TrySelectManagedCarrier(CargoCarrier carrier, ShipItem item, GoPointer pointer,
            bool withdraw, out CarrierQuoteRequestMsg selection)
        {
            selection = null;
            if (!_baselineReady || carrier == null || item == null || !item.sold || item.nailed ||
                carrier.portIndex < 0 || carrier.portIndex > CarrierQuoteRequestMsg.MaxCarrierId ||
                !ReferenceEquals(TargetCargoCarrier(carrier.portIndex), carrier) ||
                carrier.cargo == null || item.itemRigidbodyC?.GetBody() == null) return false;
            pointer = pointer != null ? pointer : HostPointer();
            if (pointer == null) return false;
            var hand = pointer.GetHeldItem();
            if (withdraw ? hand != null || !CargoMembershipMatches(item, carrier.portIndex)
                : (!item.big && hand != item) || (hand != null && hand != item) ||
                    CargoPortOf(item) >= 0 || CrateIdOf(item) != 0 || InPersonalInventory(item)) return false;

            int id = InstanceIdOf(item);
            int prefab = PrefabIndexOf(item);
            if (id <= 0 || prefab <= 0 || _tombstones.Contains(id)) return false;
            if (!_byItem.TryGetValue(item, out var entry))
            {
                RefreshItems(force: false);
                if (!_byItem.TryGetValue(item, out entry)) return false;
            }
            if (entry.InstanceId != id || entry.PrefabIndex != prefab) return false;
            var ledger = Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            if (ledger != null && ledger.IsTombstoned((uint)id)) return false;
            if (!_hostIds.Contains(id) && ledger?.IsLive((uint)id) != true) return false;
            uint revision = GetTrackedRevision(id);
            if (ledger != null && ledger.TryGet((uint)id, out var record)) revision = Math.Max(revision, record.Revision);
            selection = new CarrierQuoteRequestMsg
            { ItemId = (uint)id, ItemRevision = revision, PortId = carrier.portIndex, Withdraw = withdraw };
            return true;
        }

        // Direct WorldServer route. Unlike the normal follower's ItemState
        // stream, server cart authoring reaches the leader as well, and a
        // withdrawal puts the approved item into the actor's still-empty hand.
        internal bool TryProjectManagedCarrier(CarrierPlacementMsg placement)
        {
            var msg = placement.Item;
            int id = msg.InstanceId;
            uint revision = msg.Revision;
            var dedicated = Runtime.CoopBehaviour.Instance?.Dedicated;
            bool stored = msg.CargoPort >= 0;
            uint holder = stored ? 0u : placement.ActorNetId;
            bool self = holder != 0 && holder == SessionGateway.LocalNetId();
            if (!_baselineReady || dedicated?.SupportsAuthoritativeCargoCarrierFees != true) return false;
            var ledger = dedicated.ItemLedger;
            if (!stored && _serverEvicted.Contains(id))
            {
                if (!ItemDedicatedBridge.TryAcceptServerRestore(msg)) return true;
                ReviveTombstone(id);
                _serverEvicted.Remove(id);
            }
            if (_tombstones.Contains(id) || GetTrackedRevision(id) > revision ||
                (ledger.TryGet((uint)id, out var record) && (record.IsTombstone || record.Revision > revision))) return true;
            if (!stored && msg.Frame != CoordFrame.World) return false;
            if (!CoordSpace.Ready || (stored && !BootstrapAttachmentReady(msg.CargoPort, 0))) return false;
            var pointer = self ? HostPointer() : null;
            if (self && pointer == null) return false;

            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                if (!_byInstanceId.TryGetValue(id, out var entry) || entry.Item == null)
                {
                    entry = ResolveClient(id, msg.PrefabIndex, msg.Frame, msg.BoatIndex, msg.Pos,
                        msg.Amount, msg.Health, msg.Sold, msg.Nailed, allowSpawn: true, baseline: true);
                }
                if (entry == null || entry.PrefabIndex != msg.PrefabIndex ||
                    entry.Item == null || entry.Item.itemRigidbodyC?.GetBody() == null) return false;
                var item = entry.Item;
                if (self && pointer.GetHeldItem() != null && pointer.GetHeldItem() != item) return false;
                if (InPersonalInventory(item)) return false;

                // Projection is idempotent on a status reply. Do not replay a
                // native transport method or any fee, wallet, sale or pickup send.
                if (stored && item.held != null && item.held.GetHeldItem() == item)
                {
                    ReleaseHeldFromPointer(item.held, item);
                    if (item.held != null && item.held.GetHeldItem() == item) return false;
                }
                if (stored && SessionGateway.IsBubbleLeader() && CargoPortOf(item) != msg.CargoPort)
                    WakeSupportedItems(item);
                if (TryApplyCrateMembership(item, 0) != ItemApplyStatus.Applied ||
                    TryApplyCargoMembership(item, msg.CargoPort, projectAge: false) != ItemApplyStatus.Applied)
                    return false;
                ConfirmAuthoritativeCargoMembership(item, msg.CargoPort, revision);
                ApplyScalarState(item, msg.Amount, msg.Health, msg.Sold, msg.Nailed);
                ApplyMissionIndex(item, id, msg.MissionIndex);
                CancelPendingDynamic(item);
                ClearClientHeldPose(entry);
                entry.InventorySlot = -1;
                uint oldHolder = entry.HolderNetId;
                SetHolder(entry, holder);
                SetProxyAttached(item, false);
                if (stored)
                {
                    _localHeld.Remove(item);
                    ApplyNativeContainerReplica(entry, 0, msg.CargoPort, membershipChanged: true);
                }
                else
                {
                    _localHeld[item] = holder;
                    ReleaseNativeContainerReplica(entry);
                    entry.NativeContainerReplica = false;
                    if (self)
                    {
                        if (pointer.GetHeldItem() != item)
                        {
                            RestoreHiddenVisualsOnly(item);
                            RestoreInteractableLayer(item);
                            SetPuppet(item, false);
                            SetRootCollider(item, true);
                            pointer.PickUpItem(item);
                            if (pointer.GetHeldItem() != item)
                            {
                                SetHolder(entry, oldHolder);
                                _localHeld.Remove(item);
                                return false;
                            }
                        }
                    }
                    else
                    {
                        EnterRemoteHeldVisual(item, "server cart withdrawal #" + id);
                        ApplyWirePose(item, msg.Frame, msg.BoatIndex, msg.Pos, msg.Rot, Vector3.zero,
                            msg.Amount, msg.Health, msg.Sold, msg.Nailed, held: true);
                        PushRemoteItemPose(entry, new ItemStateMsg
                        {
                            InstanceId = id, PrefabIndex = msg.PrefabIndex,
                            Frame = msg.Frame, BoatIndex = msg.BoatIndex, Pos = msg.Pos, Rot = msg.Rot,
                            Tick = msg.Tick, Revision = revision, HolderNetId = holder,
                            Amount = msg.Amount, Health = msg.Health, Sold = msg.Sold, Nailed = msg.Nailed,
                            CargoPort = -1, InventorySlot = -1,
                        });
                    }
                }

                _seededServerRevisions[id] = revision;
                entry.Revision = Math.Max(entry.Revision, revision);
                entry.Gate.Clear();
                var gate = entry.Gate.CaptureSnapshot();
                gate.Receive(revision, msg.Tick, 0, 0, SessionGateway.LocalNetId(), out _, out _);
                entry.Gate.Commit(gate);
                entry.WasActive = false;
                entry.AppliedRemoteState = null;
                ObserveConfirmedRodWear(entry, revision, msg.Health);
                _pendingBootstrapMemberships.Remove(id);
                _pendingDedicatedBootstrapSpawns.Remove(id);
                if (_pendingStates.TryGetValue(id, out var old) && old.Revision <= revision) _pendingStates.Remove(id);
                if (_pendingSpawns.TryGetValue(id, out var spawn) && spawn.Revision <= revision) _pendingSpawns.Remove(id);
                ledger.TryAcceptSnapshot((uint)id, revision, 0, 0, isBaseline: true);
                RecordHostSharedId(id);
                return true;
            }
        }

        private bool OlderThanManagedCarrier(int itemId, uint revision) =>
            SessionGateway.IsDedicatedActive &&
            (Runtime.CoopBehaviour.Instance?.Dedicated?.Carrier?.PendingRevision(itemId) ?? 0) > revision;
    }
}
