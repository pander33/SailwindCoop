#if EMBEDDED_HOST_PREVIEW
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    // The 3D title page of the invitation view. The state and the join action belong to CoopMenuUI.
    internal sealed partial class GameMenuUI
    {
        private EmbeddedRelayInvitations.Window _relayJoinWindow;

        private bool CanUseRelayJoinPreview() =>
            _place == Place.Title && _page != null && _page.activeInHierarchy &&
            (_settings == null || !_settings.Open) && !_typing && !_serversSubPageOpen &&
            !_coop.ModalOverlayOpen && _window.CanReceiveRelayInvite;

        private void OpenRelayJoinPreview()
        {
            if (!CanUseRelayJoinPreview()) return;
            _relayJoinWindow = _window.OpenRelayJoin(CanUseRelayJoinPreview);
            Refresh();
        }

        private void RefreshRelayJoinPreview()
        {
            if (_relayJoinWindow == null) return;
            _window.RefreshRelayJoin();
            if (!_window.IsRelayJoinOpen(_relayJoinWindow)) _relayJoinWindow = null;
        }

        private bool CloseRelayJoinPreview()
        {
            var window = _relayJoinWindow;
            _relayJoinWindow = null;
            return window != null && _window.CloseRelayJoin(window);
        }

        private string RelayJoinPreview(List<Entry> rows, out Entry primary)
        {
            string text = _window.RelayJoinText(out var shown);
            var back = new Entry("Back to servers", () => { CloseRelayJoinPreview(); Refresh(); });
            primary = back;
            if (shown == null) return text;
            primary = new Entry("Join", () => { _window.ConfirmRelayJoin(shown); Refresh(); });
            rows.Add(back);
            return text;
        }
    }
}
#endif
