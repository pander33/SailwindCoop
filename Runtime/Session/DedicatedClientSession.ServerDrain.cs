using System;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine.SceneManagement;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        // A transport timeout, generic close, pre-Playing refusal or a different
        // peer does not release a borrowed scene. No disconnect text prefix/pattern is accepted.
        private bool IsCurrentPublishedServerDrain(NetPeer peer, DisconnectMsg message) =>
            message?.Reason == DisconnectMsg.WorldServerDrainReason && IsServerPeer(peer) &&
            !_stopping && !_disposed && !IsLocalEmbeddedOwner && !SkipDiskStageForLocalHost &&
            LastRejectReason == RejectReason.None && JoinTicket > 0 && HasPublishedWorldSession &&
            SupportsScopedAuthorityV1 && MatchesScopedSession(_scopedJoin) &&
            SessionId != 0 && AssignedNetId > 1 && PlayerId != Guid.Empty && !string.IsNullOrEmpty(WorldId);

        private Func<bool> CaptureWorldServerDrainDeparture(NetPeer peer, DisconnectMsg message)
        {
            if (!IsCurrentPublishedServerDrain(peer, message)) return null;
            try { return CoopBehaviour.Instance?.CaptureDrainedDedicatedGuest(this); }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Dedicated] Could not verify the departing borrowed scene: " + e.Message);
                return null; // Existing disconnect handling is still responsible for this link.
            }
        }
    }

    public sealed partial class CoopBehaviour
    {
        // Called before StopCore resets the joined world's identity. The
        // continuation exists only for this one synchronous reported disconnect.
        internal Func<bool> CaptureDrainedDedicatedGuest(DedicatedClientSession client)
        {
            bool OwnsBorrowedScene() => ReferenceEquals(Instance, this) && _ownerJoin == null &&
                EmbeddedHost?.RetainsHostedWorld != true &&
                !_bubbleStayInOwnWorld && _clientCoopWorldLoaded && _inHostWorldCopy && _loadedDedicatedWorldCopy &&
                _dedicatedSlotSaved && !_loadingDedicatedStagedWorld && !_discardDedicatedWorldOnLoadEnd &&
                !_waitingForOwnSave && !_mainMenuExitCommitted &&
                (!_leavingWorld || _returningToMainMenu && _activeMainMenuExitApproval?.Mode == MainMenuExitMode.DedicatedGuest);

            var target = _sessionJoinTarget;
            long ticket = client.JoinTicket;
            if (target == null || !OwnsDedicatedSession(client, target, ticket) || !OwnsBorrowedScene() ||
                !string.Equals(_loadedDedicatedWorldId, client.WorldId, StringComparison.Ordinal) ||
                _loadedDedicatedWorldEpoch != client.WorldEpoch || _loadedDedicatedPlayerId != client.PlayerId) return null;
            var profileLease = LocalInstanceSlot.ReadActiveOwnerLease();
            if (profileLease == null) return null;
            var scene = SceneManager.GetActiveScene();
            if (!scene.IsValid()) return null;
            int nativeSlot = SaveSlots.currentSlot;
            if (nativeSlot != _dedicatedSavedTargetSlot) return null;
            int generation = _sessionGen, profileRevision = ClientProfileRevision;

            return () =>
            {
                // Both the scene and the profile can change inside close callbacks.
                // An obsolete departure must never clear a replacement's route.
                if (client.State != DedicatedClientState.Failed || !OwnsDedicatedSession(client, target, ticket) ||
                    _sessionGen != generation || ClientProfileRevision != profileRevision || !OwnsBorrowedScene() ||
                    !LocalInstanceSlot.IsActiveOwnerLease(profileLease) || SceneManager.GetActiveScene().handle != scene.handle ||
                    SaveSlots.currentSlot != nativeSlot || _dedicatedSavedTargetSlot != nativeSlot) return false;

                LeaveTerminatedBorrowedWorld("dedicated-server-drained",
                    "The server stopped. Returning to the main menu.", reportError: false, preserveLocalHost: true);
                return true;
            };
        }
    }
}
