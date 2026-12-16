using System;
using System.Collections.Generic;
using SailwindCoop.ModApi;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private readonly ClassicFixtureTickets<ShipItem> _classicFixtureTickets = new ClassicFixtureTickets<ShipItem>();
        internal void ResetClassicFixtureTickets() => _classicFixtureTickets.Reset();
        internal void ForgetClassicFixtureActor(uint sender) => _classicFixtureTickets.ForgetActor(sender);

        internal bool TryOpenClassicFixture(uint modId, uint sender, uint itemId, HashSet<int> allowed,
            out Guid ticket, out uint revision, out bool nailed)
        {
            ticket = Guid.Empty;
            nailed = false;
            revision = 0;
            if (!TryReadClassicFixture(sender, itemId, allowed, out var entry, out var state, out uint layout))
                return false;
            if (!_classicFixtureTickets.TryIssue(modId, sender, entry.Item, itemId, state.Revision,
                state.BoatIndex, layout, ModApiRuntime.SafeRealtime(), out ticket)) return false;
            revision = state.Revision;
            nailed = state.Nailed;
            return true;
        }

        internal bool TryApplyClassicFixture(uint mod, uint sender, Guid nonce, HashSet<int> allowed,
            bool nailed, out uint revision)
        {
            revision = 0;
            if (!_classicFixtureTickets.TryTake(mod, sender, nonce, ModApiRuntime.SafeRealtime(), out var ticket) ||
                !TryReadClassicFixture(sender, ticket.ItemId, allowed, out var entry, out var state, out uint layout))
                return false;
            revision = state.Revision;
            if (!ticket.Matches(entry.Item, state.Revision, state.BoatIndex, layout)) return false;
            if (state.Nailed == nailed) return true;
            if (revision == uint.MaxValue) return false;
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                // Same field and replication path as native Classic ItemAction.Nail.
                // The normal host save persists the native field, not the temporary ticket.
                entry.Item.nailed = nailed;
                if (nailed) entry.WasActive = false;
                var replicated = BuildState(entry, _net.Clock.ServerTick);
                ZeroInactiveStateVelocity(entry, replicated);
                RecordHostSentPose(entry, replicated);
                revision = replicated.Revision;
                SessionGateway.Send(_net, replicated, LiteNetLib.DeliveryMethod.ReliableOrdered);
            }
            return true;
        }

        private bool TryReadClassicFixture(uint sender, uint itemId, HashSet<int> allowed,
            out ItemEntry entry, out ItemStateMsg state, out uint layout)
        {
            entry = null;
            state = null;
            layout = 0;
            if (!SessionGateway.IsP2PHost(_net) || !_baselineReady || _net.State != LinkState.Connected ||
                !CoordSpace.Ready || !GameState.playing || GameState.currentlyLoading || _operationApplying ||
                itemId == 0 || itemId > int.MaxValue || !_byInstanceId.TryGetValue((int)itemId, out entry) ||
                !IsCurrentItemEntry(entry) || !allowed.Contains(entry.PrefabIndex) ||
                IsConsumableItem(entry.Item, entry.PrefabIndex) || entry.Item is ShipItemCrate ||
                entry.Item.GetComponent<CrateInventory>() != null || entry.Item.GetComponent<Good>() != null ||
                _tombstones.Contains((int)itemId) ||
                !entry.Item.gameObject.activeInHierarchy || !entry.Item.sold || MissionIndexOf(entry.Item) >= 0)
                return false;
            ReadInventoryAndCargo(entry.Item, out int personalSlot, out int cargoPort);
            if (entry.Item.held != null || LocalHand(entry.Item) || entry.HolderNetId != 0 ||
                entry.InventorySlot >= 0 || personalSlot >= 0 || CrateIdOf(entry) != 0 || cargoPort >= 0 ||
                IsHanging(entry.Item) || IsProxyAttached(entry.Item)) return false;
            long tick = _net.Clock.ServerTick;
            BuildPose(entry.Item, tick, out CoordFrame frame, out ushort boat, out _, out _, out _);
            if (frame != CoordFrame.Boat || boat == 0 || boat == BoatLocator.NoBoat) return false;
            var coop = CoopBehaviour.Instance;
            if (coop == null || coop.Players == null ||
                !coop.Players.TryGetPlacedPlayerRealPos(sender, out var actor)) return false;
            int actorBoat;
            if (sender == SessionGateway.LocalNetId(_net))
                actorBoat = coop.Players.LocalBoatIndex;
            else if (coop.Players.TryGetModPlayerInfo(sender, out _, out ushort remoteBoat, out _))
                actorBoat = remoteBoat;
            else return false;
            if (actorBoat != boat || !((CoordSpace.LocalToReal(entry.Item.transform.position) - actor)
                .sqrMagnitude <= 6f * 6f)) return false;

            layout = BoatGenerationBook.Session.Get(boat);
            if (layout == 0) return false;
            state = BuildState(entry, tick);
            return state.BoatIndex == boat && state.Frame == CoordFrame.Boat;
        }
    }
}
