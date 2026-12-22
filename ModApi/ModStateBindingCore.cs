using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;

namespace SailwindCoop.ModApi
{
    internal static class ModDiagnosticClock
    {
        private static long _seq;
        internal static long Next() => System.Threading.Interlocked.Increment(ref _seq);
    }

    internal struct ModBindingWrite
    {
        internal ModStateKeyRef Key;
        internal ushort KeyId;
        internal byte[] Value; // Null removes the entry.
        internal uint ExpectedRevision;
    }

    /// <summary>What <see cref="ModStateBindingCore"/> needs from the running game.</summary>
    internal interface IModStateBindingPort
    {
        bool IsAuthorityFor(ModStateKeyRef key);
        bool IsLoaded(ModStateKeyRef key);
        /// <summary>Sends one transaction and returns its id, or an empty id when nothing can be sent now.</summary>
        Guid Submit(IReadOnlyList<ModBindingWrite> writes);
        /// <summary>Counts an exception of the mod.</summary>
        void Fault(string site, Exception error);
        void Warn(string message);
    }

    /// <summary>
    /// Saves and restores the state one mod has bound. It holds no game references and runs on the main thread only.
    /// Stored value: [byte 1][double game hours of the write][data].
    /// </summary>
    internal sealed class ModStateBindingCore
    {
        internal const int MaxDataBytes = ModStateWriteOp.MaxValueBytes - HeaderBytes;
        private const int HeaderBytes = 9;
        private const byte Format = 1;
        private const float WriteSeconds = 1f;
        private const float MaxRetrySeconds = 30f;
        private const float FaultRetrySeconds = 5f;
        private const float LoadCheckSeconds = 0.5f;
        private const float BytesPerSecond = 128f * 1024f; // Half of what the server accepts from one player.

        private struct BoundKey : IEquatable<BoundKey>
        {
            internal ModStateKeyRef Key;
            internal ushort KeyId;
            public bool Equals(BoundKey other) => KeyId == other.KeyId && Key.Equals(other.Key);
            public override bool Equals(object obj) => obj is BoundKey other && Equals(other);
            public override int GetHashCode() => unchecked(Key.GetHashCode() * 397 ^ KeyId);
        }

        private sealed class Entry
        {
            internal ModStateKeyRef Key;
            internal ushort KeyId;
            internal ModStateBinding Binding;

            // The server's latest known value.
            internal uint Revision;
            internal bool Exists;
            internal byte[] Data;
            internal double WrittenHours;
            internal bool UnknownFormat;

            internal bool ApplyPending;
            internal float NextApply;

            internal bool Dirty;
            internal float Due;
            internal float RetrySeconds = WriteSeconds;
            internal bool AwaitsServerValue; // A conflict was reported before the winning value arrived.
            internal bool InFlight;
            internal byte[] Sent;            // Null is a deletion, and only meaningful while InFlight.
            internal uint EchoRevision;       // Same payload on the delta lane, not attributed until the receipt.
            internal bool Warned;

            public override string ToString() => Key + "/" + KeyId;
        }

        private sealed class Request
        {
            internal Entry[] Entries;
            internal uint[] Expected;
        }

        private readonly IModStateBindingPort _port;
        private readonly Dictionary<uint, ModStateBinding> _bindings = new Dictionary<uint, ModStateBinding>();
        private readonly Dictionary<BoundKey, Entry> _entries = new Dictionary<BoundKey, Entry>();
        private readonly HashSet<Entry> _toApply = new HashSet<Entry>();
        private readonly HashSet<Entry> _toWrite = new HashSet<Entry>();
        private readonly Dictionary<Guid, Request> _requests = new Dictionary<Guid, Request>();
        private int _inCallback;
        private double _hours;
        private float _now;
        private float _nextSend;
        private string _lastRefusalReason = "";
        private long _lastRefusalSeq;

        internal string LastRefusalReason => _lastRefusalReason;
        internal long LastRefusalSeq => _lastRefusalSeq;

        private void RecordRefusal(string reason)
        {
            _lastRefusalReason = reason ?? "";
            _lastRefusalSeq = ModDiagnosticClock.Next();
        }

