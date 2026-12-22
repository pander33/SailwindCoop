using System;
using System.Globalization;
using System.IO;
using System.Text;
using SailwindCoop.ModBridge;

namespace SailwindCoop.Samples.SavedKeyTransaction
{
    /// <summary>
    /// Zero-dependency C# 5.0 example demonstrating durable saved-key ModApi transactions
    /// with disconnect/timeout uncertainty fencing and read-only status recovery.
    ///
    /// Scope boundary:
    /// - ModApi saved-key transactions atomically commit mod-owned state keys (CAS + WAL).
    /// - They do NOT atomically debit vanilla player gold or spawn vanilla items.
    ///   For vanilla economy/item coupling, use CoopModBridge.WorldOperation, WorldContent, or a Dedicated server plugin.
    /// - Scope <c>intentFilePath</c> per world and player profile so an unresolved intent
    ///   from World A is never queried against World B.
    /// </summary>
    public sealed class SavedKeyLedgerController
    {
        public const ushort LedgerCounterKeyId = 901;
        public const ushort LedgerAuditKeyId = 902;

        public enum PendingPhase
        {
            Idle = 0,
            InFlight = 1,
            Uncertain = 2,
            ConfirmedApplied = 3,
            RejectedNoEffect = 4,
            CasRevisionConflict = 5,
            ParameterConflict = 6,
            ArchivedRequiresReconcile = 7
        }

        public sealed class SavedIntentRecord
        {
            public Guid ClientRequestKey;
            public uint ExpectedCounterRevision;
            public int NextCounterValue;
            public string AuditTag;
            public PendingPhase Phase;
            public ulong ConfirmedOperationId;
        }

        private readonly CoopModBridge _bridge;
        private readonly string _intentFilePath;
        private SavedIntentRecord _active;

        public SavedKeyLedgerController(CoopModBridge bridge, string intentFilePath)
        {
            if (bridge == null) throw new ArgumentNullException("bridge");
            if (string.IsNullOrEmpty(intentFilePath)) throw new ArgumentNullException("intentFilePath");
            _bridge = bridge;
            _intentFilePath = intentFilePath;
            _active = LoadIntent(_intentFilePath);
            // After a process restart, no request is still in flight locally; treat a persisted
            // InFlight record as Uncertain until verified via QueryTransactionStatus.
            if (_active != null && _active.Phase == PendingPhase.InFlight)
            {
                _active.Phase = PendingPhase.Uncertain;
                PersistIntent(_intentFilePath, _active);
            }
        }

        public SavedIntentRecord ActiveIntent
        {
            get { return _active; }
        }

        /// <summary>
        /// Starts a new two-key CAS transaction by persisting the ClientRequestGuid and canonical
        /// parameters BEFORE sending any network packet. Refuses to start a second intent while
        /// any existing intent (InFlight, Uncertain, or ArchivedRequiresReconcile) is unresolved.
        /// Returns true when the request was dispatched (outcome is delivered via onOutcome, which
        /// may fire synchronously in Solo or on immediate pre-send rejection).
        /// </summary>
        public bool TryBeginIncrement(int nextCounterValue, string auditTag, Action<PendingPhase, ulong, string> onOutcome)
        {
            if (_active != null)
            {
                if (onOutcome != null)
                    onOutcome(_active.Phase, 0UL, "Resolve the existing pending, uncertain, or archived intent before starting a new one.");
                return false;
            }

            if (CoopModBridge.IsCoopLoaded && !CoopModBridge.HasSavedKeyTransactions)
            {
                if (onOutcome != null)
                    onOutcome(PendingPhase.RejectedNoEffect, 0UL, "Installed SailwindCoop build does not support saved-key transactions.");
                return false;
            }

            byte[] curBytes;
            uint curRev;
            if (!_bridge.TryGetState(CoopModBridge.ScopeGlobal, LedgerCounterKeyId, out curBytes, out curRev))
                curRev = 0u;

            SavedIntentRecord intent = new SavedIntentRecord
            {
                ClientRequestKey = Guid.NewGuid(),
                ExpectedCounterRevision = curRev,
                NextCounterValue = nextCounterValue,
                AuditTag = auditTag ?? "",
                Phase = PendingPhase.InFlight,
                ConfirmedOperationId = 0UL
            };

            // 1. Durably persist the key and canonical parameters BEFORE transmitting.
            PersistIntent(_intentFilePath, intent);
            _active = intent;

            return SubmitSavedIntent(intent, onOutcome);
        }

