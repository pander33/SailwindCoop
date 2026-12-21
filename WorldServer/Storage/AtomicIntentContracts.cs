using System;

namespace SailwindCoop.WorldServer
{
    // Paid operations share one strictly sequential intent stream per actor and world lineage.
    internal readonly struct AtomicIntentKey : IEquatable<AtomicIntentKey>
    {
        internal readonly Guid WorldId, Lineage, Actor, IntentId;
        internal readonly ulong WorldEpoch, Sequence;
        internal AtomicIntentKey(Guid worldId, ulong worldEpoch, Guid lineage, Guid actor, ulong sequence, Guid intentId)
        { WorldId = worldId; WorldEpoch = worldEpoch; Lineage = lineage; Actor = actor; Sequence = sequence; IntentId = intentId; }
        internal bool Valid => WorldId != Guid.Empty && WorldEpoch != 0 && Lineage != Guid.Empty &&
            Actor != Guid.Empty && Sequence != 0 && IntentId != Guid.Empty;
        public bool Equals(AtomicIntentKey other) => WorldId == other.WorldId && WorldEpoch == other.WorldEpoch &&
            Lineage == other.Lineage && Actor == other.Actor && Sequence == other.Sequence && IntentId == other.IntentId;
        public override bool Equals(object obj) => obj is AtomicIntentKey other && Equals(other);
        public override int GetHashCode() => WorldId.GetHashCode() ^ WorldEpoch.GetHashCode() ^ Lineage.GetHashCode() ^
            Actor.GetHashCode() ^ Sequence.GetHashCode() ^ IntentId.GetHashCode();
    }

    internal enum AtomicIntentStatus : byte
    {
        NotOpenAtCut, Pending, PendingNoLiveTicket, Applied, NoEffect, Archived,
        Conflict, WrongLineage, Unavailable, Refused, Head, Quoted
    }
    internal enum AtomicNoEffect : byte { None, Cancelled, Requote, Expired }

    // Only the transaction coordinator may populate this detached response. Open request/terms
    // are not secrets. Ticket is only returned by Prepare to its issuing authenticated route.
    internal sealed class AtomicIntentReply
    {
        internal AtomicIntentStatus Status;
        internal AtomicIntentKey Key;
        internal ulong Cut, LastClosed, OperationId;
        internal ushort Kind;
        internal byte[] Request = Array.Empty<byte>(), Terms = Array.Empty<byte>(), Result = Array.Empty<byte>();
        internal Guid Ticket;
        internal long RemainingMs;
        internal AtomicNoEffect Reason;
    }

    // Only opt-in domain grammars retain a bounded canonical request at the terminal cut.
    // Existing domains continue writing and accepting their original checkpoint format.
    internal interface IAtomicBoundRequestDomain : IAtomicDomainReducer
    {
        void ValidateRequest(byte[] canonicalRequest);
    }

    internal sealed class AtomicCommitPlan
    {
        internal readonly byte[] Facts, Result;
        internal AtomicCommitPlan(byte[] facts, byte[] result) { Facts = facts; Result = result; }
    }

    // Engine-owned schema handlers only. Validate is pure; Apply is deterministic and does not
    // consult a catalog, emit messages, invoke mod planners, or open another transaction.
    internal interface IAtomicDomainReducer
    {
        ushort Kind { get; }
        // Pure version/shape check; no catalog lookup. Also runs for checkpoint-covered Opens.
        void ValidateOpen(AtomicIntentKey key, byte[] request, byte[] terms);
        void Validate(WorldDatabase db, AtomicIntentKey key, ulong operationId, long utcMs,
            byte[] request, byte[] terms, byte[] facts, byte[] result);
        void Apply(WorldDatabase db, AtomicIntentKey key, ulong operationId, long utcMs,
            byte[] request, byte[] terms, byte[] facts, byte[] result);
    }
}
