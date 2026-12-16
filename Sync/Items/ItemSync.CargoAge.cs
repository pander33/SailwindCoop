using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private readonly Dictionary<int, CargoStorageAgeReplica> _cargoAge = new Dictionary<int, CargoStorageAgeReplica>();
        internal static bool UsesAuthoritativeCargoAge =>
            SessionGateway.IsDedicatedActive && CoopBehaviour.Instance?.Dedicated?.SupportsCargoStorageAge == true;

        internal void ClearAuthoritativeCargoAge() => _cargoAge.Clear();

        internal void OnCargoStorageAge(CargoStorageAgeMsg msg, NetPeer peer)
        {
            if (!UsesAuthoritativeCargoAge || !SessionGateway.CanReceiveClientModState(_net) ||
                !SessionGateway.IsServerPushInDedicated(_net, peer) || msg?.Rows == null) return;

            foreach (var row in msg.Rows)
            {
                if (!row.Valid || !_cargoAge.TryGetValue(row.ItemId, out var replica) &&
                    (row.Carrier < 0 || !TryTrackCargoAge(row.ItemId, out replica))) continue;

                // Server updates can arrive before the item or its native
                // CargoCarrier exists. Keep the row for actual membership apply.
                if (replica.Receive(row) && _byInstanceId.TryGetValue(row.ItemId, out var current))
                    ApplyAuthoritativeCargoAge(current.Item);
            }
        }

        private bool TryTrackCargoAge(int id, out CargoStorageAgeReplica replica)
        {
            if (_cargoAge.TryGetValue(id, out replica)) return true;
            if (id <= 0 || _cargoAge.Count >= 32768) return false;
            _cargoAge[id] = replica = new CargoStorageAgeReplica();
            return true;
        }

        internal void ConfirmAuthoritativeCargoMembership(ShipItem item, int carrier, uint revision)
        {
            if (!UsesAuthoritativeCargoAge || item == null) return;
            int id = InstanceIdOf(item);
            if ((carrier < 0 && !_cargoAge.ContainsKey(id)) || !TryTrackCargoAge(id, out var replica)) return;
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
            if (_cargoAge.TryGetValue(id, out var replica) &&
                replica.TryGetDays(PrefabIndexOf(item), CargoPortOf(item), out int days))
                item.daysInStorage = days;
        }
    }
}
