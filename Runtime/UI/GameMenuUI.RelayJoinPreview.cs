#if EMBEDDED_HOST_PREVIEW
using System;
using System.Globalization;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        private const float RelayInviteWindowSeconds = 120f;
        private EmbeddedRelayInvitations.Window _relayJoinWindow;
        private EmbeddedRelayInvitations.Review _relayJoinReview;

        private float _relayJoinExpiresAt;

        // This is a private title-page receiver for an already active Steam account.
        // It never enables Steam or offers a fake Ready/Join action.
        private bool CanUseRelayJoinPreview() =>
            !IsolatedUnityQa.FixtureBuild && _place == Place.Title && _page != null && _page.activeInHierarchy &&
            !_window.Visible && (_settings == null || !_settings.Open) && _window.PreviewSetup == null &&
            _window.ViewMode == CoopMenuUI.Mode.Offline && !_typing && !_serversSubPageOpen &&
            !GameState.playing && !GameState.currentlyLoading && !GameState.changingStartRegion &&
            !_coop.HasPendingWorldJoin && !_coop.LeavingWorld && !_coop.ReturningToMainMenu && !_coop.ModalOverlayOpen &&
            !_coop.NeedsPasscodePrompt && _coop.Reconnect?.Active != true &&
            _coop.Dedicated?.State == DedicatedClientState.Idle && _coop.EmbeddedHost?.RetainsHostedWorld != true &&
            PatchHealth.Blocker == null && SteamLink.Ready;

        // Checked by the transport inbox in the existing Steam callback, not just at the next redraw.
        private bool IsRelayJoinPreviewScopeCurrent(LocalInstanceSlot.Lease lease, int revision, float expiresAt) =>
            Time.unscaledTime < expiresAt && CanUseRelayJoinPreview() &&
            LocalInstanceSlot.IsActiveOwnerLease(lease) && revision == _coop.ClientProfileRevision;

        private void OpenRelayJoinPreview()
        {
            if (_relayJoinWindow != null || !CanUseRelayJoinPreview()) return;
            var lease = LocalInstanceSlot.ReadActiveOwnerLease();
            if (lease == null) return;
            int revision = _coop.ClientProfileRevision;
            float expiresAt = Time.unscaledTime + RelayInviteWindowSeconds;
            var window = SteamLink.OpenRelayInvitePreviewWindow(() => IsRelayJoinPreviewScopeCurrent(lease, revision, expiresAt));
            if (window == null)
            {
                _window.Status = "A signed-in Steam account is needed to receive this invitation.";
                _refreshAt = 0f;
                return;
            }

            _relayJoinWindow = window;
            _relayJoinExpiresAt = expiresAt;
            _window.ClearStatus();
            Refresh();
        }

        private void RefreshRelayJoinPreview()
        {
            var window = _relayJoinWindow;
            if (window == null) return;

            if (Time.unscaledTime >= _relayJoinExpiresAt)
            {
                CloseRelayJoinPreview();
                _window.Status = "The Steam invitation window expired.";
                return;
            }
            if (_relayJoinReview != null)
            {
                if (!SteamLink.IsCurrentRelayInviteReview(_relayJoinReview)) CloseRelayJoinPreview();
                return;
            }
            if (!SteamLink.IsCurrentRelayInviteWindow(window))
            {
                CloseRelayJoinPreview();
                return;
            }
            if (SteamLink.TryReviewRelayInvite(window, out var review)) _relayJoinReview = review;
        }

        private bool CloseRelayJoinPreview() => CloseRelayJoinPreview(_relayJoinWindow);

        private bool CloseRelayJoinPreview(EmbeddedRelayInvitations.Window expected)
        {
            if (expected == null || !ReferenceEquals(expected, _relayJoinWindow)) return false;
            _relayJoinWindow = null;
            _relayJoinReview = null;

            SteamLink.CloseRelayInviteWindow(expected);
            return true;
        }

        private string RelayJoinPreview(out Entry primary)
        {
            var window = _relayJoinWindow;
            primary = new Entry("Back to servers", () => { if (CloseRelayJoinPreview(window)) Refresh(); });
            if (_relayJoinReview == null)
                return "Accept an Embedded invite in Steam.\nJoining is disabled in this preview.";
            // Use the canonical value from the inbox, never the editable join address or a Steam profile name.
            var target = _relayJoinReview.Target;
            return "Embedded invitation received.\nSteam account: " + target.Account.ToString(CultureInfo.InvariantCulture) +
                   " · Relay port: " + target.VirtualPort.ToString(CultureInfo.InvariantCulture) +
                   "\nJoining is disabled in this preview.";
        }
    }
}
#endif
