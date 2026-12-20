using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts;

namespace SailwindCoop.WorldServer
{
    public enum ModHookDecision : byte
    {
        Allow = 0,
        DenySilent = 1,
        DenyWithNotice = 2,
    }

    public readonly struct ModHookVerdict
    {
        public readonly ModHookDecision Decision;
        public readonly string Reason;

        public ModHookVerdict(ModHookDecision decision, string reason = "")
        {
            Decision = decision;
            Reason = reason ?? "";
        }

        public static ModHookVerdict Allow() => default;

        public static ModHookVerdict Deny(string reason, bool notifyPlayer = true)
            => new ModHookVerdict(notifyPlayer ? ModHookDecision.DenyWithNotice : ModHookDecision.DenySilent, reason ?? "Action denied");

        public bool IsDenied => Decision != ModHookDecision.Allow;
    }

    public sealed class PeerAuthContext
    {
        public uint SessionId;
        public Guid PlayerId;
        public string PlayerName = "";
        public string Endpoint = "";
        public string IdentityPubKeyHex = "";
        public bool IsAdmin;
        public ModRegistrationRecord[] ClientModApis = Array.Empty<ModRegistrationRecord>();
    }

    public sealed class PeerSessionSnapshot
    {
        public uint SessionId;
        public uint NetId;
        public Guid PlayerId;
        public string PlayerName = "";
        public uint BubbleId;
        public bool IsBubbleLeader;
        public ushort AboardBoatIndex;
        public int PingMs;
        public float RealX;
        public float RealY;
        public float RealZ;
    }

    [Flags]
    public enum EconomySourceFlags : byte
    {
        None = 0,
        DatabaseMarkets = 1,
        VanillaTradeBook = 2,
        EconomyOverhaul = 4,
        EconomicEvents = 8,
    }

    public sealed class VesselWorldSnapshot
    {
        public Guid VesselId;
        public ushort BoatIndex;
        public int PrefabIndex;
        public string HullName = "";
        public string CustomName = "";
        public Guid OwnerCrewId;
        public string OwnerCrewName = "";
        public VesselSimState SimState;
        public uint BubbleId;
        public float X;
        public float Y;
        public float Z;
        public float HeadingDeg;
        public float SpeedMps;
        public bool AnchorSet;
        public int MooredCount;
        public float HullDamage;
        public float WaterLevel;
        public float Oakum;
    }

    public sealed class PlayerWorldSnapshot
    {
        public Guid PlayerId;
        public string Name = "";
        public bool IsOnline;
        public uint NetId;
        public uint BubbleId;
        public bool IsBubbleLeader;
        public Guid CrewId;
        public string CrewName = "";
        public ushort AboardBoatIndex;
        public SupportAnchorKind SupportKind;
        public string SupportSceneKey = "";
        public float X;
        public float Y;
        public float Z;
        public int[] Currencies = new int[4];
        public bool IsSleeping;
        public long LastSeenUtcMs;
    }

    public sealed class BubbleWorldSnapshot
    {
        public uint BubbleId;
        public uint BubbleEpoch;
        public uint LeaderNetId;
        public float CentroidX;
        public float CentroidZ;
        public uint[] MemberNetIds = Array.Empty<uint>();
        public ushort[] SimulatedBoatIndices = Array.Empty<ushort>();
        public bool HasWind;
        public float WindX;
        public float WindZ;
    }

    public sealed class PortMarketWorldSnapshot
    {
        public int PortIndex;
        public float Bonus;
        public float[] Supply = Array.Empty<float>();
        public uint PortRevision;
        public int[] AvailableToBuy = Array.Empty<int>();
        public bool AllowsConversion;
        public int[][] CurrencyBuys = Array.Empty<int[]>();
        public int[][] CurrencySells = Array.Empty<int[]>();
        public long[] CurrencyQuoteTimes = Array.Empty<long>();
        public long QuoteUtcMs;
        public int QuoteCurrencyIndex = -1;
        public int[] BuyPrices = Array.Empty<int>();
        public int[] SellPrices = Array.Empty<int>();
        public MarketGoodsDto[] DatabaseGoods = Array.Empty<MarketGoodsDto>();
    }

    public sealed class DemandEventWorldSnapshot
    {
        public int EventId;
        public short DemandPort;
        public short ProducerPort;
        public short GoodIndex;
        public int StartDay;
        public float Amount;
        public float Added;
    }

    public sealed class RegionalEventWorldSnapshot
    {
        public int PortIndex;
        public int EventCode;
        public int StartDay;
        public int EndDay;
    }

