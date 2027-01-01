using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using RawCapture = System.Func<byte, ushort, uint, System.Guid, string, byte[]>;
using RawApply = System.Action<byte, ushort, uint, System.Guid, string, byte[], double>;
using RawCanApply = System.Func<byte, ushort, uint, System.Guid, string, bool>;
using DescribeWorldOperation = System.Action<
    System.Action<uint>, System.Action<uint, float?, float?>,
    System.Action<int, ushort, UnityEngine.Vector3, UnityEngine.Quaternion, float>,
    System.Action<int, UnityEngine.Vector3, UnityEngine.Quaternion, float>, System.Action<int, int>,
    System.Action<byte, ushort, uint, System.Guid, string, ushort, byte[], uint, byte>, System.Action<int, ushort, byte[]>,
    System.Action<byte, ushort, uint, System.Guid, string, ushort, byte[], uint, byte>, System.Action<int, ushort, byte[]>>;

namespace SailwindCoop.ModBridge
{
    /// <summary>
    /// Drop-in single-file bridge for third-party Sailwind mods with ZERO compile-time dependency on
    /// SailwindCoop.dll. Uses Reflection + Delegate.CreateDelegate once at initialization, then runs
    /// with zero reflection overhead per frame. When SailwindCoop is not installed, all methods
    /// seamlessly fall back to single-player behavior (local authority = true, state stored in-memory,
    /// packet sends act as safe no-ops).
    ///
    /// Compatible with C# 5.0+ and .NET Framework 4.6 (Unity Mono / net46).
    /// </summary>
    public sealed class CoopModBridge : IDisposable
    {
        public const int RequiredBridgeApiVersion = 1;

        public const byte TopologyOffline = 0;
        // 1 was Classic P2P and stays unused.
        public const byte TopologyEmbeddedBubble = 2;
        public const byte TopologyDedicated = 3;

        public const byte PolicyClientOptional = 0;
        public const byte PolicySessionSymmetric = 1;
        public const byte PolicyWorldCritical = 2;

        public const byte RouteToWorldServer = 0;
        public const byte RouteToBubbleLeader = 1;
        public const byte RouteToBubbleMembers = 2;
        public const byte RouteToAllSessionPeers = 3;
        public const byte RouteToSpecificPlayer = 4;
        public const byte RouteToBoatSimulators = 5;
        public const byte RouteToNearbyPeers = 6;

        public const byte ScopeGlobal = 0;
        public const byte ScopeVessel = 1;
        public const byte ScopeItem = 2;
        public const byte ScopePlayer = 3;
        public const byte ScopeScene = 4;

        public const byte WorldOptional = 0;
        public const byte WorldRequired = 1;
        public const byte WorldInactive = 2;

        public struct StateKey
        {
            public byte Scope;
            public ushort BoatIndex;
            public uint ItemId;
            public Guid PlayerId;
            public string SceneKey;

            public static StateKey Global() { return new StateKey(); }
            public static StateKey Vessel(ushort boat) { return new StateKey { Scope = ScopeVessel, BoatIndex = boat }; }
            public static StateKey Item(uint item) { return new StateKey { Scope = ScopeItem, ItemId = item }; }
            public static StateKey Player(Guid player) { return new StateKey { Scope = ScopePlayer, PlayerId = player }; }
            public static StateKey Scene(string place) { return new StateKey { Scope = ScopeScene, SceneKey = place }; }
        }

        public const byte VisibilityPublic = 0;
        public const byte VisibilityOwnerOnly = 1;
        public const byte VisibilityBubbleOnly = 2;

        public const byte MediaPng = 1;
        public const byte MediaJpeg = 2;
        public const byte MediaWebp = 3;
        public const byte MediaOggVorbis = 4;
        public const byte MediaUtf8Json = 5;
        public const byte MediaRawNonExec = 6;

        public const byte ReceiptApplied = 0;
        public const byte ReceiptDuplicateCached = 1;
        public const byte ReceiptRejected = 2;
        public const byte ReceiptConflict = 3;
        public const byte ReceiptUnknownOrArchived = 4;
        public const byte ReceiptPending = 5;

        public const byte CaptureNone = 0;
        public const byte CaptureTypingText = 1;
        public const byte CaptureSuppressGameplayInput = 2;
        public const byte CaptureConsumedEscape = 4;

        public const uint UiBlockNone = 0u;
        public const uint UiBlockModalOverlay = 1u;
        public const uint UiBlockTypingText = 2u;
        public const uint UiBlockKeybindCapture = 4u;
        public const uint UiBlockWorldGameplayPaused = 8u;
        public const uint UiBlockMoneyHandOffering = 16u;
        public const uint UiBlockOtherModSuppressingInput = 32u;
        public const uint UiBlockWorldMenuOpen = 64u;

        private delegate uint RegisterModDel(string modGuid, string displayName, string modVersion, ushort schemaVersion, byte requirementPolicy, uint configFingerprint);
        private delegate bool SetLifecycleCallbacksDel(
            string modGuid,
            Action<byte, uint, Guid, bool, bool> onSessionStarted,
            Action<string> onSessionEnded,
            Action<ushort, Guid, byte, double, double> onVesselAcquired,
            Action<ushort, Guid, string> onVesselReleased,
            Action<ushort, Guid> onVesselPrewarmed,
            Action<float> onNetworkTick);
        private delegate bool RegisterPacketHandlerDel(string modGuid, ushort messageId, bool reliable, Action<uint, ushort, bool, byte[]> handler);
        private delegate void SendPacketDel(string modGuid, byte routingTarget, ushort messageId, uint targetNetId, ushort scopeRef, bool reliable, byte[] rawPayload);
        private delegate bool TryGetStateDel(string modGuid, byte scope, ushort keyId, ushort boatIndex, uint itemId, Guid playerId, string sceneKey, out byte[] value, out uint revision);
        private delegate bool SetStateDel(string modGuid, byte scope, ushort keyId, ushort boatIndex, uint itemId, Guid playerId, string sceneKey, byte[] value, byte visibility);
        private delegate Guid SubmitSingleCasDel(string modGuid, byte scope, ushort keyId, ushort boatIndex, uint itemId, Guid playerId, string sceneKey, byte[] value, uint expectedRevision, Action<Guid, ulong, byte, uint[], string> onReceipt);
        private delegate bool RegisterStateChangedDel(string modGuid, Action<byte, ushort, ushort, Guid, uint, Guid, string, uint, bool, bool, bool, byte[]> onStateChanged);
        private delegate bool SimulatesBoatDel(string modGuid, ushort boatIndex);
        private delegate bool CanControlItemDel(string modGuid, uint itemId);
        private delegate bool TryGetBoatIndexDel(string modGuid, Transform boatOrChild, out ushort boatIndex);
        private delegate bool TryGetBoatBodyDel(string modGuid, ushort boatIndex, out Transform boatBody);
        private delegate bool TryGetItemIdDel(string modGuid, Component itemOrSaveable, out uint itemId);
        private delegate bool TryGetItemDel(string modGuid, uint itemId, out GameObject itemObject);
        private delegate bool TrySetItemPoseSafeDel(string modGuid, uint itemId, Vector3 worldPos, Quaternion worldRot, bool kinematic);
        private delegate Transform GetLocalPlayerRenderBodyDel(string modGuid);
        private delegate void ToBoatLocalDel(string modGuid, ushort boatIndex, Vector3 worldPos, Quaternion worldRot, out Vector3 localPos, out Quaternion localRot);
        private delegate bool TryToBoatWorldDel(string modGuid, ushort boatIndex, Vector3 localPos, Quaternion localRot, out Vector3 worldPos, out Quaternion worldRot);
        private delegate uint AcquireVesselLinkDel(string modGuid, ushort boatIndexA, ushort boatIndexB, string reason, float ttlSeconds);
        private delegate uint SendMediaStreamDel(string modGuid, uint targetNetId, byte mediaKind, byte[] data);
        private delegate bool RegisterStreamHandlerDel(string modGuid, byte mediaKind, Action<uint, uint, byte, byte[]> handler);
        private delegate bool IsPeerCompatibleDel(string modGuid, uint peerNetId);
        private delegate uint GetLocalNetIdDel(string modGuid);
        private delegate bool TryGetNetworkTimeMsDel(out long tickMs);
        private delegate bool ReadRunClock(out Guid run, out long tickMs);
        private static ReadRunClock _readRunClock;
        private delegate bool TryGetSharedGameHoursDel(out double hours);
        private delegate bool IsWorldAuthorityDel(string modGuid);
        private delegate bool TryGetPlayerRealPosDel(string modGuid, uint netId, out Vector3 realPos, out bool isAvatarPlaced);
        private delegate bool TryGetPlayerNameDel(string modGuid, uint netId, out string playerName);
        private delegate uint[] GetSessionPeerNetIdsDel(string modGuid);
        private delegate uint[] GetTrackedItemIdsDel(string modGuid, int prefabIndex);
        private delegate bool TryGetPlayerIdDel(string modGuid, uint netId, out Guid playerId);
        private delegate void SetInputCaptureDel(string modGuid, byte captureFlags);
        private delegate uint GetExternalUiBlocksDel(string modGuid);
        private delegate void ShowToastDel(string modGuid, string text, float lifetimeSeconds);
        private delegate Camera PickRenderCameraDel(string modGuid);
        private delegate Transform GetLocalBoatDel(string modGuid);
        private delegate bool RegisterKeybindDel(string modGuid, string keybindId, string label, KeyCode defaultKey, bool allowNone, Func<KeyCode> getKey, Action<KeyCode> setKey);
        private delegate bool UnregisterKeybindDel(string modGuid, string keybindId);
        private delegate void NotifyKeybindChangedDel(string modGuid);
        private delegate bool RegisterCustomPrefabsDel(string modGuid, GameObject[] prefabs);
        private delegate bool IsBubbleLeaderDel(string modGuid);
        private delegate uint GetBubbleIdDel(string modGuid);
        private delegate uint GetBubbleEpochDel(string modGuid);
        private delegate Guid GetLocalPlayerIdDel(string modGuid);
        private delegate bool GetGameCalendarDel(out int gameDay, out float timeOfDay, out bool isWorldPaused);
        private delegate void AbortStreamDel(string modGuid, uint streamId);
        private delegate bool TryGetVesselIdDel(string modGuid, ushort boatIndex, out Guid vesselId);
        private delegate ushort[] GetVesselBoatIndicesDel(string modGuid, int prefabIndex);
        private delegate IDisposable WatchVesselBodiesDel(string modGuid, Action<ushort, Guid, int, bool, Transform> onAttached,
            Action<ushort, Guid> onDetached, int prefabIndex);
        private delegate bool TryGetVesselInfoDel(string modGuid, ushort boatIndex, out Guid vesselId, out int prefabIndex, out bool isClone);
        private delegate bool TryGetVesselBoatIndexDel(string modGuid, Guid vesselId, out ushort boatIndex);
        private delegate ushort GetItemSupportBoatDel(string modGuid, uint itemId);
        private delegate Vector3 GetAuthoritativeBoatVelocityDel(string modGuid, ushort boatIndex);
        private delegate void SendRpcDel(string modGuid, byte routingTarget, ushort messageId, byte[] requestPayload, Action<byte[]> onResponse, long timeoutMs);
        private delegate bool RegisterRpcHandlerDel(string modGuid, ushort messageId, Func<uint, ushort, byte[], byte[]> handler);
        private delegate Guid SubmitMultiCasDel(
            string modGuid,
            byte[] scopes,
            ushort[] keyIds,
            ushort[] boatIndices,
            uint[] itemIds,
            Guid[] playerIds,
            string[] sceneKeys,
            byte[][] values,
            uint[] expectedRevisions,
            bool[] checkCas,
            Action<Guid, ulong, byte, uint[], string> onReceipt);
        private delegate Guid SubmitMultiCasWithKeyDel(
            string modGuid,
            Guid clientRequestGuid,
            byte[] scopes,
            ushort[] keyIds,
            ushort[] boatIndices,
            uint[] itemIds,
            Guid[] playerIds,
            string[] sceneKeys,
            byte[][] values,
            uint[] expectedRevisions,
            bool[] checkCas,
            Action<Guid, ulong, byte, uint[], string> onReceipt);
        private delegate bool QueryTransactionStatusDel(
            string modGuid,
            Guid clientRequestGuid,
            Action<Guid, ulong, byte, uint[], string> onStatus);
        private delegate bool TransactionUncertainDel(string modGuid, Guid clientRequestGuid);
        private delegate bool SetExtendedLifecycleCallbacksDel(
            string modGuid,
            Action<uint, uint, uint, bool, bool, string> onBubbleAuthorityChanged,
            Action<uint> onPeerJoinedSession,
            Action<uint> onPeerLeftSession,
            Action<uint> onPeerJoinedBubble,
            Action<uint> onPeerLeftBubble,
            Action<uint, int, GameObject> onItemRegistered,
            Action<uint> onItemDespawned);
        private delegate uint CreateInterpolatorDel(byte space, float bufferSeconds);
        private delegate void PushInterpolatorSnapshotDel(uint handleId, long remoteTickMs, Vector3 pos, Quaternion rot, Vector3 velocity);
        private delegate bool SampleInterpolatorDel(uint handleId, out Vector3 worldPos, out Quaternion worldRot);
        private delegate void BindInterpolatorBoatDel(uint handleId, ushort boatIndex);
        private delegate void DisposeInterpolatorDel(uint handleId);
        private delegate uint ComputeConfigFingerprintDel(string[] keyValues);
        private delegate bool DeclareWorldContentAutoDel(string modGuid, string[] productKeys, int[] boxPrefabs, int[] unitPrefabs, int[] capacities, out uint computedFingerprint);
        private delegate bool RegisterNetworkLateTickDel(string modGuid, Action<float> onLateTick);

