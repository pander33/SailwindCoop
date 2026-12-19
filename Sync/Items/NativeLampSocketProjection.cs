using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    internal enum NativeSocketStageResult : byte { Rejected, Staged, Duplicate, NeedSnapshot }
    internal enum NativeSocketEndpointState : byte { Waiting, Current, Replaced }

    // One scoped receiver. Stage reliable facts before attempting either
    // Unity lookup. Absence from interest is an eviction, never item deletion.
    // The logical attachment revision advances even while one object loads.
    internal sealed class NativeLampSocketProjection
    {
        private Dictionary<uint, NativeLampSocketBinding> _known = new Dictionary<uint, NativeLampSocketBinding>();
        private Dictionary<uint, uint> _occupancy = new Dictionary<uint, uint>();
        private Dictionary<uint, NativeLampSocketBinding> _candidate;
        private Dictionary<uint, uint> _candidateOccupancy;
        private readonly DeferredBootstrapSpawns<NativeLampSocketBinding> _pending =
            new DeferredBootstrapSpawns<NativeLampSocketBinding>();
        private readonly HashSet<uint> _unresolved = new HashSet<uint>();
        private readonly NativeHandProjectionDeadline _handWait = new NativeHandProjectionDeadline();
        private ScopedJoinKey _recipient;
        private uint _bubble, _epoch;
        private ulong _cut, _candidateCut;
        private ushort _nextPart, _parts;
        private bool _ready, _snapshotPending;
        internal bool IsReady => _ready;
        internal bool HasCompleteLogicalCut => _ready && !_snapshotPending;
        internal int KnownCount => _known.Count;
        internal IEnumerable<NativeLampSocketBinding> Bindings => _known.Values;
        internal bool TryGet(uint item, out NativeLampSocketBinding row) => _known.TryGetValue(item, out row);
        private readonly Dictionary<ushort, float> _witnessUntil = new Dictionary<ushort, float>();

        // The holder may confirm a local order between witnessing another
        // player's fitting and receiving the authoritative result.
        internal void NoteWitness(ushort boat, float now) => _witnessUntil[boat] = now + 8f;
        internal bool WitnessPending(ushort boat, float now) =>
            _witnessUntil.TryGetValue(boat, out float until) && now < until;

        internal bool BlocksRefit(ushort boat)
        {
            if (!HasCompleteLogicalCut) return true;
            foreach (var row in _known.Values)
                if (row.Boat == boat && (row.Disposition == NativeSocketDisposition.Attached ||
                    _unresolved.Contains(row.Item))) return true;
            return false;
        }

        internal bool NeedsNativeBoat(ushort boat)
        {
            if (!HasCompleteLogicalCut) return true;
            foreach (uint item in _unresolved)
                if (_known.TryGetValue(item, out var row) && row.Boat == boat) return true;
            return false;
        }

        internal void Reset(ScopedJoinKey recipient, uint bubble, uint epoch)
        {
            _recipient = recipient;
            _bubble = bubble;
            _epoch = epoch;
            _cut = 0;
            _ready = _snapshotPending = false;
            _handWait.Reset();
            _witnessUntil.Clear();
            _known.Clear();
            _occupancy.Clear();
            _pending.Clear();
            _unresolved.Clear();
            CancelCandidate();
        }

        internal bool GuardsLegacyPlacement(uint item)
        {
            if (_occupancy.ContainsKey(item) || _unresolved.Contains(item)) return true;
            foreach (uint unresolved in _unresolved)
                if (_known.TryGetValue(unresolved, out var detach) && detach.Hook == item) return true;
            return _known.TryGetValue(item, out var row) && row.Disposition == NativeSocketDisposition.Attached;
        }

        internal NativeSocketStageResult Receive(BubbleControlEnvelopeMsg env, bool snapshot,
            out uint[] noLongerInterested)
        {
            noLongerInterested = Array.Empty<uint>();
            if (!NativeLampSocketWire.TryDelivery(env, snapshot, _recipient, _bubble, _epoch,
                out ulong cut, out ushort part, out ushort parts, out var rows))
                return NativeSocketStageResult.Rejected;

            if (!snapshot)
            {
                if (!HasCompleteLogicalCut) return NativeSocketStageResult.NeedSnapshot;
                var row = rows[0];
                if (_known.TryGetValue(row.Item, out var prior))
                {
                    if (row.Equals(prior)) return NativeSocketStageResult.Duplicate;
                    if (row.Revision <= prior.Revision || row.Life <= prior.Life ||
                        row.ItemPrefab != prior.ItemPrefab || row.Vessel != prior.Vessel || row.Boat != prior.Boat ||
                        row.Generation != prior.Generation) return NativeSocketStageResult.Rejected;
                    if (prior.Disposition == NativeSocketDisposition.Attached &&
                        (row.Disposition != NativeSocketDisposition.DetachedToHand || row.Hook != prior.Hook))
                        return NativeSocketStageResult.Rejected; // Attach A→B needs a real detach first.
                }
                // The exact current hand disposition can also follow a later
                // attached-only scope cut. Never replay a pickup from history.
                else if (row.Disposition != NativeSocketDisposition.Attached && cut < _cut)
                    return NativeSocketStageResult.NeedSnapshot;
                if (cut < _cut || cut == _cut && row.Disposition == NativeSocketDisposition.Attached ||
                    row.Disposition == NativeSocketDisposition.Attached &&
                        (_occupancy.TryGetValue(row.Hook, out uint occupant) && occupant != row.Item))
                    return NativeSocketStageResult.Rejected;

                // Bound both map and deferred poses before changing either.
                if ((!_known.ContainsKey(row.Item) && _known.Count >= DeferredBootstrapSpawns<NativeLampSocketBinding>.Capacity) ||
                    !_pending.Enqueue((int)row.Item, row))
                    return NativeSocketStageResult.NeedSnapshot;
                if (prior.Disposition == NativeSocketDisposition.Attached) _occupancy.Remove(prior.Hook);
                if (row.Disposition == NativeSocketDisposition.Attached) _occupancy[row.Hook] = row.Item;
                _handWait.Forget(row.Item);
                _known[row.Item] = row;
                _unresolved.Add(row.Item);
                _cut = cut;
                return NativeSocketStageResult.Staged;
            }

            // All parts must describe one cut and arrive in channel order.
            // Publish none of a malformed/partial baseline to native objects.
            if (_ready && cut < _cut) return NativeSocketStageResult.Rejected;
            if (part == 0)
            {
                // An old usable graph is not full coverage for absence
                // pruning while its reliable replacement is incomplete.
                _snapshotPending = true;
                _candidate = new Dictionary<uint, NativeLampSocketBinding>();
                _candidateOccupancy = new Dictionary<uint, uint>();
                _candidateCut = cut;
                _parts = parts;
                _nextPart = 0;
            }
            if (_candidate == null || _candidateCut != cut || _parts != parts || _nextPart != part)
            {
                CancelCandidate();
                return NativeSocketStageResult.NeedSnapshot;
            }
            foreach (var row in rows)
            {
                if (_candidate.ContainsKey(row.Item) || _candidateOccupancy.ContainsKey(row.Hook) ||
                    (_known.TryGetValue(row.Item, out var prior) &&
                        (row.Revision < prior.Revision || row.Life < prior.Life ||
                         row.Revision == prior.Revision && !row.Equals(prior))))
                {
                    CancelCandidate();
                    return NativeSocketStageResult.Rejected;
                }
                _candidate.Add(row.Item, row);
                _candidateOccupancy.Add(row.Hook, row.Item);
            }
            if (++_nextPart < _parts) return NativeSocketStageResult.Staged;
            var noInterest = new List<uint>();
            foreach (var old in _known)
            {
                if (_candidate.ContainsKey(old.Key)) continue;
                if (_unresolved.Contains(old.Key) && old.Value.Disposition == NativeSocketDisposition.DetachedToHand)
                {
                    // Same scoped baseline can't silently eat an unprojected
                    // hand movement; reset is the separate scope-loss path.
                    if (_candidate.Count >= DeferredBootstrapSpawns<NativeLampSocketBinding>.Capacity)
                    { CancelCandidate(); return NativeSocketStageResult.NeedSnapshot; }
                    _candidate.Add(old.Key, old.Value);
                }
                else noInterest.Add(old.Key);
            }
            // Snapshot row cardinality is bounded by the same queue capacity.
            _pending.Clear();
            _unresolved.Clear();
            foreach (var row in _candidate.Values)
            {
                if (row.Disposition != NativeSocketDisposition.DetachedToHand) _handWait.Forget(row.Item);
                _pending.Enqueue((int)row.Item, row);
                _unresolved.Add(row.Item);
            }
            _known = _candidate;
            _occupancy = _candidateOccupancy;
            _cut = cut;
            _ready = true;
            _snapshotPending = false;
            CancelCandidate();
            noLongerInterested = noInterest.ToArray();
            return NativeSocketStageResult.Staged;
        }

        // Local cull does not alter the accepted binding. If an endpoint comes
        // back into range, the already-scoped relation still names the item.
        internal bool RestageLocalEviction(uint item)
        {
            if (_occupancy.TryGetValue(item, out uint occupant)) item = occupant;
            if (!_known.TryGetValue(item, out var row) || row.Disposition != NativeSocketDisposition.Attached ||
                !_pending.Enqueue((int)item, row)) return false;
            _unresolved.Add(item);
            return true;
        }

        internal bool Tick(Func<NativeLampSocketBinding, NativeSocketEndpointState> child,
            Func<NativeLampSocketBinding, NativeSocketEndpointState> hook,
            Func<NativeLampSocketBinding, ItemApplyStatus> project, float now = 0f)
        {
            if (!HasCompleteLogicalCut) return false;
            bool needNewScope = false;
            int attempts = Math.Min(DeferredBootstrapSpawns<NativeLampSocketBinding>.ScanBudget, _pending.Count);
            int writes = 0;
            while (attempts-- > 0 && writes < DeferredBootstrapSpawns<NativeLampSocketBinding>.SpawnBudget)
            {
                int id = _pending.Rotate(out var row);
                if (row.Disposition == NativeSocketDisposition.DetachedToHand && _handWait.Expired(row.Item, now))
                    return true; // Scope resnapshot, not a local pickup or a release of the ID fence.
                var a = child(row);
                var b = hook(row);
                if (a == NativeSocketEndpointState.Replaced || b == NativeSocketEndpointState.Replaced)
                {
                    // Do not write to a replacement with a recycled ID or an
                    // old generation. Keep the logical row for resnapshot.
                    _pending.Remove(id);
                    needNewScope = true;
                    continue;
                }
                if (a != NativeSocketEndpointState.Current || b != NativeSocketEndpointState.Current) continue;
                var status = project(row);
                writes++;
                if (status == ItemApplyStatus.Applied)
                {
                    _pending.Remove(id);
                    _handWait.Forget(row.Item);
                    _unresolved.Remove(row.Item);
                }
                else if (status == ItemApplyStatus.Fault && !_pending.BeginAttempt(id)) needNewScope = true;
            }
            return needNewScope;
        }

        private void CancelCandidate()
        {
            _candidate = null;
            _candidateOccupancy = null;
            _candidateCut = 0;
            _parts = _nextPart = 0;
        }
    }
}