    public sealed class ContractWorldSnapshot
    {
        public Guid ContractId;
        public int OriginPortId;
        public int DestinationPortId;
        public int GoodPrefabIndex;
        public int GoodCount;
        public int DeliveredCount;
        public int TotalPrice;
        public int CurrencyIndex;
        public int DueDay;
        public Guid CrewId;
        public bool Completed;
        public uint[] CargoItemIds = Array.Empty<uint>();
    }

    public sealed class CrewWorldSnapshot
    {
        public Guid CrewId;
        public string Name = "";
        public bool UseSharedTreasury;
        public bool IsGlobalSingleCrew;
        public bool IsExplicitTeam;
        public int[] Treasury = new int[4];
        public int MemberCount;
        public Guid[] OwnedVesselIds = Array.Empty<Guid>();
    }

    public sealed class ItemWorldSnapshot
    {
        public uint ItemId;
        public int PrefabIndex;
        public ItemPlacementKind Placement;
        public Guid VesselId;
        public ushort BoatIndex;
        public uint ParentItemId;
        public Guid HolderPlayerId;
        public int SlotKey;
        public float Health;
        public float Amount;
        public bool HasRealPos;
        public float RealX;
        public float RealY;
        public float RealZ;
    }

    public sealed class EconomyWorldSnapshot
    {
        public ulong EconomyRevision;
        public EconomySourceFlags Sources;
        public int FxDay;
        public double[] CurrencyRates = Array.Empty<double>();
        public double[] CurrencyCloses = Array.Empty<double>();
        public PortMarketWorldSnapshot[] Ports = Array.Empty<PortMarketWorldSnapshot>();
        public DemandEventWorldSnapshot[] DemandEvents = Array.Empty<DemandEventWorldSnapshot>();
        public RegionalEventWorldSnapshot[] RegionalEvents = Array.Empty<RegionalEventWorldSnapshot>();
        public ContractWorldSnapshot[] ActiveContracts = Array.Empty<ContractWorldSnapshot>();
        public CrewWorldSnapshot[] Crews = Array.Empty<CrewWorldSnapshot>();
    }

    public sealed class EconomyOpCommittedContext
    {
        public ulong OperationId;
        public long UtcMs;
        public WalOpKind OpKind;
        public Guid PlayerId;
        public string PlayerName = "";
        public int PortId = -1;
        public long AmountOrDelta;
        public int CurrencyIndex;
        public int ItemCount;
        public ushort TargetBoatIndex;
        public string SourcePluginGuid = "";
    }

    public interface ISailwindServerWorldView
    {
        string GetPluginDataDirectory();
        bool IsPaused { get; }
        int StartRegion { get; }
        ulong EconomyRevision { get; }
        bool IsSingleCrewMode { get; }

        IReadOnlyList<VesselWorldSnapshot> GetVessels();
        IReadOnlyList<PlayerWorldSnapshot> GetPlayers(bool includeOffline = true);
        IReadOnlyList<BubbleWorldSnapshot> GetActiveBubbles();
        EconomyWorldSnapshot GetEconomySnapshot();

        IReadOnlyList<ItemWorldSnapshot> GetItems(bool includeTombstones = false);
        bool TryGetItem(uint itemId, out ItemWorldSnapshot item);
        IReadOnlyList<ItemWorldSnapshot> GetNearbyItems(Guid playerId, float radiusMeters = 15f);
    }

    public interface ISailwindServerEconomyObserver
    {
        void OnAfterEconomyOpCommitted(EconomyOpCommittedContext op);
    }

    public sealed class PlayerCrewChangedContext
    {
        public Guid PlayerId;
        public string PlayerName = "";
        public Guid PreviousCrewId;
        public string PreviousCrewName = "";
        public Guid NewCrewId;
        public string NewCrewName = "";
        public string Reason = "";
    }

    public interface ISailwindServerCrewObserver
    {
        void OnPlayerCrewChanged(PlayerCrewChangedContext change);
    }

    public interface ISailwindServerCrewRegistrar
    {
        void RegisterCrewObserver(ISailwindServerCrewObserver observer);
    }

    public sealed class AdminCommandContext
    {
        public string CommandLine = "";
        public string Command = "";
        public string Arguments = "";
        public string Reply = "";
    }

    public sealed class EconomyOpHookContext
    {
        public WalOpKind OpKind;
        public Guid PlayerId;
        public uint ActorNetId;
        public int PortId = -1;
        public long TotalCostOrDelta;
        public int CurrencyIndex;
        public uint TargetItemId;
        public ushort TargetBoatIndex;
    }

