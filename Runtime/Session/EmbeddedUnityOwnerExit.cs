#if EMBEDDED_OWNER_UNITY_QA
using System;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopBehaviour
    {
        internal PlayableWorldSelection PrivateOwnerContinuation { get; private set; }

        private bool TrySavePrivateOwnerForMenu(MainMenuExitApproval approval, out string error)
        {
            var link = _privateOwnerJoin;
            error = "The owner session changed. Check the world before leaving.";
            bool Current() => ReferenceEquals(link, _privateOwnerJoin) && PrivateOwnerPlaying &&
                OwnsMainMenuExit(approval) && IsCurrentMainMenuExitApproval(approval) && !MainMenuExitBlocked();
            try
            {
                if (!Current() || !EmbeddedHost.TrySavePrivateOwner(link, Current, out var next, out error))
                    return false;
                ForgetPrivateOwnerJoin(link);
                PrivateOwnerContinuation = next;
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogError("[EmbeddedHost] Owner shutdown: " + e);
                error = "Could not confirm the hosted checkpoint. Check the game log.";
                return false;
            }
        }
    }

    public sealed partial class EmbeddedHostController
    {
        internal bool TrySavePrivateOwner(PrivateQaOwnerLink link, Func<bool> current,
            out PlayableWorldSelection next, out string error)
        {
            next = null;
            error = "The owner state is not ready to save. Wait for synchronization and try again.";
            if (link == null || !link.Published || !current() || !IsCurrentUnityQaOwner(link.Preparation)) return false;
            var ticket = link.Preparation.Candidate;
            if (!_startCandidates.HasUnityQaOrdinaryLifecycle(ticket)) return false;
            PlayableWorldSelection selection = null;

            bool WriteStop(out string failure)
            {
                failure = "The owner state is not ready to save. Wait for synchronization and try again.";
                if (!TryPollPrivateUnityQaOrdinary(link.Preparation, link.Attempt) || !MenuStopStillOwned || !current() ||
                    !TryReadPrivateUnityQaRoutePair(link, out var route) ||
                    !link.Preparation.Client.TryCaptureEmbeddedOwnerCheckpoint(out var vessels, out var character) ||
                    !current() || !HasPrivateUnityQaMatchingCanonicalOffers(link) || !MenuStopStillOwned) return false;
                return _startCandidates.TrySavePrivateOwner(ticket, route, vessels, character, out selection, out failure);
            }

            // Only the shared transaction may publish success after the lock is released.
            if (!TryRunMenuStop(_startCandidates.GetMenuStopTarget(ticket), ticket.WorldDirectory, WriteStop,
                () => TryCancelPrivateUnityQaOwner(link.Preparation), out error)) return false;
            next = selection;
            return true;
        }
    }
}

namespace SailwindCoop.WorldServer
{
    internal sealed partial class EmbeddedStartCandidates
    {
        internal bool TrySavePrivateOwner(Ticket ticket, DedicatedClientSession.PrivateQaAdmissionObservation route,
            BubbleCheckpointMsg vessels, PlayerCharacterStateMsg character, out PlayableWorldSelection next, out string error)
        {
            next = null;
            error = "The Embedded server is not ready to save.";
            if (!HasUnityQaOrdinaryLifecycle(ticket) || !_host.PreparingStop || !_host.CanRetainUnityQaOrdinaryPump ||
                !HasExistingOrdinaryQaPolicy(_ordinaryQaOwner, _ordinaryQaWitness)) return false;
            return _host.TrySavePrivateOwner(_ordinaryQaOwner, route, vessels, character, out next, out error);
        }
    }

    public sealed partial class WorldServerHost
    {
        internal bool TrySavePrivateOwner(EmbeddedUnityQaOwnerPin pin,
            DedicatedClientSession.PrivateQaAdmissionObservation route, BubbleCheckpointMsg vessels,
            PlayerCharacterStateMsg character, out PlayableWorldSelection next, out string error)
        {
            next = null;
            error = "The final owner state could not be applied. Wait for synchronization and try again.";
            if (!CanRetainUnityQaOrdinaryPump || route.Player != pin.PlayerId || Database.WorldId != route.World ||
                route.Scope.WorldEpoch != Database.WorldEpoch || !route.Scope.IsValid ||
                !_onlineSessionByPlayerId.TryGetValue(pin.PlayerId, out uint bound) || bound != route.Scope.Session ||
                !_sessionsById.TryGetValue(bound, out var session) || session.Stage != PeerJoinStage.Playing ||
                session.NetId != route.NetId || !session.ScopedJoin.Equals(route.Scope) ||
                session.IdentityPubKeyHex != pin.PublicKey || session.PlayerId != pin.PlayerId) return false;
            EmbeddedWorldOrigin.RequireExisting(Database, pin.PlayerId, pin.PublicKey);
            Wal.EnsureCheckpointable();
            if (!ApplyDirectEmbeddedClientFlush(pin.PlayerId, vessels, character, route.Scope.Session)) return false;
            long generation = Checkpoints.CurrentGeneration;
            if (!TrySaveAndDrainForMenu(hasOwner: true, stageVanilla: null, out error)) return false;
            if (Checkpoints.CurrentGeneration <= generation)
            {
                error = "The hosted stop checkpoint was not confirmed.";
                return false;
            }
            next = PlayableWorldSelection.Continue(Database.WorldId, Database.WorldEpoch, Checkpoints.CurrentGeneration);
            return true;
        }
    }
}
#endif
