using System;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class EmbeddedHostController
    {
        private delegate bool WriteMenuStop(out string error);

        private bool TryStopPublishedOwner(OwnerPreparation preparation, Func<bool> current,
            Func<bool> poll, out string error)
        {
            const string notReady = "The owner state is not ready to save. Wait for synchronization and try again.";
            error = notReady;
            long ticket = _publishedOwnerTicket;
            var scope = _publishedOwnerScope;
            bool Current() => ticket > 0 && current() && _publishedOwnerTicket == ticket &&
                MatchesOwnerRoute(preparation, ticket, out var live) && scope.Equals(live);
            if (!Current()) return false;
            var candidate = preparation.Candidate;
            bool WriteStop(out string failure)
            {
                failure = notReady;
                if (!poll() || !MenuStopStillOwned || !Current() ||
                    !preparation.Client.TryCaptureEmbeddedOwnerCheckpoint(out var vessels, out var character) ||
                    !Current() || !MenuStopStillOwned) return false;
                return _startCandidates.TrySaveOwner(candidate, scope, vessels, character, out failure);
            }
            return TryRunMenuStop(_startCandidates.GetMenuStopTarget(candidate), candidate.WorldDirectory, WriteStop,
                () => TryCancelOwnerPreparation(preparation), out error);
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
