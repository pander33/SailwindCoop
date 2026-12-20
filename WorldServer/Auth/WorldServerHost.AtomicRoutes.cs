using System;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private void RevokeScopedAtomicIntentRoute(WorldClientSession session)
        {
            var old = session.ForgetAtomicIntentRoute();
            if (old != Guid.Empty) WalTx?.AtomicIntents?.RevokeRoute(session.PlayerId, old);
        }

        // Called only by trusted admission and scope lifecycle, never by a paid
        // packet. Reobserving the same scope does not rotate a live ticket.
        internal void RefreshScopedAtomicIntentRoute(WorldClientSession session)
        {
            if ((Database.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) == 0) return;
            if (session.Stage != PeerJoinStage.Playing || !session.ScopedGrantSent || !session.ScopedJoin.IsValid ||
                session.PlayerId == Guid.Empty || session.Routing.BubbleId == 0 || session.Routing.BubbleEpoch == 0 ||
                !_sessionsById.TryGetValue(session.SessionId, out var current) || !ReferenceEquals(current, session))
            {
                RevokeScopedAtomicIntentRoute(session);
                return;
            }
            if (session.CurrentAtomicIntentRoute() != Guid.Empty) return;
            RevokeScopedAtomicIntentRoute(session);
            if (!WalTx.AtomicIntents.BindAuthenticatedRoute(session.PlayerId, session.IssueAtomicIntentRoute()))
                session.ForgetAtomicIntentRoute(); // a later authoritative scope refresh may retry
        }
    }
}
