using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal enum NativeFittingResult { Waiting, Applied, Conflict }

    // Pure receiver. A snapshot of endpoint seeds is published only once its
    // matching relation cut has been accepted. Unity may realize different
    // hulls (or the two endpoints of a bond) in any order.
    internal sealed class NativeFittingProjection
    {
        private Dictionary<uint, NativeFittingSeed> _live = new Dictionary<uint, NativeFittingSeed>();
        private Dictionary<uint, NativeFittingSeed> _candidate;
        private readonly Queue<uint> _pending = new Queue<uint>();
        private readonly HashSet<uint> _unresolved = new HashSet<uint>();
        private readonly NativeHandProjectionDeadline _handWait = new NativeHandProjectionDeadline();
        private ScopedJoinKey _key;
        private uint _bubble, _epoch;
        private ushort _next, _parts;
        private ulong _cut, _nextCut;
        internal bool IsReady { get; private set; }
        internal bool HasCompleteLogicalCut => IsReady && _candidate == null;

        internal void Reset(ScopedJoinKey key, uint bubble, uint epoch)
        {
            _key = key; _bubble = bubble; _epoch = epoch;
            _live.Clear(); _pending.Clear(); _unresolved.Clear(); _handWait.Reset();
            _candidate = null; _cut = 0; IsReady = false;
        }

        internal bool HasPending(uint id) => _unresolved.Contains(id);
        internal bool Guards(uint id) => _live.ContainsKey(id);
        internal bool TryGet(uint id, out NativeFittingSeed row) => _live.TryGetValue(id, out row);
        internal bool Requires(ushort boat)
        {
            if (!IsReady || _candidate != null) return true;
            foreach (uint id in _unresolved)
                if (_live.TryGetValue(id, out var seed) && seed.Boat == boat) return true;
            return false;
        }

        // Compare like-for-like: ValueType.Equals on the wire and the local
        // lease structs always returns false, even for the same grant.
        internal static bool MatchesLease(Sync.LocalScopedVesselLease active, ScopedLease probe, ScopedJoinKey local) =>
            probe.IsValid && probe.Holder.Equals(local) &&
            active.EqualsLease(new Sync.LocalScopedVesselLease(probe.Vessel, probe.Boat, probe.Generation,
                probe.Bubble, probe.Epoch, probe.Transfer, probe.SampleTick));

        // A realized mount no longer blocks simulation, but changing its hull
        // generation would still invalidate the durable attachment.
        internal bool BlocksRefit(ushort boat)
        {
            if (!IsReady || _candidate != null) return true;
            foreach (var seed in _live.Values)
                if (seed.Boat == boat) return true;
            return false;
        }

        internal bool Restage(uint id)
        {
            if (!_live.ContainsKey(id)) return false;
            if (_unresolved.Add(id)) _pending.Enqueue(id);
            return true;
        }

        internal bool Stage(BubbleControlEnvelopeMsg packet, bool snapshot)
        {
            if (!NativeFixtureWire.TryRead(packet, snapshot, _key, _bubble, _epoch,
                out var cut, out var part, out var parts, out var rows) || cut < _cut)
                return false;
            if (!snapshot)
            {
                if (!IsReady || _candidate != null) return false;
                var row = rows[0];
                if (row.Kind != NativeFittingKind.Wall && row.Kind != NativeFittingKind.Hand) return false;
                bool known = _live.TryGetValue(row.Item, out var prior);
                if (known && prior.SameFact(row)) return true;
                if (cut <= _cut || known && (!prior.SameEndpoint(row) || row.Revision <= prior.Revision ||
                    row.Life <= prior.Life || row.Kind == prior.Kind) ||
                    (!known && (row.Kind == NativeFittingKind.Hand || _live.Count >= NativeFixtureWire.MaxRows * NativeFixtureWire.MaxParts)))
                    return false;
                _handWait.Forget(row.Item);
                _live[row.Item] = row;
                _cut = cut;
                return Restage(row.Item);
            }
            if (part == 0)
            {
                _candidate = new Dictionary<uint, NativeFittingSeed>();
                _nextCut = cut; _parts = parts; _next = 0;
            }
            if (_candidate == null || _next != part || parts != _parts || cut != _nextCut) return false;
            foreach (var row in rows)
            {
                if (_candidate.ContainsKey(row.Item) || _live.TryGetValue(row.Item, out var prior) &&
                    (!prior.SameEndpoint(row) || row.Revision < prior.Revision || row.Life < prior.Life ||
                     row.Revision == prior.Revision && !row.SameFact(prior))) return false;
                _candidate.Add(row.Item, row);
            }
            _next++;
            return true;
        }

        internal bool Commit(ulong cut, IEnumerable<NativeLampSocketBinding> lamps)
        {
            if (_candidate == null || _nextCut != cut || _next != _parts) return false;
            var expected = new HashSet<uint>();
            foreach (var lamp in lamps)
            {
                if (lamp.Disposition != NativeSocketDisposition.Attached) continue;
                if (!_candidate.TryGetValue(lamp.Item, out var child) || child.Kind != NativeFittingKind.Occupant ||
                    child.Parent != lamp.Hook || child.Prefab != lamp.ItemPrefab || child.Revision != lamp.Revision ||
                    child.Life != lamp.Life || child.Vessel != lamp.Vessel || child.Generation != lamp.Generation ||
                    child.Boat != lamp.Boat || !_candidate.TryGetValue(lamp.Hook, out var parent) ||
                    parent.Kind != NativeFittingKind.Wall && (parent.Kind != NativeFittingKind.DeckHook || !parent.Nailed) ||
                    parent.Prefab != lamp.HookPrefab || parent.Vessel != child.Vessel ||
                    parent.Generation != child.Generation || parent.Boat != child.Boat || parent.Hull != child.Hull ||
                    !expected.Add(lamp.Item) || !expected.Add(lamp.Hook)) return false;
            }
            foreach (var row in _candidate.Values)
                if (row.Kind != NativeFittingKind.Wall && !expected.Contains(row.Item)) return false;
            foreach (var old in _live.Values)
                if (old.Kind == NativeFittingKind.Hand && !_candidate.ContainsKey(old.Item))
                {
                    if (_candidate.Count >= NativeFixtureWire.MaxRows * NativeFixtureWire.MaxParts) return false;
                    _candidate.Add(old.Item, old);
                }
            _pending.Clear(); _unresolved.Clear();
            _live = _candidate;
            _candidate = null;
            _cut = cut;
            foreach (var row in _live.Values)
            {
                if (row.Kind != NativeFittingKind.Hand) _handWait.Forget(row.Item);
                Restage(row.Item);
            }
            IsReady = true;
            return true;
        }

        // Retire seed ownership only; the link projector still owns the
        // physical hand transition. A wall-mounted hook keeps its wall bond.
        internal void RetireLamp(NativeLampSocketBinding lamp)
        {
            if (lamp.Disposition != NativeSocketDisposition.DetachedToHand ||
                !_live.TryGetValue(lamp.Item, out var child) || child.Kind != NativeFittingKind.Occupant ||
                child.Parent != lamp.Hook || child.Life >= lamp.Life || child.Revision >= lamp.Revision ||
                child.Vessel != lamp.Vessel || child.Boat != lamp.Boat || child.Generation != lamp.Generation ||
                child.Prefab != lamp.ItemPrefab || !_live.TryGetValue(lamp.Hook, out var hook) ||
                hook.Prefab != lamp.HookPrefab) return;
            _live.Remove(lamp.Item); _unresolved.Remove(lamp.Item);
            if (hook.Kind == NativeFittingKind.DeckHook)
            {
                _live.Remove(lamp.Hook); _unresolved.Remove(lamp.Hook);
            }
        }

        internal bool Pump(Func<NativeFittingSeed, NativeFittingResult> project, float now = 0f)
        {
            if (!IsReady || _candidate != null) return true;
            int attempts = Math.Min(16, _pending.Count), writes = 0;
            while (attempts-- > 0 && writes < 4)
            {
                uint id = _pending.Dequeue();
                if (!_live.TryGetValue(id, out var seed) || !_unresolved.Contains(id)) continue;
                if (seed.Kind == NativeFittingKind.Hand && _handWait.Expired(id, now)) return false;
                var result = project(seed);
                if (result == NativeFittingResult.Conflict) return false;
                if (result == NativeFittingResult.Waiting) { _pending.Enqueue(id); continue; }
                ++writes;
                _unresolved.Remove(id);
                if (seed.Kind == NativeFittingKind.Hand)
                {
                    _handWait.Forget(id);
                    _live.Remove(id);
                }
            }
            return true;
        }
    }
}
