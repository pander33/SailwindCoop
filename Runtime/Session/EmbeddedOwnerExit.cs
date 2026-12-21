using System;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopBehaviour
    {
        private bool TrySaveOwnerForMenu(MainMenuExitApproval approval, out string error)
        {
            var link = _ownerJoin;
            error = "The owner session changed. Check the world before leaving.";
            bool Current() => ReferenceEquals(link, _ownerJoin) && EmbeddedOwnerPlaying &&
                OwnsMainMenuExit(approval) && IsCurrentMainMenuExitApproval(approval) && !MainMenuExitBlocked();
            try
            {
                if (!Current() || !EmbeddedHost.TrySaveConnectedOwner(link, Current, out error))
                    return false;
                ForgetOwnerJoin(link);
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
        internal bool TrySaveConnectedOwner(OwnerLink link, Func<bool> current, out string error)
        {
            error = "The owner state is not ready to save. Wait for synchronization and try again.";
            if (link == null || !link.Published || !IsCurrentOwnerPreparation(link.Owner)) return false;
            bool Approved() => current() && link.MatchesApproval(this);
            return TryStopPublishedOwner(link.Owner, Approved,
                () => link.Poll(this), out error);
        }
    }
}
