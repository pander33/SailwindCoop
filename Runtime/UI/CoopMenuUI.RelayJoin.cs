#if EMBEDDED_HOST
using System;
using System.Globalization;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    // One receiver and one join action for both closed menus. Accepting an invitation in Steam only fills
    // this view. The Join button of the review on screen is the single place that starts a connection.
    public sealed partial class CoopMenuUI
    {
        private const float RelayInviteWindowSeconds = 120f;
        private EmbeddedRelayInvitations.Window _relayJoinWindow;
        private EmbeddedRelayInvitations.Review _relayJoinReview;
        private float _relayJoinExpiresAt;

        internal bool CanReceiveRelayInvite => _coop.CanConfirmPrivateRelayJoin && _hostThisGameConfirmation == null &&
            _mode == Mode.Offline && SteamLink.Ready;

        private bool CanShowRelayJoin() => _visible && CanReceiveRelayInvite;

        internal bool IsRelayJoinOpen(EmbeddedRelayInvitations.Window window) =>
            window != null && ReferenceEquals(window, _relayJoinWindow);

        // Checked by the inbox inside the Steam callback, not only at the next redraw.
        private static bool IsRelayJoinScopeCurrent(CoopBehaviour coop, Func<bool> surface, LocalInstanceSlot.Lease lease,
            int revision, float expiresAt) =>
            Time.unscaledTime < expiresAt && surface() && LocalInstanceSlot.IsActiveOwnerLease(lease) &&
            revision == coop.ClientProfileRevision;

        // The surface says whether the menu that shows the review is still open.
        internal EmbeddedRelayInvitations.Window OpenRelayJoin(Func<bool> surface)
        {
            if (_relayJoinWindow != null || !surface()) return null;
            _coop.CancelHostThisGameForTitleAction();
            var lease = LocalInstanceSlot.ReadActiveOwnerLease();
            if (lease == null) return null;
            int revision = _coop.ClientProfileRevision;
            float expiresAt = Time.unscaledTime + RelayInviteWindowSeconds;
            _relayJoinWindow = SteamLink.OpenRelayInvitePreviewWindow(
                () => IsRelayJoinScopeCurrent(_coop, surface, lease, revision, expiresAt));
            _relayJoinReview = null;
            _relayJoinExpiresAt = expiresAt;
            if (_relayJoinWindow == null) _status = "A signed-in Steam account is needed to receive this invitation.";
            else ClearStatus();
            return _relayJoinWindow;
        }

        internal void RefreshRelayJoin()
        {
            var window = _relayJoinWindow;
            if (window == null) return;
            if (Time.unscaledTime >= _relayJoinExpiresAt)
            {
                CloseRelayJoin(window);
                _status = "The Steam invitation window expired.";
                return;
            }
            if (_relayJoinReview != null ? !SteamLink.IsCurrentRelayInviteReview(_relayJoinReview)
                : !SteamLink.IsCurrentRelayInviteWindow(window))
            {
                CloseRelayJoin(window);
                return;
            }
            if (_relayJoinReview == null && SteamLink.TryReviewRelayInvite(window, out var review)) _relayJoinReview = review;
        }

        internal bool CloseRelayJoin(EmbeddedRelayInvitations.Window expected)
        {
            if (!IsRelayJoinOpen(expected)) return false;
            _relayJoinWindow = null;
            _relayJoinReview = null;
            SteamLink.CloseRelayInviteWindow(expected);
            return true;
        }

        internal string RelayJoinText(out EmbeddedRelayInvitations.Review shown)
        {
            shown = _relayJoinReview;
            if (shown == null) return "Accept your friend's invitation in Steam.\nNothing connects until you choose Join.";
            // The canonical values from the inbox, never an editable address or a profile name.
            return "Invitation received.\nSteam account: " + shown.Target.Account.ToString(CultureInfo.InvariantCulture) +
                " · Relay port: " + shown.Target.VirtualPort.ToString(CultureInfo.InvariantCulture);
        }

        internal void ConfirmRelayJoin(EmbeddedRelayInvitations.Review shown)
        {
            if (shown == null || !ReferenceEquals(shown, _relayJoinReview)) return;
            bool started = _coop.ConfirmPrivateRelayJoin(shown);
            CloseRelayJoin(_relayJoinWindow);
            // A failed start has already put its own reason on the failure screen.
            if (started) _status = "Connecting through Steam...";
            else if (string.IsNullOrEmpty(_coop.JoinFailure)) _status = "This invitation is no longer valid. Ask your friend for a new one.";
        }

        private void DrawRelayJoin()
        {
            var window = _relayJoinWindow;
            GUILayout.Label("STEAM INVITATION", _caption);
            GUILayout.Label(RelayJoinText(out var shown), _text);
            if (shown != null && GUILayout.Button("Join", _primaryButton, GUILayout.Height(ButtonHeight))) ConfirmRelayJoin(shown);
            if (GUILayout.Button("Back", _smallButton)) CloseRelayJoin(window);
        }
    }
}
#endif
