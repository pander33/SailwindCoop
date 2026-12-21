using System;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopBehaviour
    {
        private bool TrySaveOwnerForMenu(MainMenuExitApproval approval, out string error)
        {
            var link = _ownerJoin;
            var host = EmbeddedHost;
            error = "The owner session changed. Check the world before leaving.";
            bool Current() => ReferenceEquals(link, _ownerJoin) && ReferenceEquals(host, EmbeddedHost) &&
                EmbeddedOwnerPlaying && OwnsMainMenuExit(approval) &&
                IsCurrentMainMenuExitApproval(approval) && !MainMenuExitBlocked();
            try
            {
                // Keep the exact owner link until ordinary client teardown. A
                // late disconnect from the retired port is never a guest loss.
                return host != null && Current() && host.TrySaveConnectedOwner(link, Current, out error);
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
            => TryStopPublishedOwner(link, current, out error);
    }
}
