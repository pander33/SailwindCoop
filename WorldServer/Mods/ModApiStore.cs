using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public struct ModStateKey : IEquatable<ModStateKey>
    {
        public uint ModId;
        public ModStateScope Scope;
        public ushort KeyId;
        public Guid EntityGuid;
        public uint EntityUInt;
        public string EntitySceneKey;

        public bool Equals(ModStateKey other)
            => ModId == other.ModId &&
               Scope == other.Scope &&
               KeyId == other.KeyId &&
               EntityGuid == other.EntityGuid &&
               EntityUInt == other.EntityUInt &&
               string.Equals(EntitySceneKey ?? "", other.EntitySceneKey ?? "", StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is ModStateKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (int)ModId;
                hash = (hash * 397) ^ (int)Scope;
                hash = (hash * 397) ^ KeyId;
                hash = (hash * 397) ^ EntityGuid.GetHashCode();
                hash = (hash * 397) ^ (int)EntityUInt;
                hash = (hash * 397) ^ (EntitySceneKey != null ? StringComparer.Ordinal.GetHashCode(EntitySceneKey) : 0);
                return hash;
            }
        }
    }

    internal struct ModEntityQuotaKey : IEquatable<ModEntityQuotaKey>
    {
        public uint ModId;
        public ModStateScope Scope;
        public Guid EntityGuid;
        public uint EntityUInt;
        public string EntitySceneKey;

        public bool Equals(ModEntityQuotaKey other)
            => ModId == other.ModId &&
               Scope == other.Scope &&
               EntityGuid == other.EntityGuid &&
               EntityUInt == other.EntityUInt &&
               string.Equals(EntitySceneKey ?? "", other.EntitySceneKey ?? "", StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is ModEntityQuotaKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (int)ModId;
                hash = (hash * 397) ^ (int)Scope;
                hash = (hash * 397) ^ EntityGuid.GetHashCode();
                hash = (hash * 397) ^ (int)EntityUInt;
                hash = (hash * 397) ^ (EntitySceneKey != null ? StringComparer.Ordinal.GetHashCode(EntitySceneKey) : 0);
                return hash;
            }
        }
    }

    internal sealed class StoredModEntry
    {
        public ModStateKey Key;
        public ushort SchemaVersion = 1;
        public ModVisibility Visibility = ModVisibility.Public;
        public ModWritePolicy WritePolicy = ModWritePolicy.BubbleLeaderOnly;
        public bool Persistent = true;
        public bool Deleted;
        public bool FromServerPlugin;
        public uint Revision = 1;
        public long UpdatedUtcMs;
        public byte[] Value = Array.Empty<byte>();
        public int ByteCost => 48 + (Key.EntitySceneKey?.Length ?? 0) + (Value?.Length ?? 0);

        public ModStateDeltaEntry ToDelta(ushort resolvedBoatIndex = 0)
        {
            ModStateDeltaFlags df = ModStateDeltaFlags.None;
            if (Deleted) df |= ModStateDeltaFlags.Deleted;
            if (FromServerPlugin) df |= ModStateDeltaFlags.FromServerPlugin;
            if (Persistent) df |= ModStateDeltaFlags.Persistent;

            return new ModStateDeltaEntry
            {
                ModId = Key.ModId,
                SourceSchema = SchemaVersion,
                Scope = Key.Scope,
                DeltaFlags = df,
                Visibility = Visibility,
                WritePolicy = WritePolicy,
                KeyId = Key.KeyId,
                EntityGuid = Key.EntityGuid,
                EntityUInt = Key.Scope == ModStateScope.Vessel ? resolvedBoatIndex : Key.EntityUInt,
                EntitySceneKey = Key.EntitySceneKey ?? "",
                Revision = Revision,
                Value = Deleted ? Array.Empty<byte>() : (byte[])(Value ?? Array.Empty<byte>()).Clone(),
            };
        }
    }

    public sealed class StoredModKeyInfo
    {
        public ModStateScope Scope;
        public ushort KeyId;
        public Guid EntityGuid;
        public uint EntityUInt;
        public string SceneKey = "";
        public uint Revision;
        public int ValueBytes;
        public ModVisibility Visibility;
        public ModWritePolicy WritePolicy;
        public bool Persistent;
    }

    public sealed class ServerStateWriteOp
    {
        public ModStateScope Scope;
        public ushort KeyId;
        public Guid EntityGuid;
        public uint EntityUInt;
        public string SceneKey = "";
        public byte[] Value = Array.Empty<byte>();
        public ModVisibility Visibility = ModVisibility.Public;
        public ModWritePolicy WritePolicy = ModWritePolicy.ServerPluginOnly;
        public bool Persistent = true;
        public bool Delete;
        public uint? ExpectedRevision;
    }

    public sealed partial class ModStateStore : IServerModStateAccessor, IWalRecordHandler
    {
        public const string SidecarKey = "modapi:v1";
        public const uint MagicSma1 = 0x534D4131u; // "SMA1"
        public const ushort FormatVersion = 1;
        public const int MaxEntriesTotal = 65536;
        public const int MaxKeysPerEntity = 64;
        public const int DefaultMaxBytesPerMod = 2 * 1024 * 1024;
        public const int DefaultMaxTotalBytes = 15 * 1024 * 1024;
        public static readonly uint SystemPeerDirectoryModId = ModIdHasher.SystemPeerDirectoryModId;

        private readonly object _fallbackLock = new object();
        private readonly WorldDatabase _db;
        private readonly EconomyEngine _economy;
        private WalTransactionService _walTx;
        private readonly WalJournal _wal;
        private readonly ReceiptCache _receipts;
        private readonly ServerConfig _config;
        private readonly ServerPluginHost _plugins;
        private readonly Action<string> _log;

        private readonly Dictionary<ModStateKey, StoredModEntry> _entries = new Dictionary<ModStateKey, StoredModEntry>();
        private readonly Dictionary<ModEntityQuotaKey, int> _entityKeyCounts = new Dictionary<ModEntityQuotaKey, int>();
        private readonly Dictionary<uint, long> _bytesByModId = new Dictionary<uint, long>();
        // The row schema is already in SMA1/WAL. A byte total per (mod, schema), alongside the
        // total per mod, makes both "matches all live rows" and mixed historical namespaces O(1).
        private readonly Dictionary<ulong, long> _bytesByModSchema = new Dictionary<ulong, long>();
        private readonly Dictionary<uint, uint> _highWaterRevisionByMod = new Dictionary<uint, uint>();
        private readonly Dictionary<Guid, double> _parkedGameHoursByVessel = new Dictionary<Guid, double>();
        private long _totalBytes;
        private uint _nextBaselineId = 1;

        private object SyncRoot => _walTx != null ? _walTx.SyncRoot : (_economy != null ? _economy.TxSyncRoot : _fallbackLock);

        WalOpKind IWalRecordHandler.OpKind => WalOpKind.ModStateTransaction;
        void IWalRecordHandler.ApplyReplay(WalRecord record) => ApplyWalReplay(record);

        public void BindTransactionService(WalTransactionService walTx)
        {
            if (walTx == null) return;
            _walTx = walTx;
            walTx.RegisterReplayHandler(this);
            walTx.RegisterPostReplayHook(WalOpKind.CrewMutation, (db, _) => PruneOrphanedState(db));
        }

        private int EffectiveMaxBytesPerMod =>
            _config != null && _config.ModApiMaxBytesPerMod > 0
                ? Math.Min(_config.ModApiMaxBytesPerMod, DefaultMaxTotalBytes)
                : DefaultMaxBytesPerMod;

        private int EffectiveMaxTotalBytes =>
            _config != null && _config.ModApiMaxTotalBytes > 0
                ? Math.Min(_config.ModApiMaxTotalBytes, DefaultMaxTotalBytes)
                : DefaultMaxTotalBytes;

        private ModStateStore(WorldDatabase db, ServerConfig config)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _config = config ?? new ServerConfig();
        }

        public ModStateStore(
            WorldDatabase db,
            EconomyEngine economy = null,
            WalJournal wal = null,
            ReceiptCache receipts = null,
            ServerConfig config = null,
            ServerPluginHost plugins = null,
            Action<string> log = null) : this(db, config)
        {
            _economy = economy;
            _wal = wal;
            _receipts = receipts;
            _plugins = plugins;
            _log = log;
            LoadFromSidecar(_db);
        }

        public long TotalBytes
        {
            get { lock (SyncRoot) { _walTx?.EnsureCommittedCutLocked(); return _totalBytes; } }
        }

        public int EntryCount
        {
            get
            {
                lock (SyncRoot)
                {
                    _walTx?.EnsureCommittedCutLocked();
                    int alive = 0;
                    foreach (var e in _entries.Values)
                    {
                        if (!e.Deleted) alive++;
                    }
                    return alive;
                }
            }
        }

        public static double TotalGameHours(int gameDay, float timeOfDay)
        {
            double tod = (!float.IsNaN(timeOfDay) && !float.IsInfinity(timeOfDay))
                ? Math.Max(0.0, Math.Min(24.0, (double)timeOfDay))
                : 0.0;
            return Math.Max(0, gameDay) * 24.0 + tod;
        }

        public bool HasParkedVessel(Guid vesselId)
        {
            if (vesselId == Guid.Empty) return false;
            lock (SyncRoot)
            {
                _walTx?.EnsureCommittedCutLocked();
                return _parkedGameHoursByVessel.ContainsKey(vesselId);
            }
        }

        public void RecordVesselParked(Guid vesselId, double gameTotalHours)
        {
            if (vesselId == Guid.Empty) return;
            lock (SyncRoot)
            {
                _parkedGameHoursByVessel[vesselId] = gameTotalHours;
            }
        }

        public void ClearVesselParked(Guid vesselId, double currentGameTotalHours, long nowUtcMs, out double elapsedGameHours, out double elapsedRealSeconds)
        {
            elapsedGameHours = 0.0;
            elapsedRealSeconds = 0.0;
            if (vesselId == Guid.Empty) return;
            lock (SyncRoot)
            {
                if (_parkedGameHoursByVessel.TryGetValue(vesselId, out double parkedHours))
                {
                    elapsedGameHours = Math.Max(0.0, currentGameTotalHours - parkedHours);
                    _parkedGameHoursByVessel.Remove(vesselId);
                }
                if (_db.Vessels.TryGetValue(vesselId, out VesselRecord vr))
                {
                    if (vr.ParkedAtUtcMs > 0L && nowUtcMs > vr.ParkedAtUtcMs)
                        elapsedRealSeconds = (nowUtcMs - vr.ParkedAtUtcMs) / 1000.0;
                    vr.ParkedAtUtcMs = 0L;
                }
            }
        }

        public bool TryGetGlobal(uint modId, ushort keyId, out byte[] value, out uint revision)
            => TryGetRaw(new ModStateKey { ModId = modId, Scope = ModStateScope.Global, KeyId = keyId, EntitySceneKey = "" }, out value, out revision);

        public bool TryGetVessel(Guid vesselId, uint modId, ushort keyId, out byte[] value, out uint revision)
            => TryGetRaw(new ModStateKey { ModId = modId, Scope = ModStateScope.Vessel, KeyId = keyId, EntityGuid = vesselId, EntitySceneKey = "" }, out value, out revision);

        public bool TryGetItem(uint itemId, uint modId, ushort keyId, out byte[] value, out uint revision)
            => TryGetRaw(new ModStateKey { ModId = modId, Scope = ModStateScope.Item, KeyId = keyId, EntityUInt = itemId, EntitySceneKey = "" }, out value, out revision);

        public bool TryGetPlayer(Guid playerId, uint modId, ushort keyId, out byte[] value, out uint revision)
            => TryGetRaw(new ModStateKey { ModId = modId, Scope = ModStateScope.Player, KeyId = keyId, EntityGuid = playerId, EntitySceneKey = "" }, out value, out revision);

        public bool TryGetScene(string sceneKey, uint modId, ushort keyId, out byte[] value, out uint revision)
            => TryGetRaw(new ModStateKey { ModId = modId, Scope = ModStateScope.Scene, KeyId = keyId, EntitySceneKey = ModIdHasher.SanitizeSceneKey(sceneKey) }, out value, out revision);

        internal bool MatchesSchema(uint modId, ushort schema)
        {
            lock (SyncRoot)
            {
                _walTx?.EnsureCommittedCutLocked();
                return MatchesSchemaLocked(modId, schema);
            }
        }

        private static ulong SchemaKey(uint modId, ushort schema) => ((ulong)modId << 16) | schema;

        private bool MatchesSchemaLocked(uint modId, ushort schema) =>
            schema != 0 && (!_bytesByModId.TryGetValue(modId, out long total) ||
                _bytesByModSchema.TryGetValue(SchemaKey(modId, schema), out long same) && same == total);

        // In the hosted world both predicates use SyncRoot, including the admission that publishes a cohort.
        // Persisted rows alone cannot protect an active namespace before its first write.
        internal Func<uint, ushort, bool> MatchesActiveSchema;
        private bool MatchesWritableSchemaLocked(uint modId, ushort schema) =>
            MatchesSchemaLocked(modId, schema) && (MatchesActiveSchema?.Invoke(modId, schema) ?? true);

        private bool RejectSchemaLocked(ModStateWriteMsg msg, ushort schema, out OperationReceiptMsg failure)
        {
            failure = MatchesWritableSchemaLocked(msg.ModId, schema) ? null :
                MakeReceipt(msg.ClientRequestGuid, OperationReceiptStatus.Rejected, "Stored mod state or active peers use another schema.");
            return failure != null;
        }

        // The legacy, untyped server state API writes schema 1 unless its plugin declares an endpoint.
        private ushort ServerSchema(uint modId) => _plugins != null && _plugins.HasEndpoint(modId, out ushort schema) ? schema : (ushort)1;

        private bool TryGetRaw(ModStateKey key, out byte[] value, out uint revision)
        {
            lock (SyncRoot)
            {
                _walTx?.EnsureCommittedCutLocked();
                if (MatchesWritableSchemaLocked(key.ModId, ServerSchema(key.ModId)) &&
                    _entries.TryGetValue(key, out StoredModEntry existing) && !existing.Deleted)
                {
                    value = (byte[])(existing.Value ?? Array.Empty<byte>()).Clone();
                    revision = existing.Revision;
                    return true;
                }
            }
            value = null;
            revision = 0u;
            return false;
        }

        internal event Action<ModStateDeltaEntry> ServerPluginDeltaEmitted;
        /// <summary>The NetId responsible for a key, or 0. Without it only the player's own state can be written under ScopeAuthorityOnly.</summary>
        internal Func<ModStateKey, uint> ScopeAuthority;
        internal Action<WorldDatabase, DurableWorldFeatures> FenceVittlesItems;
        private bool TryFenceVittlesItems(uint modId)
        {
            if (modId != GalleyScopedItem.ModId || _wal == null) return true;
            if (_wal.CanWriteDurableFeature(DurableWorldFeatures.VittlesScopedItemsV1)) return true;
            if (!_db.IsDurableCommandWorld || (_db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) != 0) return false;
            FenceVittlesItems?.Invoke(_db, DurableWorldFeatures.VittlesScopedItemsV1);
            return _wal.CanWriteDurableFeature(DurableWorldFeatures.VittlesScopedItemsV1);
        }

        public List<StoredModKeyInfo> EnumerateKeys(uint modId, ModStateScope? scope = null)
        {
            var result = new List<StoredModKeyInfo>();
            if (modId == 0u || modId == SystemPeerDirectoryModId || modId == WorldServerHost.SystemServerEndpointsModId)
                return result;

            lock (SyncRoot)
            {
                _walTx?.EnsureCommittedCutLocked();
                foreach (StoredModEntry entry in _entries.Values)
                {
                    if (entry.Deleted || entry.Key.ModId != modId) continue;
                    if (scope.HasValue && entry.Key.Scope != scope.Value) continue;
                    result.Add(new StoredModKeyInfo
                    {
                        Scope = entry.Key.Scope,
                        KeyId = entry.Key.KeyId,
                        EntityGuid = entry.Key.EntityGuid,
                        EntityUInt = entry.Key.EntityUInt,
                        SceneKey = entry.Key.EntitySceneKey ?? "",
                        Revision = entry.Revision,
                        ValueBytes = entry.Value != null ? entry.Value.Length : 0,
                        Visibility = entry.Visibility,
                        WritePolicy = entry.WritePolicy,
                        Persistent = entry.Persistent,
                    });
                }
            }
            return result;
        }

        public bool TrySubmitServerTransaction(
            uint modId,
            IReadOnlyList<ServerStateWriteOp> ops,
            out uint[] newRevisions,
            out string error)
        {
            newRevisions = Array.Empty<uint>();
            error = "";
            if (modId == 0u || modId == SystemPeerDirectoryModId || modId == WorldServerHost.SystemServerEndpointsModId)
            {
                error = "Invalid or reserved ModId.";
                return false;
            }
            if (ops == null || ops.Count == 0 || ops.Count > ModStateWriteMsg.MaxOpsPerWrite)
            {
                error = "Transaction must contain 1.." + ModStateWriteMsg.MaxOpsPerWrite + " ops.";
                return false;
            }

            long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var emittedDeltas = new List<ModStateDeltaEntry>(ops.Count);
            lock (SyncRoot)
            {
                _walTx?.EnsureCommittedCutLocked();
                _wal?.EnsureNonMutatingReadIsClosed();

                ushort schema = ServerSchema(modId);
                if (!MatchesWritableSchemaLocked(modId, schema))
                {
                    error = "Stored mod state or active peers use another schema.";
                    return false;
                }
                var stagedRevisions = new Dictionary<ModStateKey, uint>();
                var stagedKeys = new Dictionary<ModStateKey, StagedKeyQuotaState>(ops.Count);
                var stagedEntityDeltas = new Dictionary<ModEntityQuotaKey, int>(ops.Count);
                var prepared = new List<PreparedOp>(ops.Count);
                long batchByteDelta = 0L;
                int stagedNewDictEntries = 0;
                uint stagedHw = _highWaterRevisionByMod.TryGetValue(modId, out uint prevHw) ? prevHw : 0u;
                bool anyPersistent = false;

                for (int i = 0; i < ops.Count; i++)
                {
                    ServerStateWriteOp op = ops[i];
                    if (op == null || !Enum.IsDefined(typeof(ModVisibility), op.Visibility) ||
                        !Enum.IsDefined(typeof(ModWritePolicy), op.WritePolicy))
                    {
                        error = "Invalid op metadata at index " + i + ".";
                        return false;
                    }
                    byte[] val = op.Delete ? Array.Empty<byte>() : (op.Value ?? Array.Empty<byte>());
                    if (val.Length > ModStateWriteOp.MaxValueBytes)
                    {
                        error = "Value exceeds " + ModStateWriteOp.MaxValueBytes + " bytes at index " + i + ".";
                        return false;
                    }
                    ModStateKey key = CanonicalizeKey(modId, op.Scope, op.KeyId, op.EntityGuid, op.EntityUInt, op.SceneKey, out string canonErr);
                    if (!string.IsNullOrEmpty(canonErr))
                    {
                        error = canonErr;
                        return false;
                    }

                    _entries.TryGetValue(key, out StoredModEntry existing);
                    uint currentRev = stagedRevisions.TryGetValue(key, out uint sRev)
                        ? sRev
                        : ((existing != null && !existing.Deleted) ? existing.Revision : 0u);
                    if (op.ExpectedRevision.HasValue && op.ExpectedRevision.Value != currentRev)
                    {
                        error = "CAS conflict at op " + i + ": expected revision " + op.ExpectedRevision.Value + ", actual " + currentRev + ".";
                        return false;
                    }

                    if (!CheckKeyQuotasLocked(key, op.Delete, val.Length, out string quotaErr, stagedKeys, stagedEntityDeltas, ref batchByteDelta, ref stagedNewDictEntries))
                    {
                        error = quotaErr;
                        return false;
                    }

                    uint nextRev = Math.Max(stagedHw, currentRev) + 1u;
                    if (nextRev == 0u) nextRev = 1u;
                    stagedHw = nextRev;
                    stagedRevisions[key] = nextRev;
                    if (op.Persistent || (existing != null && existing.Persistent))
                        anyPersistent = true;

                    prepared.Add(new PreparedOp
                    {
                        Key = key,
                        SchemaVersion = schema,
                        Visibility = op.Visibility,
                        WritePolicy = op.WritePolicy,
                        Persistent = op.Persistent,
                        Delete = op.Delete,
                        Value = val,
                        NewRevision = nextRev,
                    });
                }

                if (anyPersistent && _wal != null && !TryFenceVittlesItems(modId)) return false;
                if (anyPersistent && _wal != null)
                    CommitServerWalOpsLocked(modId, prepared, nowUtcMs, emittedDeltas);
                else
                    ApplyPreparedOpsLocked(prepared, nowUtcMs, fromPlugin: true, emittedDeltas);

                newRevisions = new uint[prepared.Count];
                for (int i = 0; i < prepared.Count; i++)
                    newRevisions[i] = prepared[i].NewRevision;
            }

            for (int i = 0; i < emittedDeltas.Count; i++)
            {
                try { ServerPluginDeltaEmitted?.Invoke(emittedDeltas[i]); } catch { }
            }
            return true;
        }

        public bool TryWriteState(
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
            out uint newRevision)
        {
            return TryWriteStateCore(
                modId,
                scope,
                keyId,
                entityGuid,
                entityUInt,
                sceneKey,
                value,
                visibility,
                writePolicy,
                persistent,
                delete,
                allowSystemEndpoints: false,
                out newRevision);
        }

        internal bool TryWriteSystemState(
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
            out uint newRevision)
        {
            return TryWriteStateCore(
                modId,
                scope,
                keyId,
                entityGuid,
                entityUInt,
                sceneKey,
                value,
                visibility,
                writePolicy,
                persistent,
                delete,
                allowSystemEndpoints: true,
                out newRevision);
        }

        private bool TryWriteStateCore(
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
            bool allowSystemEndpoints,
            out uint newRevision)
        {
            newRevision = 0u;
            if (modId == 0u || modId == SystemPeerDirectoryModId ||
                (!allowSystemEndpoints && modId == WorldServerHost.SystemServerEndpointsModId))
                return false;
            if (!Enum.IsDefined(typeof(ModVisibility), visibility) ||
                !Enum.IsDefined(typeof(ModWritePolicy), writePolicy))
                return false;

            byte[] val = delete ? Array.Empty<byte>() : (value ?? Array.Empty<byte>());
            if (val.Length > ModStateWriteOp.MaxValueBytes)
                return false;

            long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            ModStateDeltaEntry emittedDelta = null;
            lock (SyncRoot)
            {
                _walTx?.EnsureCommittedCutLocked();
                _wal?.EnsureNonMutatingReadIsClosed();
                ushort schema = ServerSchema(modId);
                if (!MatchesWritableSchemaLocked(modId, schema)) return false;
                ModStateKey key = CanonicalizeKey(modId, scope, keyId, entityGuid, entityUInt, sceneKey, out string canonError);
                if (!string.IsNullOrEmpty(canonError))
                    return false;

                var stagedKeys = new Dictionary<ModStateKey, StagedKeyQuotaState>(1);
                var stagedEntityDeltas = new Dictionary<ModEntityQuotaKey, int>(1);
                long stagedTotalBytes = 0L;
                int stagedNewDictEntries = 0;
                if (!CheckKeyQuotasLocked(key, delete, val.Length, out _, stagedKeys, stagedEntityDeltas, ref stagedTotalBytes, ref stagedNewDictEntries))
                    return false;

                _entries.TryGetValue(key, out StoredModEntry existing);
                bool needsWal = _wal != null && (persistent || (existing != null && existing.Persistent));
                if (needsWal)
                {
                    if (!TryFenceVittlesItems(modId)) return false;
                    uint hw = _highWaterRevisionByMod.TryGetValue(key.ModId, out uint prevHw) ? prevHw : 0u;
                    uint nextRev = Math.Max(hw, existing != null ? existing.Revision : 0u) + 1u;
                    if (nextRev == 0u) nextRev = 1u;

                    var prepared = new List<PreparedOp>(1)
                    {
                        new PreparedOp
                        {
                            Key = key,
                            SchemaVersion = schema,
                            Visibility = visibility,
                            WritePolicy = writePolicy,
                            Persistent = persistent,
                            Delete = delete,
                            Value = val,
                            NewRevision = nextRev,
                        }
                    };
                    var deltasOut = new List<ModStateDeltaEntry>(1);
                    CommitServerWalOpsLocked(modId, prepared, nowUtcMs, deltasOut);
                    newRevision = nextRev;
                    if (deltasOut.Count > 0) emittedDelta = deltasOut[0];
                }
                else
                {
                    newRevision = ApplySingleMutationLocked(
                        key,
                        schemaVersion: schema,
                        visibility,
                        writePolicy,
                        persistent,
                        delete,
                        fromPlugin: true,
                        val,
                        nowUtcMs,
                        out emittedDelta);
                }
            }

            if (emittedDelta != null)
            {
                try { ServerPluginDeltaEmitted?.Invoke(emittedDelta); } catch { }
            }
            return true;
        }

        private void CommitServerWalOpsLocked(uint modId, List<PreparedOp> prepared, long nowUtcMs, List<ModStateDeltaEntry> deltasOut)
        {
            uint[] newRevs = new uint[prepared.Count];
            for (int i = 0; i < prepared.Count; i++)
                newRevs[i] = prepared[i].NewRevision;

            byte[] resultPayload = EncodeTransactionResultPayload(newRevs);
            byte[] facts = EncodeWalFacts(modId, prepared);

            if (_economy != null)
            {
                _economy.CommitExternalWalTransaction(
                    WalOpKind.ModStateTransaction,
                    Guid.Empty,
                    Guid.Empty,
                    nowUtcMs,
                    facts,
                    resultPayload,
                    opId =>
                    {
                        ApplyPreparedOpsLocked(prepared, nowUtcMs, fromPlugin: true, deltasOut);
                        _economy.AdvanceExternalOp(opId);
                    });
            }
            else if (_wal != null)
            {
                ulong nextOpId = Math.Max(_wal.LastOperationId, _db.LastOperationId) + 1;
                _wal.AppendAndApply(new WalRecord
                {
                    OperationId = nextOpId,
                    OpKind = (ushort)WalOpKind.ModStateTransaction,
                    PlayerId = Guid.Empty,
                    ClientRequestGuid = Guid.Empty,
                    UtcMs = nowUtcMs,
                    Facts = facts,
                    Receipt = resultPayload,
                }, op =>
                {
                    ApplyPreparedOpsLocked(prepared, nowUtcMs, fromPlugin: true, deltasOut);
                    _db.LastOperationId = op;
                    _db.DomainRevision++;
                });
            }
            else
            {
                ApplyPreparedOpsLocked(prepared, nowUtcMs, fromPlugin: true, deltasOut);
            }
        }

        public bool ApplyClientWrite(
            Guid playerId,
            uint actorNetId,
            ActiveBubble senderBubble,
            bool senderIsBubbleLeader,
            uint senderBubbleEpoch,
            ModCapabilityEntry[] ignoredUnused,
            ModRegistrationRecord[] negotiatedClientMods,
            ModStateWriteMsg msg,
            long nowUtcMs,
            out OperationReceiptMsg receipt,
            out List<ModStateDeltaEntry> emittedDeltas)
        {
            receipt = null;
            var deltasOut = new List<ModStateDeltaEntry>();
            emittedDeltas = deltasOut;
            if (msg == null || msg.ModId == 0u || msg.ModId == SystemPeerDirectoryModId || msg.ModId == WorldServerHost.SystemServerEndpointsModId)
            {
                receipt = MakeReceipt(msg?.ClientRequestGuid ?? Guid.Empty, OperationReceiptStatus.Rejected, "Invalid ModId.");
                return false;
            }
            if (msg.Ops == null || msg.Ops.Length > ModStateWriteMsg.MaxOpsPerWrite)
            {
                receipt = MakeReceipt(msg.ClientRequestGuid, OperationReceiptStatus.Rejected, "Invalid ModStateWrite operation count.");
                return false;
            }

            ushort modSchema = 1;
            if (!HasNegotiatedMod(negotiatedClientMods, msg.ModId, out modSchema))
            {
                receipt = MakeReceipt(msg.ClientRequestGuid, OperationReceiptStatus.Rejected, "Mod is not negotiated on this session.");
                return false;
            }

            bool durableWal = msg.WriteMode == ModStateWriteMode.DurableWalTransaction;
            // Read-only receipt status query: DurableWalTransaction with 0 ops and a non-empty ClientRequestGuid.
            // Never mutates state, never writes WAL, and never leaks receipts belonging to another mod or domain.
            if (msg.Ops.Length == 0)
            {
                if (!durableWal || playerId == Guid.Empty || msg.ClientRequestGuid == Guid.Empty)
                {
                    receipt = MakeReceipt(msg.ClientRequestGuid, OperationReceiptStatus.Rejected, "Invalid ModStateWrite operation count.");
                    return false;
                }
                lock (SyncRoot)
                {
                    _walTx?.EnsureCommittedCutLocked();
                    _wal?.EnsureNonMutatingReadIsClosed();
                    if (RejectSchemaLocked(msg, modSchema, out receipt)) return false;
                    if (TryGetCachedExternalReceiptLocked(playerId, msg.ClientRequestGuid, nowUtcMs,
                        out OperationReceiptMsg found, out ushort foundOpKind) &&
                        foundOpKind == (ushort)WalOpKind.ModStateTransaction)
                    {
                        if (!TryDecodeTransactionReceiptMetadata(found.ResultPayload, out uint cachedModId, out _) ||
                            cachedModId == msg.ModId)
                        {
                            receipt = found;
                            return false;
                        }
                    }
                }
                receipt = MakeReceipt(msg.ClientRequestGuid, OperationReceiptStatus.UnknownOrArchived,
                    "Transaction receipt not found or archived.");
                return false;
            }

            // The paid deed namespace has one writer: the coupled wallet + state transaction.
            if (msg.ModId == PlayerHomeDeed.Mod)
            {
                receipt = MakeReceipt(msg.ClientRequestGuid, OperationReceiptStatus.Rejected, "Home deeds require a purchase or adoption.");
                return false;
            }
            for (int i = 0; i < msg.Ops.Length; i++)
            {
                ModStateWriteOp checkOp = msg.Ops[i];
                if (checkOp == null ||
                    !Enum.IsDefined(typeof(ModVisibility), checkOp.Visibility) ||
                    !Enum.IsDefined(typeof(ModWritePolicy), checkOp.WritePolicy))
                {
                    receipt = MakeReceipt(msg.ClientRequestGuid, OperationReceiptStatus.Rejected, "Invalid ModStateWrite op metadata.");
                    return false;
                }
            }

            List<ModStateWriteHookContext> hookContexts = null;
            if (_plugins != null)
            {
                hookContexts = new List<ModStateWriteHookContext>(msg.Ops.Length);
                lock (SyncRoot)
                {
                    _walTx?.EnsureCommittedCutLocked();
                    _wal?.EnsureNonMutatingReadIsClosed();
                    if (RejectSchemaLocked(msg, modSchema, out receipt)) return false;
                    byte[] preHookHash = durableWal && msg.ClientRequestGuid != Guid.Empty
                        ? ComputeCanonicalRequestHashLocked(msg.ModId, msg.Ops)
                        : null;
                    if (durableWal && msg.ClientRequestGuid != Guid.Empty &&
                        TryResolveCachedWriteReceiptLocked(playerId, msg.ModId, msg.ClientRequestGuid, preHookHash, nowUtcMs, out OperationReceiptMsg cached))
                    {
                        receipt = cached;
                        return false;
                    }

                    for (int i = 0; i < msg.Ops.Length; i++)
                    {
                        ModStateWriteOp op = msg.Ops[i];
                        bool isDelete = (op.OpFlags & ModStateOpFlags.Delete) != 0;
                        byte[] val = isDelete ? Array.Empty<byte>() : (op.Value ?? Array.Empty<byte>());
                        if (val.Length > ModStateWriteOp.MaxValueBytes)
                        {
                            receipt = MakeReceipt(msg.ClientRequestGuid, OperationReceiptStatus.Rejected, "Value exceeds 8192 bytes.");
                            return false;
                        }
                        ModStateKey preKey = CanonicalizeKey(msg.ModId, op.Scope, op.KeyId, op.EntityGuid, op.EntityUInt, op.EntitySceneKey, out string canonError);
                        if (!string.IsNullOrEmpty(canonError))
                        {
                            receipt = MakeReceipt(msg.ClientRequestGuid, OperationReceiptStatus.Rejected, canonError);
                            return false;
                        }
                        hookContexts.Add(new ModStateWriteHookContext
                        {
                            PlayerId = playerId,
                            ActorNetId = actorNetId,
                            ModId = msg.ModId,
                            IsDurableWal = durableWal,
                            Scope = preKey.Scope,
                            KeyId = preKey.KeyId,
                            EntityGuid = preKey.EntityGuid,
                            EntityUInt = preKey.EntityUInt,
                            EntitySceneKey = preKey.EntitySceneKey,
                            IsDelete = isDelete,
                            ValueBytes = val.Length,
                        });
                    }
                }

                for (int i = 0; i < hookContexts.Count; i++)
                {
                    ModHookVerdict hookVerdict = _plugins.EvaluateBeforeModStateWrite(hookContexts[i]);
                    if (hookVerdict.IsDenied)
                    {
                        receipt = MakeReceipt(msg.ClientRequestGuid, OperationReceiptStatus.Rejected, hookVerdict.Reason);
                        return false;
                    }
                }
            }

            lock (SyncRoot)
            {
                _walTx?.EnsureCommittedCutLocked();
                _wal?.EnsureNonMutatingReadIsClosed();
                if (RejectSchemaLocked(msg, modSchema, out receipt)) return false;
                byte[] requestHash = durableWal && msg.ClientRequestGuid != Guid.Empty
                    ? ComputeCanonicalRequestHashLocked(msg.ModId, msg.Ops)
                    : null;
                if (durableWal && msg.ClientRequestGuid != Guid.Empty &&
                    TryResolveCachedWriteReceiptLocked(playerId, msg.ModId, msg.ClientRequestGuid, requestHash, nowUtcMs, out OperationReceiptMsg cached))
                {
                    receipt = cached;
                    return false;
                }

                if (!TryStageClientOpsLocked(playerId, actorNetId, senderBubble, senderIsBubbleLeader,
                    senderBubbleEpoch, msg, modSchema, durableWal, null, out var prepared, out receipt)) return false;

                if (msg.ModId == GalleyScopedItem.ModId && (!durableWal || !TryFenceVittlesItems(msg.ModId)))
                {
                    receipt = MakeReceipt(msg.ClientRequestGuid, OperationReceiptStatus.Rejected, "Vittles item storage requires a durable world.");
                    return false;
                }
                uint[] newRevs = new uint[prepared.Count];
                for (int i = 0; i < prepared.Count; i++)
                    newRevs[i] = prepared[i].NewRevision;

                byte[] resultPayload = EncodeTransactionResultPayload(newRevs, msg.ModId, requestHash);

                if (durableWal && _wal != null)
                {
                    byte[] facts = EncodeWalFacts(msg.ModId, prepared);
                    if (_economy != null)
                    {
                        receipt = _economy.CommitExternalWalTransaction(
                            WalOpKind.ModStateTransaction,
                            playerId,
                            msg.ClientRequestGuid,
                            nowUtcMs,
                            facts,
                            resultPayload,
                            opId =>
                            {
                                ApplyPreparedOpsLocked(prepared, nowUtcMs, fromPlugin: false, deltasOut);
                                _economy.AdvanceExternalOp(opId);
                            });
                    }
                    else
                    {
                        ulong nextOpId = Math.Max(_wal.LastOperationId, _db.LastOperationId) + 1;
                        _wal.AppendAndApply(new WalRecord
                        {
                            OperationId = nextOpId,
                            OpKind = (ushort)WalOpKind.ModStateTransaction,
                            PlayerId = playerId,
                            ClientRequestGuid = msg.ClientRequestGuid,
                            UtcMs = nowUtcMs,
                            Facts = facts,
                            Receipt = resultPayload,
                        }, op =>
                        {
                            ApplyPreparedOpsLocked(prepared, nowUtcMs, fromPlugin: false, deltasOut);
                            _db.LastOperationId = op;
                            _db.DomainRevision++;
                            _receipts?.Add(new OperationReceiptRecord
                            {
                                OperationId = op,
                                PlayerId = playerId,
                                ClientRequestGuid = msg.ClientRequestGuid,
                                OpKind = (ushort)WalOpKind.ModStateTransaction,
                                Status = (byte)OperationReceiptStatus.Applied,
                                DomainRevision = _db.DomainRevision,
                                UtcMs = nowUtcMs,
                                ResultPayload = resultPayload,
                            });
                        });
                        receipt = new OperationReceiptMsg
                        {
                            OperationId = nextOpId,
                            ClientRequestGuid = msg.ClientRequestGuid,
                            Status = (byte)OperationReceiptStatus.Applied,
                            DomainRevision = _db.DomainRevision,
                            ResultPayload = resultPayload,
                        };
                    }
                }
                else
                {
                    ApplyPreparedOpsLocked(prepared, nowUtcMs, fromPlugin: false, deltasOut);
                    if (msg.ClientRequestGuid != Guid.Empty)
                    {
                        receipt = new OperationReceiptMsg
                        {
                            OperationId = 0UL,
                            ClientRequestGuid = msg.ClientRequestGuid,
                            Status = (byte)OperationReceiptStatus.Applied,
                            DomainRevision = _db.DomainRevision,
                            ResultPayload = resultPayload,
                        };
                    }
                }
                return true;
            }
        }

        private bool TryStageClientOpsLocked(Guid playerId, uint actorNetId, ActiveBubble senderBubble,
            bool senderIsBubbleLeader, uint senderBubbleEpoch, ModStateWriteMsg msg, ushort modSchema,
            bool durableWal, HashSet<ModStateWriteOp> creatingRows, out List<PreparedOp> prepared, out OperationReceiptMsg receipt)
        {
            prepared = null;
            if (RejectSchemaLocked(msg, modSchema, out receipt)) return false;
            // Stage validation across all operations atomically before mutating state or high-water revisions
            var stagedRevisions = new Dictionary<ModStateKey, uint>();
            var stagedMeta = new Dictionary<ModStateKey, KeyValuePair<ModVisibility, ModWritePolicy>>();
            var stagedKeyQuota = new Dictionary<ModStateKey, StagedKeyQuotaState>();
            var stagedEntityKeyDeltas = new Dictionary<ModEntityQuotaKey, int>();
            prepared = new List<PreparedOp>(msg.Ops.Length);
            var conflictRevisions = new uint[msg.Ops.Length];
            long batchByteDelta = 0L;
            int batchNewDictEntries = 0;
            uint stagedModHighWater = _highWaterRevisionByMod.TryGetValue(msg.ModId, out uint prevModHw) ? prevModHw : 0u;

            for (int i = 0; i < msg.Ops.Length; i++)
            {
                ModStateWriteOp op = msg.Ops[i];
                if (op == null)
                {
                    receipt = MakeReceipt(msg.ClientRequestGuid, OperationReceiptStatus.Rejected, "Null op in ModStateWrite.");
                    return false;
                }

                bool isDelete = (op.OpFlags & ModStateOpFlags.Delete) != 0;
                bool checkCas = (op.OpFlags & ModStateOpFlags.CheckExpectedRevision) != 0;
                bool persistent = (op.OpFlags & ModStateOpFlags.Persistent) != 0;
                byte[] val = isDelete ? Array.Empty<byte>() : (op.Value ?? Array.Empty<byte>());
                if (val.Length > ModStateWriteOp.MaxValueBytes)
                {
                    receipt = MakeReceipt(msg.ClientRequestGuid, OperationReceiptStatus.Rejected, "Value exceeds 8192 bytes.");
                    return false;
                }

                ModStateKey key = CanonicalizeKey(msg.ModId, op.Scope, op.KeyId, op.EntityGuid, op.EntityUInt, op.EntitySceneKey, out string canonError);
                if (!string.IsNullOrEmpty(canonError))
                {
                    receipt = MakeReceipt(msg.ClientRequestGuid, OperationReceiptStatus.Rejected, canonError);
                    return false;
                }

                _entries.TryGetValue(key, out StoredModEntry existing);
                bool hasStagedMeta = stagedMeta.TryGetValue(key, out KeyValuePair<ModVisibility, ModWritePolicy> prevMeta);
                ModVisibility effectiveVisibility = existing != null ? existing.Visibility : (hasStagedMeta ? prevMeta.Key : op.Visibility);
                ModWritePolicy effectivePolicy = existing != null ? existing.WritePolicy : (hasStagedMeta ? prevMeta.Value : op.WritePolicy);

                // The initial row of an item allocated in this exact operation has no pre-existing
                // scope authority. No other write, existing row, or guessed entity ID may use this exception.
                bool newlyCreated = creatingRows != null && creatingRows.Contains(op) && existing == null &&
                    !hasStagedMeta && key.Scope == ModStateScope.Item && !isDelete;
                if (creatingRows != null && creatingRows.Contains(op) && !newlyCreated)
                {
                    receipt = MakeReceipt(msg.ClientRequestGuid, OperationReceiptStatus.Conflict, "The new item's mod state key is not empty.");
                    return false;
                }
                if (!newlyCreated && !AuthorizeClientWrite(playerId, actorNetId, senderBubble, senderIsBubbleLeader, senderBubbleEpoch, msg.BubbleEpoch, effectivePolicy, key, durableWal, checkCas))
                {
                    receipt = MakeReceipt(msg.ClientRequestGuid, OperationReceiptStatus.Rejected, "Write policy denies modification.");
                    return false;
                }

                if (checkCas)
                {
                    uint currentRev = stagedRevisions.TryGetValue(key, out uint sRev)
                        ? sRev
                        : ((existing != null && !existing.Deleted) ? existing.Revision : 0u);
                    if (op.ExpectedRevision != currentRev)
                    {
                        for (int r = 0; r < msg.Ops.Length; r++)
                        {
                            ModStateWriteOp rop = msg.Ops[r];
                            if (rop == null) continue;
                            ModStateKey rk = CanonicalizeKey(msg.ModId, rop.Scope, rop.KeyId, rop.EntityGuid, rop.EntityUInt, rop.EntitySceneKey, out _);
                            conflictRevisions[r] = (_entries.TryGetValue(rk, out StoredModEntry re) && !re.Deleted) ? re.Revision : 0u;
                        }
                        receipt = new OperationReceiptMsg
                        {
                            OperationId = 0UL,
                            ClientRequestGuid = msg.ClientRequestGuid,
                            Status = (byte)OperationReceiptStatus.Conflict,
                            DomainRevision = _db.DomainRevision,
                            ResultPayload = EncodeTransactionResultPayload(conflictRevisions),
                        };
                        return false;
                    }
                }

                if (!CheckKeyQuotasLocked(key, isDelete, val.Length, out string quotaError, stagedKeyQuota, stagedEntityKeyDeltas, ref batchByteDelta, ref batchNewDictEntries))
                {
                    receipt = MakeReceipt(msg.ClientRequestGuid, OperationReceiptStatus.Rejected, quotaError);
                    return false;
                }

                uint baselineRev = stagedRevisions.TryGetValue(key, out uint priorStaged)
                    ? priorStaged
                    : ((existing != null && !existing.Deleted) ? existing.Revision : 0u);
                uint nextRev = Math.Max(stagedModHighWater, baselineRev) + 1u;
                if (nextRev == 0u) nextRev = 1u;
                stagedModHighWater = nextRev;
                stagedRevisions[key] = nextRev;
                if (!hasStagedMeta && existing == null && !isDelete)
                    stagedMeta[key] = new KeyValuePair<ModVisibility, ModWritePolicy>(effectiveVisibility, effectivePolicy);

                prepared.Add(new PreparedOp
                {
                    Key = key,
                    SchemaVersion = modSchema,
                    Visibility = effectiveVisibility,
                    WritePolicy = effectivePolicy,
                    Persistent = persistent,
                    Delete = isDelete,
                    Value = val,
                    NewRevision = nextRev,
                });
            }
            return true;
        }

        public void ApplyWalReplay(WalRecord record)
        {
            if (record == null || record.OpKind != (ushort)WalOpKind.ModStateTransaction)
                return;

            lock (SyncRoot)
            {
                if (record.OperationId <= _db.LastOperationId)
                    return;

                if (record.Facts != null && record.Facts.Length > 0)
                {
                    using (var ms = new MemoryStream(record.Facts, false))
                    using (var br = new BinaryReader(ms, Encoding.UTF8, true))
                    {
                        byte version = br.ReadByte();
                        bool strictTransferReplay = _walTx?.StrictTransferReplay == true;
                        if (strictTransferReplay && version != 1)
                            throw new InvalidDataException("Unsupported ModStateTransaction facts version.");
                        if (version == 1)
                        {
                            uint modId = br.ReadUInt32();
                            strictTransferReplay |= modId == GalleyScopedItem.ModId;
                            int count = br.ReadUInt16();
                            if (modId == GalleyScopedItem.ModId && (count == 0 || !_db.IsDurableCommandWorld))
                                throw new InvalidDataException("Invalid Vittles item WAL record.");
                            for (int i = 0; i < count && (strictTransferReplay || ms.Position < ms.Length); i++)
                            {
                                var scope = (ModStateScope)br.ReadByte();
                                ushort keyId = br.ReadUInt16();
                                Guid entityGuid = new Guid(br.ReadBytes(16));
                                uint entityUInt = br.ReadUInt32();
                                string sceneKey = br.ReadString();
                                ushort schemaVer = br.ReadUInt16();
                                var vis = (ModVisibility)br.ReadByte();
                                var pol = (ModWritePolicy)br.ReadByte();
                                bool persistent = br.ReadBoolean();
                                bool delete = br.ReadBoolean();
                                uint newRev = br.ReadUInt32();
                                int valLen = br.ReadInt32();
                                if (valLen < 0 || valLen > ModStateWriteOp.MaxValueBytes || ms.Position + valLen > ms.Length)
                                    throw new InvalidDataException("Truncated ModStateTransaction WAL value.");
                                byte[] val = valLen == 0 ? Array.Empty<byte>() : br.ReadBytes(valLen);

                                var key = new ModStateKey
                                {
                                    ModId = modId,
                                    Scope = scope,
                                    KeyId = keyId,
                                    EntityGuid = entityGuid,
                                    EntityUInt = entityUInt,
                                    EntitySceneKey = scope == ModStateScope.Scene ? sceneKey : "",
                                };
                                ApplyExactRevisionLocked(key, schemaVer, vis, pol, persistent, delete, fromPlugin: false, val, record.UtcMs, newRev);
                            }
                            if (strictTransferReplay && ms.Position != ms.Length)
                                throw new InvalidDataException("A mod operation contains unconsumed facts.");
                            if (modId == GalleyScopedItem.ModId)
                                _db.Sidecars[DurableWorldLayout.FeatureSidecar] = DurableWorldLayout.Encode(_db.RequiredDurableFeatures | DurableWorldFeatures.VittlesScopedItemsV1);
                        }
                    }
                }

                _db.LastOperationId = record.OperationId;
                _db.DomainRevision++;
            }
        }

        public List<ModStateBaselineMsg> BuildWorldJoinBaselines(
            Guid viewerPlayerId,
            ModRegistrationRecord[] viewerMods,
            ActiveBubble viewerBubble,
            IReadOnlyList<ModStateDeltaEntry> systemPeerEntries = null,
            double elapsedGameHours = 0.0,
            double elapsedRealSeconds = 0.0)
        {
            var list = new List<ModStateDeltaEntry>();
            if (systemPeerEntries != null)
            {
                for (int i = 0; i < systemPeerEntries.Count; i++)
                    list.Add(systemPeerEntries[i]);
            }

            lock (SyncRoot)
            {
                _walTx?.EnsureCommittedCutLocked();
                var matchedMods = CompatibleModIdsLocked(viewerMods);
                var bubbleVesselIds = new HashSet<Guid>();
                if (viewerBubble != null)
                {
                    for (int i = 0; i < viewerBubble.SimulatedBoatIndices.Count; i++)
                    {
                        if (_db.TryGetVesselByBoatIndex(viewerBubble.SimulatedBoatIndices[i], out VesselRecord bvr))
                            bubbleVesselIds.Add(bvr.VesselId);
                    }
                }

                foreach (StoredModEntry entry in _entries.Values)
                {
                    if (entry.Deleted || !matchedMods.Contains(entry.Key.ModId))
                        continue;

                    if (entry.Visibility == ModVisibility.OwnerOnly)
                    {
                        if (entry.Key.Scope != ModStateScope.Player || entry.Key.EntityGuid != viewerPlayerId)
                            continue;
                    }
                    else if (entry.Visibility == ModVisibility.BubbleOnly)
                    {
                        if (entry.Key.Scope == ModStateScope.Player)
                        {
                            if (viewerBubble == null || entry.Key.EntityGuid == Guid.Empty ||
                                !_db.Players.TryGetValue(entry.Key.EntityGuid, out PlayerRecord spr) ||
                                spr.CurrentNetId == 0u || !viewerBubble.MemberNetIds.Contains(spr.CurrentNetId))
                                continue;
                        }
                        else if (!IsEntryInVesselSet(entry, bubbleVesselIds))
                        {
                            continue;
                        }
                    }

                    ushort boatIdx = ResolveBoatIndexLocked(entry.Key);
                    list.Add(entry.ToDelta(boatIdx));
                }
            }

            return PackBaselines(ModBaselineReason.WorldJoin, elapsedGameHours, elapsedRealSeconds, list);
        }

        public List<ModStateBaselineMsg> BuildVesselScopeBaselines(
            ModBaselineReason reason,
            ModRegistrationRecord[] viewerMods,
            IReadOnlyList<ushort> targetBoatIndices,
            double elapsedGameHours,
            double elapsedRealSeconds)
        {
            if (targetBoatIndices == null || targetBoatIndices.Count == 0)
                return new List<ModStateBaselineMsg>();

            var list = new List<ModStateDeltaEntry>();

            lock (SyncRoot)
            {
                _walTx?.EnsureCommittedCutLocked();
                var matchedMods = CompatibleModIdsLocked(viewerMods);
                var vesselIds = new HashSet<Guid>();
                for (int i = 0; i < targetBoatIndices.Count; i++)
                {
                    if (_db.TryGetVesselByBoatIndex(targetBoatIndices[i], out VesselRecord vr))
                        vesselIds.Add(vr.VesselId);
                }

                foreach (StoredModEntry entry in _entries.Values)
                {
                    if (entry.Deleted || !matchedMods.Contains(entry.Key.ModId))
                        continue;
                    if (entry.Visibility == ModVisibility.OwnerOnly)
                        continue;
                    if (!IsEntryInVesselSet(entry, vesselIds))
                        continue;

                    ushort boatIdx = ResolveBoatIndexLocked(entry.Key);
                    list.Add(entry.ToDelta(boatIdx));
                }
            }

            if (list.Count == 0 && reason != ModBaselineReason.VesselHandover && reason != ModBaselineReason.Failover)
                return new List<ModStateBaselineMsg>();

            return PackBaselines(reason, Math.Max(0.0, elapsedGameHours), Math.Max(0.0, elapsedRealSeconds), list);
        }

        public int PruneOrphanedState(WorldDatabase db) => PruneOrphanedState(db, null);

        public int PruneOrphanedState(WorldDatabase db, List<ModStateDeltaEntry> deletedDeltasOut)
        {
            if (db == null) return 0;
            int removed = 0;
            lock (SyncRoot)
            {
                var pruneKeys = new List<ModStateKey>();
                foreach (var kv in _entries)
                {
                    if (kv.Value.Key.Scope == ModStateScope.Vessel)
                    {
                        if (!db.Vessels.ContainsKey(kv.Value.Key.EntityGuid))
                            pruneKeys.Add(kv.Key);
                    }
                    else if (kv.Value.Key.Scope == ModStateScope.Item)
                    {
                        if (!db.Items.TryGetValue(kv.Value.Key.EntityUInt, out ItemRecord ir) ||
                            ir.Placement == ItemPlacementKind.Tombstone)
                        {
                            pruneKeys.Add(kv.Key);
                        }
                    }
                    else if (kv.Value.Key.Scope == ModStateScope.Player)
                    {
                        if (!db.Players.ContainsKey(kv.Value.Key.EntityGuid))
                            pruneKeys.Add(kv.Key);
                    }
                }

                var nextHwByMod = new Dictionary<uint, uint>();
                for (int i = 0; i < pruneKeys.Count; i++)
                {
                    ModStateKey pk = pruneKeys[i];
                    if (_entries.TryGetValue(pk, out StoredModEntry entry) && entry != null && !entry.Deleted)
                    {
                        uint hw = _highWaterRevisionByMod.TryGetValue(pk.ModId, out uint prevHw) ? prevHw : 0u;
                        uint delRev = Math.Max(hw, entry.Revision) + 1u;
                        if (delRev == 0u) delRev = 1u;
                        if (!nextHwByMod.TryGetValue(pk.ModId, out uint trackedHw) || delRev > trackedHw)
                            nextHwByMod[pk.ModId] = delRev;

                        if (deletedDeltasOut != null)
                        {
                            ushort resolvedBoatIdx = ResolveBoatIndexLocked(pk);
                            ModStateDeltaEntry del = entry.ToDelta(resolvedBoatIdx);
                            del.DeltaFlags |= ModStateDeltaFlags.Deleted;
                            del.Revision = delRev;
                            del.Value = Array.Empty<byte>();
                            deletedDeltasOut.Add(del);
                        }
                    }

                    if (RemoveEntryCompletelyLocked(pk))
                        removed++;
                }

                foreach (var hwKv in nextHwByMod)
                {
                    if (!_highWaterRevisionByMod.TryGetValue(hwKv.Key, out uint curHw) || hwKv.Value > curHw)
                        _highWaterRevisionByMod[hwKv.Key] = hwKv.Value;
                }

                var parkedRemove = new List<Guid>();
                foreach (Guid vid in _parkedGameHoursByVessel.Keys)
                {
                    if (!db.Vessels.ContainsKey(vid))
                        parkedRemove.Add(vid);
                }
                for (int i = 0; i < parkedRemove.Count; i++)
                    _parkedGameHoursByVessel.Remove(parkedRemove[i]);
            }
            return removed;
        }

        public int PruneMod(string guidOrHexId)
        {
            if (string.IsNullOrWhiteSpace(guidOrHexId)) return 0;
            uint targetModId;
            string trimmed = guidOrHexId.Trim();
            if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                uint.TryParse(trimmed.Substring(2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out uint hexId))
            {
                targetModId = hexId;
            }
            else if (uint.TryParse(trimmed, out uint numId))
            {
                targetModId = numId;
            }
            else
            {
                targetModId = ModIdHasher.ComputeModId(trimmed);
            }

            if (targetModId == 0u || targetModId == SystemPeerDirectoryModId ||
                targetModId == WorldServerHost.SystemServerEndpointsModId)
                return 0;

            long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            int removed = 0;
            var emittedDeltas = new List<ModStateDeltaEntry>();
            lock (SyncRoot)
            {
                _walTx?.EnsureCommittedCutLocked();
                _wal?.EnsureNonMutatingReadIsClosed();

                var persistentOps = new List<PreparedOp>();
                var nonPersistentOps = new List<PreparedOp>();
                uint stagedHw = _highWaterRevisionByMod.TryGetValue(targetModId, out uint prevHw) ? prevHw : 0u;

                foreach (StoredModEntry entry in _entries.Values)
                {
                    if (entry.Key.ModId != targetModId)
                        continue;

                    uint nextRev = Math.Max(stagedHw, entry.Revision) + 1u;
                    if (nextRev == 0u) nextRev = 1u;
                    stagedHw = nextRev;

                    var op = new PreparedOp
                    {
                        Key = entry.Key,
                        SchemaVersion = entry.SchemaVersion,
                        Visibility = entry.Visibility,
                        WritePolicy = entry.WritePolicy,
                        Persistent = entry.Persistent,
                        Delete = true,
                        Value = Array.Empty<byte>(),
                        NewRevision = nextRev,
                    };
                    if (entry.Persistent)
                        persistentOps.Add(op);
                    else
                        nonPersistentOps.Add(op);
                }

                removed = persistentOps.Count + nonPersistentOps.Count;
                if (persistentOps.Count > 0)
                {
                    const int maxBatch = 512;
                    for (int offset = 0; offset < persistentOps.Count; offset += maxBatch)
                    {
                        int count = Math.Min(maxBatch, persistentOps.Count - offset);
                        var slice = persistentOps.GetRange(offset, count);
                        if (_wal != null)
                            CommitServerWalOpsLocked(targetModId, slice, nowUtcMs, emittedDeltas);
                        else
                            ApplyPreparedOpsLocked(slice, nowUtcMs, fromPlugin: true, emittedDeltas);
                    }
                }
                if (nonPersistentOps.Count > 0)
                {
                    ApplyPreparedOpsLocked(nonPersistentOps, nowUtcMs, fromPlugin: true, emittedDeltas);
                }
            }

            for (int i = 0; i < emittedDeltas.Count; i++)
            {
                try { ServerPluginDeltaEmitted?.Invoke(emittedDeltas[i]); } catch { }
            }
            return removed;
        }

        public void SaveToSidecar(WorldDatabase db) => SaveToSidecar(db, null);

        internal void SaveToSidecar(WorldDatabase db, Dictionary<Guid, double> additionalParked)
        {
            if (db == null) return;
            lock (SyncRoot)
            {
                using (var bodyMs = new MemoryStream(1024))
                using (var bw = new BinaryWriter(bodyMs, Encoding.UTF8, true))
                {
                    bw.Write(FormatVersion);

                    // 1. Mod HighWaterRevision table (preserves monotonic revisions across restarts)
                    bw.Write(_highWaterRevisionByMod.Count);
                    foreach (var kv in _highWaterRevisionByMod)
                    {
                        bw.Write(kv.Key);
                        bw.Write(kv.Value);
                    }

                    // 2. Parked vessel game-hours table
                    var parked = _parkedGameHoursByVessel;
                    if (additionalParked != null && additionalParked.Count > 0)
                    {
                        parked = new Dictionary<Guid, double>(parked);
                        foreach (var kv in additionalParked) parked[kv.Key] = kv.Value;
                    }
                    bw.Write(parked.Count);
                    foreach (var kv in parked)
                    {
                        bw.Write(kv.Key.ToByteArray());
                        bw.Write(kv.Value);
                    }

                    // 3. Persistent live entries
                    var persisted = new List<StoredModEntry>();
                    foreach (StoredModEntry entry in _entries.Values)
                    {
                        if (!entry.Deleted && entry.Persistent)
                            persisted.Add(entry);
                    }

                    bw.Write(persisted.Count);
                    for (int i = 0; i < persisted.Count; i++)
                    {
                        StoredModEntry e = persisted[i];
                        bw.Write(e.Key.ModId);
                        bw.Write(e.SchemaVersion);
                        bw.Write((byte)e.Key.Scope);
                        bw.Write((byte)e.Visibility);
                        bw.Write((byte)e.WritePolicy);
                        bw.Write(e.Key.KeyId);
                        bw.Write(e.Key.EntityGuid.ToByteArray());
                        bw.Write(e.Key.EntityUInt);
                        bw.Write(e.Key.EntitySceneKey ?? "");
                        bw.Write(e.Revision);
                        bw.Write(e.UpdatedUtcMs);
                        byte[] val = e.Value ?? Array.Empty<byte>();
                        bw.Write(val.Length);
                        if (val.Length > 0) bw.Write(val);
                    }

                    byte[] body = bodyMs.ToArray();
                    uint crc = Crc32.Compute(body);

                    using (var outerMs = new MemoryStream(8 + body.Length))
                    using (var obw = new BinaryWriter(outerMs, Encoding.UTF8, true))
                    {
                        obw.Write(MagicSma1);
                        obw.Write(body);
                        obw.Write(crc);
                        db.Sidecars[SidecarKey] = outerMs.ToArray();
                    }
                }
            }
        }

        // Ordinary startup recovers what it can. Native export needs a stronger answer:
        // "no current rows" must not mean the parser discarded an unreadable sidecar.
        internal static ModStateStore ReadForNativeProjection(WorldDatabase db, uint modId, out bool pruned)
        {
            var store = new ModStateStore(db, (ServerConfig)null);
            pruned = store.ReadSidecar(db, modId);
            return store;
        }

        public void LoadFromSidecar(WorldDatabase db) => ReadSidecar(db, 0);

        private bool ReadSidecar(WorldDatabase db, uint provePrunedMod)
        {
            if (db == null || !db.Sidecars.TryGetValue(SidecarKey, out byte[] raw) || raw == null || raw.Length < 10)
                return false;

            lock (SyncRoot)
            {
                try
                {
                    uint magic = BitConverter.ToUInt32(raw, 0);
                    if (magic != MagicSma1)
                    {
                        _log?.Invoke("[ModApiStore] Warning: ignoring sidecar with invalid SMA1 magic 0x" + magic.ToString("X8"));
                        return false;
                    }
                    int bodyLen = raw.Length - 8;
                    if (bodyLen < 2)
                    {
                        _log?.Invoke("[ModApiStore] Warning: ignoring truncated SMA1 sidecar (" + raw.Length + " bytes)");
                        return false;
                    }
                    uint expectedCrc = BitConverter.ToUInt32(raw, raw.Length - 4);
                    uint actualCrc = Crc32.Compute(raw, 4, bodyLen);
                    if (expectedCrc != actualCrc)
                    {
                        _log?.Invoke("[ModApiStore] Warning: ignoring SMA1 sidecar with CRC mismatch (expected 0x" + expectedCrc.ToString("X8") + ", actual 0x" + actualCrc.ToString("X8") + ")");
                        return false;
                    }

                    using (var ms = new MemoryStream(raw, 4, bodyLen, false))
                    using (var br = new BinaryReader(ms, Encoding.UTF8, true))
                    {
                        ushort version = br.ReadUInt16();
                        if (version != FormatVersion)
                        {
                            _log?.Invoke("[ModApiStore] Warning: ignoring SMA1 sidecar with unsupported version " + version);
                            return false;
                        }

                        _entries.Clear();
                        _entityKeyCounts.Clear();
                        _bytesByModId.Clear();
                        _bytesByModSchema.Clear();
                        _highWaterRevisionByMod.Clear();
                        _parkedGameHoursByVessel.Clear();
                        _totalBytes = 0L;

                        bool exact = provePrunedMod != 0;
                        int hwCount = ReadBounded(br, ms, 65536, 8);
                        for (int i = 0; i < hwCount; i++)
                        {
                            uint modId = br.ReadUInt32();
                            uint hw = br.ReadUInt32();
                            if (exact && (modId == 0 || hw == 0 || _highWaterRevisionByMod.ContainsKey(modId))) exact = false;
                            _highWaterRevisionByMod[modId] = hw;
                        }
                        // A completed removal advances the namespace a second time (creation was revision >= 1).
                        exact = exact && _highWaterRevisionByMod.TryGetValue(provePrunedMod, out uint historical) && historical >= 2;

                        int pvCount = ReadBounded(br, ms, 65536, 24);
                        for (int i = 0; i < pvCount; i++)
                        {
                            Guid vid = new Guid(br.ReadBytes(16));
                            double hrs = br.ReadDouble();
                            if (vid != Guid.Empty && !double.IsNaN(hrs) && !double.IsInfinity(hrs))
                            {
                                if (exact && _parkedGameHoursByVessel.ContainsKey(vid)) exact = false;
                                _parkedGameHoursByVessel[vid] = hrs;
                            }
                            else exact = false;
                        }

                        int count = ReadBounded(br, ms, MaxEntriesTotal, 32);
                        for (int i = 0; i < count; i++)
                        {
                            uint modId = br.ReadUInt32();
                            ushort schemaVer = br.ReadUInt16();
                            var scope = (ModStateScope)br.ReadByte();
                            var vis = (ModVisibility)br.ReadByte();
                            var pol = (ModWritePolicy)br.ReadByte();
                            ushort keyId = br.ReadUInt16();
                            Guid entityGuid = new Guid(br.ReadBytes(16));
                            uint entityUInt = br.ReadUInt32();
                            string rawScene = br.ReadString();
                            string sceneKey = ModIdHasher.SanitizeSceneKey(rawScene);
                            uint rev = br.ReadUInt32();
                            long updatedUtcMs = br.ReadInt64();
                            int valLen = br.ReadInt32();
                            if (valLen < 0 || valLen > ModStateWriteOp.MaxValueBytes || ms.Position + valLen > ms.Length)
                                throw new InvalidDataException("Corrupt SMA1 entry payload.");
                            byte[] val = valLen == 0 ? Array.Empty<byte>() : br.ReadBytes(valLen);

                            var key = new ModStateKey
                            {
                                ModId = modId,
                                Scope = scope,
                                KeyId = keyId,
                                EntityGuid = entityGuid,
                                EntityUInt = entityUInt,
                                EntitySceneKey = scope == ModStateScope.Scene ? sceneKey : "",
                            };
                            if (exact && (modId == provePrunedMod || schemaVer == 0 || rev == 0 ||
                                !_highWaterRevisionByMod.TryGetValue(modId, out uint high) || rev > high ||
                                vis > ModVisibility.BubbleOnly || pol > ModWritePolicy.ScopeAuthorityOnly ||
                                _entries.ContainsKey(key) || rawScene != key.EntitySceneKey ||
                                !key.Equals(CanonicalizeKey(modId, scope, keyId, entityGuid, entityUInt, rawScene, out string error)) ||
                                !string.IsNullOrEmpty(error))) exact = false;
                            ApplyExactRevisionLocked(key, schemaVer, vis, pol, persistent: true, delete: false, fromPlugin: false, val, updatedUtcMs, rev);
                        }
                        return exact && ms.Position == ms.Length;
                    }
                }
                catch (Exception ex)
                {
                    _log?.Invoke("[ModApiStore] Warning: failed to decode SMA1 sidecar, resetting in-memory store: " + ex.Message);
                    _entries.Clear();
                    _entityKeyCounts.Clear();
                    _bytesByModId.Clear();
                    _bytesByModSchema.Clear();
                    _highWaterRevisionByMod.Clear();
                    _parkedGameHoursByVessel.Clear();
                    _totalBytes = 0L;
                    return false;
                }
            }
        }

        private const uint ReceiptMetadataMagic = 0x314D544Du; // "MTM1"

        public static byte[] EncodeTransactionResultPayload(uint[] revisions, uint modId = 0u, byte[] requestHash = null)
        {
            uint[] arr = revisions ?? Array.Empty<uint>();
            bool hasMeta = modId != 0u && requestHash != null && requestHash.Length == 32;
            using (var ms = new MemoryStream(2 + arr.Length * 4 + (hasMeta ? 40 : 0)))
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write((ushort)arr.Length);
                for (int i = 0; i < arr.Length; i++) bw.Write(arr[i]);
                if (hasMeta)
                {
                    bw.Write(ReceiptMetadataMagic);
                    bw.Write(modId);
                    bw.Write(requestHash, 0, 32);
                }
                return ms.ToArray();
            }
        }

        public static uint[] DecodeTransactionResultPayload(byte[] payload)
        {
            if (payload == null || payload.Length < 2) return Array.Empty<uint>();
            try
            {
                using (var ms = new MemoryStream(payload, false))
                using (var br = new BinaryReader(ms))
                {
                    ushort count = br.ReadUInt16();
                    if (count > ModStateWriteMsg.MaxOpsPerWrite || count * 4L > ms.Length - ms.Position)
                        return Array.Empty<uint>();
                    var arr = new uint[count];
                    for (int i = 0; i < count; i++) arr[i] = br.ReadUInt32();
                    return arr;
                }
            }
            catch
            {
                return Array.Empty<uint>();
            }
        }

        public static bool TryDecodeTransactionResultPayload(byte[] payload, out uint[] revisions)
        {
            revisions = Array.Empty<uint>();
            if (payload == null || payload.Length < 2) return false;
            try
            {
                using (var ms = new MemoryStream(payload, false))
                using (var br = new BinaryReader(ms))
                {
                    ushort count = br.ReadUInt16();
                    long remaining = ms.Length - ms.Position;
                    long revsBytes = count * 4L;
                    if (count > ModStateWriteMsg.MaxOpsPerWrite || (remaining != revsBytes && remaining != revsBytes + 40L))
                        return false;
                    var arr = new uint[count];
                    for (int i = 0; i < count; i++) arr[i] = br.ReadUInt32();
                    if (remaining == revsBytes + 40L)
                    {
                        if (br.ReadUInt32() != ReceiptMetadataMagic || br.ReadUInt32() == 0u)
                            return false;
                    }
                    revisions = arr;
                    return true;
                }
            }
            catch
            {
                revisions = Array.Empty<uint>();
                return false;
            }
        }

        internal static bool TryDecodeTransactionReceiptMetadata(byte[] payload, out uint modId, out byte[] requestHash)
        {
            modId = 0u;
            requestHash = null;
            if (payload == null || payload.Length < 42) return false;
            try
            {
                using (var ms = new MemoryStream(payload, false))
                using (var br = new BinaryReader(ms))
                {
                    ushort count = br.ReadUInt16();
                    long revsBytes = count * 4L;
                    if (count > ModStateWriteMsg.MaxOpsPerWrite || ms.Length - ms.Position != revsBytes + 40L)
                        return false;
                    ms.Position += revsBytes;
                    if (br.ReadUInt32() != ReceiptMetadataMagic) return false;
                    modId = br.ReadUInt32();
                    requestHash = br.ReadBytes(32);
                    return modId != 0u && requestHash.Length == 32;
                }
            }
            catch
            {
                modId = 0u;
                requestHash = null;
                return false;
            }
        }

        private byte[] ComputeCanonicalRequestHashLocked(uint modId, ModStateWriteOp[] ops)
        {
            return ComputeCanonicalRequestHash(modId, ops, boatIndex =>
                _db != null && _db.TryGetVesselByBoatIndex(boatIndex, out VesselRecord vr)
                    ? vr.VesselId
                    : Guid.Empty);
        }

        private const ModStateOpFlags DefinedOpFlagsMask =
            ModStateOpFlags.Delete | ModStateOpFlags.CheckExpectedRevision | ModStateOpFlags.Persistent;

        internal static byte[] ComputeCanonicalRequestHash(uint modId, ModStateWriteOp[] ops, Func<ushort, Guid> resolveVesselId = null)
        {
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, true))
            {
                bw.Write(ReceiptMetadataMagic);
                bw.Write(modId);
                int count = ops?.Length ?? 0;
                bw.Write(count);
                for (int i = 0; i < count; i++)
                {
                    var op = ops[i];
                    if (op == null)
                    {
                        bw.Write((byte)0xFF);
                        continue;
                    }
                    ModStateOpFlags flags = op.OpFlags & DefinedOpFlagsMask;
                    bool checkCas = (flags & ModStateOpFlags.CheckExpectedRevision) != 0;
                    bool del = (flags & ModStateOpFlags.Delete) != 0;
                    Guid canonGuid = Guid.Empty;
                    uint canonUInt = 0u;
                    string canonScene = "";
                    switch (op.Scope)
                    {
                        case ModStateScope.Vessel:
                            canonGuid = op.EntityGuid;
                            if (canonGuid == Guid.Empty && op.EntityUInt > 0u && op.EntityUInt <= ushort.MaxValue && resolveVesselId != null)
                                canonGuid = resolveVesselId((ushort)op.EntityUInt);
                            canonUInt = canonGuid != Guid.Empty ? 0u : op.EntityUInt;
                            break;
                        case ModStateScope.Item:
                            canonUInt = op.EntityUInt;
                            break;
                        case ModStateScope.Player:
                            canonGuid = op.EntityGuid;
                            break;
                        case ModStateScope.Scene:
                            canonScene = ModIdHasher.SanitizeSceneKey(op.EntitySceneKey);
                            break;
                    }
                    bw.Write((byte)op.Scope);
                    bw.Write((byte)flags);
                    bw.Write((byte)op.Visibility);
                    bw.Write((byte)op.WritePolicy);
                    bw.Write(op.KeyId);
                    bw.Write(canonGuid.ToByteArray());
                    bw.Write(canonUInt);
                    bw.Write(canonScene);
                    bw.Write(checkCas ? op.ExpectedRevision : 0u);
                    byte[] val = del ? Array.Empty<byte>() : (op.Value ?? Array.Empty<byte>());
                    bw.Write(val.Length);
                    if (val.Length > 0) bw.Write(val, 0, val.Length);
                }
                bw.Flush();
                using (var sha = System.Security.Cryptography.SHA256.Create())
                    return sha.ComputeHash(ms.GetBuffer(), 0, (int)ms.Length);
            }
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private bool TryResolveCachedWriteReceiptLocked(Guid playerId, uint modId, Guid requestGuid,
            byte[] requestHash, long nowUtcMs, out OperationReceiptMsg resolved)
        {
            resolved = null;
            if (!TryGetCachedExternalReceiptLocked(playerId, requestGuid, nowUtcMs, out OperationReceiptMsg cached, out ushort opKind))
                return false;
            if (opKind != (ushort)WalOpKind.ModStateTransaction)
            {
                resolved = MakeReceipt(requestGuid, OperationReceiptStatus.Conflict,
                    "Idempotency key already used by another operation domain.");
                return true;
            }
            if (TryDecodeTransactionReceiptMetadata(cached.ResultPayload, out uint cachedModId, out byte[] cachedHash))
            {
                if (cachedModId != modId || (requestHash != null && !BytesEqual(cachedHash, requestHash)))
                {
                    resolved = MakeReceipt(requestGuid, OperationReceiptStatus.Conflict,
                        "Idempotency key reused with different transaction parameters.");
                    return true;
                }
            }
            resolved = cached;
            return true;
        }

        private List<ModStateBaselineMsg> PackBaselines(
            ModBaselineReason reason,
            double elapsedGameHours,
            double elapsedRealSeconds,
            List<ModStateDeltaEntry> entries)
        {
            uint baselineId = _nextBaselineId++;
            if (_nextBaselineId == 0u) _nextBaselineId = 1u;

            var batches = new List<List<ModStateDeltaEntry>>();
            var cur = new List<ModStateDeltaEntry>();
            int curBytes = 32;

            for (int i = 0; i < entries.Count; i++)
            {
                ModStateDeltaEntry e = entries[i];
                int est = e.EstimateWireBytes();
                if (cur.Count > 0 && (cur.Count >= ModStateBaselineMsg.MaxEntries || curBytes + est > ModStateBaselineMsg.MaxTotalBytes - 256))
                {
                    batches.Add(cur);
                    cur = new List<ModStateDeltaEntry>();
                    curBytes = 32;
                }
                cur.Add(e);
                curBytes += est;
            }
            if (cur.Count > 0 || batches.Count == 0)
                batches.Add(cur);

            var msgs = new List<ModStateBaselineMsg>(batches.Count);
            for (int i = 0; i < batches.Count; i++)
            {
                msgs.Add(new ModStateBaselineMsg
                {
                    Reason = reason,
                    BaselineId = baselineId,
                    BatchIndex = (uint)i,
                    BatchCount = (uint)batches.Count,
                    ElapsedGameHours = elapsedGameHours,
                    ElapsedRealSeconds = elapsedRealSeconds,
                    Entries = batches[i].ToArray(),
                });
            }
            return msgs;
        }

        private ModStateKey CanonicalizeKey(
            uint modId,
            ModStateScope scope,
            ushort keyId,
            Guid entityGuid,
            uint entityUInt,
            string sceneKey,
            out string error)
        {
            error = "";
            switch (scope)
            {
                case ModStateScope.Global:
                    return new ModStateKey { ModId = modId, Scope = scope, KeyId = keyId, EntitySceneKey = "" };

                case ModStateScope.Vessel:
                {
                    Guid vid = entityGuid;
                    if (vid == Guid.Empty && entityUInt > 0 && entityUInt <= ushort.MaxValue &&
                        _db.TryGetVesselByBoatIndex((ushort)entityUInt, out VesselRecord vr))
                    {
                        vid = vr.VesselId;
                    }
                    if (vid == Guid.Empty)
                    {
                        error = "Vessel key requires non-empty VesselId or known BoatIndex.";
                        return default;
                    }
                    return new ModStateKey { ModId = modId, Scope = scope, KeyId = keyId, EntityGuid = vid, EntitySceneKey = "" };
                }

                case ModStateScope.Item:
                    if (entityUInt == 0u)
                    {
                        error = "Item key requires non-zero ItemId.";
                        return default;
                    }
                    return new ModStateKey { ModId = modId, Scope = scope, KeyId = keyId, EntityUInt = entityUInt, EntitySceneKey = "" };

                case ModStateScope.Player:
                    if (entityGuid == Guid.Empty)
                    {
                        error = "Player key requires non-empty PlayerId.";
                        return default;
                    }
                    return new ModStateKey { ModId = modId, Scope = scope, KeyId = keyId, EntityGuid = entityGuid, EntitySceneKey = "" };

                case ModStateScope.Scene:
                {
                    string clean = ModIdHasher.SanitizeSceneKey(sceneKey);
                    if (clean.Length == 0)
                    {
                        error = "Scene key requires non-empty SceneKey.";
                        return default;
                    }
                    return new ModStateKey { ModId = modId, Scope = scope, KeyId = keyId, EntitySceneKey = clean };
                }

                default:
                    error = "Unknown ModStateScope.";
                    return default;
            }
        }

        private struct StagedKeyQuotaState
        {
            public bool Alive;
            public int ByteCost;
            public bool CountedInDict;
        }

        private bool AuthorizeClientWrite(
            Guid playerId,
            uint actorNetId,
            ActiveBubble bubble,
            bool isBubbleLeader,
            uint senderBubbleEpoch,
            uint msgBubbleEpoch,
            ModWritePolicy policy,
            ModStateKey key,
            bool durableWal,
            bool checkCas)
        {
            switch (policy)
            {
                case ModWritePolicy.ServerPluginOnly:
                    return false;

                case ModWritePolicy.AnyAuthenticatedPeer:
                    return playerId != Guid.Empty;

                case ModWritePolicy.ScopeAuthorityOnly:
                    if (playerId == Guid.Empty) return false;
                    if (key.Scope == ModStateScope.Player) return key.EntityGuid == playerId;
                    return actorNetId != 0u && ScopeAuthority != null && ScopeAuthority(key) == actorNetId;

                case ModWritePolicy.TransactionalCasOnly:
                    if (playerId == Guid.Empty || !durableWal || !checkCas) return false;
                    if (key.Scope == ModStateScope.Player && key.EntityGuid != playerId) return false;
                    return true;

                case ModWritePolicy.EntityOwnerOnly:
                    if (playerId == Guid.Empty) return false;
                    switch (key.Scope)
                    {
                        case ModStateScope.Player:
                            return key.EntityGuid == playerId;

                        case ModStateScope.Vessel:
                        {
                            if (bubble == null || !_db.Vessels.TryGetValue(key.EntityGuid, out VesselRecord evr) ||
                                !bubble.SimulatedBoatIndices.Contains(evr.BoatIndex))
                                return false;
                            if (evr.OwnerCrewId != Guid.Empty)
                                return _db.Players.TryGetValue(playerId, out PlayerRecord epr) && epr.CrewId == evr.OwnerCrewId;
                            return isBubbleLeader && (msgBubbleEpoch == 0u || msgBubbleEpoch == senderBubbleEpoch);
                        }

                        case ModStateScope.Item:
                        {
                            if (!TryResolveItemContextLocked(key.EntityUInt, out Guid itemVesselId, out ushort itemBoatIdx, out Guid holderPlayerId))
                                return false;
                            if (holderPlayerId != Guid.Empty)
                                return holderPlayerId == playerId;
                            if (itemBoatIdx != 0 && itemVesselId != Guid.Empty && _db.Vessels.TryGetValue(itemVesselId, out VesselRecord ivr))
                            {
                                if (bubble == null || !bubble.SimulatedBoatIndices.Contains(itemBoatIdx))
                                    return false;
                                if (ivr.OwnerCrewId != Guid.Empty)
                                    return _db.Players.TryGetValue(playerId, out PlayerRecord ipr) && ipr.CrewId == ivr.OwnerCrewId;
                                return isBubbleLeader && (msgBubbleEpoch == 0u || msgBubbleEpoch == senderBubbleEpoch);
                            }
                            return isBubbleLeader && (msgBubbleEpoch == 0u || msgBubbleEpoch == senderBubbleEpoch);
                        }

                        default:
                            return false;
                    }

                case ModWritePolicy.BubbleLeaderOnly:
                    if (!isBubbleLeader) return false;
                    if (msgBubbleEpoch != 0u && msgBubbleEpoch != senderBubbleEpoch) return false;
                    if (key.Scope == ModStateScope.Vessel && bubble != null)
                    {
                        ushort boatIdx = ResolveBoatIndexLocked(key);
                        if (boatIdx == 0 || !bubble.SimulatedBoatIndices.Contains(boatIdx))
                            return false;
                    }
                    else if (key.Scope == ModStateScope.Item && bubble != null)
                    {
                        ushort itemBoatIdx = ResolveBoatIndexLocked(key);
                        if (itemBoatIdx != 0 && !bubble.SimulatedBoatIndices.Contains(itemBoatIdx))
                            return false;
                    }
                    return true;

                default:
                    return false;
            }
        }

        private bool CheckKeyQuotasLocked(
            ModStateKey key,
            bool isDelete,
            int newValLen,
            out string error,
            Dictionary<ModStateKey, StagedKeyQuotaState> stagedKeys,
            Dictionary<ModEntityQuotaKey, int> stagedEntityKeyDeltas,
            ref long stagedByteDelta,
            ref int stagedNewDictEntries)
        {
            error = "";
            bool hasExistingEntry = _entries.TryGetValue(key, out StoredModEntry existing);
            bool seenInBatch = stagedKeys.TryGetValue(key, out StagedKeyQuotaState prevStaged);

            bool countedInDict = seenInBatch && prevStaged.CountedInDict;
            if (!isDelete && !hasExistingEntry && !countedInDict)
            {
                if (_entries.Count + stagedNewDictEntries >= MaxEntriesTotal)
                {
                    error = "World mod state capacity reached.";
                    return false;
                }
            }

            bool prevAlive = seenInBatch ? prevStaged.Alive : (existing != null && !existing.Deleted);
            int oldCost = seenInBatch ? prevStaged.ByteCost : ((existing != null && !existing.Deleted) ? existing.ByteCost : 0);
            int newCost = isDelete ? 0 : (48 + (key.EntitySceneKey?.Length ?? 0) + newValLen);
            long diff = newCost - oldCost;

            long modBytes = (_bytesByModId.TryGetValue(key.ModId, out long mb) ? mb : 0L) + stagedByteDelta + diff;
            if (!isDelete && modBytes > EffectiveMaxBytesPerMod)
            {
                error = "Mod state storage quota exceeded (2 MB per mod).";
                return false;
            }
            if (!isDelete && _totalBytes + stagedByteDelta + diff > EffectiveMaxTotalBytes)
            {
                error = "World mod state storage quota exceeded.";
                return false;
            }

            var entityQuotaKey = new ModEntityQuotaKey
            {
                ModId = key.ModId,
                Scope = key.Scope,
                EntityGuid = key.EntityGuid,
                EntityUInt = key.EntityUInt,
                EntitySceneKey = key.EntitySceneKey ?? "",
            };
            int entityDelta = stagedEntityKeyDeltas.TryGetValue(entityQuotaKey, out int ed) ? ed : 0;
            bool nextAlive = !isDelete;
            int aliveChange = (nextAlive ? 1 : 0) - (prevAlive ? 1 : 0);

            if (aliveChange > 0)
            {
                int currentCount = (_entityKeyCounts.TryGetValue(entityQuotaKey, out int ec) ? ec : 0) + entityDelta;
                if (currentCount + aliveChange > MaxKeysPerEntity)
                {
                    error = "Entity key quota exceeded (64 keys per entity/mod).";
                    return false;
                }
            }

            if (!isDelete && !hasExistingEntry && !countedInDict)
            {
                stagedNewDictEntries++;
                countedInDict = true;
            }
            stagedEntityKeyDeltas[entityQuotaKey] = entityDelta + aliveChange;
            stagedKeys[key] = new StagedKeyQuotaState { Alive = nextAlive, ByteCost = newCost, CountedInDict = countedInDict };
            stagedByteDelta += diff;
            return true;
        }

        private StoredModEntry ApplyExactRevisionLocked(
            ModStateKey key,
            ushort schemaVersion,
            ModVisibility visibility,
            ModWritePolicy writePolicy,
            bool persistent,
            bool delete,
            bool fromPlugin,
            byte[] value,
            long utcMs,
            uint exactRevision)
        {
            uint resolvedRev = exactRevision == 0u ? 1u : exactRevision;
            ushort resolvedSchema = schemaVersion == 0 ? (ushort)1 : schemaVersion;
            uint hw = _highWaterRevisionByMod.TryGetValue(key.ModId, out uint prevHw) ? prevHw : 0u;
            if (resolvedRev > hw) _highWaterRevisionByMod[key.ModId] = resolvedRev;

            if (delete)
            {
                if (_entries.TryGetValue(key, out StoredModEntry oldEntry))
                {
                    if (!oldEntry.Deleted)
                        SubtractEntryAccountingLocked(oldEntry);
                    _entries.Remove(key);
                }
                return new StoredModEntry
                {
                    Key = key,
                    SchemaVersion = resolvedSchema,
                    Visibility = visibility,
                    WritePolicy = writePolicy,
                    Persistent = persistent,
                    Deleted = true,
                    FromServerPlugin = fromPlugin,
                    Revision = resolvedRev,
                    UpdatedUtcMs = utcMs,
                    Value = Array.Empty<byte>(),
                };
            }

            if (!_entries.TryGetValue(key, out StoredModEntry entry))
            {
                entry = new StoredModEntry { Key = key };
                _entries[key] = entry;
            }
            else if (!entry.Deleted)
            {
                SubtractEntryAccountingLocked(entry);
            }

            entry.SchemaVersion = resolvedSchema;
            entry.Visibility = visibility;
            entry.WritePolicy = writePolicy;
            entry.Persistent = persistent;
            entry.Deleted = false;
            entry.FromServerPlugin = fromPlugin;
            entry.Revision = resolvedRev;
            entry.UpdatedUtcMs = utcMs;
            entry.Value = (byte[])(value ?? Array.Empty<byte>()).Clone();
            AddEntryAccountingLocked(entry);

            return entry;
        }

        private uint ApplySingleMutationLocked(
            ModStateKey key,
            ushort schemaVersion,
            ModVisibility visibility,
            ModWritePolicy writePolicy,
            bool persistent,
            bool delete,
            bool fromPlugin,
            byte[] value,
            long utcMs,
            out ModStateDeltaEntry emittedDelta)
        {
            _entries.TryGetValue(key, out StoredModEntry existing);
            uint hw = _highWaterRevisionByMod.TryGetValue(key.ModId, out uint prevHw) ? prevHw : 0u;
            uint rev = Math.Max(hw, existing != null ? existing.Revision : 0u) + 1u;
            if (rev == 0u) rev = 1u;
            StoredModEntry entry = ApplyExactRevisionLocked(key, schemaVersion, visibility, writePolicy, persistent, delete, fromPlugin, value, utcMs, rev);
            emittedDelta = entry.ToDelta(ResolveBoatIndexLocked(key));
            return rev;
        }

        private void ApplyPreparedOpsLocked(
            List<PreparedOp> ops,
            long utcMs,
            bool fromPlugin,
            List<ModStateDeltaEntry> emittedDeltas)
        {
            for (int i = 0; i < ops.Count; i++)
            {
                PreparedOp p = ops[i];
                StoredModEntry entry = ApplyExactRevisionLocked(
                    p.Key,
                    p.SchemaVersion,
                    p.Visibility,
                    p.WritePolicy,
                    p.Persistent,
                    p.Delete,
                    fromPlugin,
                    p.Value,
                    utcMs,
                    p.NewRevision);
                emittedDeltas?.Add(entry.ToDelta(ResolveBoatIndexLocked(p.Key)));
            }
        }

        private bool TryGetCachedExternalReceiptLocked(Guid playerId, Guid requestGuid, long nowUtcMs,
            out OperationReceiptMsg cached, out ushort opKind)
        {
            cached = null;
            opKind = 0;
            if (_receipts != null)
            {
                if (!_receipts.TryGet(playerId, requestGuid, nowUtcMs, out OperationReceiptRecord rec))
                    return false;
                opKind = rec.OpKind;
                cached = new OperationReceiptMsg
                {
                    OperationId = rec.OperationId,
                    ClientRequestGuid = rec.ClientRequestGuid,
                    Status = (byte)OperationReceiptStatus.DuplicateCached,
                    DomainRevision = rec.DomainRevision,
                    ResultPayload = (byte[])(rec.ResultPayload ?? Array.Empty<byte>()).Clone(),
                };
                return true;
            }
            if (_economy != null)
                return _economy.TryGetExternalCachedReceipt(playerId, requestGuid, nowUtcMs, out cached, out opKind);
            return false;
        }

        internal bool TryResolveItemContext(uint itemId, out Guid vesselId, out ushort boatIndex, out Guid holderPlayerId)
        {
            lock (SyncRoot)
                return TryResolveItemContextLocked(itemId, out vesselId, out boatIndex, out holderPlayerId);
        }

        private bool TryResolveItemContextLocked(uint itemId, out Guid vesselId, out ushort boatIndex, out Guid holderPlayerId)
        {
            vesselId = Guid.Empty;
            boatIndex = 0;
            holderPlayerId = Guid.Empty;
            if (itemId == 0u) return false;

            uint curId = itemId;
            HashSet<uint> visited = null;
            for (int depth = 0; depth < 16 && curId != 0u; depth++)
            {
                if (!_db.Items.TryGetValue(curId, out ItemRecord cur) || cur.Placement == ItemPlacementKind.Tombstone)
                    return false;

                switch (cur.Placement)
                {
                    case ItemPlacementKind.VesselDeck:
                        if (cur.VesselId != Guid.Empty && _db.Vessels.TryGetValue(cur.VesselId, out VesselRecord vr))
                        {
                            vesselId = vr.VesselId;
                            boatIndex = vr.BoatIndex;
                            return true;
                        }
                        return false;

                    case ItemPlacementKind.PlayerHand:
                    case ItemPlacementKind.PlayerBelt:
                        holderPlayerId = cur.HolderPlayerId;
                        if (holderPlayerId != Guid.Empty &&
                            _db.Players.TryGetValue(holderPlayerId, out PlayerRecord pr) &&
                            pr.SupportKind == SupportAnchorKind.Vessel &&
                            pr.SupportVesselId != Guid.Empty &&
                            _db.Vessels.TryGetValue(pr.SupportVesselId, out VesselRecord hvr))
                        {
                            vesselId = hvr.VesselId;
                            boatIndex = hvr.BoatIndex;
                        }
                        return true;

                    case ItemPlacementKind.Container:
                    case ItemPlacementKind.Fixture:
                        if (cur.ParentItemId == 0u)
                        {
                            if (cur.VesselId != Guid.Empty && _db.Vessels.TryGetValue(cur.VesselId, out VesselRecord fvr))
                            {
                                vesselId = fvr.VesselId;
                                boatIndex = fvr.BoatIndex;
                                return true;
                            }
                            return false;
                        }
                        if (visited == null) visited = new HashSet<uint> { curId };
                        if (!visited.Add(cur.ParentItemId)) return false;
                        curId = cur.ParentItemId;
                        break;

                    default:
                        return true; // WorldShore / WorldFree
                }
            }
            return false;
        }

        private ushort ResolveBoatIndexLocked(ModStateKey key)
        {
            if (key.Scope == ModStateScope.Vessel && key.EntityGuid != Guid.Empty &&
                _db.Vessels.TryGetValue(key.EntityGuid, out VesselRecord vr))
                return vr.BoatIndex;
            if (key.Scope == ModStateScope.Item &&
                TryResolveItemContextLocked(key.EntityUInt, out _, out ushort itemBoatIdx, out _))
                return itemBoatIdx;
            return 0;
        }

        private bool IsEntryInVesselSet(StoredModEntry entry, HashSet<Guid> vesselIds)
        {
            if (vesselIds == null || vesselIds.Count == 0) return false;
            if (entry.Key.Scope == ModStateScope.Vessel)
                return vesselIds.Contains(entry.Key.EntityGuid);
            if (entry.Key.Scope == ModStateScope.Item &&
                TryResolveItemContextLocked(entry.Key.EntityUInt, out Guid itemVesselId, out _, out _) &&
                itemVesselId != Guid.Empty &&
                vesselIds.Contains(itemVesselId))
                return true;
            return false;
        }

        private bool RemoveEntryCompletelyLocked(ModStateKey key)
        {
            if (!_entries.TryGetValue(key, out StoredModEntry entry))
                return false;
            if (!entry.Deleted)
                SubtractEntryAccountingLocked(entry);
            _entries.Remove(key);
            return true;
        }

        private void AddEntryAccountingLocked(StoredModEntry entry)
        {
            int cost = entry.ByteCost;
            _totalBytes += cost;
            ulong schema = SchemaKey(entry.Key.ModId, entry.SchemaVersion);
            _bytesByModSchema[schema] = (_bytesByModSchema.TryGetValue(schema, out long bytes) ? bytes : 0L) + cost;
            _bytesByModId[entry.Key.ModId] = (_bytesByModId.TryGetValue(entry.Key.ModId, out long prev) ? prev : 0L) + cost;
            var ek = new ModEntityQuotaKey
            {
                ModId = entry.Key.ModId,
                Scope = entry.Key.Scope,
                EntityGuid = entry.Key.EntityGuid,
                EntityUInt = entry.Key.EntityUInt,
                EntitySceneKey = entry.Key.EntitySceneKey ?? "",
            };
            _entityKeyCounts[ek] = (_entityKeyCounts.TryGetValue(ek, out int c) ? c : 0) + 1;
        }

        private void SubtractEntryAccountingLocked(StoredModEntry entry)
        {
            int cost = entry.ByteCost;
            _totalBytes = Math.Max(0L, _totalBytes - cost);
            ulong schema = SchemaKey(entry.Key.ModId, entry.SchemaVersion);
            long left = _bytesByModSchema[schema] - cost;
            if (left == 0) _bytesByModSchema.Remove(schema); else _bytesByModSchema[schema] = left;
            if (_bytesByModId.TryGetValue(entry.Key.ModId, out long prev))
            {
                long next = prev - cost;
                if (next <= 0L) _bytesByModId.Remove(entry.Key.ModId);
                else _bytesByModId[entry.Key.ModId] = next;
            }
            var ek = new ModEntityQuotaKey
            {
                ModId = entry.Key.ModId,
                Scope = entry.Key.Scope,
                EntityGuid = entry.Key.EntityGuid,
                EntityUInt = entry.Key.EntityUInt,
                EntitySceneKey = entry.Key.EntitySceneKey ?? "",
            };
            if (_entityKeyCounts.TryGetValue(ek, out int c))
            {
                if (c <= 1) _entityKeyCounts.Remove(ek);
                else _entityKeyCounts[ek] = c - 1;
            }
        }

        internal static bool HasNegotiatedMod(ModRegistrationRecord[] list, uint modId, out ushort schemaVersion)
        {
            if (list != null)
            {
                for (int i = 0; i < list.Length; i++)
                {
                    if (list[i] != null && list[i].ModId == modId)
                    {
                        schemaVersion = list[i].SchemaVersion == 0 ? (ushort)1 : list[i].SchemaVersion;
                        return true;
                    }
                }
            }
            schemaVersion = 0;
            return false;
        }

        private HashSet<uint> CompatibleModIdsLocked(ModRegistrationRecord[] mods)
        {
            var set = new HashSet<uint>();
            if (mods != null)
            {
                for (int i = 0; i < mods.Length; i++)
                {
                    if (mods[i] != null && mods[i].ModId != 0u && MatchesSchemaLocked(mods[i].ModId, mods[i].SchemaVersion))
                        set.Add(mods[i].ModId);
                }
            }
            return set;
        }

        private OperationReceiptMsg MakeReceipt(Guid reqGuid, OperationReceiptStatus status, string text)
        {
            return new OperationReceiptMsg
            {
                OperationId = 0UL,
                ClientRequestGuid = reqGuid,
                Status = (byte)status,
                DomainRevision = _db.DomainRevision,
                ResultPayload = Encoding.UTF8.GetBytes(text ?? ""),
            };
        }

        private static byte[] EncodeWalFacts(uint modId, List<PreparedOp> ops)
        {
            using (var ms = new MemoryStream(256))
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, true))
            {
                bw.Write((byte)1);
                bw.Write(modId);
                bw.Write((ushort)ops.Count);
                for (int i = 0; i < ops.Count; i++)
                {
                    PreparedOp p = ops[i];
                    bw.Write((byte)p.Key.Scope);
                    bw.Write(p.Key.KeyId);
                    bw.Write(p.Key.EntityGuid.ToByteArray());
                    bw.Write(p.Key.EntityUInt);
                    bw.Write(p.Key.EntitySceneKey ?? "");
                    bw.Write(p.SchemaVersion);
                    bw.Write((byte)p.Visibility);
                    bw.Write((byte)p.WritePolicy);
                    bw.Write(p.Persistent);
                    bw.Write(p.Delete);
                    bw.Write(p.NewRevision);
                    byte[] val = p.Delete ? Array.Empty<byte>() : (p.Value ?? Array.Empty<byte>());
                    bw.Write(val.Length);
                    if (val.Length > 0) bw.Write(val);
                }
                return ms.ToArray();
            }
        }

        private static int ReadBounded(BinaryReader br, Stream ms, int maxCount, int minBytesPerItem)
        {
            int count = br.ReadInt32();
            if (count < 0 || count > maxCount || (long)count * minBytesPerItem > ms.Length - ms.Position)
                throw new InvalidDataException("SMA1 count exceeds bounds.");
            return count;
        }

        private struct PreparedOp
        {
            public ModStateKey Key;
            public ushort SchemaVersion;
            public ModVisibility Visibility;
            public ModWritePolicy WritePolicy;
            public bool Persistent;
            public bool Delete;
            public byte[] Value;
            public uint NewRevision;
        }
    }
}
