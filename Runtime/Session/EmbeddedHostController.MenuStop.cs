using System;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class EmbeddedHostController
    {
        private delegate bool WriteMenuStop(out string error);

        private bool TryStopPublishedOwner(OwnerLink link, Func<bool> approved, out string error)
        {
            const string notReady = "The owner state is not ready to save. Wait for synchronization and try again.";
            error = notReady;
            if (_menuStopInProgress || _releasing || RecoveryRequired ||
                link?.Owner?.Client == null || approved == null || !link.Published) return false;
            var preparation = link.Owner;
            var candidate = preparation.Candidate;
            long ticket = link.Ticket;
            var scope = _publishedOwnerScope;
            bool OwnsPublishedCut() =>
                link.Published && ticket > 0 && ticket == _publishedOwnerTicket && link.Port == _ownerPort &&
                ReferenceEquals(link.Attempt, _ownerAttempt) && scope.Equals(_publishedOwnerScope) &&
                MatchesOwnerRoute(preparation, ticket, out var live) && scope.Equals(live);
            bool Current() => OwnsPublishedCut() && approved() && link.MatchesApproval(this) && OwnsPublishedCut();
            bool CanSample() => MenuStopStillOwned && Current() && MenuStopStillOwned;
            if (!Current()) return false;
            var target = SlotTarget;
            var slot = BeginHostedSlotWrite(candidate);
            bool WriteStop(out string failure)
            {
                failure = notReady;
                if(!CanSample()||!link.Poll(this)||!CanSample())return false;
                if(CoopBehaviour.Instance?.PrepareAdminFreeBodySave()==false)
                {failure="Move clear of solid geometry before saving.";return false;}
                if (!CanSample() || !preparation.Client.TryCaptureEmbeddedOwnerCheckpoint(out var vessels, out var character, out var retainedWalls,out var flightPose) ||
                    !CanSample()) return false;
                // The exact scoped update goes directly to the single writer.
                // Neither a periodic acknowledgment nor a queued send is proof.
                bool saved = _startCandidates.TrySaveOwner(candidate, scope, vessels, character, retainedWalls,
                    out failure, out var refusal, slot?.Stage, slot?.RecordStop,flightPose);
                if (!saved && refusal != EmbeddedOwnerSaveRefusal.None)
                {
                    try { Plugin.Logger?.LogWarning("[EmbeddedHost] Final owner checkpoint rejected: " + refusal + "."); }
                    catch { } // A failed log must not change the reversible stop outcome.
                }
                return saved;
            }
            bool stopped = TryRunMenuStop(_startCandidates.GetMenuStopTarget(candidate), candidate.WorldDirectory, WriteStop,
                () => ReleaseCanonicalCandidate(candidate), out error);
            if (stopped && target != null) HostedWorldRetention.Start(target.ConfigRoot, target.Slot, target.Profile);
            return stopped;
        }

        // Both controller entries use the same reversible stop and exact release.
        // The shell still owns its admission evidence and final state capture.
        private bool TryRunMenuStop(EmbeddedMenuStopTarget target, string directory,
            WriteMenuStop write, Func<bool> release, out string error)
        {
            error = RecoveryMessage ?? "The embedded world is not available for a fresh checkpoint.";
            if (target?.IsCurrent != true || !TryBeginMenuStopScope()) return false;

            bool prepared = false;
            bool releaseStarted = false;
            bool ReleaseOnce()
            {
                if (releaseStarted || !target.IsCurrent) return false;
                releaseStarted = true;
                try
                {
                    if (release() && !target.IsCurrent) return true;
                    RequireRecovery(directory, "The world could not be released after stopping.");
                }
                catch (Exception e) { RequireRecovery(directory, e.Message); }
                return false;
            }

            try
            {
                prepared = target.TryPrepare();
                if (!prepared)
                {
                    error = "The embedded world cannot start another save.";
                    return false;
                }
                if (!write(out error)) return false;
                // The shell cannot turn an ordinary acknowledgement into a
                // successful stop. Require the exact server's completed drain.
                if (!target.HasConfirmedDrain)
                {
                    error = "The hosted stop checkpoint was not confirmed.";
                    return false;
                }
                if (!ReleaseOnce())
                {
                    error = RecoveryMessage ?? "The hosted session changed during shutdown.";
                    return false;
                }
                if (!MenuStopStillOwned)
                {
                    error = RecoveryMessage ??
                        "The hosted world closed during shutdown. Reopen its saved checkpoint from the title menu.";
                    return false;
                }
                error = "";
                return true;
            }
            catch (Exception e)
            {
                error = RecoveryMessage ?? e.Message;
                return false;
            }
            finally
            {
                try
                {
                    if (!releaseStarted && target.RequiresRecovery(prepared))
                    {
                        RequireRecovery(directory, string.IsNullOrEmpty(error)
                            ? "The final stop could not be confirmed. Check the game log." : error);
                        ReleaseOnce();
                    }
                    else if (prepared && !releaseStarted) target.Cancel();
                }
                finally { EndMenuStopScope(); }
            }
        }
    }
}
