#if EMBEDDED_HOST_PREVIEW
using System;
using System.Collections.Generic;
using System.Globalization;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    // The F8 and 3D surfaces share one exact picker and the same confirmed recipient.
    // A row denotes a friend in the one list read when this picker was explicitly opened.
    internal sealed class HostPreviewRelayInvitePicker
    {
        private const int PageSize = 3;
        internal readonly MainMenuExitApproval Scope;
        internal readonly EmbeddedHostController Owner;
        internal readonly EmbeddedRelayInviteOffers.Offer Offer;
        private readonly SteamInviteFriend[] _friends;
        private readonly int _selected;
        internal readonly int Page;
        internal int Pages => (_friends.Length + PageSize - 1) / PageSize;
        internal int First => Page * PageSize;
        internal int End => Math.Min(_friends.Length, First + PageSize);
        internal bool Confirming => _selected >= 0;
        internal SteamInviteFriend Recipient => Confirming ? _friends[_selected] : default;
        internal string Message => Confirming
            ? "Send a Steam invite to\n" + SteamInvitePicker.Name(Recipient) + "\nSteam ID: " + Recipient.Id.ToString(CultureInfo.InvariantCulture) + "?"
            : _friends.Length == 0 ? "No Steam friends found." : "Choose a Steam friend to invite to this world.";

        internal HostPreviewRelayInvitePicker(MainMenuExitApproval scope, EmbeddedHostController owner,
            EmbeddedRelayInviteOffers.Offer offer, SteamInviteFriend[] friends, int page = 0, int selected = -1)
        {
            Scope = scope; Owner = owner; Offer = offer; _friends = friends; Page = page; _selected = selected;
        }

        internal string Label(int index) => SteamInvitePicker.FormatFriendRow(_friends[index]);
        internal HostPreviewRelayInvitePicker Select(int index) => !Confirming && index >= First && index < End
            ? new HostPreviewRelayInvitePicker(Scope, Owner, Offer, _friends, Page, index) : this;
        internal HostPreviewRelayInvitePicker Move(int delta) => !Confirming && Page + delta >= 0 && Page + delta < Pages
            ? new HostPreviewRelayInvitePicker(Scope, Owner, Offer, _friends, Page + delta) : this;
    }

    public sealed partial class CoopMenuUI
    {
        private HostPreviewRelayInvitePicker _previewRelayInvites;
        internal HostPreviewRelayInvitePicker ViewPreviewRelayInvites { get; private set; }
        internal bool ViewCanOpenPreviewRelayInvites { get; private set; }

        private void SnapshotRelayInvitePreview()
        {
            var picker = _previewRelayInvites;
            bool canInvite = _previewSetup == null && _previewHosting && !PreviewStopping;
            if (picker != null && (!canInvite ||
                !_coop.HostActions.IsRelayInvitePreviewCurrent(picker.Scope, picker.Owner, picker.Offer)))
                ClosePreviewRelayInvites(picker);
            ViewPreviewRelayInvites = _previewRelayInvites;
            ViewCanOpenPreviewRelayInvites = canInvite && _previewRelayInvites == null &&
                _coop.HostActions.CanOpenRelayInvitePreview(_previewScope);
        }

        internal void OpenPreviewRelayInvites(MainMenuExitApproval scope)
        {
            if (_previewSetup != null || _previewRelayInvites != null || PreviewStopping) return;
            if (_coop.HostActions.TryOpenRelayInvitePreview(scope, out var host, out var offer, out var friends))
                _previewRelayInvites = new HostPreviewRelayInvitePicker(scope, host, offer, friends);
            else _status = "The Steam listener or owner session is no longer available.";
        }

        internal void SelectPreviewRelayInvite(HostPreviewRelayInvitePicker picker, int index)
        {
            if (picker != null && ReferenceEquals(_previewRelayInvites, picker)) _previewRelayInvites = picker.Select(index);
        }

        internal void MovePreviewRelayInvites(HostPreviewRelayInvitePicker picker, int delta)
        {
            if (picker != null && ReferenceEquals(_previewRelayInvites, picker)) _previewRelayInvites = picker.Move(delta);
        }

        internal bool ClosePreviewRelayInvites() => ClosePreviewRelayInvites(_previewRelayInvites);

        internal bool ClosePreviewRelayInvites(HostPreviewRelayInvitePicker picker)
        {
            if (picker == null || !ReferenceEquals(_previewRelayInvites, picker)) return false;
            _previewRelayInvites = null;
            picker.Owner.CloseRelayInvitePreviewOffer(picker.Offer);
            return true;
        }

        internal void SendPreviewRelayInvite(HostPreviewRelayInvitePicker picker)
        {
            if (picker?.Confirming != true || !ReferenceEquals(_previewRelayInvites, picker)) return;
            if (_previewSetup != null || PreviewStopping) { ClosePreviewRelayInvites(picker); return; }
            try
            {
                var recipient = picker.Recipient;
                _status = _coop.HostActions.TrySendRelayInvitePreview(picker.Scope, picker.Owner, picker.Offer, recipient.Id)
                    ? "Steam accepted the invite for " + SteamInvitePicker.Name(recipient) + "."
                    : "Steam did not send the invite. Check the owner session and Steam friendship before trying again.";
            }
            finally { ClosePreviewRelayInvites(picker); }
        }

        private void DrawPreviewRelayInvites(HostPreviewRelayInvitePicker picker)
        {
            GUILayout.Label("INVITE VIA STEAM", _caption);
            GUILayout.Label(picker.Message, _muted);
            if (!picker.Confirming)
            {
                for (int i = picker.First; i < picker.End; ++i)
                    if (GUILayout.Button(picker.Label(i), _button, GUILayout.Height(ButtonHeight))) SelectPreviewRelayInvite(picker, i);
                if (picker.Page > 0 && GUILayout.Button("< Previous page", _smallButton)) MovePreviewRelayInvites(picker, -1);
                if (picker.Page + 1 < picker.Pages && GUILayout.Button("Next page >", _smallButton)) MovePreviewRelayInvites(picker, 1);
            }
            else if (GUILayout.Button("Send invite", _primaryButton, GUILayout.Height(ButtonHeight))) SendPreviewRelayInvite(picker);
            if (GUILayout.Button(picker.Confirming ? "Cancel" : "Back", _smallButton)) ClosePreviewRelayInvites(picker);
        }
    }

    internal sealed partial class GameMenuUI
    {
        private string BuildPreviewRelayInvites(HostPreviewRelayInvitePicker picker, List<Entry> rows, out Entry primary)
        {
            if (picker.Confirming)
            {
                rows.Add(new Entry("Cancel", () => { _window.ClosePreviewRelayInvites(picker); Refresh(); }));
                primary = new Entry("Send invite", () => { _window.SendPreviewRelayInvite(picker); Refresh(); });
            }
            else
            {
                for (int i = picker.First; i < picker.End; ++i)
                {
                    int slot = i;
                    rows.Add(new Entry(picker.Label(slot), () => { _window.SelectPreviewRelayInvite(picker, slot); Refresh(); }));
                }
                if (picker.Page > 0) rows.Add(new Entry("< Previous page", () => { _window.MovePreviewRelayInvites(picker, -1); Refresh(); }));
                if (picker.Page + 1 < picker.Pages) rows.Add(new Entry("Next page >", () => { _window.MovePreviewRelayInvites(picker, 1); Refresh(); }));
                primary = new Entry("Back to host controls", () => { _window.ClosePreviewRelayInvites(picker); Refresh(); });
            }
            return "Invite via Steam\n" + picker.Message;
        }
    }
}
#endif