    public sealed class ItemOpHookContext
    {
        public WalOpKind OpKind;
        public Guid PlayerId;
        public uint ActorNetId;
        public uint ItemId;
        public Guid VesselId;
        public int PrefabIndex;
    }

    public sealed class ModStateWriteHookContext
    {
        public Guid PlayerId;
        public uint ActorNetId;
        public uint ModId;
        public bool IsDurableWal;
        public ModStateScope Scope;
        public ushort KeyId;
        public Guid EntityGuid;
        public uint EntityUInt;
        public string EntitySceneKey = "";
        public bool IsDelete;
        public int ValueBytes;
    }

    public sealed class ModPacketRelayHookContext
    {
        public uint SenderNetId;
        public Guid SenderPlayerId;
        public uint ModId;
        public ushort MessageId;
        public ModRoutingTarget RoutingTarget;
        public bool Reliable;
        public int PayloadBytes;
    }

    public interface IServerModEndpoint
    {
        void OnModPacket(
            PeerSessionSnapshot sender,
            ushort messageId,
            byte[] payload,
            bool reliable);
    }

    public interface IServerModStateAccessor
    {
        bool TryGetGlobal(uint modId, ushort keyId, out byte[] value, out uint revision);
        bool TryGetVessel(Guid vesselId, uint modId, ushort keyId, out byte[] value, out uint revision);
        bool TryGetItem(uint itemId, uint modId, ushort keyId, out byte[] value, out uint revision);
        bool TryGetPlayer(Guid playerId, uint modId, ushort keyId, out byte[] value, out uint revision);
        bool TryGetScene(string sceneKey, uint modId, ushort keyId, out byte[] value, out uint revision);

        bool TryWriteState(
            uint modId,
            ModStateScope scope,
            ushort keyId,
            Guid entityGuid,
            uint entityUInt,
            string sceneKey,
            byte[] value,
            ModVisibility visibility,
            ModWritePolicy writePolicy,
            bool persistent,
            bool delete,
            out uint newRevision);
    }

    public interface ISailwindServerContext
    {
        long CurrentServerTick { get; }
        int GameDay { get; }
        float TimeOfDay { get; }
        string WorldId { get; }
        IServerModStateAccessor State { get; }
        ISailwindServerWorldView World { get; }

        void RegisterModEndpoint(string modGuid, ushort schemaVersion, IServerModEndpoint handler);
        void SendModPacketToPeer(uint targetNetId, uint modId, ushort messageId, byte[] payload, bool reliable = true);
        void BroadcastModPacket(uint modId, ushort messageId, byte[] payload, bool reliable = true, uint bubbleId = 0u);

        IReadOnlyList<PeerSessionSnapshot> GetOnlinePeers();
        bool TryGetPeerByNetId(uint netId, out PeerSessionSnapshot peer);
        bool TryGetVesselOwnerCrew(Guid vesselId, out Guid crewId);
        bool IsPlayerInVesselCrew(Guid vesselId, Guid playerId);

        void KickPeer(uint netId, string reason);
        void BanPlayer(Guid playerId, string reason);
        void LogInfo(string message);
        void LogWarning(string message);
    }

    public interface ISailwindServerPlugin
    {
        int TargetServerPluginApiVersion { get; }
        string PluginGuid { get; }
        string DisplayName { get; }
        string Version { get; }

        void Initialize(ISailwindServerContext context);
        void Shutdown();
        void OnServerTick(long serverTick, double deltaSeconds);

        ModHookVerdict OnPeerAuthenticating(PeerAuthContext auth);
        void OnPeerJoined(PeerSessionSnapshot peer);
        void OnPeerLeft(PeerSessionSnapshot peer, string reason);
        bool OnConsoleOrAdminCommand(AdminCommandContext cmd);

        ModHookVerdict OnBeforeEconomyOp(EconomyOpHookContext op);
        ModHookVerdict OnBeforeItemOp(ItemOpHookContext op);
        ModHookVerdict OnBeforeModStateWrite(ModStateWriteHookContext write);
        ModHookVerdict OnBeforeModPacketRelay(ModPacketRelayHookContext packet);
    }

    public sealed class ServerPluginRegistrationInfo
    {
        public string PluginGuid = "";
        public string DisplayName = "";
        public string Version = "";
        public int ApiVersion;
        public bool Suspended;
        public int ErrorCount;
    }

    internal sealed class RegisteredServerEndpoint
    {
        public string ModGuid = "";
        public uint ModId;
        public ushort SchemaVersion;
        public IServerModEndpoint Handler;
        public RegisteredServerPlugin Owner;
    }

