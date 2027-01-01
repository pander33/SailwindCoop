using System;
using System.IO;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        // Vanilla market snapshots come from the elected writer, not the unrelated
        // seed prices in WorldDatabase.CurrencyRates. Share its CAS revision.
        internal bool StageExchange(VanillaExchange trade, out EconomyStateMsg fx, out byte[] sidecar)
        {
            fx = null;
            sidecar = null;
            if (!_hasMarket || !_marketVanillaStock || !_marketHasFx || _marketHasDemand ||
                CargoPriceGridActive || RequiresEconomyOverhaulAdapter(_config) || _eoFleetInvalid ||
                _eoFleet != null || _marketContinuation != null || _marketRevision != trade.Revision ||
                !IsValidPositiveRates(_marketRates)) return false;

            float from = (float)_marketRates[trade.Sell], to = (float)_marketRates[trade.Buy];
            if (trade.Rate != (to / from) * (1f - VanillaExchange.Fee)) return false;
            var snapshot = BuildMarketSnapshotMsg(0);
            snapshot.Rates[trade.Sell] = from + trade.Cost * VanillaExchange.ChangeFactor * 0.001f;
            snapshot.Rates[trade.Buy] = to - trade.Amount * VanillaExchange.ChangeFactor * 0.001f;
            if (!IsValidPositiveRates(snapshot.Rates)) return false;
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer);
            writer.Write(SidecarMagic);
            WriteMarketRecord(writer, snapshot, _marketRevision + 1, null, null, _marketFxCargo, _marketFxShops);
            writer.Flush();
            sidecar = buffer.ToArray();
            // The WAL must survive a checkpoint older than the writer's last
            // observation, but online peers only need the new rates.
            snapshot.MarketRevision = _marketRevision + 1;
            snapshot.Ports = Array.Empty<MarketPort>();
            snapshot.Offices = null;
            fx = snapshot;
            return true;
        }

        internal EconomyStateMsg ExchangeRefresh() =>
            _hasMarket && _marketVanillaStock && _marketHasFx && IsValidPositiveRates(_marketRates)
            ? new EconomyStateMsg
            {
                VanillaStock = true, HasFx = true, FxDay = _marketFxDay, MarketRevision = _marketRevision,
                Rates = (double[])_marketRates.Clone()
            } : null;

        internal void PublishExchange(EconomyStateMsg fx)
        {
            UpdateMarketRates(fx.Rates);
            _marketRevision = fx.MarketRevision;
            _compatEconomyRevision++;
        }

        internal static bool ValidExchangeSnapshot(byte[] data, ulong revision)
        {
            using var reader = new BinaryReader(new MemoryStream(data, writable: false));
            if (reader.ReadUInt32() != SidecarMagic) return false;
            int len = reader.ReadInt32();
            if (len <= 0 || len > 2 * 1024 * 1024 || len + 84 != data.Length) return false;
            var packet = new NetDataReader(reader.ReadBytes(len));
            var state = new EconomyStateMsg();
            state.ReadState(packet);
            if (packet.AvailableBytes != 0 || !ValidateEconomyStateMsg(state) || !state.VanillaStock ||
                !state.HasFx || !IsValidPositiveRates(state.Rates) || state.HasDemand) return false;
            for (int i = 0; i < 8; i++) if (!IsFinite(reader.ReadDouble())) return false;
            return reader.ReadUInt32() == MarketRevisionFooter && reader.ReadUInt64() == revision;
        }
    }
}
