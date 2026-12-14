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
    internal static class ModApiRuntime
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

        // ---- Session & Dedicated Lifecycle Hooks ---------------------------

        internal static void OnDedicatedHandshakeAck(NegotiatedModApiEntry[] effectiveModApis, uint localNetId, Guid localPlayerId)
        {
            lock (Sync)
            {
                _sessionActiveFlag = true;
                NegotiatedServerEndpoints.Clear();
                AdvertisedServerEndpoints.Clear();
                HasServerEndpointsAdvertisement = false;
                ServerBerths.Clear();
                if (effectiveModApis != null)
                {
                    for (int i = 0; i < effectiveModApis.Length; i++)
                    {
                        NegotiatedModApiEntry e = effectiveModApis[i];
                        if (e != null && e.ModId != 0u)
                            NegotiatedServerEndpoints[e.ModId] = e;
                    }
                }
                if (localNetId != 0u && localPlayerId != Guid.Empty)
                    PeerPlayerIdByNetId[localNetId] = localPlayerId;
            }
        }

        internal static void OnDedicatedBubblePrewarm(VesselManifestDto[] vessels)
        {
            if (vessels == null) return;
            lock (Sync)
            {
                for (int i = 0; i < vessels.Length; i++)
                {
                    VesselManifestDto v = vessels[i];
                    if (v != null && v.BoatIndex != 0 && v.VesselId != Guid.Empty)
                    {
                        VesselIdsByBoat[v.BoatIndex] = v.VesselId;
                        BoatByVesselId[v.VesselId] = v.BoatIndex;
                    }
                }
            }
        }

        internal static void OnDedicatedBubbleAssign(BubbleAssignMsg assign, uint localNetId)
        {
            if (assign == null) return;
            ModHandle[] snapshot;
            var released = new List<ushort>();
            var acquired = new List<ushort>();

            lock (Sync)
            {
                snapshot = OrderedHandles.ToArray();
                var nextSim = new HashSet<ushort>();
                if (assign.LeaderNetId == localNetId && assign.SimulatedBoatIndices != null)
                {
                    for (int i = 0; i < assign.SimulatedBoatIndices.Length; i++)
                        nextSim.Add(assign.SimulatedBoatIndices[i]);
                }

                foreach (ushort prev in ActiveSimulatedBoats)
                {
                    if (!nextSim.Contains(prev))
                        released.Add(prev);
                }
                foreach (ushort next in nextSim)
                {
                    if (!ActiveSimulatedBoats.Contains(next))
                        acquired.Add(next);
                }

                ActiveSimulatedBoats.Clear();
                foreach (ushort s in nextSim) ActiveSimulatedBoats.Add(s);

                if (_sessionStartedEmitted)
                {
                    float nowRt = SafeRealtime();
                    for (int i = 0; i < released.Count; i++)
                    {
                        ushort b = released[i];
                        AcquiredNotifiedBoats.Remove(b);
                        PendingVesselAcquired.Remove(b);
                        PendingHandoverDeadline.Remove(b);
                        BufferedHandoverElapsed.Remove(b);
                        TryResolveVesselId(b, out Guid vid);
                        var relCtx = new VesselSimReleasedContext(b, vid, assign.Reason.ToString());
                        EnqueueCallbackForAll(snapshot, "VesselSimulationReleased", h => h.EmitVesselReleased(relCtx));
                    }
                    for (int i = 0; i < acquired.Count; i++)
                    {
                        ushort b = acquired[i];
                        if (BufferedHandoverElapsed.TryGetValue(b, out VesselSimAcquiredContext buffered))
                        {
                            BufferedHandoverElapsed.Remove(b);
                            PendingVesselAcquired[b] = buffered;
                            PendingHandoverDeadline.Remove(b);
                        }
                        else if (!AcquiredNotifiedBoats.Contains(b))
                        {
                            TryResolveVesselId(b, out Guid vid);
                            PendingVesselAcquired[b] = new VesselSimAcquiredContext(
                                b, vid, ModBaselineReason.VesselHandover, 0.0, 0.0);
                            PendingHandoverDeadline[b] = nowRt + 1.8f;
                        }
                    }
                }
            }
        }

        internal static void OnDedicatedVesselRegistered(ushort boatIndex, Guid vesselId)
        {
            if (boatIndex == 0 || boatIndex == BoatLocator.NoBoat || vesselId == Guid.Empty)
                return;
            lock (Sync)
            {
                if (VesselIdsByBoat.TryGetValue(boatIndex, out Guid prevId) && prevId != Guid.Empty && prevId != vesselId)
                    BoatByVesselId.Remove(prevId);
                if (BoatByVesselId.TryGetValue(vesselId, out ushort prevBoat) && prevBoat != 0 && prevBoat != boatIndex)
                    VesselIdsByBoat.Remove(prevBoat);
                VesselIdsByBoat[boatIndex] = vesselId;
                BoatByVesselId[vesselId] = boatIndex;
            }
        }

        internal static void OnDedicatedVesselRemoved(ushort boatIndex, Guid vesselId)
        {
            if (boatIndex == 0 && vesselId == Guid.Empty)
                return;
            lock (Sync)
            {
                if (boatIndex != 0 && VesselIdsByBoat.TryGetValue(boatIndex, out Guid mappedId))
                {
                    VesselIdsByBoat.Remove(boatIndex);
                    if (mappedId != Guid.Empty)
                        BoatByVesselId.Remove(mappedId);
                }
                if (vesselId != Guid.Empty && BoatByVesselId.TryGetValue(vesselId, out ushort mappedBoat))
                {
                    BoatByVesselId.Remove(vesselId);
                    if (mappedBoat != 0)
                        VesselIdsByBoat.Remove(mappedBoat);
                }
            }
        }

        internal static void SeedDedicatedBootstrapVessels(JoinBootstrapData bootstrap)
        {
            if (bootstrap == null || bootstrap.Vessels == null)
                return;
            lock (Sync)
            {
                for (int i = 0; i < bootstrap.Vessels.Count; i++)
                {
                    VesselRecord vr = bootstrap.Vessels[i];
                    if (vr != null && vr.BoatIndex != 0 && vr.VesselId != Guid.Empty)
                    {
                        VesselIdsByBoat[vr.BoatIndex] = vr.VesselId;
                        BoatByVesselId[vr.VesselId] = vr.BoatIndex;
                    }
                }
            }
        }

        internal static void OnDedicatedCatchUpComplete(string worldId, uint localNetId, Guid localPlayerId, JoinBootstrapData bootstrap)
        {
            SeedDedicatedBootstrapVessels(bootstrap);
            ModHandle[] snapshot;
            lock (Sync)
            {
                _sessionActiveFlag = true;
                if (localNetId != 0u && localPlayerId != Guid.Empty)
                    PeerPlayerIdByNetId[localNetId] = localPlayerId;

                snapshot = OrderedHandles.ToArray();
                if (!_sessionStartedEmitted)
                {
                    _sessionStartedEmitted = true;
                    QueuedCallback[] preStartCallbacks = QueuedCallbacks.Count > 0 ? QueuedCallbacks.ToArray() : Array.Empty<QueuedCallback>();
                    QueuedCallbacks.Clear();

                    CoopBehaviour coop = CoopBehaviour.Instance;
                    bool isLeader = coop != null && coop.Authority != null && coop.Authority.HasBubbleAssignment && coop.Authority.IsBubbleLeader;
                    bool isAuth = coop != null && coop.IsBubbleHosting;
                    var startCtx = new ModSessionStartedContext(CurrentTopology, localNetId, localPlayerId, isLeader, isAuth);
                    EnqueueCallbackForAll(snapshot, "SessionStarted", h => h.EmitSessionStarted(startCtx));

                    foreach (ushort b in ActiveSimulatedBoats)
                    {
                        bool hasNewerOverride = PendingVesselAcquired.TryGetValue(b, out VesselSimAcquiredContext existingCtx);
                        if (!hasNewerOverride)
                            hasNewerOverride = BufferedHandoverElapsed.TryGetValue(b, out existingCtx);
                        PendingVesselAcquired.Remove(b);
                        PendingHandoverDeadline.Remove(b);
                        BufferedHandoverElapsed.Remove(b);
                        AcquiredNotifiedBoats.Add(b);
                        TryResolveVesselId(b, out Guid vid);
                        VesselSimAcquiredContext acqCtx = hasNewerOverride
                            ? new VesselSimAcquiredContext(
                                b,
                                existingCtx.VesselId != Guid.Empty ? existingCtx.VesselId : vid,
                                existingCtx.Reason,
                                Math.Max(_pendingJoinElapsedHours, existingCtx.ElapsedGameHours),
                                Math.Max(_pendingJoinElapsedRealSec, existingCtx.ElapsedRealSeconds))
                            : new VesselSimAcquiredContext(b, vid, ModBaselineReason.WorldJoin, _pendingJoinElapsedHours, _pendingJoinElapsedRealSec);
                        EnqueueCallbackForAll(snapshot, "VesselSimulationAcquired", h => h.EmitVesselAcquired(acqCtx));
                    }
                    _pendingJoinElapsedHours = 0.0;
                    _pendingJoinElapsedRealSec = 0.0;

                    for (int i = 0; i < preStartCallbacks.Length; i++)
                        QueuedCallbacks.Enqueue(preStartCallbacks[i]);
                }
            }
        }

        internal static void OnP2PHostStarted()
        {
            lock (Sync)
            {
                _sessionActiveFlag = true;
                _p2pHostDb = new WorldDatabase();
                _p2pHostStore = new ModStateStore(_p2pHostDb);
                P2PRemotePeers.Clear();
                Guid hostPid = CurrentLocalPlayerId();
                if (hostPid != Guid.Empty)
                    _p2pHostDb.Players[hostPid] = new PlayerRecord { PlayerId = hostPid, CurrentNetId = 1u };
                if (!_sessionStartedEmitted)
                {
                    _p2pClientAwaitingInitialBaseline = false;
                    _sessionStartedEmitted = true;
                    ModHandle[] snapshot = OrderedHandles.ToArray();
                    uint netId = CurrentLocalNetId();
                    Guid pid = CurrentLocalPlayerId();
                    var startCtx = new ModSessionStartedContext(SessionTopology.LegacyP2P, netId, pid, isBubbleLeader: true, isWorldAuthority: true);
                    EnqueueCallbackForAll(snapshot, "SessionStarted", h => h.EmitSessionStarted(startCtx));
                }
            }
        }

        internal static void OnP2PClientJoined()
        {
            lock (Sync)
            {
                _sessionActiveFlag = true;
                if (!_sessionStartedEmitted)
                {
                    _p2pClientAwaitingInitialBaseline = true;
                    _p2pClientJoinBaselineDeadline = SafeRealtime() + 0.5f;
                }
            }
        }

        private static void EmitP2PClientSessionStartedLocked()
        {
            if (_sessionStartedEmitted) return;
            _p2pClientAwaitingInitialBaseline = false;
            _sessionStartedEmitted = true;
            ModHandle[] snapshot = OrderedHandles.ToArray();
            QueuedCallback[] preStartCallbacks = QueuedCallbacks.Count > 0 ? QueuedCallbacks.ToArray() : Array.Empty<QueuedCallback>();
            QueuedCallbacks.Clear();
            uint netId = CurrentLocalNetId();
            Guid pid = CurrentLocalPlayerId();
            var startCtx = new ModSessionStartedContext(SessionTopology.LegacyP2P, netId, pid, isBubbleLeader: false, isWorldAuthority: false);
            EnqueueCallbackForAll(snapshot, "SessionStarted", h => h.EmitSessionStarted(startCtx));
            for (int i = 0; i < preStartCallbacks.Length; i++)
                QueuedCallbacks.Enqueue(preStartCallbacks[i]);
        }

        internal static void OnP2PPeerValidated(uint netId, Guid playerId, ModRegistrationRecord[] mods)
        {
            if (netId == 0u) return;
            lock (Sync)
            {
                P2PRemotePeers[netId] = new P2PRemotePeerInfo
                {
                    NetId = netId,
                    PlayerId = playerId,
                    Mods = mods ?? Array.Empty<ModRegistrationRecord>(),
                };
                if (playerId != Guid.Empty)
                {
                    PeerPlayerIdByNetId[netId] = playerId;
                    if (_p2pHostDb != null)
                        _p2pHostDb.Players[playerId] = new PlayerRecord { PlayerId = playerId, CurrentNetId = netId };
                }

                var map = new Dictionary<uint, ushort>();
                if (mods != null)
                {
                    for (int i = 0; i < mods.Length; i++)
                    {
                        ModRegistrationRecord r = mods[i];
                        if (r != null && r.ModId != 0u)
                            map[r.ModId] = r.SchemaVersion == 0 ? (ushort)1 : r.SchemaVersion;
                    }
                }
                PeerModSchemasByNetId[netId] = map;
            }
        }

        internal static void OnP2PClientReady(uint netId, NetPeer peer)
        {
            if (netId == 0u || peer == null) return;
            ModStateStore store;
            ModRegistrationRecord[] clientMods = Array.Empty<ModRegistrationRecord>();
            Guid playerId = Guid.Empty;
            var dirEntries = new List<ModStateDeltaEntry>();
            ActiveBubble p2pBubble = null;

            lock (Sync)
            {
                store = _p2pHostStore;
                if (P2PRemotePeers.TryGetValue(netId, out P2PRemotePeerInfo p))
                {
                    clientMods = p.Mods;
                    playerId = p.PlayerId;
                }
                EnsureP2PHostVesselsLocked();
                p2pBubble = new ActiveBubble();
                p2pBubble.MemberNetIds.Add(1u);
                p2pBubble.MemberNetIds.Add(netId);
                foreach (P2PRemotePeerInfo rp in P2PRemotePeers.Values)
                {
                    if (rp.NetId != netId)
                    {
                        p2pBubble.MemberNetIds.Add(rp.NetId);
                        dirEntries.Add(BuildLocalPeerDirectoryEntry(rp.NetId, rp.PlayerId, rp.Mods, deleted: false));
                    }
                }
                if (_p2pHostDb != null)
                {
                    foreach (VesselRecord vr in _p2pHostDb.Vessels.Values)
                        p2pBubble.SimulatedBoatIndices.Add(vr.BoatIndex);
                }
                dirEntries.Add(BuildLocalPeerDirectoryEntry(1u, CurrentLocalPlayerId(), BuildHandshakeRecords(), deleted: false));
            }

            if (store != null)
            {
                List<ModStateBaselineMsg> baselines = store.BuildWorldJoinBaselines(playerId, clientMods, p2pBubble, dirEntries);
                for (int i = 0; i < baselines.Count; i++)
                    peer.Send(baselines[i], DeliveryMethod.ReliableOrdered);
            }

            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null && coop.Net != null && coop.Net.Role == Role.Host)
            {
                var delta = new ModStateDeltaMsg
                {
                    ModId = ModStateStore.SystemPeerDirectoryModId,
                    SourceNetId = 1u,
                    Entries = new[] { BuildLocalPeerDirectoryEntry(netId, playerId, clientMods, deleted: false) },
                };
                coop.Net.Broadcast(delta, DeliveryMethod.ReliableOrdered);
            }
        }

        internal static void OnP2PPeerLeft(uint netId)
        {
            if (netId == 0u) return;
            bool isHost = false;
            Guid pid = Guid.Empty;
            lock (Sync)
            {
                if (P2PRemotePeers.TryGetValue(netId, out P2PRemotePeerInfo info))
                    pid = info.PlayerId;
                P2PRemotePeers.Remove(netId);
                PeerModSchemasByNetId.Remove(netId);
                PeerPlayerIdByNetId.Remove(netId);
                PeerNameByNetId.Remove(netId);
                if (pid != Guid.Empty && _p2pHostDb != null)
                    _p2pHostDb.Players.Remove(pid);

                CoopBehaviour coop = CoopBehaviour.Instance;
                isHost = coop != null && coop.Net != null && coop.Net.Role == Role.Host && coop.Net.State == LinkState.Connected;
            }
            if (isHost)
            {
                var delDelta = new ModStateDeltaMsg
                {
                    ModId = ModStateStore.SystemPeerDirectoryModId,
                    SourceNetId = 1u,
                    Entries = new[] { BuildLocalPeerDirectoryEntry(netId, pid, Array.Empty<ModRegistrationRecord>(), deleted: true) },
                };
                CoopBehaviour coopNow = CoopBehaviour.Instance;
                if (coopNow != null && coopNow.Net != null)
                    coopNow.Net.Broadcast(delDelta, DeliveryMethod.ReliableOrdered);
            }
        }

        internal static void OnBeforeHandoverFreeze(ushort[] boatIndices)
        {
            if (boatIndices == null || boatIndices.Length == 0) return;
            lock (Sync)
            {
                for (int i = 0; i < boatIndices.Length; i++)
                {
                    ushort b = boatIndices[i];
                    PendingVesselAcquired.Remove(b);
                    PendingHandoverDeadline.Remove(b);
                    AcquiredNotifiedBoats.Remove(b);
                }
            }
        }

        internal static void OnSessionTeardown(string reason)
        {
            ModHandle[] snapshot;
            bool wasStarted;
            var abortedStreams = new List<MemoryStream>();

            lock (Sync)
            {
                snapshot = OrderedHandles.ToArray();
                wasStarted = _sessionStartedEmitted;
                _sessionActiveFlag = false;
                _sessionStartedEmitted = false;
                _p2pClientAwaitingInitialBaseline = false;

                VesselIdsByBoat.Clear();
                BoatByVesselId.Clear();
                PeerModSchemasByNetId.Clear();
                NegotiatedServerEndpoints.Clear();
                AdvertisedServerEndpoints.Clear();
                HasServerEndpointsAdvertisement = false;
                ServerBerths.Clear();
                PeerPlayerIdByNetId.Clear();
                PeerNameByNetId.Clear();
                PendingTransactions.Clear();
                PendingBaselines.Clear();
                ActiveSimulatedBoats.Clear();
                PendingVesselAcquired.Clear();
                PendingHandoverDeadline.Clear();
                BufferedHandoverElapsed.Clear();
                AcquiredNotifiedBoats.Clear();
                P2PRemotePeers.Clear();
                QueuedCallbacks.Clear();
                _pendingJoinElapsedHours = 0.0;
                _pendingJoinElapsedRealSec = 0.0;
                _p2pHostDb = null;
                _p2pHostStore = null;

                foreach (InboundStreamBuffer b in InboundStreams.Values)
                {
                    if (b.Buffer != null) abortedStreams.Add(b.Buffer);
                }
                InboundStreams.Clear();
                OutboundStreams.Clear();

                for (int i = 0; i < snapshot.Length; i++)
                {
                    ModHandle h = snapshot[i];
                    h.StateCache.Clear();
                    h.BubbleService.ClearSession();
                    h.Faults.ResetForNewSession();
                    h.SoloRevisionSeq = 0u;
                    h.InputCaptureFlags = ModInputCaptureFlags.None;
                    h.ConsumedEscapeFrame = -1;
                }
            }

            for (int i = 0; i < abortedStreams.Count; i++)
                try { abortedStreams[i].Dispose(); } catch { }

            CoopModApiBridgeEntry.ClearBridgeLeases();

            if (wasStarted)
            {
                var endedCtx = new ModSessionEndedContext(reason);
                for (int i = 0; i < snapshot.Length; i++)
                    snapshot[i].EmitSessionEnded(endedCtx);
            }
        }

        // ---- Frame Tick / Dispatch -----------------------------------------

        public static void Tick(float dt)
        {
            ModHandle[] snapshot;
            QueuedCallback[] callbacks;
            PendingVesselAcquiredSnapshot(out VesselSimAcquiredContext[] flushAcquired);
            float nowRt = SafeRealtime();

            CoopBehaviour coop = CoopBehaviour.Instance;
            bool deferDedicatedBootstrapCallbacks = coop != null && coop.Dedicated != null && coop.Dedicated.IsActive && !_sessionStartedEmitted;

            lock (Sync)
            {
                if (_p2pClientAwaitingInitialBaseline && !_sessionStartedEmitted && nowRt >= _p2pClientJoinBaselineDeadline)
                    EmitP2PClientSessionStartedLocked();

                bool deferBootstrapCallbacks = deferDedicatedBootstrapCallbacks || (_p2pClientAwaitingInitialBaseline && !_sessionStartedEmitted);
                snapshot = OrderedHandles.ToArray();
                if (deferBootstrapCallbacks)
                {
                    callbacks = Array.Empty<QueuedCallback>();
                }
                else
                {
                    callbacks = QueuedCallbacks.Count > 0 ? QueuedCallbacks.ToArray() : Array.Empty<QueuedCallback>();
                    QueuedCallbacks.Clear();
                }

                if (PendingTransactions.Count > 0)
                {
                    var expired = new List<Guid>();
                    foreach (KeyValuePair<Guid, PendingTxEntry> kv in PendingTransactions)
                    {
                        if (nowRt - kv.Value.CreatedRealtime > 30f)
                            expired.Add(kv.Key);
                    }
                    for (int i = 0; i < expired.Count; i++)
                        PendingTransactions.Remove(expired[i]);
                }

                if (InboundStreams.Count > 0)
                {
                    var timedOut = new List<ulong>();
                    foreach (KeyValuePair<ulong, InboundStreamBuffer> kv in InboundStreams)
                    {
                        if (nowRt - kv.Value.LastActivityRealtime > 30f)
                            timedOut.Add(kv.Key);
                    }
                    for (int i = 0; i < timedOut.Count; i++)
                    {
                        if (InboundStreams.TryGetValue(timedOut[i], out InboundStreamBuffer b))
                            b.Buffer?.Dispose();
                        InboundStreams.Remove(timedOut[i]);
                    }
                }
            }

            for (int i = 0; i < callbacks.Length; i++)
            {
                QueuedCallback q = callbacks[i];
                if (q.TargetMod != null)
                    q.TargetMod.Faults.ExecuteGuarded(q.Site, NowMs(), q.Invoke);
                else
                    q.Invoke?.Invoke();
            }

            for (int i = 0; i < flushAcquired.Length; i++)
            {
                VesselSimAcquiredContext ctx = flushAcquired[i];
                for (int m = 0; m < snapshot.Length; m++)
                    snapshot[m].EmitVesselAcquired(ctx);
            }

            for (int i = 0; i < snapshot.Length; i++)
            {
                ModHandle h = snapshot[i];
                h.BubbleService.TickRenewals();
                h.EmitNetworkTick(dt);
            }
        }

        public static void LateTick(float dt)
        {
            ModHandle[] snapshot;
            lock (Sync) snapshot = OrderedHandles.ToArray();
            for (int i = 0; i < snapshot.Length; i++)
                snapshot[i].EmitNetworkLateTick(dt);
        }

        private static void PendingVesselAcquiredSnapshot(out VesselSimAcquiredContext[] result)
        {
            float nowRt = SafeRealtime();
            lock (Sync)
            {
                bool sessionReadyForFlush = CoopBehaviour.Instance != null
                    ? (IsInSession && _sessionStartedEmitted)
                    : (_sessionActiveFlag && _sessionStartedEmitted);
                if (PendingVesselAcquired.Count == 0 || !sessionReadyForFlush)
                {
                    result = Array.Empty<VesselSimAcquiredContext>();
                    return;
                }
                var ready = new List<VesselSimAcquiredContext>(PendingVesselAcquired.Count);
                var removeKeys = new List<ushort>(PendingVesselAcquired.Count);
                foreach (KeyValuePair<ushort, VesselSimAcquiredContext> kv in PendingVesselAcquired)
                {
                    if (PendingHandoverDeadline.TryGetValue(kv.Key, out float deadline) && nowRt < deadline)
                        continue;
                    ready.Add(kv.Value);
                    removeKeys.Add(kv.Key);
                }
                for (int i = 0; i < removeKeys.Count; i++)
                {
                    ushort b = removeKeys[i];
                    PendingVesselAcquired.Remove(b);
                    PendingHandoverDeadline.Remove(b);
                    AcquiredNotifiedBoats.Add(b);
                }
                result = ready.Count > 0 ? ready.ToArray() : Array.Empty<VesselSimAcquiredContext>();
            }
        }

        // ---- Inbound Wire Message Dispatch ---------------------------------

        internal static bool HandleWireMessage(MsgType type, INetMessage raw, NetPeer fromPeer)
        {
            switch (type)
            {
                case MsgType.ModPacketReliable:
                    OnReliablePacket(raw as ModPacketReliableMsg, fromPeer);
                    return true;
                case MsgType.ModPacketUnreliable:
                    OnUnreliablePacket(raw as ModPacketUnreliableMsg, fromPeer);
                    return true;
                case MsgType.ModStateWrite:
                    OnP2PModStateWrite(raw as ModStateWriteMsg, fromPeer);
                    return true;
                case MsgType.ModStateDelta:
                    OnModStateDelta(raw as ModStateDeltaMsg);
                    return true;
                case MsgType.ModStateBaseline:
                    OnModStateBaseline(raw as ModStateBaselineMsg);
                    return true;
                case MsgType.ModStreamChunk:
                    OnStreamChunk(raw as ModStreamChunkMsg, fromPeer);
                    return true;
                default:
                    return false;
            }
        }

        internal static bool OnOperationReceipt(OperationReceiptMsg receipt)
        {
            if (receipt == null || receipt.ClientRequestGuid == Guid.Empty)
                return false;

            PendingTxEntry pending;
            lock (Sync)
            {
                if (!PendingTransactions.TryGetValue(receipt.ClientRequestGuid, out pending))
                    return false;
                PendingTransactions.Remove(receipt.ClientRequestGuid);
            }

            if (pending.Callback == null)
                return true;

            var status = Enum.IsDefined(typeof(OperationReceiptStatus), receipt.Status)
                ? (OperationReceiptStatus)receipt.Status
                : OperationReceiptStatus.Rejected;
            uint[] revs = Array.Empty<uint>();
            string err = "";
            if (status == OperationReceiptStatus.Applied ||
                status == OperationReceiptStatus.DuplicateCached ||
                status == OperationReceiptStatus.Conflict)
            {
                revs = ModStateStore.DecodeTransactionResultPayload(receipt.ResultPayload);
                if (status == OperationReceiptStatus.Conflict)
                    err = "CAS revision conflict.";
            }
            else if (receipt.ResultPayload != null && receipt.ResultPayload.Length > 0)
            {
                err = Encoding.UTF8.GetString(receipt.ResultPayload);
            }

            var res = new ModTransactionResult(receipt.ClientRequestGuid, receipt.OperationId, status, revs, err);
            lock (Sync)
            {
                QueuedCallbacks.Enqueue(new QueuedCallback
                {
                    TargetMod = pending.Mod,
                    Site = "TransactionReceipt",
                    Invoke = () => pending.Callback(res),
                });
            }
            return true;
        }

        private static void OnReliablePacket(ModPacketReliableMsg msg, NetPeer fromPeer)
        {
            if (msg == null || msg.ModId == 0u) return;

            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null && coop.Net != null && coop.Net.Role == Role.Host && (coop.Dedicated == null || !coop.Dedicated.IsActive))
            {
                uint senderNet = fromPeer != null ? coop.Net.PlayerNetIdForPeer(fromPeer) : 1u;
                if (senderNet != 0u && senderNet != 1u)
                {
                    uint explicitTarget = msg.PeerNetId;
                    msg.PeerNetId = senderNet;
                    RelayP2PReliableFromPeer(msg, senderNet, explicitTarget);
                    return;
                }
            }

            if (!TryGetHandleById(msg.ModId, out ModHandle handle)) return;
            Action<ModPacketContext, ModPayloadReader> handler;
            lock (Sync)
            {
                if (!handle.ReliableHandlers.TryGetValue(msg.MessageId, out handler))
                    return;
            }

            IAuthorityContext auth = GetAuthority();
            var ctx = new ModPacketContext(
                msg.PeerNetId,
                msg.ModId,
                msg.MessageId,
                reliable: true,
                auth != null && auth.HasBubbleAssignment ? auth.ActiveBubbleId : 0u,
                msg.BubbleEpoch);
            byte[] copy = (byte[])(msg.Payload ?? Array.Empty<byte>()).Clone();
            lock (Sync)
            {
                QueuedCallbacks.Enqueue(new QueuedCallback
                {
                    TargetMod = handle,
                    Site = "ReliablePacket#" + msg.MessageId,
                    Invoke = () => handler(ctx, new ModPayloadReader(copy)),
                });
            }
        }

        private static void OnUnreliablePacket(ModPacketUnreliableMsg msg, NetPeer fromPeer)
        {
            if (msg == null || msg.ModId == 0u) return;

            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null && coop.Net != null && coop.Net.Role == Role.Host && (coop.Dedicated == null || !coop.Dedicated.IsActive))
            {
                uint senderNet = fromPeer != null ? coop.Net.PlayerNetIdForPeer(fromPeer) : 1u;
                if (senderNet != 0u && senderNet != 1u)
                {
                    uint explicitTarget = msg.PeerNetId;
                    msg.PeerNetId = senderNet;
                    RelayP2PUnreliableFromPeer(msg, senderNet, explicitTarget);
                    return;
                }
            }

            if (!TryGetHandleById(msg.ModId, out ModHandle handle)) return;
            Action<ModPacketContext, ModPayloadReader> handler;
            lock (Sync)
            {
                if (!handle.UnreliableHandlers.TryGetValue(msg.MessageId, out handler))
                    return;
            }

            IAuthorityContext auth = GetAuthority();
            var ctx = new ModPacketContext(
                msg.PeerNetId,
                msg.ModId,
                msg.MessageId,
                reliable: false,
                auth != null && auth.HasBubbleAssignment ? auth.ActiveBubbleId : 0u,
                auth != null && auth.HasBubbleAssignment ? auth.ActiveBubbleEpoch : 0u);
            byte[] copy = (byte[])(msg.Payload ?? Array.Empty<byte>()).Clone();
            lock (Sync)
            {
                QueuedCallbacks.Enqueue(new QueuedCallback
                {
                    TargetMod = handle,
                    Site = "UnreliablePacket#" + msg.MessageId,
                    Invoke = () => handler(ctx, new ModPayloadReader(copy)),
                });
            }
        }

        private static void OnP2PModStateWrite(ModStateWriteMsg msg, NetPeer fromPeer)
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null || coop.Net == null || coop.Net.Role != Role.Host || (coop.Dedicated != null && coop.Dedicated.IsActive))
                return;

            uint senderNet = coop.Net.PlayerNetIdForPeer(fromPeer);
            if (senderNet == 0u) return;

            ModStateStore store;
            Guid playerId;
            ModRegistrationRecord[] senderMods;
            lock (Sync)
            {
                store = _p2pHostStore;
                if (store == null || !P2PRemotePeers.TryGetValue(senderNet, out P2PRemotePeerInfo info))
                    return;
                playerId = info.PlayerId;
                senderMods = info.Mods;
                EnsureP2PHostVesselsLocked();
            }

            bool ok = store.ApplyClientWrite(
                playerId,
                senderNet,
                null,
                senderIsBubbleLeader: false,
                senderBubbleEpoch: 0u,
                null,
                senderMods,
                msg,
                NowMs(),
                out OperationReceiptMsg receipt,
                out List<ModStateDeltaEntry> deltas);

            if (receipt != null && fromPeer != null)
                fromPeer.Send(receipt, DeliveryMethod.ReliableOrdered);

            if (ok && deltas != null && deltas.Count > 0)
                BroadcastP2PHostDeltas(senderNet, deltas);
        }

        private static void OnModStateDelta(ModStateDeltaMsg msg)
        {
            if (msg == null || msg.Entries == null || msg.Entries.Length == 0) return;

            lock (Sync)
            {
                for (int i = 0; i < msg.Entries.Length; i++)
                {
                    ModStateDeltaEntry e = msg.Entries[i];
                    if (e == null) continue;
                    e.ModId = msg.ModId;
                    ApplyDeltaEntryLocked(e, isBaseline: false);
                }
            }
        }

        private static void OnModStateBaseline(ModStateBaselineMsg msg)
        {
            if (msg == null || msg.BatchCount == 0u || msg.BatchIndex >= msg.BatchCount) return;

            lock (Sync)
            {
                if (!PendingBaselines.TryGetValue(msg.BaselineId, out BaselineAssembly asm))
                {
                    asm = new BaselineAssembly
                    {
                        BaselineId = msg.BaselineId,
                        Reason = msg.Reason,
                        BatchCount = msg.BatchCount,
                        ElapsedGameHours = msg.ElapsedGameHours,
                        ElapsedRealSeconds = msg.ElapsedRealSeconds,
                    };
                    PendingBaselines[msg.BaselineId] = asm;
                }

                if (asm.SeenBatches.Add(msg.BatchIndex))
                {
                    asm.ReceivedBatches++;
                    if (msg.Entries != null)
                        asm.Entries.AddRange(msg.Entries);
                }

                if (asm.ReceivedBatches < (int)asm.BatchCount)
                    return;

                PendingBaselines.Remove(msg.BaselineId);

                if (asm.Reason == ModBaselineReason.WorldJoin)
                {
                    for (int i = 0; i < OrderedHandles.Count; i++)
                        OrderedHandles[i].StateCache.Clear();
                    _pendingJoinElapsedHours = asm.ElapsedGameHours;
                    _pendingJoinElapsedRealSec = asm.ElapsedRealSeconds;
                }

                var affectedBoats = new HashSet<ushort>();
                for (int i = 0; i < asm.Entries.Count; i++)
                {
                    ModStateDeltaEntry e = asm.Entries[i];
                    if (e == null) continue;
                    if (e.Scope == ModStateScope.Vessel && e.EntityUInt > 0 && e.EntityUInt <= ushort.MaxValue)
                        affectedBoats.Add((ushort)e.EntityUInt);
                    ApplyDeltaEntryLocked(e, isBaseline: true);
                }

                if (asm.Reason == ModBaselineReason.WorldJoin && _p2pClientAwaitingInitialBaseline && !_sessionStartedEmitted)
                    EmitP2PClientSessionStartedLocked();

                ModHandle[] snapshot = OrderedHandles.ToArray();
                if (asm.Reason == ModBaselineReason.BubblePrewarm)
                {
                    foreach (ushort boatIdx in affectedBoats)
                    {
                        TryResolveVesselId(boatIdx, out Guid vid);
                        var preCtx = new VesselPrewarmContext(boatIdx, vid);
                        EnqueueCallbackForAll(snapshot, "VesselPrewarmed", h => h.EmitVesselPrewarmed(preCtx));
                    }
                }
                else if (asm.Reason == ModBaselineReason.VesselHandover || asm.Reason == ModBaselineReason.Failover)
                {
                    if (affectedBoats.Count == 0)
                    {
                        foreach (ushort awaitingBoat in PendingHandoverDeadline.Keys)
                            affectedBoats.Add(awaitingBoat);
                        if (affectedBoats.Count == 0)
                        {
                            foreach (ushort simBoat in ActiveSimulatedBoats)
                            {
                                if (!AcquiredNotifiedBoats.Contains(simBoat))
                                    affectedBoats.Add(simBoat);
                            }
                        }
                    }
                    foreach (ushort boatIdx in affectedBoats)
                    {
                        TryResolveVesselId(boatIdx, out Guid vid);
                        var ctx = new VesselSimAcquiredContext(
                            boatIdx, vid, asm.Reason, asm.ElapsedGameHours, asm.ElapsedRealSeconds);
                        if (ActiveSimulatedBoats.Contains(boatIdx))
                        {
                            if (!AcquiredNotifiedBoats.Contains(boatIdx))
                            {
                                PendingVesselAcquired[boatIdx] = ctx;
                                PendingHandoverDeadline.Remove(boatIdx);
                            }
                        }
                        else
                        {
                            BufferedHandoverElapsed[boatIdx] = ctx;
                        }
                    }
                }
            }
        }

        private static void OnStreamChunk(ModStreamChunkMsg chunk, NetPeer fromPeer)
        {
            if (chunk == null || chunk.ModId == 0u) return;

            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null && coop.Net != null && coop.Net.Role == Role.Host && (coop.Dedicated == null || !coop.Dedicated.IsActive))
            {
                uint senderNet = fromPeer != null ? coop.Net.PlayerNetIdForPeer(fromPeer) : 1u;
                if (senderNet != 0u && senderNet != 1u)
                {
                    RelayP2PStreamChunk(chunk, senderNet);
                    return;
                }
            }

            if (chunk.Stage == ModStreamStage.CreditAck)
                return;

            ulong key = ((ulong)chunk.PeerNetId << 32) | chunk.StreamId;

            if (chunk.Stage == ModStreamStage.Abort)
            {
                lock (Sync)
                {
                    if (InboundStreams.TryGetValue(key, out InboundStreamBuffer ab))
                    {
                        ab.Buffer?.Dispose();
                        InboundStreams.Remove(key);
                    }
                    if (OutboundStreams.TryGetValue(chunk.StreamId, out OutboundStreamRecord ob))
                        ob.Aborted = true;
                }
                return;
            }

            if (chunk.Stage == ModStreamStage.Begin)
            {
                if (!ModStreamInspector.ValidateBeginPayload(chunk.MediaKind, chunk.Data, chunk.TotalBytes, chunk.HeaderSha256, out _))
                    return;

                var ms = new MemoryStream((int)Math.Min(chunk.TotalBytes, ModStreamInspector.MaxStreamTotalBytes));
                if (chunk.Data != null && chunk.Data.Length > 0)
                    ms.Write(chunk.Data, 0, chunk.Data.Length);

                lock (Sync)
                {
                    if (InboundStreams.ContainsKey(key))
                    {
                        ms.Dispose();
                        return;
                    }
                    InboundStreams[key] = new InboundStreamBuffer
                    {
                        ModId = chunk.ModId,
                        StreamId = chunk.StreamId,
                        SenderNetId = chunk.PeerNetId,
                        MediaKind = chunk.MediaKind,
                        TotalBytes = chunk.TotalBytes,
                        ExpectedNextChunk = 1,
                        ExpectedSha256 = (byte[])(chunk.HeaderSha256 ?? Array.Empty<byte>()).Clone(),
                        Buffer = ms,
                        LastActivityRealtime = SafeRealtime(),
                    };
                }
                return;
            }

            InboundStreamBuffer existing;
            lock (Sync)
            {
                if (!InboundStreams.TryGetValue(key, out existing))
                    return;
            }

            if (chunk.Stage == ModStreamStage.Data)
            {
                lock (Sync)
                {
                    if (chunk.ModId != existing.ModId || chunk.ChunkIndex != existing.ExpectedNextChunk ||
                        chunk.Data == null || chunk.Data.Length == 0 ||
                        existing.Buffer.Length + chunk.Data.Length > existing.TotalBytes)
                    {
                        existing.Buffer?.Dispose();
                        InboundStreams.Remove(key);
                        return;
                    }
                    existing.Buffer.Write(chunk.Data, 0, chunk.Data.Length);
                    existing.ExpectedNextChunk++;
                    existing.LastActivityRealtime = SafeRealtime();
                }
                return;
            }

            if (chunk.Stage == ModStreamStage.End)
            {
                byte[] fullData = null;
                ModHandle targetHandle = null;
                Action<ModStreamReceivedContext> handler = null;
                uint senderNetId = existing.SenderNetId;
                uint streamId = existing.StreamId;
                ModMediaKind kind = existing.MediaKind;

                lock (Sync)
                {
                    InboundStreams.Remove(key);
                    if (chunk.ModId == existing.ModId && existing.Buffer != null && existing.Buffer.Length == existing.TotalBytes)
                    {
                        fullData = existing.Buffer.ToArray();
                    }
                    existing.Buffer?.Dispose();

                    if (fullData != null && HandlesById.TryGetValue(chunk.ModId, out targetHandle))
                        targetHandle.StreamHandlers.TryGetValue(kind, out handler);
                }

                if (fullData == null || handler == null)
                    return;

                if (!ModStreamInspector.ValidatePrefixAndContent(kind, fullData, isComplete: true, out _))
                    return;

                using (var sha = SHA256.Create())
                {
                    byte[] actual = sha.ComputeHash(fullData);
                    if (!ConstantTimeEqual(actual, existing.ExpectedSha256))
                        return;
                }

                var ctx = new ModStreamReceivedContext(senderNetId, streamId, kind, fullData);
                lock (Sync)
                {
                    QueuedCallbacks.Enqueue(new QueuedCallback
                    {
                        TargetMod = targetHandle,
                        Site = "Stream#" + kind,
                        Invoke = () => handler(ctx),
                    });
                }
            }
        }

        // ---- Internal State Cache Helpers (locked by Sync) -----------------

        private static ModStateChangeEvent? ApplyDeltaEntryLocked(ModStateDeltaEntry e, bool isBaseline, bool enqueueCallback = true)
        {
            if (e.ModId == ModStateStore.SystemPeerDirectoryModId)
            {
                ApplySystemPeerDirectoryEntryLocked(e);
                return null;
            }
            if (e.ModId == WorldServerHost.SystemServerEndpointsModId && e.KeyId == WorldServerHost.SystemBerthKeyId)
            {
                if (e.EntityUInt == 0) ServerBerths.Clear();
                if ((e.DeltaFlags & ModStateDeltaFlags.Deleted) == 0 && e.Value != null)
                {
                    try { ServerBerths.Add(VesselSpawnService.PierBerthSpec.DecodeDock(e.Value)); }
                    catch (IOException) { }
                    catch (FormatException) { }
                }
                return null;
            }
            if (e.ModId == WorldServerHost.SystemServerEndpointsModId && e.KeyId == WorldServerHost.SystemServerEndpointsKeyId)
            {
                ApplySystemServerEndpointsEntryLocked(e);
                return null;
            }

            if (!HandlesById.TryGetValue(e.ModId, out ModHandle handle))
                return null;

            ushort boatIdx = 0;
            if (e.Scope == ModStateScope.Vessel)
            {
                boatIdx = ResolveBoatIndex(e.EntityGuid, (ushort)Math.Min(ushort.MaxValue, e.EntityUInt));
                if (e.EntityGuid != Guid.Empty && boatIdx != BoatLocator.NoBoat && boatIdx != 0)
                {
                    VesselIdsByBoat[boatIdx] = e.EntityGuid;
                    BoatByVesselId[e.EntityGuid] = boatIdx;
                }
            }

            bool deleted = (e.DeltaFlags & ModStateDeltaFlags.Deleted) != 0;
            bool fromPlugin = (e.DeltaFlags & ModStateDeltaFlags.FromServerPlugin) != 0;
            var cacheKey = new ModStateCacheKey
            {
                Scope = e.Scope,
                KeyId = e.KeyId,
                BoatIndex = boatIdx,
                VesselId = e.Scope == ModStateScope.Vessel ? e.EntityGuid : Guid.Empty,
                ItemId = e.Scope == ModStateScope.Item ? e.EntityUInt : 0u,
                PlayerId = e.Scope == ModStateScope.Player ? e.EntityGuid : Guid.Empty,
                SceneKey = e.Scope == ModStateScope.Scene ? ModIdHasher.SanitizeSceneKey(e.EntitySceneKey) : "",
            };

            if (handle.StateCache.TryGetValue(cacheKey, out CachedStateValue existing) && e.Revision <= existing.Revision)
                return null;

            byte[] valCopy = deleted ? Array.Empty<byte>() : (byte[])(e.Value ?? Array.Empty<byte>()).Clone();
            handle.StateCache[cacheKey] = new CachedStateValue
            {
                Scope = e.Scope,
                Visibility = e.Visibility,
                WritePolicy = e.WritePolicy,
                Deleted = deleted,
                FromServerPlugin = fromPlugin,
                BoatIndex = boatIdx,
                VesselId = e.Scope == ModStateScope.Vessel ? e.EntityGuid : Guid.Empty,
                ItemId = cacheKey.ItemId,
                PlayerId = cacheKey.PlayerId,
                SceneKey = cacheKey.SceneKey,
                KeyId = e.KeyId,
                Revision = e.Revision,
                Value = valCopy,
            };

            var changeEv = new ModStateChangeEvent(
                e.Scope,
                e.KeyId,
                boatIdx,
                e.Scope == ModStateScope.Vessel ? e.EntityGuid : Guid.Empty,
                cacheKey.ItemId,
                cacheKey.PlayerId,
                cacheKey.SceneKey,
                e.Revision,
                deleted,
                fromPlugin,
                isBaseline,
                (byte[])valCopy.Clone());
            if (enqueueCallback)
            {
                QueuedCallbacks.Enqueue(new QueuedCallback
                {
                    TargetMod = handle,
                    Site = "StateChanged",
                    Invoke = () => handle.EmitStateChanged(changeEv),
                });
            }
            return changeEv;
        }

        private static void ApplySystemPeerDirectoryEntryLocked(ModStateDeltaEntry e)
        {
            uint peerNet = e.EntityUInt;
            if (peerNet == 0u) return;

            bool deleted = (e.DeltaFlags & ModStateDeltaFlags.Deleted) != 0;
            if (deleted)
            {
                PeerModSchemasByNetId.Remove(peerNet);
                PeerPlayerIdByNetId.Remove(peerNet);
                PeerNameByNetId.Remove(peerNet);
                return;
            }

            if (e.EntityGuid != Guid.Empty)
                PeerPlayerIdByNetId[peerNet] = e.EntityGuid;

            var schemas = new Dictionary<uint, ushort>();
            if (e.Value != null && e.Value.Length >= 2)
            {
                try
                {
                    using (var ms = new MemoryStream(e.Value, false))
                    using (var br = new BinaryReader(ms, Encoding.UTF8, true))
                    {
                        ushort count = br.ReadUInt16();
                        for (int i = 0; i < count && ms.Position + 6 <= ms.Length; i++)
                        {
                            uint modId = br.ReadUInt32();
                            ushort schema = br.ReadUInt16();
                            if (modId != 0u) schemas[modId] = schema;
                        }
                        if (ms.Position < ms.Length)
                        {
                            string peerName = br.ReadString();
                            if (!string.IsNullOrEmpty(peerName))
                                PeerNameByNetId[peerNet] = peerName;
                        }
                    }
                }
                catch { }
            }
            PeerModSchemasByNetId[peerNet] = schemas;
        }

        private static void ApplySystemServerEndpointsEntryLocked(ModStateDeltaEntry e)
        {
            HasServerEndpointsAdvertisement = true;
            AdvertisedServerEndpoints.Clear();
            if ((e.DeltaFlags & ModStateDeltaFlags.Deleted) != 0 || e.Value == null || e.Value.Length < 3)
                return;
            try
            {
                using (var ms = new MemoryStream(e.Value, false))
                using (var br = new BinaryReader(ms, Encoding.UTF8, true))
                {
                    byte formatVersion = br.ReadByte();
                    if (formatVersion != 1) return;
                    ushort count = br.ReadUInt16();
                    for (int i = 0; i < count && ms.Position + 6 <= ms.Length; i++)
                    {
                        uint modId = br.ReadUInt32();
                        ushort schema = br.ReadUInt16();
                        if (modId != 0u && schema > 0)
                            AdvertisedServerEndpoints[modId] = schema;
                    }
                }
            }
            catch { }
        }

        // ---- Outbound Senders ----------------------------------------------

        private static byte[] SerializeModPayload(ModHandle owner, Action<ModPayloadWriter> write)
        {
            if (write == null) return Array.Empty<byte>();
            ModPayloadWriter writer = _pooledWriter ?? new ModPayloadWriter();
            _pooledWriter = null;
            writer.Reset();
            try
            {
                write(writer);
                return writer.ToArray();
            }
            finally
            {
                if (writer.Length <= 32768)
                {
                    writer.Reset();
                    _pooledWriter = writer;
                }
                else
                {
                    writer.Dispose();
                }
            }
        }

        private static void SendReliableInternal(
            ModHandle owner,
            ModRoutingTarget target,
            ushort messageId,
            uint targetNetId,
            ushort scopeRef,
            bool includeSelf,
            Action<ModPayloadWriter> write)
        {
            byte[] payload = SerializeModPayload(owner, write);
            if (payload.Length > ModPacketReliableMsg.MaxPayloadBytes)
            {
                Plugin.Logger?.LogWarning("[ModApi][" + owner.ModGuid + "] Reliable payload too large (" + payload.Length + " > " + ModPacketReliableMsg.MaxPayloadBytes + "); dropped.");
                return;
            }

            byte flags = ModPacketReliableMsg.FlagRequireSchemaMatch;
            if (includeSelf) flags |= ModPacketReliableMsg.FlagIncludeSelf;
            IAuthorityContext auth = GetAuthority();

            var msg = new ModPacketReliableMsg
            {
                RoutingTarget = target,
                Flags = flags,
                ModId = owner.ModId,
                MessageId = messageId,
                PeerNetId = target == ModRoutingTarget.ToSpecificPlayer ? targetNetId : CurrentLocalNetId(),
                ScopeRef = scopeRef,
                BubbleEpoch = auth != null && auth.HasBubbleAssignment ? auth.ActiveBubbleEpoch : 0u,
                Payload = payload,
            };

            SessionTopology topo = CurrentTopology;
            if (topo == SessionTopology.Offline)
            {
                if (includeSelf || target == ModRoutingTarget.ToBubbleLeader)
                    DeliverLoopbackReliable(owner, msg);
                return;
            }

            if (topo == SessionTopology.Dedicated || topo == SessionTopology.EmbeddedBubble)
            {
                CoopBehaviour coopDed = CoopBehaviour.Instance;
                if (coopDed != null && coopDed.Dedicated != null)
                    coopDed.Dedicated.Send(msg, DeliveryMethod.ReliableOrdered);
                return;
            }

            // LegacyP2P
            CoopBehaviour coopP2p = CoopBehaviour.Instance;
            CoopNet net = coopP2p != null ? coopP2p.Net : null;
            if (net == null || target == ModRoutingTarget.ToWorldServer) return;
            uint myNet = CurrentLocalNetId();
            if (net.Role == Role.Host)
            {
                msg.PeerNetId = myNet;
                if (target == ModRoutingTarget.ToBubbleLeader)
                {
                    DeliverLoopbackReliable(owner, msg);
                    return;
                }
                RelayP2PReliableFromPeer(msg, myNet, targetNetId);
                if (includeSelf)
                    DeliverLoopbackReliable(owner, msg);
            }
            else
            {
                if (target == ModRoutingTarget.ToBubbleMembers) return;
                msg.PeerNetId = target == ModRoutingTarget.ToSpecificPlayer ? targetNetId : myNet;
                net.Broadcast(msg, DeliveryMethod.ReliableOrdered);
                if (includeSelf && target != ModRoutingTarget.ToBubbleLeader)
                {
                    msg.PeerNetId = myNet;
                    DeliverLoopbackReliable(owner, msg);
                }
            }
        }

        private static void SendUnreliableInternal(
            ModHandle owner,
            ModRoutingTarget target,
            ushort messageId,
            uint targetNetId,
            ushort boatOrRangeRef,
            float maxRangeMeters,
            bool includeSelf,
            Action<ModPayloadWriter> write)
        {
            byte[] payload = SerializeModPayload(owner, write);
            if (payload.Length > ModPacketUnreliableMsg.MaxPayloadBytes)
            {
                Plugin.Logger?.LogWarning("[ModApi][" + owner.ModGuid + "] Unreliable payload exceeds " + ModPacketUnreliableMsg.MaxPayloadBytes + " B; dropped.");
                return;
            }

            byte flags = ModPacketUnreliableMsg.FlagRequireSchemaMatch;
            if (includeSelf) flags |= ModPacketUnreliableMsg.FlagIncludeSelf;
            ushort clampedMeters = 0;
            if (maxRangeMeters > 0f)
            {
                flags |= ModPacketUnreliableMsg.FlagHasProximityRange;
                clampedMeters = (ushort)Mathf.Clamp(Mathf.RoundToInt(maxRangeMeters), 1, ModPacketUnreliableMsg.MaxProximityMeters);
            }

            var msg = new ModPacketUnreliableMsg
            {
                RoutingTarget = target,
                Flags = flags,
                ModId = owner.ModId,
                MessageId = messageId,
                PeerNetId = target == ModRoutingTarget.ToSpecificPlayer ? targetNetId : CurrentLocalNetId(),
                ServerTick = unchecked((uint)CurrentInterpClockMs()),
                BoatOrRangeRef = boatOrRangeRef,
                ProximityMeters = clampedMeters,
                Payload = payload,
            };

            SessionTopology topo = CurrentTopology;
            if (topo == SessionTopology.Offline)
            {
                if (includeSelf || target == ModRoutingTarget.ToBubbleLeader)
                    DeliverLoopbackUnreliable(owner, msg);
                return;
            }

            if (topo == SessionTopology.Dedicated || topo == SessionTopology.EmbeddedBubble)
            {
                CoopBehaviour coopDed = CoopBehaviour.Instance;
                if (coopDed != null && coopDed.Dedicated != null)
                    coopDed.Dedicated.Send(msg, DeliveryMethod.Unreliable);
                return;
            }

            CoopBehaviour coopP2p = CoopBehaviour.Instance;
            CoopNet net = coopP2p != null ? coopP2p.Net : null;
            if (net == null || target == ModRoutingTarget.ToWorldServer) return;
            uint myNet = CurrentLocalNetId();
            if (net.Role == Role.Host)
            {
                msg.PeerNetId = myNet;
                if (target == ModRoutingTarget.ToBubbleLeader)
                {
                    DeliverLoopbackUnreliable(owner, msg);
                    return;
                }
                RelayP2PUnreliableFromPeer(msg, myNet, targetNetId);
                if (includeSelf)
                    DeliverLoopbackUnreliable(owner, msg);
            }
            else
            {
                if (target == ModRoutingTarget.ToBubbleMembers) return;
                msg.PeerNetId = target == ModRoutingTarget.ToSpecificPlayer ? targetNetId : myNet;
                net.Broadcast(msg, DeliveryMethod.Unreliable);
                if (includeSelf && target != ModRoutingTarget.ToBubbleLeader)
                {
                    msg.PeerNetId = myNet;
                    DeliverLoopbackUnreliable(owner, msg);
                }
            }
        }

        private static bool TryGetStateInternal(
            ModHandle owner,
            ModStateScope scope,
            ushort keyId,
            ushort boatIndex,
            Guid vesselId,
            uint itemId,
            Guid playerId,
            string sceneKey,
            out byte[] value,
            out uint revision)
        {
            if (scope == ModStateScope.Vessel && vesselId == Guid.Empty && boatIndex != 0 && boatIndex != BoatLocator.NoBoat)
                TryResolveVesselId(boatIndex, out vesselId);
            if (scope == ModStateScope.Vessel && (boatIndex == 0 || boatIndex == BoatLocator.NoBoat) && vesselId != Guid.Empty)
                boatIndex = ResolveBoatIndex(vesselId, 0);

            var cacheKey = new ModStateCacheKey
            {
                Scope = scope,
                KeyId = keyId,
                BoatIndex = scope == ModStateScope.Vessel ? boatIndex : (ushort)0,
                VesselId = scope == ModStateScope.Vessel ? vesselId : Guid.Empty,
                ItemId = scope == ModStateScope.Item ? itemId : 0u,
                PlayerId = scope == ModStateScope.Player ? playerId : Guid.Empty,
                SceneKey = scope == ModStateScope.Scene ? ModIdHasher.SanitizeSceneKey(sceneKey) : "",
            };

            lock (Sync)
            {
                if (owner.StateCache.TryGetValue(cacheKey, out CachedStateValue cached) && !cached.Deleted)
                {
                    value = (byte[])(cached.Value ?? Array.Empty<byte>()).Clone();
                    revision = cached.Revision;
                    return true;
                }

                // Fallback match by VesselId or BoatIndex alone for Vessel scope
                if (scope == ModStateScope.Vessel)
                {
                    foreach (CachedStateValue cv in owner.StateCache.Values)
                    {
                        if (cv.Deleted || cv.Scope != ModStateScope.Vessel || cv.KeyId != keyId) continue;
                        if ((boatIndex != 0 && cv.BoatIndex == boatIndex) || (vesselId != Guid.Empty && cv.VesselId == vesselId))
                        {
                            value = (byte[])(cv.Value ?? Array.Empty<byte>()).Clone();
                            revision = cv.Revision;
                            return true;
                        }
                    }
                }
            }

            value = null;
            revision = 0u;
            return false;
        }

        private static void SendImmediateWriteInternal(
            ModHandle owner,
            ModStateScope scope,
            ushort keyId,
            ushort boatIndex,
            uint itemId,
            Guid playerId,
            string sceneKey,
            byte[] value,
            ModVisibility vis,
            ModWritePolicy policy)
        {
            bool isDelete = value == null;
            byte[] safeVal = value ?? Array.Empty<byte>();
            if (safeVal.Length > ModStateWriteOp.MaxValueBytes)
                throw new ArgumentException("State value exceeds " + ModStateWriteOp.MaxValueBytes + " bytes.", nameof(value));

            Guid vid = Guid.Empty;
            uint entUInt = 0u;
            if (scope == ModStateScope.Vessel)
            {
                if (!TryResolveVesselId(boatIndex, out vid))
                    vid = Guid.Empty;
                entUInt = boatIndex;
            }
            else if (scope == ModStateScope.Item)
            {
                entUInt = itemId;
            }

            var writeMsg = new ModStateWriteMsg
            {
                ClientRequestGuid = Guid.Empty,
                WriteMode = ModStateWriteMode.UpsertImmediate,
                ModId = owner.ModId,
                BubbleEpoch = GetAuthority()?.ActiveBubbleEpoch ?? 0u,
                Ops = new[]
                {
                    new ModStateWriteOp
                    {
                        Scope = scope,
                        OpFlags = ModStateOpFlags.Persistent | (isDelete ? ModStateOpFlags.Delete : ModStateOpFlags.None),
                        Visibility = vis,
                        WritePolicy = policy,
                        KeyId = keyId,
                        EntityGuid = scope == ModStateScope.Player ? playerId : vid,
                        EntityUInt = entUInt,
                        EntitySceneKey = scope == ModStateScope.Scene ? ModIdHasher.SanitizeSceneKey(sceneKey) : "",
                        Value = (byte[])safeVal.Clone(),
                    },
                },
            };

            ExecuteWriteMessage(owner, writeMsg, null);
        }

        private static Guid SubmitTransactionInternal(
            ModHandle owner,
            Action<ModStateTransactionBuilder> build,
            Action<ModTransactionResult> onReceipt)
        {
            if (build == null) throw new ArgumentNullException(nameof(build));
            var builder = new ModStateTransactionBuilder();
            build(builder);
            if (builder.Ops.Count == 0)
                throw new ArgumentException("Transaction must contain at least one operation.");

            for (int i = 0; i < builder.Ops.Count; i++)
            {
                ModStateWriteOp op = builder.Ops[i];
                if (op.Scope == ModStateScope.Vessel && op.EntityGuid == Guid.Empty && op.EntityUInt > 0)
                {
                    if (TryResolveVesselId((ushort)op.EntityUInt, out Guid resolvedVid))
                        op.EntityGuid = resolvedVid;
                }
            }

            Guid reqGuid = Guid.NewGuid();
            var msg = new ModStateWriteMsg
            {
                ClientRequestGuid = reqGuid,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = owner.ModId,
                BubbleEpoch = GetAuthority()?.ActiveBubbleEpoch ?? 0u,
                Ops = builder.Ops.ToArray(),
            };

            ExecuteWriteMessage(owner, msg, onReceipt);
            return reqGuid;
        }

        private static void ExecuteWriteMessage(ModHandle owner, ModStateWriteMsg msg, Action<ModTransactionResult> onReceipt)
        {
            SessionTopology topo = CurrentTopology;
            if (topo == SessionTopology.Offline)
            {
                uint[] revs = new uint[msg.Ops.Length];
                var offlineChanges = new List<ModStateChangeEvent>(msg.Ops.Length);
                bool casConflict = false;
                lock (Sync)
                {
                    var stagedRevs = new Dictionary<ModStateCacheKey, uint>();
                    for (int i = 0; i < msg.Ops.Length; i++)
                    {
                        ModStateWriteOp op = msg.Ops[i];
                        bool checkCas = (op.OpFlags & ModStateOpFlags.CheckExpectedRevision) != 0 ||
                                        op.WritePolicy == ModWritePolicy.TransactionalCasOnly;
                        if (checkCas)
                        {
                            ushort boatIdx = op.Scope == ModStateScope.Vessel
                                ? ResolveBoatIndex(op.EntityGuid, (ushort)Math.Min(ushort.MaxValue, op.EntityUInt))
                                : (ushort)0;
                            var k = new ModStateCacheKey
                            {
                                Scope = op.Scope,
                                KeyId = op.KeyId,
                                BoatIndex = boatIdx,
                                VesselId = op.Scope == ModStateScope.Vessel ? op.EntityGuid : Guid.Empty,
                                ItemId = op.Scope == ModStateScope.Item ? op.EntityUInt : 0u,
                                PlayerId = op.Scope == ModStateScope.Player ? op.EntityGuid : Guid.Empty,
                                SceneKey = op.Scope == ModStateScope.Scene ? ModIdHasher.SanitizeSceneKey(op.EntitySceneKey) : "",
                            };
                            uint currentRev = stagedRevs.TryGetValue(k, out uint sRev)
                                ? sRev
                                : (owner.StateCache.TryGetValue(k, out CachedStateValue cur) && !cur.Deleted ? cur.Revision : 0u);
                            if (currentRev != op.ExpectedRevision)
                            {
                                casConflict = true;
                                break;
                            }
                            uint stagedNext = Math.Max(owner.SoloRevisionSeq, currentRev) + 1u;
                            stagedRevs[k] = stagedNext;
                        }
                    }

                    if (!casConflict)
                    {
                        for (int i = 0; i < msg.Ops.Length; i++)
                        {
                            ModStateWriteOp op = msg.Ops[i];
                            bool del = (op.OpFlags & ModStateOpFlags.Delete) != 0;
                            uint nextRev = ++owner.SoloRevisionSeq;
                            if (nextRev == 0u) nextRev = ++owner.SoloRevisionSeq;
                            revs[i] = nextRev;
                            ModStateChangeEvent? ev = ApplyDeltaEntryLocked(new ModStateDeltaEntry
                            {
                                ModId = owner.ModId,
                                Scope = op.Scope,
                                DeltaFlags = (del ? ModStateDeltaFlags.Deleted : ModStateDeltaFlags.None) | ModStateDeltaFlags.Persistent,
                                Visibility = op.Visibility,
                                WritePolicy = op.WritePolicy,
                                KeyId = op.KeyId,
                                EntityGuid = op.EntityGuid,
                                EntityUInt = op.EntityUInt,
                                EntitySceneKey = op.EntitySceneKey,
                                Revision = nextRev,
                                Value = op.Value,
                            }, isBaseline: false, enqueueCallback: false);
                            if (ev.HasValue)
                                offlineChanges.Add(ev.Value);
                        }
                    }
                }

                for (int i = 0; i < offlineChanges.Count; i++)
                    owner.EmitStateChanged(offlineChanges[i]);

                if (onReceipt != null)
                {
                    var txRes = casConflict
                        ? new ModTransactionResult(msg.ClientRequestGuid, 0UL, OperationReceiptStatus.Conflict, Array.Empty<uint>(), "Solo CAS revision mismatch.")
                        : new ModTransactionResult(msg.ClientRequestGuid, revs.Length > 0 ? revs[revs.Length - 1] : 0UL, OperationReceiptStatus.Applied, revs, "");
                    owner.Faults.ExecuteGuarded("TransactionReceipt", NowMs(), () => onReceipt(txRes));
                }
                return;
            }

            if (msg.WriteMode == ModStateWriteMode.DurableWalTransaction && msg.ClientRequestGuid != Guid.Empty && onReceipt != null)
            {
                lock (Sync)
                {
                    PendingTransactions[msg.ClientRequestGuid] = new PendingTxEntry
                    {
                        Mod = owner,
                        Callback = onReceipt,
                        CreatedRealtime = SafeRealtime(),
                    };
                }
            }

            if (topo == SessionTopology.Dedicated || topo == SessionTopology.EmbeddedBubble)
            {
                CoopBehaviour coopDed = CoopBehaviour.Instance;
                if (coopDed != null && coopDed.Dedicated != null)
                    coopDed.Dedicated.Send(msg, DeliveryMethod.ReliableOrdered);
                return;
            }

            // LegacyP2P
            CoopBehaviour coopP2p = CoopBehaviour.Instance;
            CoopNet net = coopP2p != null ? coopP2p.Net : null;
            if (net == null) return;
            if (net.Role == Role.Host)
            {
                ModStateStore store;
                lock (Sync)
                {
                    store = _p2pHostStore;
                    EnsureP2PHostVesselsLocked();
                }
                if (store != null)
                {
                    bool ok = store.ApplyClientWrite(
                        CurrentLocalPlayerId(),
                        CurrentLocalNetId(),
                        null,
                        senderIsBubbleLeader: true,
                        senderBubbleEpoch: 0u,
                        null,
                        BuildHandshakeRecords(),
                        msg,
                        NowMs(),
                        out OperationReceiptMsg receipt,
                        out List<ModStateDeltaEntry> deltas);
                    if (ok && deltas != null && deltas.Count > 0)
                        BroadcastP2PHostDeltas(1u, deltas);
                    if (receipt != null)
                        OnOperationReceipt(receipt);
                }
            }
            else
            {
                net.Broadcast(msg, DeliveryMethod.ReliableOrdered);
            }
        }

        private static uint SendMediaStreamInternal(ModHandle owner, uint targetNetId, ModMediaKind mediaKind, byte[] data)
        {
            if (data == null || data.Length == 0 || data.Length > ModStreamInspector.MaxStreamTotalBytes)
            {
                Plugin.Logger?.LogWarning("[ModApi][" + owner.ModGuid + "] Rejected media stream due to invalid length.");
                return 0u;
            }

            byte[] sha;
            using (var s = SHA256.Create())
                sha = s.ComputeHash(data);

            int firstLen = Math.Min(ModStreamInspector.MaxStreamChunkBytes, data.Length);
            var firstChunk = new byte[firstLen];
            Buffer.BlockCopy(data, 0, firstChunk, 0, firstLen);

            if (!ModStreamInspector.ValidateBeginPayload(mediaKind, firstChunk, (uint)data.Length, sha, out string inspectErr))
            {
                Plugin.Logger?.LogWarning("[ModApi][" + owner.ModGuid + "] Blocked outbound media stream: " + inspectErr);
                return 0u;
            }

            uint streamId;
            lock (Sync)
            {
                streamId = _nextStreamId++;
                if (streamId == 0u) streamId = _nextStreamId++;
                OutboundStreams[streamId] = new OutboundStreamRecord
                {
                    ModId = owner.ModId,
                    StreamId = streamId,
                    TargetNetId = targetNetId,
                };
            }

            SessionTopology topo = CurrentTopology;
            if (topo == SessionTopology.Offline)
            {
                lock (Sync) OutboundStreams.Remove(streamId);
                return 0u;
            }

            var beginMsg = new ModStreamChunkMsg
            {
                ModId = owner.ModId,
                StreamId = streamId,
                PeerNetId = targetNetId,
                Stage = ModStreamStage.Begin,
                MediaKind = mediaKind,
                TotalBytes = (uint)data.Length,
                ChunkIndex = 0,
                HeaderSha256 = sha,
                Data = firstChunk,
            };
            SendStreamWireMessage(beginMsg, targetNetId);

            int offset = firstLen;
            ushort chunkIdx = 1;
            while (offset < data.Length)
            {
                lock (Sync)
                {
                    if (OutboundStreams.TryGetValue(streamId, out OutboundStreamRecord rec) && rec.Aborted)
                    {
                        OutboundStreams.Remove(streamId);
                        return 0u;
                    }
                }
                int len = Math.Min(ModStreamInspector.MaxStreamChunkBytes, data.Length - offset);
                var slice = new byte[len];
                Buffer.BlockCopy(data, offset, slice, 0, len);
                SendStreamWireMessage(new ModStreamChunkMsg
                {
                    ModId = owner.ModId,
                    StreamId = streamId,
                    PeerNetId = targetNetId,
                    Stage = ModStreamStage.Data,
                    MediaKind = mediaKind,
                    TotalBytes = (uint)data.Length,
                    ChunkIndex = chunkIdx++,
                    Data = slice,
                }, targetNetId);
                offset += len;
            }

            SendStreamWireMessage(new ModStreamChunkMsg
            {
                ModId = owner.ModId,
                StreamId = streamId,
                PeerNetId = targetNetId,
                Stage = ModStreamStage.End,
                MediaKind = mediaKind,
                TotalBytes = (uint)data.Length,
                ChunkIndex = chunkIdx,
            }, targetNetId);

            lock (Sync) OutboundStreams.Remove(streamId);
            return streamId;
        }

        private static void AbortOutboundStreamInternal(ModHandle owner, uint streamId)
        {
            uint targetNetId = 0u;
            lock (Sync)
            {
                if (OutboundStreams.TryGetValue(streamId, out OutboundStreamRecord rec) && rec.ModId == owner.ModId)
                {
                    rec.Aborted = true;
                    targetNetId = rec.TargetNetId;
                }
                OutboundStreams.Remove(streamId);
            }
            SendStreamWireMessage(new ModStreamChunkMsg
            {
                ModId = owner.ModId,
                StreamId = streamId,
                PeerNetId = targetNetId,
                Stage = ModStreamStage.Abort,
            }, targetNetId);
        }

        private static void SendStreamWireMessage(ModStreamChunkMsg msg, uint targetNetId)
        {
            SessionTopology topo = CurrentTopology;
            if (topo == SessionTopology.Dedicated || topo == SessionTopology.EmbeddedBubble)
            {
                CoopBehaviour coopDed = CoopBehaviour.Instance;
                if (coopDed != null && coopDed.Dedicated != null)
                    coopDed.Dedicated.Send(msg, DeliveryMethod.ReliableOrdered);
                return;
            }
            if (topo == SessionTopology.LegacyP2P)
            {
                CoopBehaviour coopP2p = CoopBehaviour.Instance;
                CoopNet net = coopP2p != null ? coopP2p.Net : null;
                if (net == null) return;
                if (net.Role == Role.Host)
                {
                    msg.PeerNetId = 1u;
                    RelayP2PStreamChunk(msg, 1u, targetNetId);
                }
                else
                {
                    net.Broadcast(msg, DeliveryMethod.ReliableOrdered);
                }
            }
        }

        // ---- P2P Relay Helpers ---------------------------------------------

        private static void DeliverLoopbackReliable(ModHandle owner, ModPacketReliableMsg msg)
        {
            Action<ModPacketContext, ModPayloadReader> handler;
            lock (Sync)
            {
                if (!owner.ReliableHandlers.TryGetValue(msg.MessageId, out handler)) return;
            }
            byte[] copy = (byte[])(msg.Payload ?? Array.Empty<byte>()).Clone();
            var ctx = new ModPacketContext(msg.PeerNetId, msg.ModId, msg.MessageId, reliable: true, 0u, 0u);
            lock (Sync)
            {
                QueuedCallbacks.Enqueue(new QueuedCallback
                {
                    TargetMod = owner,
                    Site = "LoopbackReliable#" + msg.MessageId,
                    Invoke = () => handler(ctx, new ModPayloadReader(copy)),
                });
            }
        }

        private static void DeliverLoopbackUnreliable(ModHandle owner, ModPacketUnreliableMsg msg)
        {
            Action<ModPacketContext, ModPayloadReader> handler;
            lock (Sync)
            {
                if (!owner.UnreliableHandlers.TryGetValue(msg.MessageId, out handler)) return;
            }
            byte[] copy = (byte[])(msg.Payload ?? Array.Empty<byte>()).Clone();
            var ctx = new ModPacketContext(msg.PeerNetId, msg.ModId, msg.MessageId, reliable: false, 0u, 0u);
            lock (Sync)
            {
                QueuedCallbacks.Enqueue(new QueuedCallback
                {
                    TargetMod = owner,
                    Site = "LoopbackUnreliable#" + msg.MessageId,
                    Invoke = () => handler(ctx, new ModPayloadReader(copy)),
                });
            }
        }

        private static void RelayP2PReliableFromPeer(ModPacketReliableMsg msg, uint senderNet, uint explicitTargetNet = 0u)
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            CoopNet net = coop != null ? coop.Net : null;
            if (net == null) return;
            if (msg.RoutingTarget == ModRoutingTarget.ToWorldServer) return;
            if (msg.RoutingTarget == ModRoutingTarget.ToBubbleMembers && senderNet != 1u) return;
            if (msg.RoutingTarget == ModRoutingTarget.ToBubbleLeader && senderNet != 1u)
            {
                OnReliablePacket(msg, null);
                return;
            }
            if (msg.RoutingTarget == ModRoutingTarget.ToBoatSimulators && senderNet != 1u)
            {
                OnReliablePacket(msg, null);
                return;
            }
            bool requireMatch = (msg.Flags & ModPacketReliableMsg.FlagRequireSchemaMatch) != 0;
            uint targetNet = explicitTargetNet != 0u ? explicitTargetNet : msg.PeerNetId;
            msg.PeerNetId = senderNet;

            uint[] readyPeers = net.ReadyClientIds(ModFeatures.None);
            for (int i = 0; i < readyPeers.Length; i++)
            {
                uint peerNetId = readyPeers[i];
                if (msg.RoutingTarget == ModRoutingTarget.ToSpecificPlayer && peerNetId != targetNet) continue;
                if (peerNetId == senderNet) continue;
                if (requireMatch && !IsP2PPeerModCompatible(peerNetId, msg.ModId)) continue;
                net.SendToPlayer(peerNetId, msg, DeliveryMethod.ReliableOrdered);
            }
            if (senderNet != 1u &&
                (msg.RoutingTarget == ModRoutingTarget.ToAllSessionPeers ||
                 (msg.RoutingTarget == ModRoutingTarget.ToSpecificPlayer && targetNet == 1u)))
            {
                OnReliablePacket(msg, null);
            }
        }

        private static void RelayP2PUnreliableFromPeer(ModPacketUnreliableMsg msg, uint senderNet, uint explicitTargetNet = 0u)
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            CoopNet net = coop != null ? coop.Net : null;
            if (net == null) return;
            if (msg.RoutingTarget == ModRoutingTarget.ToWorldServer) return;
            if (msg.RoutingTarget == ModRoutingTarget.ToBubbleMembers && senderNet != 1u) return;
            if (msg.RoutingTarget == ModRoutingTarget.ToBubbleLeader && senderNet != 1u)
            {
                OnUnreliablePacket(msg, null);
                return;
            }
            if (msg.RoutingTarget == ModRoutingTarget.ToBoatSimulators && senderNet != 1u)
            {
                OnUnreliablePacket(msg, null);
                return;
            }
            bool requireMatch = (msg.Flags & ModPacketUnreliableMsg.FlagRequireSchemaMatch) != 0;
            uint targetNet = explicitTargetNet != 0u ? explicitTargetNet : msg.PeerNetId;
            msg.PeerNetId = senderNet;

            uint[] readyPeers = net.ReadyClientIds(ModFeatures.None);
            for (int i = 0; i < readyPeers.Length; i++)
            {
                uint peerNetId = readyPeers[i];
                if (msg.RoutingTarget == ModRoutingTarget.ToSpecificPlayer && peerNetId != targetNet) continue;
                if (peerNetId == senderNet) continue;
                if (requireMatch && !IsP2PPeerModCompatible(peerNetId, msg.ModId)) continue;
                net.SendToPlayer(peerNetId, msg, DeliveryMethod.Unreliable);
            }
            if (senderNet != 1u &&
                (msg.RoutingTarget == ModRoutingTarget.ToAllSessionPeers ||
                 msg.RoutingTarget == ModRoutingTarget.ToNearbyPeers ||
                 (msg.RoutingTarget == ModRoutingTarget.ToSpecificPlayer && targetNet == 1u)))
            {
                OnUnreliablePacket(msg, null);
            }
        }

        private static void RelayP2PStreamChunk(ModStreamChunkMsg chunk, uint senderNet, uint explicitTargetNet = 0u)
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            CoopNet net = coop != null ? coop.Net : null;
            if (net == null) return;
            uint targetNet = explicitTargetNet != 0u ? explicitTargetNet : chunk.PeerNetId;
            chunk.PeerNetId = senderNet;
            uint[] readyPeers = net.ReadyClientIds(ModFeatures.None);
            for (int i = 0; i < readyPeers.Length; i++)
            {
                uint peerNetId = readyPeers[i];
                if (targetNet != 0u && peerNetId != targetNet) continue;
                if (peerNetId == senderNet) continue;
                if (!IsP2PPeerModCompatible(peerNetId, chunk.ModId)) continue;
                net.SendToPlayer(peerNetId, chunk, DeliveryMethod.ReliableOrdered);
            }
            if (senderNet != 1u && (targetNet == 0u || targetNet == 1u))
                OnStreamChunk(chunk, null);
        }

        private static void BroadcastP2PHostDeltas(uint sourceNetId, List<ModStateDeltaEntry> deltas)
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            CoopNet net = coop != null ? coop.Net : null;
            lock (Sync)
            {
                for (int i = 0; i < deltas.Count; i++)
                    ApplyDeltaEntryLocked(deltas[i], isBaseline: false);
            }
            if (net == null) return;

            uint[] readyPeers = net.ReadyClientIds(ModFeatures.None);
            if (readyPeers == null || readyPeers.Length == 0) return;

            var playerIdsByNet = new Dictionary<uint, Guid>(readyPeers.Length);
            lock (Sync)
            {
                for (int i = 0; i < readyPeers.Length; i++)
                {
                    uint pNet = readyPeers[i];
                    if (PeerPlayerIdByNetId.TryGetValue(pNet, out Guid pid))
                        playerIdsByNet[pNet] = pid;
                    else if (P2PRemotePeers.TryGetValue(pNet, out P2PRemotePeerInfo info))
                        playerIdsByNet[pNet] = info.PlayerId;
                    else
                        playerIdsByNet[pNet] = Guid.Empty;
                }
            }

            var byMod = new Dictionary<uint, List<ModStateDeltaEntry>>();
            for (int i = 0; i < deltas.Count; i++)
            {
                ModStateDeltaEntry e = deltas[i];
                if (!byMod.TryGetValue(e.ModId, out List<ModStateDeltaEntry> list))
                    byMod[e.ModId] = list = new List<ModStateDeltaEntry>();
                list.Add(e);
            }
            foreach (KeyValuePair<uint, List<ModStateDeltaEntry>> kv in byMod)
            {
                List<ModStateDeltaEntry> all = kv.Value;
                for (int i = 0; i < readyPeers.Length; i++)
                {
                    uint peerNetId = readyPeers[i];
                    if (!IsP2PPeerModCompatible(peerNetId, kv.Key)) continue;
                    Guid targetPid = playerIdsByNet.TryGetValue(peerNetId, out Guid foundPid) ? foundPid : Guid.Empty;
                    List<ModStateDeltaEntry> visible = FilterP2PVisibleDeltas(all, targetPid);
                    if (visible.Count == 0) continue;
                    var msg = new ModStateDeltaMsg
                    {
                        ModId = kv.Key,
                        SourceNetId = sourceNetId,
                        Entries = visible.ToArray(),
                    };
                    net.SendToPlayer(peerNetId, msg, DeliveryMethod.ReliableOrdered);
                }
            }
        }

        internal static List<ModStateDeltaEntry> FilterP2PVisibleDeltas(List<ModStateDeltaEntry> entries, Guid targetPlayerId)
        {
            var visible = new List<ModStateDeltaEntry>(entries != null ? entries.Count : 0);
            if (entries == null) return visible;
            for (int i = 0; i < entries.Count; i++)
            {
                ModStateDeltaEntry e = entries[i];
                if (e == null) continue;
                if (e.Visibility == ModVisibility.OwnerOnly &&
                    (e.Scope != ModStateScope.Player || e.EntityGuid == Guid.Empty || e.EntityGuid != targetPlayerId))
                {
                    continue;
                }
                visible.Add(e);
            }
            return visible;
        }

        private static bool IsP2PPeerModCompatible(uint netId, uint modId)
        {
            lock (Sync)
            {
                if (!HandlesById.TryGetValue(modId, out ModHandle local)) return false;
                return PeerModSchemasByNetId.TryGetValue(netId, out Dictionary<uint, ushort> schemas) &&
                       schemas.TryGetValue(modId, out ushort s) &&
                       s == local.SchemaVersion;
            }
        }

        private static void EnsureP2PHostVesselsLocked()
        {
            if (_p2pHostDb == null) return;
            List<Transform> boats = BoatLocator.FindAllBoats();
            for (int i = 0; i < boats.Count; i++)
            {
                Transform b = boats[i];
                if (b == null) continue;
                ushort idx = BoatLocator.IndexOf(b);
                if (idx == 0 || idx == BoatLocator.NoBoat) continue;
                if (!_p2pHostDb.TryGetVesselByBoatIndex(idx, out _))
                {
                    Guid vid = new Guid(0x5341494Cu, idx, 0, 0, 0, 0, 0, 0, 0, 0, 1);
                    _p2pHostDb.Vessels[vid] = new VesselRecord { VesselId = vid, BoatIndex = idx };
                    _p2pHostDb.VesselByBoatIndex[idx] = vid;
                    VesselIdsByBoat[idx] = vid;
                    BoatByVesselId[vid] = idx;
                }
            }
        }

        private static ModStateDeltaEntry BuildLocalPeerDirectoryEntry(uint netId, Guid playerId, ModRegistrationRecord[] mods, bool deleted)
        {
            byte[] payload = Array.Empty<byte>();
            if (!deleted && mods != null)
            {
                using (var ms = new MemoryStream(2 + mods.Length * 6))
                using (var bw = new BinaryWriter(ms))
                {
                    bw.Write((ushort)mods.Length);
                    for (int i = 0; i < mods.Length; i++)
                    {
                        bw.Write(mods[i] != null ? mods[i].ModId : 0u);
                        bw.Write(mods[i] != null ? mods[i].SchemaVersion : (ushort)0);
                    }
                    payload = ms.ToArray();
                }
            }
            return new ModStateDeltaEntry
            {
                ModId = ModStateStore.SystemPeerDirectoryModId,
                Scope = ModStateScope.Player,
                DeltaFlags = deleted ? ModStateDeltaFlags.Deleted : ModStateDeltaFlags.FromServerPlugin,
                Visibility = ModVisibility.Public,
                WritePolicy = ModWritePolicy.ServerPluginOnly,
                KeyId = 1,
                EntityGuid = playerId,
                EntityUInt = netId,
                EntitySceneKey = "",
                Revision = deleted ? 2u : 1u,
                Value = payload,
            };
        }

        private static void EnqueueCallbackForAll(ModHandle[] handles, string site, Action<ModHandle> perMod)
        {
            for (int i = 0; i < handles.Length; i++)
            {
                ModHandle mod = handles[i];
                QueuedCallbacks.Enqueue(new QueuedCallback
                {
                    TargetMod = mod,
                    Site = site,
                    Invoke = () => perMod(mod),
                });
            }
        }

        private static IAuthorityContext GetAuthority()
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            return coop != null ? coop.Authority : null;
        }

        private static uint CurrentLocalNetId()
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null) return 0u;
            return SessionGateway.LocalNetId(coop.Net);
        }

        private static Guid CurrentLocalPlayerId()
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null) return Guid.Empty;
            if (coop.Dedicated != null && coop.Dedicated.PlayerId != Guid.Empty)
                return coop.Dedicated.PlayerId;
            if (coop.Net != null && Guid.TryParse(coop.Net.PlayerGuid, out Guid parsed))
                return parsed;
            return Guid.Empty;
        }

        private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        private static readonly System.Diagnostics.Stopwatch FallbackClock = System.Diagnostics.Stopwatch.StartNew();
        private static bool _unityRealtimeUnavailable;
        private static bool _unityFrameCountUnavailable;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static float ReadUnityRealtimeUnsafe() => Time.realtimeSinceStartup;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static int ReadUnityFrameCountUnsafe() => Time.frameCount;

        internal static float SafeRealtime()
        {
            if (!_unityRealtimeUnavailable)
            {
                try { return ReadUnityRealtimeUnsafe(); }
                catch { _unityRealtimeUnavailable = true; }
            }
            return (float)FallbackClock.Elapsed.TotalSeconds;
        }

        internal static int SafeFrameCount()
        {
            if (!_unityFrameCountUnavailable)
            {
                try { return ReadUnityFrameCountUnsafe(); }
                catch { _unityFrameCountUnavailable = true; }
            }
            return 1;
        }

        internal static void SetModInputCapture(ModHandle owner, ModInputCaptureFlags flags)
        {
            if (owner == null) return;
            int frame = (flags & ModInputCaptureFlags.ConsumedEscape) != 0 ? SafeFrameCount() : -1;
            lock (Sync)
            {
                owner.InputCaptureFlags = flags & ~ModInputCaptureFlags.ConsumedEscape;
                if (frame >= 0)
                    owner.ConsumedEscapeFrame = frame;
            }
        }

        internal static bool AnyModTypingText
        {
            get
            {
                lock (Sync)
                {
                    for (int i = 0; i < OrderedHandles.Count; i++)
                    {
                        ModHandle h = OrderedHandles[i];
                        if (h.Faults.IsTripped) continue;
                        if ((h.InputCaptureFlags & ModInputCaptureFlags.TypingText) != 0)
                            return true;
                    }
                }
                return false;
            }
        }

        internal static bool AnyModSuppressingGameplayInput(int frameCount)
        {
            lock (Sync)
            {
                for (int i = 0; i < OrderedHandles.Count; i++)
                {
                    ModHandle h = OrderedHandles[i];
                    if (h.Faults.IsTripped) continue;
                    if ((h.InputCaptureFlags & (ModInputCaptureFlags.SuppressGameplayInput | ModInputCaptureFlags.TypingText)) != 0)
                        return true;
                    if (h.ConsumedEscapeFrame >= 0 && h.ConsumedEscapeFrame == frameCount)
                        return true;
                }
            }
            return false;
        }

        internal static CoopUiBlockFlags GetExternalUiBlocksForMod(uint excludeModId)
        {
            CoopUiBlockFlags blocks = CoopUiBlockFlags.None;
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null)
            {
                if (coop.ModalOverlayOpen) blocks |= CoopUiBlockFlags.ModalOverlay;
                if (coop.InternalMenuTypingText) blocks |= CoopUiBlockFlags.TypingText;
                if (coop.WorldGameplayPaused) blocks |= CoopUiBlockFlags.WorldGameplayPaused;
                if (coop.IsMoneyHandOffering) blocks |= CoopUiBlockFlags.MoneyHandOffering;
                if (coop.GameMenu != null && coop.GameMenu.WorldMenuOpen) blocks |= CoopUiBlockFlags.WorldMenuOpen;
            }

            int frame = SafeFrameCount();
            try
            {
                if (CoopKeybinds.IsCaptureSuppressingAt(frame))
                    blocks |= CoopUiBlockFlags.KeybindCapture;
            }
            catch
            {
            }

            lock (Sync)
            {
                for (int i = 0; i < OrderedHandles.Count; i++)
                {
                    ModHandle h = OrderedHandles[i];
                    if (h.ModId == excludeModId || h.Faults.IsTripped) continue;
                    if ((h.InputCaptureFlags & ModInputCaptureFlags.TypingText) != 0)
                        blocks |= CoopUiBlockFlags.TypingText;
                    if ((h.InputCaptureFlags & ModInputCaptureFlags.SuppressGameplayInput) != 0 ||
                        (h.ConsumedEscapeFrame >= 0 && h.ConsumedEscapeFrame == frame))
                        blocks |= CoopUiBlockFlags.OtherModSuppressingInput;
                }
            }
            return blocks;
        }

        internal static void ShowToastInternal(string text, float lifetimeSeconds)
        {
            if (string.IsNullOrEmpty(text)) return;
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null) return;
            float clamped = lifetimeSeconds;
            if (float.IsNaN(clamped) || float.IsInfinity(clamped) || clamped <= 0f)
                clamped = 5f;
            else if (clamped > 30f)
                clamped = 30f;
            coop.ShowToast(text, clamped);
        }

        internal static bool TryResolveExactPlayerName(uint netId, out string name)
        {
            name = "";
            if (netId == 0u) return false;
            if (TryResolvePeerName(netId, out string dirName) && !string.IsNullOrWhiteSpace(dirName))
            {
                name = dirName;
                return true;
            }

            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null) return false;

            uint localNet = SessionGateway.LocalNetId(coop.Net);
            if (coop.Dedicated != null && coop.Dedicated.IsActive)
            {
                if (netId == localNet && !string.IsNullOrWhiteSpace(coop.Dedicated.LocalPlayerName))
                {
                    name = coop.Dedicated.LocalPlayerName;
                    return true;
                }
                var roster = coop.Dedicated.LatestCrewRoster;
                if (roster != null && roster.OnlinePlayers != null)
                {
                    for (int i = 0; i < roster.OnlinePlayers.Length; i++)
                    {
                        var entry = roster.OnlinePlayers[i];
                        if (entry != null && entry.NetId == netId && !string.IsNullOrWhiteSpace(entry.Name))
                        {
                            name = entry.Name;
                            return true;
                        }
                    }
                }
                return false;
            }

            if (coop.Net != null && coop.Net.State == LinkState.Connected)
            {
                var p2pRoster = coop.Net.RosterRaw;
                if (p2pRoster != null)
                {
                    for (int i = 0; i < p2pRoster.Length; i++)
                    {
                        if (p2pRoster[i].NetId == netId && !string.IsNullOrWhiteSpace(p2pRoster[i].Name))
                        {
                            name = p2pRoster[i].Name;
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        internal static bool IsKnownSessionPeer(uint netId)
        {
            if (netId == 0u) return false;
            lock (Sync)
            {
                if (PeerModSchemasByNetId.ContainsKey(netId) ||
                    PeerNameByNetId.ContainsKey(netId) ||
                    PeerPlayerIdByNetId.ContainsKey(netId))
                    return true;
            }
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null) return false;
            if (coop.Dedicated != null && coop.Dedicated.IsActive)
            {
                var dRoster = coop.Dedicated.LatestCrewRoster;
                if (dRoster != null && dRoster.OnlinePlayers != null)
                {
                    for (int i = 0; i < dRoster.OnlinePlayers.Length; i++)
                    {
                        var entry = dRoster.OnlinePlayers[i];
                        if (entry != null && entry.NetId == netId)
                            return true;
                    }
                }
            }
            if (coop.Net != null && coop.Net.State == LinkState.Connected)
            {
                var roster = coop.Net.RosterRaw;
                if (roster != null)
                {
                    for (int i = 0; i < roster.Length; i++)
                    {
                        if (roster[i].NetId == netId && roster[i].State == MemberJoinState.Ready)
                            return true;
                    }
                }
            }
            return false;
        }

        internal static uint[] GetSessionPeerNetIds()
        {
            uint selfNet = CurrentLocalNetId();
            var set = new HashSet<uint>();
            lock (Sync)
            {
                foreach (uint id in PeerModSchemasByNetId.Keys)
                    if (id != 0u && id != selfNet) set.Add(id);
                foreach (uint id in PeerNameByNetId.Keys)
                    if (id != 0u && id != selfNet) set.Add(id);
                foreach (uint id in PeerPlayerIdByNetId.Keys)
                    if (id != 0u && id != selfNet) set.Add(id);
            }

            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null)
            {
                if (coop.Dedicated != null && coop.Dedicated.IsActive)
                {
                    var dRoster = coop.Dedicated.LatestCrewRoster;
                    if (dRoster != null && dRoster.OnlinePlayers != null)
                    {
                        for (int i = 0; i < dRoster.OnlinePlayers.Length; i++)
                        {
                            var entry = dRoster.OnlinePlayers[i];
                            if (entry != null && entry.NetId != 0u && entry.NetId != selfNet)
                                set.Add(entry.NetId);
                        }
                    }
                }
                if (coop.Net != null && coop.Net.State == LinkState.Connected)
                {
                    var roster = coop.Net.RosterRaw;
                    if (roster != null)
                    {
                        for (int i = 0; i < roster.Length; i++)
                        {
                            uint id = roster[i].NetId;
                            if (id != 0u && id != selfNet && roster[i].State == MemberJoinState.Ready)
                                set.Add(id);
                        }
                    }
                }
            }

            if (set.Count == 0) return Array.Empty<uint>();
            var arr = new uint[set.Count];
            set.CopyTo(arr);
            Array.Sort(arr);
            return arr;
        }

        private static bool ConstantTimeEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }
}
