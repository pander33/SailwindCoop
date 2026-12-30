using System;
using System.IO;
using System.Text;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private CargoTradeCatalog _cargoTradeCatalog;
        private CargoTradeCatalog _warehouseProfile;
        internal bool CargoTradeActive => _cargoTradeCatalog != null;
        internal bool HasCanonicalCargoCredit => _cargoTradeCatalog?.Credit != null;

        private FinancedCargoMsg CargoCreditView() => new FinancedCargoMsg { Enabled = true, InstanceIds = Economy.CargoCreditCollateral() };

        private void PrepareCargoTradeCatalog()
        {
            Database.Sidecars.TryGetValue(CargoTradeCatalog.PinKey, out var pinned);
            if (!Config.AuthoritativeCargoTrade)
            {
                if (pinned != null) throw new InvalidDataException(
                    "This world already uses authoritative cargo trading. Do not disable it without restoring a pre-migration backup.");
                return;
            }

            var catalog = CargoTradeCatalog.Read(Path.Combine(_worldDir, CargoTradeCatalog.FileName));
            if (pinned == null)
            {
                if (catalog.PriceGrid != null && !string.Equals(WorldBootstrapOrigin, "new-world", StringComparison.Ordinal))
                    throw new InvalidDataException("A price-grid pilot must start in a fresh disposable world; importing financed cargo is unsupported.");
                if (!Config.AllowCargoMarketReseed &&
                    !string.Equals(WorldBootstrapOrigin, "new-world", StringComparison.Ordinal))
                    throw new InvalidDataException("This existing world must explicitly accept a new cargo stock ledger with AllowCargoMarketReseed.");
                // Commit the provider identity before admitting clients. Current
                // legacy telemetry is not suitable for initializing authoritative stock.
                Database.Sidecars.Add(CargoTradeCatalog.PinKey, Encoding.ASCII.GetBytes(catalog.Digest));
                if (WriteAndPruneCheckpoint(adminBaseline: true) == null)
                    throw new IOException("Unable to checkpoint authoritative cargo catalog activation.");
                EmitLog("[Cargo] Activated pinned server cargo catalog " + catalog.Digest + ".");
            }
            else if (!string.Equals(Encoding.ASCII.GetString(pinned), catalog.Digest, StringComparison.Ordinal))
                throw new InvalidDataException("Cargo catalog differs from the pinned world provider. Restore the original catalog.");
            _cargoTradeCatalog = catalog;
        }

        internal MarketSnapshotMsg QueryAuthoritativeCargoMarket(MarketQueryMsg query)
            => Economy.CargoMarketSnapshot(_cargoTradeCatalog, query) ??
                (_cargoTradeCatalog?.PriceGrid != null && query != null ? new MarketSnapshotMsg
                { RequestId = query.RequestId, PortId = query.PortId } : null);

        internal void CargoTradePacket(in PacketDispatchContext context)
        {
            var sender = context.Session;
            if (sender == null || sender.Stage != PeerJoinStage.Playing || sender.PlayerId == Guid.Empty ||
                context.Method != DeliveryMethod.ReliableOrdered)
                return;
            switch (context.Message)
            {
                case CargoTradeStatusMsg status:
                    SendCargoReply(sender, Economy.CargoStatus(sender.PlayerId, status.WorldEpoch, status.RequestId));
                    return;
                case CargoTradeQuoteRequestMsg request:
                    // Keep the previous operator pilot's limits. A peer may not activate *new*
                    // multi-crate purchases without a real warehouse placement reservation.
                    if (_cargoTradeCatalog != null && request.Buys?.Length == 1 && request.Buys[0].Quantity > 1 &&
                        (request.Borrow || RequiresNativeWarehouseProof(_cargoTradeCatalog.GameVersion, _cargoTradeCatalog.PriceGrid?.NativeQuotes == true, request.Buys[0].Quantity)))
                    {
                        SendCargoReply(sender, new CargoTradeQuoteMsg { RequestId = request.RequestId,
                            Code = CargoTxCode.Rejected, Detail = CargoTxWire.BulkPlacementRefusal });
                        return;
                    }
                    if (request.PayoffItemId != 0 && (sender.ModFeatures & ModFeatures.EconomyCreditPayoff124) == 0)
                    {
                        SendCargoReply(sender, new CargoTradeQuoteMsg { RequestId = request.RequestId,
                            Code = CargoTxCode.Rejected, Detail = "Standalone repayment was not negotiated." });
                        return;
                    }
                    SendCargoReply(sender, Economy.QuoteCargo(IsPaused ? null : (_cargoTradeCatalog ?? _warehouseProfile),
                        sender.PlayerId, sender.Routing.RealPos, request, context.WallNowMs, ModCompat,
                        (sender.ModFeatures & ModFeatures.CargoUnitReceiptV1) != 0));
                    return;
                case CargoTradeCommitMsg commit:
                {
                    var receipt = Economy.CommitCargo(IsPaused ? null : (_cargoTradeCatalog ?? _warehouseProfile), sender.PlayerId,
                        sender.Routing.RealPos, commit, context.WallNowMs, out bool applied, out int portId, out var portPosition,
                        ModCompat, BroadcastWarehouseStock, sender);
                    if (applied)
                    {
                        BroadcastWalletStateToCrew(sender.PlayerId);
                        if (receipt.ChangedCredit)
                        {
                            var view = CargoCreditView();
                            foreach (var peer in _sessionsByNetId.Values)
                                if (peer.Stage == PeerJoinStage.Playing || peer.Stage == PeerJoinStage.WaitingCatchUpAck)
                                    SendCargoReply(peer, view);
                        }
                        foreach (var id in receipt.GrantedIds)
                            if (Database.Items.TryGetValue(id, out var item))
                                PublishScopedPluginItemSpawn(item, null, BuildDirectItemSpawnMsg(item, null));
                        foreach (var id in receipt.SoldIds)
                            if (Database.Items.TryGetValue(id, out var item))
                                Replication.SendWithinHorizontalRadius(item.LocalPos, ScopedReplicationService.DefaultShoreItemRadiusMeters,
                                    peer => SendItemMessageToPeer(peer, new DespawnObjectMsg
                                    { Kind = (byte)NetObjKind.Item, InstanceId = (int)id }, null), includeJoiningPeers: true);
                        // Publish canonical stock near the merchant on the same
                        // ordered channel. Queries can recover the current view.
                        var snapshot = receipt.GrantedIds.Length == 0 && receipt.SoldIds.Length == 0 ? null :
                            QueryAuthoritativeCargoMarket(new MarketQueryMsg { PortId = portId });
                        if (snapshot != null)
                            Replication.SendWithinHorizontalRadius(portPosition, 4000f,
                                peer => SendItemMessageToPeer(peer, snapshot, null), includeJoiningPeers: true);
                    }
                    SendCargoReply(sender, receipt);
                    return;
                }
            }
        }

        internal static bool RequiresNativeWarehouseProof(string build, bool nativeQuote, int count) =>
            count > 1 && (nativeQuote ? build != "1.0.2" : count > CargoTxWire.Limit);

        private void BroadcastWarehouseStock(EconomyStateMsg state)
        {
            foreach (var peer in _sessionsByNetId.Values)
                if (peer.Stage == PeerJoinStage.Playing || peer.Stage == PeerJoinStage.WaitingCatchUpAck)
                    _transport.SendToPeer(peer.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, state);
        }

        private void SendCargoReply(WorldClientSession session, INetMessage reply)
            => _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, reply);
    }
}