        /// <summary>
        /// After reconnect or restart, call TryRecoverUncertainIntent instead of blindly re-submitting.
        /// Issues a read-only QueryTransactionStatus (zero WAL mutation) to determine whether the
        /// server already committed the saved key.
        /// </summary>
        public bool TryRecoverUncertainIntent(Action<PendingPhase, ulong, string> onOutcome)
        {
            if (_active == null || _active.ClientRequestKey == Guid.Empty)
                return false;
            if (_active.Phase != PendingPhase.Uncertain && _active.Phase != PendingPhase.ArchivedRequiresReconcile)
            {
                if (onOutcome != null)
                    onOutcome(_active.Phase, 0UL, "Only Uncertain or ArchivedRequiresReconcile intents may be queried for recovery.");
                return false;
            }

            Guid key = _active.ClientRequestKey;
            if (CoopModBridge.IsCoopLoaded && _bridge.IsTransactionUncertain(key) && !CoopModBridge.IsInSession)
            {
                if (onOutcome != null)
                    onOutcome(_active.Phase, 0UL, "Reconnect to the same multiplayer session before querying uncertain transaction status.");
                return false;
            }

            if (!_bridge.QueryTransactionStatus(key, delegate(Guid req, ulong opId, byte status, uint[] revs, string err)
            {
                HandleStatusReply(req, opId, status, err, onOutcome);
            }))
            {
                if (onOutcome != null)
                    onOutcome(PendingPhase.Uncertain, 0UL, "Status query could not be dispatched.");
                return false;
            }
            return true;
        }

        /// <summary>
        /// Call only after the mod/player has inspected authoritative state and confirmed that an
        /// ArchivedRequiresReconcile intent should be retired without automatic replay.
        /// </summary>
        public bool AcknowledgeAndRetireArchivedIntent()
        {
            if (_active == null || _active.Phase != PendingPhase.ArchivedRequiresReconcile)
                return false;

            _bridge.AcknowledgeUncertainTransaction(_active.ClientRequestKey);
            DeleteIntentFile(_intentFilePath);
            _active = null;
            return true;
        }

        private bool SubmitSavedIntent(SavedIntentRecord intent, Action<PendingPhase, ulong, string> onOutcome)
        {
            if (_bridge.IsTransactionUncertain(intent.ClientRequestKey))
            {
                intent.Phase = PendingPhase.Uncertain;
                PersistIntent(_intentFilePath, intent);
                if (onOutcome != null)
                    onOutcome(PendingPhase.Uncertain, 0UL, "Key is uncertain; call TryRecoverUncertainIntent instead of resubmitting.");
                return false;
            }

            byte[] counterPayload = BitConverter.GetBytes(intent.NextCounterValue);
            byte[] tagPayload = Encoding.UTF8.GetBytes(intent.AuditTag ?? "");

            Guid sent = _bridge.SubmitMultiCasWithKey(
                intent.ClientRequestKey,
                new byte[] { CoopModBridge.ScopeGlobal, CoopModBridge.ScopeGlobal },
                new ushort[] { LedgerCounterKeyId, LedgerAuditKeyId },
                new byte[][] { counterPayload, tagPayload },
                new uint[] { intent.ExpectedCounterRevision, 0u },
                new bool[] { true, false },
                delegate(Guid req, ulong opId, byte status, uint[] revs, string err)
                {
                    HandleSubmitReply(req, opId, status, revs, err, onOutcome);
                });

            if (sent == Guid.Empty)
            {
                intent.Phase = PendingPhase.RejectedNoEffect;
                DeleteIntentFile(_intentFilePath);
                _active = null;
                return false;
            }
            return true;
        }

        private void HandleSubmitReply(Guid req, ulong opId, byte status, uint[] revs, string err, Action<PendingPhase, ulong, string> onOutcome)
        {
            if (_active == null || _active.ClientRequestKey != req)
                return;

            if (status == CoopModBridge.ReceiptApplied || status == CoopModBridge.ReceiptDuplicateCached)
            {
                _active.Phase = PendingPhase.ConfirmedApplied;
                _active.ConfirmedOperationId = opId;
                DeleteIntentFile(_intentFilePath);
                _active = null;
                if (onOutcome != null) onOutcome(PendingPhase.ConfirmedApplied, opId, "");
                return;
            }

            if (status == CoopModBridge.ReceiptPending)
            {
                _active.Phase = PendingPhase.InFlight;
                if (onOutcome != null) onOutcome(PendingPhase.InFlight, 0UL, err ?? "");
                return;
            }

            if (status == CoopModBridge.ReceiptUnknownOrArchived)
            {
                // Timeout or disconnect: keep the saved key durably on disk and refuse automatic retry.
                _active.Phase = PendingPhase.Uncertain;
                PersistIntent(_intentFilePath, _active);
                if (onOutcome != null) onOutcome(PendingPhase.Uncertain, 0UL, err ?? "Outcome uncertain.");
                return;
            }

            if (status == CoopModBridge.ReceiptConflict)
            {
                // Server returns current revisions (revs.Length > 0) for a CAS revision race (no commit),
                // and an empty array (revs.Length == 0) when a saved key was reused with different parameters.
                PendingPhase conflictPhase = (revs != null && revs.Length > 0)
                    ? PendingPhase.CasRevisionConflict
                    : PendingPhase.ParameterConflict;
                _active.Phase = conflictPhase;
                DeleteIntentFile(_intentFilePath);
                _active = null;
                if (onOutcome != null) onOutcome(conflictPhase, 0UL, err ?? "Transaction conflict.");
                return;
            }

            // Definitive pre-commit rejection (e.g. validation or write policy): safe to clear.
            _active.Phase = PendingPhase.RejectedNoEffect;
            DeleteIntentFile(_intentFilePath);
            _active = null;
            if (onOutcome != null) onOutcome(PendingPhase.RejectedNoEffect, 0UL, err ?? "Rejected.");
        }

