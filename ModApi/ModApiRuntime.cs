using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    internal static partial class ModApiRuntime
    {
        internal struct CachedStateValue
        {
            public ModStateScope Scope;
            public ModVisibility Visibility;
            public ModWritePolicy WritePolicy;
            public bool Deleted;
            public bool FromServerPlugin;
            public ushort BoatIndex;
            public Guid VesselId;
            public uint ItemId;
            public Guid PlayerId;
            public string SceneKey;
            public ushort KeyId;
            public uint Revision;
            public byte[] Value;
        }

        internal struct ModStateCacheKey : IEquatable<ModStateCacheKey>
        {
            public ModStateScope Scope;
            public ushort KeyId;
            public ushort BoatIndex;
            public Guid VesselId;
            public uint ItemId;
            public Guid PlayerId;
            public string SceneKey;

            public bool Equals(ModStateCacheKey other)
                => Scope == other.Scope &&
                   KeyId == other.KeyId &&
                   BoatIndex == other.BoatIndex &&
                   VesselId == other.VesselId &&
                   ItemId == other.ItemId &&
                   PlayerId == other.PlayerId &&
                   string.Equals(SceneKey ?? "", other.SceneKey ?? "", StringComparison.Ordinal);

            public override bool Equals(object obj) => obj is ModStateCacheKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = (int)Scope;
                    h = (h * 397) ^ KeyId;
                    h = (h * 397) ^ BoatIndex;
                    h = (h * 397) ^ VesselId.GetHashCode();
                    h = (h * 397) ^ (int)ItemId;
                    h = (h * 397) ^ PlayerId.GetHashCode();
                    h = (h * 397) ^ (SceneKey != null ? StringComparer.Ordinal.GetHashCode(SceneKey) : 0);
                    return h;
                }
            }
        }

        private sealed class QueuedCallback
        {
            public ModHandle TargetMod;
            public string Site;
            public Action Invoke;
        }

        private sealed class PendingTxEntry
        {
            public ModHandle Mod;
            public Action<ModTransactionResult> Callback;
            public float CreatedRealtime;
        }

        private sealed class BaselineAssembly
        {
            public uint BaselineId;
            public ModBaselineReason Reason;
            public uint BatchCount;
            public int ReceivedBatches;
            public double ElapsedGameHours;
            public double ElapsedRealSeconds;
            public readonly HashSet<uint> SeenBatches = new HashSet<uint>();
            public readonly List<ModStateDeltaEntry> Entries = new List<ModStateDeltaEntry>();
        }

        private sealed class InboundStreamBuffer
        {
            public uint ModId;
            public uint StreamId;
            public uint SenderNetId;
            public ModMediaKind MediaKind;
            public uint TotalBytes;
            public ushort ExpectedNextChunk;
            public byte[] ExpectedSha256;
            public MemoryStream Buffer;
            public float LastActivityRealtime;
        }

        private sealed class OutboundStreamRecord
        {
            public uint ModId;
            public uint StreamId;
            public uint TargetNetId;
            public bool Aborted;
        }

        private sealed class P2PRemotePeerInfo
        {
            public uint NetId;
            public Guid PlayerId;
            public ModRegistrationRecord[] Mods = Array.Empty<ModRegistrationRecord>();
        }

        internal sealed class ModHandle : ICoopModHandle
        {
            public readonly ModRegistrationSpec Spec;
            public readonly ModFaultTracker Faults;
            public readonly ModBubbleAdapter BubbleService;
            public readonly Dictionary<ushort, Action<ModPacketContext, ModPayloadReader>> ReliableHandlers = new Dictionary<ushort, Action<ModPacketContext, ModPayloadReader>>();
            public readonly Dictionary<ushort, Action<ModPacketContext, ModPayloadReader>> UnreliableHandlers = new Dictionary<ushort, Action<ModPacketContext, ModPayloadReader>>();
            public readonly Dictionary<ModMediaKind, Action<ModStreamReceivedContext>> StreamHandlers = new Dictionary<ModMediaKind, Action<ModStreamReceivedContext>>();
            public readonly Dictionary<ModStateCacheKey, CachedStateValue> StateCache = new Dictionary<ModStateCacheKey, CachedStateValue>();
            public uint SoloRevisionSeq;
            public ModInputCaptureFlags InputCaptureFlags;
            public int ConsumedEscapeFrame = -1;

            private readonly ModAuthorityView _authorityView;
            private readonly ModNetChannelImpl _netChannel;
            private readonly ModStateClientImpl _stateClient;
            private readonly ModStreamServiceImpl _streamService;
            private readonly ModInputServiceImpl _inputService;

            public ModHandle(ModRegistrationSpec spec, uint modId)
            {
                Spec = spec;
                ModGuid = ModIdHasher.NormalizeGuid(spec.ModGuid);
                ModId = modId;
                SchemaVersion = spec.SchemaVersion;
                Faults = new ModFaultTracker(
                    string.IsNullOrEmpty(spec.DisplayName) ? ModGuid : spec.DisplayName,
                    logError: msg => Plugin.Logger?.LogWarning(msg),
                    onTrippedNotice: notice =>
                    {
                        try { CoopBehaviour.Notice(notice); } catch { }
                    });
                BubbleService = new ModBubbleAdapter(modId);
                _authorityView = new ModAuthorityView();
                _netChannel = new ModNetChannelImpl(this);
                _stateClient = new ModStateClientImpl(this);
                _streamService = new ModStreamServiceImpl(this);
                _inputService = new ModInputServiceImpl(this);
            }

            public string ModGuid { get; }
            public uint ModId { get; }
            public ushort SchemaVersion { get; }

            public IModAuthorityView Authority => _authorityView;
            public IModNetChannel Net => _netChannel;
            public IModStateClient State => _stateClient;
            public IModEntityService Entities => SharedEntityService;
            public IModCoordService Coords => SharedCoordService;
            public IModBubbleService Bubbles => BubbleService;
            public IModStreamService Streams => _streamService;
            public IModInputService Input => _inputService;

            public event Action<ModSessionStartedContext> SessionStarted;
            public event Action<ModSessionEndedContext> SessionEnded;
            public event Action<VesselSimAcquiredContext> VesselSimulationAcquired;
            public event Action<VesselSimReleasedContext> VesselSimulationReleased;
            public event Action<VesselPrewarmContext> VesselPrewarmed;
            public event Action<float> NetworkTick;
            public event Action<float> NetworkLateTick;

            public bool HasActiveRemotePeer
            {
                get
                {
                    lock (Sync)
                    {
                        uint selfNet = CurrentLocalNetId();
                        foreach (KeyValuePair<uint, Dictionary<uint, ushort>> kv in PeerModSchemasByNetId)
                        {
                            if (kv.Key == selfNet) continue;
                            if (kv.Value.TryGetValue(ModId, out ushort s) && s == SchemaVersion)
                                return true;
                        }
                        if (HasServerEndpointsAdvertisement)
                        {
                            if (AdvertisedServerEndpoints.TryGetValue(ModId, out ushort advSchema) && advSchema == SchemaVersion)
                                return true;
                        }
                        else if (NegotiatedServerEndpoints.TryGetValue(ModId, out NegotiatedModApiEntry ep) &&
                            (ep.NegotiatedFlags & 1u) != 0u && ep.SchemaVersion == SchemaVersion)
                        {
                            return true;
                        }
                        return false;
                    }
                }
            }

            public bool HasServerEndpoint
            {
                get
                {
                    lock (Sync)
                    {
                        if (HasServerEndpointsAdvertisement)
                            return AdvertisedServerEndpoints.TryGetValue(ModId, out ushort advSchema) && advSchema > 0;
                        return NegotiatedServerEndpoints.TryGetValue(ModId, out NegotiatedModApiEntry ep) &&
                               (ep.NegotiatedFlags & 1u) != 0u;
                    }
                }
            }

            public ushort ServerEndpointSchemaVersion
            {
                get
                {
                    lock (Sync)
                    {
                        if (HasServerEndpointsAdvertisement)
                            return AdvertisedServerEndpoints.TryGetValue(ModId, out ushort advSchema) ? advSchema : (ushort)0;
                        if (NegotiatedServerEndpoints.TryGetValue(ModId, out NegotiatedModApiEntry ep) &&
                            (ep.NegotiatedFlags & 1u) != 0u)
                            return ep.SchemaVersion;
                        return 0;
                    }
                }
            }

            public bool IsPeerCompatible(uint peerNetId)
            {
                if (peerNetId == 0u) return false;
                lock (Sync)
                {
                    if (peerNetId == 1u)
                    {
                        if (HasServerEndpointsAdvertisement)
                            return AdvertisedServerEndpoints.TryGetValue(ModId, out ushort advSchema) && advSchema == SchemaVersion;
                        if (NegotiatedServerEndpoints.TryGetValue(ModId, out NegotiatedModApiEntry ep) &&
                            (ep.NegotiatedFlags & 1u) != 0u && ep.SchemaVersion == SchemaVersion)
                            return true;
                        return false;
                    }

                    return PeerModSchemasByNetId.TryGetValue(peerNetId, out Dictionary<uint, ushort> map) &&
                           map.TryGetValue(ModId, out ushort s) &&
                           s == SchemaVersion;
                }
            }

            internal void EmitSessionStarted(ModSessionStartedContext ctx)
            {
                var cb = SessionStarted;
                if (cb != null)
                {
                    Faults.ExecuteGuarded("SessionStarted", NowMs(), () => cb(ctx));
                }
            }

            internal void EmitSessionEnded(ModSessionEndedContext ctx)
            {
                var cb = SessionEnded;
                if (cb != null)
                {
                    Faults.ExecuteGuarded("SessionEnded", NowMs(), () => cb(ctx));
                }
            }

            internal void EmitVesselAcquired(VesselSimAcquiredContext ctx)
            {
                var cb = VesselSimulationAcquired;
                if (cb != null)
                {
                    Faults.ExecuteGuarded("VesselSimulationAcquired", NowMs(), () => cb(ctx));
                }
            }

            internal void EmitVesselReleased(VesselSimReleasedContext ctx)
            {
                var cb = VesselSimulationReleased;
                if (cb != null)
                {
                    Faults.ExecuteGuarded("VesselSimulationReleased", NowMs(), () => cb(ctx));
                }
            }

            internal void EmitVesselPrewarmed(VesselPrewarmContext ctx)
            {
                var cb = VesselPrewarmed;
                if (cb != null)
                {
                    Faults.ExecuteGuarded("VesselPrewarmed", NowMs(), () => cb(ctx));
                }
            }

            internal void EmitStateChanged(ModStateChangeEvent ev) => _stateClient.Emit(ev);
            internal void EmitNetworkTick(float dt)
            {
                var cb = NetworkTick;
                if (cb != null) Faults.ExecuteGuarded("NetworkTick", NowMs(), () => cb(dt));
            }
            internal void EmitNetworkLateTick(float dt)
            {
                var cb = NetworkLateTick;
                if (cb != null) Faults.ExecuteGuarded("NetworkLateTick", NowMs(), () => cb(dt));
            }
        }

        private sealed class ModAuthorityView : IModAuthorityView
        {
            public bool IsInSession => ModApiRuntime.IsInSession;
            public SessionTopology Topology => CurrentTopology;
            public uint LocalNetId => CurrentLocalNetId();
            public Guid LocalPlayerId => CurrentLocalPlayerId();
            public uint BubbleId
            {
                get
                {
                    IAuthorityContext auth = GetAuthority();
                    return auth != null && auth.HasBubbleAssignment ? auth.ActiveBubbleId : 0u;
                }
            }
            public uint BubbleEpoch
            {
                get
                {
                    IAuthorityContext auth = GetAuthority();
                    return auth != null && auth.HasBubbleAssignment ? auth.ActiveBubbleEpoch : 0u;
                }
            }
            public bool IsBubbleLeader
            {
                get
                {
                    CoopBehaviour coop = CoopBehaviour.Instance;
                    if (coop == null) return true;
                    IAuthorityContext auth = coop.Authority;
                    if (auth != null && auth.HasBubbleAssignment) return auth.IsBubbleLeader;
                    if (coop.Net != null && coop.Net.State == LinkState.Connected)
                        return coop.Net.Role == Role.Host;
                    return true;
                }
            }
            public bool IsWorldAuthority
            {
                get
                {
                    CoopBehaviour coop = CoopBehaviour.Instance;
                    if (coop == null) return true;
                    if (coop.Dedicated != null && coop.Dedicated.IsActive)
                        return coop.IsBubbleHosting;
                    if (coop.Net != null && coop.Net.State == LinkState.Connected)
                        return coop.Net.Role == Role.Host;
                    return true;
                }
            }
            public bool SimulatesBoat(ushort boatIndex)
            {
                CoopBehaviour coop = CoopBehaviour.Instance;
                if (coop == null) return true;
                IAuthorityContext auth = coop.Authority;
                if (auth != null && auth.HasBubbleAssignment)
                    return auth.SimulatesBoat(boatIndex);
                if (coop.Dedicated != null && coop.Dedicated.IsActive)
                    return auth != null && auth.SimulatesBoat(boatIndex);
                if (coop.Net != null && coop.Net.State == LinkState.Connected)
                    return coop.Net.Role == Role.Host;
                return true;
            }
            public bool CanControlItem(uint itemId)
            {
                CoopBehaviour coop = CoopBehaviour.Instance;
                if (coop == null || !IsInSession) return true;
                ItemSync items = coop.Items;
                return items != null ? items.CanLocalControlItem(itemId) : IsBubbleLeader;
            }
        }

        private sealed class ModNetChannelImpl : IModNetChannel
        {
            private readonly ModHandle _owner;
            public ModNetChannelImpl(ModHandle owner) { _owner = owner; }

            public void RegisterReliableHandler(ushort messageId, Action<ModPacketContext, ModPayloadReader> handler)
            {
                lock (Sync)
                {
                    if (handler == null) _owner.ReliableHandlers.Remove(messageId);
                    else _owner.ReliableHandlers[messageId] = handler;
                }
            }

            public void RegisterUnreliableHandler(ushort messageId, Action<ModPacketContext, ModPayloadReader> handler)
            {
                lock (Sync)
                {
                    if (handler == null) _owner.UnreliableHandlers.Remove(messageId);
                    else _owner.UnreliableHandlers[messageId] = handler;
                }
            }

            public void SendToWorldServer(ushort messageId, Action<ModPayloadWriter> write)
                => SendReliableInternal(_owner, ModRoutingTarget.ToWorldServer, messageId, 0u, 0, includeSelf: false, write);

            public void SendToBubbleLeader(ushort messageId, Action<ModPayloadWriter> write, bool reliable = true)
            {
                if (reliable)
                    SendReliableInternal(_owner, ModRoutingTarget.ToBubbleLeader, messageId, 0u, 0, includeSelf: true, write);
                else
                    SendUnreliableInternal(_owner, ModRoutingTarget.ToBubbleLeader, messageId, 0u, 0, 0f, includeSelf: true, write);
            }

            public void BroadcastToBubbleMembers(ushort messageId, Action<ModPayloadWriter> write, bool reliable = true, bool includeSelf = false)
            {
                if (reliable)
                    SendReliableInternal(_owner, ModRoutingTarget.ToBubbleMembers, messageId, 0u, 0, includeSelf, write);
                else
                    SendUnreliableInternal(_owner, ModRoutingTarget.ToBubbleMembers, messageId, 0u, 0, 0f, includeSelf, write);
            }

            public void BroadcastToSessionPeers(ushort messageId, Action<ModPayloadWriter> write, bool reliable = true, bool includeSelf = false)
            {
                if (reliable)
                    SendReliableInternal(_owner, ModRoutingTarget.ToAllSessionPeers, messageId, 0u, 0, includeSelf, write);
                else
                    SendUnreliableInternal(_owner, ModRoutingTarget.ToAllSessionPeers, messageId, 0u, 0, 0f, includeSelf, write);
            }

            public void BroadcastToBoatSimulators(ushort boatIndex, ushort messageId, Action<ModPayloadWriter> write, bool reliable = true)
            {
                if (reliable)
                    SendReliableInternal(_owner, ModRoutingTarget.ToBoatSimulators, messageId, 0u, boatIndex, includeSelf: false, write);
                else
                    SendUnreliableInternal(_owner, ModRoutingTarget.ToBoatSimulators, messageId, 0u, boatIndex, 0f, includeSelf: false, write);
            }

            public void SendToPlayer(uint targetNetId, ushort messageId, Action<ModPayloadWriter> write, bool reliable = true)
            {
                if (reliable)
                    SendReliableInternal(_owner, ModRoutingTarget.ToSpecificPlayer, messageId, targetNetId, 0, includeSelf: false, write);
                else
                    SendUnreliableInternal(_owner, ModRoutingTarget.ToSpecificPlayer, messageId, targetNetId, 0, 0f, includeSelf: false, write);
            }

            public void BroadcastNearbyUnreliable(ushort messageId, float maxRangeMeters, Action<ModPayloadWriter> write)
                => SendUnreliableInternal(_owner, ModRoutingTarget.ToNearbyPeers, messageId, 0u, 0, maxRangeMeters, includeSelf: false, write);
        }

        private sealed class ModStateClientImpl : IModStateClient
        {
            private readonly ModHandle _owner;
            public ModStateClientImpl(ModHandle owner) { _owner = owner; }

            public event Action<ModStateChangeEvent> StateChanged;

            internal void Emit(ModStateChangeEvent ev)
            {
                var cb = StateChanged;
                if (cb != null)
                    _owner.Faults.ExecuteGuarded("StateChanged", NowMs(), () => cb(ev));
            }

            public bool TryGetGlobal(ushort keyId, out byte[] value, out uint revision)
                => TryGetStateInternal(_owner, ModStateScope.Global, keyId, 0, Guid.Empty, 0u, Guid.Empty, "", out value, out revision);

            public bool TryGetVessel(ushort boatIndex, ushort keyId, out byte[] value, out uint revision)
                => TryGetStateInternal(_owner, ModStateScope.Vessel, keyId, boatIndex, Guid.Empty, 0u, Guid.Empty, "", out value, out revision);

            public bool TryGetItem(uint itemId, ushort keyId, out byte[] value, out uint revision)
                => TryGetStateInternal(_owner, ModStateScope.Item, keyId, 0, Guid.Empty, itemId, Guid.Empty, "", out value, out revision);

            public bool TryGetPlayer(Guid playerId, ushort keyId, out byte[] value, out uint revision)
                => TryGetStateInternal(_owner, ModStateScope.Player, keyId, 0, Guid.Empty, 0u, playerId, "", out value, out revision);

            public bool TryGetScene(string sceneKey, ushort keyId, out byte[] value, out uint revision)
                => TryGetStateInternal(_owner, ModStateScope.Scene, keyId, 0, Guid.Empty, 0u, Guid.Empty, sceneKey, out value, out revision);

            public void SetVesselState(ushort boatIndex, ushort keyId, byte[] value, ModVisibility vis = ModVisibility.Public)
            {
                SendImmediateWriteInternal(_owner, ModStateScope.Vessel, keyId, boatIndex, 0u, Guid.Empty, "", value, vis, ModWritePolicy.BubbleLeaderOnly);
            }

            public void SetItemState(uint itemId, ushort keyId, byte[] value, ModVisibility vis = ModVisibility.Public)
            {
                SendImmediateWriteInternal(_owner, ModStateScope.Item, keyId, 0, itemId, Guid.Empty, "", value, vis, ModWritePolicy.BubbleLeaderOnly);
            }

            public void SetPlayerState(Guid playerId, ushort keyId, byte[] value, ModVisibility vis = ModVisibility.OwnerOnly)
            {
                SendImmediateWriteInternal(_owner, ModStateScope.Player, keyId, 0, 0u, playerId, "", value, vis, ModWritePolicy.EntityOwnerOnly);
            }

            public Guid SubmitTransaction(Action<ModStateTransactionBuilder> build, Action<ModTransactionResult> onReceipt = null)
                => SubmitTransactionInternal(_owner, build, onReceipt);
        }

        private sealed class ModStreamServiceImpl : IModStreamService
        {
            private readonly ModHandle _owner;
            public ModStreamServiceImpl(ModHandle owner) { _owner = owner; }

            public uint SendMediaStream(uint targetNetId, ModMediaKind mediaKind, byte[] data)
                => SendMediaStreamInternal(_owner, targetNetId, mediaKind, data);

            public void RegisterStreamHandler(ModMediaKind mediaKind, Action<ModStreamReceivedContext> handler)
            {
                lock (Sync)
                {
                    if (handler == null) _owner.StreamHandlers.Remove(mediaKind);
                    else _owner.StreamHandlers[mediaKind] = handler;
                }
            }

            public void AbortStream(uint streamId)
                => AbortOutboundStreamInternal(_owner, streamId);
        }

        private sealed class ModInputServiceImpl : IModInputService
        {
            private readonly ModHandle _owner;
            public ModInputServiceImpl(ModHandle owner) { _owner = owner; }

            public void SetInputCapture(ModInputCaptureFlags flags)
                => SetModInputCapture(_owner, flags);

            public CoopUiBlockFlags GetExternalUiBlocks()
                => GetExternalUiBlocksForMod(_owner.ModId);

            public void ShowToast(string text, float lifetimeSeconds = 5f)
                => ShowToastInternal(text, lifetimeSeconds);

            public bool RegisterKeybind(string keybindId, string label, KeyCode defaultKey, bool allowNone, Func<KeyCode> getKey, Action<KeyCode> setKey)
            {
                if (getKey == null || setKey == null)
                    return false;
                Func<KeyCode> guardedGet = () =>
                {
                    KeyCode result = KeyCode.None;
                    _owner.Faults.ExecuteGuarded("Keybind.Get", NowMs(), () => { result = getKey(); });
                    return result;
                };
                Action<KeyCode> guardedSet = key =>
                {
                    _owner.Faults.ExecuteGuarded("Keybind.Set", NowMs(), () => setKey(key));
                };
                return CoopKeybinds.RegisterModKeybind(
                    _owner.Spec.ModGuid,
                    _owner.Spec.DisplayName,
                    keybindId,
                    label,
                    defaultKey,
                    allowNone,
                    guardedGet,
                    guardedSet);
            }

            public bool UnregisterKeybind(string keybindId)
                => CoopKeybinds.UnregisterModKeybind(_owner.Spec.ModGuid, keybindId);

            public void NotifyKeybindChanged()
                => CoopKeybinds.NotifyExternalChanged();
        }

        private static readonly object Sync = new object();
        private static readonly Dictionary<string, ModHandle> HandlesByGuid = new Dictionary<string, ModHandle>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<uint, ModHandle> HandlesById = new Dictionary<uint, ModHandle>();
        private static readonly List<ModHandle> OrderedHandles = new List<ModHandle>();

        private static readonly ModCoordService SharedCoordService = new ModCoordService();
        private static readonly ModEntityService SharedEntityService = new ModEntityService();

        private static readonly Dictionary<ushort, Guid> VesselIdsByBoat = new Dictionary<ushort, Guid>();
        private static readonly Dictionary<Guid, ushort> BoatByVesselId = new Dictionary<Guid, ushort>();
        private static readonly Dictionary<uint, Dictionary<uint, ushort>> PeerModSchemasByNetId = new Dictionary<uint, Dictionary<uint, ushort>>();
        private static readonly Dictionary<uint, NegotiatedModApiEntry> NegotiatedServerEndpoints = new Dictionary<uint, NegotiatedModApiEntry>();
        private static readonly Dictionary<uint, ushort> AdvertisedServerEndpoints = new Dictionary<uint, ushort>();
        private static bool HasServerEndpointsAdvertisement;
        private static readonly List<VesselSpawnService.PierBerthSpec> ServerBerths = new List<VesselSpawnService.PierBerthSpec>();

        internal static bool TryIdentifyServerBerth(Vector3 pos, out WorldDatabase.StarterPierBerth berth)
        {
            lock (Sync) return VesselSpawnService.TryIdentifyPierBerth(pos, out berth, ServerBerths);
        }
        private static readonly Dictionary<uint, Guid> PeerPlayerIdByNetId = new Dictionary<uint, Guid>();
        private static readonly Dictionary<uint, string> PeerNameByNetId = new Dictionary<uint, string>();
        private static readonly Dictionary<Guid, PendingTxEntry> PendingTransactions = new Dictionary<Guid, PendingTxEntry>();
        private static readonly Dictionary<uint, BaselineAssembly> PendingBaselines = new Dictionary<uint, BaselineAssembly>();
        private static readonly Dictionary<ulong, InboundStreamBuffer> InboundStreams = new Dictionary<ulong, InboundStreamBuffer>();
        private static readonly Dictionary<uint, OutboundStreamRecord> OutboundStreams = new Dictionary<uint, OutboundStreamRecord>();
        private static readonly Queue<QueuedCallback> QueuedCallbacks = new Queue<QueuedCallback>();

        // P2P host state backing when running in LegacyP2P mode
        private static readonly Dictionary<uint, P2PRemotePeerInfo> P2PRemotePeers = new Dictionary<uint, P2PRemotePeerInfo>();
        private static WorldDatabase _p2pHostDb;
        private static ModStateStore _p2pHostStore;
        private static double _pendingJoinElapsedHours;
        private static double _pendingJoinElapsedRealSec;
        private static readonly HashSet<ushort> ActiveSimulatedBoats = new HashSet<ushort>();
        private static readonly Dictionary<ushort, VesselSimAcquiredContext> PendingVesselAcquired = new Dictionary<ushort, VesselSimAcquiredContext>();
        private static readonly Dictionary<ushort, float> PendingHandoverDeadline = new Dictionary<ushort, float>();
        private static readonly Dictionary<ushort, VesselSimAcquiredContext> BufferedHandoverElapsed = new Dictionary<ushort, VesselSimAcquiredContext>();
        private static readonly HashSet<ushort> AcquiredNotifiedBoats = new HashSet<ushort>();

        private static bool _sessionActiveFlag;
        private static bool _sessionStartedEmitted;
        private static bool _p2pClientAwaitingInitialBaseline;
        private static float _p2pClientJoinBaselineDeadline;
        private static uint _nextStreamId = 1u;
        private static ModPayloadWriter _pooledWriter;

        public static bool IsInSession
        {
            get
            {
                CoopBehaviour coop = CoopBehaviour.Instance;
                if (coop == null) return false;
                if (coop.Dedicated != null && coop.Dedicated.IsActive)
                    return _sessionActiveFlag && coop.Dedicated.State == DedicatedClientState.Playing;
                return _sessionActiveFlag &&
                       coop.Net != null &&
                       coop.Net.State == LinkState.Connected &&
                       (coop.Net.Role == Role.Host || (coop.ClientJoined && !coop.ClientAwaitingWorldSync));
            }
        }

        public static SessionTopology CurrentTopology
        {
            get
            {
                CoopBehaviour coop = CoopBehaviour.Instance;
                if (coop == null) return SessionTopology.Offline;
                if (coop.Dedicated != null && coop.Dedicated.IsActive && _sessionActiveFlag && coop.Dedicated.State == DedicatedClientState.Playing)
                    return coop.IsBubbleHosting ? SessionTopology.EmbeddedBubble : SessionTopology.Dedicated;
                if (_sessionActiveFlag &&
                    coop.Net != null &&
                    coop.Net.State == LinkState.Connected &&
                    (coop.Net.Role == Role.Host || (coop.ClientJoined && !coop.ClientAwaitingWorldSync)))
                    return SessionTopology.LegacyP2P;
                return SessionTopology.Offline;
            }
        }

        public static ICoopModHandle RegisterMod(ModRegistrationSpec spec)
        {
            if (spec == null) throw new ArgumentNullException(nameof(spec));
            string guid = ModIdHasher.NormalizeGuid(spec.ModGuid);
            if (!ModIdHasher.IsValidModGuid(guid, allowReservedCoopPrefix: false))
                throw new ArgumentException("Invalid ModGuid: " + spec.ModGuid, nameof(spec));
            if (spec.SchemaVersion == 0)
                throw new ArgumentOutOfRangeException(nameof(spec.SchemaVersion), "SchemaVersion must be >= 1.");

            uint modId = ModIdHasher.ComputeModId(guid);
            if (modId == ModStateStore.SystemPeerDirectoryModId)
                throw new InvalidOperationException("ModGuid hashes to reserved system directory id.");

            lock (Sync)
            {
                if (HandlesByGuid.TryGetValue(guid, out ModHandle existing))
                {
                    if (existing.SchemaVersion != spec.SchemaVersion)
                        throw new InvalidOperationException("Mod '" + guid + "' already registered with schema v" + existing.SchemaVersion);
                    if (!IsInSession && !_sessionActiveFlag)
                    {
                        existing.Spec.DisplayName = ModIdHasher.SanitizeToken(spec.DisplayName, ModIdHasher.MaxDisplayNameChars);
                        existing.Spec.ModVersion = ModIdHasher.SanitizeToken(spec.ModVersion, ModIdHasher.MaxModVersionChars);
                        existing.Spec.Requirement = spec.Requirement;
                        existing.Spec.ConfigFingerprint = spec.ConfigFingerprint;
                        if (spec.PrefabFingerprint != 0u) existing.Spec.PrefabFingerprint = spec.PrefabFingerprint;
                        existing.Spec.Flags = spec.Flags;
                    }
                    return existing;
                }

                if (HandlesById.TryGetValue(modId, out ModHandle collision))
                    throw new InvalidOperationException("ModId CRC-32 collision between '" + guid + "' and '" + collision.ModGuid + "'.");

                if (HandlesByGuid.Count >= HelloExtMsg.MaxClientModApis)
                    throw new InvalidOperationException("Maximum registered mod count reached (" + HelloExtMsg.MaxClientModApis + ").");

                if ((IsInSession || _sessionActiveFlag) && spec.Requirement != ModRequirementPolicy.ClientOptional)
                    throw new InvalidOperationException("Late registration during an active session is allowed only for ClientOptional mods.");

                var cleanSpec = new ModRegistrationSpec
                {
                    ModGuid = guid,
                    DisplayName = ModIdHasher.SanitizeToken(spec.DisplayName, ModIdHasher.MaxDisplayNameChars),
                    ModVersion = ModIdHasher.SanitizeToken(spec.ModVersion, ModIdHasher.MaxModVersionChars),
                    SchemaVersion = spec.SchemaVersion,
                    Requirement = spec.Requirement,
                    ConfigFingerprint = spec.ConfigFingerprint,
                    PrefabFingerprint = spec.PrefabFingerprint,
                    Flags = spec.Flags,
                };

                var handle = new ModHandle(cleanSpec, modId);
                HandlesByGuid[guid] = handle;
                HandlesById[modId] = handle;
                OrderedHandles.Add(handle);
                return handle;
            }
        }

        public static bool TryGetModHandle(string modGuid, out ICoopModHandle handle)
        {
            handle = null;
            if (string.IsNullOrWhiteSpace(modGuid)) return false;
            lock (Sync)
            {
                if (HandlesByGuid.TryGetValue(modGuid.Trim(), out ModHandle found))
                {
                    handle = found;
                    return true;
                }
                return false;
            }
        }

        internal static bool TryGetHandleById(uint modId, out ModHandle handle)
        {
            lock (Sync)
                return HandlesById.TryGetValue(modId, out handle);
        }

        public static void RunGuarded(ICoopModHandle mod, Action body)
        {
            if (body == null) return;
            if (mod is ModHandle h)
            {
                h.Faults.ExecuteGuarded("RunGuarded", NowMs(), body);
                return;
            }
            try { body(); }
            catch (Exception e) { Plugin.Logger?.LogWarning("[ModApi] RunGuarded error: " + e.Message); }
        }

        internal static void UpdatePrefabFingerprint(uint modId, uint fingerprint)
        {
            if (fingerprint == 0u) return;
            lock (Sync)
            {
                if (HandlesById.TryGetValue(modId, out ModHandle h))
                    h.Spec.PrefabFingerprint = fingerprint;
            }
        }

        public static ModRegistrationRecord[] BuildHandshakeRecords()
        {
            lock (Sync)
            {
                if (OrderedHandles.Count == 0)
                    return Array.Empty<ModRegistrationRecord>();
                var arr = new ModRegistrationRecord[OrderedHandles.Count];
                for (int i = 0; i < OrderedHandles.Count; i++)
                {
                    ModHandle h = OrderedHandles[i];
                    arr[i] = new ModRegistrationRecord
                    {
                        ModGuid = h.ModGuid,
                        DisplayName = h.Spec.DisplayName,
                        ModVersion = h.Spec.ModVersion,
                        ModId = h.ModId,
                        SchemaVersion = h.SchemaVersion,
                        Requirement = h.Spec.Requirement,
                        ConfigFingerprint = h.Spec.ConfigFingerprint,
                        PrefabFingerprint = h.Spec.PrefabFingerprint,
                        Flags = h.Spec.Flags,
                    };
                }
                return arr;
            }
        }

        internal static bool TryResolveVesselId(ushort boatIndex, out Guid vesselId)
        {
            if (boatIndex == 0 || boatIndex == BoatLocator.NoBoat)
            {
                vesselId = Guid.Empty;
                return false;
            }
            lock (Sync)
            {
                if (VesselIdsByBoat.TryGetValue(boatIndex, out vesselId) && vesselId != Guid.Empty)
                    return true;
            }
            vesselId = new Guid(0x5341494Cu, boatIndex, 0, 0, 0, 0, 0, 0, 0, 0, 1);
            return false;
        }

        internal static ushort ResolveBoatIndex(Guid vesselId, ushort fallbackBoatIndex)
        {
            if (fallbackBoatIndex != 0 && fallbackBoatIndex != BoatLocator.NoBoat)
                return fallbackBoatIndex;
            if (vesselId != Guid.Empty)
            {
                lock (Sync)
                {
                    if (BoatByVesselId.TryGetValue(vesselId, out ushort idx))
                        return idx;
                }
            }
            return BoatLocator.NoBoat;
        }

        internal static bool TryResolvePlayerId(uint netId, out Guid playerId)
        {
            if (netId != 0u && netId == CurrentLocalNetId())
            {
                playerId = CurrentLocalPlayerId();
                return playerId != Guid.Empty;
            }
            lock (Sync)
            {
                return PeerPlayerIdByNetId.TryGetValue(netId, out playerId) && playerId != Guid.Empty;
            }
        }

        internal static bool TryResolvePeerName(uint netId, out string name)
        {
            if (netId == 0u)
            {
                name = "";
                return false;
            }
            lock (Sync)
            {
                return PeerNameByNetId.TryGetValue(netId, out name) && !string.IsNullOrEmpty(name);
            }
        }

        internal static double CurrentInterpClockMs()
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null && coop.Net != null && coop.Net.Clock != null)
                return coop.Net.Clock.ServerTick;
            return NowMs();
        }

        internal static void SendBubbleControlEnvelope(ModBubbleControlSubType subType, byte[] payload)
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null || coop.Dedicated == null || !coop.Dedicated.IsConnected)
                return;
            coop.Dedicated.Send(new BubbleControlEnvelopeMsg
            {
                SubType = (ushort)subType,
                Payload = payload ?? Array.Empty<byte>(),
            }, DeliveryMethod.ReliableOrdered);
        }

    }
}
