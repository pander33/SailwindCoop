using System;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;

namespace SailwindCoop.Net
{
    // One dormant carrier lifetime per exact M3 start ticket. An OwnerPermit is revocable
    // evidence supplied by the already-published owner route, not a way to become that owner.
    // These are serialized, main-thread calls; none polls Steam or WorldServer on its own.
    internal sealed class EmbeddedRelayLifetime
    {
        internal sealed class Attempt
        {
            internal readonly object Ticket;
            internal Attempt(object ticket) { Ticket = ticket; }
        }

        internal sealed class OwnerPermit
        {
            internal readonly Attempt Attempt;
            internal readonly long JoinGeneration;
            internal readonly Func<bool> StillPublished;

            internal OwnerPermit(Attempt attempt, long joinGeneration, Func<bool> stillPublished)
            { Attempt = attempt; JoinGeneration = joinGeneration; StillPublished = stillPublished; }
        }

        private sealed class State
        {
            internal Attempt Attempt;
            internal Func<bool> WorldAlive, MayAcceptNew;
            internal Func<EmbeddedRelayAdapter> Create;
            internal EmbeddedRelayAdapter Adapter;
            internal OwnerPermit Owner;
            internal long LastOwner, LastGuest;
            internal bool Arming;
        }

        private readonly int _ownerThread = Thread.CurrentThread.ManagedThreadId;
        private State _current;
        private bool _observing, _closing;
        private readonly ConditionalWeakTable<object, Attempt> _usedTickets = new ConditionalWeakTable<object, Attempt>();
        private bool OnOwner => Thread.CurrentThread.ManagedThreadId == _ownerThread;

        // A prepared start is not permission to publish. The factory is lazy until a
        // real owner route is confirmed; there is no config flag or auto-enable path.
        internal bool TryStage(object ticket, Func<bool> worldAlive, Func<bool> mayAcceptNew,
            Func<EmbeddedRelayAdapter> create, out Attempt attempt)
        {
            attempt = null;
            if (!OnOwner || _observing || _closing || _current != null || ticket == null || _usedTickets.TryGetValue(ticket, out _) ||
                worldAlive == null || mayAcceptNew == null || create == null) return false;
            var exact = new Attempt(ticket);
            _usedTickets.Add(ticket, exact); // Tombstones live only as long as a caller holds the old ticket.
            _current = new State { Attempt = exact, WorldAlive = worldAlive, MayAcceptNew = mayAcceptNew, Create = create };
            if (CurrentWorld(exact) == null) return false;
            attempt = exact;
            return true;
        }

        // Join generation comes from the exact published M3 route. On owner reconnect
        // we issue a fresh permit, not a fresh adapter: old UDP source ports stay fenced
        // and existing guests can keep their routes while new entries are disabled.
        internal bool TryConfirmPublishedOwner(Attempt attempt, long joinGeneration,
            Func<bool> ownsPublishedRoute, out OwnerPermit permit)
        {
            permit = null;
            var state = CurrentWorld(attempt);
            if (state == null || state.Arming || joinGeneration <= state.LastOwner ||
                ownsPublishedRoute == null) return false;
            state.Arming = true;
            EmbeddedRelayAdapter startedHere = null;
            try
            {
                if (!Observes(ownsPublishedRoute) || CurrentWorld(attempt) != state) return false;
                if (state.Adapter == null)
                {
                    EmbeddedRelayAdapter candidate;
                    try { candidate = state.Create(); }
                    catch (Exception) { return false; }
                    if (candidate == null || CurrentWorld(attempt) != state ||
                        !Observes(ownsPublishedRoute) || CurrentWorld(attempt) != state || !candidate.TryStart()) return false;
                    startedHere = candidate;
                }
                if (!Observes(ownsPublishedRoute) || CurrentWorld(attempt) != state) return false;
                if (startedHere != null) { state.Adapter = startedHere; startedHere = null; }
                state.LastOwner = joinGeneration;
                permit = state.Owner = new OwnerPermit(attempt, joinGeneration, ownsPublishedRoute);
                return true;
            }
            finally
            {
                startedHere?.Stop();
                state.Arming = false;
            }
        }

        internal bool WithdrawOwner(OwnerPermit permit)
        {
            if (!OnOwner || permit == null || !ReferenceEquals(_current?.Owner, permit)) return false;
            _current.Owner = null; // Withdrawal is safe even inside an observation.
            return true;
        }

        // Future Steam publication must ask again at the actual publication point.
        // Locking the world is not a reason to close an existing connection.
        internal bool MayAdvertise(OwnerPermit permit) => MayAccept(permit) != null;