        private readonly Func<double?> _currentClock;
        internal ModStateBindingCore(IModStateBindingPort port) : this(port, null) { }
        internal ModStateBindingCore(IModStateBindingPort port, Func<double?> currentClock)
        {
            _port = port;
            _currentClock = currentClock;
        }

        internal static byte[] EncodeEnvelope(double gameHours, byte[] data)
        {
            if (data == null || data.Length > MaxDataBytes)
                throw new ArgumentException("Bound state value must be non-null and at most " + MaxDataBytes + " bytes.", nameof(data));
            if (double.IsNaN(gameHours) || double.IsInfinity(gameHours) || gameHours < 0.0)
                throw new ArgumentOutOfRangeException(nameof(gameHours), "World clock hours must be finite and non-negative.");
            byte[] value = new byte[HeaderBytes + data.Length];
            value[0] = Format;
            BitConverter.GetBytes(gameHours).CopyTo(value, 1);
            if (data.Length > 0) data.CopyTo(value, HeaderBytes);
            return value;
        }

        private static uint BindingId(ModStateScope scope, ushort keyId) => (uint)scope << 16 | keyId;

        internal void Bind(ModStateScope scope, ushort keyId, ModStateBinding binding)
        {
            uint id = BindingId(scope, keyId);
            foreach (KeyValuePair<BoundKey, Entry> old in _entries.Where(e => BindingId(e.Key.Key.Scope, e.Key.KeyId) == id).ToArray())
            {
                _entries.Remove(old.Key);
                _toApply.Remove(old.Value);
                _toWrite.Remove(old.Value);
            }
            if (binding == null) _bindings.Remove(id); else _bindings[id] = binding;
        }

        internal bool IsBound(ModStateScope scope, ushort keyId) => _bindings.ContainsKey(BindingId(scope, keyId));

        // A read-only view belonging to this registration. Rebinding the same key never revives an old view.
        internal Func<uint, bool> OpenClockOrderedItemView(ushort keyId, Func<bool> currentSession)
        {
            if (currentSession == null || !_bindings.TryGetValue(BindingId(ModStateScope.Item, keyId), out var binding) ||
                !binding.WaitForWriteClock) return null;
            return item => item != 0 && currentSession() &&
                _entries.TryGetValue(new BoundKey { Key = ModStateKeyRef.Item(item), KeyId = keyId }, out var e) &&
                ReferenceEquals(e.Binding, binding) && !e.ApplyPending && !e.UnknownFormat && !e.AwaitsServerValue &&
                (e.Exists || e.Dirty || e.InFlight);
        }

        // The returned view owns a registration, not a scope name. It observes server deltas or
        // accepted receipts, never Capture data waiting in the client's write queue.
        internal Func<ModStateKeyRef, Tuple<byte[], bool>> OpenConfirmedBindingView(ModStateScope scope,
            ushort keyId, Func<double?> currentSessionClock)
        {
            uint id = BindingId(scope, keyId);
            if (currentSessionClock == null || !_bindings.TryGetValue(id, out var owner) || !owner.WaitForWriteClock) return null;
            return key =>
            {
                double? cut = currentSessionClock();
                if (key.Scope != scope || !cut.HasValue || !_bindings.TryGetValue(id, out var here) || here != owner) return null;
                if (!_entries.TryGetValue(new BoundKey { Key = key, KeyId = keyId }, out var e))
                    return Tuple.Create<byte[], bool>(null, false); // Nothing observed; a first write still compares revision zero.
                if (e.Binding != owner || e.ApplyPending || e.UnknownFormat || e.AwaitsServerValue ||
                    (e.Exists && !(cut.Value >= e.WrittenHours))) return null;
                return Tuple.Create(e.Exists ? (byte[])e.Data.Clone() : null, e.Dirty || e.InFlight);
            };
        }

        private bool SameCut(Entry entry, uint revision) =>
            _entries.TryGetValue(new BoundKey { Key = entry.Key, KeyId = entry.KeyId }, out var here) &&
            ReferenceEquals(here, entry) && here.Revision == revision;

