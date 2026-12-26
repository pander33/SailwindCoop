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
                Bootstrap.ClearLegacyGuestPersonalSource(WorldId, WorldEpoch, PlayerId);
                if (_automaticEmbeddedSpawnTicket == ticket && !string.IsNullOrEmpty(_automaticEmbeddedSpawnWarning))
                {
                    // Show skipped-item detail once more after a long native
                    // load; an informative toast never introduces a choice.
                    string warning = _automaticEmbeddedSpawnWarning;
                    _automaticEmbeddedSpawnWarning = "";
                    try { CoopBehaviour.Instance?.ShowToast(warning, 12f); }
                    catch (System.Exception) { } // Presentation cannot undo a published character.
                }
            }
        }
    }
}
