using BepInEx;
using SailwindCoop.ModBridge;

namespace SailwindModStarter
{
    // This registers an optional API feature and makes no changes to the game world.
    [BepInPlugin(Guid, "Sailwind Mod Starter", "1.0.0")]
    [BepInDependency("com.sailwind.coop", BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class StarterPlugin : BaseUnityPlugin
    {
        public const string Guid = "com.example.sailwindstarter";
        private CoopModBridge _bridge;

        private void Awake()
        {
            CoopModBridge.SessionCapabilities status;
            if (!CoopModBridge.TryCreate(Guid, "Sailwind Mod Starter", "1.0.0",
                out _bridge, out status, schemaVersion: 1, requirementPolicy: CoopModBridge.PolicyClientOptional))
            {
                Logger.LogWarning("Co-op registration unavailable: " + status.Status + " (" + status.Reason + ").");
                return;
            }

            LogStatus(status);
            _bridge.SessionStarted += OnSessionStarted;
        }

        private void OnSessionStarted(byte topology, uint netId, System.Guid playerId, bool leader, bool authority)
        {
            LogStatus(_bridge.GetSessionCapabilities());
            // Players already nearby at join need not generate PeerJoinedBubble events.
            if (!CoopModBridge.HasEntityDiscovery) return;
            uint[] peers = _bridge.GetBubblePeerNetIds();
            int compatible = 0;
            foreach (uint peer in peers)
                if (_bridge.IsPeerCompatible(peer)) compatible++;
            Logger.LogInfo("Nearby players with this mod: " + compatible + " of " + peers.Length);
        }

        private void LogStatus(CoopModBridge.SessionCapabilities status)
        {
            Logger.LogInfo("Co-op status: " + status.Status + " (" + status.Reason + ").");
        }

        private void OnDestroy()
        {
            if (_bridge != null)
            {
                _bridge.SessionStarted -= OnSessionStarted;
                _bridge.Dispose();
            }
        }
    }
}
