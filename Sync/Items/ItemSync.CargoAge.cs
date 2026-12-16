using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private readonly Dictionary<int, CargoStorageAgeMsg.Row> _cargoAge = new Dictionary<int, CargoStorageAgeMsg.Row>();
        internal static bool UsesAuthoritativeCargoAge =>
            SessionGateway.IsDedicatedActive && CoopBehaviour.Instance?.Dedicated?.SupportsCargoStorageAge == true;

        internal void ClearAuthoritativeCargoAge() => _cargoAge.Clear();

        internal void OnCargoStorageAge(CargoStorageAgeMsg msg, NetPeer peer)
        {
            if (!UsesAuthoritativeCargoAge || !SessionGateway.CanReceiveClientModState(_net) ||
                !SessionGateway.IsServerPushInDedicated(_net, peer) || msg?.Rows == null) return;

            foreach (var row in msg.Rows)
            {
                if (!row.Valid || (_cargoAge.TryGetValue(row.ItemId, out var previous) &&
                    (row.Revision < previous.Revision || (row.Revision == previous.Revision &&
                     row.Carrier == previous.Carrier && row.Days < previous.Days)))) continue;

                // Server updates can arrive before the item or its native
                // CargoCarrier exists. Keep the row for actual membership apply.
                if (row.Carrier < 0 && !_byInstanceId.ContainsKey(row.ItemId))
                { _cargoAge.Remove(row.ItemId); continue; }
                if (_cargoAge.Count >= 32768 && !_cargoAge.ContainsKey(row.ItemId)) continue;
                _cargoAge[row.ItemId] = row;
                if (_byInstanceId.TryGetValue(row.ItemId, out var current)) ApplyAuthoritativeCargoAge(current.Item);
            }
        }

        internal void ApplyAuthoritativeCargoAge(ShipItem item)
        {
            if (!UsesAuthoritativeCargoAge || item == null) return;
            int id = InstanceIdOf(item);
            if (!_cargoAge.TryGetValue(id, out var row) || row.PrefabIndex != PrefabIndexOf(item) ||
                CargoPortOf(item) != row.Carrier) return;
            item.daysInStorage = row.Days;
            if (row.Carrier < 0) _cargoAge.Remove(id);
        }
    }
}
