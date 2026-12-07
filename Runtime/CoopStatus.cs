using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;

namespace SailwindCoop
{
    /// <summary>
    /// Public reflection contract read by external mods (e.g. Sailwind Radio's CoopSession)
    /// to detect whether the local game is in an active co-op session and whether it is the host.
    /// </summary>
    public static class CoopStatus
    {
        public static bool InSession
        {
            get
            {
                var coop = CoopBehaviour.Instance;
                if (coop?.Dedicated != null && coop.Dedicated.IsActive)
                {
                    var state = coop.Dedicated.State;
                    return state == DedicatedClientState.LoadingBootstrap ||
                        state == DedicatedClientState.WaitingCatchUp ||
                        (state == DedicatedClientState.Playing && GameState.playing && !GameState.currentlyLoading);
                }
                var net = coop?.Net;
                if (net == null || net.Role == Role.None || net.State != LinkState.Connected)
                    return false;
                if (net.Role == Role.Host)
                    return GameState.playing && !GameState.currentlyLoading;
                return coop.SaveTransfer?.LoadingHostWorld == true ||
                    (GameState.playing && (coop.PendingJoinLeavesHostCopy || !coop.ClientAwaitingWorldSync));
            }
        }

        public static bool IsCaptain
        {
            get
            {
                var coop = CoopBehaviour.Instance;
                if (coop?.IsDedicatedPlaying == true)
                    return SessionGateway.IsHostOrBubbleLeader(coop.Net);
                var net = coop?.Net;
                return net != null && net.Role == Role.Host && net.State == LinkState.Connected;
            }
        }
    }
}
