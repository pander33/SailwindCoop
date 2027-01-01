using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        public const uint SystemServerEndpointsModId = 0x53574550u; // "SWEP"
        public const ushort SystemServerEndpointsKeyId = 1;

        private sealed class RegisteredV4Plugin
        {
            public IServerPlugin Instance;
            public PluginMetadata Metadata;
            public PluginPermission GrantedPermissions;
            public PluginFaultGuard FaultGuard;
            public V4PluginContext Context;
            public IDisposable LoaderHandle;
            public LegacyBridgeShim LegacyOwnerShim;
            public bool Started;
            // Monotonic for this registration. Scheduler.EnqueueMainThread also reads it on worker threads.
            public volatile bool Stopping;
            public bool Stopped;
            public bool CanDispatchCallbacks => !Stopping && !Stopped && !FaultGuard.Suspended;
        }

        private sealed class LegacyBridgeShim : ISailwindServerPlugin
        {
            private readonly PluginMetadata _meta;
            public LegacyBridgeShim(PluginMetadata meta) { _meta = meta; }
            public int TargetServerPluginApiVersion => ServerPluginHost.LatestServerPluginApiVersion;
            public string PluginGuid => _meta.Guid;
            public string DisplayName => _meta.DisplayName;
            public string Version => _meta.Version;
            public void Initialize(ISailwindServerContext context) { }
            public void Shutdown() { }
            public void OnServerTick(long serverTick, double deltaSeconds) { }
            public ModHookVerdict OnPeerAuthenticating(PeerAuthContext auth) => ModHookVerdict.Allow();
            public void OnPeerJoined(PeerSessionSnapshot peer) { }
            public void OnPeerLeft(PeerSessionSnapshot peer, string reason) { }
            public bool OnConsoleOrAdminCommand(AdminCommandContext cmd) => false;
            public ModHookVerdict OnBeforeEconomyOp(EconomyOpHookContext op) => ModHookVerdict.Allow();
            public ModHookVerdict OnBeforeItemOp(ItemOpHookContext op) => ModHookVerdict.Allow();
            public ModHookVerdict OnBeforeModStateWrite(ModStateWriteHookContext write) => ModHookVerdict.Allow();
            public ModHookVerdict OnBeforeModPacketRelay(ModPacketRelayHookContext packet) => ModHookVerdict.Allow();
        }

        // A v4 endpoint owner is represented by our own sealed no-op legacy
        // shim. Its actual validators, if any, are visible on the event bus.
        internal static bool IsV4EndpointOwnerShim(ISailwindServerPlugin instance) => instance is LegacyBridgeShim;

        private readonly List<RegisteredV4Plugin> _v4Plugins = new List<RegisteredV4Plugin>();
        private readonly ServiceContainer _pluginServices = new ServiceContainer();

        public int V4PluginCount => _v4Plugins.Count;

        private static bool MeetsMinimumVersion(string actual, string minimum)
        {
            if (string.IsNullOrWhiteSpace(minimum)) return true;
            return ModVersions.TryParse(actual, out var a) && ModVersions.TryParse(minimum, out var b) && a >= b;
        }

        private void CheckDependencies(PluginMetadata meta, bool requireStarted)
        {
            foreach (var dep in meta.Dependencies ?? Array.Empty<PluginDependencySpec>())
            {
                if (dep == null || dep.Optional) continue;
                var provider = _v4Plugins.Find(p => string.Equals(p.Metadata.Guid, dep.Guid?.Trim(), StringComparison.OrdinalIgnoreCase));
                if (provider == null || provider.Stopping || provider.Stopped || provider.FaultGuard.Suspended ||
                    (requireStarted && !provider.Started) || !MeetsMinimumVersion(provider.Metadata.Version, dep.MinVersion))
                    throw new InvalidOperationException("Required plugin unavailable: " + dep.Guid + " " + dep.MinVersion);
            }
        }

        internal bool IsV4Started(IServerPlugin plugin) =>
            _v4Plugins.Exists(p => ReferenceEquals(p.Instance, plugin) && p.Started && !p.Stopping && !p.Stopped);

        internal void CollectActiveV4PluginGuids(HashSet<string> dest)
        {
            if (dest == null) return;
            for (int i = 0; i < _v4Plugins.Count; i++)
            {
                RegisteredV4Plugin p = _v4Plugins[i];
                if (p == null || p.Stopping || p.Stopped || p.FaultGuard.Suspended || string.IsNullOrWhiteSpace(p.Metadata?.Guid))
                    continue;
                dest.Add(p.Metadata.Guid.Trim());
            }
        }

        public void RegisterServerPluginV4(
            IServerPlugin plugin,
            PluginPermission? permissionOverride = null,
            IDisposable loaderHandle = null,
            bool startImmediately = true)
        {
            if (plugin == null) throw new ArgumentNullException(nameof(plugin));
            PluginMetadata meta = plugin.Metadata ?? throw new InvalidOperationException("Server plugin Metadata must not be null.");
            if (meta.ApiVersion < 1 || meta.ApiVersion > PluginMetadata.CurrentApiVersion)
                throw new InvalidOperationException("Unsupported server plugin API version: " + meta.ApiVersion);
            if (!ModIdHasher.IsValidModGuid(meta.Guid, allowReservedCoopPrefix: true))
                throw new InvalidOperationException("Invalid server plugin GUID: " + meta.Guid);

            for (int i = 0; i < _v4Plugins.Count; i++)
            {
                if (string.Equals(_v4Plugins[i].Metadata.Guid, meta.Guid, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Duplicate server plugin GUID: " + meta.Guid);
            }

            CheckDependencies(meta, requireStarted: startImmediately);
            PluginPermission granted = permissionOverride.HasValue
                ? (meta.RequestedPermissions & permissionOverride.Value)
                : meta.RequestedPermissions;
            if (Config != null && Config.TryGetPluginPermissionCap(meta.Guid, out PluginPermission configCap))
                granted &= configCap;

            var shim = new LegacyBridgeShim(meta);
            var legacyContext = new ScopedServerPluginContext(this, shim);
            PluginHost.RegisterPlugin(shim, legacyContext, loaderHandle: null);

            var entry = new RegisteredV4Plugin
            {
                Instance = plugin,
                Metadata = meta,
                GrantedPermissions = granted,
                FaultGuard = new PluginFaultGuard(meta.Guid),
                LoaderHandle = loaderHandle,
                LegacyOwnerShim = shim,
            };
            entry.Context = new V4PluginContext(this, entry, legacyContext);
            _v4Plugins.Add(entry);
            Scheduler.ClearOwnerCancellation(meta.Guid);

            try
            {
                plugin.OnLoad(entry.Context);
                if (entry.Stopped) throw new InvalidOperationException("Plugin suspended during OnLoad: " + meta.Guid);
                if (startImmediately)
                {
                    plugin.OnStart(entry.Context);
                    entry.Started = !entry.Stopped;
                }
            }
            catch
            {
                TeardownV4Plugin(entry);
                _v4Plugins.Remove(entry);
                throw;
            }

            EmitLog("Loaded v4 server plugin: " + SanitizeForLog(meta.DisplayName) + " (" + SanitizeForLog(meta.Guid) + " v" + SanitizeForLog(meta.Version) + ")");
        }

        public void StartPendingV4Plugins()
        {
            for (int i = 0; i < _v4Plugins.Count; i++)
            {
                RegisteredV4Plugin p = _v4Plugins[i];
                if (p.Started || p.Stopping || p.Stopped || p.FaultGuard.Suspended) continue;
                try
                {
                    CheckDependencies(p.Metadata, requireStarted: true);
                    p.Instance.OnStart(p.Context);
                    p.Started = !p.Stopped;
                }
                catch (Exception ex)
                {
                    p.FaultGuard.ForceSuspend("OnStart", ex, EmitLog);
                    SuspendV4PluginAndDependents(p);
                }
            }
        }

        internal void ShutdownAllV4Plugins()
        {
            // The whole host is stopping. Fence every callback owner first, just as
            // in a dependency cascade; one OnStop cannot re-enter a later owner.
            // Retain original reverse order and DI until each cleanup finishes.
            var cleanup = new List<RegisteredV4Plugin>(_v4Plugins.Count);
            for (int i = _v4Plugins.Count - 1; i >= 0; i--)
                if (BeginTeardownV4Plugin(_v4Plugins[i])) cleanup.Add(_v4Plugins[i]);
            foreach (var plugin in cleanup)
                FinishTeardownV4Plugin(plugin);
            _v4Plugins.Clear();
            try { _pluginServices.Dispose(); } catch { }
        }

        private void HandleV4PluginFault(RegisteredV4Plugin entry, string site, Exception ex)
        {
            if (entry == null || entry.Stopping || entry.Stopped) return;
            if (entry.FaultGuard.RecordFault(site, ex, EmitLog))
                SuspendV4PluginAndDependents(entry);
        }

        private void SuspendV4PluginAndDependents(RegisteredV4Plugin entry)
        {
            // First mark the whole required-dependency closure, without calling any
            // plugin or logging hook. One consumer's OnStop can re-enter another
            // branch of the cascade before that branch would ordinarily stop.
            var faults = new List<KeyValuePair<RegisteredV4Plugin, string>>();
            var cleanup = new List<RegisteredV4Plugin>();
            void Mark(RegisteredV4Plugin current, string missing)
            {
                if (!BeginTeardownV4Plugin(current)) return;
                if (missing != null) faults.Add(new KeyValuePair<RegisteredV4Plugin, string>(current, missing));
                for (int i = _v4Plugins.Count - 1; i >= 0; i--)
                {
                    RegisteredV4Plugin dependent = _v4Plugins[i];
                    if (dependent.Stopping || dependent.Stopped) continue;
                    foreach (PluginDependencySpec dep in dependent.Metadata.Dependencies ?? Array.Empty<PluginDependencySpec>())
                    {
                        if (dep == null || dep.Optional || !string.Equals(dep.Guid?.Trim(), current.Metadata.Guid, StringComparison.OrdinalIgnoreCase))
                            continue;
                        Mark(dependent, current.Metadata.Guid);
                        break;
                    }
                }
                cleanup.Add(current);
            }
            Mark(entry, null);
            foreach (var fault in faults)
                fault.Key.FaultGuard.ForceSuspend("required dependency", new InvalidOperationException("Required plugin unavailable: " + fault.Value), EmitLog);
            // Finish in the original reverse/postorder: providers are still available
            // from DI throughout each consumer's cleanup, even though callbacks are fenced.
            foreach (var plugin in cleanup)
                FinishTeardownV4Plugin(plugin);
        }

        private void TeardownV4Plugin(RegisteredV4Plugin entry)
        {
            if (!BeginTeardownV4Plugin(entry)) return;
            FinishTeardownV4Plugin(entry);
        }

        private bool BeginTeardownV4Plugin(RegisteredV4Plugin entry)
        {
            if (entry == null || entry.Stopping) return false;
            entry.Stopping = true;
            // The legacy endpoint owner remains registered through OnStop for cleanup,
            // but no longer advertises endpoints or accepts inbound packets.
            var endpointOwner = PluginHost?.FindOwnerByPlugin(entry.LegacyOwnerShim);
            if (endpointOwner != null) endpointOwner.Suspended = true;
            // A dependent's OnStop can re-enter host code. Cancel existing timers before any
            // plugin cleanup runs; services still remain available until FinishTeardown.
            Scheduler?.CancelOwner(entry.Metadata.Guid);
            return true;
        }

        private void FinishTeardownV4Plugin(RegisteredV4Plugin entry)
        {
            // OnLoad may have acquired resources even if OnStart never completed.
            // Give every registered plugin one best-effort cleanup callback.
            try { entry.Instance.OnStop(); }
            catch (Exception ex) { EmitLog("[ServerPlugin] OnStop error for " + entry.Metadata.Guid + ": " + ex.Message); }
            string guid = entry.Metadata.Guid;
            lock (_submittedAtomicPacks)
            {
                entry.Stopped = true;
                Events?.UnsubscribeOwner(guid);
            }
            AdminCommands?.UnregisterOwner(guid);
            PanelExtensions?.UnregisterOwner(guid);
            _pluginServices.UnregisterOwner(guid);
            Ports?.UnregisterOwner(guid);
            Economy?.UnregisterMarketPriceModifiersByOwner(guid);
            lock (_submittedAtomicPacks)
            {
                if (_submittedAtomicPacks.RemoveAll(e => string.Equals(e.OwnerGuid, guid, StringComparison.OrdinalIgnoreCase)) > 0)
                {
                    _rawAtomicCatalogGeneration = new object();
                    _compiledAtomicCatalogPublication = null;
                }
            }
            (entry.Context?.ModNet as ModNetworkAdapter)?.ClearPendingRpcs();
            PluginHost?.RemovePluginAndEndpoints(entry.LegacyOwnerShim);
            try { entry.LoaderHandle?.Dispose(); } catch { }
            entry.LoaderHandle = null;
            entry.Instance = null;
            entry.Context = null;
        }

        internal void PublishVesselLifecycleEvent(string kind, VesselRecord vessel)
        {
            if (vessel == null) return;
            RecordLifecycle(kind, vessel);
            if (Events == null || !Events.HasSubscribers<VesselLifecycleEvent>()) return;
            Events.Publish(new VesselLifecycleEvent
            {
                Kind = kind ?? "",
                VesselId = vessel.VesselId,
                BoatIndex = vessel.BoatIndex,
                PrefabIndex = vessel.PrefabIndex,
                OwnerCrewId = vessel.OwnerCrewId,
            });
        }

        internal void PublishActiveServerEndpointsAdvertisement()
        {
            if (ModApi == null || PluginHost == null) return;
            List<KeyValuePair<uint, ushort>> active = PluginHost.GetActiveEndpointsSnapshot();
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write((byte)1); // format version
                bw.Write((ushort)Math.Min(ushort.MaxValue, active.Count));
                for (int i = 0; i < active.Count && i < ushort.MaxValue; i++)
                {
                    bw.Write(active[i].Key);
                    bw.Write(active[i].Value);
                }
                ModApi.TryWriteSystemState(
                    SystemServerEndpointsModId,
                    ModStateScope.Global,
                    SystemServerEndpointsKeyId,
                    Guid.Empty,
                    0u,
                    "",
                    ms.ToArray(),
                    ModVisibility.Public,
                    ModWritePolicy.ServerPluginOnly,
                    persistent: false,
                    delete: false,
                    out _);
            }
        }

        private sealed class V4PluginContext : IPluginContext
        {
            private readonly WorldServerHost _host;
            private readonly RegisteredV4Plugin _entry;
            private readonly ISailwindServerContext _legacy;

            public PluginMetadata Metadata => _entry.Metadata;
            public PluginPermission GrantedPermissions => _entry.GrantedPermissions;
            public bool HasPermission(PluginPermission permission) => (_entry.GrantedPermissions & permission) == permission;

            public IPluginLogger Logger { get; }
            public IServerEventBus Events { get; }
            public IPluginServiceRegistry Services { get; }
            public IWorldQueryService World { get; }
            public IPortCatalogContract Ports { get; }
            public IEconomyMutationService Economy { get; }
            public IItemMutationService Items { get; }
            public IVesselMutationService Vessels { get; }
            public IWorldControlService Control { get; }
            public IModerationService Moderation { get; }
            public IModNetworkService ModNet { get; }
            public IModStateService State { get; }
            public ICommandRegistry Commands { get; }
            public IPanelExtensionContract Panel { get; }
            public ISchedulerContract Scheduler { get; }
            public IPluginStorageService Storage { get; }
            public SailwindCoop.Server.Contracts.Atomics.IAtomicCatalogRegistrarV1 AtomicCatalog { get; }

            public V4PluginContext(WorldServerHost host, RegisteredV4Plugin entry, ISailwindServerContext legacy)
            {
                _host = host;
                _entry = entry;
                _legacy = legacy;

                Logger = new LoggerAdapter(host, entry.Metadata.Guid);
                Events = new EventBusAdapter(host, entry);
                Services = new ServiceRegistryAdapter(host, entry, this);
                World = new WorldQueryAdapter(host, legacy, this);
                Ports = new PortCatalogAdapter(host, this);
                Economy = new EconomyMutationAdapter(host, entry, this);
                Items = new ItemMutationAdapter(host, entry, this);
                Vessels = new VesselMutationAdapter(host, entry, this);
                Control = new WorldControlAdapter(host, this);
                Moderation = new ModerationAdapter(host, this);
                ModNet = new ModNetworkAdapter(host, entry, legacy, this);
                State = new ModStateAdapter(host.ModApi, this);
                Commands = new CommandRegistryAdapter(host, entry, this);
                Panel = new PanelExtensionAdapter(host, entry, this);
                Scheduler = new SchedulerAdapter(host, entry);
                Storage = new PluginStorageAdapter(host, legacy, entry.Metadata.Guid, this);
                AtomicCatalog = new AtomicCatalogRegistrarAdapter(host, entry, this);
            }

            public void Require(PluginPermission permission, string operation)
            {
                if (_entry.Stopped) throw new ObjectDisposedException(_entry.Metadata.Guid);
                if (!HasPermission(permission))
                {
                    throw new UnauthorizedAccessException(
                        "Plugin '" + _entry.Metadata.Guid + "' lacks permission " + permission + " for " + operation + ".");
                }
            }
        }

        private sealed class LoggerAdapter : IPluginLogger
        {
            private readonly WorldServerHost _host;
            private readonly string _guid;
            public LoggerAdapter(WorldServerHost host, string guid) { _host = host; _guid = SanitizeForLog(guid, 48); }
            public void Info(string message) => _host.EmitLog("[Plugin:" + _guid + "] " + SanitizeForLog(message, 256));
            public void Warning(string message) => _host.EmitLog("[Plugin:" + _guid + "][WARN] " + SanitizeForLog(message, 256));
            public void Error(string message) => _host.EmitLog("[Plugin:" + _guid + "][ERROR] " + SanitizeForLog(message, 256));
        }

        private sealed class EventBusAdapter : IServerEventBus
        {
            private readonly WorldServerHost _host;
            private readonly RegisteredV4Plugin _entry;
            public EventBusAdapter(WorldServerHost host, RegisteredV4Plugin entry) { _host = host; _entry = entry; }

            public IDisposable Subscribe<TEvent>(Action<TEvent> handler, ContractEventPriority priority = ContractEventPriority.Normal)
            {
                // Validation and planning callbacks receive live mutable objects.
                Type type = typeof(TEvent);
                PluginPermission required =
                    type == typeof(VesselSpawnPlanningEvent) || type == typeof(VesselActionValidatingEvent) ? PluginPermission.VesselMutate :
                    type == typeof(EconomyOpValidatingEvent) ? PluginPermission.EconomyMutate :
                    type == typeof(ItemOpValidatingEvent) ? PluginPermission.ItemMutate :
                    type == typeof(ModStateWriteValidatingEvent) ? PluginPermission.ModStateWrite :
                    type == typeof(ModPacketRelayValidatingEvent) ? PluginPermission.ModNetwork :
                    type == typeof(PeerAuthenticatingEvent) ? PluginPermission.Moderation :
                    type == typeof(CrewActionValidatingEvent) || type == typeof(SleepWarpValidatingEvent) ? PluginPermission.WorldControl :
                    PluginPermission.WorldRead;
                // The two economic validators participate in the atomic
                // readiness read point. Keep unrelated subscribers unchanged.
                if (type == typeof(EconomyOpValidatingEvent) || type == typeof(ItemOpValidatingEvent))
                    lock (_host._submittedAtomicPacks)
                        return SubscribeChecked(handler, priority, required);
                return SubscribeChecked(handler, priority, required);
            }

            private IDisposable SubscribeChecked<TEvent>(Action<TEvent> handler, ContractEventPriority priority, PluginPermission required)
            {
                if (_entry.Stopped) throw new ObjectDisposedException(_entry.Metadata.Guid);
                _entry.Context.Require(required, "Subscribe " + typeof(TEvent).Name);
                if (handler == null) throw new ArgumentNullException(nameof(handler));
                return _host.Events.Subscribe(
                    (TEvent evt) =>
                    {
                        if (_entry.CanDispatchCallbacks)
                            handler(evt);
                    },
                    (ServerEventPriority)(byte)priority,
                    ownerKey: _entry.Metadata.Guid,
                    faultHandler: ex => _host.HandleV4PluginFault(_entry, "Event:" + typeof(TEvent).Name, ex));
            }
        }

        private sealed class ServiceRegistryAdapter : IPluginServiceRegistry
        {
            private readonly WorldServerHost _host;
            private readonly RegisteredV4Plugin _entry;
            private readonly V4PluginContext _ctx;
            private readonly HashSet<Type> _reportedTypeIdentityMismatches = new HashSet<Type>();
            public ServiceRegistryAdapter(WorldServerHost host, RegisteredV4Plugin entry, V4PluginContext ctx) { _host = host; _entry = entry; _ctx = ctx; }

            public void Register<TService>(TService instance) where TService : class
            {
                _ctx.Require(PluginPermission.ServiceExchange, nameof(Register));
                _host._pluginServices.Register(instance, _entry.Metadata.Guid);
            }

            public bool TryGet<TService>(out TService service) where TService : class
            {
                service = null;
                if (_entry.Stopped) return false;
                if (_host._pluginServices.TryGet(out service)) return true;
                if (!_reportedTypeIdentityMismatches.Contains(typeof(TService)) &&
                    _host._pluginServices.HasDifferentIdentity(typeof(TService)))
                {
                    _reportedTypeIdentityMismatches.Add(typeof(TService));
                    _host.EmitLog("[ServerPlugin] Plugin " + SanitizeForLog(_entry.Metadata.Guid) +
                        " service type identity mismatch: " + SanitizeForLog(typeof(TService).FullName, 160) +
                        " is registered with a different CLR assembly identity. Co-package typed service entry points in one DLL; separate plugin load contexts keep private types distinct.");
                }
                return false;
            }
        }

        private sealed class WorldQueryAdapter : IWorldQueryService
        {
            private readonly WorldServerHost _host;
            private readonly ISailwindServerContext _legacy;
            private readonly V4PluginContext _ctx;

            public WorldQueryAdapter(WorldServerHost host, ISailwindServerContext legacy, V4PluginContext ctx)
            {
                _host = host;
                _legacy = legacy;
                _ctx = ctx;
            }

            public long CurrentServerTick => _legacy.CurrentServerTick;
            public int GameDay => _legacy.GameDay;
            public float TimeOfDay => _legacy.TimeOfDay;
            public string WorldId => _legacy.WorldId;
            public bool IsPaused => _legacy.World.IsPaused;
            public int StartRegion => _legacy.World.StartRegion;
            public ulong EconomyRevision => _legacy.World.EconomyRevision;
            public bool IsSingleCrewMode => _legacy.World.IsSingleCrewMode;

            public IReadOnlyList<PeerSnapshot> GetOnlinePeers()
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(GetOnlinePeers));
                IReadOnlyList<PeerSessionSnapshot> src = _legacy.GetOnlinePeers();
                var res = new PeerSnapshot[src.Count];
                for (int i = 0; i < src.Count; i++) res[i] = ServerPluginHost.ToPeerSnapshot(src[i]);
                return res;
            }

            public bool TryGetPeerByNetId(uint netId, out PeerSnapshot peer)
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(TryGetPeerByNetId));
                if (_legacy.TryGetPeerByNetId(netId, out PeerSessionSnapshot s))
                {
                    peer = ServerPluginHost.ToPeerSnapshot(s);
                    return true;
                }
                peer = null;
                return false;
            }

            public IReadOnlyList<VesselSnapshot> GetVessels()
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(GetVessels));
                IReadOnlyList<VesselWorldSnapshot> src = _legacy.World.GetVessels();
                var res = new VesselSnapshot[src.Count];
                for (int i = 0; i < src.Count; i++)
                {
                    VesselWorldSnapshot v = src[i];
                    res[i] = new VesselSnapshot
                    {
                        VesselId = v.VesselId,
                        BoatIndex = v.BoatIndex,
                        PrefabIndex = v.PrefabIndex,
                        HullName = v.HullName,
                        CustomName = v.CustomName,
                        OwnerCrewId = v.OwnerCrewId,
                        OwnerCrewName = v.OwnerCrewName,
                        SimState = (ContractVesselSimState)(byte)v.SimState,
                        BubbleId = v.BubbleId,
                        X = v.X,
                        Y = v.Y,
                        Z = v.Z,
                        HeadingDeg = v.HeadingDeg,
                        SpeedMps = v.SpeedMps,
                        AnchorSet = v.AnchorSet,
                        MooredCount = v.MooredCount,
                        HullDamage = v.HullDamage,
                        WaterLevel = v.WaterLevel,
                        Oakum = v.Oakum,
                    };
                }
                return res;
            }

            public IReadOnlyList<PlayerSnapshot> GetPlayers(bool includeOffline = true)
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(GetPlayers));
                IReadOnlyList<PlayerWorldSnapshot> src = _legacy.World.GetPlayers(includeOffline);
                var res = new PlayerSnapshot[src.Count];
                for (int i = 0; i < src.Count; i++)
                {
                    PlayerWorldSnapshot p = src[i];
                    res[i] = new PlayerSnapshot
                    {
                        PlayerId = p.PlayerId,
                        Name = p.Name,
                        IsOnline = p.IsOnline,
                        NetId = p.NetId,
                        BubbleId = p.BubbleId,
                        IsBubbleLeader = p.IsBubbleLeader,
                        CrewId = p.CrewId,
                        CrewName = p.CrewName,
                        AboardBoatIndex = p.AboardBoatIndex,
                        SupportKind = (ContractSupportAnchorKind)(byte)p.SupportKind,
                        SupportSceneKey = p.SupportSceneKey,
                        X = p.X,
                        Y = p.Y,
                        Z = p.Z,
                        Currencies = p.Currencies,
                        IsSleeping = p.IsSleeping,
                        LastSeenUtcMs = p.LastSeenUtcMs,
                    };
                }
                return res;
            }

            public IReadOnlyList<BubbleSnapshot> GetActiveBubbles()
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(GetActiveBubbles));
                IReadOnlyList<BubbleWorldSnapshot> src = _legacy.World.GetActiveBubbles();
                var res = new BubbleSnapshot[src.Count];
                for (int i = 0; i < src.Count; i++)
                {
                    BubbleWorldSnapshot b = src[i];
                    res[i] = new BubbleSnapshot
                    {
                        BubbleId = b.BubbleId,
                        BubbleEpoch = b.BubbleEpoch,
                        LeaderNetId = b.LeaderNetId,
                        CentroidX = b.CentroidX,
                        CentroidZ = b.CentroidZ,
                        MemberNetIds = b.MemberNetIds,
                        SimulatedBoatIndices = b.SimulatedBoatIndices,
                        HasWind = b.HasWind,
                        WindX = b.WindX,
                        WindZ = b.WindZ,
                    };
                }
                return res;
            }

            public EconomySnapshot GetEconomySnapshot()
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(GetEconomySnapshot));
                EconomyWorldSnapshot e = _legacy.World.GetEconomySnapshot();
                var ports = new PortMarketSnapshot[e.Ports.Length];
                for (int i = 0; i < e.Ports.Length; i++)
                {
                    PortMarketWorldSnapshot p = e.Ports[i];
                    var goods = new MarketGoodSnapshot[p.DatabaseGoods.Length];
                    for (int g = 0; g < p.DatabaseGoods.Length; g++)
                    {
                        goods[g] = new MarketGoodSnapshot
                        {
                            GoodId = p.DatabaseGoods[g].GoodId,
                            Supply = p.DatabaseGoods[g].Supply,
                            BasePrice = p.DatabaseGoods[g].BasePrice,
                            CurrentPrice = p.DatabaseGoods[g].CurrentPrice,
                        };
                    }
                    ports[i] = new PortMarketSnapshot
                    {
                        PortIndex = p.PortIndex,
                        Bonus = p.Bonus,
                        Supply = p.Supply,
                        PortRevision = p.PortRevision,
                        AvailableToBuy = p.AvailableToBuy,
                        AllowsConversion = p.AllowsConversion,
                        CurrencyBuys = p.CurrencyBuys,
                        CurrencySells = p.CurrencySells,
                        CurrencyQuoteTimes = p.CurrencyQuoteTimes,
                        QuoteUtcMs = p.QuoteUtcMs,
                        QuoteCurrencyIndex = p.QuoteCurrencyIndex,
                        BuyPrices = p.BuyPrices,
                        SellPrices = p.SellPrices,
                        DatabaseGoods = goods,
                    };
                }
                var demand = new DemandEventSnapshot[e.DemandEvents.Length];
                for (int i = 0; i < e.DemandEvents.Length; i++)
                {
                    DemandEventWorldSnapshot d = e.DemandEvents[i];
                    demand[i] = new DemandEventSnapshot
                    {
                        EventId = d.EventId,
                        DemandPort = d.DemandPort,
                        ProducerPort = d.ProducerPort,
                        GoodIndex = d.GoodIndex,
                        StartDay = d.StartDay,
                        Amount = d.Amount,
                        Added = d.Added,
                    };
                }
                var regional = new RegionalEventSnapshot[e.RegionalEvents.Length];
                for (int i = 0; i < e.RegionalEvents.Length; i++)
                {
                    RegionalEventWorldSnapshot r = e.RegionalEvents[i];
                    regional[i] = new RegionalEventSnapshot
                    {
                        PortIndex = r.PortIndex,
                        EventCode = r.EventCode,
                        StartDay = r.StartDay,
                        EndDay = r.EndDay,
                    };
                }
                var contracts = new ContractSnapshot[e.ActiveContracts.Length];
                for (int i = 0; i < e.ActiveContracts.Length; i++)
                {
                    ContractWorldSnapshot c = e.ActiveContracts[i];
                    contracts[i] = new ContractSnapshot
                    {
                        ContractId = c.ContractId,
                        OriginPortId = c.OriginPortId,
                        DestinationPortId = c.DestinationPortId,
                        GoodPrefabIndex = c.GoodPrefabIndex,
                        GoodCount = c.GoodCount,
                        DeliveredCount = c.DeliveredCount,
                        TotalPrice = c.TotalPrice,
                        CurrencyIndex = c.CurrencyIndex,
                        DueDay = c.DueDay,
                        CrewId = c.CrewId,
                        Completed = c.Completed,
                        CargoItemIds = c.CargoItemIds,
                    };
                }
                var crews = new CrewSnapshot[e.Crews.Length];
                for (int i = 0; i < e.Crews.Length; i++)
                {
                    CrewWorldSnapshot cr = e.Crews[i];
                    crews[i] = new CrewSnapshot
                    {
                        CrewId = cr.CrewId,
                        Name = cr.Name,
                        UseSharedTreasury = cr.UseSharedTreasury,
                        IsGlobalSingleCrew = cr.IsGlobalSingleCrew,
                        IsExplicitTeam = cr.IsExplicitTeam,
                        Treasury = cr.Treasury,
                        MemberCount = cr.MemberCount,
                        OwnedVesselIds = cr.OwnedVesselIds,
                    };
                }
                return new EconomySnapshot
                {
                    EconomyRevision = e.EconomyRevision,
                    Sources = (ContractEconomySourceFlags)(byte)e.Sources,
                    FxDay = e.FxDay,
                    CurrencyRates = e.CurrencyRates,
                    CurrencyCloses = e.CurrencyCloses,
                    Ports = ports,
                    DemandEvents = demand,
                    RegionalEvents = regional,
                    ActiveContracts = contracts,
                    Crews = crews,
                };
            }

            public IReadOnlyList<ItemSnapshot> GetItems(bool includeTombstones = false)
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(GetItems));
                return MapItems(_legacy.World.GetItems(includeTombstones));
            }

            public bool TryGetItem(uint itemId, out ItemSnapshot item)
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(TryGetItem));
                if (_legacy.World.TryGetItem(itemId, out ItemWorldSnapshot s))
                {
                    item = MapItem(s);
                    return true;
                }
                item = null;
                return false;
            }

            public IReadOnlyList<ItemSnapshot> GetNearbyItems(Guid playerId, float radiusMeters = 15f)
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(GetNearbyItems));
                return MapItems(_legacy.World.GetNearbyItems(playerId, radiusMeters));
            }

            public bool TryGetVesselOwnerCrew(Guid vesselId, out Guid crewId)
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(TryGetVesselOwnerCrew));
                return _legacy.TryGetVesselOwnerCrew(vesselId, out crewId);
            }

            public bool IsPlayerInVesselCrew(Guid vesselId, Guid playerId)
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(IsPlayerInVesselCrew));
                return _legacy.IsPlayerInVesselCrew(vesselId, playerId);
            }

            private static ItemSnapshot[] MapItems(IReadOnlyList<ItemWorldSnapshot> src)
            {
                var res = new ItemSnapshot[src.Count];
                for (int i = 0; i < src.Count; i++) res[i] = MapItem(src[i]);
                return res;
            }

            private static ItemSnapshot MapItem(ItemWorldSnapshot s) => new ItemSnapshot
            {
                ItemId = s.ItemId,
                PrefabIndex = s.PrefabIndex,
                Placement = (ContractItemPlacementKind)(byte)s.Placement,
                VesselId = s.VesselId,
                BoatIndex = s.BoatIndex,
                ParentItemId = s.ParentItemId,
                HolderPlayerId = s.HolderPlayerId,
                SlotKey = s.SlotKey,
                Health = s.Health,
                Amount = s.Amount,
                HasRealPos = s.HasRealPos,
                RealX = s.RealX,
                RealY = s.RealY,
                RealZ = s.RealZ,
            };
        }

        private sealed class PortCatalogAdapter : IPortCatalogContract
        {
            private readonly WorldServerHost _host;
            private readonly V4PluginContext _ctx;
            public PortCatalogAdapter(WorldServerHost host, V4PluginContext ctx) { _host = host; _ctx = ctx; }

            public IReadOnlyList<PortInfoSnapshot> GetVanillaPorts()
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(GetVanillaPorts));
                IReadOnlyList<PortCatalogEntry> src = _host.Ports.GetVanillaPorts();
                var res = new PortInfoSnapshot[src.Count];
                for (int i = 0; i < src.Count; i++) res[i] = MapPort(src[i]);
                return res;
            }

            public bool TryGetPort(int portIndex, out PortInfoSnapshot port)
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(TryGetPort));
                if (_host.Ports.TryGetPort(portIndex, out PortCatalogEntry e))
                {
                    port = MapPort(e);
                    return true;
                }
                port = null;
                return false;
            }

            public bool FindNearestPort(WorldVec3 realPos, out PortInfoSnapshot nearest, out float distanceMeters)
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(FindNearestPort));
                if (_host.Ports.FindNearestPort(new Vector3(realPos.X, realPos.Y, realPos.Z), out PortCatalogEntry e, out distanceMeters))
                {
                    nearest = MapPort(e);
                    return true;
                }
                nearest = null;
                return false;
            }

            public bool HasSurveyedAnchorage(int portIndex)
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(HasSurveyedAnchorage));
                return _host.Ports.HasSurveyedAnchorage(portIndex);
            }

            public IReadOnlyList<PierBerthInfo> GetBerthsForPort(int portIndex)
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(GetBerthsForPort));
                IReadOnlyList<VesselSpawnService.PierBerthSpec> src = _host.Ports.GetBerthsForPort(portIndex);
                var res = new PierBerthInfo[src.Count];
                for (int i = 0; i < src.Count; i++)
                {
                    VesselSpawnService.PierBerthSpec b = src[i];
                    res[i] = new PierBerthInfo
                    {
                        Position = new WorldVec3(b.Pos.x, b.Pos.y, b.Pos.z),
                        Rotation = new WorldQuat(b.Rot.x, b.Rot.y, b.Rot.z, b.Rot.w),
                        FirstBollard = b.BollardA,
                        SecondBollard = b.BollardB,
                    };
                }
                return res;
            }

            public void RegisterCustomPort(PortInfoSnapshot port, PierBerthInfo[] berths = null, AnchorageInfo anchorage = null)
            {
                _ctx.Require(PluginPermission.CustomPorts, nameof(RegisterCustomPort));
                _host.Scheduler.AssertServerThread(nameof(RegisterCustomPort));
                if (port == null) throw new ArgumentNullException(nameof(port));
                VesselSpawnService.PierBerthSpec[] mappedBerths = Array.Empty<VesselSpawnService.PierBerthSpec>();
                if (berths != null && berths.Length > 0)
                {
                    mappedBerths = new VesselSpawnService.PierBerthSpec[berths.Length];
                    for (int i = 0; i < berths.Length; i++)
                        mappedBerths[i] = ToBerthSpec(berths[i]);
                }
                _host.Ports.RegisterCustomPort(new CustomPortRegistration
                {
                    PortIndex = port.PortIndex,
                    Name = port.Name ?? "",
                    Region = port.Region,
                    IsShipyardHub = port.IsShipyardHub,
                    Position = new Vector3(port.X, 0f, port.Z),
                    Berths = mappedBerths,
                    Anchorage = anchorage != null ? ToAnchorageSpec(anchorage) : null,
                }, _ctx.Metadata.Guid);
            }

            public void RegisterCustomBerth(int portIndex, PierBerthInfo berth)
            {
                _ctx.Require(PluginPermission.CustomPorts, nameof(RegisterCustomBerth));
                _host.Scheduler.AssertServerThread(nameof(RegisterCustomBerth));
                _host.Ports.RegisterCustomBerth(portIndex, ToBerthSpec(berth), _ctx.Metadata.Guid);
            }

            public void RegisterCustomAnchorage(int portIndex, AnchorageInfo anchorage)
            {
                _ctx.Require(PluginPermission.CustomPorts, nameof(RegisterCustomAnchorage));
                _host.Scheduler.AssertServerThread(nameof(RegisterCustomAnchorage));
                _host.Ports.RegisterCustomAnchorage(portIndex, ToAnchorageSpec(anchorage), _ctx.Metadata.Guid);
            }

            private static PortInfoSnapshot MapPort(PortCatalogEntry e) => new PortInfoSnapshot
            {
                PortIndex = e.PortIndex,
                Name = e.Name,
                Region = e.Region,
                IsShipyardHub = e.IsShipyardHub,
                X = e.X,
                Z = e.Z,
            };

            private static VesselSpawnService.PierBerthSpec ToBerthSpec(PierBerthInfo b) =>
                new VesselSpawnService.PierBerthSpec(
                    new Vector3(b.Position.X, b.Position.Y, b.Position.Z),
                    new Quaternion(b.Rotation.X, b.Rotation.Y, b.Rotation.Z, b.Rotation.W),
                    b.FirstBollard,
                    b.SecondBollard);

            private static VesselSpawnService.AnchorageSpec ToAnchorageSpec(AnchorageInfo a) =>
                new VesselSpawnService.AnchorageSpec(
                    new Vector3(a.Origin.X, a.Origin.Y, a.Origin.Z),
                    new Vector3(a.Waterward.X, a.Waterward.Y, a.Waterward.Z),
                    new Vector3(a.Lateral.X, a.Lateral.Y, a.Lateral.Z),
                    a.WaterlineY,
                    new Quaternion(a.Rotation.X, a.Rotation.Y, a.Rotation.Z, a.Rotation.W),
                    a.Columns,
                    a.ColSpacing,
                    a.RowSpacing);
        }

        private sealed class EconomyMutationAdapter : IEconomyMutationService
        {
            private readonly WorldServerHost _host;
            private readonly RegisteredV4Plugin _entry;
            private readonly V4PluginContext _ctx;
            public EconomyMutationAdapter(WorldServerHost host, RegisteredV4Plugin entry, V4PluginContext ctx) { _host = host; _entry = entry; _ctx = ctx; }

            private T RunAttributed<T>(Func<T> fn)
            {
                string prev = _host.Economy.AmbientPluginGuid;
                _host.Economy.AmbientPluginGuid = _entry.Metadata.Guid;
                try { return fn(); }
                finally { _host.Economy.AmbientPluginGuid = prev; }
            }

            public bool AdjustWallet(Guid playerId, int currencyRegion, int delta, bool allowDebt = false)
            {
                _ctx.Require(PluginPermission.EconomyMutate, nameof(AdjustWallet));
                OperationReceiptMsg receipt = RunAttributed(() => _host.EconomyService.AdjustWallet(playerId, currencyRegion, delta, allowDebt));
                return (OperationReceiptStatus)receipt.Status == OperationReceiptStatus.Applied;
            }

            public bool AdjustCrewTreasury(Guid crewId, int currencyRegion, int delta, bool allowDebt = false)
            {
                _ctx.Require(PluginPermission.EconomyMutate, nameof(AdjustCrewTreasury));
                return RunAttributed(() => _host.EconomyService.AdjustCrewTreasury(crewId, currencyRegion, delta, allowDebt, out _));
            }

            public IDisposable RegisterMarketPriceModifier(string modifierId, Func<int, int, float, float> modifier)
            {
                _ctx.Require(PluginPermission.EconomyMutate, nameof(RegisterMarketPriceModifier));
                return _host.Economy.MarketModifiers.RegisterOwned(
                    modifierId,
                    modifier,
                    ownerKey: _entry.Metadata.Guid,
                    faultHandler: ex => _host.HandleV4PluginFault(_entry, "MarketPriceModifier:" + modifierId, ex),
                    ownerActive: () => _entry.CanDispatchCallbacks);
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
                _ctx.Require(PluginPermission.EconomyMutate, nameof(CreateContract));
                Guid created = Guid.Empty;
                string err = "";
                bool ok = RunAttributed(() => _host.EconomyService.CreateContract(
                    originPortId, destinationPortId, goodPrefabIndex, goodCount, totalPrice, currencyIndex, dueDay, crewId,
                    out created, out err));
                contractId = created;
                error = err;
                return ok;
            }

            public bool CompleteContract(Guid contractId, out string error)
            {
                _ctx.Require(PluginPermission.EconomyMutate, nameof(CompleteContract));
                string err = "";
                bool ok = RunAttributed(() => _host.EconomyService.CompleteContract(contractId, out err));
                error = err;
                return ok;
            }
        }

        private sealed class ItemMutationAdapter : IItemMutationService, IVesselItemFixtureService
        {
            private readonly WorldServerHost _host;
            private readonly RegisteredV4Plugin _entry;
            private readonly V4PluginContext _ctx;
            public ItemMutationAdapter(WorldServerHost host, RegisteredV4Plugin entry, V4PluginContext ctx) { _host = host; _entry = entry; _ctx = ctx; }

            public bool SpawnItem(
                int prefabIndex,
                ContractItemPlacementKind placement,
                Guid vesselId,
                WorldVec3 pos,
                WorldQuat rot,
                Guid ownerPlayerId,
                Guid ownerCrewId,
                out uint itemId,
                out string error)
            {
                _ctx.Require(PluginPermission.ItemMutate, nameof(SpawnItem));
                bool ok = _host.ItemService.SpawnItem(
                    prefabIndex,
                    (ItemPlacementKind)(byte)placement,
                    vesselId,
                    new Vector3(pos.X, pos.Y, pos.Z),
                    new Quaternion(rot.X, rot.Y, rot.Z, rot.W),
                    ownerPlayerId,
                    ownerCrewId,
                    out itemId,
                    out error);
                if (ok && _host.PluginHost.EventBus.HasSubscribers<ItemSpawnedEvent>())
                {
                    _host.PluginHost.EventBus.Publish(new ItemSpawnedEvent
                    {
                        ItemId = itemId,
                        PrefabIndex = prefabIndex,
                        Placement = placement,
                        VesselId = vesselId,
                        OwnerPlayerId = ownerPlayerId,
                        OwnerCrewId = ownerCrewId,
                        SourcePluginGuid = _entry.Metadata.Guid,
                    });
                }
                return ok;
            }

            public bool TryCaptureScope(uint senderNetId, ulong worldEpoch, uint bubbleId, uint bubbleEpoch, Guid vesselId,
                uint vesselGeneration, out VesselItemFixtureScope scope, out string error)
            {
                _ctx.Require(PluginPermission.ItemMutate | PluginPermission.ModNetwork, nameof(TryCaptureScope));
                return _host.TryCaptureItemFixtureScope(_entry.Metadata.Guid, senderNetId, worldEpoch, bubbleId,
                    bubbleEpoch, vesselId, vesselGeneration, out scope, out error);
            }

            public bool TryReadNailState(VesselItemFixtureScope scope, uint itemId, out uint revision, out bool nailed, out string error)
            {
                _ctx.Require(PluginPermission.ItemMutate | PluginPermission.ModNetwork, nameof(TryReadNailState));
                return _host.TryGetFixtureNailState(_entry.Metadata.Guid, scope, itemId, out revision, out nailed, out error);
            }

            public bool TrySetNailed(VesselItemFixtureScope scope, uint itemId, uint expectedRevision, bool nailed,
                out uint revision, out string error)
            {
                _ctx.Require(PluginPermission.ItemMutate | PluginPermission.ModNetwork, nameof(TrySetNailed));
                return _host.TrySetItemFixtureNailed(_entry.Metadata.Guid, scope, itemId, expectedRevision, nailed,
                    out revision, out error);
            }

            public bool DespawnItem(uint itemId, out string error)
            {
                _ctx.Require(PluginPermission.ItemMutate, nameof(DespawnItem));
                int prefabIndex = _host.Database.Items.TryGetValue(itemId, out ItemRecord before) && before != null
                    ? before.PrefabIndex
                    : 0;
                bool ok = _host.ItemService.DespawnItem(itemId, out error);
                if (ok)
                {
                    _host.ModCompat?.RemoveCompatItemDetails(itemId);
                    if (_host.PluginHost.EventBus.HasSubscribers<ItemDespawnedEvent>())
                    {
                        _host.PluginHost.EventBus.Publish(new ItemDespawnedEvent
                        {
                            ItemId = itemId,
                            PrefabIndex = prefabIndex,
                            Reason = "PluginDespawn",
                            SourcePluginGuid = _entry.Metadata.Guid,
                        });
                    }
                }
                return ok;
            }

            public bool SetItemOwner(uint itemId, Guid ownerPlayerId, Guid ownerCrewId, byte accessMode, out string error)
            {
                _ctx.Require(PluginPermission.ItemMutate, nameof(SetItemOwner));
                if (!Enum.IsDefined(typeof(ItemAccessMode), accessMode))
                {
                    error = "Invalid item access mode.";
                    return false;
                }
                Guid oldPlayerId = Guid.Empty;
                Guid oldCrewId = Guid.Empty;
                if (_host.Database.Items.TryGetValue(itemId, out ItemRecord before) && before != null)
                {
                    oldPlayerId = before.OwnerPlayerId;
                    oldCrewId = before.OwnerCrewId;
                }
                bool ok = _host.ItemService.SetItemOwner(itemId, ownerPlayerId, ownerCrewId, (ItemAccessMode)accessMode, out error);
                if (ok && _host.PluginHost.EventBus.HasSubscribers<ItemTransferredEvent>())
                {
                    _host.PluginHost.EventBus.Publish(new ItemTransferredEvent
                    {
                        ItemId = itemId,
                        OldOwnerPlayerId = oldPlayerId,
                        NewOwnerPlayerId = ownerPlayerId,
                        OldOwnerCrewId = oldCrewId,
                        NewOwnerCrewId = ownerCrewId,
                        SourcePluginGuid = _entry.Metadata.Guid,
                    });
                }
                return ok;
            }
        }

        private sealed class VesselMutationAdapter : IVesselMutationService
        {
            private readonly WorldServerHost _host;
            private readonly RegisteredV4Plugin _entry;
            private readonly V4PluginContext _ctx;
            public VesselMutationAdapter(WorldServerHost host, RegisteredV4Plugin entry, V4PluginContext ctx) { _host = host; _entry = entry; _ctx = ctx; }

            public bool RenameVessel(Guid actorPlayerId, Guid crewId, ushort boatIndex, string customName, bool bypassLeaderCheck, out string error)
            {
                _ctx.Require(PluginPermission.VesselMutate, nameof(RenameVessel));
                return _host.VesselService.RenameVessel(actorPlayerId, crewId, boatIndex, customName, bypassLeaderCheck, out _, out error);
            }

            public bool AssignVesselToCrew(ushort boatIndex, Guid targetCrewId, out string error)
            {
                _ctx.Require(PluginPermission.VesselMutate, nameof(AssignVesselToCrew));
                return _host.VesselService.AssignVesselToCrew(boatIndex, targetCrewId, out error);
            }

            public int SweepIdleStarterBoats()
            {
                _ctx.Require(PluginPermission.VesselMutate, nameof(SweepIdleStarterBoats));
                return _host.VesselService.SweepIdleStarterBoats();
            }

            public Dictionary<string, object> RunVesselAdminAction(Dictionary<string, object> request)
            {
                _ctx.Require(PluginPermission.VesselMutate, nameof(RunVesselAdminAction));
                return _host.VesselService.RunVesselAdminAction(request);
            }

            public bool SpawnVessel(
                int prefabIndex,
                int portIndex,
                Guid ownerCrewId,
                Guid ownerPlayerId,
                WorldVec3 requestedPos,
                WorldQuat requestedRot,
                out ushort boatIndex,
                out Guid vesselId,
                out string error)
            {
                _ctx.Require(PluginPermission.VesselMutate, nameof(SpawnVessel));
                return _host.VesselService.SpawnVessel(
                    prefabIndex,
                    portIndex,
                    ownerCrewId,
                    ownerPlayerId,
                    new Vector3(requestedPos.X, requestedPos.Y, requestedPos.Z),
                    new Quaternion(requestedRot.X, requestedRot.Y, requestedRot.Z, requestedRot.W),
                    out boatIndex,
                    out vesselId,
                    out error);
            }

            public bool StoreVessel(Guid vesselId, string note, out string error)
            {
                _ctx.Require(PluginPermission.VesselMutate, nameof(StoreVessel));
                return RunTwoPhaseVesselAdmin(vesselId, "quarantine", -1, note ?? "", out error);
            }

            public bool RestoreVessel(Guid vesselId, int portIndex, out string error)
            {
                _ctx.Require(PluginPermission.VesselMutate, nameof(RestoreVessel));
                return RunTwoPhaseVesselAdmin(vesselId, "restore", portIndex, "", out error);
            }

            public bool RecoverVessel(Guid vesselId, int portIndex, out string error)
            {
                _ctx.Require(PluginPermission.VesselMutate, nameof(RecoverVessel));
                return RunTwoPhaseVesselAdmin(vesselId, "recover", portIndex, "", out error);
            }

            private bool RunTwoPhaseVesselAdmin(Guid vesselId, string action, int portIndex, string note, out string error)
            {
                error = "";
                _host.Scheduler.AssertServerThread("VesselAdmin:" + action);
                var previewReq = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                {
                    ["mode"] = "preview",
                    ["action"] = action,
                    ["id"] = vesselId.ToString("N"),
                    ["note"] = note ?? "",
                    ["port"] = portIndex,
                };
                Dictionary<string, object> preview = _host.RunVesselAdmin(previewReq);
                if (preview.TryGetValue("error", out object prevErr))
                {
                    error = Convert.ToString(prevErr) ?? "preview failed";
                    return false;
                }
                if (preview.TryGetValue("blocked", out object blockedObj) && blockedObj is string[] blocked && blocked.Length > 0)
                {
                    error = "Blocked: " + string.Join(",", blocked);
                    return false;
                }
                string fingerprint = SimpleJson.GetString(preview, "fingerprint", "");
                string confirmBoat = "";
                if (preview.TryGetValue("vessel", out object vObj) && vObj is Dictionary<string, object> vRow &&
                    vRow.TryGetValue("boat", out object bObj))
                {
                    confirmBoat = Convert.ToString(bObj) ?? "";
                }
                var applyReq = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                {
                    ["mode"] = "apply",
                    ["action"] = action,
                    ["id"] = vesselId.ToString("N"),
                    ["note"] = note ?? "",
                    ["port"] = portIndex,
                    ["operationId"] = Guid.NewGuid().ToString("N"),
                    ["fingerprint"] = fingerprint,
                    ["confirm"] = confirmBoat,
                };
                Dictionary<string, object> applied = _host.RunVesselAdmin(applyReq);
                if (applied.TryGetValue("error", out object appErr))
                {
                    error = Convert.ToString(appErr) ?? "apply failed";
                    return false;
                }
                return applied.ContainsKey("applied");
            }
        }

        private sealed class WorldControlAdapter : IWorldControlService
        {
            private readonly WorldServerHost _host;
            private readonly V4PluginContext _ctx;
            public WorldControlAdapter(WorldServerHost host, V4PluginContext ctx) { _host = host; _ctx = ctx; }

            public void SetPaused(bool paused)
            {
                _ctx.Require(PluginPermission.WorldControl, nameof(SetPaused));
                _host.EnvironmentService.SetPaused(paused);
            }

            public void SetTimeOfDay(float hours, int? gameDay = null)
            {
                _ctx.Require(PluginPermission.WorldControl, nameof(SetTimeOfDay));
                _host.EnvironmentService.SetTimeOfDay(hours, gameDay);
            }

            public void SendNoticeToPlayer(uint targetNetId, ContractNoticeKind kind, string message)
            {
                _ctx.Require(PluginPermission.WorldControl, nameof(SendNoticeToPlayer));
                _host.EnvironmentService.SendNoticeToPlayer(targetNetId, MapNoticeKind(kind), message);
            }

            public void BroadcastNotice(ContractNoticeKind kind, string message, uint bubbleId = 0u)
            {
                _ctx.Require(PluginPermission.WorldControl, nameof(BroadcastNotice));
                _host.EnvironmentService.BroadcastNotice(MapNoticeKind(kind), message, bubbleId);
            }

            private static GameplayNoticeKind MapNoticeKind(ContractNoticeKind kind)
            {
                switch (kind)
                {
                    case ContractNoticeKind.Error: return GameplayNoticeKind.ActionUnavailable;
                    case ContractNoticeKind.Warning: return GameplayNoticeKind.ActionUnavailable;
                    default: return GameplayNoticeKind.CrewInviteSent;
                }
            }
        }

        private sealed class ModerationAdapter : IModerationService
        {
            private readonly WorldServerHost _host;
            private readonly V4PluginContext _ctx;
            public ModerationAdapter(WorldServerHost host, V4PluginContext ctx) { _host = host; _ctx = ctx; }

            public void KickPeer(uint netId, string reason)
            {
                _ctx.Require(PluginPermission.Moderation, nameof(KickPeer));
                _host.ModerationService.KickPeer(netId, reason);
            }

            public void BanPlayer(Guid playerId, string reason)
            {
                _ctx.Require(PluginPermission.Moderation, nameof(BanPlayer));
                _host.ModerationService.BanPlayer(playerId, reason);
            }

            public bool UnbanPlayer(string identifier, out string reply)
            {
                _ctx.Require(PluginPermission.Moderation, nameof(UnbanPlayer));
                reply = _host.ModerationService.ExecuteModerationCommand("unban " + (identifier ?? "").Trim());
                return reply != null && reply.StartsWith("Unbanned identifier ", StringComparison.Ordinal);
            }

            public bool SetWhitelisted(string identifier, bool whitelisted, out string reply)
            {
                _ctx.Require(PluginPermission.Moderation, nameof(SetWhitelisted));
                string cmd = (whitelisted ? "whitelist add " : "whitelist remove ") + (identifier ?? "").Trim();
                reply = _host.ModerationService.ExecuteModerationCommand(cmd);
                return reply != null && reply.StartsWith(whitelisted ? "Added to whitelist: " : "Removed from whitelist: ", StringComparison.Ordinal);
            }

            public bool SetAdmin(string identifier, bool isAdmin, out string reply)
            {
                _ctx.Require(PluginPermission.Moderation, nameof(SetAdmin));
                string cmd = (isAdmin ? "op " : "deop ") + (identifier ?? "").Trim();
                reply = _host.ModerationService.ExecuteModerationCommand(cmd);
                return reply != null && reply.StartsWith(isAdmin ? "Granted admin to " : "Revoked admin from ", StringComparison.Ordinal);
            }

            public string ExecuteAdminCommand(string commandLine)
            {
                _ctx.Require(PluginPermission.Moderation, nameof(ExecuteAdminCommand));
                return _host.ModerationService.ExecuteModerationCommand(commandLine);
            }
        }

        private sealed class ModNetworkAdapter : IModNetworkService
        {
            private const byte RpcEnvelopeRequest = 0x01;
            private const byte RpcEnvelopeResponse = 0x02;
            private const int MaxPendingRpcCalls = 1024;

            private sealed class PendingRpcCall
            {
                public uint TargetNetId;
                public uint ModId;
                public ushort MessageId;
                public Action<byte[]> OnResponse;
                public IDisposable TimeoutHandle;
            }

            private sealed class RpcEndpointMux : IServerModEndpoint
            {
                private readonly ModNetworkAdapter _owner;
                private readonly uint _modId;
                public readonly ushort SchemaVersion;
                private readonly Dictionary<ushort, Func<PeerSnapshot, byte[], byte[]>> _rpcHandlers = new Dictionary<ushort, Func<PeerSnapshot, byte[], byte[]>>();
                public IServerModEndpointV4 RawFallback;

                public RpcEndpointMux(ModNetworkAdapter owner, uint modId, ushort schemaVersion)
                {
                    _owner = owner;
                    _modId = modId;
                    SchemaVersion = schemaVersion;
                }

                public void SetRpcHandler(ushort requestMessageId, Func<PeerSnapshot, byte[], byte[]> handler)
                {
                    _rpcHandlers[requestMessageId] = handler;
                }

                public void OnModPacket(PeerSessionSnapshot sender, ushort messageId, byte[] payload, bool reliable)
                {
                    if (!_owner._entry.CanDispatchCallbacks) return;
                    try
                    {
                        if (payload != null && payload.Length >= 5)
                        {
                            byte kind = payload[0];
                            uint corrId = BitConverter.ToUInt32(payload, 1);
                            if (kind == RpcEnvelopeResponse && _owner.TryCompletePendingRpc(sender != null ? sender.NetId : 0u, _modId, messageId, corrId, payload))
                                return;
                            if (kind == RpcEnvelopeRequest && _rpcHandlers.TryGetValue(messageId, out Func<PeerSnapshot, byte[], byte[]> rpcHandler))
                            {
                                byte[] reqBody = new byte[payload.Length - 5];
                                if (reqBody.Length > 0) Buffer.BlockCopy(payload, 5, reqBody, 0, reqBody.Length);
                                byte[] respBody = rpcHandler(ServerPluginHost.ToPeerSnapshot(sender), reqBody) ?? Array.Empty<byte>();
                                if (!_owner._entry.CanDispatchCallbacks) return;
                                byte[] envelope = new byte[5 + respBody.Length];
                                envelope[0] = RpcEnvelopeResponse;
                                Buffer.BlockCopy(BitConverter.GetBytes(corrId), 0, envelope, 1, 4);
                                if (respBody.Length > 0) Buffer.BlockCopy(respBody, 0, envelope, 5, respBody.Length);
                                if (sender != null && sender.NetId != 0u)
                                    _owner._legacy.SendModPacketToPeer(sender.NetId, _modId, messageId, envelope, reliable: true);
                                return;
                            }
                        }
                        RawFallback?.OnModPacket(ServerPluginHost.ToPeerSnapshot(sender), messageId, payload, reliable);
                    }
                    catch (Exception ex)
                    {
                        _owner._host.HandleV4PluginFault(_owner._entry, "OnModPacket", ex);
                    }
                }
            }

            private readonly WorldServerHost _host;
            private readonly RegisteredV4Plugin _entry;
            private readonly ISailwindServerContext _legacy;
            private readonly V4PluginContext _ctx;
            private readonly Dictionary<uint, RpcEndpointMux> _muxByModId = new Dictionary<uint, RpcEndpointMux>();
            private readonly Dictionary<uint, PendingRpcCall> _pendingRpcs = new Dictionary<uint, PendingRpcCall>();
            private uint _nextRpcCorrelationId = 1;

            public ModNetworkAdapter(WorldServerHost host, RegisteredV4Plugin entry, ISailwindServerContext legacy, V4PluginContext ctx)
            {
                _host = host;
                _entry = entry;
                _legacy = legacy;
                _ctx = ctx;
            }

            public uint ComputeModId(string modGuid) => ModIdHasher.ComputeModId(modGuid);

            private RpcEndpointMux GetOrCreateMux(string modGuid, ushort schemaVersion)
            {
                uint modId = ModIdHasher.ComputeModId(modGuid);
                if (!_muxByModId.TryGetValue(modId, out RpcEndpointMux mux))
                {
                    mux = new RpcEndpointMux(this, modId, schemaVersion);
                    _legacy.RegisterModEndpoint(modGuid, schemaVersion, mux);
                    _muxByModId[modId] = mux;
                }
                else if (mux.SchemaVersion != schemaVersion)
                {
                    throw new InvalidOperationException("Conflicting schemaVersion " + schemaVersion + " for already registered endpoint '" + modGuid + "' (expected " + mux.SchemaVersion + ").");
                }
                return mux;
            }

            public void RegisterEndpoint(string modGuid, ushort schemaVersion, IServerModEndpointV4 handler)
            {
                _ctx.Require(PluginPermission.ModNetwork, nameof(RegisterEndpoint));
                _host.Scheduler.AssertServerThread(nameof(RegisterEndpoint));
                if (!_entry.CanDispatchCallbacks) throw new ObjectDisposedException(_entry.Metadata.Guid);
                if (handler == null) throw new ArgumentNullException(nameof(handler));
                RpcEndpointMux mux = GetOrCreateMux(modGuid, schemaVersion);
                mux.RawFallback = handler;
            }

            public void SendToPeer(uint targetNetId, uint modId, ushort messageId, byte[] payload, bool reliable = true)
            {
                _ctx.Require(PluginPermission.ModNetwork, nameof(SendToPeer));
                _host.Scheduler.AssertServerThread(nameof(SendToPeer));
                _legacy.SendModPacketToPeer(targetNetId, modId, messageId, payload, reliable);
            }

            public void Broadcast(uint modId, ushort messageId, byte[] payload, bool reliable = true, uint bubbleId = 0u)
            {
                _ctx.Require(PluginPermission.ModNetwork, nameof(Broadcast));
                _host.Scheduler.AssertServerThread(nameof(Broadcast));
                _legacy.BroadcastModPacket(modId, messageId, payload, reliable, bubbleId);
            }

            public void RegisterRpcHandler(string modGuid, ushort schemaVersion, ushort requestMessageId, Func<PeerSnapshot, byte[], byte[]> handler)
            {
                _ctx.Require(PluginPermission.ModNetwork, nameof(RegisterRpcHandler));
                _host.Scheduler.AssertServerThread(nameof(RegisterRpcHandler));
                if (!_entry.CanDispatchCallbacks) throw new ObjectDisposedException(_entry.Metadata.Guid);
                if (handler == null) throw new ArgumentNullException(nameof(handler));
                RpcEndpointMux mux = GetOrCreateMux(modGuid, schemaVersion);
                mux.SetRpcHandler(requestMessageId, handler);
            }

            public void SendRpcRequest(uint targetNetId, uint modId, ushort messageId, byte[] requestPayload, Action<byte[]> onResponse, long timeoutMs = 5000L)
            {
                _ctx.Require(PluginPermission.ModNetwork, nameof(SendRpcRequest));
                _host.Scheduler.AssertServerThread(nameof(SendRpcRequest));
                if (onResponse != null && !_entry.CanDispatchCallbacks) throw new ObjectDisposedException(_entry.Metadata.Guid);
                if (targetNetId == 0u || modId == 0u || modId == ModStateStore.SystemPeerDirectoryModId ||
                    modId == SystemServerEndpointsModId ||
                    messageId == ModConsumable.RequestId || messageId == ModConsumable.ResponseId)
                    throw new ArgumentException("Invalid or reserved RPC target/modId/messageId.");
                byte[] body = requestPayload ?? Array.Empty<byte>();
                if (body.Length + 5 > ModPacketReliableMsg.MaxPayloadBytes)
                    throw new ArgumentException("RPC request payload exceeds maximum reliable size (" + (ModPacketReliableMsg.MaxPayloadBytes - 5) + " bytes).", nameof(requestPayload));
                if (onResponse != null && _pendingRpcs.Count >= MaxPendingRpcCalls)
                    throw new InvalidOperationException("Too many concurrent pending RPC requests (max " + MaxPendingRpcCalls + ").");
                uint corrId = _nextRpcCorrelationId++;
                if (_nextRpcCorrelationId == 0u) _nextRpcCorrelationId = 1u;
                byte[] envelope = new byte[5 + body.Length];
                envelope[0] = RpcEnvelopeRequest;
                Buffer.BlockCopy(BitConverter.GetBytes(corrId), 0, envelope, 1, 4);
                if (body.Length > 0) Buffer.BlockCopy(body, 0, envelope, 5, body.Length);

                if (onResponse != null)
                {
                    long safeTimeout = Math.Max(100L, Math.Min(60000L, timeoutMs));
                    var pending = new PendingRpcCall
                    {
                        TargetNetId = targetNetId,
                        ModId = modId,
                        MessageId = messageId,
                        OnResponse = onResponse,
                    };
                    pending.TimeoutHandle = _host.Scheduler.RunAfter(safeTimeout, () =>
                    {
                        if (_pendingRpcs.Remove(corrId) && _entry.CanDispatchCallbacks)
                            onResponse(null);
                    }, _entry.Metadata.Guid, ex => _host.HandleV4PluginFault(_entry, "RpcTimeout", ex));
                    _pendingRpcs[corrId] = pending;
                }
                _legacy.SendModPacketToPeer(targetNetId, modId, messageId, envelope, reliable: true);
            }

            public bool HasCompatibleClient(uint peerNetId, uint modId, ushort minSchemaVersion = 1)
            {
                _ctx.Require(PluginPermission.ModNetwork, nameof(HasCompatibleClient));
                if (peerNetId == 0u || modId == 0u) return false;
                if (!_host._sessionsByNetId.TryGetValue(peerNetId, out WorldClientSession sess) ||
                    sess == null || sess.Stage != PeerJoinStage.Playing || sess.ModApis == null)
                    return false;
                ushort required = minSchemaVersion == 0 ? (ushort)1 : minSchemaVersion;
                for (int i = 0; i < sess.ModApis.Length; i++)
                {
                    ModRegistrationRecord rec = sess.ModApis[i];
                    if (rec != null && rec.ModId == modId)
                    {
                        ushort ver = rec.SchemaVersion == 0 ? (ushort)1 : rec.SchemaVersion;
                        return ver >= required;
                    }
                }
                return false;
            }

            internal void ClearPendingRpcs()
            {
                foreach (PendingRpcCall pending in _pendingRpcs.Values)
                {
                    try { pending.TimeoutHandle?.Dispose(); } catch { }
                }
                _pendingRpcs.Clear();
            }

            internal bool TryCompletePendingRpc(uint senderNetId, uint modId, ushort messageId, uint corrId, byte[] envelope)
            {
                if (!_entry.CanDispatchCallbacks || !_pendingRpcs.TryGetValue(corrId, out PendingRpcCall pending))
                    return false;
                if (pending.TargetNetId != senderNetId || pending.ModId != modId || pending.MessageId != messageId)
                    return false;
                _pendingRpcs.Remove(corrId);
                try { pending.TimeoutHandle?.Dispose(); } catch { }
                byte[] body = new byte[envelope.Length - 5];
                if (body.Length > 0) Buffer.BlockCopy(envelope, 5, body, 0, body.Length);
                try { pending.OnResponse?.Invoke(body); }
                catch (Exception ex) { _host.HandleV4PluginFault(_entry, "RpcResponse", ex); }
                return true;
            }
        }

        private sealed class ModStateAdapter : IModStateService
        {
            private readonly ModStateStore _inner;
            private readonly V4PluginContext _ctx;

            public ModStateAdapter(ModStateStore inner, V4PluginContext ctx)
            {
                _inner = inner;
                _ctx = ctx;
            }

            public bool TryGetGlobal(uint modId, ushort keyId, out byte[] value, out uint revision)
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(TryGetGlobal));
                return _inner.TryGetGlobal(modId, keyId, out value, out revision);
            }

            public bool TryGetVessel(Guid vesselId, uint modId, ushort keyId, out byte[] value, out uint revision)
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(TryGetVessel));
                return _inner.TryGetVessel(vesselId, modId, keyId, out value, out revision);
            }

            public bool TryGetItem(uint itemId, uint modId, ushort keyId, out byte[] value, out uint revision)
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(TryGetItem));
                return _inner.TryGetItem(itemId, modId, keyId, out value, out revision);
            }

            public bool TryGetPlayer(Guid playerId, uint modId, ushort keyId, out byte[] value, out uint revision)
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(TryGetPlayer));
                return _inner.TryGetPlayer(playerId, modId, keyId, out value, out revision);
            }

            public bool TryGetScene(string sceneKey, uint modId, ushort keyId, out byte[] value, out uint revision)
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(TryGetScene));
                return _inner.TryGetScene(sceneKey, modId, keyId, out value, out revision);
            }

            public IReadOnlyList<ModStateKeySnapshot> EnumerateKeys(uint modId, ContractModStateScope? scope = null)
            {
                _ctx.Require(PluginPermission.WorldRead, nameof(EnumerateKeys));
                ModStateScope? mapped = scope.HasValue ? (ModStateScope?)(ModStateScope)(byte)scope.Value : null;
                List<StoredModKeyInfo> raw = _inner.EnumerateKeys(modId, mapped);
                var result = new List<ModStateKeySnapshot>(raw.Count);
                for (int i = 0; i < raw.Count; i++)
                {
                    StoredModKeyInfo info = raw[i];
                    result.Add(new ModStateKeySnapshot
                    {
                        Scope = (ContractModStateScope)(byte)info.Scope,
                        KeyId = info.KeyId,
                        EntityGuid = info.EntityGuid,
                        EntityUInt = info.EntityUInt,
                        SceneKey = info.SceneKey ?? "",
                        Revision = info.Revision,
                        ValueBytes = info.ValueBytes,
                        Visibility = (ContractModVisibility)(byte)info.Visibility,
                        WritePolicy = (ContractModWritePolicy)(byte)info.WritePolicy,
                        Persistent = info.Persistent,
                    });
                }
                return result;
            }

            public bool SubmitTransaction(uint modId, IReadOnlyList<ModStateWriteOpSpec> ops, out uint[] newRevisions, out string error)
            {
                _ctx.Require(PluginPermission.ModStateWrite, nameof(SubmitTransaction));
                if (modId == SystemServerEndpointsModId)
                {
                    newRevisions = Array.Empty<uint>();
                    error = "System endpoints ModId is reserved.";
                    return false;
                }
                if (ops == null || ops.Count == 0)
                {
                    newRevisions = Array.Empty<uint>();
                    error = "Transaction requires at least one op.";
                    return false;
                }
                var mapped = new List<ServerStateWriteOp>(ops.Count);
                for (int i = 0; i < ops.Count; i++)
                {
                    ModStateWriteOpSpec spec = ops[i];
                    if (spec == null)
                    {
                        newRevisions = Array.Empty<uint>();
                        error = "Null op at index " + i + ".";
                        return false;
                    }
                    mapped.Add(new ServerStateWriteOp
                    {
                        Scope = (ModStateScope)(byte)spec.Scope,
                        KeyId = spec.KeyId,
                        EntityGuid = spec.EntityGuid,
                        EntityUInt = spec.EntityUInt,
                        SceneKey = spec.SceneKey ?? "",
                        Value = spec.Value,
                        Visibility = (ModVisibility)(byte)spec.Visibility,
                        WritePolicy = (ModWritePolicy)(byte)spec.WritePolicy,
                        Persistent = spec.Persistent,
                        Delete = spec.Delete,
                        ExpectedRevision = spec.ExpectedRevision,
                    });
                }
                return _inner.TrySubmitServerTransaction(modId, mapped, out newRevisions, out error);
            }

            public bool TryWriteState(
                uint modId,
                ContractModStateScope scope,
                ushort keyId,
                Guid entityGuid,
                uint entityUInt,
                string sceneKey,
                byte[] value,
                ContractModVisibility visibility,
                ContractModWritePolicy writePolicy,
                bool persistent,
                bool delete,
                out uint newRevision)
            {
                _ctx.Require(PluginPermission.ModStateWrite, nameof(TryWriteState));
                if (modId == SystemServerEndpointsModId) { newRevision = 0; return false; }
                return _inner.TryWriteState(
                    modId,
                    (ModStateScope)(byte)scope,
                    keyId,
                    entityGuid,
                    entityUInt,
                    sceneKey,
                    value,
                    (ModVisibility)(byte)visibility,
                    (ModWritePolicy)(byte)writePolicy,
                    persistent,
                    delete,
                    out newRevision);
            }
        }

        private sealed class CommandRegistryAdapter : ICommandRegistry
        {
            private readonly WorldServerHost _host;
            private readonly RegisteredV4Plugin _entry;
            private readonly V4PluginContext _ctx;

            public CommandRegistryAdapter(WorldServerHost host, RegisteredV4Plugin entry, V4PluginContext ctx)
            {
                _host = host;
                _entry = entry;
                _ctx = ctx;
            }

            public void RegisterCommand(
                string name,
                Func<string, string, string> execute,
                string usage = "",
                string description = "",
                params string[] aliases)
            {
                _ctx.Require(PluginPermission.CustomCommands, nameof(RegisterCommand));
                _host.Scheduler.AssertServerThread(nameof(RegisterCommand));
                if (!_entry.CanDispatchCallbacks) throw new ObjectDisposedException(_entry.Metadata.Guid);
                _host.AdminCommands.RegisterCommand(new AdminCommandRegistration
                {
                    Name = name,
                    Aliases = aliases ?? Array.Empty<string>(),
                    Usage = usage ?? "",
                    Description = description ?? "",
                    OwnerKey = _entry.Metadata.Guid,
                    Execute = execute,
                    FaultHandler = ex => _host.HandleV4PluginFault(_entry, "Command:" + name, ex),
                    OwnerActive = () => _entry.CanDispatchCallbacks,
                });
            }
        }

        private sealed class PanelExtensionAdapter : IPanelExtensionContract
        {
            private readonly WorldServerHost _host;
            private readonly RegisteredV4Plugin _entry;
            private readonly V4PluginContext _ctx;

            public PanelExtensionAdapter(WorldServerHost host, RegisteredV4Plugin entry, V4PluginContext ctx)
            {
                _host = host;
                _entry = entry;
                _ctx = ctx;
            }

            public void RegisterStatusContributor(string sectionKey, Func<Dictionary<string, object>> buildSection)
            {
                _ctx.Require(PluginPermission.PanelRpc, nameof(RegisterStatusContributor));
                _host.Scheduler.AssertServerThread(nameof(RegisterStatusContributor));
                if (!_entry.CanDispatchCallbacks) throw new ObjectDisposedException(_entry.Metadata.Guid);
                _host.PanelExtensions.RegisterStatusContributor(new PanelStatusContributorRegistration
                {
                    PluginGuid = _entry.Metadata.Guid,
                    Key = sectionKey ?? "",
                    BuildSection = buildSection,
                    FaultHandler = ex => _host.HandleV4PluginFault(_entry, "PanelStatus:" + sectionKey, ex),
                    OwnerActive = () => _entry.CanDispatchCallbacks,
                });
            }

            public void RegisterRpcAction(string actionName, Func<Dictionary<string, object>, Dictionary<string, object>> handler)
            {
                _ctx.Require(PluginPermission.PanelRpc, nameof(RegisterRpcAction));
                _host.Scheduler.AssertServerThread(nameof(RegisterRpcAction));
                if (!_entry.CanDispatchCallbacks) throw new ObjectDisposedException(_entry.Metadata.Guid);
                _host.PanelExtensions.RegisterRpcHandler(new PanelRpcRegistration
                {
                    PluginGuid = _entry.Metadata.Guid,
                    ActionName = actionName,
                    Handler = handler,
                    FaultHandler = ex => _host.HandleV4PluginFault(_entry, "PanelRpc:" + actionName, ex),
                    OwnerActive = () => _entry.CanDispatchCallbacks,
                });
            }
        }

        private sealed class SchedulerAdapter : ISchedulerContract
        {
            private readonly WorldServerHost _host;
            private readonly RegisteredV4Plugin _entry;

            public SchedulerAdapter(WorldServerHost host, RegisteredV4Plugin entry)
            {
                _host = host;
                _entry = entry;
            }

            public IDisposable RunAfter(long delayMs, Action callback)
            {
                RequireActiveRegistration();
                return _host.Scheduler.RunAfter(delayMs, callback, _entry.Metadata.Guid, ex => _host.HandleV4PluginFault(_entry, "RunAfter", ex));
            }

            public IDisposable RunEvery(long intervalMs, Action callback)
            {
                RequireActiveRegistration();
                return _host.Scheduler.RunEvery(intervalMs, callback, _entry.Metadata.Guid, ex => _host.HandleV4PluginFault(_entry, "RunEvery", ex));
            }

            public IDisposable RunEvery(long intervalMs, Action<double> callbackWithDeltaSeconds)
            {
                RequireActiveRegistration();
                return _host.Scheduler.RunEvery(intervalMs, callbackWithDeltaSeconds, _entry.Metadata.Guid, ex => _host.HandleV4PluginFault(_entry, "RunEvery", ex));
            }

            private void RequireActiveRegistration()
            {
                if (_entry.Stopping) throw new ObjectDisposedException(_entry.Metadata.Guid);
            }

            public bool EnqueueMainThread(Action callback)
            {
                if (callback == null) throw new ArgumentNullException(nameof(callback));
                if (_entry.Stopping) return false;
                // Work accepted before teardown can still be queued when a new instance clears
                // cancellation for this GUID. Only the exact originating registration may run it.
                return _host.Scheduler.EnqueueMainThread(() => { if (!_entry.Stopping) callback(); },
                    _entry.Metadata.Guid, ex => _host.HandleV4PluginFault(_entry, "EnqueueMainThread", ex));
            }
        }

        private sealed class PluginStorageAdapter : IPluginStorageService
        {
            private readonly WorldServerHost _host;
            private readonly ISailwindServerContext _legacy;
            private readonly string _guid;
            private readonly V4PluginContext _ctx;

            public PluginStorageAdapter(WorldServerHost host, ISailwindServerContext legacy, string guid, V4PluginContext ctx)
            {
                _host = host;
                _legacy = legacy;
                _guid = ModIdHasher.NormalizeGuid(guid).ToLowerInvariant();
                _ctx = ctx;
            }

            public string GetDataDirectory()
            {
                _ctx.Require(PluginPermission.FileStorage, nameof(GetDataDirectory));
                return _legacy.World.GetPluginDataDirectory();
            }

            public bool TryReadSidecar(string key, out byte[] payload)
            {
                _ctx.Require(PluginPermission.FileStorage, nameof(TryReadSidecar));
                string fullKey = BuildSidecarKey(key);
                lock (_host.WalTx.SyncRoot)
                {
                    if (_host.Database.Sidecars.TryGetValue(fullKey, out byte[] raw) && raw != null)
                    {
                        payload = (byte[])raw.Clone();
                        return true;
                    }
                }
                payload = null;
                return false;
            }

            public void WriteSidecar(string key, byte[] payload)
            {
                _ctx.Require(PluginPermission.FileStorage, nameof(WriteSidecar));
                _host.Scheduler.AssertServerThread(nameof(WriteSidecar));
                string fullKey = BuildSidecarKey(key);
                if (payload != null && payload.Length > 4 * 1024 * 1024)
                    throw new ArgumentOutOfRangeException(nameof(payload), "Plugin sidecar payload exceeds 4 MiB limit.");
                lock (_host.WalTx.SyncRoot)
                {
                    if (payload == null)
                        _host.Database.Sidecars.Remove(fullKey);
                    else
                        _host.Database.Sidecars[fullKey] = (byte[])payload.Clone();
                }
            }

            public Dictionary<string, object> LoadJsonConfig(string fileName)
            {
                _ctx.Require(PluginPermission.FileStorage, nameof(LoadJsonConfig));
                string path = ResolveConfinedFilePath(fileName);
                if (!File.Exists(path) && !File.Exists(path + ".bak"))
                    return new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                string text = AtomicSaveFile.Read(path, s =>
                {
                    using (var r = new StreamReader(s, System.Text.Encoding.UTF8))
                        return r.ReadToEnd();
                }, out _);
                return SimpleJson.ParseObject(text);
            }

            public void SaveJsonConfig(string fileName, Dictionary<string, object> data)
            {
                _ctx.Require(PluginPermission.FileStorage, nameof(SaveJsonConfig));
                string path = ResolveConfinedFilePath(fileName);
                string json = SimpleJson.SerializeObject(data ?? new Dictionary<string, object>());
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(json);
                if (bytes.Length > 4 * 1024 * 1024)
                    throw new ArgumentOutOfRangeException(nameof(data), "Plugin JSON config exceeds 4 MiB limit.");
                AtomicSaveFile.Write(path, s => s.Write(bytes, 0, bytes.Length), preserveBackup: false);
            }

            private string ResolveConfinedFilePath(string fileName)
            {
                if (string.IsNullOrWhiteSpace(fileName))
                    throw new ArgumentException("File name must not be empty.", nameof(fileName));
                string trimmed = fileName.Trim();
                if (trimmed.Length > 128 ||
                    trimmed.StartsWith(".", StringComparison.Ordinal) ||
                    trimmed.EndsWith(".", StringComparison.Ordinal) ||
                    trimmed.IndexOf("..", StringComparison.Ordinal) >= 0 ||
                    trimmed.IndexOf(':') >= 0 ||
                    Path.IsPathRooted(trimmed) ||
                    trimmed.IndexOf('/') >= 0 ||
                    trimmed.IndexOf('\\') >= 0 ||
                    trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                {
                    throw new UnauthorizedAccessException("Plugin config file name must be a plain file name inside plugin data directory.");
                }
                for (int i = 0; i < trimmed.Length; i++)
                {
                    if (char.IsControl(trimmed[i]))
                        throw new UnauthorizedAccessException("Plugin config file name contains control characters.");
                }
                string dir = Path.GetFullPath(_legacy.World.GetPluginDataDirectory());
                string full = Path.GetFullPath(Path.Combine(dir, trimmed));
                string prefix = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("Resolved plugin config path escapes plugin data directory.");
                if (File.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                    throw new UnauthorizedAccessException("Plugin config file must not be a symlink/reparse point.");
                return full;
            }

            private string BuildSidecarKey(string key)
            {
                if (string.IsNullOrWhiteSpace(key) || key.Length > 64)
                    throw new ArgumentException("Sidecar key must be 1..64 characters.", nameof(key));
                return "plugin:" + _guid + ":" + key.Trim();
            }
        }

        private sealed class AtomicCatalogRegistrarAdapter : SailwindCoop.Server.Contracts.Atomics.IAtomicCatalogRegistrarV1
        {
            private readonly WorldServerHost _host;
            private readonly RegisteredV4Plugin _entry;
            private readonly V4PluginContext _ctx;

            public AtomicCatalogRegistrarAdapter(WorldServerHost host, RegisteredV4Plugin entry, V4PluginContext ctx)
            {
                _host = host;
                _entry = entry;
                _ctx = ctx;
            }

            public void Submit(SailwindCoop.Server.Contracts.Atomics.AtomicProviderPack pack)
            {
                _ctx.Require(PluginPermission.CatalogAuthoring, nameof(Submit));
                if (pack == null) throw new ArgumentNullException(nameof(pack));
                string providerId = (pack.ProviderId ?? "").Trim();
                string pluginGuid = (_entry.Metadata.Guid ?? "").Trim();
                if (string.IsNullOrEmpty(providerId) ||
                    (!string.Equals(providerId, pluginGuid, StringComparison.OrdinalIgnoreCase) &&
                     !providerId.StartsWith(pluginGuid + ".", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new UnauthorizedAccessException(
                        "AtomicProviderPack.ProviderId '" + providerId + "' must match plugin GUID '" + pluginGuid + "' or use it as a namespace prefix.");
                }
                lock (_host._submittedAtomicPacks)
                {
                    // A queued Submit cannot revive an owner torn down while
                    // waiting for this same registry lock.
                    _ctx.Require(PluginPermission.CatalogAuthoring, nameof(Submit));
                    for (int i = 0; i < _host._submittedAtomicPacks.Count; i++)
                    {
                        SubmittedAtomicPackEntry existing = _host._submittedAtomicPacks[i];
                        if (!string.Equals(existing.ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!string.Equals(existing.OwnerGuid, pluginGuid, StringComparison.OrdinalIgnoreCase))
                            throw new UnauthorizedAccessException("AtomicProviderPack.ProviderId '" + providerId + "' is already owned by another plugin.");
                        _host._submittedAtomicPacks[i] = new SubmittedAtomicPackEntry(existing.OwnerGuid, existing.ProviderId, pack);
                        _host._rawAtomicCatalogGeneration = new object();
                        return;
                    }
                    if (_host._submittedAtomicPacks.Count >= 64)
                        throw new InvalidOperationException("Plugin atomic pack limit reached (64).");
                    _host._submittedAtomicPacks.Add(new SubmittedAtomicPackEntry(pluginGuid, providerId, pack));
                    _host._rawAtomicCatalogGeneration = new object();
                }
            }
        }
    }
}
