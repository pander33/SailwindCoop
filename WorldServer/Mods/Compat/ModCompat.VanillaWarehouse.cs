using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        internal bool WarehouseReady => SupportsVanillaWarehouseStockFence && _hasMarket && _marketVanillaStock &&
            _marketHasFx && !_marketHasDemand && !_eoFleetInvalid && _eoFleet == null &&
            _marketRevision > 0 && _marketRevision < uint.MaxValue && IsValidPositiveRates(_marketRates);

        internal bool TryWarehouseStock(CargoTradeCatalog.Port port, int good, byte currency,
            out float supply, out float rate, out uint revision)
        {
            supply = rate = 0;
            revision = 0;
            if (!WarehouseReady || currency >= 4 || (currency != port.Currency && !port.AllowsConversion) ||
                !_marketPorts.TryGetValue((short)port.Id, out var saved) || saved.Supply == null ||
                good <= 0 || good >= saved.Supply.Length || !port.Goods.ContainsKey(good)) return false;
            supply = saved.Supply[good];
            rate = (float)_marketRates[currency];
            revision = (uint)_marketRevision;
            return CargoTradeCatalog.IsFinite(supply) && CargoTradeCatalog.IsFinite(rate) && rate > 0;
        }

        // A checkpoint can predate the writer's last stock/FX observation. Persist
        // the complete replacement in the same WAL frame as this purchase or sale.
        internal bool StageWarehouse(int port, uint revision, Dictionary<int, float> stock, bool buying,
            out byte[] sidecar, out EconomyStateMsg projection)
        {
            sidecar = null;
            projection = null;
            if (!WarehouseReady || revision != _marketRevision || stock.Count != 1) return false;
            var state = BuildMarketSnapshotMsg(0);
            foreach (var row in state.Ports)
            {
                if (row.Port != port) continue;
                foreach (var change in stock)
                {
                    if (change.Key <= 0 || row.Supply == null || change.Key >= row.Supply.Length) return false;
                    float before = row.Supply[change.Key];
                    if (change.Value != before + (buying ? -1f : 1f) || change.Value == before ||
                        !CargoTradeCatalog.IsFinite(change.Value)) return false;
                    row.Supply[change.Key] = change.Value;
                }
                state.MarketRevision = _marketRevision + 1;
                using var buffer = new MemoryStream();
                using var writer = new BinaryWriter(buffer);
                writer.Write(SidecarMagic);
                WriteMarketRecord(writer, state, state.MarketRevision, null, null, _marketFxCargo, _marketFxShops);
                writer.Flush();
                sidecar = buffer.ToArray();
                state.Ports = new[] { row };
                state.Offices = null;
                projection = state;
                return true;
            }
            return false;
        }

        internal void PublishWarehouse(EconomyStateMsg state)
        {
            var row = state.Ports[0];
            _marketPorts[row.Port] = CloneMarketPort(row);
            _marketRevision = state.MarketRevision;
            _quotes[row.Port] = new PortQuotes { MinimumRevision = _marketRevision };
            _compatEconomyRevision++;
        }
    }
}
