using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private static void ObserveKemyPumpPlacement(ItemStateMsg state, ShipItem item)
        {
            // Capture the canonical observation before the rendering/
            // reparent completes. A later item removal cannot unobserve it.
            if (state.PrefabIndex == PortablePumpTarget.Prefab && state.HolderNetId == 0 &&
                state.Frame == CoordFrame.Boat && state.BoatIndex != BoatLocator.NoBoat &&
                KemyPortableBilgePump.HasKemyCompanion(item))
                BoatDamageSync.Instance?.NotePortablePumpHull(state.BoatIndex);
        }

        // A legacy peer may already have cached this movable handle in
        // its stock array, even before our local reparent/visual catches up.
        internal bool HasKemyPumpOnBoat(ushort boat)
        {
            foreach (var e in _items)
            {
                if (e.PrefabIndex != PortablePumpTarget.Prefab || e.Item == null || e.HolderNetId != 0 ||
                    !KemyPortableBilgePump.HasKemyCompanion(e.Item)) continue;
                var state = _net.Role == Role.Host ? e.LastSemantic : e.AppliedRemoteState;
                if (state != null && state.Frame == CoordFrame.Boat && state.BoatIndex == boat) return true;
                var actual = e.Item.currentActualBoat;
                if (actual != null && BoatLocator.IndexOf(actual) == boat) return true;
            }
            return false;
        }

        // Only the already-adopted exact item and the last canonical nailed,
        // unheld pose are eligible. No prefab search, proximity remap, or
        // implicit placement is performed for an actuation.
        internal bool TryKemyPumpPlacement(ShipItem item, ushort boat, out PortablePumpTarget key)
            => TryKemyPumpPlacement(item, boat, guestReplica: false, out key);

        internal bool HasCurrentKemyPumpReplica(ShipItem item, ushort boat)
            => TryKemyPumpPlacement(item, boat, guestReplica: true, out _);

        private bool TryKemyPumpPlacement(ShipItem item, ushort boat, bool guestReplica, out PortablePumpTarget key)
        {
            key = default;
            if (guestReplica && _net.Role != Role.Client) return false;
            if (!_baselineReady || item == null || !item.sold || !item.nailed || item.held != null ||
                !_byItem.TryGetValue(item, out var entry) || entry.Item != item || !IsCurrentItemEntry(entry) ||
                entry.HolderNetId != 0 ||
                entry.InventorySlot >= 0 || entry.PrefabIndex != PortablePumpTarget.Prefab || entry.InstanceId <= 0 ||
                !ReferenceEquals(HostLookup(entry.InstanceId, entry.PrefabIndex), entry)) return false;

            ItemStateMsg state;
            if (_net.Role == Role.Client)
            {
                if (!_hostIds.Contains(entry.InstanceId)) return false;
                state = entry.AppliedRemoteState;
            }
            else if (_net.Role == Role.Host) state = entry.LastSemantic;
            else return false;

            if (state == null || state.InstanceId != entry.InstanceId || state.PrefabIndex != entry.PrefabIndex ||
                !state.Sold || !state.Nailed || state.HolderNetId != 0 || state.InventorySlot >= 0 ||
                state.Frame != CoordFrame.Boat || state.BoatIndex != boat) return false;
            key = new PortablePumpTarget(entry.InstanceId, state.Revision, boat, BoatGenerationBook.Session.Get(boat));
            if (!guestReplica) return key.Valid;
            var gate = entry.Gate.CaptureSnapshot();
            return state.CrateId == 0 && state.CargoPort < 0 && CrateIdOf(item) == 0 && CargoPortOf(item) < 0 &&
                key.MatchesGuestProjection(gate.HaveState, gate.Pending != 0, gate.Revision);
        }
    }
}
