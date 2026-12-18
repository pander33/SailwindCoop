using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // One foreground request. Keep uncertain receipts addressable independently so
    // losing one response doesn't lock the board, or turn a retry into another grant.
    internal sealed class CanonicalMissionAccepts<TOffer> where TOffer : class
    {
        internal enum Start { Ready, Waiting, InJournal, Full }
        internal enum Poll { None, Send, Timeout }
        internal sealed class Attempt
        {
            internal CanonicalMissionAcceptRequest Request;
            internal TOffer Native;
            internal bool Committed;
            internal uint CommittedAt;
        }

        private readonly List<Attempt> _open = new List<Attempt>();
        private Attempt _active;
        private int _sends;
        private float _next, _deadline;
        private const int MaxOpen = 16, MaxSends = 6;
        private const float Interval = 3f;

        internal bool HasOpen => _open.Count != 0;
        internal bool HasActive => _active != null;
        internal bool Tracks(MissionEntry offer) => _open.Exists(x => SameRoute(x.Request.Offer, offer));

        internal void Clear() { _open.Clear(); _active = null; }

        // Same selector as vanilla IslandMissionOffice.PlayerAlreadyHasMission. Reopening or
        // paging the board constructs different Mission objects for the very same offer.
        internal static bool SameRoute(MissionEntry a, MissionEntry b) => a.OriginPort == b.OriginPort &&
            a.DestinationPort == b.DestinationPort && a.GoodPrefabIndex == b.GoodPrefabIndex;

        internal Start StartOrRetry(CanonicalMissionAcceptRequest request, TOffer native, MissionEntry[] journal, float now)
        {
            if (_active != null) return Start.Waiting;
            var attempt = _open.Find(x => SameRoute(x.Request.Offer, request.Offer));
            if (attempt == null)
            {
                if (Array.Exists(journal, x => SameRoute(x, request.Offer))) return Start.InJournal;
                // Don't silently evict an unresolved request and permit a new ID for the same offer.
                if (_open.Count >= MaxOpen) return Start.Full;
                attempt = new Attempt { Request = request, Native = native };
                _open.Add(attempt);
            }
            else if (attempt.Committed) return Start.InJournal;
            _active = attempt;
            _sends = 0;
            _next = now;
            _deadline = now + Interval * MaxSends;
            return Start.Ready;
        }

        internal Poll Tick(float now, out CanonicalMissionAcceptRequest request)
        {
            request = null;
            if (_active == null) return Poll.None;
            if (now >= _deadline)
            {
                _active = null; // late receipt or manual retry still finds the original immutable request
                return Poll.Timeout;
            }
            if (_sends >= MaxSends || now < _next) return Poll.None;
            _sends++;
            _next = now + Interval;
            request = _active.Request;
            return Poll.Send;
        }

        internal Attempt FindPending(Guid id) =>
            _open.Find(x => x.Request.RequestId == id && !x.Committed);

        internal void Finish(Attempt attempt, uint? commitRevision)
        {
            if (attempt == _active) _active = null;
            attempt.Native = null;
            if (!commitRevision.HasValue) _open.Remove(attempt);
            else { attempt.Committed = true; attempt.CommittedAt = commitRevision.Value; }
        }

        internal void ObserveJournal(uint revision, Action<MissionEntry> refreshBoard = null)
        {
            // Every accepted CrewMissionState contains the full crew journal at this domain revision.
            // A sufficiently new journal therefore covers even a grant already handed in or cancelled.
            for (int i = _open.Count - 1; i >= 0; i--)
            {
                if (!_open[i].Committed || unchecked((int)(revision - _open[i].CommittedAt)) < 0) continue;
                var offer = _open[i].Request.Offer;
                _open.RemoveAt(i);
                refreshBoard?.Invoke(offer);
            }
        }
    }

    // Only an explicitly received slot from a legacy same-crew relay is evidence.
    // Once attached to a journal contract, it must never move to a reused slot.
    internal sealed class LegacyMissionAdvertisement
    {
        internal readonly Guid Crew;
        internal readonly int Slot, Prefab;
        private MissionEntry? _contract;
        private Guid _generation;
        internal LegacyMissionAdvertisement(Guid crew, int slot, int prefab) { Crew = crew; Slot = slot; Prefab = prefab; }

        internal int Resolve(Guid crew, int prefab, bool journalReady, MissionEntry[] rows, Guid[] generations, out bool expired)
        {
            expired = crew != Crew || crew == Guid.Empty || prefab != Prefab;
            if (expired || !journalReady) return -1;
            foreach (var m in rows)
            {
                if (m.MissionIndex != Slot) continue;
                expired = m.GoodPrefabIndex != Prefab || _contract.HasValue &&
                    (!SameLegacyContract(_contract.Value, m) || _generation != generations[Slot]);
                if (expired) return -1;
                _contract = m;
                _generation = generations[Slot];
                return Slot;
            }
            expired = _contract.HasValue;
            return -1;
        }

        private static bool SameLegacyContract(MissionEntry a, MissionEntry b) =>
            CanonicalMissionAccepts<object>.SameRoute(a, b) && a.DueDay == b.DueDay && a.GoodCount == b.GoodCount &&
            a.TotalPrice == b.TotalPrice && a.Distance == b.Distance && a.InsuranceLevel == b.InsuranceLevel;
    }
}
