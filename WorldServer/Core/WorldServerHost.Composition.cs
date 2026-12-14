using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        public AdminCommandService AdminCommands { get; private set; }
        public PanelExtensionService PanelExtensions { get; private set; }
        public AuthAndJoinService AuthService { get; private set; }
        public VesselDomainService VesselService { get; private set; }
        public EconomyDomainService EconomyService { get; private set; }
        public ItemDomainService ItemService { get; private set; }
        public HouseDomainService HouseService { get; private set; }
        public WorldEnvironmentDomainService EnvironmentService { get; private set; }
        public CrewDomainService CrewService { get; private set; }
        public BubbleDomainService BubbleService { get; private set; }
        public ModerationDomainService ModerationService { get; private set; }

        private void InitializeCoreServices()
        {
            Services = new ServiceContainer();
            Events = new ServerEventBus(EmitLog);
            if (PluginHost != null)
            {
                PluginHost.EventBus = Events;
                PluginHost.EndpointsChanged = PublishActiveServerEndpointsAdvertisement;
            }
            Scheduler = new ServerScheduler(EmitLog, CurrentLogicMs);
            Scheduler.BindCurrentThreadAsServerThread();
            Dispatcher = new PacketDispatcher();
            Ports = new PortCatalogService(_worldDir, EmitLog);
            VesselCatalog = new VesselCatalogService(_worldDir, EmitLog);
            ItemCatalog = new ItemCatalogService(_worldDir, EmitLog);
            WalTx = new WalTransactionService(Database, Wal, Receipts, readOnlyMode: false);
            Economy.BindTransactionService(WalTx);
            Economy.Ports = Ports;
            Economy.VesselCatalog = VesselCatalog;
            ModApi.BindTransactionService(WalTx);
            Replication = new ScopedReplicationService(Sessions, Clusterer, Database, _transport);
            Ports.BerthsChanged += BroadcastCustomBerths;
            Economy.EventBus = Events;

            AdminCommands = new AdminCommandService(this);
            PanelExtensions = new PanelExtensionService(this);
            AuthService = new AuthAndJoinService(this);
            VesselService = new VesselDomainService(this);
            EconomyService = new EconomyDomainService(this);
            ItemService = new ItemDomainService(this);
            HouseService = new HouseDomainService(this);
            EnvironmentService = new WorldEnvironmentDomainService(this);
            CrewService = new CrewDomainService(this);
            BubbleService = new BubbleDomainService(this);
            ModerationService = new ModerationDomainService(this);

            Services.Register(this);
            Services.Register(Config);
            Services.Register(Database);
            Services.Register(Wal);
            Services.Register(Receipts);
            Services.Register(Checkpoints);
            Services.Register(Sessions);
            Services.Register(Storage);
            Services.Register(Identity);
            Services.Register(Clusterer);
            Services.Register(Handovers);
            Services.Register(Economy);
            Services.Register(Dice);
            Services.Register(Router);
            Services.Register(PluginHost);
            Services.Register(ModApi);
            Services.Register(ModRouter);
            Services.Register(Events);
            Services.Register(Scheduler);
            Services.Register(Dispatcher);
            Services.Register(Ports);
            Services.Register(VesselCatalog);
            Services.Register(ItemCatalog);
            Services.Register(WalTx);
            Services.Register(Replication);
            Services.Register(AdminCommands);
            Services.Register(PanelExtensions);
            Services.Register(AuthService);
            Services.Register(VesselService);
            Services.Register(EconomyService);
            Services.Register(ItemService);
            Services.Register(HouseService);
            Services.Register(EnvironmentService);
            Services.Register(CrewService);
            Services.Register(BubbleService);
            Services.Register(ModerationService);

            RegisterCorePacketHandlers(Dispatcher);
        }

        private void RegisterCorePacketHandlers(PacketDispatcher dispatcher)
        {
            if (dispatcher == null) return;
            dispatcher.RegisterDecoded(MsgType.HelloExt, (in PacketDispatchContext ctx) =>
                HandleHelloExt(ctx.Session, (HelloExtMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.SpawnSelect, (in PacketDispatchContext ctx) =>
                HandleSpawnSelect(ctx.Session, (SpawnSelectMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.ClientBootstrapReady, (in PacketDispatchContext ctx) =>
                HandleClientBootstrapReady(ctx.Session, (ClientBootstrapReadyMsg)ctx.Message, ctx.LogicNowMs));
            dispatcher.RegisterDecoded(MsgType.CrewActionRequest, (in PacketDispatchContext ctx) =>
                HandleCrewActionRequest(ctx.Session, (CrewActionRequestMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.CrewMissionRequest, (in PacketDispatchContext ctx) =>
                HandleCrewMissionRequest(ctx.Session, (CrewMissionRequestMsg)ctx.Message, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.MissionReward, (in PacketDispatchContext ctx) =>
                HandleMissionReward(ctx.Session, (MissionRewardMsg)ctx.Message, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.VesselPurchaseOrHouseRequest, (in PacketDispatchContext ctx) =>
                HandleVesselPurchaseOrHouseRequest(ctx.Session, (VesselPurchaseOrHouseRequestMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.PlayerCharacterState, (in PacketDispatchContext ctx) =>
                ApplyPlayerCharacterState(ctx.Session, (PlayerCharacterStateMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs, ignoreThrottle: false));
            dispatcher.RegisterDecoded(MsgType.BubbleCheckpoint, (in PacketDispatchContext ctx) =>
                HandleBubbleCheckpoint(ctx.Session, (BubbleCheckpointMsg)ctx.Message));
            dispatcher.RegisterDecoded(MsgType.ShopRequest, (in PacketDispatchContext ctx) =>
            {
                if (ctx.Session.Stage == PeerJoinStage.Playing)
                    HandleShopRequest(ctx.Session, (ShopRequestMsg)ctx.Message, ctx.WallNowMs);
            });
            dispatcher.RegisterDecoded(MsgType.MarketQuery, (in PacketDispatchContext ctx) =>
            {
                if (ctx.Session.Stage != PeerJoinStage.Playing) return;
                MarketSnapshotMsg mSnap = Economy.QueryMarket((MarketQueryMsg)ctx.Message);
                _transport.SendToPeer(ctx.Session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, mSnap);
            });
        }

        internal void NotifyWalletChangedExternal(Guid playerId)
        {
            BroadcastWalletStateToCrew(playerId, excludeSessionId: 0u);
        }

        internal void NotifyCrewWalletChangedExternal(Guid crewId)
        {
            BroadcastWalletStateForCrewId(crewId);
        }

        internal void PublishItemUpdateExternal(INetMessage msg)
        {
            PublishItemUpdate(msg);
        }

        internal VesselManifestDto BuildVesselManifestExternal(VesselRecord vessel)
            => BuildVesselManifest(vessel);

        internal long CurrentLogicMsExternal() => CurrentLogicMs();

        internal void BroadcastCrewRosterExternal() => BroadcastCrewRosterToAllPlaying();

        internal void NotifyVesselMetadataChangedExternal(VesselRecord vessel, string lifecycleKind)
        {
            if (vessel == null) return;
            BroadcastCrewRosterToAllPlaying();
            PublishVesselLifecycleEvent(lifecycleKind ?? "updated", vessel);
        }

        internal void BroadcastWorldClockExternal()
        {
            long logicNowMs = CurrentLogicMs();
            _lastClockBroadcastMs = logicNowMs;
            BroadcastWorldClockState(logicNowMs);
        }

        internal void SendGameplayNoticeExternal(uint targetNetId, uint bubbleId, GameplayNoticeKind kind, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var msg = new GameplayNoticeMsg
            {
                Kind = kind,
                Detail = SanitizeForLog(text, 180),
            };
            if (targetNetId != 0u)
            {
                Replication.SendToNetId(targetNetId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
                return;
            }
            if (bubbleId != 0u)
            {
                Replication.SendToBubble(bubbleId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
                return;
            }
            Replication.SendToAllPlaying(PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
        }

        internal void KickPeerExternal(uint netId, string reason)
        {
            if (_sessionsByNetId.TryGetValue(netId, out WorldClientSession sess))
            {
                string safeReason = string.IsNullOrWhiteSpace(reason) ? "Disconnected by server." : SanitizeForLog(reason, 128);
                _transport.DisconnectPeer(sess.SessionId, RejectReason.SessionLocked, safeReason);
                OnPeerDisconnected(sess.SessionId, "plugin-kick");
            }
        }

        internal void BanPlayerExternal(Guid playerId, string reason)
        {
            if (playerId == Guid.Empty) return;
            string safeId = playerId.ToString("N");
            Identity.Ban(safeId);
            if (!IdentityStore.ContainsMatchingIdentifier(Config.BlacklistIds, safeId))
            {
                Config.BlacklistIds.Add(safeId);
                SaveConfigSafe();
            }
            var toKick = new List<uint>();
            foreach (WorldClientSession sess in _sessionsById.Values)
            {
                Guid effPid = sess.EffectivePlayerId;
                if (effPid == playerId || Identity.IsBanned(effPid, sess.EffectivePubKeyHex))
                    toKick.Add(sess.SessionId);
            }
            string safeReason = string.IsNullOrWhiteSpace(reason) ? "Banned by server." : SanitizeForLog(reason, 128);
            for (int i = 0; i < toKick.Count; i++)
            {
                _transport.DisconnectPeer(toKick[i], RejectReason.SessionLocked, safeReason);
                OnPeerDisconnected(toKick[i], "plugin-ban");
            }
        }
    }
}
