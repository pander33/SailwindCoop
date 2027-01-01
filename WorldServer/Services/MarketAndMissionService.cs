using System;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Domain service owning wallets, crew treasuries, markets, shops, contracts/missions,
    /// and post-gate economy packet handlers.
    /// </summary>
    public sealed class EconomyDomainService : IServerPacketRegistrar
    {
        private readonly WorldServerHost _host;

        public EconomyDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public void RegisterHandlers(PacketDispatcher dispatcher)
        {
            if (dispatcher == null) return;
            dispatcher.RegisterDecoded(MsgType.CarrierQuoteRequest, _host.ManagedCarrierPacket);
            dispatcher.RegisterDecoded(MsgType.CarrierCommit, _host.ManagedCarrierPacket);
            dispatcher.RegisterDecoded(MsgType.CarrierStatus, _host.ManagedCarrierPacket);
            dispatcher.RegisterDecoded(MsgType.CargoTradeQuoteRequest, _host.CargoTradePacket);
            dispatcher.RegisterDecoded(MsgType.CargoTradeCommit, _host.CargoTradePacket);
            dispatcher.RegisterDecoded(MsgType.CargoTradeStatus, _host.CargoTradePacket);
            dispatcher.RegisterDecoded(MsgType.MarketQuery, (in PacketDispatchContext ctx) =>
                HandleMarketQuery(ctx.Session, (MarketQueryMsg)ctx.Message));
            dispatcher.RegisterDecoded(MsgType.ShopRequest, (in PacketDispatchContext ctx) =>
            {
                var request = (ShopRequestMsg)ctx.Message;
                if (request.IsShelf && ctx.Session.SupportsShelfReservations &&
                    !NativeShelfCheckoutWal.IsEnabled(_host.Database))
                    _host.HandleShelfReservation(ctx.Session, request, ctx.LogicNowMs);
                else RejectLegacyShopRequest(ctx.Session);
            });
            dispatcher.RegisterDecoded(MsgType.ShopTaken, (in PacketDispatchContext ctx) =>
                HandleShopTaken(ctx.Session, (ShopTakenMsg)ctx.Message, ctx.LogicNowMs));
            dispatcher.RegisterDecoded(MsgType.CrewMissionRequest, (in PacketDispatchContext ctx) =>
                _host.HandleCrewMissionRequestExternal(ctx.Session, (CrewMissionRequestMsg)ctx.Message, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.MissionReward, (in PacketDispatchContext ctx) =>
                _host.HandleMissionRewardExternal(ctx.Session, (MissionRewardMsg)ctx.Message, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.MoneyOffer, (in PacketDispatchContext ctx) =>
            {
                var offer = (MoneyOfferMsg)ctx.Message;
                if (_host.Database.RequiresHandTransfers)
                {
                    _host.HandleDurableHandOffer(ctx.Session, offer, ctx.Channel, ctx.Method);
                    return;
                }
                if (!offer.IsExact || (ctx.Session.SupportsExactMoneyOffers &&
                    ctx.Method == DeliveryMethod.ReliableOrdered && ctx.Channel == PeerExt.ChannelFor(MsgType.MoneyOffer)))
                    HandleMoneyOffer(ctx.Session, offer);
            });
            dispatcher.RegisterDecoded(MsgType.MoneyTransfer, (in PacketDispatchContext ctx) =>
                HandleMoneyTransfer(ctx.Session, (MoneyTransferMsg)ctx.Message, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.WalletDelta, (in PacketDispatchContext ctx) =>
                HandleWalletDelta(ctx.Session, (WalletDeltaMsg)ctx.Message, ctx.WallNowMs));
        }

        // Vanilla uses ShopTaken + item sync. Legacy requests carry neither a reliable
        // market identity nor an operation ID and must never mutate world state.
        private void RejectLegacyShopRequest(WorldClientSession session)
        {
            if (session.Stage != PeerJoinStage.Playing) return;
            _host.TransportInternal.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                new OperationReceiptMsg
                {
                    OperationId = 0UL,
                    ClientRequestGuid = Guid.Empty,
                    Status = (byte)OperationReceiptStatus.Rejected,
                    DomainRevision = _host.Database.DomainRevision,
                    ResultPayload = System.Text.Encoding.UTF8.GetBytes("Legacy ShopRequest is disabled."),
                });
        }

        private void HandleMarketQuery(WorldClientSession session, MarketQueryMsg msg)
        {
            if (session.Stage != PeerJoinStage.Playing) return;
            MarketSnapshotMsg mSnap = _host.QueryAuthoritativeCargoMarket(msg) ?? _host.Economy.QueryMarket(msg);
            _host.TransportInternal.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, mSnap);
        }

        private void HandleShopTaken(WorldClientSession session, ShopTakenMsg shopTaken, long logicNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing || !WorldServerHost.IsFiniteInternal(shopTaken.Pos)) return;
            if (_host.IsManagedConsumablePrefab(session, shopTaken.PrefabIndex)) return;
            // On opt-in vanilla worlds do not let an unvalidated notice create
            // a cooldown or evict another customer's confirmed timer.
            if (session.SupportsShelfReservations || _host.BlocksUntrustedNativeShelfTaken(shopTaken)) return;
            bool vanilla = (session.ModFeatures & (ModFeatures.EconomyOverhaul | ModFeatures.BetterTradeBook)) == 0;
            shopTaken.RemainingMs = _host.RecordRecentShopTakenExternal(shopTaken, logicNowMs, preserveDeadline: vanilla);
            _host.BroadcastWithinBubbleInternal(session, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, shopTaken);
            // The buyer should hold the very same shelf to the same real-time deadline.
            // This notice is not a purchase receipt: native payment already happened independently.
            if (vanilla)
                _host.TransportInternal.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, shopTaken);
        }

        private void HandleMoneyOffer(WorldClientSession session, MoneyOfferMsg offer)
        {
            if (session.Stage != PeerJoinStage.Playing || offer.IsRelayRefusal ||
                offer.ToNetId == 0 || offer.ToNetId == session.NetId) return;
            bool beginsExact = offer.Kind == MoneyOfferKind.OfferExact;
            if ((beginsExact || offer.IsStatus) && !offer.Terms.IsDisplayable) return;
            offer.FromNetId = session.NetId;
            if (!_host.SessionsByNetIdInternal.TryGetValue(offer.ToNetId, out WorldClientSession target) ||
                target.Stage != PeerJoinStage.Playing || target.Routing.BubbleId != session.Routing.BubbleId)
            {
                if (beginsExact) ReplyToOffer(session, offer, MoneyOfferKind.UnavailableExact);
                return;
            }
            bool bothExact = session.SupportsExactMoneyOffers && target.SupportsExactMoneyOffers;
            if (offer.IsExact != bothExact)
            {
                if (beginsExact) ReplyToOffer(session, offer, MoneyOfferKind.UpgradeRequiredExact);
                return;
            }
            // Ingress uses the ordinary interactive MoneyOffer channel. Replies
            // and relays use one ordered market stream to each recipient.
            _host.TransportInternal.SendToPeer(target.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, offer);
        }

        private void ReplyToOffer(WorldClientSession session, MoneyOfferMsg offer, MoneyOfferKind reason)
        {
            _host.TransportInternal.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, offer.Refusal(reason));
        }

        private void HandleMoneyTransfer(WorldClientSession session, MoneyTransferMsg xfer, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing) return;
            xfer.FromNetId = session.NetId;
            xfer.Returned = false;
            if (!_host.Database.RequiresHandTransfers && xfer.Amount > 0 && xfer.Currency < 4 && xfer.ToNetId != 0 && xfer.ToNetId != session.NetId &&
                _host.SessionsByNetIdInternal.TryGetValue(xfer.ToNetId, out WorldClientSession rxSess) &&
                rxSess.Stage == PeerJoinStage.Playing)
            {
                OperationReceiptMsg rec = _host.Economy.TransferWallet(session.PlayerId, rxSess.PlayerId, Guid.NewGuid(), xfer.Currency, xfer.Amount, wallNowMs);
                if (rec.Status == (byte)OperationReceiptStatus.Applied)
                {
                    _host.TransportInternal.SendToPeer(rxSess.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, xfer);
                    _host.NotifyWalletChangedExternal(session.PlayerId);
                    _host.NotifyWalletChangedExternal(rxSess.PlayerId);
                    return;
                }
            }
            // A transfer notice must never be treated as a second wallet mutation.
            xfer.Returned = true;
            _host.TransportInternal.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, xfer);
            _host.NotifyWalletChangedExternal(session.PlayerId);
        }

        private void HandleWalletDelta(WorldClientSession session, WalletDeltaMsg wDelta, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing || wDelta.Delta == null)
                return;
            uint rawSeq = wDelta.Seq & 0x7FFFFFFFu;
            if (rawSeq == 0u) return;
            if (rawSeq <= session.LastWalletDeltaSeq || rawSeq <= session.LastQueuedWalletSeq)
            {
                _host.SendWalletSnapshotExternal(session);
                return;
            }
            session.LastQueuedWalletSeq = rawSeq;
            session.PendingWalletDeltas.Enqueue(new WorldClientSession.PendingWalletDelta
                { Message = wDelta, Deadline = wallNowMs + 20000 });
            DrainWalletDeltas(session, wallNowMs);
        }

        // AckSeq is cumulative. Never acknowledge a later delta while a preceding
        // purchase or sale is still waiting for its exact spawn/despawn.
        internal void DrainWalletDeltas(WorldClientSession session, long now)
        {
            if (session.DrainingWallet) return;
            session.DrainingWallet = true;
            try
            {
                var queue = session.PendingWalletDeltas;
                while (queue.Count != 0 && _host.IsCurrentTradeSession(session) && !_host.RequiresStorageRecovery)
                {
                    var head = queue.Peek();
                    var msg = head.Message;
                    bool shared = (msg.Seq & 0x80000000u) != 0u;
                    if (msg.TradeId != Guid.Empty)
                    {
                        if (!_host.TryCompleteTrade(session, msg, now, out bool applied, out bool retireUnpaid) &&
                            now < head.Deadline && queue.Count < 128) return;
                        // A cumulative wallet ACK covers denials too. For a participating
                        // captain send the actual existing WAL receipt, ordered immediately
                        // before the refreshed balance. No extra entry, history or new opcode.
                        if (applied && Array.Exists(session.EffectiveModApis ?? Array.Empty<NegotiatedModApiEntry>(),
                            m=>m!=null && m.ModId==VirtualCrewPayrollWire.Mod && (m.NegotiatedFlags&VirtualCrewPayrollWire.Flag)!=0) &&
                            _host.Economy.TryGetExternalCachedReceipt(session.PlayerId,msg.TradeId,now,out var proof,out ushort kind) &&
                            kind==(ushort)WalOpKind.WalletDelta)
                            _host.TransportInternal.SendToPeer(session.SessionId,PeerExt.MarketChannel,DeliveryMethod.ReliableOrdered,proof);
                        if (!applied)
                        {
                            bool firstRejection = _host.RememberRejectedTrade(session.PlayerId, msg.TradeId);
                            if (firstRejection && msg.Sale) _host.RetireRejectedSale(session,msg,now);
                            if (firstRejection && (retireUnpaid || (!msg.Sale && now >= head.Deadline)))
                                _host.RetireRejectedUnpaidPurchase(session, msg, now);
                            _host.SendGameplayNoticeExternal(session.NetId, 0u, GameplayNoticeKind.ActionUnavailable,
                                "The trade could not be confirmed. Your balance has been refreshed.");
                        }
                    }
                    else ApplyPlainDelta(session, msg, shared, now);
                    queue.Dequeue();
                    session.LastWalletDeltaSeq = msg.Seq & 0x7FFFFFFFu;
                    _host.BroadcastWalletStateToCrewExternal(session.PlayerId, excludeSessionId: 0u);
                    if (!shared && _host.Economy.IsPlayerUsingSharedWallet(session.PlayerId))
                        _host.SendCrewRosterToSessionExternal(session);
                }
            }
            finally { session.DrainingWallet = false; }
        }

        private void ApplyPlainDelta(WorldClientSession session, WalletDeltaMsg wDelta, bool deltaShared, long wallNowMs)
        {
            bool rejectedUnverifiedCredit = false;
            int deltaCount = Math.Min(4, wDelta.Delta.Length);
            for (int c = 0; c < deltaCount; c++)
            {
                if (wDelta.Delta[c] == 0) continue;
                if (_host.HasCanonicalCargoCredit && wDelta.Delta[c] > 0)
                {
                    rejectedUnverifiedCredit = true; // only verified server operations credit wallets
                    continue;
                }
                // Sequence idempotence is session-local, but receipts outlive both
                // subscription IDs and server restarts. Mint only after admission.
                _host.Economy.ApplyWalletDeltaExplicit(session.PlayerId, Guid.NewGuid(), c, wDelta.Delta[c], deltaShared, wallNowMs);
            }
            if (rejectedUnverifiedCredit)
                _host.SendGameplayNoticeExternal(session.NetId, 0u, GameplayNoticeKind.ActionUnavailable,
                    "This deposit was not recorded. This cargo-credit world accepts earnings only from server-authorized transactions.");
        }

        public bool IsSingleCrewMode => _host.Economy.IsSingleCrewMode;
        public ulong DomainRevision => _host.Database.DomainRevision;

        public MarketSnapshotMsg QueryMarket(MarketQueryMsg query)
            => _host.Economy.QueryMarket(query);

        public OperationReceiptMsg AdjustWallet(Guid playerId, int currencyRegion, int delta, bool allowDebt = false)
        {
            _host.Scheduler.AssertServerThread(nameof(AdjustWallet));
            if (playerId == Guid.Empty)
                throw new ArgumentException("PlayerId must not be empty.", nameof(playerId));
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            bool useShared = _host.Economy.IsPlayerUsingSharedWallet(playerId);
            OperationReceiptMsg receipt = _host.Economy.ApplyWalletDeltaExplicit(
                playerId,
                Guid.NewGuid(),
                currencyRegion,
                delta,
                useShared,
                nowMs,
                allowDebt);
            if ((OperationReceiptStatus)receipt.Status == OperationReceiptStatus.Applied)
                _host.NotifyWalletChangedExternal(playerId);
            return receipt;
        }

        public bool AdjustCrewTreasury(Guid crewId, int currencyRegion, int delta, bool allowDebt, out string error)
        {
            _host.Scheduler.AssertServerThread(nameof(AdjustCrewTreasury));
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            bool ok = _host.Economy.AdjustCrewTreasuryExplicit(crewId, currencyRegion, delta, allowDebt, nowMs, out error);
            if (ok) _host.NotifyCrewWalletChangedExternal(crewId);
            return ok;
        }

        public bool CreateContract(
            int originPortId,
            int destinationPortId,
            int goodPrefabIndex,
            int goodCount,
            int totalPrice,
            int currencyIndex,
            int dueDay,
            Guid crewId,
            out Guid contractId,
            out string error)
        {
            _host.Scheduler.AssertServerThread(nameof(CreateContract));
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return _host.Economy.PluginCreateContract(
                originPortId, destinationPortId, goodPrefabIndex, goodCount, totalPrice, currencyIndex, dueDay, crewId, nowMs,
                out contractId, out error);
        }

        public bool CompleteContract(Guid contractId, out string error)
        {
            _host.Scheduler.AssertServerThread(nameof(CompleteContract));
            Guid crewId = Guid.Empty;
            lock (_host.WalTx.SyncRoot)
            {
                if (_host.Database.Contracts.TryGetValue(contractId, out ContractRecord cr) && cr != null)
                    crewId = cr.CrewId;
            }
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            bool ok = _host.Economy.PluginCompleteContract(contractId, nowMs, out error);
            if (ok && crewId != Guid.Empty)
                _host.NotifyCrewWalletChangedExternal(crewId);
            return ok;
        }
    }
}