        private delegate IDisposable SubscribeBridgeCallbacksDel(
            string modGuid,
            Action<byte, uint, Guid, bool, bool> onSessionStarted,
            Action<string> onSessionEnded,
            Action<ushort, Guid, byte, double, double> onVesselAcquired,
            Action<ushort, Guid, string> onVesselReleased,
            Action<ushort, Guid> onVesselPrewarmed,
            Action<float> onNetworkTick,
            Action<uint, uint, uint, bool, bool, string> onBubbleAuthorityChanged,
            Action<uint> onPeerJoinedSession,
            Action<uint> onPeerLeftSession,
            Action<uint> onPeerJoinedBubble,
            Action<uint> onPeerLeftBubble,
            Action<uint, int, GameObject> onItemRegistered,
            Action<uint> onItemDespawned,
            Action<float> onNetworkLateTick,
            Action<byte, ushort, ushort, Guid, uint, Guid, string, uint, bool, bool, bool, byte[]> onStateChanged);
        private static SubscribeBridgeCallbacksDel _subscribeBridgeCallbacks;
        private IDisposable _constructorSubscription;
        private bool _disposed;

        private static readonly object BindLock = new object();
        private static volatile bool _bindAttempted;
        private static string _bindFailure = "AbiTooOld";
        private delegate string SessionCapabilitiesDel(string modGuid, out string reason, out string version,
            out int protocol, out byte topology, out ushort schema, out uint features);
        private static SessionCapabilitiesDel _sessionCapabilities;
        private static Func<string, uint, string[], int[], int[], int[], bool> _declareWorldContent;
        private delegate bool VesselItemIntentScopeDel(string modGuid, ushort boatIndex, out Guid vesselId,
            out ulong worldEpoch, out uint bubbleId, out uint bubbleEpoch, out uint vesselGeneration);
        private static VesselItemIntentScopeDel _vesselItemIntentScope;
        private static bool _bound;
        private static int _bridgeVersion;
        private static bool _hasBridgeV2;
        private static bool _hasBridgeV3;
        private static bool _hasBridgeV4;
        private delegate bool RequestConsumableDel(string modGuid, string requestId, byte op, uint sourceId,
            int prefabIndex, int expectedAmount, string offerKey, Action<bool, uint, int, string> completed);
        private static RequestConsumableDel _requestConsumable;
        private static Func<string, GameObject[], bool> _registerConsumables;
        private static Func<string, uint, GameObject, bool> _bindConsumable;
        private static Func<string, bool> _consumablesReady;
        private static Func<string, bool> _consumableNetworkGame;

        private static Func<string, string, string, ushort, byte, uint, uint, uint> _registerSelfSynced;
        private static Func<string, byte> _worldStatus;
        private static Func<string, byte, ushort, uint, Guid, string, bool> _isAuthorityFor;
        private static Func<string, bool, bool> _offerWorldExecutor;
        private static Func<string, string, Vector3, IDisposable> _acquireScene;
        private static Func<string, Guid, bool> _isCrewmate;
        private static Func<string, Action<byte, ushort, uint, Guid, string, bool>, bool> _authorityChanged;
        private static Func<string, Action<byte, ushort, uint, Guid, string, bool>, bool> _offAuthorityChanged;
        private static readonly object AuthorityHandlersLock = new object();
        private static readonly Dictionary<string, Dictionary<Action<StateKey, bool>, Action<byte, ushort, uint, Guid, string, bool>>> AuthorityHandlers =
            new Dictionary<string, Dictionary<Action<StateKey, bool>, Action<byte, ushort, uint, Guid, string, bool>>>(StringComparer.OrdinalIgnoreCase);
        private static Func<string, byte, ushort, RawCapture, RawApply, RawCanApply, Action, bool> _bindState, _bindStateAfterWriteClock;
        private static Func<string, ushort, Func<uint, bool>> _openClockOrderedItemView;
        private static Func<string, byte, ushort, Func<ushort, uint, Guid, string, Tuple<byte[], bool>>> _openConfirmedBindingView;
        private static Func<string, byte, ushort, uint, Guid, string, ushort, bool> _markChanged;
        private static bool _hasOpenWorldScopes;
        private static Func<string, bool> _worldOperationAvailable;
        private static Func<string, Guid, DescribeWorldOperation, Action<byte, uint[], string>, bool> _submitWorldOperation;
        private static Func<string, Guid, DescribeWorldOperation, Action<byte, uint[], string>, bool> _retryWorldOperation;
        private static Func<string, Guid, Action<byte, uint[], string>, bool> _queryWorldOperation;

        private static Func<bool> _isInSession;
        private static Func<byte> _getTopology;
        private static RegisterModDel _registerMod;
        private static SetLifecycleCallbacksDel _setLifecycleCallbacks;
        private static RegisterPacketHandlerDel _registerPacketHandler;
        private static SendPacketDel _sendPacket;
        private static TryGetStateDel _tryGetState;
        private static SetStateDel _setState;
        private static SubmitSingleCasDel _submitSingleCas;
        private static RegisterStateChangedDel _registerStateChanged;
        private static SimulatesBoatDel _simulatesBoat;
        private static CanControlItemDel _canControlItem;
        private static TryGetBoatIndexDel _tryGetBoatIndex;
        private static TryGetBoatBodyDel _tryGetBoatBody;
        private static TryGetItemIdDel _tryGetItemId;
        private static TryGetItemDel _tryGetItem;
        private static TrySetItemPoseSafeDel _trySetItemPoseSafe;
        private static GetLocalPlayerRenderBodyDel _getLocalPlayerRenderBody;
        private static Func<Vector3, Vector3> _toRealPos;
        private static Func<Vector3, Vector3> _toLocalPos;
        private static ToBoatLocalDel _toBoatLocal;
        private static TryToBoatWorldDel _tryToBoatWorld;
        private static AcquireVesselLinkDel _acquireVesselLink;
        private static Action<uint> _releaseVesselLink;
        private static SendMediaStreamDel _sendMediaStream;
        private static RegisterStreamHandlerDel _registerStreamHandler;
        private static Action<string, Action> _runGuarded;
        private static IsPeerCompatibleDel _isPeerCompatible;
        private static GetLocalNetIdDel _getLocalNetId;
        private static TryGetNetworkTimeMsDel _tryGetNetworkTimeMs;
        private static TryGetSharedGameHoursDel _tryGetSharedGameHours;
        private static IsWorldAuthorityDel _isWorldAuthority;
        private static TryGetPlayerRealPosDel _tryGetPlayerRealPos;
        private static TryGetPlayerNameDel _tryGetPlayerName;
        private static GetSessionPeerNetIdsDel _getSessionPeerNetIds;
        private static GetSessionPeerNetIdsDel _getBubblePeerNetIds;
        private static GetTrackedItemIdsDel _getTrackedItemIds;
        private static TryGetPlayerIdDel _tryGetPlayerId;
        private static SetInputCaptureDel _setInputCapture;
        private static GetExternalUiBlocksDel _getExternalUiBlocks;
        private static ShowToastDel _showToast;
        private static PickRenderCameraDel _pickRenderCamera;
        private static GetLocalBoatDel _getLocalBoat;
        private static RegisterKeybindDel _registerKeybind;
        private static UnregisterKeybindDel _unregisterKeybind;
        private static NotifyKeybindChangedDel _notifyKeybindChanged;
        private static RegisterCustomPrefabsDel _registerCustomPrefabs;
        private static IsBubbleLeaderDel _isBubbleLeader;
        private static GetBubbleIdDel _getBubbleId;
        private static GetBubbleEpochDel _getBubbleEpoch;
        private static GetLocalPlayerIdDel _getLocalPlayerId;
        private static GetGameCalendarDel _getGameCalendar;
        private static AbortStreamDel _abortStream;
        private static TryGetVesselIdDel _tryGetVesselId;
        private static GetVesselBoatIndicesDel _getVesselBoatIndices;
        private static WatchVesselBodiesDel _watchVesselBodies;
        private static TryGetVesselInfoDel _tryGetVesselInfo;
        private static TryGetVesselBoatIndexDel _tryGetVesselBoatIndex;
        private static GetItemSupportBoatDel _getItemSupportBoat;
        private static GetAuthoritativeBoatVelocityDel _getAuthoritativeBoatVelocity;
        private static SendRpcDel _sendRpc;
        private static RegisterRpcHandlerDel _registerRpcHandler;
        private static SubmitMultiCasDel _submitMultiCas;
        private static SubmitMultiCasWithKeyDel _submitMultiCasWithKey;
        private static QueryTransactionStatusDel _queryTransactionStatus;
        private static TransactionUncertainDel _isTransactionUncertain;
        private static TransactionUncertainDel _acknowledgeUncertainTransaction;
        private static SetExtendedLifecycleCallbacksDel _setExtendedLifecycleCallbacks;
        private static CreateInterpolatorDel _createInterpolator;
        private static PushInterpolatorSnapshotDel _pushInterpolatorSnapshot;
        private static SampleInterpolatorDel _sampleInterpolator;
        private static BindInterpolatorBoatDel _bindInterpolatorBoat;
        private static DisposeInterpolatorDel _disposeInterpolator;
        private static ComputeConfigFingerprintDel _computeConfigFingerprint;
        private static DeclareWorldContentAutoDel _declareWorldContentAuto;
        private static RegisterNetworkLateTickDel _registerNetworkLateTick;

        private struct SoloStateKey : IEquatable<SoloStateKey>
        {
            public byte Scope;
            public ushort KeyId;
            public ushort BoatIndex;
            public uint ItemId;
            public Guid PlayerId;
            public string SceneKey;

            public bool Equals(SoloStateKey other)
            {
                return Scope == other.Scope &&
                       KeyId == other.KeyId &&
                       BoatIndex == other.BoatIndex &&
                       ItemId == other.ItemId &&
                       PlayerId == other.PlayerId &&
                       string.Equals(SceneKey, other.SceneKey, StringComparison.Ordinal);
            }

            public override bool Equals(object obj)
            {
                return obj is SoloStateKey && Equals((SoloStateKey)obj);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = Scope;
                    h = (h * 397) ^ KeyId;
                    h = (h * 397) ^ BoatIndex;
                    h = (h * 397) ^ (int)ItemId;
                    h = (h * 397) ^ PlayerId.GetHashCode();
                    h = (h * 397) ^ (SceneKey != null ? StringComparer.Ordinal.GetHashCode(SceneKey) : 0);
                    return h;
                }
            }
        }

        private sealed class SoloStateEntry
        {
            public byte[] Value;
            public uint Revision;
        }

        private sealed class SoloSavedTxEntry
        {
            public byte[] ParamHash;
            public ulong OperationId;
            public uint[] Revisions;
        }

        private const int MaxSoloSavedReceipts = 256;
        private readonly object _soloLock = new object();
        private readonly Dictionary<SoloStateKey, SoloStateEntry> _soloState = new Dictionary<SoloStateKey, SoloStateEntry>();
        private readonly Dictionary<Guid, SoloSavedTxEntry> _soloSavedReceipts = new Dictionary<Guid, SoloSavedTxEntry>();
        private readonly LinkedList<Guid> _soloSavedReceiptOrder = new LinkedList<Guid>();
        private uint _soloRevSeq = 1u;

        public string ModGuid { get; private set; }
        public uint ModId { get; private set; }

        public event Action<byte, uint, Guid, bool, bool> SessionStarted;
        public event Action<string> SessionEnded;
        public event Action<ushort, Guid, byte, double, double> VesselSimulationAcquired;
        public event Action<ushort, Guid, string> VesselSimulationReleased;
        public event Action<ushort, Guid> VesselPrewarmed;
        public event Action<uint, uint, uint, bool, bool, string> BubbleAuthorityChanged;
        public event Action<uint> PeerJoinedSession;
        public event Action<uint> PeerLeftSession;
        public event Action<uint> PeerJoinedBubble;
        public event Action<uint> PeerLeftBubble;
        public event Action<uint, int, GameObject> ItemRegistered;
        public event Action<uint> ItemDespawned;
        public event Action<float> NetworkTick;
        public event Action<float> NetworkLateTick;
        public event Action<byte, ushort, ushort, Guid, uint, Guid, string, uint, bool, bool, bool, byte[]> StateChanged;

        public CoopModBridge(
            string modGuid,
            string displayName,
            string modVersion,
            ushort schemaVersion = 1,
            byte requirementPolicy = PolicySessionSymmetric,
            uint configFingerprint = 0u)
            : this(modGuid, displayName, modVersion, schemaVersion, requirementPolicy, configFingerprint, 0u) { }

        private CoopModBridge(string modGuid, string displayName, string modVersion,
            ushort schemaVersion, byte requirementPolicy, uint configFingerprint, uint alreadyRegisteredId)
        {
            if (string.IsNullOrEmpty(modGuid))
                throw new ArgumentException("modGuid must not be null or empty.", "modGuid");

            if (requirementPolicy > PolicyWorldCritical)
                throw new ArgumentOutOfRangeException("requirementPolicy", "Undefined mod requirement policy.");

            ModGuid = modGuid.Trim();
            if (EnsureBound())
            {
                ModId = alreadyRegisteredId != 0u ? alreadyRegisteredId :
                    _registerMod(ModGuid, displayName ?? ModGuid, modVersion ?? "1.0.0", schemaVersion, requirementPolicy, configFingerprint);
                if (_subscribeBridgeCallbacks != null)
                {
                    _constructorSubscription = _subscribeBridgeCallbacks(ModGuid, RaiseSessionStarted, RaiseSessionEnded,
                        RaiseVesselAcquired, RaiseVesselReleased, RaiseVesselPrewarmed, RaiseNetworkTick,
                        RaiseBubbleAuthorityChanged, RaisePeerJoinedSession, RaisePeerLeftSession,
                        RaisePeerJoinedBubble, RaisePeerLeftBubble, RaiseItemRegistered, RaiseItemDespawned,
                        RaiseNetworkLateTick, RaiseStateChanged);
                    if (_constructorSubscription == null)
                        throw new InvalidOperationException("Co-op callback subscription rejected for " + ModGuid);
                    return;
                }
                // Older runtimes retain the legacy subscriptions; Dispose silences these events locally.
                _setLifecycleCallbacks(
                    ModGuid,
                    RaiseSessionStarted,
                    RaiseSessionEnded,
                    RaiseVesselAcquired,
                    RaiseVesselReleased,
                    RaiseVesselPrewarmed,
                    RaiseNetworkTick);
                _registerStateChanged(ModGuid, RaiseStateChanged);
                if (_setExtendedLifecycleCallbacks != null)
                {
                    _setExtendedLifecycleCallbacks(
                        ModGuid,
                        RaiseBubbleAuthorityChanged,
                        RaisePeerJoinedSession,
                        RaisePeerLeftSession,
                        RaisePeerJoinedBubble,
                        RaisePeerLeftBubble,
                        RaiseItemRegistered,
                        RaiseItemDespawned);
                }
                if (_registerNetworkLateTick != null)
                    _registerNetworkLateTick(ModGuid, RaiseNetworkLateTick);
            }
        }