    internal sealed class RegisteredServerPlugin
    {
        public ISailwindServerPlugin Instance;
        public IDisposable LoaderHandle;
        public bool Suspended;
        public int ErrorCount;
        public long WindowStartUtcMs;
        public int WindowErrors;
    }

    internal sealed class RegisteredCrewObserver
    {
        public RegisteredServerPlugin Owner;
        public ISailwindServerCrewObserver Observer;
    }

    /// <summary>
    /// Fault-isolated pure .NET host holding active ISailwindServerPlugin registrations
    /// without referencing System.Runtime.Loader or Reflection.Assembly.Load.
    /// </summary>
    public sealed class ServerPluginHost
    {
        public const int LatestServerPluginApiVersion = 3;

        private const int MaxPluginErrorsPerWindow = 50;
        private const long ErrorWindowMs = 5000L;

        private readonly List<RegisteredServerPlugin> _plugins = new List<RegisteredServerPlugin>();
        private readonly List<RegisteredCrewObserver> _crewObservers = new List<RegisteredCrewObserver>();
        private readonly Dictionary<uint, RegisteredServerEndpoint> _endpointsByModId = new Dictionary<uint, RegisteredServerEndpoint>();
        private readonly Action<string> _log;
        internal ServerEventBus EventBus;
        internal Action EndpointsChanged;

        public ServerPluginHost(Action<string> log = null)
        {
            _log = log;
        }

        public int PluginCount => _plugins.Count;

        // Shelf checkout debits a wallet and creates an item. Either validating
        // policy may veto it; an endpoint or a read-only observer is not a veto.
        // Discover callbacks without executing plugin code in the atomic writer.
        internal bool HasUnqualifiedAtomicTradeValidator =>
            _plugins.Exists(p => !p.Suspended && !WorldServerHost.IsV4EndpointOwnerShim(p.Instance)) ||
            EventBus?.HasSubscribers<EconomyOpValidatingEvent>() == true ||
            EventBus?.HasSubscribers<ItemOpValidatingEvent>() == true;


        public void RegisterPlugin(ISailwindServerPlugin plugin, ISailwindServerContext context, IDisposable loaderHandle = null)
        {
            if (plugin == null) throw new ArgumentNullException(nameof(plugin));
            if (plugin.TargetServerPluginApiVersion < 1 || plugin.TargetServerPluginApiVersion > LatestServerPluginApiVersion)
                throw new InvalidOperationException("Unsupported server plugin API version: " + plugin.TargetServerPluginApiVersion);
            if (!ModIdHasher.IsValidModGuid(plugin.PluginGuid, allowReservedCoopPrefix: true))
                throw new InvalidOperationException("Invalid server plugin GUID: " + plugin.PluginGuid);

            for (int i = 0; i < _plugins.Count; i++)
            {
                if (string.Equals(_plugins[i].Instance.PluginGuid, plugin.PluginGuid, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Duplicate server plugin GUID: " + plugin.PluginGuid);
            }

            var entry = new RegisteredServerPlugin
            {
                Instance = plugin,
                LoaderHandle = loaderHandle,
            };
            _plugins.Add(entry);
            try
            {
                plugin.Initialize(context);
            }
            catch
            {
                _plugins.Remove(entry);
                RemoveOwnedEndpoints(entry);
                RemoveOwnedCrewObservers(entry);
                throw;
            }
        }

        internal void RegisterEndpoint(RegisteredServerPlugin owner, string modGuid, ushort schemaVersion, IServerModEndpoint handler)
        {
            if (!ModIdHasher.IsValidModGuid(modGuid, allowReservedCoopPrefix: false))
                throw new ArgumentException("Invalid ModGuid for server endpoint: " + modGuid, nameof(modGuid));
            if (schemaVersion == 0)
                throw new ArgumentOutOfRangeException(nameof(schemaVersion));
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));

            uint modId = ModIdHasher.ComputeModId(modGuid);
            if (modId == ModStateStore.SystemPeerDirectoryModId)
                throw new ArgumentException("Reserved ModId collision for server endpoint: " + modGuid, nameof(modGuid));
            if (_endpointsByModId.ContainsKey(modId))
                throw new InvalidOperationException("Server endpoint already registered for ModId 0x" + modId.ToString("X8"));

            _endpointsByModId[modId] = new RegisteredServerEndpoint
            {
                ModGuid = ModIdHasher.NormalizeGuid(modGuid),
                ModId = modId,
                SchemaVersion = schemaVersion,
                Handler = handler,
                Owner = owner,
            };
            try { EndpointsChanged?.Invoke(); } catch { }
        }

