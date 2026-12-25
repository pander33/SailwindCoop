using System;
using System.Runtime.CompilerServices;

namespace SailwindCoop.Sync
{
    // Membership in the first scene scan is normally evidence of a saved item.
    // An identified native issuance is stronger evidence: this object was just
    // created for a mission, even if the scan has not finished settling yet.
    internal static class NativeFreightBaseline
    {
        internal static bool Includes(bool seenInInitialScan, Guid issuedFreight) =>
            seenInInitialScan && issuedFreight == Guid.Empty;
    }

    // One original native coroutine, not the replaceable entries in the
    // five-slot mission projection. Weak identities die with the native objects.
    internal sealed class NativeFreightIssuance<TMission, TGood>
        where TMission : class where TGood : class
    {
        internal sealed class Issue
        {
            internal readonly Guid Crew, Id = Guid.NewGuid();
            internal Issue(Guid crew) { Crew = crew; }
            internal bool Submitted { get; private set; }
            internal int Slot { get; private set; }
            internal int RegisteredCount { get; set; }
            internal void Submit(int slot)
            {
                if (Submitted) return;
                Slot = slot;
                Submitted = true;
            }
        }

        internal sealed class Good
        {
            internal readonly Issue Issue;
            internal bool Sent { get; private set; }
            private bool _confirmed;
            internal bool PendingPublication => !Sent && !_confirmed;
            internal Good(Issue issue) { Issue = issue; }
            internal void MarkSent() => Sent = true;

            // Reliable enqueue is not a server acknowledgement. Do not lose
            // this new local crate to a peer leader's partial manifest.
            internal bool ProtectFromPrune(bool serverKnown, bool tombstone)
            {
                if (serverKnown || tombstone) _confirmed = true;
                return !_confirmed;
            }
        }

        private readonly ConditionalWeakTable<TMission, Issue> _accepts = new ConditionalWeakTable<TMission, Issue>();
        private readonly ConditionalWeakTable<TGood, Good> _goods = new ConditionalWeakTable<TGood, Good>();

        internal void Begin(TMission mission, Guid crew)
        {
            _accepts.Remove(mission);
            _accepts.Add(mission, new Issue(crew));
        }

        internal Issue FindIssue(TMission mission, Guid crew) =>
            _accepts.TryGetValue(mission, out var issue) && issue.Crew == crew ? issue : null;

        internal void Forget(TMission mission) => _accepts.Remove(mission);

        internal void Track(Issue issue, TGood good)
        {
            if (!issue.Submitted || _goods.TryGetValue(good, out _)) return;
            _goods.Add(good, new Good(issue));
            issue.RegisteredCount++;
        }

        internal Good FindGood(TGood good, Guid crew) =>
            _goods.TryGetValue(good, out var tracked) && tracked.Issue.Crew == crew ? tracked : null;
    }
}