        /// <summary>Release this instance's constructor event relays. Does not unregister a mod/schema,
        /// saved keys, packet handlers or separately registered subscriptions. Older runtime bridges cannot
        /// remove the underlying legacy relays, but disposed instances stop raising their public events.</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_constructorSubscription != null)
            {
                _constructorSubscription.Dispose();
                _constructorSubscription = null;
            }
            SessionStarted = null;
            SessionEnded = null;
            VesselSimulationAcquired = null;
            VesselSimulationReleased = null;
            VesselPrewarmed = null;
            BubbleAuthorityChanged = null;
            PeerJoinedSession = null;
            PeerLeftSession = null;
            PeerJoinedBubble = null;
            PeerLeftBubble = null;
            ItemRegistered = null;
            ItemDespawned = null;
            NetworkTick = null;
            NetworkLateTick = null;
            StateChanged = null;
        }

        // Additive extension: the ABI version alone does not imply support on either end.
        public sealed class SessionCapabilities
        {
            public readonly string Status, Reason, CoopVersion;
            public readonly int BridgeVersion, ProtocolVersion;
            public readonly byte Topology;
            public readonly ushort SchemaVersion;
            public readonly bool HasServerEndpoint, HasCompatiblePeer, ConsumablesReady, WorldContentReady;
            public bool IsReady { get { return Status == "Ready"; } }
            public bool CanRunSolo { get { return Status == "MissingCoop" || Status == "Offline"; } }

            internal SessionCapabilities(string status, string reason, string version = "", int protocol = 0,
                byte topology = TopologyOffline, ushort schema = 0, uint features = 0)
            {
                Status = status;
                Reason = reason;
                CoopVersion = version;
                BridgeVersion = _bridgeVersion;
                ProtocolVersion = protocol;
                Topology = topology;
                SchemaVersion = schema;
                HasServerEndpoint = IsReady && (features & 1u) != 0;
                HasCompatiblePeer = IsReady && (features & 2u) != 0;
                ConsumablesReady = IsReady && (features & 4u) != 0;
                WorldContentReady = IsReady && (features & 8u) != 0;
            }
        }

        public SessionCapabilities GetSessionCapabilities()
        {
            return GetSessionCapabilities(ModGuid);
        }

        // A missing method or failed bind is never proof of a solo world.
        public static SessionCapabilities GetSessionCapabilities(string modGuid)
        {
            if (!EnsureBound()) return new SessionCapabilities(_bindFailure, _bindFailure);
            if (_sessionCapabilities == null)
                return new SessionCapabilities("MissingCapability", "DiagnosticsUnavailable");
            try
            {
                string version, reason;
                int protocol;
                byte topology;
                ushort schema;
                uint features;
                string status = _sessionCapabilities(modGuid, out reason, out version, out protocol,
                    out topology, out schema, out features);
                return new SessionCapabilities(status, reason, version, protocol, topology, schema, features);
            }
            catch
            {
                return new SessionCapabilities("MissingCapability", "DiagnosticsFailed");
            }
        }

        // Keep the original constructor's throwing contract for existing integrations.
        public static bool TryCreate(string modGuid, string displayName, string modVersion,
            out CoopModBridge bridge, out SessionCapabilities capabilities, ushort schemaVersion = 1,
            byte requirementPolicy = PolicySessionSymmetric, uint configFingerprint = 0u)
        {
            bridge = null;
            if (!EnsureBound() && _bindFailure != "MissingCoop")
            {
                capabilities = GetSessionCapabilities(modGuid);
                return false;
            }
            try
            {
                bridge = new CoopModBridge(modGuid, displayName, modVersion, schemaVersion, requirementPolicy, configFingerprint);
                capabilities = bridge.GetSessionCapabilities();
                return true;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            capabilities = new SessionCapabilities("RegistrationRejected", "CheckGuidSchemaAndRegistrationTime");
            return false;
        }

        /// <summary>
        /// Capture local Dedicated baseline and vessel scope at input time. True
        /// does not authorize a write; the endpoint still validates scope and revision.
        /// </summary>
        public bool TryGetVesselItemIntentScope(ushort boatIndex, out Guid vesselId, out ulong worldEpoch,
            out uint bubbleId, out uint bubbleEpoch, out uint vesselGeneration)
        {
            vesselId = Guid.Empty;
            worldEpoch = bubbleId = bubbleEpoch = vesselGeneration = 0;
            return EnsureBound() && _vesselItemIntentScope != null &&
                _vesselItemIntentScope(ModGuid, boatIndex, out vesselId, out worldEpoch, out bubbleId, out bubbleEpoch, out vesselGeneration);
        }

        public bool DeclareWorldContent(uint prefabFingerprint, string[] productKeys, int[] boxPrefabs,
            int[] unitPrefabs, int[] capacities)
        {
            return EnsureBound() && _declareWorldContent != null &&
                _declareWorldContent(ModGuid, prefabFingerprint, productKeys, boxPrefabs, unitPrefabs, capacities);
        }

        public bool DeclareWorldContentAuto(string[] productKeys, int[] boxPrefabs,
            int[] unitPrefabs, int[] capacities, out uint computedFingerprint)
        {
            computedFingerprint = 0u;
            return EnsureBound() && _declareWorldContentAuto != null &&
                _declareWorldContentAuto(ModGuid, productKeys, boxPrefabs, unitPrefabs, capacities, out computedFingerprint);
        }

        public static bool IsCoopLoaded
        {
            get { return EnsureBound(); }
        }

        public static int BridgeApiVersion
        {
            get
            {
                EnsureBound();
                return _bridgeVersion;
            }
        }

        public static bool HasBridgeV2
        {
            get
            {
                EnsureBound();
                return _hasBridgeV2;
            }
        }

        public static bool HasBridgeV3
        {
            get
            {
                EnsureBound();
                return _hasBridgeV3;
            }
        }

        public static bool HasBridgeV4
        {
            get
            {
                EnsureBound();
                return _hasBridgeV4;
            }
        }

        // This is an independently detected additive capability, not a v5 claim.
        public static bool HasOpenWorldScopes
        {
            get { return EnsureBound() && _hasOpenWorldScopes; }
        }

        public static bool TryCreateSelfSynced(string modGuid, string displayName, string modVersion,
            ushort schemaVersion, byte requirement, uint configFingerprint, uint prefabFingerprint)
        {
            return HasOpenWorldScopes && _registerSelfSynced(modGuid, displayName, modVersion, schemaVersion,
                requirement, configFingerprint, prefabFingerprint) != 0u;
        }

        // Use this overload when you also need the existing lifecycle or entity helpers.
        // Constructing another regular bridge for the same GUID would redeclare the old adapter policy.
        public static bool TryCreateSelfSynced(string modGuid, string displayName, string modVersion,
            ushort schemaVersion, byte requirement, uint configFingerprint, uint prefabFingerprint, out CoopModBridge bridge)
        {
            bridge = null;
            if (!HasOpenWorldScopes) return false;
            uint id = _registerSelfSynced(modGuid, displayName, modVersion, schemaVersion, requirement, configFingerprint, prefabFingerprint);
            if (id == 0u) return false;
            bridge = new CoopModBridge(modGuid, displayName, modVersion, schemaVersion, requirement, configFingerprint, id);
            return true;
        }

        // A missing method or unknown mod is not permission to change shared state.
        public static byte GetWorldStatus(string modGuid)
        {
            return HasOpenWorldScopes ? _worldStatus(modGuid) : WorldInactive;
        }

        public static bool IsAuthorityFor(string modGuid, StateKey key)
        {
            return HasOpenWorldScopes && _isAuthorityFor(modGuid, key.Scope, key.BoatIndex, key.ItemId, key.PlayerId, key.SceneKey);
        }

        public static bool SetWorldExecutorReady(string modGuid, bool ready)
        {
            return HasOpenWorldScopes && _offerWorldExecutor(modGuid, ready);
        }

        public static IDisposable AcquireScene(string modGuid, string sceneKey, Vector3 localPosition)
        {
            return HasOpenWorldScopes ? _acquireScene(modGuid, sceneKey, localPosition) : null;
        }

        public static bool IsCrewmate(string modGuid, Guid playerId)
        {
            return HasOpenWorldScopes && _isCrewmate(modGuid, playerId);
        }

        private static StateKey StateKeyFromRaw(byte scope, ushort boat, uint item, Guid player, string scene)
        {
            return new StateKey { Scope = scope, BoatIndex = boat, ItemId = item, PlayerId = player, SceneKey = scene };
        }

        // Register once for the mod's lifetime, or pair with OffAuthorityChanged to unsubscribe.
        public static bool OnAuthorityChanged(string modGuid, Action<StateKey, bool> handler)
        {
            if (handler == null || string.IsNullOrEmpty(modGuid) || !HasOpenWorldScopes) return false;
            string key = modGuid.Trim();
            Action<byte, ushort, uint, Guid, string, bool> raw;
            bool created = false;
            lock (AuthorityHandlersLock)
            {
                Dictionary<Action<StateKey, bool>, Action<byte, ushort, uint, Guid, string, bool>> map;
                if (!AuthorityHandlers.TryGetValue(key, out map))
                {
                    map = new Dictionary<Action<StateKey, bool>, Action<byte, ushort, uint, Guid, string, bool>>();
                    AuthorityHandlers[key] = map;
                }
                if (map.ContainsKey(handler)) return true;
                raw = delegate(byte s, ushort b, uint i, Guid p, string k, bool granted)
                {
                    handler(StateKeyFromRaw(s, b, i, p, k), granted);
                };
                map[handler] = raw;
                created = true;
            }
            if (_authorityChanged(key, raw)) return true;
            if (created)
            {
                lock (AuthorityHandlersLock)
                {
                    Dictionary<Action<StateKey, bool>, Action<byte, ushort, uint, Guid, string, bool>> map;
                    if (AuthorityHandlers.TryGetValue(key, out map))
                    {
                        map.Remove(handler);
                        if (map.Count == 0) AuthorityHandlers.Remove(key);
                    }
                }
            }
            return false;
        }

        public static bool OffAuthorityChanged(string modGuid, Action<StateKey, bool> handler)
        {
            if (handler == null || string.IsNullOrEmpty(modGuid) || !HasOpenWorldScopes || _offAuthorityChanged == null) return false;
            string key = modGuid.Trim();
            Action<byte, ushort, uint, Guid, string, bool> raw;
            lock (AuthorityHandlersLock)
            {
                Dictionary<Action<StateKey, bool>, Action<byte, ushort, uint, Guid, string, bool>> map;
                if (!AuthorityHandlers.TryGetValue(key, out map) || !map.TryGetValue(handler, out raw))
                    return false;
                map.Remove(handler);
                if (map.Count == 0) AuthorityHandlers.Remove(key);
            }
            return _offAuthorityChanged(key, raw);
        }

        public static bool BindState(string modGuid, byte scope, ushort keyId, Func<StateKey, byte[]> capture,
            Action<StateKey, byte[], double> apply, Func<StateKey, bool> canApply, Action reset)
        {
            if (!HasOpenWorldScopes) return false;
            return BindStateCore(_bindState, modGuid, scope, keyId, capture, apply, canApply, reset);
        }

        // Same payload and elapsed game hours as BindState. When the state packet arrives first,
        // this key remains pending until the local shared calendar reaches its written timestamp.
        // Returns false if the runtime lacks clock-ordered bindings; never falls back to BindState.
        public static bool BindStateAfterWriteClock(string modGuid, byte scope, ushort keyId, Func<StateKey, byte[]> capture,
            Action<StateKey, byte[], double> apply, Func<StateKey, bool> canApply, Action reset)
        {
            if (!HasOpenWorldScopes) return false;
            return BindStateCore(_bindStateAfterWriteClock, modGuid, scope, keyId, capture, apply, canApply, reset);
        }

        public static bool HasClockOrderedItemView { get { return HasOpenWorldScopes && _bindStateAfterWriteClock != null && _openClockOrderedItemView != null; } }

        // Open once after binding this timer's item key. The view tracks this exact registration:
        // false while the latest stored value is unapplied, after rebinding, or outside a confirmed session.
        public static Func<uint, bool> OpenClockOrderedItemView(string modGuid, ushort keyId)
        {
            return HasClockOrderedItemView ? _openClockOrderedItemView(modGuid, keyId) : null;
        }

        public static bool HasConfirmedBindingView { get { return HasOpenWorldScopes && _openConfirmedBindingView != null; } }

        // Open after SessionStarted on a BindStateAfterWriteClock registration. The reader returns
        // null while unavailable (including a future stamp), otherwise a detached server-observed
        // payload (null: no value observed) and whether a local write is queued/in flight.
        public static Func<StateKey, Tuple<byte[], bool>> OpenConfirmedBindingView(string modGuid, byte scope, ushort keyId)
        {
            if (!HasConfirmedBindingView) return null;
            var raw = _openConfirmedBindingView(modGuid, scope, keyId);
            if (raw == null) return null;
            return k => k.Scope == scope ? raw(k.BoatIndex, k.ItemId, k.PlayerId, k.SceneKey) : null;
        }

        private static bool BindStateCore(Func<string, byte, ushort, RawCapture, RawApply, RawCanApply, Action, bool> bind,
            string modGuid, byte scope, ushort keyId, Func<StateKey, byte[]> capture,
            Action<StateKey, byte[], double> apply, Func<StateKey, bool> canApply, Action reset)
        {
            if (bind == null || capture == null || apply == null) return false;
            return bind(modGuid, scope, keyId,
                (s, b, i, p, k) => capture(StateKeyFromRaw(s, b, i, p, k)),
                (s, b, i, p, k, data, hours) => apply(StateKeyFromRaw(s, b, i, p, k), data, hours),
                canApply == null ? (RawCanApply)null : (s, b, i, p, k) => canApply(StateKeyFromRaw(s, b, i, p, k)), reset);
        }

        public static bool UnbindState(string modGuid, byte scope, ushort keyId)
        {
            return HasOpenWorldScopes && _bindState(modGuid, scope, keyId, null, null, null, null);
        }

        public static bool MarkChanged(string modGuid, StateKey key, ushort keyId)
        {
            return HasOpenWorldScopes && _markChanged(modGuid, key.Scope, key.BoatIndex, key.ItemId, key.PlayerId, key.SceneKey, keyId);
        }


        /// <summary>
        /// Describes one server-authorized action, without changing any local gameplay state.
        /// Prepare and submit on the game thread. Server recipe and scope checks are still required.
        /// </summary>
        public sealed class WorldOperation
        {
            // Bounds for the current additive bridge descriptor. The typed runtime remains the authority
            // on the final wire size, native item revisions, coordinates and recipe eligibility.
            private const int EffectLimit = 16, ValueLimit = 8192, BoundHeaderBytes = 9, BoundValueLimit = ValueLimit - BoundHeaderBytes, ByteBudget = 16384;
            private readonly List<Action<Sinks>> _effects = new List<Action<Sinks>>();
            private readonly HashSet<uint> _sources = new HashSet<uint>();
            private int _consumed, _updated, _created, _states, _stateBytes;
            private bool _charged;

            private struct Sinks
            {
                internal Action<uint> Consume;
                internal Action<uint, float?, float?> Update;
                internal Action<int, ushort, Vector3, Quaternion, float> CreateOnBoat;
                internal Action<int, Vector3, Quaternion, float> CreateOnShore;
                internal Action<int, int> Charge;
                internal Action<byte, ushort, uint, Guid, string, ushort, byte[], uint, byte> PutState;
                internal Action<int, ushort, byte[]> CreatedItemState;
                internal Action<byte, ushort, uint, Guid, string, ushort, byte[], uint, byte> PutBoundState;
                internal Action<int, ushort, byte[]> CreatedItemBoundState;
            }

            public WorldOperation Consume(uint itemId)
            {
                AddSource(itemId, ref _consumed);
                _effects.Add(s => s.Consume(itemId));
                return this;
            }

            public WorldOperation Update(uint itemId, float? amount = null, float? health = null)
            {
                if (!amount.HasValue && !health.HasValue) throw new ArgumentException("Supply an amount or health.");
                AddSource(itemId, ref _updated);
                _effects.Add(s => s.Update(itemId, amount, health));
                return this;
            }

            /// <summary>Returns a zero-based creation index, not a world item ID.</summary>
            public int CreateOnBoat(int prefabIndex, ushort boatIndex, Vector3 boatLocalPos, Quaternion boatLocalRot, float amount = 1f)
            {
                CheckRoom(_created);
                _effects.Add(s => s.CreateOnBoat(prefabIndex, boatIndex, boatLocalPos, boatLocalRot, amount));
                return _created++;
            }

            /// <summary>Uses the current Unity world coordinates. Returns a zero-based creation index.</summary>
            public int CreateOnShore(int prefabIndex, Vector3 localPos, Quaternion localRot, float amount = 1f)
            {
                CheckRoom(_created);
                _effects.Add(s => s.CreateOnShore(prefabIndex, localPos, localRot, amount));
                return _created++;
            }

            public WorldOperation Charge(int currencyRegion, int amount)
            {
                if (_charged) throw new InvalidOperationException("An operation has one wallet charge.");
                if (currencyRegion < 0 || currencyRegion >= 4) throw new ArgumentOutOfRangeException("currencyRegion");
                if (amount <= 0) throw new ArgumentOutOfRangeException("amount");
                _effects.Add(s => s.Charge(currencyRegion, amount));
                _charged = true;
                return this;
            }

            /// <summary>Adds one compare-and-set write; use revision zero for a key that has never been written.</summary>
            public WorldOperation PutState(StateKey key, ushort keyId, byte[] value, uint expectedRevision,
                byte visibility = VisibilityPublic)
            {
                byte[] detached = AddStateValue(value, false);
                _effects.Add(s => s.PutState(key.Scope, key.BoatIndex, key.ItemId, key.PlayerId, key.SceneKey,
                    keyId, detached, expectedRevision, visibility));
                return this;
            }

            /// <summary>
            /// Adds one CAS write wrapped in the BindState timestamp envelope using the confirmed shared world clock.
            /// Safe to target a (scope, keyId) registered with BindState / BindStateAfterWriteClock.
            /// </summary>
            public WorldOperation PutBoundState(StateKey key, ushort keyId, byte[] value, uint expectedRevision,
                byte visibility = VisibilityPublic)
            {
                byte[] detached = AddStateValue(value, true);
                _effects.Add(s => s.PutBoundState(key.Scope, key.BoatIndex, key.ItemId, key.PlayerId, key.SceneKey,
                    keyId, detached, expectedRevision, visibility));
                return this;
            }

            /// <summary>Binds initial raw state to a previously declared creation, in this operation only.</summary>
            public WorldOperation CreatedItemState(int createdIndex, ushort keyId, byte[] value)
            {
                if ((uint)createdIndex >= (uint)_created) throw new ArgumentOutOfRangeException("createdIndex");
                byte[] detached = AddStateValue(value, false);
                _effects.Add(s => s.CreatedItemState(createdIndex, keyId, detached));
                return this;
            }

            /// <summary>
            /// Initializes a newly created item's BindState payload using the confirmed shared world clock.
            /// </summary>
            public WorldOperation CreatedItemBoundState(int createdIndex, ushort keyId, byte[] value)
            {
                if ((uint)createdIndex >= (uint)_created) throw new ArgumentOutOfRangeException("createdIndex");
                byte[] detached = AddStateValue(value, true);
                _effects.Add(s => s.CreatedItemBoundState(createdIndex, keyId, detached));
                return this;
            }

            private void AddSource(uint itemId, ref int count)
            {
                CheckRoom(count);
                if (itemId == 0 || !_sources.Add(itemId)) throw new ArgumentException("Use each existing item ID at most once.");
                ++count;
            }

            private byte[] AddStateValue(byte[] value, bool boundEnvelope)
            {
                CheckRoom(_states);
                int maxLen = boundEnvelope ? BoundValueLimit : ValueLimit;
                int wireLen = value != null ? (value.Length + (boundEnvelope ? BoundHeaderBytes : 0)) : 0;
                if (value == null || value.Length > maxLen || wireLen > ByteBudget - _stateBytes)
                    throw new ArgumentException("Supply a bounded state value.", "value");
                ++_states;
                _stateBytes += wireLen;
                return CloneBytes(value);
            }

            private static void CheckRoom(int count)
            {
                if (count >= EffectLimit) throw new InvalidOperationException("Too many effects of one kind in an operation.");
            }

            internal DescribeWorldOperation Snapshot()
            {
                if (_effects.Count == 0) return null;
                var steps = _effects.ToArray();
                return (consume, update, boat, shore, charge, put, init, putBound, initBound) =>
                {
                    var sinks = new Sinks { Consume = consume, Update = update, CreateOnBoat = boat, CreateOnShore = shore,
                        Charge = charge, PutState = put, CreatedItemState = init, PutBoundState = putBound, CreatedItemBoundState = initBound };
                    for (int i = 0; i < steps.Length; i++) steps[i](sinks);
                };
            }
        }

        /// <summary>Whether this installed Co-op DLL exposes the optional bridge. This is not a world capability.</summary>
        public static bool HasWorldOperations
        {
            get { return EnsureBound() && _worldOperationAvailable != null && _submitWorldOperation != null && _queryWorldOperation != null; }
        }

        /// <summary>Checks the current mod's negotiated live WorldServer write route. Never true in Solo.</summary>
        public static bool IsWorldOperationAvailable(string modGuid)
        {
            return HasWorldOperations && _worldOperationAvailable(modGuid);
        }

        /// <summary>
        /// Attempts one player-authorized handoff. False means it was not queued; true means it may have been sent.
        /// Keep the exact request ID with the world and player profile before sending. After true, never automatically
        /// submit it again or create a new ID on timeout or reconnect: recover its receipt instead.
        /// </summary>
        public static bool SubmitWorldOperation(string modGuid, Guid requestId, WorldOperation operation,
            Action<byte, uint[], string> onResult)
        {
            if (requestId == Guid.Empty || operation == null || onResult == null || !IsWorldOperationAvailable(modGuid))
                return false;
            var describe = operation.Snapshot();
            return describe != null && _submitWorldOperation(modGuid, requestId, describe, onResult);
        }

        /// <summary>Whether the installed Co-op can offer an operation again under its original request ID.</summary>
        public static bool HasWorldOperationRetry
        {
            get { return HasWorldOperations && _retryWorldOperation != null; }
        }

        /// <summary>
        /// Offers the same operation again under its original request ID, when QueryWorldOperation found no receipt.
        /// The server applies an ID at most once and answers a repeat with the original receipt, so this never charges
        /// twice. Describe exactly the saved terms. After a restart of the game always query first: bound state carries
        /// the time of the offer, so a repeat from a new process is a key conflict once the first offer has been applied.
        /// False means nothing was queued. This process does not send other terms under an ID it knows; the rounding of a
        /// shore position after the floating origin moved is not a change of terms.
        /// </summary>
        public static bool RetryWorldOperation(string modGuid, Guid requestId, WorldOperation operation,
            Action<byte, uint[], string> onResult)
        {
            if (requestId == Guid.Empty || operation == null || onResult == null || !HasWorldOperationRetry ||
                !IsWorldOperationAvailable(modGuid)) return false;
            var describe = operation.Snapshot();
            return describe != null && _retryWorldOperation(modGuid, requestId, describe, onResult);
        }

        /// <summary>
        /// True for a result that says this ID already has a receipt for other terms. The operation just offered was not
        /// applied; read the first one with QueryWorldOperation. An older Co-op reports it as an unknown outcome.
        /// </summary>
        public static bool IsWorldOperationKeyConflict(byte status, string message)
        {
            return status == ReceiptUnknownOrArchived && message == "This request ID was used for different terms.";
        }

        /// <summary>
        /// Read only: queries the original request in the same world and player profile, including after reconnecting.
        /// Pending and UnknownOrArchived are not proof that the action never applied.
        /// </summary>
        public static bool QueryWorldOperation(string modGuid, Guid requestId, Action<byte, uint[], string> onResult)
        {
            return requestId != Guid.Empty && onResult != null && HasWorldOperations &&
                _queryWorldOperation(modGuid, requestId, onResult);
        }

        public static bool HasSavedKeyTransactions
        {
            get
            {
                EnsureBound();
                return _submitMultiCasWithKey != null &&
                       _queryTransactionStatus != null &&
                       _isTransactionUncertain != null &&
                       _acknowledgeUncertainTransaction != null;
            }
        }

        public static bool IsInSession
        {
            get { return EnsureBound() && _isInSession(); }
        }

        public static byte Topology
        {
            get { return EnsureBound() ? _getTopology() : TopologyOffline; }
        }

        public bool RegisterPacketHandler(ushort messageId, bool reliable, Action<uint, ushort, bool, byte[]> handler)
        {
            if (handler == null) return false;
            if (!EnsureBound()) return false;
            return _registerPacketHandler(ModGuid, messageId, reliable, handler);
        }

        public void SendPacket(byte routingTarget, ushort messageId, byte[] rawPayload, uint targetNetId = 0u, ushort scopeRef = 0, bool reliable = true)
        {
            if (!EnsureBound()) return;
            _sendPacket(ModGuid, routingTarget, messageId, targetNetId, scopeRef, reliable, rawPayload);
        }

        public bool TryGetState(byte scope, ushort keyId, out byte[] value, out uint revision, ushort boatIndex = 0, uint itemId = 0u, Guid playerId = default(Guid), string sceneKey = "")
        {
            if (EnsureBound())
                return _tryGetState(ModGuid, scope, keyId, boatIndex, itemId, playerId, sceneKey ?? "", out value, out revision);

            if (_bindFailure != "MissingCoop") { value = null; revision = 0u; return false; }
            lock (_soloLock)
            {
                SoloStateEntry entry;
                SoloStateKey key = MakeKey(scope, keyId, boatIndex, itemId, playerId, sceneKey);
                if (_soloState.TryGetValue(key, out entry) && entry.Value != null)
                {
                    value = CloneBytes(entry.Value);
                    revision = entry.Revision;
                    return true;
                }
            }
            value = null;
            revision = 0u;
            return false;
        }

        public bool SetState(byte scope, ushort keyId, byte[] value, ushort boatIndex = 0, uint itemId = 0u, Guid playerId = default(Guid), string sceneKey = "", byte visibility = VisibilityPublic)
        {
            if (EnsureBound())
                return _setState(ModGuid, scope, keyId, boatIndex, itemId, playerId, sceneKey ?? "", value, visibility);

            if (_bindFailure != "MissingCoop") return false;
            uint newRev;
            bool deleted = value == null;
            byte[] copy = deleted ? null : CloneBytes(value);
            lock (_soloLock)
            {
                SoloStateKey key = MakeKey(scope, keyId, boatIndex, itemId, playerId, sceneKey);
                newRev = _soloRevSeq++;
                if (newRev == 0u) newRev = _soloRevSeq++;
                _soloState[key] = new SoloStateEntry { Value = copy, Revision = newRev };
            }
            RaiseStateChanged(scope, keyId, boatIndex, Guid.Empty, itemId, playerId, sceneKey ?? "", newRev, deleted, false, false, copy ?? new byte[0]);
            return true;
        }

        public Guid SubmitSingleCas(
            byte scope,
            ushort keyId,
            byte[] value,
            uint expectedRevision,
            Action<Guid, ulong, byte, uint[], string> onReceipt = null,
            ushort boatIndex = 0,
            uint itemId = 0u,
            Guid playerId = default(Guid),
            string sceneKey = "")
        {
            if (EnsureBound())
                return _submitSingleCas(ModGuid, scope, keyId, boatIndex, itemId, playerId, sceneKey ?? "", value, expectedRevision, onReceipt);

            if (_bindFailure != "MissingCoop")
            {
                if (onReceipt != null) onReceipt(Guid.Empty, 0UL, ReceiptRejected, new uint[0], _bindFailure);
                return Guid.Empty;
            }
            Guid reqId = Guid.NewGuid();
            uint newRev = 0u;
            bool conflict = false;
            bool deleted = value == null;
            byte[] copy = deleted ? null : CloneBytes(value);

            lock (_soloLock)
            {
                SoloStateKey key = MakeKey(scope, keyId, boatIndex, itemId, playerId, sceneKey);
                SoloStateEntry existing;
                uint curRev = (_soloState.TryGetValue(key, out existing) && existing.Value != null) ? existing.Revision : 0u;
                if (curRev != expectedRevision)
                {
                    conflict = true;
                }
                else
                {
                    newRev = _soloRevSeq++;
                    if (newRev == 0u) newRev = _soloRevSeq++;
                    _soloState[key] = new SoloStateEntry { Value = copy, Revision = newRev };
                }
            }

            if (conflict)
            {
                if (onReceipt != null)
                    onReceipt(reqId, 0UL, ReceiptConflict, new uint[0], "Solo CAS revision mismatch.");
                return reqId;
            }

            RaiseStateChanged(scope, keyId, boatIndex, Guid.Empty, itemId, playerId, sceneKey ?? "", newRev, deleted, false, false, copy ?? new byte[0]);
            if (onReceipt != null)
                onReceipt(reqId, newRev, ReceiptApplied, new uint[] { newRev }, "");
            return reqId;
        }

        public bool SimulatesBoat(ushort boatIndex)
        {
            return EnsureBound() ? _simulatesBoat(ModGuid, boatIndex) : _bindFailure == "MissingCoop";
        }

        public bool CanControlItem(uint itemId)
        {
            return EnsureBound() ? _canControlItem(ModGuid, itemId) : _bindFailure == "MissingCoop";
        }

        public bool TryGetBoatIndex(Transform boatOrChild, out ushort boatIndex)
        {
            if (EnsureBound())
                return _tryGetBoatIndex(ModGuid, boatOrChild, out boatIndex);
            boatIndex = ushort.MaxValue;
            return false;
        }

        public bool TryGetBoatBody(ushort boatIndex, out Transform boatBody)
        {
            if (EnsureBound())
                return _tryGetBoatBody(ModGuid, boatIndex, out boatBody);
            boatBody = null;
            return false;
        }

        public bool RegisterConsumables(GameObject[] prefabs)
        {
            return EnsureBound() && _registerConsumables != null && _requestConsumable != null &&
                _bindConsumable != null && _consumablesReady != null && _consumableNetworkGame != null &&
                _registerConsumables(ModGuid, prefabs);
        }

        public bool ConsumablesReady
        {
            get { return IsInSession && _consumablesReady != null && _consumablesReady(ModGuid); }
        }

        public bool IsNetworkWorld
        {
            get
            {
                if (!EnsureBound()) return _bindFailure != "MissingCoop";
                return IsInSession || Topology != TopologyOffline || _consumableNetworkGame == null ||
                    _consumableNetworkGame(ModGuid);
            }
        }

        public bool RequestConsumable(string requestId, byte op, uint sourceId, int prefabIndex,
            int expectedAmount, string offerKey, Action<bool, uint, int, string> completed)
        {
            return ConsumablesReady && _requestConsumable != null &&
                _requestConsumable(ModGuid, requestId, op, sourceId, prefabIndex, expectedAmount, offerKey, completed);
        }

        public bool BindConsumable(uint grantedId, GameObject item)
        {
            return ConsumablesReady && _bindConsumable != null && _bindConsumable(ModGuid, grantedId, item);
        }

        public bool TryGetItemId(Component itemOrSaveable, out uint itemId)
        {
            if (EnsureBound())
                return _tryGetItemId(ModGuid, itemOrSaveable, out itemId);
            itemId = 0u;
            return false;
        }

        public bool TryGetItem(uint itemId, out GameObject itemObject)
        {
            if (EnsureBound())
                return _tryGetItem(ModGuid, itemId, out itemObject);
            itemObject = null;
            return false;
        }

        public bool TrySetItemPoseSafe(uint itemId, Vector3 worldPos, Quaternion worldRot, bool kinematic = false)
        {
            return EnsureBound() && _trySetItemPoseSafe(ModGuid, itemId, worldPos, worldRot, kinematic);
        }

        public Transform GetLocalPlayerRenderBody()
        {
            return EnsureBound() ? _getLocalPlayerRenderBody(ModGuid) : null;
        }

        public static Vector3 ToRealPos(Vector3 localPos)
        {
            return EnsureBound() ? _toRealPos(localPos) : localPos;
        }

        public static Vector3 ToLocalPos(Vector3 realPos)
        {
            return EnsureBound() ? _toLocalPos(realPos) : realPos;
        }

        // The original void method echoes world coordinates when the body is missing.
        // Check the frame first so callers can skip this snapshot on any ABI 1 runtime.
        public bool TryToBoatLocal(ushort boatIndex, Vector3 worldPos, Quaternion worldRot, out Vector3 localPos, out Quaternion localRot)
        {
            Transform body;
            if (boatIndex == 0 || boatIndex == ushort.MaxValue || !TryGetBoatBody(boatIndex, out body))
            {
                localPos = Vector3.zero;
                localRot = Quaternion.identity;
                return false;
            }
            ToBoatLocal(boatIndex, worldPos, worldRot, out localPos, out localRot);
            return true;
        }

        public void ToBoatLocal(ushort boatIndex, Vector3 worldPos, Quaternion worldRot, out Vector3 localPos, out Quaternion localRot)
        {
            if (EnsureBound())
            {
                _toBoatLocal(ModGuid, boatIndex, worldPos, worldRot, out localPos, out localRot);
                return;
            }
            localPos = worldPos;
            localRot = worldRot;
        }

        public bool TryToBoatWorld(ushort boatIndex, Vector3 localPos, Quaternion localRot, out Vector3 worldPos, out Quaternion worldRot)
        {
            if (EnsureBound())
                return _tryToBoatWorld(ModGuid, boatIndex, localPos, localRot, out worldPos, out worldRot);
            worldPos = localPos;
            worldRot = localRot;
            return false;
        }

        public uint AcquireVesselLink(ushort boatIndexA, ushort boatIndexB, string reason, float ttlSeconds = 15f)
        {
            return EnsureBound() ? _acquireVesselLink(ModGuid, boatIndexA, boatIndexB, reason ?? "", ttlSeconds) : 0u;
        }

        public static void ReleaseVesselLink(uint leaseTokenId)
        {
            if (leaseTokenId != 0u && EnsureBound())
                _releaseVesselLink(leaseTokenId);
        }

        public uint SendMediaStream(uint targetNetId, byte mediaKind, byte[] data)
        {
            return EnsureBound() ? _sendMediaStream(ModGuid, targetNetId, mediaKind, data) : 0u;
        }

        public bool RegisterStreamHandler(byte mediaKind, Action<uint, uint, byte, byte[]> handler)
        {
            return handler != null && EnsureBound() && _registerStreamHandler(ModGuid, mediaKind, handler);
        }

        public void RunGuarded(Action body)
        {
            if (body == null) return;
            if (EnsureBound())
            {
                _runGuarded(ModGuid, body);
                return;
            }
            try { body(); }
            catch (Exception) { }
        }

        public bool IsPeerCompatible(uint peerNetId)
        {
            return peerNetId != 0u && EnsureBound() && _isPeerCompatible != null && _isPeerCompatible(ModGuid, peerNetId);
        }

        // Optional on ABI 4. Presence of the getter does not mean this session has received a sample.
        public static bool HasSharedGameHours { get { return EnsureBound() && _tryGetSharedGameHours != null; } }

        /// <summary>Last confirmed global game hours in this WorldServer join. Never reads the native/photo sun.
        /// Returns false/zero in Solo, before publication or its first clock sample, and on older runtimes.</summary>
        public static bool TryGetSharedGameHours(out double hours)
        {
            hours = 0;
            double sample;
            if (!HasSharedGameHours || !_tryGetSharedGameHours(out sample) || !(sample >= 0) || double.IsInfinity(sample))
                return false;
            hours = sample;
            return true;
        }

        /// <summary>Game-thread query for the current sampled WorldServer tick in milliseconds.
        /// Returns false and zero in Solo, on older runtimes, or before the current clock is ready.</summary>
        public static bool TryGetNetworkTimeMs(out long tickMs)
        {
            tickMs = 0L;
            long longSample;
            if (!EnsureBound() || _tryGetNetworkTimeMs == null || !_tryGetNetworkTimeMs(out longSample))
                return false;
            tickMs = longSample;
            return true;
        }

        /// <summary>Sampled uptime for persisted effects. Compare ticks only for identical runs.
        /// Older bridges, provisional joins and Solo return false, Guid.Empty and zero.</summary>
        public static bool TryGetNetworkRunTimeMs(out Guid run, out long tickMs)
        {
            run = Guid.Empty; tickMs = 0L;
            Guid id;
            long tick;
            if (!EnsureBound() || _readRunClock == null || !_readRunClock(out id, out tick) ||
                id == Guid.Empty || tick < 0) return false;
            run = id; tickMs = tick; return true;
        }

        public uint GetLocalNetId()
        {
            return EnsureBound() && _getLocalNetId != null ? _getLocalNetId(ModGuid) : 0u;
        }

        public bool IsWorldAuthority()
        {
            if (!EnsureBound()) return _bindFailure == "MissingCoop";
            if (_isWorldAuthority != null) return _isWorldAuthority(ModGuid);
            // Older bridges may lack the authority query. Hosting, a boat grant
            // or a gap between sessions cannot establish world authority.
            return !_isInSession() && _getTopology() == TopologyOffline && GetSessionCapabilities().CanRunSolo;
        }

        public bool TryGetPlayerRealPos(uint netId, out Vector3 realPos, out bool isAvatarPlaced)
        {
            if (netId != 0u && EnsureBound() && _tryGetPlayerRealPos != null)
                return _tryGetPlayerRealPos(ModGuid, netId, out realPos, out isAvatarPlaced);
            realPos = Vector3.zero;
            isAvatarPlaced = false;
            return false;
        }

        public bool TryGetPlayerName(uint netId, out string playerName)
        {
            if (netId != 0u && EnsureBound() && _tryGetPlayerName != null)
                return _tryGetPlayerName(ModGuid, netId, out playerName);
            playerName = "";
            return false;
        }

        // Optional ABI 1 extension. Availability describes the runtime, not session readiness.
        public static bool HasEntityDiscovery
        {
            get { return EnsureBound() && _getBubblePeerNetIds != null && _getTrackedItemIds != null && _tryGetPlayerId != null; }
        }

        public uint[] GetBubblePeerNetIds()
        {
            return HasEntityDiscovery ? _getBubblePeerNetIds(ModGuid) : new uint[0];
        }

        // Use on the main thread at start or for reconciliation. Zero selects all tracked prefabs.
        public uint[] GetTrackedItemIds(int prefabIndex = 0)
        {
            return HasEntityDiscovery && prefabIndex >= 0 ? _getTrackedItemIds(ModGuid, prefabIndex) : new uint[0];
        }

        public bool TryGetPlayerId(uint netId, out Guid playerId)
        {
            playerId = Guid.Empty;
            return HasEntityDiscovery && _tryGetPlayerId(ModGuid, netId, out playerId);
        }

        public uint[] GetSessionPeerNetIds()
        {
            if (EnsureBound() && _getSessionPeerNetIds != null)
                return _getSessionPeerNetIds(ModGuid) ?? new uint[0];
            return new uint[0];
        }

        public void SetInputCapture(byte captureFlags)
        {
            if (EnsureBound() && _setInputCapture != null)
                _setInputCapture(ModGuid, captureFlags);
        }

        public uint GetExternalUiBlocks()
        {
            return EnsureBound() && _getExternalUiBlocks != null ? _getExternalUiBlocks(ModGuid) : UiBlockNone;
        }

        public void ShowToast(string text, float lifetimeSeconds = 5f)
        {
            if (!string.IsNullOrEmpty(text) && EnsureBound() && _showToast != null)
                _showToast(ModGuid, text, lifetimeSeconds);
        }

        public Camera PickRenderCamera()
        {
            if (EnsureBound() && _pickRenderCamera != null)
                return _pickRenderCamera(ModGuid);
            return Camera.main;
        }

        public Transform GetLocalBoat()
        {
            return EnsureBound() && _getLocalBoat != null ? _getLocalBoat(ModGuid) : null;
        }

        public bool RegisterKeybind(string keybindId, string label, KeyCode defaultKey, bool allowNone, Func<KeyCode> getKey, Action<KeyCode> setKey)
        {
            return EnsureBound() && _registerKeybind != null &&
                   _registerKeybind(ModGuid, keybindId, label, defaultKey, allowNone, getKey, setKey);
        }

        public bool UnregisterKeybind(string keybindId)
        {
            return EnsureBound() && _unregisterKeybind != null &&
                   _unregisterKeybind(ModGuid, keybindId);
        }

        public void NotifyKeybindChanged()
        {
            if (EnsureBound() && _notifyKeybindChanged != null)
                _notifyKeybindChanged(ModGuid);
        }

        // ---- BridgeApiVersion 4 helpers -------------------------------------

        public bool RegisterCustomPrefabs(GameObject[] prefabs)
        {
            return prefabs != null && EnsureBound() && _registerCustomPrefabs != null &&
                   _registerCustomPrefabs(ModGuid, prefabs);
        }

        public bool IsBubbleLeader()
        {
            if (!EnsureBound()) return _bindFailure == "MissingCoop";
            if (_isBubbleLeader != null) return _isBubbleLeader(ModGuid);
            return IsWorldAuthority();
        }

        public uint GetBubbleId()
        {
            return EnsureBound() && _getBubbleId != null ? _getBubbleId(ModGuid) : 0u;
        }

        public uint GetBubbleEpoch()
        {
            return EnsureBound() && _getBubbleEpoch != null ? _getBubbleEpoch(ModGuid) : 0u;
        }

        public Guid GetLocalPlayerId()
        {
            return EnsureBound() && _getLocalPlayerId != null ? _getLocalPlayerId(ModGuid) : Guid.Empty;
        }

        public static bool GetGameCalendar(out int gameDay, out float timeOfDay, out bool isWorldPaused)
        {
            if (EnsureBound() && _getGameCalendar != null)
                return _getGameCalendar(out gameDay, out timeOfDay, out isWorldPaused);
            gameDay = 0;
            timeOfDay = 0f;
            isWorldPaused = false;
            return false;
        }

        public void AbortStream(uint streamId)
        {
            if (streamId != 0u && EnsureBound() && _abortStream != null)
                _abortStream(ModGuid, streamId);
        }

        public static bool HasVesselDiscovery
        {
            get { return EnsureBound() && _getVesselBoatIndices != null && _tryGetVesselInfo != null && _tryGetVesselBoatIndex != null; }
        }

        public static bool HasVesselBodyEvents { get { return EnsureBound() && _watchVesselBodies != null; } }

        // Register once on the Unity thread. The subscription survives reconnects. Dispose on unload.
        // onAttached(slot, vesselId, template, isClone, body) and onDetached(slot, vesselId).
        public IDisposable WatchVesselBodies(Action<ushort, Guid, int, bool, Transform> onAttached,
            Action<ushort, Guid> onDetached = null, int prefabIndex = 0)
        {
            return HasVesselBodyEvents ? _watchVesselBodies(ModGuid, onAttached, onDetached, prefabIndex) : null;
        }

        // The hull template can have multiple instances. A listed vessel need not have a loaded body.
        public ushort[] GetVesselBoatIndices(int prefabIndex = 0)
        {
            return HasVesselDiscovery && prefabIndex >= 0 ? _getVesselBoatIndices(ModGuid, prefabIndex) : new ushort[0];
        }

        public bool TryGetVesselInfo(ushort boatIndex, out Guid vesselId, out int prefabIndex, out bool isClone)
        {
            vesselId = Guid.Empty;
            prefabIndex = 0;
            isClone = false;
            return HasVesselDiscovery && _tryGetVesselInfo(ModGuid, boatIndex, out vesselId, out prefabIndex, out isClone);
        }

        public bool TryGetVesselBoatIndex(Guid vesselId, out ushort boatIndex)
        {
            boatIndex = ushort.MaxValue;
            return HasVesselDiscovery && _tryGetVesselBoatIndex(ModGuid, vesselId, out boatIndex);
        }

        public bool TryGetVesselId(ushort boatIndex, out Guid vesselId)
        {
            if (EnsureBound() && _tryGetVesselId != null)
                return _tryGetVesselId(ModGuid, boatIndex, out vesselId);
            vesselId = Guid.Empty;
            return false;
        }

        public ushort GetItemSupportBoat(uint itemId)
        {
            return EnsureBound() && _getItemSupportBoat != null ? _getItemSupportBoat(ModGuid, itemId) : ushort.MaxValue;
        }

        public Vector3 GetAuthoritativeBoatVelocity(ushort boatIndex)
        {
            return EnsureBound() && _getAuthoritativeBoatVelocity != null
                ? _getAuthoritativeBoatVelocity(ModGuid, boatIndex)
                : Vector3.zero;
        }

        public void SendRpcToServer(ushort messageId, byte[] requestPayload, Action<byte[]> onResponse, long timeoutMs = 5000L)
        {
            if (EnsureBound() && _sendRpc != null)
            {
                _sendRpc(ModGuid, RouteToWorldServer, messageId, requestPayload, onResponse, timeoutMs);
                return;
            }
            if (onResponse != null) onResponse(null);
        }

        public void SendRpcToBubbleLeader(ushort messageId, byte[] requestPayload, Action<byte[]> onResponse, long timeoutMs = 5000L)
        {
            if (EnsureBound() && _sendRpc != null)
            {
                _sendRpc(ModGuid, RouteToBubbleLeader, messageId, requestPayload, onResponse, timeoutMs);
                return;
            }
            if (onResponse != null) onResponse(null);
        }

        public bool RegisterRpcHandler(ushort messageId, Func<uint, ushort, byte[], byte[]> handler)
        {
            return EnsureBound() && _registerRpcHandler != null &&
                   _registerRpcHandler(ModGuid, messageId, handler);
        }

        public Guid SubmitMultiCas(
            byte[] scopes,
            ushort[] keyIds,
            byte[][] values,
            uint[] expectedRevisions,
            bool[] checkCas,
            Action<Guid, ulong, byte, uint[], string> onReceipt = null,
            ushort[] boatIndices = null,
            uint[] itemIds = null,
            Guid[] playerIds = null,
            string[] sceneKeys = null)
        {
            if (EnsureBound())
            {
                if (_submitMultiCas != null)
                {
                    return _submitMultiCas(
                        ModGuid, scopes, keyIds, boatIndices, itemIds, playerIds, sceneKeys,
                        values, expectedRevisions, checkCas, onReceipt);
                }
                if (onReceipt != null)
                    onReceipt(Guid.Empty, 0UL, ReceiptRejected, new uint[0], "MissingCapability");
                return Guid.Empty;
            }
            if (_bindFailure != "MissingCoop")
            {
                if (onReceipt != null)
                    onReceipt(Guid.Empty, 0UL, ReceiptRejected, new uint[0], _bindFailure);
                return Guid.Empty;
            }
            return ExecuteStandaloneSoloMultiCas(
                Guid.NewGuid(), false, scopes, keyIds, boatIndices, itemIds, playerIds, sceneKeys,
                values, expectedRevisions, checkCas, onReceipt);
        }

        public Guid SubmitMultiCasWithKey(
            Guid clientRequestGuid,
            byte[] scopes,
            ushort[] keyIds,
            byte[][] values,
            uint[] expectedRevisions,
            bool[] checkCas,
            Action<Guid, ulong, byte, uint[], string> onReceipt = null,
            ushort[] boatIndices = null,
            uint[] itemIds = null,
            Guid[] playerIds = null,
            string[] sceneKeys = null)
        {
            if (clientRequestGuid == Guid.Empty)
            {
                if (onReceipt != null)
                    onReceipt(Guid.Empty, 0UL, ReceiptRejected, new uint[0], "EmptyClientRequestGuid");
                return Guid.Empty;
            }
            if (EnsureBound())
            {
                if (_submitMultiCasWithKey != null)
                {
                    return _submitMultiCasWithKey(
                        ModGuid, clientRequestGuid, scopes, keyIds, boatIndices, itemIds, playerIds, sceneKeys,
                        values, expectedRevisions, checkCas, onReceipt);
                }
                if (onReceipt != null)
                    onReceipt(clientRequestGuid, 0UL, ReceiptRejected, new uint[0], "MissingCapability");
                return Guid.Empty;
            }
            if (_bindFailure != "MissingCoop")
            {
                if (onReceipt != null)
                    onReceipt(clientRequestGuid, 0UL, ReceiptRejected, new uint[0], _bindFailure);
                return Guid.Empty;
            }
            return ExecuteStandaloneSoloMultiCas(
                clientRequestGuid, true, scopes, keyIds, boatIndices, itemIds, playerIds, sceneKeys,
                values, expectedRevisions, checkCas, onReceipt);
        }

        public bool QueryTransactionStatus(
            Guid clientRequestGuid,
            Action<Guid, ulong, byte, uint[], string> onStatus)
        {
            if (clientRequestGuid == Guid.Empty || onStatus == null)
                return false;
            if (EnsureBound())
            {
                if (_queryTransactionStatus != null)
                    return _queryTransactionStatus(ModGuid, clientRequestGuid, onStatus);
                onStatus(clientRequestGuid, 0UL, ReceiptUnknownOrArchived, new uint[0], "MissingCapability");
                return true;
            }
            if (_bindFailure != "MissingCoop")
            {
                onStatus(clientRequestGuid, 0UL, ReceiptUnknownOrArchived, new uint[0], _bindFailure);
                return true;
            }
            ulong foundOp = 0UL;
            uint[] foundRevs = null;
            lock (_soloLock)
            {
                SoloSavedTxEntry saved;
                if (_soloSavedReceipts.TryGetValue(clientRequestGuid, out saved))
                {
                    foundOp = saved.OperationId;
                    foundRevs = CloneUints(saved.Revisions);
                }
            }
            if (foundRevs != null)
                onStatus(clientRequestGuid, foundOp, ReceiptDuplicateCached, foundRevs, "");
            else
                onStatus(clientRequestGuid, 0UL, ReceiptUnknownOrArchived, new uint[0], "Transaction receipt not found or archived.");
            return true;
        }

        private static uint[] CloneUints(uint[] src)
        {
            if (src == null || src.Length == 0) return new uint[0];
            uint[] copy = new uint[src.Length];
            Buffer.BlockCopy(src, 0, copy, 0, src.Length * 4);
            return copy;
        }

        private static bool HashEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private static byte[] ComputeStandaloneMultiCasHash(
            byte[] scopes,
            ushort[] keyIds,
            ushort[] boatIndices,
            uint[] itemIds,
            Guid[] playerIds,
            string[] sceneKeys,
            byte[][] values,
            uint[] expectedRevisions,
            bool[] checkCas)
        {
            using (System.IO.MemoryStream ms = new System.IO.MemoryStream())
            using (System.IO.BinaryWriter bw = new System.IO.BinaryWriter(ms, System.Text.Encoding.UTF8))
            {
                bw.Write(scopes.Length);
                for (int i = 0; i < scopes.Length; i++)
                {
                    byte sc = scopes[i];
                    ushort boat = boatIndices != null && i < boatIndices.Length ? boatIndices[i] : (ushort)0;
                    uint item = itemIds != null && i < itemIds.Length ? itemIds[i] : 0u;
                    Guid pid = playerIds != null && i < playerIds.Length ? playerIds[i] : Guid.Empty;
                    string scene = sceneKeys != null && i < sceneKeys.Length ? (sceneKeys[i] ?? "") : "";
                    byte[] val = values != null && i < values.Length ? values[i] : null;
                    bool doCas = checkCas != null && i < checkCas.Length && checkCas[i];
                    uint expRev = doCas && expectedRevisions != null && i < expectedRevisions.Length ? expectedRevisions[i] : 0u;
                    bw.Write(sc);
                    bw.Write(keyIds[i]);
                    bw.Write(sc == ScopeVessel ? boat : (ushort)0);
                    bw.Write(sc == ScopeItem ? item : 0u);
                    bw.Write((sc == ScopePlayer ? pid : Guid.Empty).ToByteArray());
                    bw.Write(sc == ScopeScene ? scene : "");
                    bw.Write(doCas);
                    bw.Write(expRev);
                    bw.Write(val == null);
                    if (val != null)
                    {
                        bw.Write(val.Length);
                        if (val.Length > 0) bw.Write(val, 0, val.Length);
                    }
                }
                bw.Flush();
                using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
                    return sha.ComputeHash(ms.GetBuffer(), 0, (int)ms.Length);
            }
        }

        private Guid ExecuteStandaloneSoloMultiCas(
            Guid reqGuid,
            bool isSavedKey,
            byte[] scopes,
            ushort[] keyIds,
            ushort[] boatIndices,
            uint[] itemIds,
            Guid[] playerIds,
            string[] sceneKeys,
            byte[][] values,
            uint[] expectedRevisions,
            bool[] checkCas,
            Action<Guid, ulong, byte, uint[], string> onReceipt)
        {
            if (scopes == null || keyIds == null || scopes.Length == 0 || scopes.Length != keyIds.Length || scopes.Length > 16)
            {
                if (onReceipt != null)
                    onReceipt(reqGuid, 0UL, ReceiptRejected, new uint[0], "Invalid transaction arguments.");
                return Guid.Empty;
            }
            int n = scopes.Length;
            for (int i = 0; i < n; i++)
            {
                byte sc = scopes[i];
                if (sc > ScopeScene)
                {
                    if (onReceipt != null)
                        onReceipt(reqGuid, 0UL, ReceiptRejected, new uint[0], "Invalid ModStateScope.");
                    return Guid.Empty;
                }
                byte[] val = values != null && i < values.Length ? values[i] : null;
                if (val != null && val.Length > 8192)
                {
                    if (onReceipt != null)
                        onReceipt(reqGuid, 0UL, ReceiptRejected, new uint[0], "Value exceeds 8192 bytes.");
                    return Guid.Empty;
                }
            }

            byte[] reqHash = isSavedKey
                ? ComputeStandaloneMultiCasHash(scopes, keyIds, boatIndices, itemIds, playerIds, sceneKeys, values, expectedRevisions, checkCas)
                : null;
            byte status = ReceiptApplied;
            ulong opId = 0UL;
            uint[] resultRevs = new uint[n];
            string errMsg = "";
            List<Action> stateEvents = new List<Action>();

            lock (_soloLock)
            {
                SoloSavedTxEntry existingSaved;
                if (isSavedKey && _soloSavedReceipts.TryGetValue(reqGuid, out existingSaved))
                {
                    if (HashEquals(existingSaved.ParamHash, reqHash))
                    {
                        status = ReceiptDuplicateCached;
                        opId = existingSaved.OperationId;
                        resultRevs = CloneUints(existingSaved.Revisions);
                    }
                    else
                    {
                        status = ReceiptConflict;
                        resultRevs = new uint[0];
                        errMsg = "Idempotency key reused with different transaction parameters.";
                    }
                }
                else
                {
                    Dictionary<SoloStateKey, uint> stagedRevs = new Dictionary<SoloStateKey, uint>();
                    uint stagedHw = _soloRevSeq;
                    bool conflict = false;
                    for (int i = 0; i < n; i++)
                    {
                        ushort boat = boatIndices != null && i < boatIndices.Length ? boatIndices[i] : (ushort)0;
                        uint item = itemIds != null && i < itemIds.Length ? itemIds[i] : 0u;
                        Guid pid = playerIds != null && i < playerIds.Length ? playerIds[i] : Guid.Empty;
                        string scene = sceneKeys != null && i < sceneKeys.Length ? (sceneKeys[i] ?? "") : "";
                        SoloStateKey key = MakeKey(scopes[i], keyIds[i], boat, item, pid, scene);
                        uint curRev;
                        if (!stagedRevs.TryGetValue(key, out curRev))
                        {
                            SoloStateEntry cur;
                            curRev = (_soloState.TryGetValue(key, out cur) && cur.Value != null) ? cur.Revision : 0u;
                        }
                        bool doCas = checkCas != null && i < checkCas.Length && checkCas[i];
                        uint expRev = expectedRevisions != null && i < expectedRevisions.Length ? expectedRevisions[i] : 0u;
                        if (doCas && curRev != expRev)
                        {
                            conflict = true;
                            break;
                        }
                        uint nextStaged = (stagedHw > curRev ? stagedHw : curRev) + 1u;
                        if (nextStaged == 0u) nextStaged = 1u;
                        stagedHw = nextStaged;
                        stagedRevs[key] = nextStaged;
                    }

                    if (conflict)
                    {
                        status = ReceiptConflict;
                        errMsg = "Solo CAS revision mismatch.";
                        for (int r = 0; r < n; r++)
                        {
                            ushort boat = boatIndices != null && r < boatIndices.Length ? boatIndices[r] : (ushort)0;
                            uint item = itemIds != null && r < itemIds.Length ? itemIds[r] : 0u;
                            Guid pid = playerIds != null && r < playerIds.Length ? playerIds[r] : Guid.Empty;
                            string scene = sceneKeys != null && r < sceneKeys.Length ? (sceneKeys[r] ?? "") : "";
                            SoloStateKey rk = MakeKey(scopes[r], keyIds[r], boat, item, pid, scene);
                            SoloStateEntry cur;
                            resultRevs[r] = (_soloState.TryGetValue(rk, out cur) && cur.Value != null) ? cur.Revision : 0u;
                        }
                    }
                    else
                    {
                        for (int i = 0; i < n; i++)
                        {
                            byte sc = scopes[i];
                            ushort kid = keyIds[i];
                            ushort boat = boatIndices != null && i < boatIndices.Length ? boatIndices[i] : (ushort)0;
                            uint item = itemIds != null && i < itemIds.Length ? itemIds[i] : 0u;
                            Guid pid = playerIds != null && i < playerIds.Length ? playerIds[i] : Guid.Empty;
                            string scene = sceneKeys != null && i < sceneKeys.Length ? (sceneKeys[i] ?? "") : "";
                            byte[] val = values != null && i < values.Length ? values[i] : null;
                            bool deleted = val == null;
                            byte[] copy = deleted ? null : CloneBytes(val);
                            SoloStateKey key = MakeKey(sc, kid, boat, item, pid, scene);
                            SoloStateEntry cur;
                            uint curRev = (_soloState.TryGetValue(key, out cur) && cur.Value != null) ? cur.Revision : 0u;
                            uint nextRev = (_soloRevSeq > curRev ? _soloRevSeq : curRev) + 1u;
                            if (nextRev == 0u) nextRev = 1u;
                            _soloRevSeq = nextRev;
                            _soloState[key] = new SoloStateEntry { Value = copy, Revision = nextRev };
                            resultRevs[i] = nextRev;
                            byte[] evVal = deleted ? new byte[0] : CloneBytes(copy);
                            stateEvents.Add(delegate
                            {
                                Action<byte, ushort, ushort, Guid, uint, Guid, string, uint, bool, bool, bool, byte[]> ev = StateChanged;
                                if (ev != null)
                                    ev(sc, kid, boat, Guid.Empty, item, pid, scene, nextRev, deleted, false, false, evVal);
                            });
                        }
                        opId = resultRevs.Length > 0 ? (ulong)resultRevs[resultRevs.Length - 1] : 0UL;
                        if (isSavedKey)
                        {
                            _soloSavedReceipts[reqGuid] = new SoloSavedTxEntry
                            {
                                ParamHash = reqHash,
                                OperationId = opId,
                                Revisions = CloneUints(resultRevs),
                            };
                            _soloSavedReceiptOrder.AddLast(reqGuid);
                            while (_soloSavedReceipts.Count > MaxSoloSavedReceipts && _soloSavedReceiptOrder.First != null)
                            {
                                Guid oldest = _soloSavedReceiptOrder.First.Value;
                                _soloSavedReceiptOrder.RemoveFirst();
                                _soloSavedReceipts.Remove(oldest);
                            }
                        }
                    }
                }
            }

            for (int i = 0; i < stateEvents.Count; i++)
                stateEvents[i]();

            if (onReceipt != null)
                onReceipt(reqGuid, opId, status, CloneUints(resultRevs), errMsg);
            return reqGuid;
        }

        public bool IsTransactionUncertain(Guid clientRequestGuid)
        {
            if (clientRequestGuid == Guid.Empty) return false;
            return EnsureBound() && _isTransactionUncertain != null && _isTransactionUncertain(ModGuid, clientRequestGuid);
        }

        public bool AcknowledgeUncertainTransaction(Guid clientRequestGuid)
        {
            if (clientRequestGuid == Guid.Empty) return false;
            return EnsureBound() && _acknowledgeUncertainTransaction != null && _acknowledgeUncertainTransaction(ModGuid, clientRequestGuid);
        }

        public static uint CreateInterpolator(byte space, float bufferSeconds = 0.10f)
        {
            return EnsureBound() && _createInterpolator != null ? _createInterpolator(space, bufferSeconds) : 0u;
        }

        public static void PushInterpolatorSnapshot(uint handleId, long remoteTickMs, Vector3 pos, Quaternion rot, Vector3 velocity = default(Vector3))
        {
            if (handleId != 0u && EnsureBound() && _pushInterpolatorSnapshot != null)
                _pushInterpolatorSnapshot(handleId, remoteTickMs, pos, rot, velocity);
        }

        public static bool SampleInterpolator(uint handleId, out Vector3 worldPos, out Quaternion worldRot)
        {
            if (handleId != 0u && EnsureBound() && _sampleInterpolator != null)
                return _sampleInterpolator(handleId, out worldPos, out worldRot);
            worldPos = Vector3.zero;
            worldRot = Quaternion.identity;
            return false;
        }

        public static void BindInterpolatorBoat(uint handleId, ushort boatIndex)
        {
            if (handleId != 0u && EnsureBound() && _bindInterpolatorBoat != null)
                _bindInterpolatorBoat(handleId, boatIndex);
        }

        public static void DisposeInterpolator(uint handleId)
        {
            if (handleId != 0u && EnsureBound() && _disposeInterpolator != null)
                _disposeInterpolator(handleId);
        }

        public static uint ComputeConfigFingerprint(params string[] keyValues)
        {
            if (EnsureBound() && _computeConfigFingerprint != null)
                return _computeConfigFingerprint(keyValues);
            unchecked
            {
                uint hash = 2166136261u;
                if (keyValues != null)
                {
                    for (int i = 0; i < keyValues.Length; i++)
                    {
                        string s = keyValues[i] ?? "";
                        for (int c = 0; c < s.Length; c++)
                        {
                            hash ^= s[c];
                            hash *= 16777619u;
                        }
                        hash ^= 0x1Fu;
                        hash *= 16777619u;
                    }
                }
                return hash == 0u ? 1u : hash;
            }
        }

        private void RaiseSessionStarted(byte topology, uint localNetId, Guid localPlayerId, bool isBubbleLeader, bool isWorldAuthority)
        {
            if (_disposed) return;
            Action<byte, uint, Guid, bool, bool> cb = SessionStarted;
            if (cb != null) cb(topology, localNetId, localPlayerId, isBubbleLeader, isWorldAuthority);
        }

        private void RaiseSessionEnded(string reason)
        {
            if (_disposed) return;
            Action<string> cb = SessionEnded;
            if (cb != null) cb(reason);
        }

        private void RaiseVesselAcquired(ushort boatIndex, Guid vesselId, byte reason, double elapsedHours, double elapsedRealSec)
        {
            if (_disposed) return;
            Action<ushort, Guid, byte, double, double> cb = VesselSimulationAcquired;
            if (cb != null) cb(boatIndex, vesselId, reason, elapsedHours, elapsedRealSec);
        }

        private void RaiseVesselReleased(ushort boatIndex, Guid vesselId, string reason)
        {
            if (_disposed) return;
            Action<ushort, Guid, string> cb = VesselSimulationReleased;
            if (cb != null) cb(boatIndex, vesselId, reason);
        }

        private void RaiseVesselPrewarmed(ushort boatIndex, Guid vesselId)
        {
            if (_disposed) return;
            Action<ushort, Guid> cb = VesselPrewarmed;
            if (cb != null) cb(boatIndex, vesselId);
        }

        private void RaiseBubbleAuthorityChanged(uint bubbleId, uint bubbleEpoch, uint leaderNetId, bool isBubbleLeader, bool wasBubbleLeader, string reason)
        {
            if (_disposed) return;
            Action<uint, uint, uint, bool, bool, string> cb = BubbleAuthorityChanged;
            if (cb != null) cb(bubbleId, bubbleEpoch, leaderNetId, isBubbleLeader, wasBubbleLeader, reason);
        }

        private void RaisePeerJoinedSession(uint netId)
        {
            if (_disposed) return;
            Action<uint> cb = PeerJoinedSession;
            if (cb != null) cb(netId);
        }

        private void RaisePeerLeftSession(uint netId)
        {
            if (_disposed) return;
            Action<uint> cb = PeerLeftSession;
            if (cb != null) cb(netId);
        }

        private void RaisePeerJoinedBubble(uint netId)
        {
            if (_disposed) return;
            Action<uint> cb = PeerJoinedBubble;
            if (cb != null) cb(netId);
        }

        private void RaisePeerLeftBubble(uint netId)
        {
            if (_disposed) return;
            Action<uint> cb = PeerLeftBubble;
            if (cb != null) cb(netId);
        }

        private void RaiseItemRegistered(uint itemId, int prefabIndex, GameObject itemObj)
        {
            if (_disposed) return;
            Action<uint, int, GameObject> cb = ItemRegistered;
            if (cb != null) cb(itemId, prefabIndex, itemObj);
        }

        private void RaiseItemDespawned(uint itemId)
        {
            if (_disposed) return;
            Action<uint> cb = ItemDespawned;
            if (cb != null) cb(itemId);
        }

        private void RaiseNetworkTick(float dt)
        {
            if (_disposed) return;
            Action<float> cb = NetworkTick;
            if (cb != null) cb(dt);
        }

        private void RaiseNetworkLateTick(float dt)
        {
            if (_disposed) return;
            Action<float> cb = NetworkLateTick;
            if (cb != null) cb(dt);
        }

        private void RaiseStateChanged(
            byte scope,
            ushort keyId,
            ushort boatIndex,
            Guid vesselId,
            uint itemId,
            Guid playerId,
            string sceneKey,
            uint revision,
            bool deleted,
            bool fromServerPlugin,
            bool isBaseline,
            byte[] value)
        {
            if (_disposed) return;
            Action<byte, ushort, ushort, Guid, uint, Guid, string, uint, bool, bool, bool, byte[]> cb = StateChanged;
            if (cb != null)
                cb(scope, keyId, boatIndex, vesselId, itemId, playerId, sceneKey, revision, deleted, fromServerPlugin, isBaseline, value);
        }

        private static SoloStateKey MakeKey(byte scope, ushort keyId, ushort boatIndex, uint itemId, Guid playerId, string sceneKey)
        {
            return new SoloStateKey
            {
                Scope = scope,
                KeyId = keyId,
                BoatIndex = boatIndex,
                ItemId = itemId,
                PlayerId = playerId,
                SceneKey = sceneKey ?? "",
            };
        }

        private static byte[] CloneBytes(byte[] src)
        {
            if (src == null || src.Length == 0) return new byte[0];
            byte[] copy = new byte[src.Length];
            Buffer.BlockCopy(src, 0, copy, 0, src.Length);
            return copy;
        }

        private static bool EnsureBound()
        {
            if (_bindAttempted) return _bound;
            lock (BindLock)
            {
                if (_bindAttempted) return _bound;
                try
                {
                    Type entryType = FindBridgeEntryType();
                    if (entryType == null)
                    {
                        _bindFailure = "MissingCoop";
                        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                            if (string.Equals(assembly.GetName().Name, "SailwindCoop", StringComparison.OrdinalIgnoreCase))
                            {
                                _bindFailure = "AbiTooOld";
                                break;
                            }
                        _bound = false;
                        return false;
                    }

                    Func<int> getVer = Bind<Func<int>>(entryType, "GetApiVersion");
                    int ver = getVer();
                    _bridgeVersion = ver;
                    if (ver < RequiredBridgeApiVersion)
                    {
                        _bound = false;
                        return false;
                    }

                    _bindFailure = "MissingCapability";
                    _sessionCapabilities = TryBindOptional<SessionCapabilitiesDel>(entryType, "GetSessionCapabilities");
                    _registerSelfSynced = TryBindOptional<Func<string, string, string, ushort, byte, uint, uint, uint>>(entryType, "RegisterSelfSynced");
                    _worldStatus = TryBindOptional<Func<string, byte>>(entryType, "GetWorldStatus");
                    _isAuthorityFor = TryBindOptional<Func<string, byte, ushort, uint, Guid, string, bool>>(entryType, "IsAuthorityFor");
                    _offerWorldExecutor = TryBindOptional<Func<string, bool, bool>>(entryType, "SetWorldExecutorReady");
                    _acquireScene = TryBindOptional<Func<string, string, Vector3, IDisposable>>(entryType, "AcquireScene");
                    _isCrewmate = TryBindOptional<Func<string, Guid, bool>>(entryType, "IsCrewmate");
                    _authorityChanged = TryBindOptional<Func<string, Action<byte, ushort, uint, Guid, string, bool>, bool>>(entryType, "OnAuthorityChanged");
                    _offAuthorityChanged = TryBindOptional<Func<string, Action<byte, ushort, uint, Guid, string, bool>, bool>>(entryType, "OffAuthorityChanged");
                    _bindState = TryBindOptional<Func<string, byte, ushort, RawCapture, RawApply, RawCanApply, Action, bool>>(entryType, "BindState");
                    _bindStateAfterWriteClock = TryBindOptional<Func<string, byte, ushort, RawCapture, RawApply, RawCanApply, Action, bool>>(entryType, "BindStateAfterWriteClock");
                    _openClockOrderedItemView = TryBindOptional<Func<string, ushort, Func<uint, bool>>>(entryType, "OpenClockOrderedItemView");
                    _openConfirmedBindingView = TryBindOptional<Func<string, byte, ushort, Func<ushort, uint, Guid, string, Tuple<byte[], bool>>>>(entryType, "OpenConfirmedBindingView");
                    _markChanged = TryBindOptional<Func<string, byte, ushort, uint, Guid, string, ushort, bool>>(entryType, "MarkChanged");
                    _hasOpenWorldScopes = _registerSelfSynced != null && _worldStatus != null && _isAuthorityFor != null &&
                        _offerWorldExecutor != null && _acquireScene != null && _isCrewmate != null &&
                        _authorityChanged != null && _bindState != null && _markChanged != null;
                    _worldOperationAvailable = TryBindOptional<Func<string, bool>>(entryType, "IsWorldOperationAvailable");
                    _submitWorldOperation = TryBindOptional<Func<string, Guid, DescribeWorldOperation, Action<byte, uint[], string>, bool>>(entryType, "SubmitWorldOperation");
                    _retryWorldOperation = TryBindOptional<Func<string, Guid, DescribeWorldOperation, Action<byte, uint[], string>, bool>>(entryType, "RetryWorldOperation");
                    _queryWorldOperation = TryBindOptional<Func<string, Guid, Action<byte, uint[], string>, bool>>(entryType, "QueryWorldOperation");
                    _readRunClock = TryBindOptional<ReadRunClock>(entryType, "TryGetNetworkRunTimeMs");
                    _tryGetNetworkTimeMs = TryBindOptional<TryGetNetworkTimeMsDel>(entryType, "TryGetNetworkTimeMs");
                    _tryGetSharedGameHours = TryBindOptional<TryGetSharedGameHoursDel>(entryType, "TryGetSharedGameHours");
                    _vesselItemIntentScope = TryBindOptional<VesselItemIntentScopeDel>(entryType, "TryGetVesselItemIntentScope");
                    _declareWorldContent = TryBindOptional<Func<string, uint, string[], int[], int[], int[], bool>>(entryType, "DeclareWorldContent");
                    _isInSession = Bind<Func<bool>>(entryType, "IsInSession");
                    _getTopology = Bind<Func<byte>>(entryType, "GetTopology");
                    _requestConsumable = TryBindOptional<RequestConsumableDel>(entryType, "TryRequestConsumable");
                    _registerConsumables = TryBindOptional<Func<string, GameObject[], bool>>(entryType, "RegisterConsumablePrefabs");
                    _bindConsumable = TryBindOptional<Func<string, uint, GameObject, bool>>(entryType, "TryBindConsumable");
                    _consumablesReady = TryBindOptional<Func<string, bool>>(entryType, "IsConsumableSessionReady");
                    _consumableNetworkGame = TryBindOptional<Func<string, bool>>(entryType, "IsConsumableNetworkGame");
                    _registerMod = Bind<RegisterModDel>(entryType, "RegisterMod");
                    _setLifecycleCallbacks = Bind<SetLifecycleCallbacksDel>(entryType, "SetLifecycleCallbacks");
                    _subscribeBridgeCallbacks = TryBindOptional<SubscribeBridgeCallbacksDel>(entryType, "SubscribeBridgeCallbacks");
                    _registerPacketHandler = Bind<RegisterPacketHandlerDel>(entryType, "RegisterPacketHandler");
                    _sendPacket = Bind<SendPacketDel>(entryType, "SendPacket");
                    _tryGetState = Bind<TryGetStateDel>(entryType, "TryGetState");
                    _setState = Bind<SetStateDel>(entryType, "SetState");
                    _submitSingleCas = Bind<SubmitSingleCasDel>(entryType, "SubmitSingleCas");
                    _registerStateChanged = Bind<RegisterStateChangedDel>(entryType, "RegisterStateChangedCallback");
                    _simulatesBoat = Bind<SimulatesBoatDel>(entryType, "SimulatesBoat");
                    _canControlItem = Bind<CanControlItemDel>(entryType, "CanControlItem");
                    _tryGetBoatIndex = Bind<TryGetBoatIndexDel>(entryType, "TryGetBoatIndex");
                    _tryGetBoatBody = Bind<TryGetBoatBodyDel>(entryType, "TryGetBoatBody");
                    _tryGetItemId = Bind<TryGetItemIdDel>(entryType, "TryGetItemId");
                    _tryGetItem = Bind<TryGetItemDel>(entryType, "TryGetItem");
                    _trySetItemPoseSafe = Bind<TrySetItemPoseSafeDel>(entryType, "TrySetItemPoseSafe");
                    _getLocalPlayerRenderBody = Bind<GetLocalPlayerRenderBodyDel>(entryType, "GetLocalPlayerRenderBody");
                    _toRealPos = Bind<Func<Vector3, Vector3>>(entryType, "ToRealPos");
                    _toLocalPos = Bind<Func<Vector3, Vector3>>(entryType, "ToLocalPos");
                    _toBoatLocal = Bind<ToBoatLocalDel>(entryType, "ToBoatLocal");
                    _tryToBoatWorld = Bind<TryToBoatWorldDel>(entryType, "TryToBoatWorld");
                    _acquireVesselLink = Bind<AcquireVesselLinkDel>(entryType, "AcquireVesselLink");
                    _releaseVesselLink = Bind<Action<uint>>(entryType, "ReleaseVesselLink");
                    _sendMediaStream = Bind<SendMediaStreamDel>(entryType, "SendMediaStream");
                    _registerStreamHandler = Bind<RegisterStreamHandlerDel>(entryType, "RegisterStreamHandler");
                    _runGuarded = Bind<Action<string, Action>>(entryType, "RunGuarded");
                    _isPeerCompatible = TryBindOptional<IsPeerCompatibleDel>(entryType, "IsPeerCompatible");
                    _getLocalNetId = TryBindOptional<GetLocalNetIdDel>(entryType, "GetLocalNetId");
                    _isWorldAuthority = TryBindOptional<IsWorldAuthorityDel>(entryType, "IsWorldAuthority");
                    _tryGetPlayerRealPos = TryBindOptional<TryGetPlayerRealPosDel>(entryType, "TryGetPlayerRealPos");
                    _tryGetPlayerName = TryBindOptional<TryGetPlayerNameDel>(entryType, "TryGetPlayerName");
                    _getSessionPeerNetIds = TryBindOptional<GetSessionPeerNetIdsDel>(entryType, "GetSessionPeerNetIds");
                    _getBubblePeerNetIds = TryBindOptional<GetSessionPeerNetIdsDel>(entryType, "GetBubblePeerNetIds");
                    _getTrackedItemIds = TryBindOptional<GetTrackedItemIdsDel>(entryType, "GetTrackedItemIds");
                    _tryGetPlayerId = TryBindOptional<TryGetPlayerIdDel>(entryType, "TryGetPlayerId");
                    _setInputCapture = TryBindOptional<SetInputCaptureDel>(entryType, "SetInputCapture");
                    _getExternalUiBlocks = TryBindOptional<GetExternalUiBlocksDel>(entryType, "GetExternalUiBlocks");
                    _showToast = TryBindOptional<ShowToastDel>(entryType, "ShowToast");
                    _pickRenderCamera = TryBindOptional<PickRenderCameraDel>(entryType, "PickRenderCamera");
                    _getLocalBoat = TryBindOptional<GetLocalBoatDel>(entryType, "GetLocalBoat");
                    _hasBridgeV2 = _isPeerCompatible != null &&
                                   _getLocalNetId != null &&
                                   _isWorldAuthority != null &&
                                   _tryGetPlayerRealPos != null &&
                                   _tryGetPlayerName != null &&
                                   _getSessionPeerNetIds != null &&
                                   _setInputCapture != null &&
                                   _getExternalUiBlocks != null &&
                                   _showToast != null &&
                                   _pickRenderCamera != null &&
                                   _getLocalBoat != null;

                    _registerKeybind = TryBindOptional<RegisterKeybindDel>(entryType, "RegisterKeybind");
                    _unregisterKeybind = TryBindOptional<UnregisterKeybindDel>(entryType, "UnregisterKeybind");
                    _notifyKeybindChanged = TryBindOptional<NotifyKeybindChangedDel>(entryType, "NotifyKeybindChanged");
                    _hasBridgeV3 = _hasBridgeV2 &&
                                   _registerKeybind != null &&
                                   _unregisterKeybind != null &&
                                   _notifyKeybindChanged != null;

                    _registerCustomPrefabs = TryBindOptional<RegisterCustomPrefabsDel>(entryType, "RegisterCustomPrefabs");
                    _isBubbleLeader = TryBindOptional<IsBubbleLeaderDel>(entryType, "IsBubbleLeader");
                    _getBubbleId = TryBindOptional<GetBubbleIdDel>(entryType, "GetBubbleId");
                    _getBubbleEpoch = TryBindOptional<GetBubbleEpochDel>(entryType, "GetBubbleEpoch");
                    _getLocalPlayerId = TryBindOptional<GetLocalPlayerIdDel>(entryType, "GetLocalPlayerId");
                    _getGameCalendar = TryBindOptional<GetGameCalendarDel>(entryType, "GetGameCalendar");
                    _abortStream = TryBindOptional<AbortStreamDel>(entryType, "AbortStream");
                    _tryGetVesselId = TryBindOptional<TryGetVesselIdDel>(entryType, "TryGetVesselId");
                    _getVesselBoatIndices = TryBindOptional<GetVesselBoatIndicesDel>(entryType, "GetVesselBoatIndices");
                    _watchVesselBodies = TryBindOptional<WatchVesselBodiesDel>(entryType, "WatchVesselBodies");
                    _tryGetVesselInfo = TryBindOptional<TryGetVesselInfoDel>(entryType, "TryGetVesselInfo");
                    _tryGetVesselBoatIndex = TryBindOptional<TryGetVesselBoatIndexDel>(entryType, "TryGetVesselBoatIndex");
                    _getItemSupportBoat = TryBindOptional<GetItemSupportBoatDel>(entryType, "GetItemSupportBoat");
                    _getAuthoritativeBoatVelocity = TryBindOptional<GetAuthoritativeBoatVelocityDel>(entryType, "GetAuthoritativeBoatVelocity");
                    _sendRpc = TryBindOptional<SendRpcDel>(entryType, "SendRpc");
                    _registerRpcHandler = TryBindOptional<RegisterRpcHandlerDel>(entryType, "RegisterRpcHandler");
                    _submitMultiCas = TryBindOptional<SubmitMultiCasDel>(entryType, "SubmitMultiCas");
                    _submitMultiCasWithKey = TryBindOptional<SubmitMultiCasWithKeyDel>(entryType, "SubmitMultiCasWithKey");
                    _queryTransactionStatus = TryBindOptional<QueryTransactionStatusDel>(entryType, "QueryTransactionStatus");
                    _isTransactionUncertain = TryBindOptional<TransactionUncertainDel>(entryType, "IsTransactionUncertain");
                    _acknowledgeUncertainTransaction = TryBindOptional<TransactionUncertainDel>(entryType, "AcknowledgeUncertainTransaction");
                    _setExtendedLifecycleCallbacks = TryBindOptional<SetExtendedLifecycleCallbacksDel>(entryType, "SetExtendedLifecycleCallbacks");
                    _createInterpolator = TryBindOptional<CreateInterpolatorDel>(entryType, "CreateInterpolator");
                    _pushInterpolatorSnapshot = TryBindOptional<PushInterpolatorSnapshotDel>(entryType, "PushInterpolatorSnapshot");
                    _sampleInterpolator = TryBindOptional<SampleInterpolatorDel>(entryType, "SampleInterpolator");
                    _bindInterpolatorBoat = TryBindOptional<BindInterpolatorBoatDel>(entryType, "BindInterpolatorBoat");
                    _disposeInterpolator = TryBindOptional<DisposeInterpolatorDel>(entryType, "DisposeInterpolator");
                    _computeConfigFingerprint = TryBindOptional<ComputeConfigFingerprintDel>(entryType, "ComputeConfigFingerprint");
                    _declareWorldContentAuto = TryBindOptional<DeclareWorldContentAutoDel>(entryType, "DeclareWorldContentAuto");
                    _registerNetworkLateTick = TryBindOptional<RegisterNetworkLateTickDel>(entryType, "RegisterNetworkLateTick");
                    _hasBridgeV4 = _hasBridgeV3 &&
                                   _registerCustomPrefabs != null &&
                                   _isBubbleLeader != null &&
                                   _getBubbleId != null &&
                                   _getBubbleEpoch != null &&
                                   _getLocalPlayerId != null &&
                                   _getGameCalendar != null &&
                                   _abortStream != null &&
                                   _tryGetVesselId != null &&
                                   _getItemSupportBoat != null &&
                                   _getAuthoritativeBoatVelocity != null &&
                                   _sendRpc != null &&
                                   _registerRpcHandler != null &&
                                   _submitMultiCas != null &&
                                   _setExtendedLifecycleCallbacks != null &&
                                   _createInterpolator != null &&
                                   _pushInterpolatorSnapshot != null &&
                                   _sampleInterpolator != null &&
                                   _bindInterpolatorBoat != null &&
                                   _disposeInterpolator != null &&
                                   _computeConfigFingerprint != null &&
                                   _declareWorldContentAuto != null &&
                                   _registerNetworkLateTick != null;
                    _bound = true;
                }
                catch
                {
                    _bound = false;
                }
                finally
                {
                    _bindAttempted = true;
                }
                return _bound;
            }
        }

        private static Type FindBridgeEntryType()
        {
            Type t = Type.GetType("SailwindCoop.ModApi.CoopModApiBridgeEntry, SailwindCoop", false);
            if (t != null) return t;

            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                try
                {
                    t = assemblies[i].GetType("SailwindCoop.ModApi.CoopModApiBridgeEntry", false);
                    if (t != null) return t;
                }
                catch
                {
                }
            }
            return null;
        }

        // Unlike legacy SDKs that look up only by name, also check the expected signature.
        private static MethodInfo FindEntryMethod<TDelegate>(Type entryType, string methodName) where TDelegate : class
        {
            MethodInfo invoke = typeof(TDelegate).GetMethod("Invoke");
            ParameterInfo[] args = invoke.GetParameters();
            Type[] parameterTypes = new Type[args.Length];
            for (int i = 0; i < args.Length; i++) parameterTypes[i] = args[i].ParameterType;
            MethodInfo method = entryType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static,
                null, parameterTypes, null);
            return method != null && method.ReturnType == invoke.ReturnType ? method : null;
        }

        private static TDelegate Bind<TDelegate>(Type entryType, string methodName) where TDelegate : class
        {
            MethodInfo mi = FindEntryMethod<TDelegate>(entryType, methodName);
            if (mi == null)
                throw new MissingMethodException(entryType.FullName, methodName);
            return Delegate.CreateDelegate(typeof(TDelegate), mi, true) as TDelegate;
        }

        private static TDelegate TryBindOptional<TDelegate>(Type entryType, string methodName) where TDelegate : class
        {
            try
            {
                MethodInfo mi = FindEntryMethod<TDelegate>(entryType, methodName);
                if (mi == null) return null;
                return Delegate.CreateDelegate(typeof(TDelegate), mi, false) as TDelegate;
            }
            catch
            {
                return null;
            }
        }
    }
}