        internal List<KeyValuePair<uint, ushort>> GetActiveEndpointsSnapshot()
        {
            var list = new List<KeyValuePair<uint, ushort>>(_endpointsByModId.Count);
            foreach (var kv in _endpointsByModId)
            {
                if (kv.Value.Owner != null && kv.Value.Owner.Suspended) continue;
                list.Add(new KeyValuePair<uint, ushort>(kv.Key, kv.Value.SchemaVersion));
            }
            list.Sort((a, b) => a.Key.CompareTo(b.Key));
            return list;
        }

        internal RegisteredServerPlugin FindOwnerByPlugin(ISailwindServerPlugin plugin)
        {
            for (int i = 0; i < _plugins.Count; i++)
            {
                if (ReferenceEquals(_plugins[i].Instance, plugin))
                    return _plugins[i];
            }
            return null;
        }

        public bool HasEndpoint(uint modId, out ushort schemaVersion)
        {
            if (_endpointsByModId.TryGetValue(modId, out RegisteredServerEndpoint ep) &&
                (ep.Owner == null || !ep.Owner.Suspended))
            {
                schemaVersion = ep.SchemaVersion;
                return true;
            }
            schemaVersion = 0;
            return false;
        }

        public bool DispatchModPacket(uint modId, PeerSessionSnapshot sender, ushort messageId, byte[] payload, bool reliable)
        {
            if (!_endpointsByModId.TryGetValue(modId, out RegisteredServerEndpoint ep))
                return false;
            if (ep.Owner != null && ep.Owner.Suspended)
                return false;
            try
            {
                ep.Handler.OnModPacket(sender, messageId, payload ?? Array.Empty<byte>(), reliable);
                return true;
            }
            catch (Exception e)
            {
                RecordPluginFault(ep.Owner, "OnModPacket", e);
                return true;
            }
        }

        public void TickAll(long serverTick, double dtSeconds)
        {
            for (int i = 0; i < _plugins.Count; i++)
            {
                RegisteredServerPlugin p = _plugins[i];
                if (p.Suspended) continue;
                try { p.Instance.OnServerTick(serverTick, dtSeconds); }
                catch (Exception e) { RecordPluginFault(p, "OnServerTick", e); }
            }
        }

        public ModHookVerdict EvaluateAuthenticating(PeerAuthContext ctx)
        {
            for (int i = 0; i < _plugins.Count; i++)
            {
                RegisteredServerPlugin p = _plugins[i];
                if (p.Suspended) continue;
                try
                {
                    ModHookVerdict v = p.Instance.OnPeerAuthenticating(ctx);
                    if (v.IsDenied) return v;
                }
                catch (Exception e) { RecordPluginFault(p, "OnPeerAuthenticating", e); }
            }
            if (EventBus != null && EventBus.HasSubscribers<PeerAuthenticatingEvent>())
            {
                var evt = new PeerAuthenticatingEvent
                {
                    SessionId = ctx.SessionId,
                    PlayerId = ctx.PlayerId,
                    PlayerName = ctx.PlayerName ?? "",
                    Endpoint = ctx.Endpoint ?? "",
                    IdentityPubKeyHex = ctx.IdentityPubKeyHex ?? "",
                    IsAdmin = ctx.IsAdmin,
                };
                EventBus.Publish(evt);
                if (evt.Verdict.IsDenied)
                    return new ModHookVerdict((ModHookDecision)evt.Verdict.Decision, evt.Verdict.Reason);
            }
            return ModHookVerdict.Allow();
        }

        public void NotifyPeerJoined(PeerSessionSnapshot peer)
        {
            for (int i = 0; i < _plugins.Count; i++)
            {
                RegisteredServerPlugin p = _plugins[i];
                if (p.Suspended) continue;
                try { p.Instance.OnPeerJoined(peer); }
                catch (Exception e) { RecordPluginFault(p, "OnPeerJoined", e); }
            }
            if (EventBus != null && peer != null && EventBus.HasSubscribers<PeerJoinedEvent>())
            {
                EventBus.Publish(new PeerJoinedEvent { Peer = ToPeerSnapshot(peer) });
            }
        }

        public void NotifyPeerLeft(PeerSessionSnapshot peer, string reason)
        {
            for (int i = 0; i < _plugins.Count; i++)
            {
                RegisteredServerPlugin p = _plugins[i];
                if (p.Suspended) continue;
                try { p.Instance.OnPeerLeft(peer, reason); }
                catch (Exception e) { RecordPluginFault(p, "OnPeerLeft", e); }
            }
            if (EventBus != null && peer != null && EventBus.HasSubscribers<PeerLeftEvent>())
            {
                EventBus.Publish(new PeerLeftEvent { Peer = ToPeerSnapshot(peer), Reason = reason ?? "" });
            }
        }

