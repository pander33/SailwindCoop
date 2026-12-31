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
        public ModPlatformDomainService ModPlatformService { get; private set; }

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
            SailCatalog = new SailCatalogService(_worldDir, EmitLog);
            CatalogOverrides = CatalogOverrideGuard.ValidateAndSummarize(ItemCatalog, VesselCatalog, Ports, SailCatalog, EmitLog);
            CatalogOverrideGuard.ReconcileWorldPin(Database, CatalogOverrides, EmitLog, readOnly: _offlineMaintenanceMode);
            WalTx = WalTransactionService.CreateStandardReplayRouter(Database, Wal, Receipts, Economy, ModApi, readOnlyMode: false);
            Storage.BindTransactionService(WalTx);
            Economy.Ports = Ports;
            Economy.VesselCatalog = VesselCatalog;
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
            ModPlatformService = new ModPlatformDomainService(this);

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
            Services.Register(Economy.MarketModifiers);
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
            Services.Register(SailCatalog);
            Services.Register(CatalogOverrides);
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
            Services.Register(ModPlatformService);

            RegisterCorePacketHandlers(Dispatcher);
        }

        private void RegisterCorePacketHandlers(PacketDispatcher dispatcher)
        {
            if (dispatcher == null) return;
            IServerPacketRegistrar[] registrars =
            {
                AuthService,
                BubbleService,
                VesselService,
                EconomyService,
                CrewService,
                HouseService,
                EnvironmentService,
                ModerationService,
                ModPlatformService,
            };
            for (int i = 0; i < registrars.Length; i++)
                dispatcher.RegisterAll(registrars[i]);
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
                OnAdminPeerDisconnected(sess.SessionId, "plugin-kick");
            }
        }

        internal void BanPlayerExternal(Guid playerId, string reason)
        {
            if (playerId == Guid.Empty) return;
            string safeId = playerId.ToString("N");
            if (!TryCommitAccessChange(nameof(ServerConfig.BlacklistIds), safeId, true, out _, out string note))
                throw new System.IO.IOException(note);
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
                OnAdminPeerDisconnected(toKick[i], "plugin-ban");
            }
        }
    }
}
