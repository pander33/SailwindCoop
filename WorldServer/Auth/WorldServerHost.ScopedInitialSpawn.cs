using System;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal readonly struct ScopedInitialSpawn
    {
        internal readonly SpawnSelectMsg Selection; // null means the server assigned the starting region.
        internal readonly long EnqueuedAtMs;
        internal ScopedInitialSpawn(SpawnSelectMsg selection, long nowMs)
        {
            Selection = selection == null ? null : new SpawnSelectMsg
            {
                OptionId = selection.OptionId, Kind = selection.Kind, Region = selection.Region, VesselId = selection.VesselId,
            };
            EnqueuedAtMs = nowMs;
        }
    }

    public sealed partial class WorldServerHost
    {
        private const long ScopedInitialSpawnWaitMs = 30_000L;
        private bool _hasDeferredScopedSpawn;

        private static bool HoldsScopedBootstrapCut(WorldClientSession session) =>
            session.ScopedJoin.IsValid && !session.ScopedResnapshotSent && !session.ScopedGrantSent &&
            (session.Stage == PeerJoinStage.LoadingBootstrap || session.Stage == PeerJoinStage.WaitingCatchUpAck);

        private bool AnyScopedBootstrapCut()
        {
            foreach (var session in _sessionsById.Values)
                if (HoldsScopedBootstrapCut(session)) return true;
            return false;
        }

        private bool DeferScopedInitialSpawn(WorldClientSession session, SpawnSelectMsg selection, long nowMs)
        {
            if (!RequiresScopedAuthorityV1) return false;
            if (session.DeferredInitialSpawn.HasValue) return true; // One immutable intent per authenticated session.
            // Any initial spawn can create/claim a shared vessel. Its WAL entry isn't
            // proven private even to a distant loading client, so hold the commit
            // rather than adding an exception to the immutable global join cut.
            if (!_hasDeferredScopedSpawn && !AnyScopedBootstrapCut()) return false;
            _hasDeferredScopedSpawn = true;
            session.DeferredInitialSpawn = new ScopedInitialSpawn(selection, nowMs);
            session.SpawnChoiceStartedMs = nowMs;
            if (selection == null) session.Stage = PeerJoinStage.WaitingSpawnChoice;
            return true;
        }

        private void PumpScopedInitialSpawn(long nowMs)
        {
            if (!_hasDeferredScopedSpawn || _draining || RequiresStorageRecovery) return;
            WorldClientSession next = null;
            long enqueuedAt = long.MaxValue;
            foreach (var session in _sessionsById.Values)
            {
                if (session.Stage != PeerJoinStage.WaitingSpawnChoice ||
                    !(session.DeferredInitialSpawn is ScopedInitialSpawn pending)) continue;
                if (pending.EnqueuedAtMs < enqueuedAt ||
                    (pending.EnqueuedAtMs == enqueuedAt && (next == null || session.SessionId < next.SessionId)))
                {
                    next = session;
                    enqueuedAt = pending.EnqueuedAtMs;
                }
            }
            if (next == null) { _hasDeferredScopedSpawn = false; return; }
            var queued = next.DeferredInitialSpawn.Value;
            if (AnyScopedBootstrapCut())
            {
                if (nowMs - enqueuedAt < ScopedInitialSpawnWaitMs) return;
                // An expired request never invalidates someone else's valid cut.
                // Release the UI to choose again, or fail clearly for automatic starts.
                next.DeferredInitialSpawn = null;
                EmitLog("[ScopedJoin] Initial spawn deferred deadline");
                if (queued.Selection != null && Database.Players.TryGetValue(next.PlayerId, out var player))
                {
                    next.SpawnChoiceStartedMs = nowMs;
                    _transport.SendToPeer(next.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                        BuildSpawnOptionsMsg(player));
                }
                else
                {
                    _transport.DisconnectPeer(next.SessionId, RejectReason.SessionLocked,
                        "Another player is still loading. Rejoin to select a spawn.");
                    OnPeerDisconnected(next.SessionId, "scoped-spawn-deferred-deadline");
                }
                return;
            }
            // Process at most one candidate per tick. Its new bootstrap then
            // fences the next queued world mutation until admission or failure.
            next.DeferredInitialSpawn = null;
            long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (queued.Selection == null)
                CompleteAutomaticInitialSpawn(next, nowMs, utc);
            else
                ApplySpawnSelection(next, queued.Selection, nowMs, utc);
        }
    }
}