        private bool CanCaptureAt(Entry entry, uint revision) => SameCut(entry, revision) &&
            !entry.ApplyPending && !entry.UnknownFormat && !entry.AwaitsServerValue && !entry.InFlight;

        internal readonly struct DiagnosticCounts
        {
            internal readonly int World, Vessels, Items, Players, Places, QueuedKeys, AwaitingReceipts;

            internal DiagnosticCounts(int world, int vessels, int items, int players, int places, int queuedKeys, int awaitingReceipts)
            {
                World = world;
                Vessels = vessels;
                Items = items;
                Players = players;
                Places = places;
                QueuedKeys = queuedKeys;
                AwaitingReceipts = awaitingReceipts;
            }
        }

        // Main-thread observation only: counts registered binding schemas and this world's
        // pending work. Do not query authority, capture state, run callbacks or show key IDs.
        internal DiagnosticCounts ReadDiagnostics()
        {
            int world = 0, vessels = 0, items = 0, players = 0, places = 0;
            foreach (uint binding in _bindings.Keys)
                switch ((ModStateScope)(binding >> 16))
                {
                    case ModStateScope.Global: world++; break;
                    case ModStateScope.Vessel: vessels++; break;
                    case ModStateScope.Item: items++; break;
                    case ModStateScope.Player: players++; break;
                    case ModStateScope.Scene: places++; break;
                }
            return new DiagnosticCounts(world, vessels, items, players, places, _toWrite.Count, _requests.Count);
        }

        internal bool MarkChanged(ModStateKeyRef key, ushort keyId)
        {
            if (_inCallback > 0 || !IsBound(key.Scope, keyId) || !_port.IsAuthorityFor(key)) return false;
            Entry entry = GetOrAdd(key, keyId);
            // The owner must have taken over the stored value before changing it.
            if (entry.ApplyPending || entry.UnknownFormat || entry.AwaitsServerValue) return false;
            Schedule(entry, WriteSeconds);
            return true;
        }

        private void Schedule(Entry entry, float delay)
        {
            if (entry.Dirty) return;
            entry.Dirty = true;
            entry.Due = _now + Math.Max(delay, entry.RetrySeconds);
            _toWrite.Add(entry);
        }

        /// <summary>The server stored a value, from anybody.</summary>
        internal void OnStored(ModStateKeyRef key, ushort keyId, byte[] value, uint revision, bool deleted)
        {
            if (!IsBound(key.Scope, keyId)) return;
            Entry entry = GetOrAdd(key, keyId);
            if (revision <= entry.Revision) return;
            bool possibleEcho = entry.InFlight && (deleted ? entry.Sent == null :
                entry.Sent != null && value != null && entry.Sent.SequenceEqual(value));
            entry.EchoRevision = possibleEcho ? revision : 0u;
            entry.Revision = revision;
            entry.AwaitsServerValue = false;
            if (!Remember(entry, deleted ? null : value))
            {
                Forget(entry);
                _toApply.Remove(entry);
                entry.ApplyPending = false;
                WarnOnce(entry, "has an unknown format. The value is kept and not used.");
                return;
            }
            if (possibleEcho) return;
            Forget(entry);
            RequestApply(entry);
        }

        private static bool Remember(Entry entry, byte[] value)
        {
            entry.Exists = value != null;
            entry.UnknownFormat = false;
            entry.Data = null;
            entry.WrittenHours = 0.0;
            if (value == null) return true;
            double hours = value.Length >= HeaderBytes ? BitConverter.ToDouble(value, 1) : double.NaN;
            entry.UnknownFormat = value.Length < HeaderBytes || value[0] != Format || double.IsNaN(hours) || double.IsInfinity(hours);
            if (entry.UnknownFormat) return false;
            entry.WrittenHours = hours;
            entry.Data = value.Skip(HeaderBytes).ToArray();
            return true;
        }

        private void Forget(Entry entry)
        {
            entry.Dirty = false;
            _toWrite.Remove(entry);
        }

        private void RequestApply(Entry entry)
        {
            entry.ApplyPending = true;
            entry.NextApply = 0f;
            _toApply.Add(entry);
        }

