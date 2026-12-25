using System;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal readonly struct ScopedInitialSpawn
    {
        internal readonly SpawnSelectMsg Selection; // null means the server assigned the starting region.
        internal readonly ulong Order;
        internal ScopedInitialSpawn(SpawnSelectMsg selection, ulong order)
        {
            Selection = selection == null ? null : new SpawnSelectMsg
            {
                OptionId = selection.OptionId, Kind = selection.Kind, Region = selection.Region, VesselId = selection.VesselId,
                LegacyCharacter = selection.LegacyCharacter?.Clone(),
            };
            Order = order;
        }
    }

    public sealed partial class WorldServerHost
    {
        private const long ScopedPreBootstrapWaitMs = 300_000L;
        private bool _hasDeferredScopedBootstrap;
        private ulong _scopedBootstrapOrder;

        private static bool HoldsScopedBootstrapCut(WorldClientSession session) =>
            session.ScopedJoin.IsValid && !session.ScopedResnapshotSent && !session.ScopedGrantSent &&
            (session.Stage == PeerJoinStage.LoadingBootstrap || session.Stage == PeerJoinStage.WaitingCatchUpAck);

        private bool AnyScopedBootstrapCut()
        {
            foreach (var session in _sessionsById.Values)
                if (HoldsScopedBootstrapCut(session)) return true;
            return false;
        }

        private static ulong ScopedPreBootstrapOrder(WorldClientSession session)
        {
            if (session.Stage == PeerJoinStage.WaitingScopedBootstrap)
                return session.DeferredReturningBootstrapOrder;
            if (session.Stage == PeerJoinStage.WaitingSpawnChoice && session.DeferredInitialSpawn is ScopedInitialSpawn initial)
                return initial.Order;
            return 0;
        }

        private bool HasQueuedScopedBootstrap()
        {
            if (!_hasDeferredScopedBootstrap) return false;
            foreach (var session in _sessionsById.Values)
                if (ScopedPreBootstrapOrder(session) != 0) return true;
            _hasDeferredScopedBootstrap = false;
            return false;
        }

        private bool DeferScopedReturningBootstrap(WorldClientSession session, long nowMs)
        {
            if (!RequiresScopedAuthorityV1) return false;
            if (session.DeferredReturningBootstrapOrder != 0) return true;
            if (!HasQueuedScopedBootstrap())
            {
                if (!AnyScopedBootstrapCut()) return false;
                // Ordinary returns don't change the cut. For a stored boat,
                // eligibility is checked without running hooks or applying it.
                Guid playerId = session.PlayerId;
                bool pendingImport = MayClaimPrivateImport(playerId, session.IdentityPubKeyHex) &&
                    Economy.CanCompletePendingVanillaOwnerImport(playerId);
                if (!pendingImport && !Economy.HasRestorableStoredVessel(playerId) &&
                    !NeedsWorldContentStarterBeltGrant(session) && !NeedsCoopGuideBeltGrant(session)) return false;
            }

            // Don't open a new cut ahead of queued work or publish a durable
            // restore/import while any preceding cut still needs to apply.
            _hasDeferredScopedBootstrap = true;
            session.DeferredReturningBootstrapOrder = ++_scopedBootstrapOrder;
            session.DeferredReturningBootstrapAtMs = nowMs;
            session.Stage = PeerJoinStage.WaitingScopedBootstrap;
            return true;
        }

        private bool DeferScopedInitialSpawn(WorldClientSession session, SpawnSelectMsg selection, long nowMs)
        {
            if (!RequiresScopedAuthorityV1) return false;
            if (session.DeferredInitialSpawn.HasValue) return true; // One immutable intent per authenticated session.
            // Any initial spawn can create/claim a shared vessel. Its WAL entry isn't
            // proven private even to a distant loading client, so hold the commit
            // rather than adding an exception to the immutable global join cut.
            if (!HasQueuedScopedBootstrap() && !AnyScopedBootstrapCut()) return false;
            _hasDeferredScopedBootstrap = true;
            session.DeferredInitialSpawn = new ScopedInitialSpawn(selection, ++_scopedBootstrapOrder);
            session.SpawnChoiceStartedMs = nowMs;
            if (selection == null) session.Stage = PeerJoinStage.WaitingSpawnChoice;
            return true;
        }

        private void PumpScopedPreBootstrap(long nowMs)
        {
            if (!_hasDeferredScopedBootstrap || _draining || RequiresStorageRecovery || AnyScopedBootstrapCut()) return;
            WorldClientSession next = null;
            ulong oldestOrder = ulong.MaxValue;
            foreach (var session in _sessionsById.Values)
            {
                ulong order = ScopedPreBootstrapOrder(session);
                if (order == 0 || order >= oldestOrder) continue;
                next = session;
                oldestOrder = order;
            }
            if (next == null) { _hasDeferredScopedBootstrap = false; return; }

            // The deadline pass runs first. Admit only one request per tick;
            // each resulting cut fences any later shared mutation.
            long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (next.Stage == PeerJoinStage.WaitingScopedBootstrap)
            {
                next.DeferredReturningBootstrapOrder = 0;
                next.DeferredReturningBootstrapAtMs = 0;
                BeginReturningBootstrap(next, nowMs, utc);
                return;
            }

            var queued = next.DeferredInitialSpawn.Value;
            next.DeferredInitialSpawn = null;
            if (queued.Selection == null)
                CompleteAutomaticInitialSpawn(next, nowMs, utc);
            else
                ApplySpawnSelection(next, queued.Selection, nowMs, utc);
        }
    }
}
