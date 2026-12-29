namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        // Playing is also used synchronously while applying a provisional scoped
        // snapshot. Only the committed live grant may drive gameplay input here.
        internal bool HasPublishedWorldSession => State == DedicatedClientState.Playing &&
            !_projectingScopedJoin && _joinCommitted && (!SupportsScopedAuthorityV1 || _scopedLiveReceived);

        internal System.Guid CurrentServerRun => SupportsScopedAuthorityV1 && MatchesScopedSession(_scopedJoin)
            ? _scopedJoin.Run : System.Guid.Empty;

        internal bool IsReplayingWorld => IsApplyingJoinCatchUp(_serverPeer);

        // A callback can synchronously tear down the link or start another join.
        private bool IsPublishedJoin(long ticket) =>
            JoinTicket == ticket && HasPublishedWorldSession && IsConnected &&
            ReferenceEquals(CoopBehaviour.Instance?.Dedicated, this);

        private void CompletePublishedLegacyGuestPersonalSource(long ticket)
        {
            if (JoinTicket == ticket && HasPublishedWorldSession)
            {
                ConfirmTradeReceipts(ticket);
                Bootstrap.ClearLegacyGuestPersonalSource(WorldId, WorldEpoch, PlayerId);
            }
        }
    }
}