        /// <summary>A new game object exists for the key and does not have the stored state yet.</summary>
        internal void OnObjectLoaded(ModStateKeyRef key)
        {
            foreach (uint id in _bindings.Keys)
                if (id >> 16 == (uint)key.Scope && _entries.TryGetValue(new BoundKey { Key = key, KeyId = (ushort)id }, out Entry entry) &&
                    entry.Exists && !entry.UnknownFormat && !entry.Dirty && !entry.InFlight)
                    RequestApply(entry);
        }

        internal void OnAuthorityChanged(ModStateKeyRef key, bool granted)
        {
            if (!granted) Flush(key);
            else
                foreach (Entry entry in _toApply)
                    if (entry.Key.Equals(key) && entry.NextApply < _now + LoadCheckSeconds) entry.NextApply = 0f;
        }

        /// <summary>Sends what is still unsaved without waiting.</summary>
        internal void Flush(ModStateKeyRef key)
        {
            Entry[] rest = _toWrite.Where(e => e.Key.Equals(key) && !e.InFlight).ToArray();
            if (rest.Length == 0) return;
            // Authority change can arrive after a new clock packet but before the regular binding Tick.
            // Stamp the header with the same cut the author's Capture can read, not the previous tick.
            double? cut = _currentClock == null ? (double?)_hours : _currentClock();
            if (!cut.HasValue) return;
            for (int i = 0; i < rest.Length; i += ModStateWriteMsg.MaxOpsPerWrite)
                Write(rest.Skip(i).Take(ModStateWriteMsg.MaxOpsPerWrite), cut.Value);
        }

        internal void Tick(double gameHours, float realtime)
        {
            _hours = gameHours;
            _now = realtime;
            if (_toApply.Count > 0)
                foreach (Entry entry in _toApply.Where(e => _now >= e.NextApply).ToArray())
                    TryApply(entry);
            if (_toWrite.Count == 0) return;

            foreach (Entry entry in _toWrite.Where(e => !e.InFlight && !_port.IsAuthorityFor(e.Key)).ToArray())
                if (entry.Dirty) Flush(entry.Key);
            while (_now >= _nextSend)
            {
                Entry[] due = _toWrite.Where(e => !e.InFlight && _now >= e.Due).OrderBy(e => e.Due).ToArray();
                if (due.Length == 0) return;
                // One refused key would refuse its whole transaction again, so it travels alone.
                Entry[] batch = due[0].RetrySeconds > WriteSeconds ? new[] { due[0] }
                    : due.Where(e => e.RetrySeconds <= WriteSeconds).Take(ModStateWriteMsg.MaxOpsPerWrite).ToArray();
                _nextSend = _now + Write(batch) / BytesPerSecond;
            }
        }

        private void TryApply(Entry entry)
        {
            if (!entry.ApplyPending || !_toApply.Contains(entry)) return; // An earlier callback changed it.
            // A timer baseline/delta uses a different lane from WorldClockState. Never present
            // that value (or let a new authority overwrite it) against an earlier confirmed cut.
            // New revisions, tombstones and EndSession already replace/forget this exact entry.
            if (entry.Binding.WaitForWriteClock && entry.Exists && _hours < entry.WrittenHours) return;
            bool ordered = entry.Binding.WaitForWriteClock;
            uint revision = entry.Revision;
            bool loaded = false;
            bool canChecked = Guarded(entry.Binding, "State.CanApply", b => loaded = b.CanApply != null ? b.CanApply(entry.Key) : _port.IsLoaded(entry.Key));
            if (ordered && (!SameCut(entry, revision) || !_toApply.Contains(entry))) return;
            if (!canChecked)
            {
                entry.NextApply = _now + FaultRetrySeconds;
                return;
            }
            if (!loaded)
            {
                entry.NextApply = _now + LoadCheckSeconds;
                return;
            }
            // The read view stays unavailable throughout an ordered callback, including on failure.
            entry.ApplyPending = ordered;
            _toApply.Remove(entry);
            byte[] data = (byte[])entry.Data?.Clone();
            double elapsed = data == null ? 0.0 : Math.Max(0.0, _hours - entry.WrittenHours);
            bool applied = Guarded(entry.Binding, "State.Apply", b => b.Apply(entry.Key, data, elapsed));
            if (ordered)
            {
                if (!SameCut(entry, revision) || _toApply.Contains(entry)) return;
                if (applied) { entry.ApplyPending = false; return; }
            }
            else if (applied || entry.ApplyPending) return;
            entry.ApplyPending = true;
            entry.NextApply = _now + FaultRetrySeconds;
            _toApply.Add(entry);
        }

