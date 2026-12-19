using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private const float LegacyRefuelFlightTimeout = WaitingOperationTimeoutSeconds + 5f;

        private sealed class LegacyRefuelFlight
        {
            internal readonly int LampId, LampPrefab, FuelId, FuelPrefab;
            internal readonly float Expires;
            internal LegacyRefuelFlight(ItemStateMsg lamp, ItemStateMsg fuel, float expires)
            {
                LampId = lamp.InstanceId; LampPrefab = lamp.PrefabIndex;
                FuelId = fuel.InstanceId; FuelPrefab = fuel.PrefabIndex;
                Expires = expires;
            }
            internal bool Matches(ItemStateMsg row) => (row.InstanceId == LampId && row.PrefabIndex == LampPrefab) ||
                                                       (row.InstanceId == FuelId && row.PrefabIndex == FuelPrefab);
        }

        private readonly Dictionary<int, uint> _legacyRefuelEndpoint = new Dictionary<int, uint>();
        private readonly Dictionary<uint, LegacyRefuelFlight> _legacyRefuelFlights = new Dictionary<uint, LegacyRefuelFlight>();
        private readonly List<uint> _expiredLegacyRefuels = new List<uint>();
        // Exact pair and operation identity remain available for delayed terminal replies
        // even after their input lock expires. This does not keep any Unity object alive.
        private readonly OperationLedger<LegacyRefuelFlight> _legacyRefuelHistory = new OperationLedger<LegacyRefuelFlight>();

        private void ReleaseLegacyRefuel(uint operation)
        {
            if (!_legacyRefuelFlights.TryGetValue(operation, out var flight)) return;
            _legacyRefuelFlights.Remove(operation);
            _legacyRefuelEndpoint.Remove(flight.LampId);
            _legacyRefuelEndpoint.Remove(flight.FuelId);
        }

        private void ExpireLegacyRefuelFlights()
        {
            if (_legacyRefuelFlights.Count == 0) return;
            float now = Time.unscaledTime;
            foreach (var active in _legacyRefuelFlights)
                if (now >= active.Value.Expires) _expiredLegacyRefuels.Add(active.Key);
            foreach (var operation in _expiredLegacyRefuels) ReleaseLegacyRefuel(operation);
            _expiredLegacyRefuels.Clear();
        }

        private void ClearLegacyRefuelFlights()
        {
            _legacyRefuelEndpoint.Clear();
            _legacyRefuelFlights.Clear();
            _expiredLegacyRefuels.Clear();
            _legacyRefuelHistory.Clear();
        }

        private bool ApplyLegacyRefuelAfterImage(LegacyRefuelFlight flight, ItemStateMsg row)
        {
            if (!flight.Matches(row)) return ApplyResultItemState(row);
            if (_tombstones.Contains(row.InstanceId)) return true;
            if (!_hostIds.Contains(row.InstanceId) || !_byInstanceId.TryGetValue(row.InstanceId, out var entry) ||
                entry.Item == null || entry.PrefabIndex != row.PrefabIndex) return false;
            var accepted = entry.Gate.CaptureSnapshot();
            bool isLamp = row.InstanceId == flight.LampId;
            if (accepted.HaveState && unchecked((int)(row.Revision - accepted.Revision)) < 0)
                // Do not replay older contents over the newer pending projection, but wait for it.
                return !isLamp || !LightSync.HasPendingProjection(entry.Item as ShipItemLight);

            // Refueling does not predict placement. Project confirmed contents even if a later
            // Pick/Drop is pending, but never touch that placement, its pose, or its request gate.
            if (isLamp && entry.Item is ShipItemLight lamp)
            {
                LightSync.ApplyState(lamp, row.LightOn, row.Health);
                // A paper lantern waiting for native OnLoad has only queued this state.
                // Keep the receipt retryable and the matching candle alive until it applies.
                if (LightSync.HasPendingProjection(lamp)) return false;
            }
            else if (row.InstanceId == flight.FuelId && entry.Item is ShipItemLanternFuel oil && oil.oilBottle)
            {
                oil.health = row.Health;
                PatchGuard.Run(() => oil.UpdateLookText(),
                    e => Plugin.Logger.LogWarning("[ItemSync] refresh refuel receipt: " + e.Message));
            }
            else return false;
            accepted.HaveState = true;
            accepted.Revision = row.Revision;
            entry.Gate.Commit(accepted); // Retains Pending, PendingSince and PoseTick.
            entry.AppliedRemoteState = null;
            return true;
        }

        // The legacy wire already identifies both participants. Do not predict scalar writes
        // or destroy a candle in the guest copy; the existing exact operation returns the pair.
        internal bool RequestLegacyLampFuel(ShipItemLight lamp, ShipItemLanternFuel fuel)
        {
            if (!IsClientSession || lamp == null || fuel == null ||
                BlocksNativeLampLegacyItem(InstanceIdOf(lamp))) return false;
            var pair = CaptureOperationParticipants(lamp, fuel);
            if (pair.Count == 0) return false; // A private local-only interaction isn't a multiplayer transaction.
            if (pair.Count != 2 || !lamp.sold || !fuel.sold || lamp.usesOil != fuel.oilBottle ||
                DeckAuthorityHeld(lamp) || DeckAuthorityHeld(fuel))
            {
                NotificationUi.instance?.ShowNotification("Both items must sync before refueling.");
                return true;
            }
            var lampState = pair[lamp];
            var source = pair[fuel];
            ExpireLegacyRefuelFlights();
            if (_legacyRefuelEndpoint.ContainsKey(lampState.InstanceId) || _legacyRefuelEndpoint.ContainsKey(source.InstanceId))
                return true; // Absorb a second click, not a later Pick/Drop on either item.
            uint actor = SessionGateway.LocalNetId(_net);
            if (actor == 0) return true;
            var change = new ItemOperationChange
            {
                Fields = fuel.oilBottle ? ItemOperationFields.LampFuel : ItemOperationFields.ReplaceCandle,
                Values = new ItemStateMsg { InstanceId = lampState.InstanceId, PrefabIndex = lampState.PrefabIndex }
            };
            if (fuel.oilBottle)
            {
                change.OilSourceId = source.InstanceId;
                change.OilSourcePrefab = source.PrefabIndex;
                // Compatibility with older authorities: they use this as a maximum. Current
                // authorities derive the transfer entirely from their own two live items.
                if (!_byInstanceId.TryGetValue(lampState.InstanceId, out var lampEntry)) return true;
                change.Values.Health = LampFull(lampEntry);
            }
            PrepareHostItemAction(lamp, fuel);
            if (++_nextRequest == 0) ++_nextRequest;
            uint operation = _nextRequest;
            var flight = new LegacyRefuelFlight(lampState, source, Time.unscaledTime + LegacyRefuelFlightTimeout);
            _legacyRefuelEndpoint.Add(flight.LampId, operation);
            _legacyRefuelEndpoint.Add(flight.FuelId, operation);
            _legacyRefuelFlights.Add(operation, flight);
            _legacyRefuelHistory.TryBegin(actor, operation, flight, out _);
            SessionGateway.Send(_net, new ItemOperationRequestMsg
            {
                OperationId = operation, Changes = new[] { change },
                Consumed = fuel.oilBottle ? Array.Empty<int>() : new[] { source.InstanceId }
            }, DeliveryMethod.ReliableOrdered);
            return true;
        }

        private static bool ReadLegacyLampFuel(ItemOperationRequestMsg msg, out ItemOperationChange change, out int sourceId)
        {
            change = null; sourceId = 0;
            if (msg.Changes.Length != 1 || msg.Created.Length != 0 || msg.Damage.Length != 0 || msg.WorldEffects != 0)
                return false;
            var candidate = msg.Changes[0];
            if (candidate.Fields == ItemOperationFields.LampFuel && msg.Consumed.Length == 0)
                sourceId = candidate.OilSourceId;
            else if (candidate.Fields == ItemOperationFields.ReplaceCandle && msg.Consumed.Length == 1)
                sourceId = msg.Consumed[0];
            if (sourceId <= 0 || sourceId == candidate.Values.InstanceId || candidate.Values.InstanceId <= 0)
                return false;
            change = candidate;
            return true;
        }

        private static bool FiniteLampFuel(float amount) => !float.IsNaN(amount) && !float.IsInfinity(amount);

        private void CommitLegacyLampFuel(ItemEntry lampEntry, ItemEntry fuelEntry, ItemOperationRequestMsg msg,
            List<ItemStateMsg> changed, List<int> consumed)
        {
            var lamp = (ShipItemLight)lampEntry.Item;
            var fuel = (ShipItemLanternFuel)fuelEntry.Item;
            float full = LampFull(lampEntry);
            if (fuel.oilBottle)
            {
                float moved = Math.Min(Math.Max(0f, full - lamp.health), fuel.health);
                fuel.health -= moved;
                lamp.health += moved;
                PatchGuard.Run(() => fuel.UpdateLookText(),
                    e => Plugin.Logger.LogWarning("[ItemSync] refresh lamp fuel: " + e.Message));
                // Reflect the resolved amount even for a no-op; an old guest may have made a
                // stale prediction and immediately sent Drop for the same source and author.
                RecordOperationChanged(fuelEntry, msg.Actor, msg.OperationId, changed, strictContent: true);
            }
            else
            {
                fuel.DestroyItem();
                _destroyingItems.Add(fuel);
                _tombstones.Add(fuelEntry.InstanceId);
                consumed.Add(fuelEntry.InstanceId);
                lamp.health = full;
            }
            LightSync.ApplyState(lamp, LightSync.IsOn(lamp), lamp.health);
            RecordOperationChanged(lampEntry, msg.Actor, msg.OperationId, changed, strictContent: true);
        }
    }
}
