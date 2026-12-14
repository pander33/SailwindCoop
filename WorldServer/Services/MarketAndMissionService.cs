using System;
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
            dispatcher.RegisterDecoded(MsgType.MarketQuery, (in PacketDispatchContext ctx) =>
                _host.HandleMarketQueryExternal(ctx.Session, (MarketQueryMsg)ctx.Message));
            dispatcher.RegisterDecoded(MsgType.ShopRequest, (in PacketDispatchContext ctx) =>
                _host.HandleShopRequestExternal(ctx.Session, (ShopRequestMsg)ctx.Message, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.ShopTaken, (in PacketDispatchContext ctx) =>
                _host.HandleShopTakenExternal(ctx.Session, (ShopTakenMsg)ctx.Message, ctx.LogicNowMs));
            dispatcher.RegisterDecoded(MsgType.CrewMissionRequest, (in PacketDispatchContext ctx) =>
                _host.HandleCrewMissionRequestExternal(ctx.Session, (CrewMissionRequestMsg)ctx.Message, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.MissionReward, (in PacketDispatchContext ctx) =>
                _host.HandleMissionRewardExternal(ctx.Session, (MissionRewardMsg)ctx.Message, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.MoneyOffer, (in PacketDispatchContext ctx) =>
                _host.HandleMoneyOfferExternal(ctx.Session, (MoneyOfferMsg)ctx.Message));
            dispatcher.RegisterDecoded(MsgType.MoneyTransfer, (in PacketDispatchContext ctx) =>
                _host.HandleMoneyTransferExternal(ctx.Session, (MoneyTransferMsg)ctx.Message, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.WalletDelta, (in PacketDispatchContext ctx) =>
                _host.HandleWalletDeltaExternal(ctx.Session, (WalletDeltaMsg)ctx.Message, ctx.WallNowMs));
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
            OperationReceiptMsg receipt = _host.Economy.ApplyWalletDeltaExplicit(
                playerId,
                Guid.NewGuid(),
                currencyRegion,
                delta,
                allowDebt,
                nowMs);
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