        /// <summary>Captures and sends at most one transaction. Returns its size.</summary>
        private int Write(IEnumerable<Entry> entries, double? flushCut = null)
        {
            var writes = new List<ModBindingWrite>();
            var sent = new List<Entry>();
            List<KeyValuePair<int, uint>> orderedCuts = null;
            int bytes = 0;
            foreach (Entry entry in entries)
            {
                uint revision = entry.Revision;
                bool ordered = entry.Binding.WaitForWriteClock;
                if (ordered && (!entry.Dirty || !CanCaptureAt(entry, revision))) continue;
                Forget(entry); // A change reported from now on needs another write.
                byte[] data = null;
                if (!Guarded(entry.Binding, "State.Capture", b => data = b.Capture(entry.Key))) continue;
                if (ordered && !CanCaptureAt(entry, revision)) continue;
                if (data == null && !entry.Exists) continue;
                if (data != null && data.Length > MaxDataBytes)
                {
                    RecordRefusal("state payload exceeds " + MaxDataBytes + " bytes");
                    WarnOnce(entry, "is too large to save: " + data.Length + " bytes, at most " + MaxDataBytes + ".");
                    continue;
                }
                byte[] value = data != null ? EncodeEnvelope(flushCut ?? _hours, data) : null;
                if (!ordered) { entry.InFlight = true; entry.Sent = value; }
                bytes += value?.Length ?? HeaderBytes;
                sent.Add(entry);
                if (ordered) (orderedCuts ?? (orderedCuts = new List<KeyValuePair<int, uint>>()))
                    .Add(new KeyValuePair<int, uint>(sent.Count - 1, revision));
                writes.Add(new ModBindingWrite { Key = entry.Key, KeyId = entry.KeyId, Value = value, ExpectedRevision = entry.Exists ? entry.Revision : 0u });
            }
            // A later mod Capture in the same batch can synchronously tear down/rebind an earlier
            // key or deliver a newer revision. Do not book a stale clock-ordered capture as in flight.
            for (int cut = (orderedCuts?.Count ?? 0) - 1; cut >= 0; --cut)
            {
                int i = orderedCuts[cut].Key;
                Entry e = sent[i];
                if (!CanCaptureAt(e, orderedCuts[cut].Value))
                {
                    bytes -= writes[i].Value?.Length ?? HeaderBytes;
                    writes.RemoveAt(i); sent.RemoveAt(i);
                    continue;
                }
                e.InFlight = true; e.Sent = writes[i].Value;
            }
            if (writes.Count == 0) return 0;
            Guid request = _port.Submit(writes);
            var record = new Request { Entries = sent.ToArray(), Expected = writes.Select(w => w.ExpectedRevision).ToArray() };
            if (request != Guid.Empty) _requests[request] = record;
            else Finish(record, OperationReceiptStatus.Rejected, null);
            return bytes;
        }

        /// <summary>The revisions are the new ones after success and the current ones after a conflict.</summary>
        internal void OnReceipt(Guid request, OperationReceiptStatus status, uint[] revisions = null)
        {
            if (status == OperationReceiptStatus.Pending || !_requests.TryGetValue(request, out Request record)) return;
            _requests.Remove(request);
            Finish(record, status, revisions);
        }

