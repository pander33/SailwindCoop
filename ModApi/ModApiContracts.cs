using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    public enum SessionTopology : byte
    {
        Offline = 0,
        LegacyP2P = 1,
        EmbeddedBubble = 2,
        Dedicated = 3,
    }

    public enum ModTransformSpace : byte
    {
        RealWorld = 0,
        BoatLocal = 1,
    }

    [Flags]
    public enum ModInputCaptureFlags : byte
    {
        None = 0,
        TypingText = 1,
        SuppressGameplayInput = 2,
        ConsumedEscape = 4,
    }

    [Flags]
    public enum CoopUiBlockFlags : uint
    {
        None = 0u,
        ModalOverlay = 1u,
        TypingText = 2u,
        KeybindCapture = 4u,
        WorldGameplayPaused = 8u,
        MoneyHandOffering = 16u,
        OtherModSuppressingInput = 32u,
        WorldMenuOpen = 64u,
    }

    public sealed class ModRegistrationSpec
    {
        public string ModGuid { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string ModVersion { get; set; } = "";
        public ushort SchemaVersion { get; set; } = 1;
        public ModRequirementPolicy Requirement { get; set; } = ModRequirementPolicy.SessionSymmetric;
        public uint ConfigFingerprint { get; set; }
        public uint PrefabFingerprint { get; set; }
        public uint Flags { get; set; }
        /// <summary>
        /// Set it when the mod synchronizes all of its own state. The built-in Sailwind Co-op adapter for this GUID then
        /// stands down. Register under the BepInEx plugin GUID; the world must run the mod the same way for everyone.
        /// </summary>
        public bool SynchronizesItself { get; set; }
    }

    public readonly struct ModSessionStartedContext
    {
        public readonly SessionTopology Topology;
        public readonly uint LocalNetId;
        public readonly Guid LocalPlayerId;
        public readonly bool IsBubbleLeader;
        public readonly bool IsWorldAuthority;

        public ModSessionStartedContext(
            SessionTopology topology,
            uint localNetId,
            Guid localPlayerId,
            bool isBubbleLeader,
            bool isWorldAuthority)
        {
            Topology = topology;
            LocalNetId = localNetId;
            LocalPlayerId = localPlayerId;
            IsBubbleLeader = isBubbleLeader;
            IsWorldAuthority = isWorldAuthority;
        }
    }

    public readonly struct ModSessionEndedContext
    {
        public readonly string Reason;

        public ModSessionEndedContext(string reason)
        {
            Reason = reason ?? "";
        }
    }

    public readonly struct VesselSimAcquiredContext
    {
        public readonly ushort BoatIndex;
        public readonly Guid VesselId;
        public readonly ModBaselineReason Reason;
        public readonly double ElapsedGameHours;
        public readonly double ElapsedRealSeconds;

        public VesselSimAcquiredContext(
            ushort boatIndex,
            Guid vesselId,
            ModBaselineReason reason,
            double elapsedGameHours,
            double elapsedRealSeconds)
        {
            BoatIndex = boatIndex;
            VesselId = vesselId;
            Reason = reason;
            ElapsedGameHours = elapsedGameHours;
            ElapsedRealSeconds = elapsedRealSeconds;
        }
    }

    public readonly struct VesselSimReleasedContext
    {
        public readonly ushort BoatIndex;
        public readonly Guid VesselId;
        public readonly string Reason;

        public VesselSimReleasedContext(ushort boatIndex, Guid vesselId, string reason)
        {
            BoatIndex = boatIndex;
            VesselId = vesselId;
            Reason = reason ?? "";
        }
    }

    public readonly struct VesselPrewarmContext
    {
        public readonly ushort BoatIndex;
        public readonly Guid VesselId;

        public VesselPrewarmContext(ushort boatIndex, Guid vesselId)
        {
            BoatIndex = boatIndex;
            VesselId = vesselId;
        }
    }

    public readonly struct ModBubbleAuthorityChangedContext
    {
        public readonly uint BubbleId;
        public readonly uint BubbleEpoch;
        public readonly uint LeaderNetId;
        public readonly bool IsBubbleLeader;
        public readonly bool WasBubbleLeader;
        public readonly string Reason;

        public ModBubbleAuthorityChangedContext(
            uint bubbleId,
            uint bubbleEpoch,
            uint leaderNetId,
            bool isBubbleLeader,
            bool wasBubbleLeader,
            string reason)
        {
            BubbleId = bubbleId;
            BubbleEpoch = bubbleEpoch;
            LeaderNetId = leaderNetId;
            IsBubbleLeader = isBubbleLeader;
            WasBubbleLeader = wasBubbleLeader;
            Reason = reason ?? "";
        }
    }

    public readonly struct ModPacketContext
    {
        public readonly uint SenderNetId;
        public readonly uint ModId;
        public readonly ushort MessageId;
        public readonly bool Reliable;
        public readonly uint BubbleId;
        public readonly uint BubbleEpoch;

        public ModPacketContext(
            uint senderNetId,
            uint modId,
            ushort messageId,
            bool reliable,
            uint bubbleId,
            uint bubbleEpoch)
        {
            SenderNetId = senderNetId;
            ModId = modId;
            MessageId = messageId;
            Reliable = reliable;
            BubbleId = bubbleId;
            BubbleEpoch = bubbleEpoch;
        }
    }

    public readonly struct ModStateChangeEvent
    {
        public readonly ModStateScope Scope;
        public readonly ushort KeyId;
        public readonly ushort BoatIndex;
        public readonly Guid VesselId;
        public readonly uint ItemId;
        public readonly Guid PlayerId;
        public readonly string SceneKey;
        public readonly uint Revision;
        public readonly bool Deleted;
        public readonly bool FromServerPlugin;
        public readonly bool IsBaseline;
        public readonly byte[] Value;

        public ModStateChangeEvent(
            ModStateScope scope,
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
            Scope = scope;
            KeyId = keyId;
            BoatIndex = boatIndex;
            VesselId = vesselId;
            ItemId = itemId;
            PlayerId = playerId;
            SceneKey = sceneKey ?? "";
            Revision = revision;
            Deleted = deleted;
            FromServerPlugin = fromServerPlugin;
            IsBaseline = isBaseline;
            Value = value ?? Array.Empty<byte>();
        }
    }

    public readonly struct ModTransactionResult
    {
        public readonly Guid ClientRequestGuid;
        public readonly ulong OperationId;
        public readonly OperationReceiptStatus Status;
        public readonly uint[] Revisions;
        public readonly string ErrorMessage;

        public bool Succeeded =>
            Status == OperationReceiptStatus.Applied ||
            Status == OperationReceiptStatus.DuplicateCached;

        public bool IsUncertain =>
            Status == OperationReceiptStatus.UnknownOrArchived ||
            Status == OperationReceiptStatus.Pending;

        public ModTransactionResult(
            Guid clientRequestGuid,
            ulong operationId,
            OperationReceiptStatus status,
            uint[] revisions,
            string errorMessage)
        {
            ClientRequestGuid = clientRequestGuid;
            OperationId = operationId;
            Status = status;
            Revisions = revisions ?? Array.Empty<uint>();
            ErrorMessage = errorMessage ?? "";
        }
    }

    public sealed class ModPlayerInfo
    {
        public uint NetId;
        public Guid PlayerId;
        public string PlayerName = "";
        public bool IsLocal;
        public Transform AvatarRoot;
        public ushort AboardBoatIndex;
        public int RenderLayer;
        public bool HasRealPosition;
        public Vector3 RealPosition;
        public bool IsAvatarPlaced;
    }

    public readonly struct BoatLocalPose
    {
        public readonly ushort BoatIndex;
        public readonly Vector3 LocalPosition;
        public readonly Quaternion LocalRotation;

        public BoatLocalPose(ushort boatIndex, Vector3 localPosition, Quaternion localRotation)
        {
            BoatIndex = boatIndex;
            LocalPosition = localPosition;
            LocalRotation = localRotation;
        }
    }

    public readonly struct ModStreamReceivedContext
    {
        public readonly uint SenderNetId;
        public readonly uint StreamId;
        public readonly ModMediaKind MediaKind;
        public readonly byte[] Data;

        public ModStreamReceivedContext(uint senderNetId, uint streamId, ModMediaKind mediaKind, byte[] data)
        {
            SenderNetId = senderNetId;
            StreamId = streamId;
            MediaKind = mediaKind;
            Data = data ?? Array.Empty<byte>();
        }
    }

    public sealed class ModPayloadWriter : IDisposable
    {
        private readonly MemoryStream _stream;
        private readonly BinaryWriter _writer;
        private bool _disposed;

        public ModPayloadWriter(int initialCapacity = 128)
        {
            _stream = new MemoryStream(Math.Max(16, initialCapacity));
            _writer = new BinaryWriter(_stream, Encoding.UTF8, leaveOpen: true);
        }

        public int Length => (int)_stream.Length;

        public void WriteByte(byte value) => _writer.Write(value);
        public void WriteBool(bool value) => _writer.Write(value);
        public void WriteUShort(ushort value) => _writer.Write(value);
        public void WriteInt(int value) => _writer.Write(value);
        public void WriteUInt(uint value) => _writer.Write(value);
        public void WriteLong(long value) => _writer.Write(value);

        public void WriteFiniteFloat(float value, float fallback = 0f)
        {
            float safe = (!float.IsNaN(value) && !float.IsInfinity(value)) ? value : fallback;
            _writer.Write(safe);
        }

        public void WriteVector3(Vector3 value)
        {
            WriteFiniteFloat(value.x);
            WriteFiniteFloat(value.y);
            WriteFiniteFloat(value.z);
        }

        public void WriteQuaternion(Quaternion value)
        {
            bool ok = !float.IsNaN(value.x) && !float.IsInfinity(value.x) &&
                      !float.IsNaN(value.y) && !float.IsInfinity(value.y) &&
                      !float.IsNaN(value.z) && !float.IsInfinity(value.z) &&
                      !float.IsNaN(value.w) && !float.IsInfinity(value.w);
            if (!ok)
            {
                _writer.Write(0f);
                _writer.Write(0f);
                _writer.Write(0f);
                _writer.Write(1f);
                return;
            }
            _writer.Write(value.x);
            _writer.Write(value.y);
            _writer.Write(value.z);
            _writer.Write(value.w);
        }

        public void WriteGuid(Guid value)
        {
            _writer.Write(value.ToByteArray());
        }

        public void WriteBoundedString(string value, int maxChars = 256)
        {
            string s = value ?? "";
            int limit = Math.Max(0, maxChars);
            if (s.Length > limit) s = s.Substring(0, limit);
            _writer.Write(s);
        }

        public void WriteBytes(byte[] data, int offset, int count)
        {
            if (data == null || count <= 0)
            {
                _writer.Write(0);
                return;
            }
            if (offset < 0 || offset + count > data.Length)
                throw new ArgumentOutOfRangeException(nameof(count));
            _writer.Write(count);
            _writer.Write(data, offset, count);
        }

        public void WriteRawBytes(byte[] data, int offset = 0, int count = -1)
        {
            if (data == null) return;
            int actualCount = count < 0 ? (data.Length - offset) : count;
            if (actualCount <= 0) return;
            if (offset < 0 || offset + actualCount > data.Length)
                throw new ArgumentOutOfRangeException(nameof(count));
            _writer.Write(data, offset, actualCount);
        }

        public byte[] ToArray()
        {
            _writer.Flush();
            return _stream.ToArray();
        }

        internal void Reset()
        {
            _stream.SetLength(0);
            _stream.Position = 0;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _writer.Dispose();
            _stream.Dispose();
        }
    }

    public sealed class ModPayloadReader
    {
        private readonly MemoryStream _stream;
        private readonly BinaryReader _reader;

        public ModPayloadReader(byte[] data)
        {
            byte[] safe = data ?? Array.Empty<byte>();
            _stream = new MemoryStream(safe, writable: false);
            _reader = new BinaryReader(_stream, Encoding.UTF8, leaveOpen: false);
        }

        public int RemainingBytes => (int)(_stream.Length - _stream.Position);

        private void EnsureRemaining(int count)
        {
            if (RemainingBytes < count)
                throw new InvalidDataException("Mod payload underflow.");
        }

        public byte ReadByte() { EnsureRemaining(1); return _reader.ReadByte(); }
        public bool ReadBool() { EnsureRemaining(1); return _reader.ReadBoolean(); }
        public ushort ReadUShort() { EnsureRemaining(2); return _reader.ReadUInt16(); }
        public int ReadInt() { EnsureRemaining(4); return _reader.ReadInt32(); }
        public uint ReadUInt() { EnsureRemaining(4); return _reader.ReadUInt32(); }
        public long ReadLong() { EnsureRemaining(8); return _reader.ReadInt64(); }

        public float ReadFiniteFloat(float min = float.NegativeInfinity, float max = float.PositiveInfinity, float fallback = 0f)
        {
            EnsureRemaining(4);
            float v = _reader.ReadSingle();
            if (float.IsNaN(v) || float.IsInfinity(v))
                return fallback;
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        public Vector3 ReadVector3()
        {
            return new Vector3(
                ReadFiniteFloat(),
                ReadFiniteFloat(),
                ReadFiniteFloat());
        }

        public Quaternion ReadQuaternion()
        {
            float x = ReadFiniteFloat();
            float y = ReadFiniteFloat();
            float z = ReadFiniteFloat();
            float w = ReadFiniteFloat(fallback: 1f);
            float sq = x * x + y * y + z * z + w * w;
            if (sq < 1e-8f)
                return Quaternion.identity;
            return new Quaternion(x, y, z, w);
        }

        public Guid ReadGuid()
        {
            EnsureRemaining(16);
            return new Guid(_reader.ReadBytes(16));
        }

        public string ReadBoundedString(int maxChars = 256)
        {
            string s = _reader.ReadString();
            int limit = Math.Max(0, maxChars);
            if (s.Length > limit)
                throw new InvalidDataException("Mod payload string exceeds limit " + limit);
            return s;
        }

        public byte[] ReadBytes(int maxBytes)
        {
            int len = ReadInt();
            if (len < 0 || len > maxBytes || len > RemainingBytes)
                throw new InvalidDataException("Invalid mod payload byte slice.");
            if (len == 0) return Array.Empty<byte>();
            return _reader.ReadBytes(len);
        }

        public byte[] ReadRemainingBytes()
        {
            int avail = RemainingBytes;
            if (avail <= 0) return Array.Empty<byte>();
            return _reader.ReadBytes(avail);
        }
    }

    public sealed class ModStateTransactionBuilder
    {
        internal readonly List<ModStateWriteOp> Ops = new List<ModStateWriteOp>(4);

        public ModStateTransactionBuilder PutGlobal(
            ushort keyId,
            byte[] value,
            ModWritePolicy policy = ModWritePolicy.AnyAuthenticatedPeer,
            uint? expectedRevision = null)
        {
            return AddOp(ModStateScope.Global, keyId, Guid.Empty, 0u, "", value, ModVisibility.Public, policy, delete: false, expectedRevision);
        }

        public ModStateTransactionBuilder PutGlobal(
            ushort keyId,
            byte[] value,
            ModVisibility vis,
            ModWritePolicy policy = ModWritePolicy.AnyAuthenticatedPeer,
            uint? expectedRevision = null)
        {
            return AddOp(ModStateScope.Global, keyId, Guid.Empty, 0u, "", value, vis, policy, delete: false, expectedRevision);
        }

        public ModStateTransactionBuilder PutVessel(
            ushort boatIndex,
            ushort keyId,
            byte[] value,
            ModVisibility vis = ModVisibility.Public,
            uint? expectedRevision = null)
        {
            return AddOp(ModStateScope.Vessel, keyId, Guid.Empty, boatIndex, "", value, vis, ModWritePolicy.BubbleLeaderOnly, delete: false, expectedRevision);
        }

        public ModStateTransactionBuilder PutItem(
            uint itemId,
            ushort keyId,
            byte[] value,
            ModVisibility vis = ModVisibility.Public,
            uint? expectedRevision = null)
        {
            return AddOp(ModStateScope.Item, keyId, Guid.Empty, itemId, "", value, vis, ModWritePolicy.BubbleLeaderOnly, delete: false, expectedRevision);
        }

        public ModStateTransactionBuilder PutPlayer(
            Guid playerId,
            ushort keyId,
            byte[] value,
            ModVisibility vis = ModVisibility.Public,
            uint? expectedRevision = null)
        {
            return AddOp(ModStateScope.Player, keyId, playerId, 0u, "", value, vis, ModWritePolicy.EntityOwnerOnly, delete: false, expectedRevision);
        }

        public ModStateTransactionBuilder PutScene(
            string sceneKey,
            ushort keyId,
            byte[] value,
            uint? expectedRevision = null)
        {
            return AddOp(ModStateScope.Scene, keyId, Guid.Empty, 0u, sceneKey, value, ModVisibility.Public, ModWritePolicy.AnyAuthenticatedPeer, delete: false, expectedRevision);
        }

        public ModStateTransactionBuilder PutScene(
            string sceneKey,
            ushort keyId,
            byte[] value,
            ModVisibility vis,
            uint? expectedRevision = null)
        {
            return AddOp(ModStateScope.Scene, keyId, Guid.Empty, 0u, sceneKey, value, vis, ModWritePolicy.AnyAuthenticatedPeer, delete: false, expectedRevision);
        }

        public ModStateTransactionBuilder PutCas(
            ModStateScope scope,
            ushort keyId,
            byte[] value,
            uint expectedRevision,
            ushort boatIndex = 0,
            uint itemId = 0,
            Guid playerId = default,
            string sceneKey = "",
            ModVisibility vis = ModVisibility.Public)
        {
            uint entUInt = scope == ModStateScope.Vessel ? boatIndex : (scope == ModStateScope.Item ? itemId : 0u);
            return AddOp(scope, keyId, playerId, entUInt, sceneKey, value, vis, ModWritePolicy.TransactionalCasOnly, delete: false, expectedRevision);
        }

        public ModStateTransactionBuilder Delete(
            ModStateScope scope,
            ushort keyId,
            ushort boatIndex = 0,
            uint itemId = 0,
            Guid playerId = default,
            string sceneKey = "",
            uint? expectedRevision = null)
        {
            uint entUInt = scope == ModStateScope.Vessel ? boatIndex : (scope == ModStateScope.Item ? itemId : 0u);
            return AddOp(scope, keyId, playerId, entUInt, sceneKey, Array.Empty<byte>(), ModVisibility.Public, ModWritePolicy.AnyAuthenticatedPeer, delete: true, expectedRevision);
        }

        internal void PutBound(ModStateKeyRef key, ushort keyId, byte[] value, uint expectedRevision) =>
            AddOp(key.Scope, keyId, key.PlayerId, key.Scope == ModStateScope.Vessel ? key.BoatIndex : key.ItemId, key.SceneKey, value,
                ModVisibility.Public, ModWritePolicy.ScopeAuthorityOnly, delete: value == null, expectedRevision);

        private ModStateTransactionBuilder AddOp(
            ModStateScope scope,
            ushort keyId,
            Guid entityGuid,
            uint entityUInt,
            string sceneKey,
            byte[] value,
            ModVisibility vis,
            ModWritePolicy policy,
            bool delete,
            uint? expectedRevision)
        {
            if (Ops.Count >= ModStateWriteMsg.MaxOpsPerWrite)
                throw new InvalidOperationException("ModStateTransaction cannot exceed " + ModStateWriteMsg.MaxOpsPerWrite + " ops.");
            byte[] val = value ?? Array.Empty<byte>();
            if (val.Length > ModStateWriteOp.MaxValueBytes)
                throw new ArgumentException("Value exceeds " + ModStateWriteOp.MaxValueBytes + " bytes.", nameof(value));

            ModStateOpFlags flags = ModStateOpFlags.Persistent;
            if (delete) flags |= ModStateOpFlags.Delete;
            if (expectedRevision.HasValue) flags |= ModStateOpFlags.CheckExpectedRevision;

            Ops.Add(new ModStateWriteOp
            {
                Scope = scope,
                OpFlags = flags,
                Visibility = vis,
                WritePolicy = policy,
                KeyId = keyId,
                EntityGuid = entityGuid,
                EntityUInt = entityUInt,
                EntitySceneKey = scope == ModStateScope.Scene ? ModIdHasher.SanitizeSceneKey(sceneKey) : "",
                ExpectedRevision = expectedRevision ?? 0u,
                Value = delete ? Array.Empty<byte>() : (byte[])val.Clone(),
            });
            return this;
        }
    }

    public sealed class ModBubbleLinkLease : IDisposable
    {
        private readonly ModBubbleAdapter _adapter;
        private bool _disposed;

        internal ModBubbleLinkLease(
            ModBubbleAdapter adapter,
            uint modId,
            ushort boatIndexA,
            ushort boatIndexB,
            string reason,
            float ttlSeconds)
        {
            _adapter = adapter;
            ModId = modId;
            BoatIndexA = boatIndexA;
            BoatIndexB = boatIndexB;
            Reason = reason ?? "";
            TtlSeconds = Mathf.Clamp(ttlSeconds, 1f, 30f);
        }

        public uint ModId { get; }
        public ushort BoatIndexA { get; }
        public ushort BoatIndexB { get; }
        public string Reason { get; }
        public float TtlSeconds { get; }
        public bool IsActive => !_disposed && _adapter.ContainsLease(this);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _adapter.ReleaseLease(this);
        }
    }

    public interface IModAuthorityView
    {
        bool IsInSession { get; }
        SessionTopology Topology { get; }
        uint LocalNetId { get; }
        Guid LocalPlayerId { get; }
        uint BubbleId { get; }
        uint BubbleEpoch { get; }
        bool IsBubbleLeader { get; }
        bool IsWorldAuthority { get; }
        int GameDay { get; }
        float TimeOfDay { get; }
        bool IsWorldPaused { get; }
        bool SimulatesBoat(ushort boatIndex);
        bool CanControlItem(uint itemId);
    }

    public interface IModNetChannel
    {
        void RegisterReliableHandler(ushort messageId, Action<ModPacketContext, ModPayloadReader> handler);
        void RegisterUnreliableHandler(ushort messageId, Action<ModPacketContext, ModPayloadReader> handler);

        void SendToWorldServer(ushort messageId, Action<ModPayloadWriter> write);
        void SendToBubbleLeader(ushort messageId, Action<ModPayloadWriter> write, bool reliable = true);
        void BroadcastToBubbleMembers(ushort messageId, Action<ModPayloadWriter> write, bool reliable = true, bool includeSelf = false);
        void BroadcastToSessionPeers(ushort messageId, Action<ModPayloadWriter> write, bool reliable = true, bool includeSelf = false);
        void BroadcastToBoatSimulators(ushort boatIndex, ushort messageId, Action<ModPayloadWriter> write, bool reliable = true);
        void SendToPlayer(uint targetNetId, ushort messageId, Action<ModPayloadWriter> write, bool reliable = true);
        void BroadcastNearbyUnreliable(ushort messageId, float maxRangeMeters, Action<ModPayloadWriter> write);

        void SendRpcToServer(ushort messageId, Action<ModPayloadWriter> write, Action<ModPayloadReader> onResponse, long timeoutMs = 5000L);
        void SendRpcToBubbleLeader(ushort messageId, Action<ModPayloadWriter> write, Action<ModPayloadReader> onResponse, long timeoutMs = 5000L);
        void RegisterRpcHandler(ushort messageId, Func<ModPacketContext, ModPayloadReader, byte[]> handler);
    }

    public interface IModStateClient
    {
        bool TryGetGlobal(ushort keyId, out byte[] value, out uint revision);
        bool TryGetVessel(ushort boatIndex, ushort keyId, out byte[] value, out uint revision);
        bool TryGetItem(uint itemId, ushort keyId, out byte[] value, out uint revision);
        bool TryGetPlayer(Guid playerId, ushort keyId, out byte[] value, out uint revision);
        bool TryGetScene(string sceneKey, ushort keyId, out byte[] value, out uint revision);

        void SetVesselState(ushort boatIndex, ushort keyId, byte[] value, ModVisibility vis = ModVisibility.Public);
        void SetItemState(uint itemId, ushort keyId, byte[] value, ModVisibility vis = ModVisibility.Public);
        void SetPlayerState(Guid playerId, ushort keyId, byte[] value, ModVisibility vis = ModVisibility.OwnerOnly);

        Guid SubmitTransaction(
            Action<ModStateTransactionBuilder> build,
            Action<ModTransactionResult> onReceipt = null);

        /// <summary>
        /// Submits a durable CAS/WAL transaction bound to a caller-saved idempotency key.
        /// While the key is in-flight (<see cref="OperationReceiptStatus.Pending"/>) or marked
        /// uncertain after timeout/disconnect (<see cref="OperationReceiptStatus.UnknownOrArchived"/>),
        /// re-submission is blocked until resolved via <see cref="QueryTransactionStatus"/> or
        /// <see cref="AcknowledgeUncertainTransaction"/>.
        /// </summary>
        Guid SubmitTransactionWithKey(
            Guid clientRequestGuid,
            Action<ModStateTransactionBuilder> build,
            Action<ModTransactionResult> onReceipt = null);

        /// <summary>
        /// Read-only status query for a saved transaction key without executing or mutating state.
        /// Distinguishes Applied/DuplicateCached, Pending, and UnknownOrArchived (including cache eviction).
        /// </summary>
        bool QueryTransactionStatus(
            Guid clientRequestGuid,
            Action<ModTransactionResult> onStatus);

        bool IsTransactionUncertain(Guid clientRequestGuid);
        bool AcknowledgeUncertainTransaction(Guid clientRequestGuid);

        event Action<ModStateChangeEvent> StateChanged;

        /// <summary>
        /// API 5: saves and restores all state of one scope and key id through the binding. Null removes the binding.
        /// Use a key id of its own; entries written by other methods have another format and are left alone.
        /// </summary>
        void Bind(ModStateScope scope, ushort keyId, ModStateBinding binding);

        /// <summary>
        /// API 5: the bound state changed. Changes are combined and saved about once a second. False means that nothing will be
        /// saved: this player is not responsible for the key, has not applied its stored value yet, or is not in a session.
        /// </summary>
        bool MarkChanged(ModStateKeyRef key, ushort keyId);
    }

    public interface IModEntityService
    {
        bool TryGetBoatIndex(Transform boatOrChild, out ushort boatIndex);
        bool TryGetVesselId(ushort boatIndex, out Guid vesselId);
        bool TryGetBoatBody(ushort boatIndex, out Transform boatBody);
        Vector3 GetAuthoritativeBoatVelocity(ushort boatIndex);

        bool TryGetItemId(Component shipItemOrSaveable, out uint itemId);
        bool TryGetItem(uint itemId, out GameObject itemObject);
        ushort GetItemSupportBoat(uint itemId);
        bool TrySetItemPoseSafe(uint itemId, Vector3 worldPos, Quaternion worldRot, bool kinematic = false);

        bool TryGetPlayer(uint netId, out ModPlayerInfo info);
        Transform GetLocalPlayerRenderBody();
        Transform GetLocalBoat();
        Camera PickRenderCamera();
        uint[] GetSessionPeerNetIds();

        void RegisterCustomPrefabs(ICoopModHandle mod, IEnumerable<GameObject> prefabs);
    }

    public interface IModInputService
    {
        void SetInputCapture(ModInputCaptureFlags flags);
        CoopUiBlockFlags GetExternalUiBlocks();
        void ShowToast(string text, float lifetimeSeconds = 5f);
        bool RegisterKeybind(string keybindId, string label, KeyCode defaultKey, bool allowNone, Func<KeyCode> getKey, Action<KeyCode> setKey);
        bool UnregisterKeybind(string keybindId);
        void NotifyKeybindChanged();
    }

    public interface IModNetInterpolator
    {
        void PushSnapshot(long remoteTickMs, Vector3 pos, Quaternion rot, Vector3 velocity = default);
        bool Sample(out Vector3 worldPos, out Quaternion worldRot);
        void BindBoat(ushort boatIndex);
        void Reset();
    }

    public interface IModCoordService
    {
        bool IsShiftingThisFrame { get; }
        Vector3 ToReal(Vector3 localPos);
        Vector3 ToLocal(Vector3 realPos);
        BoatLocalPose ToBoatLocal(ushort boatIndex, Vector3 worldPos, Quaternion worldRot);
        bool TryToBoatWorld(BoatLocalPose pose, out Vector3 worldPos, out Quaternion worldRot);
        IModNetInterpolator CreateInterpolator(ModTransformSpace space, float bufferSeconds = 0.10f);
    }

    public interface IModBubbleService
    {
        ModBubbleLinkLease AcquireVesselLink(ushort boatIndexA, ushort boatIndexB, string reason, float ttlSeconds = 15f);
    }

    public interface IModStreamService
    {
        uint SendMediaStream(uint targetNetId, ModMediaKind mediaKind, byte[] data);
        void RegisterStreamHandler(ModMediaKind mediaKind, Action<ModStreamReceivedContext> handler);
        void AbortStream(uint streamId);
    }

    public interface ICoopModHandle
    {
        string ModGuid { get; }
        uint ModId { get; }
        ushort SchemaVersion { get; }

        IModAuthorityView Authority { get; }
        IModNetChannel Net { get; }
        IModStateClient State { get; }
        IModEntityService Entities { get; }
        IModCoordService Coords { get; }
        IModBubbleService Bubbles { get; }
        IModStreamService Streams { get; }
        IModInputService Input { get; }
        /// <summary>API 5: who is responsible for which shared state.</summary>
        IModScopeService Scopes { get; }
        /// <summary>Atomic changes to shared items, money and mod state when the current WorldServer supports them.</summary>
        IModWorldOperations World { get; }

        event Action<ModSessionStartedContext> SessionStarted;
        event Action<ModSessionEndedContext> SessionEnded;
        event Action<VesselSimAcquiredContext> VesselSimulationAcquired;
        event Action<VesselSimReleasedContext> VesselSimulationReleased;
        event Action<VesselPrewarmContext> VesselPrewarmed;
        event Action<ModBubbleAuthorityChangedContext> BubbleAuthorityChanged;
        event Action<uint> PeerJoinedSession;
        event Action<uint> PeerLeftSession;
        event Action<uint> PeerJoinedBubble;
        event Action<uint> PeerLeftBubble;
        event Action<uint, int, GameObject> ItemRegistered;
        event Action<uint> ItemDespawned;
        event Action<float> NetworkTick;
        event Action<float> NetworkLateTick;

        bool HasActiveRemotePeer { get; }
        bool HasServerEndpoint { get; }
        ushort ServerEndpointSchemaVersion { get; }
        bool IsPeerCompatible(uint peerNetId);
    }

    public static class CoopModApi
    {
        public const int ApiVersion = 1;

        public static bool IsAvailable => true;
        public static bool IsInSession => ModApiRuntime.IsInSession;
        public static SessionTopology Topology => ModApiRuntime.CurrentTopology;

        /// <summary>
        /// Deterministic 32-bit FNV-1a fingerprint over gameplay-affecting key/value config strings.
        /// Matches <c>CoopModBridge.ComputeConfigFingerprint</c>. Always returns a non-zero value.
        /// </summary>
        public static uint ComputeConfigFingerprint(params string[] keyValues)
        {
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

        /// <summary>
        /// Gets the current WorldServer time in milliseconds on the ModNetInterpolator timeline.
        /// Call on the game thread. Returns false (and zero) until the session is published and
        /// the shared clock has a sample, or once the connection is gone. This is not UTC.
        /// </summary>
        public static bool TryGetNetworkTimeMs(out long tickMs)
            => ModApiRuntime.TryGetNetworkTimeMs(out tickMs);

        public static ModSessionCapabilities GetSessionCapabilities(string modGuid)
            => ModApiRuntime.GetSessionCapabilities(modGuid);

        public static ICoopModHandle RegisterMod(ModRegistrationSpec spec)
            => ModApiRuntime.RegisterMod(spec);

        public static bool TryGetModHandle(string modGuid, out ICoopModHandle handle)
            => ModApiRuntime.TryGetModHandle(modGuid, out handle);

        public static void RunGuarded(ICoopModHandle mod, Action body)
            => ModApiRuntime.RunGuarded(mod, body);
    }
}