        public bool TryHandleAdminCommand(AdminCommandContext cmd)
        {
            for (int i = 0; i < _plugins.Count; i++)
            {
                RegisteredServerPlugin p = _plugins[i];
                if (p.Suspended) continue;
                try
                {
                    if (p.Instance.OnConsoleOrAdminCommand(cmd))
                        return true;
                }
                catch (Exception e) { RecordPluginFault(p, "OnConsoleOrAdminCommand", e); }
            }
            return false;
        }

        public ModHookVerdict EvaluateBeforeEconomyOp(EconomyOpHookContext op)
        {
            for (int i = 0; i < _plugins.Count; i++)
            {
                RegisteredServerPlugin p = _plugins[i];
                if (p.Suspended) continue;
                try
                {
                    ModHookVerdict v = p.Instance.OnBeforeEconomyOp(op);
                    if (v.IsDenied) return v;
                }
                catch (Exception e) { RecordPluginFault(p, "OnBeforeEconomyOp", e); }
            }
            if (EventBus != null && EventBus.HasSubscribers<EconomyOpValidatingEvent>())
            {
                var evt = new EconomyOpValidatingEvent
                {
                    OpKind = (ushort)op.OpKind,
                    PlayerId = op.PlayerId,
                    ActorNetId = op.ActorNetId,
                    PortId = op.PortId,
                    TotalCostOrDelta = op.TotalCostOrDelta,
                    CurrencyIndex = op.CurrencyIndex,
                    TargetItemId = op.TargetItemId,
                    TargetBoatIndex = op.TargetBoatIndex,
                };
                EventBus.Publish(evt);
                if (evt.Verdict.IsDenied)
                    return new ModHookVerdict((ModHookDecision)evt.Verdict.Decision, evt.Verdict.Reason);
            }
            return ModHookVerdict.Allow();
        }

        public ModHookVerdict EvaluateBeforeItemOp(ItemOpHookContext op)
        {
            for (int i = 0; i < _plugins.Count; i++)
            {
                RegisteredServerPlugin p = _plugins[i];
                if (p.Suspended) continue;
                try
                {
                    ModHookVerdict v = p.Instance.OnBeforeItemOp(op);
                    if (v.IsDenied) return v;
                }
                catch (Exception e) { RecordPluginFault(p, "OnBeforeItemOp", e); }
            }
            if (EventBus != null && EventBus.HasSubscribers<ItemOpValidatingEvent>())
            {
                var evt = new ItemOpValidatingEvent
                {
                    OpKind = (ushort)op.OpKind,
                    PlayerId = op.PlayerId,
                    ActorNetId = op.ActorNetId,
                    ItemId = op.ItemId,
                    VesselId = op.VesselId,
                    PrefabIndex = op.PrefabIndex,
                };
                EventBus.Publish(evt);
                if (evt.Verdict.IsDenied)
                    return new ModHookVerdict((ModHookDecision)evt.Verdict.Decision, evt.Verdict.Reason);
            }
            return ModHookVerdict.Allow();
        }

        public ModHookVerdict EvaluateBeforeModStateWrite(ModStateWriteHookContext write)
        {
            for (int i = 0; i < _plugins.Count; i++)
            {
                RegisteredServerPlugin p = _plugins[i];
                if (p.Suspended) continue;
                try
                {
                    ModHookVerdict v = p.Instance.OnBeforeModStateWrite(write);
                    if (v.IsDenied) return v;
                }
                catch (Exception e) { RecordPluginFault(p, "OnBeforeModStateWrite", e); }
            }
            if (EventBus != null && EventBus.HasSubscribers<ModStateWriteValidatingEvent>())
            {
                var evt = new ModStateWriteValidatingEvent
                {
                    PlayerId = write.PlayerId,
                    ActorNetId = write.ActorNetId,
                    ModId = write.ModId,
                    IsDurableWal = write.IsDurableWal,
                    Scope = (ContractModStateScope)(byte)write.Scope,
                    KeyId = write.KeyId,
                    EntityGuid = write.EntityGuid,
                    EntityUInt = write.EntityUInt,
                    EntitySceneKey = write.EntitySceneKey ?? "",
                    IsDelete = write.IsDelete,
                    ValueBytes = write.ValueBytes,
                };
                EventBus.Publish(evt);
                if (evt.Verdict.IsDenied)
                    return new ModHookVerdict((ModHookDecision)evt.Verdict.Decision, evt.Verdict.Reason);
            }
            return ModHookVerdict.Allow();
        }