        internal bool TryRegisterGuest(OwnerPermit permit, IEmbeddedRelayPeer peer,
            EmbeddedRelayAdapter.Binding previous, Func<bool> mayAdmitGuest, out EmbeddedRelayAdapter.Binding added)
        {
            added = null;
            var state = MayAccept(permit);
            bool MayCommit() => mayAdmitGuest != null && Observes(mayAdmitGuest) && MayAccept(permit) == state;
            if (state?.Adapter == null || !MayCommit() || state.LastGuest == long.MaxValue ||
                (previous != null && !state.Adapter.IsCurrent(previous))) return false;
            long generation = ++state.LastGuest;
            if (!state.Adapter.TryBind(peer, generation, previous, MayCommit, out var created)) return false;
            // Do not hand out a route if callbacks invalidated the scope while binding it.
            if (!MayCommit())
            {
                state.Adapter.Retire(created);
                return false;
            }
            added = created;
            return true;
        }

        internal bool FromGuest(Attempt attempt, EmbeddedRelayAdapter.Binding binding, IEmbeddedRelayPeer sender,
            byte[] datagram, int length) =>
            CurrentWorld(attempt)?.Adapter?.FromSteam(binding, sender, datagram, length) == true;

        internal bool FromGuest(Attempt attempt, EmbeddedRelayAdapter.Binding binding, IEmbeddedRelayPeer sender,
            IntPtr borrowed, int length) =>
            CurrentWorld(attempt)?.Adapter?.FromSteam(binding, sender, borrowed, length) == true;

        internal bool IsGuestCurrent(Attempt attempt, EmbeddedRelayAdapter.Binding binding) =>
            CurrentWorld(attempt)?.Adapter?.IsCurrent(binding) == true;

        internal bool RetireGuest(Attempt attempt, EmbeddedRelayAdapter.Binding binding) =>
            CurrentWorld(attempt)?.Adapter?.Retire(binding) == true;

        // Origin is a transport observation. Unavailable must not take the Direct
        // or local-owner path. Higher layers still own every admission decision.
        internal EmbeddedRelayOrigin ClassifySource(Attempt attempt, IPEndPoint source,
            out EmbeddedRelayAdapter.Binding binding)
        {
            binding = null;
            var adapter = CurrentWorld(attempt)?.Adapter;
            return adapter == null ? EmbeddedRelayOrigin.Unavailable : adapter.ClassifySource(source, out binding);
        }

        // Call around the *existing* world pump only after this handoff is adopted.
        internal void PumpToWorld(Attempt attempt) => CurrentWorld(attempt)?.Adapter?.PumpWorld();
        internal void FlushToGuests(Attempt attempt) => CurrentWorld(attempt)?.Adapter?.FlushSteam();

        internal void FlushDeparture(Attempt attempt) => CurrentWorld(attempt)?.Adapter?.FlushDeparture();

        internal bool RetireTicket(object ticket)
        {
            if (!OnOwner) return false;
            var state = _current;
            return state != null && ReferenceEquals(state.Attempt.Ticket, ticket) && Retire(state);
        }

        // A late stop notification is scoped exactly like data and withdrawal.
        // Never stop whichever host happens to be current when a callback runs.
        internal bool Stop(Attempt attempt)
        {
            if (!OnOwner) return false;
            var state = _current;
            return state != null && ReferenceEquals(state.Attempt, attempt) && Retire(state);
        }

        private State MayAccept(OwnerPermit permit)
        {
            var state = CurrentWorld(permit?.Attempt);
            if (state == null || state.Arming || !CheckPublishedOwner(state, permit) ||
                !Observes(state.MayAcceptNew)) return null;
            // Observers/policy are controller callbacks and may synchronously
            // revoke or displace their authority, so compare again before returning.
            return CurrentWorld(permit.Attempt) == state && CheckPublishedOwner(state, permit) ? state : null;
        }

        private bool CheckPublishedOwner(State state, OwnerPermit permit)
        {
            bool IsExact() => ReferenceEquals(_current, state) && ReferenceEquals(state.Owner, permit);
            if (!IsExact()) return false;
            bool published = Observes(permit.StillPublished);
            if (!IsExact()) return false;
            if (published) return true;
            state.Owner = null; // A missing generation is never silently readmitted.
            return false;
        }

        private State CurrentWorld(Attempt attempt)
        {
            // A callback may query, stop, or withdraw while a proof is being sampled.
            // A nested query is inert, not fresh evidence that the world died.
            if (!OnOwner || _observing || attempt == null) return null;
            var state = _current;
            if (state == null || !ReferenceEquals(state.Attempt, attempt)) return null;
            if (Observes(state.WorldAlive)) return ReferenceEquals(_current, state) ? state : null;
            if (ReferenceEquals(_current, state)) Retire(state);
            return null;
        }

        private bool Retire(State state)
        {
            if (_closing || !ReferenceEquals(_current, state)) return false;
            _closing = true;
            _current = null;
            state.Owner = null; // Drop the exact lease before invoking any callback.
            try
            {
                state.Adapter?.Stop();
                return true;
            }
            // Disposing one route may synchronously stage or stop a world.
            // Neither teardown nor an exception may leave a successor half-installed.
            finally { _closing = false; }
        }

        private bool Observes(Func<bool> observation)
        {
            if (_observing) return false;
            _observing = true;
            try { return observation(); }
            catch (Exception) { return false; } // Optional transport must fail closed without stopping UDP.
            finally { _observing = false; }
        }
    }
}
