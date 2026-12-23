using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    internal readonly struct ModWorldOperationRoute
    {
        internal readonly object Client;
        internal readonly long Ticket;
        internal readonly ulong Session, Epoch;
        // The server publishes a bounded opaque identifier. Even GUID-shaped spellings are distinct.
        internal readonly string World;
        internal readonly Guid Player;
        internal readonly int Profile;
        internal readonly uint Actor, Bubble, BubbleEpoch;

        internal ModWorldOperationRoute(object client, long ticket, ulong session, string world, ulong epoch,
            Guid player, int profile, uint actor, uint bubble, uint bubbleEpoch)
        {
            Client = client;
            Ticket = ticket;
            Session = session;
            World = world;
            Epoch = epoch;
            Player = player;
            Profile = profile;
            Actor = actor;
            Bubble = bubble;
            BubbleEpoch = bubbleEpoch;
        }

        internal bool IsValid => Client != null && Ticket > 0 && Session != 0 &&
            !string.IsNullOrWhiteSpace(World) && World.Length <= 128 &&
            Epoch != 0 && Player != Guid.Empty && Profile >= 0 && Actor > 1;
        internal bool SameWorldProfile(ModWorldOperationRoute other) => string.Equals(World, other.World, StringComparison.Ordinal) && Epoch == other.Epoch &&
            Player == other.Player && Profile == other.Profile;
        internal bool SameSession(ModWorldOperationRoute other) => SameWorldProfile(other) &&
            ReferenceEquals(Client, other.Client) && Ticket == other.Ticket && Session == other.Session && Actor == other.Actor;
        internal bool SameCut(ModWorldOperationRoute other) => SameSession(other) &&
            Bubble == other.Bubble && BubbleEpoch == other.BubbleEpoch;
    }

    internal interface IModWorldOperationPort
    {
        bool TryGetRoute(bool forWrite, out ModWorldOperationRoute route);
        uint? ObserveItemRevision(ModWorldOperationRoute route, uint itemId);
        Vector3 ToRealShore(ModWorldOperationRoute route, Vector3 local);
        double? ReadSharedGameHours(ModWorldOperationRoute route);
        double Now { get; }

        // False proves the request was not handed to the live route. A throw cannot prove that.
        bool TrySend(ModWorldOperationRoute route, bool statusOnly, byte[] payload);
        void Fault(string site, Exception error);
    }

    // Main-thread state. Never retains command bytes or mod builders for resending.
    internal sealed class ModWorldOperationsClient : IModWorldOperations
    {
        internal const int PendingLimit = 16, UnresolvedLimit = 128, LifetimeUnresolvedLimit = 1024, RecentLimit = 256;
        private const int ReadFenceLimit = 256;
        internal const double DeadlineSeconds = 30;
        private const float ShoreTolerance = 0.05f; // Metres. Several rounding steps at the edge of the map.
        private readonly IModWorldOperationPort _port;
        private readonly Dictionary<Guid, Pending> _pending = new Dictionary<Guid, Pending>();
        private readonly Dictionary<Guid, History> _unresolved = new Dictionary<Guid, History>();
        private readonly Dictionary<Guid, History> _recent = new Dictionary<Guid, History>();
        private readonly Queue<Guid> _recentOrder = new Queue<Guid>();
        private readonly Dictionary<Guid, History> _readFences = new Dictionary<Guid, History>();
        private readonly Queue<Guid> _readFenceOrder = new Queue<Guid>();
        private int _pendingWrites, _pendingReads;
        private readonly List<Guid> _finished = new List<Guid>();
        private readonly ModDiagnosticHistory _issues;

        internal int PendingCount => _pending.Count;
        internal int UnresolvedCount => _unresolved.Count;
        // Unresolved keys survive reconnects for recovery, but F8 must not aggregate other worlds or players.
        internal void ReadDiagnosticCounts(ModWorldOperationRoute route, out int pending, out int unresolved)
        {
            pending = unresolved = 0;
            if (!route.IsValid) return;
            foreach (var op in _pending.Values) if (op.Route.SameSession(route)) ++pending;
            foreach (var receipt in _unresolved.Values) if (receipt.Matches(route)) ++unresolved;
        }

        private readonly struct History
        {
            // Do not keep retired Unity/Dedicated client instances alive across worlds.
            private readonly string _world;
            private readonly Guid _player;
            private readonly ulong _epoch;
            private readonly int _profile;
            private readonly byte[] _intent; // Digest, never the serialized command.
            private readonly int _createdCount;
            private readonly bool _repeated; // First offered by an earlier process, possibly with another bound-state time.
            internal readonly double? StampedHours;
            private readonly Vector3[] _shore; // Exact server positions of the items created ashore, in order.
            internal History(ModWorldOperationRoute route, byte[] intent, int createdCount = 0, double? stampedHours = null, bool repeated = false, Vector3[] shore = null)
            {
                _repeated = repeated; _shore = shore;
                _world = route.World; _epoch = route.Epoch; _player = route.Player; _profile = route.Profile;
                _intent = intent;
                _createdCount = createdCount;
                StampedHours = stampedHours;
            }

            internal bool KnowsTerms => _intent != null;
            // Going through local coordinates rounds differently after the floating origin moved.
            internal Vector3 SamePlace(int index, Vector3 real)
            {
                if (_shore == null || index >= _shore.Length) return real;
                Vector3 first = _shore[index];
                return Math.Abs(first.x - real.x) <= ShoreTolerance && Math.Abs(first.y - real.y) <= ShoreTolerance &&
                    Math.Abs(first.z - real.z) <= ShoreTolerance ? first : real;
            }
            internal bool MatchesReceipt(ModWorldOperationWire.Reply reply)
            {
                if (_intent == null || _repeated) return true; // Recovery of a key not first written by this game process.
                if (IsSuccess(reply.Status) && _createdCount != reply.Created.Length) return false;
                return SameTerms(reply.Intent);
            }
            internal bool SameTerms(byte[] intent)
            {
                if (_intent == null || intent == null || _intent.Length != intent.Length) return false;
                for (int i = 0; i < _intent.Length; ++i)
                    if (_intent[i] != intent[i]) return false;
                return true;
            }
            internal bool Matches(ModWorldOperationRoute route) => string.Equals(route.World, _world, StringComparison.Ordinal) && route.Epoch == _epoch &&
                route.Player == _player && route.Profile == _profile;
        }

        private sealed class Pending
        {
            internal ModWorldOperationRoute Route;
            internal Guid Attempt;
            internal Action<ModWorldOperationResult> Callback;
            internal double Deadline;
            internal bool StatusOnly, Sent;
            internal ModWorldOperationWire.Reply Reply;
        }

        internal ModWorldOperationsClient(IModWorldOperationPort port) : this(port, new ModDiagnosticHistory()) { }
        internal ModWorldOperationsClient(IModWorldOperationPort port, ModDiagnosticHistory issues)
        {
            _port = port ?? throw new ArgumentNullException(nameof(port));
            _issues = issues;
        }

        public bool IsAvailable => TryRoute(true, out _);

        private bool TryRoute(bool write, out ModWorldOperationRoute route) =>
            _port.TryGetRoute(write, out route) && route.IsValid &&
            (!write || route.Bubble != 0 && route.BubbleEpoch != 0);

        public bool Submit(Guid requestId, Action<ModWorldOperationBuilder> build, Action<ModWorldOperationResult> onResult) =>
            Offer(requestId, build, onResult, repeat: false);

        public bool Retry(Guid requestId, Action<ModWorldOperationBuilder> build, Action<ModWorldOperationResult> onResult) =>
            Offer(requestId, build, onResult, repeat: true);

        private bool Offer(Guid requestId, Action<ModWorldOperationBuilder> build, Action<ModWorldOperationResult> onResult, bool repeat)
        {
            if (requestId == Guid.Empty || build == null || onResult == null || !TryRoute(true, out var route) ||
                _pendingWrites >= PendingLimit || _pending.ContainsKey(requestId))
                return false;
            bool known = TryGetHistory(requestId, out var earlier);
            // An ID whose terms this process already knows needs no new entry.
            bool remembered = known && earlier.KnowsTerms;
            if (known && (!repeat || !earlier.Matches(route)) || !remembered && !HasWriteRoom(route)) return false;

            var pending = Begin(requestId, route, onResult, statusOnly: false);
            long diagnosticGeneration = _issues.Generation;
            var builder = new ModWorldOperationBuilder();
            var shore = new List<Vector3>();
            try
            {
                build(builder);
                // The mod callback can disconnect, change scope or reenter Submit.
                if (!CurrentBeforeSend(requestId, pending)) return false;
                var request = builder.Seal(requestId, route.BubbleEpoch,
                    // An input that is gone may be the one the first attempt took. Its receipt is found before items
                    // are compared, and without a receipt no item has this revision, so nothing is charged.
                    id => _port.ObserveItemRevision(route, id) ?? (repeat ? uint.MaxValue : (uint?)null),
                    p =>
                    {
                        Vector3 real = _port.ToRealShore(route, p);
                        shore.Add(remembered ? earlier.SamePlace(shore.Count, real) : real);
                        return shore[shore.Count - 1];
                    },
                    // Bound state carries the time of the offer. A repeat is the same offer, not a later one.
                    () => (remembered ? earlier.StampedHours : null) ?? _port.ReadSharedGameHours(route));
                request.Attempt = pending.Attempt;
                byte[] payload = ModWorldOperationWire.Encode(request);
                byte[] intent = ModWorldOperationWire.IntentHash(request);
                if (remembered && !earlier.SameTerms(intent))
                    throw new InvalidOperationException("Repeat an operation only with its original terms.");
                if (!CurrentBeforeSend(requestId, pending) || !remembered && !HasWriteRoom(route)) return false;
                return HandOff(requestId, pending, payload, remembered ? (History?)null
                    : new History(route, intent, request.Created.Length, builder.StampedHours, repeat, shore.ToArray()));
            }
            catch (Exception error)
            {
                _issues.BuildFailed(diagnosticGeneration);
                NoteFault("WorldOperationBuild", error);
                return pending.Sent;
            }
            finally
            {
                builder.Close();
                if (!pending.Sent) RemovePending(requestId, pending);
            }
        }

        public bool QueryStatus(Guid requestId, Action<ModWorldOperationResult> onResult)
        {
            if (requestId == Guid.Empty || onResult == null || !TryRoute(false, out var route) ||
                _pendingReads >= PendingLimit || _pending.ContainsKey(requestId))
                return false;
            var pending = Begin(requestId, route, onResult, statusOnly: true);
            try
            {
                bool known = TryGetHistory(requestId, out var history);
                if (known && !history.Matches(route)) return false;
                // A saved key from another game process is a read, not an uncertain local write.
                byte[] payload = ModWorldOperationWire.Encode(new ModWorldOperationWire.Request
                { Id = requestId, Attempt = pending.Attempt, StatusOnly = true });
                if (!CurrentBeforeSend(requestId, pending)) return false;
                if (!known) Remember(requestId, new History(route, null), _readFences, _readFenceOrder, ReadFenceLimit);
                return HandOff(requestId, pending, payload, null);
            }
            finally
            {
                if (!pending.Sent) RemovePending(requestId, pending);
            }
        }

        private Pending Begin(Guid id, ModWorldOperationRoute route, Action<ModWorldOperationResult> callback, bool statusOnly)
        {
            var pending = new Pending { Route = route, Attempt = Guid.NewGuid(), Callback = callback, StatusOnly = statusOnly };
            _pending.Add(id, pending);
            if (statusOnly) ++_pendingReads; else ++_pendingWrites;
            return pending;
        }

        private bool TryGetHistory(Guid id, out History history) => _unresolved.TryGetValue(id, out history) ||
            _recent.TryGetValue(id, out history) || _readFences.TryGetValue(id, out history);

        private bool HasWriteRoom(ModWorldOperationRoute route)
        {
            // One abandoned world/profile cannot spend the next one's allowance. An independent
            // process cap still fails closed rather than evicting an ambiguous mutation.
            if (_unresolved.Count >= LifetimeUnresolvedLimit) return false;
            int scoped = 0;
            foreach (var history in _unresolved.Values)
                if (history.Matches(route) && ++scoped >= UnresolvedLimit) return false;
            return true;
        }

        private bool CurrentBeforeSend(Guid id, Pending pending) =>
            _pending.TryGetValue(id, out var entry) && ReferenceEquals(entry, pending) &&
            TryRoute(!pending.StatusOnly, out var now) &&
            (pending.StatusOnly ? pending.Route.SameSession(now) : pending.Route.SameCut(now));

        private bool HandOff(Guid id, Pending pending, byte[] payload, History? newHistory)
        {
            pending.Deadline = _port.Now + DeadlineSeconds;
            if (newHistory.HasValue) _unresolved.Add(id, newHistory.Value);
            pending.Sent = true;
            try
            {
                if (_port.TrySend(pending.Route, pending.StatusOnly, payload)) return true;
            }
            catch (Exception error)
            {
                // Transport may have queued the message before reporting failure.
                NoteFault("WorldOperationSend", error);
                return true;
            }
            if (newHistory.HasValue) _unresolved.Remove(id);
            pending.Sent = false;
            return false;
        }

        private void RemovePending(Guid id, Pending pending)
        {
            if (!_pending.TryGetValue(id, out var existing) || !ReferenceEquals(existing, pending)) return;
            _pending.Remove(id);
            if (pending.StatusOnly) --_pendingReads; else --_pendingWrites;
        }

        // Called only for a reply on the WorldServer's specific-player route. No application of item or
        // wallet state happens here; normal WorldServer projections are the sole source.
        internal bool Observe(ModWorldOperationRoute route, ModWorldOperationWire.Reply reply)
        {
            if (reply == null || !_pending.TryGetValue(reply.Id, out var pending) || !pending.Sent ||
                pending.Reply != null || pending.Attempt != reply.Attempt || !pending.Route.SameSession(route)) return false;

            if (reply.Durable)
            {
                if (!IsTerminal(reply.Status) || reply.Intent?.Length != 32 || reply.Created == null ||
                    TryGetHistory(reply.Id, out var known) && (!known.Matches(route) || !known.MatchesReceipt(reply)))
                    return false;
            }
            else if (IsSuccess(reply.Status)) return false; // The wire never promises success without a recorded receipt.

            pending.Reply = reply;
            return true;
        }

        internal void Collect(bool ending, List<Action> output)
        {
            if (ending) _issues.Reset();
            if (_pending.Count == 0) return;
            ModWorldOperationRoute current = default;
            bool readable = !ending && TryRoute(false, out current);
            double now = _port.Now;
            foreach (var entry in _pending)
            {
                Guid id = entry.Key;
                Pending pending = entry.Value;
                bool same = readable && pending.Route.SameSession(current);
                if (!pending.Sent)
                {
                    if (!same) _finished.Add(id); // Construction never handed a packet off.
                    continue;
                }

                ModWorldOperationWire.Reply reply = same ? pending.Reply : null;
                if (same && reply == null && now < pending.Deadline) continue;
                _finished.Add(id);
                if (reply == null)
                {
                    if (same) _issues.OperationTimedOut(); // An earlier join's timeout isn't this player's event.
                    var lost = Unknown(id);
                    output.Add(() => pending.Callback(lost));
                    continue;
                }

                if (reply.Durable) MarkComplete(id);
                _issues.OperationReply(reply);
                bool keyConflict = !reply.Durable && reply.Status == OperationReceiptStatus.Conflict &&
                    reply.Error == ModWorldOperationWire.KeyConflictError;
                var result = keyConflict
                    ? new ModWorldOperationResult(id, OperationReceiptStatus.UnknownOrArchived, null, reply.Error, keyConflict: true)
                    : !reply.Durable && IsTerminal(reply.Status)
                    ? new ModWorldOperationResult(id, OperationReceiptStatus.UnknownOrArchived, null,
                        "No durable receipt. Use QueryStatus with the same request ID. " + reply.Error)
                    : new ModWorldOperationResult(id, reply.Status, reply.Created, reply.Error);
                output.Add(() => pending.Callback(TryRoute(false, out var delivery) && pending.Route.SameSession(delivery)
                    ? result : Unknown(id)));
            }
            foreach (Guid id in _finished)
                if (_pending.TryGetValue(id, out var pending)) RemovePending(id, pending);
            _finished.Clear();
        }

        private void MarkComplete(Guid id)
        {
            if (!_unresolved.TryGetValue(id, out var history)) return;
            _unresolved.Remove(id);
            Remember(id, history, _recent, _recentOrder, RecentLimit);
        }

        private static void Remember(Guid id, History value, Dictionary<Guid, History> entries, Queue<Guid> order, int limit)
        {
            if (entries.ContainsKey(id)) return;
            if (entries.Count >= limit) entries.Remove(order.Dequeue());
            entries.Add(id, value);
            order.Enqueue(id);
        }

        private static bool IsSuccess(OperationReceiptStatus status) => status == OperationReceiptStatus.Applied ||
            status == OperationReceiptStatus.DuplicateCached;

        private static bool IsTerminal(OperationReceiptStatus status) => IsSuccess(status) ||
            status == OperationReceiptStatus.Rejected || status == OperationReceiptStatus.Conflict;

        private void NoteFault(string site, Exception error)
        {
            // Diagnostics cannot turn an uncertain transport handoff into proof of non-delivery.
            try { _port.Fault(site, error); } catch { }
        }

        private static ModWorldOperationResult Unknown(Guid id) =>
            new ModWorldOperationResult(id, OperationReceiptStatus.UnknownOrArchived, null,
                "No receipt on the original connection. Use QueryStatus with the same request ID.");
    }
}
