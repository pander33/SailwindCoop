using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal readonly struct ScopedSceneReady
    {
        internal readonly ScopedJoinKey Key;
        internal readonly ulong Order;
        internal readonly long EnqueuedAtMs;
        private readonly ulong _sessionId;
        private readonly long _baselineTick;
        private readonly bool _sceneLoaded;
        private readonly string _error;

        internal ScopedSceneReady(ScopedJoinKey key, ulong order, long nowMs, ClientBootstrapReadyMsg ready)
        {
            Key = key;
            Order = order;
            EnqueuedAtMs = nowMs;
            _sessionId = ready.SessionId;
            _baselineTick = ready.AppliedBaselineTick;
            _sceneLoaded = ready.SceneLoadOk;
            _error = ready.Error;
        }

        internal ClientBootstrapReadyMsg CopyMessage() => new ClientBootstrapReadyMsg
        {
            SessionId = _sessionId, AppliedBaselineTick = _baselineTick, SceneLoadOk = _sceneLoaded, Error = _error,
        };
    }

    public sealed partial class WorldServerHost
    {
        private bool _hasDeferredScopedReady;
        private ulong _scopedReadyOrder;

        private bool HasUnappliedScopedFence()
        {
            // Even a refused provisional member occupies the slot until its
            // disconnect/load deadline removes it from the roster. Otherwise
            // that removal could immediately invalidate the next fence.
            foreach (var session in _sessionsById.Values)
                if (session.Stage == PeerJoinStage.WaitingCatchUpAck && !session.ScopedGrantSent)
                    return true;
            return false;
        }

        private bool DeferScopedSceneReady(WorldClientSession session, ClientBootstrapReadyMsg ready, long nowMs)
        {
            if (!RequiresScopedAuthorityV1 || (!_hasDeferredScopedReady && !HasUnappliedScopedFence()))
                return false;

            // Do not enter WaitingCatchUpAck yet: clustering would insert this
            // peer and can invalidate another session's signed roster/epoch.
            // Keep buffering as LoadingBootstrap but bound the queue wait
            // separately: the client has already prepared its baseline.
            // Duplicate ready packets cannot change FIFO or renew the budget.
            session.DeferredScopedSceneReady = new ScopedSceneReady(session.ScopedJoin, ++_scopedReadyOrder, nowMs, ready);
            _hasDeferredScopedReady = true;
            return true;
        }

        private void PumpScopedSceneReadiness(long nowMs)
        {
            if (!_hasDeferredScopedReady || _draining || RequiresStorageRecovery || HasUnappliedScopedFence())
                return;

            WorldClientSession next = null;
            ScopedSceneReady first = default;
            foreach (var session in _sessionsById.Values)
            {
                if (session.Stage != PeerJoinStage.LoadingBootstrap ||
                    !(session.DeferredScopedSceneReady is ScopedSceneReady ready))
                    continue;
                if (next == null || ready.Order < first.Order)
                {
                    next = session;
                    first = ready;
                }
            }

            if (next == null) { _hasDeferredScopedReady = false; return; }
            next.DeferredScopedSceneReady = null;
            // Revalidate the exact originally accepted ready packet. A matching
            // route cannot make a newer shared WAL entry private.
            if (next.ScopedJoin.Equals(first.Key) && VerifyScopedBootstrapReady(next, first.CopyMessage()))
                PublishReadyCatchUp(next, nowMs);
        }
    }
}
