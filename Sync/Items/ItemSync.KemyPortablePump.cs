using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        internal ShipItem FindSharedKemyItem(int instanceId, int prefabIndex)
        {
            if (instanceId <= 0 || prefabIndex <= 0) return null;
            if (!_byInstanceId.TryGetValue(instanceId, out var entry) || entry.Item == null ||
                entry.PrefabIndex != prefabIndex || !IsCurrentItemEntry(entry))
                return null;
            if (IsClientSession && !_hostIds.Contains(instanceId))
                return null;
            return entry.Item;
        }

        internal bool TryKemyPumpPlacement(ShipItem item, ushort boat, out PortablePumpTarget key)
            => TryKemyPumpPlacement(item, boat, guestReplica: false, out key);

        internal bool HasCurrentKemyPumpReplica(ShipItem item, ushort boat)
            => TryKemyPumpPlacement(item, boat, guestReplica: true, out _);

        private bool TryKemyPumpPlacement(ShipItem item, ushort boat, bool guestReplica, out PortablePumpTarget key)
        {
            key = default;
            bool isLeader = SessionGateway.SimulatesBoat(boat);
            bool isMember = SessionGateway.IsBubbleMember();
            if (guestReplica && !isMember) return false;
            if (!_baselineReady || item == null || !item.sold || !item.nailed || item.held != null ||
                !_byItem.TryGetValue(item, out var entry) || entry.Item != item || !IsCurrentItemEntry(entry) ||
                entry.HolderNetId != 0 ||
                entry.InventorySlot >= 0 || entry.PrefabIndex != PortablePumpTarget.Prefab || entry.InstanceId <= 0 ||
                !ReferenceEquals(HostLookup(entry.InstanceId, entry.PrefabIndex), entry)) return false;

            ItemStateMsg state;
            if (!isLeader)
            {
                if (!isMember || !_hostIds.Contains(entry.InstanceId)) return false;
                state = entry.AppliedRemoteState;
            }
            else
            {
                state = entry.LastSemantic;
            }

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