        private void HandleStatusReply(Guid req, ulong opId, byte status, string err, Action<PendingPhase, ulong, string> onOutcome)
        {
            if (_active == null || _active.ClientRequestKey != req)
                return;

            if (status == CoopModBridge.ReceiptApplied || status == CoopModBridge.ReceiptDuplicateCached)
            {
                _active.Phase = PendingPhase.ConfirmedApplied;
                _active.ConfirmedOperationId = opId;
                DeleteIntentFile(_intentFilePath);
                _active = null;
                if (onOutcome != null) onOutcome(PendingPhase.ConfirmedApplied, opId, "");
                return;
            }

            if (status == CoopModBridge.ReceiptPending)
            {
                _active.Phase = PendingPhase.InFlight;
                if (onOutcome != null) onOutcome(PendingPhase.InFlight, 0UL, err ?? "");
                return;
            }

            if (status == CoopModBridge.ReceiptUnknownOrArchived)
            {
                // UnknownOrArchived may indicate eviction/absence or a timeout. (A rate limit answers Rejected, below.)
                // Never treat it as proof of non-execution; require explicit state reconciliation.
                _active.Phase = PendingPhase.ArchivedRequiresReconcile;
                PersistIntent(_intentFilePath, _active);
                if (onOutcome != null) onOutcome(PendingPhase.ArchivedRequiresReconcile, 0UL, err ?? "Not found or archived.");
                return;
            }

            // Any non-definitive rejection leaves the intent Uncertain so we never double-execute.
            _active.Phase = PendingPhase.Uncertain;
            PersistIntent(_intentFilePath, _active);
            if (onOutcome != null) onOutcome(PendingPhase.Uncertain, 0UL, err ?? "Status check did not settle outcome.");
        }

        private static void PersistIntent(string path, SavedIntentRecord rec)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            string tagB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(rec.AuditTag ?? ""));
            string text = "SKS1|" +
                          rec.ClientRequestKey.ToString("N") + "|" +
                          rec.ExpectedCounterRevision.ToString(CultureInfo.InvariantCulture) + "|" +
                          rec.NextCounterValue.ToString(CultureInfo.InvariantCulture) + "|" +
                          ((int)rec.Phase).ToString(CultureInfo.InvariantCulture) + "|" +
                          rec.ConfirmedOperationId.ToString(CultureInfo.InvariantCulture) + "|" +
                          tagB64;
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            if (File.Exists(path))
                File.Replace(tmp, path, null);
            else
                File.Move(tmp, path);
        }

        private static SavedIntentRecord LoadIntent(string path)
        {
            if (!File.Exists(path)) return null;
            string raw = File.ReadAllText(path, Encoding.UTF8).Trim();
            string[] parts = raw.Split('|');
            Guid key;
            uint expRev;
            int nextVal;
            int phaseInt;
            ulong confirmedOp;
            if (parts.Length != 7 || parts[0] != "SKS1" ||
                !Guid.TryParseExact(parts[1], "N", out key) || key == Guid.Empty ||
                !uint.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out expRev) ||
                !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out nextVal) ||
                !int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out phaseInt) ||
                !Enum.IsDefined(typeof(PendingPhase), phaseInt) ||
                !ulong.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out confirmedOp))
            {
                throw new InvalidDataException("Saved intent file is corrupt and must be reconciled manually: " + path);
            }
            string auditTag;
            try
            {
                auditTag = Encoding.UTF8.GetString(Convert.FromBase64String(parts[6]));
            }
            catch (FormatException ex)
            {
                throw new InvalidDataException("Saved intent audit tag is corrupt: " + path, ex);
            }
            return new SavedIntentRecord
            {
                ClientRequestKey = key,
                ExpectedCounterRevision = expRev,
                NextCounterValue = nextVal,
                Phase = (PendingPhase)phaseInt,
                ConfirmedOperationId = confirmedOp,
                AuditTag = auditTag
            };
        }

        private static void DeleteIntentFile(string path)
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