        public ModHookVerdict EvaluateBeforeModPacketRelay(ModPacketRelayHookContext packet)
        {
            for (int i = 0; i < _plugins.Count; i++)
            {
                RegisteredServerPlugin p = _plugins[i];
                if (p.Suspended) continue;
                try
                {
                    ModHookVerdict v = p.Instance.OnBeforeModPacketRelay(packet);
                    if (v.IsDenied) return v;
                }
                catch (Exception e) { RecordPluginFault(p, "OnBeforeModPacketRelay", e); }
            }
            if (EventBus != null && EventBus.HasSubscribers<ModPacketRelayValidatingEvent>())
            {
                var evt = new ModPacketRelayValidatingEvent
                {
                    SenderNetId = packet.SenderNetId,
                    SenderPlayerId = packet.SenderPlayerId,
                    ModId = packet.ModId,
                    MessageId = packet.MessageId,
                    RoutingTarget = (byte)packet.RoutingTarget,
                    Reliable = packet.Reliable,
                    PayloadBytes = packet.PayloadBytes,
                };
                EventBus.Publish(evt);
                if (evt.Verdict.IsDenied)
                    return new ModHookVerdict((ModHookDecision)evt.Verdict.Decision, evt.Verdict.Reason);
            }
            return ModHookVerdict.Allow();
        }

        public void NotifyAfterEconomyOpCommitted(EconomyOpCommittedContext op)
        {
            if (op == null) return;
            for (int i = 0; i < _plugins.Count; i++)
            {
                RegisteredServerPlugin p = _plugins[i];
                if (p.Suspended) continue;
                if (!(p.Instance is ISailwindServerEconomyObserver observer)) continue;
                try { observer.OnAfterEconomyOpCommitted(op); }
                catch (Exception e) { RecordPluginFault(p, "OnAfterEconomyOpCommitted", e); }
            }
            if (EventBus != null && EventBus.HasSubscribers<EconomyOpCommittedEvent>())
            {
                EventBus.Publish(new EconomyOpCommittedEvent
                {
                    OperationId = op.OperationId,
                    UtcMs = op.UtcMs,
                    OpKind = (ushort)op.OpKind,
                    OpKindName = op.OpKind.ToString(),
                    PlayerId = op.PlayerId,
                    PlayerName = op.PlayerName ?? "",
                    PortId = op.PortId,
                    AmountOrDelta = op.AmountOrDelta,
                    CurrencyIndex = op.CurrencyIndex,
                    ItemCount = op.ItemCount,
                    TargetBoatIndex = op.TargetBoatIndex,
                    SourcePluginGuid = op.SourcePluginGuid ?? "",
                });
            }
        }

        internal void RegisterCrewObserver(RegisteredServerPlugin owner, ISailwindServerCrewObserver observer)
        {
            if (owner == null || observer == null) return;
            for (int i = 0; i < _crewObservers.Count; i++)
            {
                if (ReferenceEquals(_crewObservers[i].Observer, observer))
                    return;
            }
            _crewObservers.Add(new RegisteredCrewObserver { Owner = owner, Observer = observer });
        }

        internal bool HasPlayerCrewChangeObservers
        {
            get
            {
                if (_crewObservers.Count != 0 || EventBus?.HasSubscribers<PlayerCrewChangedEvent>() == true)
                    return true;
                for (int i = 0; i < _plugins.Count; i++)
                    if (_plugins[i].Instance is ISailwindServerCrewObserver)
                        return true;
                return false;
            }
        }

        public void NotifyPlayerCrewChanged(PlayerCrewChangedContext change)
        {
            if (change == null) return;
            for (int i = 0; i < _plugins.Count; i++)
            {
                RegisteredServerPlugin p = _plugins[i];
                if (p.Suspended) continue;
                if (!(p.Instance is ISailwindServerCrewObserver observer)) continue;
                try { observer.OnPlayerCrewChanged(change); }
                catch (Exception e) { RecordPluginFault(p, "OnPlayerCrewChanged", e); }
            }
            for (int i = 0; i < _crewObservers.Count; i++)
            {
                RegisteredCrewObserver reg = _crewObservers[i];
                if (reg.Owner != null && reg.Owner.Suspended) continue;
                if (reg.Owner != null && ReferenceEquals(reg.Owner.Instance, reg.Observer)) continue;
                try { reg.Observer.OnPlayerCrewChanged(change); }
                catch (Exception e)
                {
                    if (reg.Owner != null)
                        RecordPluginFault(reg.Owner, "OnPlayerCrewChanged", e);
                }
            }
            if (EventBus != null && EventBus.HasSubscribers<PlayerCrewChangedEvent>())
            {
                EventBus.Publish(new PlayerCrewChangedEvent
                {
                    PlayerId = change.PlayerId,
                    PlayerName = change.PlayerName ?? "",
                    PreviousCrewId = change.PreviousCrewId,
                    PreviousCrewName = change.PreviousCrewName ?? "",
                    NewCrewId = change.NewCrewId,
                    NewCrewName = change.NewCrewName ?? "",
                    Reason = change.Reason ?? "",
                });
            }
        }

