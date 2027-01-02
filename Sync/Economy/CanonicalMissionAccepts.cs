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
            internal byte Slot;
            internal Guid Freight;
        }

        private readonly List<Attempt> _open = new List<Attempt>();
        private Attempt _active;
        private MissionEntry[] _journal;
        private Guid[] _generations;
        private readonly Guid[] _redrawnBoardGenerations = new Guid[CrewMissionStateMsg.MaxMissions];
        private bool _redrawingAcceptedBoard;
        private uint _journalRevision;
        private int _sends;
        private float _next, _deadline;
        private const int MaxOpen = 16, MaxSends = 6;
        private const float Interval = 3f;

        internal bool HasOpen => _open.Count != 0;
        internal bool HasActive => _active != null;
        internal bool Tracks(MissionEntry offer) => _open.Exists(x => SameRoute(x.Request.Offer, offer));

        internal void Clear()
        {
            _open.Clear();
            _active = null;
            _journal = null;
            _generations = null;
            Array.Clear(_redrawnBoardGenerations, 0, _redrawnBoardGenerations.Length);
            _journalRevision = 0;
        }

        // Same selector as vanilla IslandMissionOffice.PlayerAlreadyHasMission. Reopening or
        // paging the board constructs different Mission objects for the very same offer.
        // Postal Expansion 1.1.4+ shares prefab 221 across ordinary and special mail, so keep
        // mail kinds distinct instead of colliding on prefab index alone.
        internal static bool SameRoute(MissionEntry a, MissionEntry b) => a.OriginPort == b.OriginPort &&
            a.DestinationPort == b.DestinationPort && a.GoodPrefabIndex == b.GoodPrefabIndex &&
            a.PostalKind == b.PostalKind &&
            string.Equals(a.PostalLetterId ?? "", b.PostalLetterId ?? "", StringComparison.Ordinal);

        internal Start StartOrRetry(CanonicalMissionAcceptRequest request, TOffer native, MissionEntry[] journal, float now)
        {
            var attempt = _open.Find(x => SameRoute(x.Request.Offer, request.Offer));
            // The refreshed native board owns the current port objects. Only
            // rebind its projection; never replace the original wire offer or GUID.
            if (attempt != null) attempt.Native = native;
            if (_active != null) return Start.Waiting;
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

        internal void Reject(Attempt attempt)
        {
            if (attempt == _active) _active = null;
            attempt.Native = null;
            _open.Remove(attempt);
        }

        internal void Confirm(Attempt attempt, uint revision, byte slot, Guid generation)
        {
            if (attempt == _active) _active = null;
            attempt.Committed = true; // further copies of this receipt cannot apply anything
            attempt.CommittedAt = revision;
            attempt.Slot = slot;
            attempt.Freight = generation;
        }

        internal void ObserveJournal(uint revision, MissionEntry[] journal, Guid[] generations, Action<Attempt, bool> project,
            Func<MissionEntry, Func<bool>, bool> redrawAcceptedOffer = null)
        {
            if (_journal != null && unchecked((int)(revision - _journalRevision)) < 0) return;
            _journalRevision = revision;
            var rows = _journal = (MissionEntry[])journal.Clone();
            // The previous trailer is not proof of the generation in this journal.
            // Use an atomic snapshot, not the native freight projection that can lag.
            var freight = _generations = generations?.Length == CrewMissionStateMsg.MaxMissions ? (Guid[])generations.Clone() : null;
            ProjectConfirmed(project);
            if (redrawAcceptedOffer != null && freight != null) ProjectAcceptedBoardRows(rows, freight, redrawAcceptedOffer);
        }

        private void ProjectAcceptedBoardRows(MissionEntry[] rows, Guid[] freight, Func<MissionEntry, Func<bool>, bool> redraw)
        {
            if (_redrawingAcceptedBoard || rows.Length > freight.Length) return;
            int slots = 0;
            foreach (var row in rows)
            {
                if (row.MissionIndex >= freight.Length) return;
                int bit = 1 << row.MissionIndex;
                if ((slots & bit) != 0) return;
                slots |= bit;
            }
            for (int i = 0; i < freight.Length; ++i)
            {
                if (freight[i] == Guid.Empty) continue; // An unbound journal row carries no evidence.
                if ((slots & (1 << i)) == 0 || Array.IndexOf(freight, freight[i]) != i) return;
            }

            // This is a shared crew fact, not a result for a local attempt. A rejoin
            // can redraw the port board without inventing a receipt or debiting demand.
            bool StillCurrent() => ReferenceEquals(rows, _journal) && ReferenceEquals(freight, _generations);
            _redrawingAcceptedBoard = true;
            try
            {
                foreach (var row in rows)
                {
                    if (!StillCurrent()) return;
                    int slot = row.MissionIndex;
                    Guid generation = freight[slot];
                    if (generation == Guid.Empty || _redrawnBoardGenerations[slot] == generation ||
                        row.PostalKind != 0 || row.ModFlags != 0 || row.DeliveredGoods < 0 ||
                        row.DeliveredGoods >= row.GoodCount)
                        continue;
                    if (!redraw(row, StillCurrent)) continue;
                    if (!StillCurrent()) return;
                    _redrawnBoardGenerations[slot] = generation;
                }
            }
            finally { _redrawingAcceptedBoard = false; }
        }

        internal void ProjectConfirmed(Action<Attempt, bool> project)
        {
            if (_journal == null) return;
            for (int i = _open.Count - 1; i >= 0; i--)
            {
                var attempt = _open[i];
                if (!attempt.Committed || unchecked((int)(_journalRevision - attempt.CommittedAt)) < 0) continue;
                bool matchingSlot = Array.Exists(_journal, row => row.MissionIndex == attempt.Slot &&
                    row.DeliveredGoods < row.GoodCount && SameRoute(row, attempt.Request.Offer));
                // No active matching slot proves this generation is over, even on a
                // packet without a trailer. A reused matching route does not prove life.
                if (matchingSlot && _generations == null) continue;
                bool active = matchingSlot && _generations[attempt.Slot] == attempt.Freight;
                _open.RemoveAt(i); // consume before any native/Unity callback
                try { project(attempt, active); }
                finally { attempt.Native = null; }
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
