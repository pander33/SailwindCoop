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

            // A known vessel keeps its revision history across index changes.
            private ushort IdentityIndex => Scope == ModStateScope.Vessel && VesselId != Guid.Empty ? (ushort)0 : BoatIndex;

            public bool Equals(ModStateCacheKey other)
                => Scope == other.Scope &&
                   KeyId == other.KeyId &&
                   IdentityIndex == other.IdentityIndex &&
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
                    h = (h * 397) ^ IdentityIndex;
                    h = (h * 397) ^ VesselId.GetHashCode();
                    h = (h * 397) ^ (int)ItemId;
                    h = (h * 397) ^ PlayerId.GetHashCode();
                    h = (h * 397) ^ StringComparer.Ordinal.GetHashCode(SceneKey ?? "");
                    return h;
                }
            }
        }

        private sealed class QueuedCallback
        {
            public ModHandle TargetMod;
            public string Site;
            public Action Invoke;
            public bool IsTerminalCompletion; // Preserve a settled RPC or transaction across session teardown.
            public QueuedCallback IfSessionCloses; // Cancel queued Solo RPC work without invoking its request handler.
        }

        private sealed class PendingTxEntry
        {
            public ModHandle Mod;
            public Action<ModTransactionResult> Callback;
            public bool IsSavedKey;
            public bool IsStatusQuery;
        }

        internal sealed class SoloSavedReceipt
        {
            public byte[] RequestHash;
            public ModTransactionResult Result;
        }

        private sealed class PendingRpcEntry
        {
            public ModHandle Mod;
            public ushort MessageId;
            public ModRoutingTarget ExpectedTarget;
            public Action<ModPayloadReader> Callback;
            public float DeadlineRealtime;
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
            public ModMediaKind MediaKind;
            public byte[] Payload;
            public int Offset;
            public ushort NextChunkIndex;
            public bool Aborted;
        }

        internal sealed class ModHandle : ICoopModHandle, IModVesselBodyEvents
        {
            public readonly ModRegistrationSpec Spec;
            public readonly ModFaultTracker Faults;
            public readonly ModBubbleAdapter BubbleService;
            public readonly Dictionary<ushort, Action<ModPacketContext, ModPayloadReader>> ReliableHandlers = new Dictionary<ushort, Action<ModPacketContext, ModPayloadReader>>();
            public readonly Dictionary<ushort, Action<ModPacketContext, ModPayloadReader>> UnreliableHandlers = new Dictionary<ushort, Action<ModPacketContext, ModPayloadReader>>();
            public readonly Dictionary<ushort, Func<ModPacketContext, ModPayloadReader, byte[]>> RpcHandlers = new Dictionary<ushort, Func<ModPacketContext, ModPayloadReader, byte[]>>();
            public readonly Dictionary<ModMediaKind, Action<ModStreamReceivedContext>> StreamHandlers = new Dictionary<ModMediaKind, Action<ModStreamReceivedContext>>();
            public readonly Dictionary<ModStateCacheKey, CachedStateValue> StateCache = new Dictionary<ModStateCacheKey, CachedStateValue>();
            public readonly Dictionary<Guid, LinkedListNode<Guid>> UncertainSavedKeys = new Dictionary<Guid, LinkedListNode<Guid>>();
            public readonly LinkedList<Guid> UncertainSavedKeyOrder = new LinkedList<Guid>();
            public string UncertainSavedKeysWorldId = "";
            public readonly Dictionary<Guid, SoloSavedReceipt> SoloSavedReceipts = new Dictionary<Guid, SoloSavedReceipt>();
            public readonly LinkedList<Guid> SoloSavedReceiptOrder = new LinkedList<Guid>();
            public uint SoloRevisionSeq;
            public ModInputCaptureFlags InputCaptureFlags;
            public int ConsumedEscapeFrame = -1;

            private readonly ModAuthorityView _authorityView;
            private readonly ModNetChannelImpl _netChannel;
            private readonly ModStateClientImpl _stateClient;
            private readonly ModStreamServiceImpl _streamService;
            private readonly ModInputServiceImpl _inputService;
            internal readonly ModDiagnosticHistory DiagnosticHistory = new ModDiagnosticHistory();
            internal readonly ModScopeService ScopeService;
            internal readonly ModStateBindingCore StateBindings;
            internal readonly ModWorldOperationsPort WorldOperationsPort;
            internal readonly ModWorldOperationsClient WorldOperations;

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
                ScopeService = new ModScopeService(modId, ModGuid, new ModScopePort(this));
                StateBindings = new ModStateBindingCore(new ModStateBindingPort(this), CurrentBindingClockCut, DiagnosticHistory);
                ScopeService.AuthorityChanged += StateBindings.OnAuthorityChanged;
                WorldOperationsPort = new ModWorldOperationsPort(this);
                WorldOperations = new ModWorldOperationsClient(WorldOperationsPort, DiagnosticHistory);
            }

            public string ModGuid { get; }
            public uint ModId { get; }
            public ushort SchemaVersion { get; }

            public IModAuthorityView Authority => _authorityView;
            public IModNetChannel Net => _netChannel;
            public IModStateClient State => _stateClient;
            public IModEntityService Entities => SharedEntityService;
            public IDisposable WatchVesselBodies(Action<ushort, Guid, int, bool, Transform> onAttached,
                Action<ushort, Guid> onDetached = null, int prefabIndex = 0)
                => VesselBodyWatches.Subscribe(Faults, onAttached, onDetached, prefabIndex);
            public IModCoordService Coords => SharedCoordService;
            public IModBubbleService Bubbles => BubbleService;
            public IModStreamService Streams => _streamService;
            public IModInputService Input => _inputService;
            public IModScopeService Scopes => ScopeService;
            public IModWorldOperations World => WorldOperations;

            public event Action<ModSessionStartedContext> SessionStarted;
            public event Action<ModSessionEndedContext> SessionEnded;
            public event Action<VesselSimAcquiredContext> VesselSimulationAcquired;
            public event Action<VesselSimReleasedContext> VesselSimulationReleased;
            public event Action<VesselPrewarmContext> VesselPrewarmed;
            public event Action<ModBubbleAuthorityChangedContext> BubbleAuthorityChanged;
            public event Action<uint> PeerJoinedSession;
            public event Action<uint> PeerLeftSession;
            public event Action<uint> PeerJoinedBubble;
            public event Action<uint> PeerLeftBubble;
            public event Action<uint, int, GameObject> ItemRegistered;
            public event Action<uint> ItemDespawned;
            public event Action<float> NetworkTick;
            public event Action<float> NetworkLateTick;

            internal bool HasItemRegisteredSubscribers => ItemRegistered != null;
            internal bool HasItemDespawnedSubscribers => ItemDespawned != null;

            public bool HasActiveRemotePeer
            {
                get
                {
                    lock (Sync)
                        return Endpoints.HasActiveRemotePeer(ModId, SchemaVersion, CurrentLocalNetId());
                }
            }

            public bool HasServerEndpoint
            {
                get
                {
                    lock (Sync)
                        return Endpoints.HasServerEndpoint(ModId);
                }
            }

            public ushort ServerEndpointSchemaVersion
            {
                get
                {
                    lock (Sync)
                        return Endpoints.GetServerEndpointSchemaVersion(ModId);
                }
            }

            public bool IsPeerCompatible(uint peerNetId)
            {
                if (peerNetId == 0u) return false;
                lock (Sync)
                    return Endpoints.IsPeerCompatible(ModId, SchemaVersion, peerNetId);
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

            internal void EmitBubbleAuthorityChanged(ModBubbleAuthorityChangedContext ctx)
            {
                var cb = BubbleAuthorityChanged;
                if (cb != null) Faults.ExecuteGuarded("BubbleAuthorityChanged", NowMs(), () => cb(ctx));
            }

            internal void EmitPeerJoinedSession(uint netId)
            {
                var cb = PeerJoinedSession;
                if (cb != null) Faults.ExecuteGuarded("PeerJoinedSession", NowMs(), () => cb(netId));
            }

            internal void EmitPeerLeftSession(uint netId)
            {
                var cb = PeerLeftSession;
                if (cb != null) Faults.ExecuteGuarded("PeerLeftSession", NowMs(), () => cb(netId));
            }

            internal void EmitPeerJoinedBubble(uint netId)
            {
                var cb = PeerJoinedBubble;
                if (cb != null) Faults.ExecuteGuarded("PeerJoinedBubble", NowMs(), () => cb(netId));
            }

            internal void EmitPeerLeftBubble(uint netId)
            {
                var cb = PeerLeftBubble;
                if (cb != null) Faults.ExecuteGuarded("PeerLeftBubble", NowMs(), () => cb(netId));
            }

            internal void EmitItemRegistered(uint itemId, int prefabIndex, GameObject go)
            {
                var cb = ItemRegistered;
                if (cb != null) Faults.ExecuteGuarded("ItemRegistered", NowMs(), () => cb(itemId, prefabIndex, go));
            }

            internal void EmitItemDespawned(uint itemId)
            {
                var cb = ItemDespawned;
                if (cb != null) Faults.ExecuteGuarded("ItemDespawned", NowMs(), () => cb(itemId));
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
            public bool IsBubbleLeader => IsSoloWorld ||
                (TryGetPublishedModWorld(out _, out var world) && world.AuthorityInternal?.IsBubbleLeader == true);
            public bool IsWorldAuthority => IsSoloWorld;
            public int GameDay
            {
                get
                {
                    try { return GameState.day; }
                    catch { return 0; }
                }
            }
            public float TimeOfDay
            {
                get
                {
                    try { return Sun.sun != null ? Sun.sun.localTime : 0f; }
                    catch { return 0f; }
                }
            }
            public bool IsWorldPaused
            {
                get
                {
                    CoopBehaviour coop = CoopBehaviour.Instance;
                    return coop != null && coop.WorldGameplayPaused;
                }
            }
            public bool SimulatesBoat(ushort boatIndex) =>
                IsSoloWorld || (TryGetPublishedModWorld(out _, out var world) && world.AuthorityInternal?.SimulatesBoat(boatIndex) == true);

            public bool CanControlItem(uint itemId)
            {
                if (IsSoloWorld) return true;
                return TryGetPublishedModWorld(out var owner, out var world) && world.AuthorityInternal?.HasBubbleAssignment == true &&
                    owner.Items != null && owner.Items.CanLocalControlItem(itemId);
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

            public void SendRpcToServer(ushort messageId, Action<ModPayloadWriter> write, Action<ModPayloadReader> onResponse, long timeoutMs = 5000L)
                => SendRpcInternal(_owner, ModRoutingTarget.ToWorldServer, messageId, write, onResponse, timeoutMs);

            public void SendRpcToBubbleLeader(ushort messageId, Action<ModPayloadWriter> write, Action<ModPayloadReader> onResponse, long timeoutMs = 5000L)
                => SendRpcInternal(_owner, ModRoutingTarget.ToBubbleLeader, messageId, write, onResponse, timeoutMs);

            public void RegisterRpcHandler(ushort messageId, Func<ModPacketContext, ModPayloadReader, byte[]> handler)
            {
                lock (Sync)
                {
                    if (handler == null) _owner.RpcHandlers.Remove(messageId);
                    else _owner.RpcHandlers[messageId] = handler;
                }
            }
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
                => SubmitTransactionInternal(_owner, Guid.Empty, isSavedKey: false, build, onReceipt);

            public Guid SubmitTransactionWithKey(Guid clientRequestGuid, Action<ModStateTransactionBuilder> build, Action<ModTransactionResult> onReceipt = null)
                => SubmitTransactionInternal(_owner, clientRequestGuid, isSavedKey: true, build, onReceipt);

            public bool QueryTransactionStatus(Guid clientRequestGuid, Action<ModTransactionResult> onStatus)
                => QueryTransactionStatusInternal(_owner, clientRequestGuid, onStatus);

            public bool IsTransactionUncertain(Guid clientRequestGuid)
                => IsTransactionUncertainInternal(_owner, clientRequestGuid);

            public bool AcknowledgeUncertainTransaction(Guid clientRequestGuid)
                => AcknowledgeUncertainTransactionInternal(_owner, clientRequestGuid);

            public void Bind(ModStateScope scope, ushort keyId, ModStateBinding binding) => BindState(_owner, scope, keyId, binding);

            public bool MarkChanged(ModStateKeyRef key, ushort keyId) => _owner.StateBindings.MarkChanged(key, keyId);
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

        private static readonly ModEntityBridge EntityBridge = new ModEntityBridge();
        private static readonly ModEndpointRegistry Endpoints = new ModEndpointRegistry();

        internal static bool TryIdentifyServerBerth(Vector3 pos, out WorldDatabase.StarterPierBerth berth)
        {
            lock (Sync) return Endpoints.TryIdentifyServerBerth(pos, out berth);
        }
        private static readonly PendingModTransactions<PendingTxEntry> PendingTransactions =
            new PendingModTransactions<PendingTxEntry>();
        private static readonly Dictionary<uint, PendingRpcEntry> PendingRpcs = new Dictionary<uint, PendingRpcEntry>();
        private static uint _nextRpcCorrId = 1u;
        private static readonly HashSet<uint> ActiveBubblePeers = new HashSet<uint>();
        private static uint _lastNotifiedBubbleId;
        private static uint _lastNotifiedBubbleEpoch;
        private static uint _lastNotifiedLeaderNetId;
        private static bool _lastNotifiedIsLeader;
        private static bool _hasNotifiedBubbleState;
        private static readonly Dictionary<uint, BaselineAssembly> PendingBaselines = new Dictionary<uint, BaselineAssembly>();
        private static readonly Dictionary<ulong, InboundStreamBuffer> InboundStreams = new Dictionary<ulong, InboundStreamBuffer>();
        private static readonly Dictionary<uint, OutboundStreamRecord> OutboundStreams = new Dictionary<uint, OutboundStreamRecord>();
        private static readonly Queue<QueuedCallback> QueuedCallbacks = new Queue<QueuedCallback>();
        // Under Sync, teardown may take ownership of the remaining frame batch while a callback is executing.
        private static Queue<QueuedCallback> ActiveCallbackBatch;

        private static double _pendingJoinElapsedHours;
        private static double _pendingJoinElapsedRealSec;
        private static readonly HashSet<ushort> ActiveSimulatedBoats = new HashSet<ushort>();
        private static readonly Dictionary<ushort, VesselSimAcquiredContext> PendingVesselAcquired = new Dictionary<ushort, VesselSimAcquiredContext>();
        private static readonly Dictionary<ushort, float> PendingHandoverDeadline = new Dictionary<ushort, float>();
        private static readonly Dictionary<ushort, VesselSimAcquiredContext> BufferedHandoverElapsed = new Dictionary<ushort, VesselSimAcquiredContext>();
        private static readonly HashSet<ushort> AcquiredNotifiedBoats = new HashSet<ushort>();

        private static bool _sessionActiveFlag;
        private static bool _sessionStartedEmitted;
        private static bool _teardownInProgress;
        private static string _activeDedicatedWorldId = "";
        private static uint _nextStreamId = 1u;
        private static ModPayloadWriter _pooledWriter;

        // A missing Playing grant during bootstrap, reconnect or unload is not Solo.
        internal static bool IsSoloWorld
        {
            get
            {
                if (_sessionActiveFlag || _teardownInProgress) return false;
                var coop = CoopBehaviour.Instance;
                return coop == null || !coop.HasModMultiplayerWorldContext;
            }
        }

        public static bool IsInSession => CurrentTopology != SessionTopology.Offline;

        private static bool HasStartedModSession => _sessionActiveFlag && _sessionStartedEmitted;

        // A topology announcement and cached assignments can outlive the native gameplay grant.
        // Old and current mod APIs must agree before letting a mod act in the world.
        private static bool TryGetPublishedModWorld(out CoopBehaviour owner, out DedicatedClientSession session)
        {
            owner = CoopBehaviour.Instance;
            session = owner == null ? null : owner.Dedicated;
            return HasStartedModSession && !_teardownInProgress && session?.HasLiveModAuthorityWorld == true &&
                !owner.ClientAwaitingWorldSync;
        }

        private static SessionTopology WorldServerTopology(DedicatedClientState state, bool hosting)
        {
            // Scoped replay temporarily reports Playing to compatibility handlers.
            // Only OnDedicatedCatchUpComplete commits the public Mod API session.
            if (!HasStartedModSession || state != DedicatedClientState.Playing)
                return SessionTopology.Offline;
            return hosting ? SessionTopology.EmbeddedBubble : SessionTopology.Dedicated;
        }

        public static SessionTopology CurrentTopology
        {
            get
            {
                CoopBehaviour coop = CoopBehaviour.Instance;
                return coop != null && coop.IsDedicatedActive
                    ? WorldServerTopology(coop.Dedicated.State, coop.IsBubbleHosting)
                    : SessionTopology.Offline;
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

            if (!Enum.IsDefined(typeof(ModRequirementPolicy), spec.Requirement))
                throw new ArgumentOutOfRangeException(nameof(spec.Requirement), "Undefined mod requirement policy.");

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
                        if (spec.PrefabFingerprint != 0u && modId != ModConsumable.ModId &&
                            !ContentMods.ContainsKey(modId) && !FailedLegacyBindings.Contains(modId) &&
                            !SharedPrefabRegistry.HasLegacyBindings(guid))
                            existing.Spec.PrefabFingerprint = spec.PrefabFingerprint;
                        existing.Spec.Flags = spec.Flags;
                        existing.Spec.SynchronizesItself = spec.SynchronizesItself;
                        ModSyncOwnership.Declare(guid, spec.SynchronizesItself);
                    }
                    return existing;
                }

                if (HandlesById.TryGetValue(modId, out ModHandle collision))
                    throw new InvalidOperationException("ModId CRC-32 collision between '" + guid + "' and '" + collision.ModGuid + "'.");

                if (HandlesByGuid.Count >= HelloExtMsg.MaxClientModApis)
                    throw new InvalidOperationException("Maximum registered mod count reached (" + HelloExtMsg.MaxClientModApis + ").");

                if ((IsInSession || _sessionActiveFlag) && spec.Requirement != ModRequirementPolicy.ClientOptional)
                    throw new InvalidOperationException("Late registration during an active session is allowed only for ClientOptional mods.");
                // The server already granted the built-in adapter for this session.
                if ((IsInSession || _sessionActiveFlag) && spec.SynchronizesItself)
                    throw new InvalidOperationException("Register a self-synchronizing mod before joining a session.");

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
                    SynchronizesItself = spec.SynchronizesItself,
                };

                var handle = new ModHandle(cleanSpec, modId);
                HandlesByGuid[guid] = handle;
                HandlesById[modId] = handle;
                OrderedHandles.Add(handle);
                ModSyncOwnership.Declare(guid, spec.SynchronizesItself);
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

        internal static bool TryResolveVesselId(ushort boatIndex, out Guid vesselId)
        {
            lock (Sync)
                return EntityBridge.TryResolveVesselId(boatIndex, out vesselId);
        }

        internal static ushort ResolveBoatIndex(Guid vesselId, ushort fallbackBoatIndex)
        {
            lock (Sync)
                return EntityBridge.ResolveBoatIndex(vesselId, fallbackBoatIndex);
        }

        internal static ushort[] GetVesselBoatIndices(int prefabIndex)
        {
            lock (Sync)
                return _sessionStartedEmitted && prefabIndex >= 0
                    ? EntityBridge.GetVesselBoatIndices(prefabIndex) : Array.Empty<ushort>();
        }

        internal static bool TryGetVesselInfo(ushort boatIndex, out Guid vesselId, out int prefabIndex, out bool isClone)
        {
            lock (Sync)
                return EntityBridge.TryGetVesselInfo(_sessionStartedEmitted ? boatIndex : BoatLocator.NoBoat,
                    out vesselId, out prefabIndex, out isClone);
        }

        internal static bool TryGetVesselBoatIndex(Guid vesselId, out ushort boatIndex)
        {
            lock (Sync)
            {
                ushort index = EntityBridge.ResolveBoatIndex(vesselId, 0);
                if (_sessionStartedEmitted && EntityBridge.TryGetVesselInfo(index, out Guid current, out _, out _) &&
                    current == vesselId)
                {
                    boatIndex = index;
                    return true;
                }
                boatIndex = BoatLocator.NoBoat;
                return false;
            }
        }

        internal static uint[] GetBubblePeerNetIds()
        {
            lock (Sync)
            {
                if (!_sessionStartedEmitted || ActiveBubblePeers.Count == 0) return Array.Empty<uint>();
                var ids = new uint[ActiveBubblePeers.Count];
                ActiveBubblePeers.CopyTo(ids);
                Array.Sort(ids);
                return ids;
            }
        }

        internal static bool TryGetSessionPlayerId(uint netId, out Guid playerId)
        {
            playerId = Guid.Empty;
            lock (Sync)
                return _sessionStartedEmitted && netId > 1u && Endpoints.TryGetPeerPlayerId(netId, out playerId);
        }

        internal static bool TryResolvePlayerId(uint netId, out Guid playerId)
        {
            if (netId != 0u && netId == CurrentLocalNetId())
            {
                playerId = CurrentLocalPlayerId();
                return playerId != Guid.Empty;
            }
            lock (Sync)
                return Endpoints.TryGetPeerPlayerId(netId, out playerId);
        }

        internal static bool TryResolvePeerName(uint netId, out string name)
        {
            if (netId == 0u)
            {
                name = "";
                return false;
            }
            lock (Sync)
                return Endpoints.TryGetPeerName(netId, out name);
        }

        internal static bool TryGetNetworkTimeMs(out long tickMs)
        {
            var coop = CoopBehaviour.Instance;
            if (coop == null) // Unity's destroyed-object check also applies to the session owner.
            {
                tickMs = 0L;
                return false;
            }
            return TryReadPublishedNetworkTime(coop.Dedicated, coop.SessionClock, out tickMs);
        }

        private static bool TryReadPublishedNetworkTime(DedicatedClientSession client, NetClock clock, out long tickMs)
        {
            tickMs = 0L;
            if (client?.HasPublishedWorldSession != true || !client.IsConnected || clock?.HasSample != true)
                return false;
            tickMs = clock.ServerTick;
            return true;
        }

        internal static bool TryGetNetworkRunTimeMs(out Guid run, out long tickMs)
        {
            var coop = CoopBehaviour.Instance;
            if (coop != null)
                return TryReadPublishedNetworkRunTime(coop.Dedicated, coop.SessionClock, out run, out tickMs);
            run = Guid.Empty; tickMs = 0L;
            return false;
        }

        private static bool TryReadPublishedNetworkRunTime(DedicatedClientSession client, NetClock clock, out Guid run, out long tickMs)
        {
            run = Guid.Empty; tickMs = 0L;
            if (!TryReadPublishedNetworkTime(client, clock, out long sample) || sample < 0 ||
                client.CurrentServerRun == Guid.Empty) return false;
            run = client.CurrentServerRun; tickMs = sample;
            return true;
        }

        internal static double CurrentInterpClockMs()
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null && coop.SessionClock != null)
                return coop.SessionClock.ServerTick;
            return NowMs();
        }

        internal static void SendBubbleControlEnvelope(ModBubbleControlSubType subType, byte[] payload)
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (!IsInSession || coop == null || coop.Dedicated == null || !coop.Dedicated.IsConnected)
                return;
            coop.Dedicated.Send(new BubbleControlEnvelopeMsg
            {
                SubType = (ushort)subType,
                Payload = payload ?? Array.Empty<byte>(),
            }, DeliveryMethod.ReliableOrdered);
        }

    }
}
