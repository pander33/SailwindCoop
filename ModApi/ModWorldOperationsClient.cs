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
        internal readonly Guid World, Player;
        internal readonly int Profile;
        internal readonly uint Actor, Bubble, BubbleEpoch;

        internal ModWorldOperationRoute(object client, long ticket, ulong session, Guid world, ulong epoch,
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

        internal bool IsValid => Client != null && Ticket > 0 && Session != 0 && World != Guid.Empty &&
            Epoch != 0 && Player != Guid.Empty && Profile >= 0 && Actor > 1;
        internal bool SameWorldProfile(ModWorldOperationRoute other) => World == other.World && Epoch == other.Epoch &&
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
        double Now { get; }

        // False proves the request was not handed to the live route. A throw cannot prove that.
        bool TrySend(ModWorldOperationRoute route, bool statusOnly, byte[] payload);
        void Fault(string site, Exception error);
    }

    // Main-thread state. Never retains command bytes or mod builders for resending.
    internal sealed class ModWorldOperationsClient : IModWorldOperations
    {
        internal const int PendingLimit = 16, UnresolvedLimit = 128, RecentLimit = 256;
        internal const double DeadlineSeconds = 30;
        private readonly IModWorldOperationPort _port;
        private readonly Dictionary<Guid, Pending> _pending = new Dictionary<Guid, Pending>();
        private readonly Dictionary<Guid, History> _unresolved = new Dictionary<Guid, History>();
        private readonly Dictionary<Guid, History> _recent = new Dictionary<Guid, History>();
        private readonly Queue<Guid> _recentOrder = new Queue<Guid>();
        private readonly List<Guid> _finished = new List<Guid>();

        private readonly struct History
        {
            // Do not keep retired Unity/Dedicated client instances alive across worlds.
            private readonly Guid _world, _player;
            private readonly ulong _epoch;
            private readonly int _profile;
            internal readonly int? CreatedCount;
            internal History(ModWorldOperationRoute route, int? count)
            {
                _world = route.World; _epoch = route.Epoch; _player = route.Player; _profile = route.Profile;
                CreatedCount = count;
            }
            internal bool Matches(ModWorldOperationRoute route) => route.World == _world && route.Epoch == _epoch &&
                route.Player == _player && route.Profile == _profile;
        }

        private sealed class Pending
        {
            internal ModWorldOperationRoute Route;
            internal Action<ModWorldOperationResult> Callback;
            internal double Deadline;
            internal bool StatusOnly, Sent;
            internal ModWorldOperationWire.Reply Reply;
        }

        internal ModWorldOperationsClient(IModWorldOperationPort port)
            => _port = port ?? throw new ArgumentNullException(nameof(port));

        public bool IsAvailable => TryRoute(true, out _);

        private bool TryRoute(bool write, out ModWorldOperationRoute route) =>
            _port.TryGetRoute(write, out route) && route.IsValid &&
            (!write || route.Bubble != 0 && route.BubbleEpoch != 0);

        public bool Submit(Guid requestId, Action<ModWorldOperationBuilder> build, Action<ModWorldOperationResult> onResult)
        {
            if (requestId == Guid.Empty || build == null || onResult == null || !TryRoute(true, out var route) ||
                _pending.Count >= PendingLimit || _unresolved.Count >= UnresolvedLimit ||
                _pending.ContainsKey(requestId) || _unresolved.ContainsKey(requestId) || _recent.ContainsKey(requestId))
                return false;

            var pending = Begin(requestId, route, onResult, statusOnly: false);
            var builder = new ModWorldOperationBuilder();
            try
            {
                build(builder);
                // The mod callback can disconnect, change scope or reenter Submit.
                if (!CurrentBeforeSend(requestId, pending)) return false;
                var request = builder.Seal(requestId, route.BubbleEpoch,
                    id => _port.ObserveItemRevision(route, id), p => _port.ToRealShore(route, p));
                byte[] payload = ModWorldOperationWire.Encode(request);
                if (!CurrentBeforeSend(requestId, pending) || _unresolved.Count >= UnresolvedLimit) return false;
                return HandOff(requestId, pending, payload, new History(route, request.Created.Length));
            }
            catch (Exception error)
            {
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
                _pending.Count >= PendingLimit || _pending.ContainsKey(requestId))
                return false;
            var pending = Begin(requestId, route, onResult, statusOnly: true);
            try
            {
                bool known = _unresolved.TryGetValue(requestId, out var history) || _recent.TryGetValue(requestId, out history);
                if (known ? !history.Matches(route) : _unresolved.Count >= UnresolvedLimit) return false;
                // The caller can supply a key saved in an earlier game process. This can only read.
                byte[] payload = ModWorldOperationWire.Encode(new ModWorldOperationWire.Request { Id = requestId, StatusOnly = true });
                if (!CurrentBeforeSend(requestId, pending)) return false;
                return HandOff(requestId, pending, payload, known ? (History?)null : new History(route, null));
            }
            finally
            {
                if (!pending.Sent) RemovePending(requestId, pending);
            }
        }

        private Pending Begin(Guid id, ModWorldOperationRoute route, Action<ModWorldOperationResult> callback, bool statusOnly)
        {
            var pending = new Pending { Route = route, Callback = callback, StatusOnly = statusOnly };
            _pending.Add(id, pending);
            return pending;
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
            if (_pending.TryGetValue(id, out var existing) && ReferenceEquals(existing, pending))
                _pending.Remove(id);
        }

        // Called only for a reply on the WorldServer's specific-player route. No application of item or
        // wallet state happens here; normal WorldServer projections are the sole source.
        internal bool Observe(ModWorldOperationRoute route, ModWorldOperationWire.Reply reply)
        {
            if (reply == null || !_pending.TryGetValue(reply.Id, out var pending) || !pending.Sent ||
                pending.Reply != null || !pending.Route.SameSession(route)) return false;

            if ((reply.Status == OperationReceiptStatus.Applied || reply.Status == OperationReceiptStatus.DuplicateCached) &&
                (_unresolved.TryGetValue(reply.Id, out var known) || _recent.TryGetValue(reply.Id, out known)) &&
                known.CreatedCount.HasValue && known.CreatedCount.Value != reply.Created.Length)
                return false;

            pending.Reply = reply;
            return true;
        }

        internal void Collect(bool ending, List<Action> output)
        {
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
                    var lost = Unknown(id);
                    output.Add(() => pending.Callback(lost));
                    continue;
                }

                if (reply.Status == OperationReceiptStatus.Applied || reply.Status == OperationReceiptStatus.DuplicateCached ||
                    !pending.StatusOnly && reply.Status == OperationReceiptStatus.Rejected)
                    MarkComplete(id);
                var result = new ModWorldOperationResult(id, reply.Status, reply.Created, reply.Error);
                output.Add(() => pending.Callback(TryRoute(false, out var delivery) && pending.Route.SameSession(delivery)
                    ? result : Unknown(id)));
            }
            foreach (Guid id in _finished) _pending.Remove(id);
            _finished.Clear();
        }

        private void MarkComplete(Guid id)
        {
            if (!_unresolved.TryGetValue(id, out var history)) return;
            _unresolved.Remove(id);
            if (_recent.Count >= RecentLimit) _recent.Remove(_recentOrder.Dequeue());
            _recent.Add(id, history);
            _recentOrder.Enqueue(id);
        }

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