        internal static PeerSnapshot ToPeerSnapshot(PeerSessionSnapshot s) => new PeerSnapshot
        {
            SessionId = s.SessionId,
            NetId = s.NetId,
            PlayerId = s.PlayerId,
            PlayerName = s.PlayerName ?? "",
            BubbleId = s.BubbleId,
            IsBubbleLeader = s.IsBubbleLeader,
            AboardBoatIndex = s.AboardBoatIndex,
            PingMs = s.PingMs,
            RealX = s.RealX,
            RealY = s.RealY,
            RealZ = s.RealZ,
        };

        public ServerPluginRegistrationInfo[] GetPluginInfos()
        {
            var arr = new ServerPluginRegistrationInfo[_plugins.Count];
            for (int i = 0; i < _plugins.Count; i++)
            {
                RegisteredServerPlugin p = _plugins[i];
                arr[i] = new ServerPluginRegistrationInfo
                {
                    PluginGuid = p.Instance.PluginGuid ?? "",
                    DisplayName = p.Instance.DisplayName ?? "",
                    Version = p.Instance.Version ?? "",
                    ApiVersion = p.Instance.TargetServerPluginApiVersion,
                    Suspended = p.Suspended,
                    ErrorCount = p.ErrorCount,
                };
            }
            return arr;
        }

        internal void RemovePluginAndEndpoints(ISailwindServerPlugin plugin)
        {
            if (plugin == null) return;
            for (int i = _plugins.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_plugins[i].Instance, plugin))
                {
                    RegisteredServerPlugin entry = _plugins[i];
                    _plugins.RemoveAt(i);
                    RemoveOwnedEndpoints(entry);
                    RemoveOwnedCrewObservers(entry);
                    return;
                }
            }
        }

        public void ShutdownAll()
        {
            for (int i = _plugins.Count - 1; i >= 0; i--)
            {
                RegisteredServerPlugin p = _plugins[i];
                try { p.Instance.Shutdown(); }
                catch (Exception e) { _log?.Invoke("[ServerPlugin] Shutdown error for " + p.Instance.PluginGuid + ": " + e.Message); }
                try { p.LoaderHandle?.Dispose(); } catch { }
            }
            _plugins.Clear();
            _endpointsByModId.Clear();
            _crewObservers.Clear();
        }

        private void RemoveOwnedCrewObservers(RegisteredServerPlugin owner)
        {
            if (owner == null) return;
            for (int i = _crewObservers.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_crewObservers[i].Owner, owner))
                    _crewObservers.RemoveAt(i);
            }
        }

        private void RemoveOwnedEndpoints(RegisteredServerPlugin owner)
        {
            if (owner == null) return;
            var remove = new List<uint>();
            foreach (var kv in _endpointsByModId)
            {
                if (ReferenceEquals(kv.Value.Owner, owner))
                    remove.Add(kv.Key);
            }
            for (int i = 0; i < remove.Count; i++)
                _endpointsByModId.Remove(remove[i]);
            if (remove.Count > 0)
            {
                try { EndpointsChanged?.Invoke(); } catch { }
            }
        }

        private void RecordPluginFault(RegisteredServerPlugin p, string site, Exception e)
        {
            if (p == null) return;
            p.ErrorCount++;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (p.WindowStartUtcMs == 0 || now - p.WindowStartUtcMs > ErrorWindowMs)
            {
                p.WindowStartUtcMs = now;
                p.WindowErrors = 1;
            }
            else
            {
                p.WindowErrors++;
            }

            if (p.ErrorCount <= 5 || p.ErrorCount % 25 == 0)
                _log?.Invoke("[ServerPlugin] Fault in " + p.Instance.PluginGuid + " (" + site + "): " + e.Message);

            if (!p.Suspended && p.WindowErrors > MaxPluginErrorsPerWindow)
            {
                p.Suspended = true;
                RemoveOwnedEndpoints(p);
                _log?.Invoke("[ServerPlugin] Suspended " + p.Instance.PluginGuid + " after repeated faults.");
            }
        }
    }
}
