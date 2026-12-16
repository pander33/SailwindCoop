using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private readonly CargoStorageAgeCache _cargoAge = new CargoStorageAgeCache();
        internal static bool UsesAuthoritativeCargoAge =>
            SessionGateway.IsDedicatedActive && CoopBehaviour.Instance?.Dedicated?.SupportsCargoStorageAge == true;

        internal void ClearAuthoritativeCargoAge() => _cargoAge.Clear();

        internal void OnCargoStorageAge(CargoStorageAgeMsg msg, NetPeer peer)
        {
            if (!UsesAuthoritativeCargoAge || !SessionGateway.CanReceiveClientModState(_net) ||
                !SessionGateway.IsServerPushInDedicated(_net, peer) || msg?.Rows == null) return;

            foreach (var row in msg.Rows)
            {
                bool retired = IsCargoAgeRetired(row.ItemId, out uint floor);
                // Valid rows can arrive before the native replica. Retirement
                // checks use the authoritative ledger, not the live-object map.
                if (_cargoAge.Receive(row, retired, floor) && _byInstanceId.TryGetValue(row.ItemId, out var current))
                    ApplyAuthoritativeCargoAge(current.Item);
            }
        }

        private bool TryTrackCargoAge(int id, out CargoStorageAgeReplica replica)
        {
            if (!IsCargoAgeRetired(id, out _)) return _cargoAge.TryTrack(id, out replica);
            replica = null;
            return false;
        }

        private bool IsCargoAgeRetired(int id, out uint floor)
        {
            var ledger = CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            if (id > 0 && ledger != null && ledger.TryGet((uint)id, out var known))
            {
                floor = known.CargoAgeGenerationFloor;
                return known.IsTombstone || _tombstones.Contains(id);
            }
            floor = 0;
            return _tombstones.Contains(id);
        }

        private void ForgetRetiredCargoAge(int id)
        {
            uint prior = _cargoAge.Forget(id);
            if (id > 0 && prior > 0)
                CoopBehaviour.Instance?.Dedicated?.ItemLedger?.RecordRetiredCargoAge((uint)id, prior);
        }

        internal void ConfirmAuthoritativeCargoMembership(ShipItem item, int carrier, uint revision)
        {
            if (!UsesAuthoritativeCargoAge || item == null) return;
            int id = InstanceIdOf(item);
            if ((carrier < 0 && !_cargoAge.TryGet(id, out _)) || !TryTrackCargoAge(id, out var replica)) return;
            replica.ConfirmMembership(carrier, revision);
            ApplyAuthoritativeCargoAge(item);
        }

        private void InvalidateAuthoritativeCargoAgeOnLocalMove(ItemEntry e)
        {
            if (!UsesAuthoritativeCargoAge || !TryTrackCargoAge(e.InstanceId, out var replica)) return;
            // Last acknowledged state before the attempt, not a stream-wide
            // maximum pose revision: this fence is only moved by local use.
            uint revision = e.Gate.HasState ? e.Gate.Version : e.Revision;
            replica.InvalidateLocalMove(revision);
        }

        internal void ApplyAuthoritativeCargoAge(ShipItem item)
        {
            if (!UsesAuthoritativeCargoAge || item == null) return;
            int id = InstanceIdOf(item);
            if (!IsCargoAgeRetired(id, out uint floor) && _cargoAge.TryGet(id, out var replica) &&
                replica.TryGetDays(PrefabIndexOf(item), CargoPortOf(item), out int days, floor))
                item.daysInStorage = days;
        }
    }
}
