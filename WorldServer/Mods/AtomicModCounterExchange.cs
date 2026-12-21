using System;
using SailwindCoop.Net;
using M = SailwindCoop.Net.AtomicModCounterContract;
using W = SailwindCoop.Net.AtomicIntentWire;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ModStateStore
    {
        // Private reference adapter for M7. A separately negotiated durable world feature and a
        // retained versioned endpoint definition are prerequisites for any production registration.
        // No packet, public SDK, production domain registration
        // or gameplay flag. The only effect is a CAS of two PRE-EXISTING, server-managed mod counters.
        internal sealed class AtomicModCounterExchange : IAtomicBoundRequestDomain
        {
            internal const ushort Domain = M.Kind;
            public ushort Kind => Domain;
            private readonly ModStateStore store;
            internal AtomicModCounterExchange(ModStateStore store) { this.store = store ?? throw new ArgumentNullException(nameof(store)); }

            // Game/wire input may pick an amount and echo a price; it cannot select a mod namespace,
            // keys or schema. Those are supplied by the registered server-side endpoint definition.
            internal sealed class Definition
            {
                internal readonly M.Subject Subject;
                internal readonly string Owner;
                internal readonly uint Mod;
                internal readonly ushort Schema, CreditKey, TokenKey, UnitPrice;
                internal Definition(string owner, ushort schema, ushort creditKey, ushort tokenKey, ushort unitPrice)
                {
                    Subject = new M.Subject(owner, schema, creditKey, tokenKey);
                    Mod = Subject.ModId;
                    if (!Subject.Valid || IsReserved(Mod) || unitPrice == 0) throw AtomicIntentCodec.Bad();
                    Owner = owner; Schema = schema;
                    CreditKey = creditKey; TokenKey = tokenKey; UnitPrice = unitPrice;
                }
            }

            private static bool IsReserved(uint mod) =>
                mod == 0 || mod == SystemPeerDirectoryModId || mod == WorldServerHost.SystemServerEndpointsModId;
            private static M.Command Decode(byte[] request)
            {
                if (!M.Command.TryRead(request, out var command) || IsReserved(command.Subject.ModId))
                    throw AtomicIntentCodec.Bad();
                return command;
            }
            public void ValidateRequest(byte[] canonicalRequest) { Decode(canonicalRequest); }

            // A private frame bridge for the managed rehearsal only. No MsgType,
            // endpoint registration, network session or public SDK dispatch is added.
            // GetHead remains with the trusted shared checkout (not a mod API inquiry).
            internal bool TryHandleFrame(WalTransactionService tx, SessionRegistry sessions, WorldClientSession peer,
                Definition endpoint, Guid receivedRoute, M.Command original, W.Frame frame, long now, long utc, out W.Frame reply)
            {
                reply = null;
                if (tx == null || frame == null || !original.Valid || endpoint == null ||
                    !endpoint.Subject.Equals(original.Subject)) return false;
                Action action;
                switch (frame.Type)
                {
                    case W.Tag.Prepare:
                        if (frame.Kind != Domain || !frame.BodyEquals(original.Encode())) return false;
                        action = Action.Prepare; break;
                    case W.Tag.Confirm:
                        if (frame.Kind != Domain) return false;
                        action = Action.Confirm; break;
                    case W.Tag.Status: action = Action.Status; break;
                    case W.Tag.CancelOrGetResult: action = Action.Cancel; break;
                    default: return false;
                }

                lock (tx.SyncRoot)
                {
                    // captured at vetted ingress, not read from the mod command. Run alone
                    // can stay the same between two routes of the same actor.
                    if (!TryAdmit(tx, sessions, peer, endpoint, out var route) || receivedRoute != route || frame.Run != peer.ScopedJoin.Run ||
                        (tx.Database.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) == 0 ||
                        !Guid.TryParse(tx.Database.WorldId, out var world)) return false;
                    var actual = new W.Scope(world, tx.Database.WorldEpoch, AtomicIntentWal.ReadLineage(tx.Database), peer.PlayerId);
                    if (!actual.SameActorWorld(frame.K.Stream)) return false;
                    var key = new AtomicIntentKey(actual.World, actual.Epoch, frame.K.Stream.Lineage, actual.Actor, frame.K.Sequence, frame.K.Id);
                    var replyDto = HandleAdmitted(tx, actual.Actor, route, endpoint, key, original, action, frame.Handle, frame.CopyBody(), now, utc);
                    return AtomicIntentWireAdapter.TryMap(peer.ScopedJoin.Run, receivedRoute, peer.CurrentAtomicIntentRoute(), actual, frame, replyDto, out reply);
                }
            }

            // Derive sender, namespace and route from the current authenticated registry.
            // Identity never comes from a mod command or a stale WorldClientSession.
            private bool TryAdmit(WalTransactionService tx, SessionRegistry sessions, WorldClientSession peer, Definition endpoint,
                out Guid route) =>
                store.TryGetAtomicModRoute(tx, this, sessions, peer, endpoint.Mod, endpoint.Owner, endpoint.Schema, out route);

            internal AtomicIntentReply Handle(WalTransactionService tx, SessionRegistry sessions, WorldClientSession peer,
                Definition endpoint, AtomicIntentKey key, ushort quotedPrice, ushort quantity, Action action,
                Guid ticket, byte[] confirmedTerms, long now, long utc)
            {
                if (tx == null || endpoint == null || action < Action.Status || action > Action.Cancel) return Refused();
                var command = new M.Command(endpoint.Subject, quotedPrice, quantity);
                if (!command.Valid) return Refused();
                lock (tx.SyncRoot)
                {
                    return TryAdmit(tx, sessions, peer, endpoint, out var route)
                        ? HandleAdmitted(tx, peer.PlayerId, route, endpoint, key, command, action, ticket, confirmedTerms, now, utc)
                        : Refused();
                }
            }

            private AtomicIntentReply HandleAdmitted(WalTransactionService tx, Guid actor, Guid route, Definition endpoint,
                AtomicIntentKey key, M.Command command, Action action, Guid ticket, byte[] confirmedTerms, long now, long utc)
            {
                byte[] request = command.Encode();
                var core = tx.AtomicIntents;
                var before = core.GetBoundStatus(actor, key, route, now, Domain, request, action == Action.Status);
                if (action == Action.Status || before.Status == AtomicIntentStatus.Conflict || before.Status == AtomicIntentStatus.Archived ||
                    before.Status == AtomicIntentStatus.Applied || before.Status == AtomicIntentStatus.NoEffect ||
                    before.Status == AtomicIntentStatus.WrongLineage || before.Status == AtomicIntentStatus.Refused ||
                    before.Status == AtomicIntentStatus.Unavailable) return before;
                // Explicit recovery only. Never cancel an unbound stream position, acquire a new
                // ticket, or run the operation merely because a previous reply was lost.
                if (action == Action.Cancel)
                {
                    if (before.Status != AtomicIntentStatus.Pending && before.Status != AtomicIntentStatus.PendingNoLiveTicket) return before;
                    return core.CancelOrGetResult(actor, key, route, utc);
                }
                if (action == Action.Prepare)
                {
                    if (command.Price != endpoint.UnitPrice) return Refused();
                    if (before.Status == AtomicIntentStatus.Pending || before.Status == AtomicIntentStatus.PendingNoLiveTicket)
                        return core.Prepare(actor, key, route, now, utc, 15000, Domain, request, before.Cut, null);
                    if (before.Status != AtomicIntentStatus.NotOpenAtCut) return before;
                    var terms = Snapshot(command, actor, out _);
                    return terms == null ? Refused() : core.Prepare(actor, key, route, now, utc, 15000, Domain, request, before.Cut, terms);
                }
                if (action != Action.Confirm || before.Status != AtomicIntentStatus.Pending) return before;
                var currentTerms = Snapshot(command, actor, out var hw);
                AtomicCommitPlan plan = command.Price == endpoint.UnitPrice && AtomicIntentCodec.Same(currentTerms, confirmedTerms)
                    ? new AtomicCommitPlan(Array.Empty<byte>(), Result(command, currentTerms, hw + 1)) : null;
                return core.Confirm(actor, key, route, ticket, confirmedTerms, now, utc, before.Cut, plan);
            }
            internal enum Action { Status, Prepare, Confirm, Cancel }
            private static AtomicIntentReply Refused() => new AtomicIntentReply { Status = AtomicIntentStatus.Refused };

            private byte[] Snapshot(M.Command input, Guid actor, out uint hw)
            {
                hw = 0;
                var d = input.Subject;
                uint mod = d.ModId;
                if (!store.TryReadModCounter(mod, d.Schema, actor, d.CreditKey, out uint credits, out uint cr, out _) ||
                    !store.TryReadModCounter(mod, d.Schema, actor, d.TokenKey, out uint tokens, out uint tr, out hw) ||
                    hw > uint.MaxValue - 2) return null;
                var current = new M.Counters(credits, cr, tokens, tr);
                return current.CanExchange(input) ? current.Encode() : null;
            }

            private static byte[] Result(M.Command input, byte[] terms, uint firstRevision)
            {
                if (!M.Counters.TryRead(terms, out var before) || !before.CanExchange(input) ||
                    firstRevision == 0 || firstRevision == uint.MaxValue) throw AtomicIntentCodec.Bad();
                return new M.Counters(before.Credits - input.Cost, firstRevision,
                    before.Tokens + input.Quantity, firstRevision + 1).Encode();
            }
            public void ValidateOpen(AtomicIntentKey key, byte[] request, byte[] terms)
            {
                var input = Decode(request);
                if (!key.Valid || !M.Counters.TryRead(terms, out var before) || !before.CanExchange(input))
                    throw AtomicIntentCodec.Bad(); // grammar and quantities, not a reservation
            }
            public void Validate(WorldDatabase db, AtomicIntentKey key, ulong op, long utc, byte[] request, byte[] terms, byte[] facts, byte[] result)
            {
                var input = Decode(request);
                if (!ReferenceEquals(db, store._db) || op == 0 || utc <= 0 || facts == null || facts.Length != 0 ||
                    result == null || result.Length != 16) throw AtomicIntentCodec.Bad();
                var current = Snapshot(input, key.Actor, out uint hw);
                uint firstRevision = M.ReadUInt(result, 4);
                // Volatile writes may leave gaps in the mod's revision sequence on WAL-only replay.
                if (!AtomicIntentCodec.Same(current, terms) || firstRevision <= hw ||
                    !AtomicIntentCodec.Same(Result(input, terms, firstRevision), result)) throw AtomicIntentCodec.Bad();
            }
            public void Apply(WorldDatabase db, AtomicIntentKey key, ulong op, long utc, byte[] request, byte[] terms, byte[] facts, byte[] result)
            {
                // Validate has just run under the same WAL writer lock in both live and recovery Apply.
                var d = Decode(request).Subject;
                uint mod = d.ModId;
                store.ApplyModCounter(mod, d.Schema, key.Actor, d.CreditKey, result, 0, utc);
                store.ApplyModCounter(mod, d.Schema, key.Actor, d.TokenKey, result, 8, utc);
            }
        }
    }
}