        private void Finish(Request record, OperationReceiptStatus status, uint[] revisions)
        {
            for (int i = 0; i < record.Entries.Length; i++)
            {
                Entry entry = record.Entries[i];
                entry.InFlight = false;
                if (!_entries.TryGetValue(new BoundKey { Key = entry.Key, KeyId = entry.KeyId }, out Entry current) || current != entry) continue;
                uint? revision = revisions != null && i < revisions.Length ? revisions[i] : (uint?)null;
                bool applied = status == OperationReceiptStatus.Applied || status == OperationReceiptStatus.DuplicateCached;
                // Deltas do not carry the writer's id. Until this receipt, an identical remote
                // edit can look like our own echo. Restore that canonical value if it was not ours.
                if (entry.EchoRevision != 0 && (!applied || (revision.HasValue && entry.EchoRevision > revision.Value)))
                {
                    Forget(entry);
                    RequestApply(entry);
                }
                byte[] sent = entry.Sent;
                entry.Sent = null;
                entry.EchoRevision = 0u;
                switch (status)
                {
                    case OperationReceiptStatus.Applied:
                    case OperationReceiptStatus.DuplicateCached:
                        entry.RetrySeconds = WriteSeconds;
                        entry.Warned = false;
                        if (!revision.HasValue || revision.Value <= entry.Revision) break; // The value itself came first.
                        entry.Revision = revision.Value;
                        Remember(entry, sent);
                        break;
                    case OperationReceiptStatus.Conflict:
                        RecordRefusal("state revision conflict");
                        if (revision.HasValue && revision.Value == record.Expected[i])
                        {
                            Repeat(entry); // Another key of the transaction was out of date.
                            break;
                        }
                        Forget(entry);
                        // The winning value has its own message, which can come before or after this answer.
                        entry.AwaitsServerValue = !IsNewerThan(entry, record.Expected[i]);
                        break;
                    default:
                        RecordRefusal("state write refused by server");
                        entry.RetrySeconds = Math.Min(MaxRetrySeconds, entry.RetrySeconds * 2f);
                        if (entry.RetrySeconds >= MaxRetrySeconds) WarnOnce(entry, "is refused by the server again and again.");
                        Repeat(entry);
                        break;
                }
            }
        }

        private static bool IsNewerThan(Entry entry, uint expected) => (entry.Exists ? entry.Revision : 0u) != expected;

        private void Repeat(Entry entry)
        {
            if (entry.ApplyPending || entry.AwaitsServerValue || entry.UnknownFormat) return; // A newer value arrived meanwhile.
            if (_port.IsAuthorityFor(entry.Key))
            {
                Schedule(entry, WriteSeconds);
                return;
            }
            Forget(entry);
            entry.RetrySeconds = WriteSeconds;
            RequestApply(entry); // Somebody else continues from the server's value; show the same here.
        }

        /// <summary>Forgets this world. The bindings stay for the next one.</summary>
        internal void EndSession()
        {
            _entries.Clear();
            _toApply.Clear();
            _toWrite.Clear();
            _requests.Clear();
            _nextSend = 0f;
            _lastRefusalReason = "";
            _lastRefusalSeq = 0L;
            foreach (ModStateBinding binding in _bindings.Values.ToArray())
                if (binding.Reset != null) Guarded(binding, "State.Reset", b => b.Reset());
        }

        private Entry GetOrAdd(ModStateKeyRef key, ushort keyId)
        {
            var id = new BoundKey { Key = key, KeyId = keyId };
            if (!_entries.TryGetValue(id, out Entry entry))
                _entries[id] = entry = new Entry { Key = key, KeyId = keyId, Binding = _bindings[BindingId(key.Scope, keyId)] };
            return entry;
        }

        // Changes the mod reports from its own callbacks are ignored: they follow from the value being moved.
        private bool Guarded(ModStateBinding binding, string site, Action<ModStateBinding> action)
        {
            _inCallback++;
            try
            {
                action(binding);
                return true;
            }
            catch (Exception error)
            {
                _port.Fault(site, error);
                return false;
            }
            finally
            {
                _inCallback--;
            }
        }

        private void WarnOnce(Entry entry, string reason)
        {
            if (entry.Warned) return;
            entry.Warned = true;
            _port.Warn("State " + entry + " " + reason);
        }
    }
}
