#if EMBEDDED_OWNER_UNITY_QA
using System;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopBehaviour
    {
        private EmbeddedHostController.PrivateQaOwnerLink _privateOwnerJoin =>
            _ownerJoin as EmbeddedHostController.PrivateQaOwnerLink;

        // Availability and storage selection must not show a toast, log a
        // refusal, or open the Co-op menu. The explicit start still owns those
        // existing session side effects.
        private string ReadPrivateOwnerClientBlock()
        {
            if (LocalInstanceSlot.ActiveResetRequiresRecovery)
                return "This client profile needs reset recovery. See the game log.";
            string patchBlock = PatchHealth.Blocker;
            if (patchBlock != null) return "Co-op is unavailable with this game version: " + patchBlock + ".";
            if (Mods == null) return "Client setup is not ready.";
            return Mods.RestartRequired ? "Restart Sailwind to finish installing mods before hosting." : null;
        }

        private bool CanSelectPrivateOwner() =>
            IsOwnerAtIdleTitle() && ReadPrivateOwnerClientBlock() == null;

        // Explicit private entry only. Selection comes from New or a previously
        // read generation. Neither a directory nor a network endpoint is input.
        internal bool TryStartPrivateOwnerSession(PlayableWorldSelection selection, string expectedPublicKey,
            string witnessSha256, string passcode = "")
        {
            var client = Dedicated;
            var host = EmbeddedHost;
            if (selection?.OwnedWorld == null || expectedPublicKey?.Length != 64 || witnessSha256?.Length != 64 ||
                !CanStartOwner()) return false;

            if (!host.TryPreparePrivateUnityQaOwner(client, selection, witnessSha256, out var preparation))
                return false;
            if (!string.Equals(preparation.Pin.PublicKey, expectedPublicKey, StringComparison.OrdinalIgnoreCase))
            {
                host.TryCancelOwnerPreparation(preparation);
                return false;
            }
            return TryStartPreparedOwner(host, preparation, passcode);
        }
    }
}
#endif
