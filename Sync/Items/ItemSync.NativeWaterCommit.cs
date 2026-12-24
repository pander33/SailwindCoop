using SailwindCoop.Net;
using SailwindCoop.Runtime;
using static SailwindCoop.Net.NativeWaterProjection;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        internal bool RequestAtomicNativeWater(ShipItem clicked, ShipItem held)
        {
            var dedicated = CoopBehaviour.Instance?.Dedicated;
            if (!SessionGateway.IsDedicatedPlaying || dedicated?.RequiresAtomicNativeWater != true)
                return false;
            var source = held as ShipItemBottle;
            var target = clicked;
            if (clicked is ShipItemBottle bottle && held is ShipItemSoup &&
                (!(bottle.GetComponent<Good>() is Good good) || good.GetMissionIndex() < 0))
            {
                source = bottle;
                target = held;
            }

            if (source == null || target == null || source.amount != 1f || !source.sold || !target.sold ||
                (target.GetType() != typeof(ShipItemKettle) && target.GetType() != typeof(ShipItemSoup)))
                return false;
            var pair = CaptureOperationParticipants(source, target);
            // Once this scoped vanilla refill is identified, never run it
            // locally while either endpoint still lacks a synchronized identity.
            if (pair.Count != 2 || DeckAuthorityHeld(source) || DeckAuthorityHeld(target))
            {
                NotificationUi.instance?.ShowNotification("Both containers must sync before pouring.");
                return true;
            }

            var scope = dedicated.NativeWaterScope;
            uint actor = SessionGateway.LocalNetId();
            var from = pair[source];
            var into = pair[target];
            var intent = new NativeWaterCommitWire.Intent(scope, actor, dedicated.NextNativeWaterOperation(),
                (uint)from.InstanceId, from.PrefabIndex, (uint)into.InstanceId, into.PrefabIndex);
            if (!intent.Valid) return true;
            // Capture a local simulator's proposal while the item is still in hand.
            // A round trip here lets vanilla InsertItem run first in the very same frame.
            if (actor == scope.Leader)
            {
                if (!TryPrepareNativeWater(intent, out var proposal)) return true;
                dedicated.Send(NativeWaterCommitWire.Pack(intent));
                dedicated.Send(NativeWaterCommitWire.Pack(proposal));
            }
            else dedicated.Send(NativeWaterCommitWire.Pack(intent));
            return true;
        }

        internal bool TryPrepareNativeWater(NativeWaterCommitWire.Intent intent, out Proposal proposal)
        {
            proposal = default;
            if (!IsHostSession || !TryResolveNativeWater(intent.Source, intent.SourcePrefab, intent.Target, intent.TargetPrefab,
                    out var from, out var into, out var source, out var soup, out var kettle, out var cook) ||
                source.amount != 1f || !source.sold || !into.Item.sold ||
                DeckAuthorityHeld(from) || DeckAuthorityHeld(into)) return false;
            float water = soup != null ? soup.currentWater : kettle.currentWater;
            float capacity = soup != null ? soup.GetCapacity() : kettle.GetCapacity();
            var fromState = BuildState(from, _clock.ServerTick);
            var intoState = BuildState(into, _clock.ServerTick);
            proposal = new Proposal(intent.Authority, intent.Actor, intent.Operation,
                new Endpoint(intent.Source, intent.SourcePrefab, fromState.Revision, source.health),
                new Endpoint(intent.Target, intent.TargetPrefab, intoState.Revision, water),
                capacity, cook != null ? (float?)cook.GetCurrentHeat() : null);
            if (!TryCommit(proposal, intent.Authority, proposal.Source, proposal.Target, capacity, false, out _)) return false;
            RainCollectorCompat.HoldForPour(source);
            return true;
        }

        internal bool ApplyNativeWaterCommit(Commit commit)
        {
            var p = commit.Intent;
            if (!TryResolveNativeWater(p.Source.Instance, p.Source.Prefab, p.Target.Instance, p.Target.Prefab,
                out var from, out var into, out var source, out var soup, out var kettle, out var cook))
                return false; // Bootstrap on scope change receives the server's canonical amounts.
            float water = soup != null ? soup.currentWater : kettle.currentWater;
            bool targetMatches = water == commit.Target.Water &&
                (!commit.Heat.HasValue || (cook != null && cook.GetCurrentHeat() == commit.Heat.Value));
            var sourceProjection = from.WaterReceipt.Select(from.Gate.Version, commit.Source.Revision,
                source.health == commit.Source.Water, DeckAuthorityHeld(from));
            var targetProjection = into.WaterReceipt.Select(into.Gate.Version, commit.Target.Revision,
                targetMatches, DeckAuthorityHeld(into));
            // Do not partially project a still-unready pair. A verified newer
            // endpoint, on the other hand, is already resolved: preserve its
            // water, heat and metadata, and catch up only the lagging side.
            if (!TryProjectPair(sourceProjection, targetProjection)) return false;

            if (sourceProjection == ReceiptProjection.Apply)
            {
                source.health = commit.Source.Water;
                MarkWaterProjection(from, commit.Source.Revision, p.Actor);
            }
            if (targetProjection == ReceiptProjection.Apply)
            {
                if (soup != null) soup.currentWater = commit.Target.Water;
                else kettle.currentWater = commit.Target.Water;
                if (cook != null && commit.Heat.HasValue) ItemComponents.SetCookHeat(cook, commit.Heat.Value);
                MarkWaterProjection(into, commit.Target.Revision, p.Actor);
            }
            from.WaterReceipt.ObserveReceipt(commit.Source.Revision);
            into.WaterReceipt.ObserveReceipt(commit.Target.Revision);
            // Write all required native scalars before presentation callbacks.
            if (sourceProjection == ReceiptProjection.Apply) RefreshAtomicWaterContainer(source);
            if (targetProjection == ReceiptProjection.Apply) RefreshAtomicWaterContainer(into.Item);
            return true;
        }

        internal void ProjectOwnNativeWater(Commit commit) => ProjectOwnEndpoints(commit, this,
            static (items, endpoint) => items.IsOwnNativeWaterEndpoint(endpoint),
            static (items, after) => items.ApplyDetachedNativeWater(after));

        private bool IsOwnNativeWaterEndpoint(Endpoint endpoint)
        {
            return _byInstanceId.TryGetValue(unchecked((int)endpoint.Instance), out var entry) &&
                IsTrackedNativeWaterEndpoint(entry, endpoint.Prefab, serverVerifiedPair: true) &&
                (LocalHand(entry.Item) || PersonalInventorySlotOf(entry.Item) >= 0);
        }

        internal bool ProjectJoinWater(NativeWaterCommitWire.Detached receipt)
        {
            var after = receipt.After;
            int id = (int)after.Instance;
            if (_tombstones.Contains(id) || GetTrackedRevision(id) > after.Revision) return true;
            if (_pendingDedicatedBootstrapSpawns.TryGet(id, out var pending) &&
                pending.Record.PrefabIndex == after.Prefab && pending.Record.ItemRevision <= after.Revision)
            {
                pending.Record.Health = after.Water;
                pending.Record.ItemRevision = after.Revision;
            }
            if (_pendingSpawns.TryGetValue(id, out var spawn) && spawn.PrefabIndex == after.Prefab &&
                spawn.Revision <= after.Revision)
            {
                spawn.Health = after.Water;
                spawn.Revision = after.Revision;
                if (receipt.Target && spawn.Details?.RecipeKind > 0)
                {
                    spawn.Details.Water = after.Water;
                    if (receipt.Heat.HasValue) spawn.Details.CookHeat = receipt.Heat.Value;
                }
            }
            return ApplyDetachedNativeWater(receipt);
        }

        internal bool ApplyDetachedNativeWater(NativeWaterCommitWire.Detached receipt)
        {
            var after = receipt.After;
            if (!_byInstanceId.TryGetValue(unchecked((int)after.Instance), out var entry) ||
                !IsTrackedNativeWaterEndpoint(entry, after.Prefab, serverVerifiedPair: true)) return false;
            var bottle = receipt.Target ? null : entry.Item as ShipItemBottle;
            var soup = receipt.Target ? entry.Item as ShipItemSoup : null;
            var kettle = receipt.Target ? entry.Item as ShipItemKettle : null;
            var cook = kettle != null ? kettle.GetComponent<CookableFood>() : null;
            if (bottle == null && soup == null && (cook == null || !receipt.Heat.HasValue)) return false;
            float water = bottle != null ? bottle.health : (soup != null ? soup.currentWater : kettle.currentWater);
            bool matches = water == after.Water &&
                (!receipt.Heat.HasValue || (cook != null && cook.GetCurrentHeat() == receipt.Heat.Value));
            var projection = entry.WaterReceipt.Select(entry.Gate.Version, after.Revision, matches, DeckAuthorityHeld(entry));
            if (projection == ReceiptProjection.Wait) return false;
            if (projection == ReceiptProjection.Apply)
            {
                if (bottle != null) bottle.health = after.Water;
                else if (soup != null) soup.currentWater = after.Water;
                else
                {
                    kettle.currentWater = after.Water;
                    ItemComponents.SetCookHeat(cook, receipt.Heat.Value);
                }
                MarkWaterProjection(entry, after.Revision, receipt.Actor);
            }
            entry.WaterReceipt.ObserveReceipt(after.Revision);
            if (projection == ReceiptProjection.Apply) RefreshAtomicWaterContainer(entry.Item);
            return true;
        }

        private static void ObserveNativeWaterItemState(ItemEntry entry, ItemStateMsg state, bool appliedScalars)
        {
            if (CoopBehaviour.Instance?.Dedicated?.RequiresAtomicNativeWater != true) return;
            bool bottle = entry.Item is ShipItemBottle;
            bool soup = entry.Item is ShipItemSoup;
            bool kettle = entry.Item is ShipItemKettle;
            if (!bottle && !soup && !kettle) return;

            var details = state.Details;
            bool complete = bottle ? !float.IsNaN(state.Health) && !float.IsInfinity(state.Health) :
                details != null && details.RecipeKind == (soup ? 1 : 2) && details.HasFiniteRecipeFields() &&
                (!kettle || (details.HasCookable && !float.IsNaN(details.CookHeat) && !float.IsInfinity(details.CookHeat)));
            if (appliedScalars && complete) entry.WaterReceipt.ObserveScalars(state.Revision);
            else entry.WaterReceipt.ObserveWithoutScalars(entry.Gate.Version, state.Revision);
        }

        private void MarkWaterProjection(ItemEntry entry, uint revision, uint actor)
        {
            var snapshot = entry.Gate.CaptureSnapshot();
            snapshot.Revision = System.Math.Max(snapshot.Revision, revision);
            snapshot.HaveState = true;
            entry.Gate.Commit(snapshot);
            entry.Revision = System.Math.Max(entry.Revision, revision);
            entry.ContentEpoch.Record(revision, actor, strict: true);
        }

        private bool TryResolveNativeWater(uint source, int sourcePrefab, uint target, int targetPrefab,
            out ItemEntry from, out ItemEntry into, out ShipItemBottle bottle, out ShipItemSoup soup,
            out ShipItemKettle kettle, out CookableFood cook)
        {
            _byInstanceId.TryGetValue(unchecked((int)source), out from);
            _byInstanceId.TryGetValue(unchecked((int)target), out into);
            bottle = from?.Item as ShipItemBottle;
            soup = into?.Item as ShipItemSoup;
            kettle = into?.Item as ShipItemKettle;
            cook = kettle != null ? kettle.GetComponent<CookableFood>() : null;
            return bottle != null && into?.Item != null && (soup != null || cook != null) &&
                IsTrackedNativeWaterEndpoint(from, sourcePrefab, serverVerifiedPair: true) &&
                IsTrackedNativeWaterEndpoint(into, targetPrefab, serverVerifiedPair: true);
        }

        private bool IsTrackedNativeWaterEndpoint(ItemEntry entry, int prefab, bool serverVerifiedPair)
        {
            if (entry == null || entry.PrefabIndex != prefab || !IsCurrentItemEntry(entry) ||
                _tombstones.Contains(entry.InstanceId)) return false;
            bool peerKnown = _hostIds.Contains(entry.InstanceId);
            // A simulator authors native purchases itself. Its server-confirmed
            // item can be live in the Dedicated ledger without a replicated
            // SpawnObject having populated the guest-oriented host-id set.
            // An authenticated scoped server relay or commit is also a witness:
            // the server checks both exact live endpoints before forwarding it.
            return AcceptCanonicalEndpoint(peerKnown, IsHostSession,
                !peerKnown && ItemDedicatedBridge.IsAuthoritativeLiveItem(entry.InstanceId), serverVerifiedPair);
        }

        private static void RefreshAtomicWaterContainer(ShipItem item)
        {
            PatchGuard.Run(() => item.UpdateLookText(), e => Plugin.Logger.LogWarning("[Native water] " + e.Message));
            PatchGuard.Run(() => item.itemRigidbodyC?.UpdateMass(), e => Plugin.Logger.LogWarning("[Native water] " + e.Message));
        }
    }
}
