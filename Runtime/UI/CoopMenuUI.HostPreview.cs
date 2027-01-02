#if EMBEDDED_HOST
using System;
using System.Globalization;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal enum HostPreviewCommand { Lock, Pause, PassOutMode, NightShops, Save, ConfirmStop, Cancel, Stop, OpenInternet, CloseInternet, CopyInternet }

    public sealed partial class CoopMenuUI
    {
        private EmbeddedHostStatus _previewStatus;
        private bool _previewHosting;
        private MainMenuExitApproval _previewScope, _previewStop;
        private string _previewStopNotice = "";

        internal const string HostThisGameLabel = "Host this game";
        internal const string HostThisGamePrompt = "Your game will be saved and reloaded for co-op. Save and stop writes your progress back to this save; the old one is kept as a backup.";
        internal const string HostThisGameLeavesEarlier = "An earlier hosted game from this save was not written back. It will be left out.";
        internal static string HostThisGameNote(HostThisGameOptions shown) => shown?.LeavesEarlierGame == true ? "\n" + HostThisGameLeavesEarlier : "";
        private HostThisGameOptions _hostThisGameConfirmation;
        internal HostThisGameOptions ViewHostThisGameConfirmation { get; private set; }
        internal bool ViewHostThisGameVisible { get; private set; }
        internal bool ViewCanHostThisGame { get; private set; }
        internal string ViewHostThisGameReason { get; private set; } = "";
        internal string ViewHostThisGameStatus { get; private set; } = "";
        internal bool ViewHostThisGameBusy { get; private set; }
        internal string PreviewStopNotice => PreviewStopping ? _previewStopNotice : "";
        internal object RecoveryScope { get; private set; }
        internal string RecoveryText { get; private set; }
        private object _confirmRecoveryStop;
        internal string RecoveryAction => _confirmRecoveryStop != null ? "Confirm Save and Stop" : "Save and Stop";

        internal void StopOwnerRecovery(object scope)
        {
            if (scope == null || !ReferenceEquals(scope, _coop.OwnerReconnectScope)) return;
            if (!ReferenceEquals(scope, _confirmRecoveryStop))
            {
                _confirmRecoveryStop = scope;
                return;
            }
            _confirmRecoveryStop = null;
            _coop.HostActions.TryCancelOwnerReconnectForStop();
        }

        internal void KeepReconnecting() => _confirmRecoveryStop = null;
        internal bool PreviewHosting => _previewHosting;
        internal EmbeddedHostStatus PreviewStatus => _previewStatus;
        internal bool PreviewInternetOffered => _previewHosting &&
            EmbeddedInternetSession.CanOffer(_previewStatus.Stage == EmbeddedHostStage.Running, !_previewStatus.LoopbackOnly, _previewStatus.UdpPort);
        internal InternetAccess PreviewInternetState { get; private set; }
        internal string PreviewInternetButton => PreviewInternetState switch
        {
            InternetAccess.Opening => "Opening...",
            InternetAccess.Open or InternetAccess.OpenManually => "Close to internet",
            _ => "Open to internet"
        };
        internal HostPreviewCommand PreviewInternetCommand => PreviewInternetState == InternetAccess.Open ||
            PreviewInternetState == InternetAccess.OpenManually ? HostPreviewCommand.CloseInternet : HostPreviewCommand.OpenInternet;
        internal string PreviewInternetDetails { get; private set; }
        internal string PreviewHostText
        {
            get
            {
                string steam = _coop.EmbeddedHost?.SteamRelayNote;
                string summary = _previewStatus.SummaryText;
                if (_previewStatus.Stage == EmbeddedHostStage.Running)
                {
                    summary = (_previewStatus.Paused ? "World paused" : "Hosting your world") +
                        (_previewStatus.Locked ? " · Locked" : "") + " · " + _previewStatus.Playing +
                        (_previewStatus.Playing == 1 ? " sailor" : " sailors");
                    if (!_previewStatus.LoopbackOnly) summary += "\nUDP port " + _previewStatus.UdpPort;
                }
                return string.IsNullOrEmpty(steam) ? summary : summary + "\n" + steam;
            }
        }
        internal MainMenuExitApproval PreviewScope => _previewScope;
        internal bool PreviewStopping => _previewStop != null;

        // Both menus confirm the exact options captured on the click, not whichever slot
        // or profile happens to be current on the next Layout/Update.
        internal void OpenHostThisGameConfirmation()
        {
            if (_hostThisGameConfirmation != null || !_coop.IsHostThisGameVisible) return;
            _hostThisGameConfirmation = _coop.CaptureHostThisGameOptions(out string error);
            _status = _hostThisGameConfirmation == null ? error : "";
        }

        internal bool ConfirmHostThisGame(HostThisGameOptions shown)
        {
            if (shown == null || !ReferenceEquals(shown, _hostThisGameConfirmation)) return false;
            if (!shown.TryOptions(out _)) return false;
            CloseHostThisGameConfirmation();
            bool accepted = _coop.TryHostThisGame(shown, out string error);
            shown.Passcode = "";
            _status = accepted ? "" : error;
            return accepted;
        }

        internal bool CloseHostThisGameConfirmation()
        {
            bool open = _hostThisGameConfirmation != null;
            _hostThisGameConfirmation = null;
            return open;
        }

        private void SnapshotHostPreview()
        {
            var stage = _coop.HostThisGameStage;
            if (stage != HostThisGameStage.AskingCarryover) _hostWithoutFriends = false;
            ViewHostThisGameBusy = stage != HostThisGameStage.Idle && stage != HostThisGameStage.Failed;
            ViewHostThisGameStatus = stage == HostThisGameStage.Idle ? "" : _coop.HostThisGameStatus ?? "";
            ViewHostThisGameVisible = _coop.IsHostThisGameVisible && !ViewHostThisGameBusy;
            string reason = "";
            ViewCanHostThisGame = ViewHostThisGameVisible && _coop.CanHostThisGame(out reason);
            ViewHostThisGameReason = reason ?? "";
            if (!ViewHostThisGameVisible && _hostThisGameConfirmation != null)
            {
                _hostThisGameConfirmation.Passcode = "";
                CloseHostThisGameConfirmation();
            }
            ViewHostThisGameConfirmation = _hostThisGameConfirmation;
            RefreshRelayJoin();
            RecoveryScope = _coop.OwnerReconnectScope;
            if (!ReferenceEquals(RecoveryScope, _confirmRecoveryStop)) _confirmRecoveryStop = null;
            if (RecoveryScope != null)
            {
                var seconds = (int)Math.Ceiling(_coop.EmbeddedHost.OwnerReconnect.RemainingSeconds);
                RecoveryText = seconds > 0
                    ? "Reconnecting to your world. Guests can keep playing. The server will save and stop in " + seconds + " s if you cannot reconnect."
                    : "Saving and stopping your world...";
            }
            _previewHosting = RecoveryScope == null && _coop.HasCanonicalOwnerSession && _coop.EmbeddedOwnerPlaying;
            _previewStatus = _previewHosting ? _coop.HostActions.ReadStatus() : default;
            _previewScope = _previewHosting ? _coop.CaptureMainMenuExitApproval() : null;
            var host = _coop.EmbeddedHost;
            PreviewInternetState = PreviewInternetOffered ? host.Internet : InternetAccess.Closed;
            PreviewInternetDetails = PreviewInternetOffered ? host.InternetText : "";
            if (PreviewInternetOffered && !host.InternetPasscodeSet)
            {
                // In 3D the first line also carries the page number. Leave space for it;
                // the following result (including IPv6) and setup hint fit the four-line parchment.
                PreviewInternetDetails = "Anyone with the address can join.\n" +
                    (PreviewInternetDetails.Length == 0 ? "" : PreviewInternetDetails + "\n") +
                    "Set Passcode when starting Host this game.";
            }
            if (!_previewHosting || _previewStop?.Matches(_previewScope) != true) _previewStop = null;
            SnapshotRelayInvitePreview();
        }

        internal bool CloseHostSetup()
        {
            bool open = _previewStop != null;
            if (_hostThisGameConfirmation != null) _hostThisGameConfirmation.Passcode = "";
            open |= CloseHostThisGameConfirmation();
            open |= ClosePreviewRelayInvites();
            _previewStop = null;
            _previewStopNotice = "";
            return open;
        }

        internal void HostCommand(HostPreviewCommand action, MainMenuExitApproval scope, EmbeddedHostStatus displayed)
        {
            if (scope == null || !_coop.EmbeddedOwnerPlaying || !scope.Matches(_coop.CaptureMainMenuExitApproval()))
            {
                _previewStop = null;
                _status = "Session changed. Reopen the host controls.";
                return;
            }
            var gateway = _coop.HostActions;
            var live = gateway.ReadStatus();
            if (live.Stage != EmbeddedHostStage.Running || live.Locked != displayed.Locked ||
                live.Paused != displayed.Paused || live.PassOutRecoverToPort != displayed.PassOutRecoverToPort ||
                live.ShopsOpenAtNight != displayed.ShopsOpenAtNight)
            {
                _previewStop = null;
                _status = "Host state changed. Try again.";
                return;
            }
            switch (action)
            {
                case HostPreviewCommand.OpenInternet:
                case HostPreviewCommand.CloseInternet:
                case HostPreviewCommand.CopyInternet:
                    var host = _coop.EmbeddedHost;
                    if (host == null || !PreviewInternetOffered || live.LoopbackOnly || live.UdpPort != displayed.UdpPort ||
                        host.Internet != PreviewInternetState) return;
                    if (action == HostPreviewCommand.OpenInternet)
                    {
                        if (!host.TryOpenToInternet(out string problem)) _status = problem;
                    }
                    else if (action == HostPreviewCommand.CloseInternet) host.CloseToInternet();
                    else if (host.Internet == InternetAccess.Open && host.InternetEndpoint.Length > 0)
                        GUIUtility.systemCopyBuffer = host.InternetEndpoint;
                    break;
                case HostPreviewCommand.Lock:
                    _status = gateway.TrySetSessionLocked(!live.Locked, out bool locked)
                        ? locked ? "Session locked" : "Session unlocked" : "Cannot change access right now.";
                    break;
                case HostPreviewCommand.Pause:
                    _status = gateway.TrySetWorldPaused(!live.Paused, out bool paused)
                        ? paused ? "World paused" : "World resumed" : "Cannot change pause right now.";
                    break;
                case HostPreviewCommand.PassOutMode:
                    _status = gateway.TrySetPassOutRecoverToPort(!live.PassOutRecoverToPort, out bool recoverToPort)
                        ? (recoverToPort ? "Pass out: wake at port (vanilla)" : "Pass out: wake on boat")
                        : "Cannot change pass-out mode right now.";
                    break;
                case HostPreviewCommand.NightShops:
                    _status = gateway.TrySetShopsOpenAtNight(!live.ShopsOpenAtNight, out bool openAtNight)
                        ? (openAtNight ? "Shops stay open at night" : "Shops close at night (vanilla)")
                        : "Cannot change shop hours right now.";
                    break;
                case HostPreviewCommand.Save:
                    _status = gateway.TryWriteCheckpoint(out long generation, out string error)
                        ? "Saved checkpoint " + generation : error;
                    break;
                case HostPreviewCommand.ConfirmStop:
                    if (_previewStop?.Matches(scope) == true) return;
                    ClosePreviewRelayInvites();
                    _previewStop = scope;
                    _previewStopNotice = CaptureHostedSlotNotice();
                    break;
                case HostPreviewCommand.Cancel: _previewStop = null; break;
                case HostPreviewCommand.Stop:
                    if (_previewStop?.Matches(scope) != true) return;
                    _previewStop = null;
                    _status = gateway.TryRequestSaveAndEndSession(out string failure) ? "Saving world..." : failure;
                    break;
            }
        }

        // Only called by a confirmation-opening action. Neither menu enumerates the
        // world from its render/snapshot path, and a missing count must not block a stop.
        internal string CaptureHostedSlotNotice()
        {
            var host = _coop.EmbeddedHost;
            if (host?.SlotTarget == null) return "";
            try
            {
                if (host.TryCountHostedSlotLeftBehind(out int boats, out int items) && (boats > 0 || items > 0))
                    return boats.ToString(CultureInfo.InvariantCulture) + " boats and " +
                        items.ToString(CultureInfo.InvariantCulture) + " items stay in this world. Hosting this solo save again creates a new world.";
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[EmbeddedHost] Could not count what stays in the hosted world: " + e.Message); }
            return "";
        }

        // The fallback window, when the game's own menu is not available.
        private bool _hostWithoutFriends;
        private void DrawCarryoverQuestion()
        {
            GUILayout.Label(_hostWithoutFriends ? HostThisGameFlow.CarryoverWarning : _coop.HostThisGameStatus, _text);
            if (GUILayout.Button("Host without it", _primaryButton))
            {
                if (_hostWithoutFriends) _coop.AnswerHostThisGameCarryover(hostWithout: true);
                _hostWithoutFriends = !_hostWithoutFriends;
            }
            if (GUILayout.Button(_hostWithoutFriends ? "Cancel" : "Stop", _smallButton))
            {
                if (!_hostWithoutFriends) _coop.AnswerHostThisGameCarryover(hostWithout: false);
                _hostWithoutFriends = false;
            }
        }

        private void DrawHostThisGameConfirmation(HostThisGameOptions shown)
        {
            GUILayout.Label("HOST THIS GAME", _caption);
            GUILayout.Label(HostThisGamePrompt + HostThisGameNote(shown), _text);
            bool controlsEnabled = GUI.enabled;
            GUI.enabled = controlsEnabled && shown.AllowsGuests;
            if (GUILayout.Button("Guests: " + shown.GuestStartLabel, _smallButton)) shown.ToggleGuestStartMode();
            GUI.enabled = controlsEnabled;
            GUILayout.Label(shown.AllowsGuests ? shown.GuestStartDetails : "Applies when guests can join.", _muted, GUILayout.Height(22f));
            if (GUILayout.Button("Access: " + shown.Access, _smallButton)) shown.NextAccess();
            // Fixed space for access hints and the LAN controls. Keep the IMGUI tree identical
            // when Access is clicked, including on the MouseUp event before the next Layout.
            GUILayout.Label(shown.Details, _muted, GUILayout.Height(40f));
            GUI.enabled = controlsEnabled && shown.UsesLan;
            GUILayout.BeginHorizontal();
            GUILayout.Label("UDP port (0 = auto)", _muted);
            GUI.SetNextControlName("CoopMenuField_HostPort");
            string port = GUILayout.TextField(shown.PortText, 5, _textField, GUILayout.Width(76f));
            GUILayout.Label("Players (" + HostThisGameOptions.LimitRange + ")", _muted);
            GUI.SetNextControlName("CoopMenuField_HostLimit");
            string limit = GUILayout.TextField(shown.LimitText, 3, _textField, GUILayout.Width(54f));
            GUILayout.EndHorizontal();
            bool advertise = GUILayout.Toggle(shown.AdvertiseLan, "Show in LAN search");
            GUI.enabled = controlsEnabled;
            if (shown.UsesLan) { shown.PortText = port; shown.LimitText = limit; shown.AdvertiseLan = advertise; }
            GUI.enabled = controlsEnabled && shown.AllowsGuests;
            GUILayout.BeginHorizontal();
            GUILayout.Label("Passcode", _muted, GUILayout.Width(CaptionWidth));
            GUI.SetNextControlName("CoopMenuField_HostPasscode");
            string passcode = GUILayout.PasswordField(shown.Passcode, '*', 64, _textField);
            GUILayout.EndHorizontal();
            GUI.enabled = controlsEnabled;
            if (shown.AllowsGuests) shown.Passcode = passcode;
            GUILayout.Label("Optional session passcode. Applies to this hosted session.", _muted);
            bool valid = shown.TryOptions(out _);
            GUILayout.Label(!valid ? shown.ValidationError : " ", _muted, GUILayout.Height(24f));
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Cancel", _smallButton))
            {
                shown.Passcode = "";
                CloseHostThisGameConfirmation();
            }
            GUI.enabled = controlsEnabled && valid;
            if (GUILayout.Button(HostThisGameLabel, _primaryButton)) ConfirmHostThisGame(shown);
            GUI.enabled = controlsEnabled;
            GUILayout.EndHorizontal();
        }

        private void DrawHostControls()
        {
            if (ViewPreviewRelayInvites != null) { DrawPreviewRelayInvites(ViewPreviewRelayInvites); return; }
            var state = _previewStatus;
            GUILayout.Label("HOST WORLD", _caption);
            GUILayout.Label(PreviewHostText, _text);
            if (!state.LoopbackOnly && _viewHostAddress.Length > 0) GUILayout.Label(_viewHostAddress, _muted);
            void Button(string label, HostPreviewCommand cmd)
            {
                if (GUILayout.Button(label, cmd == HostPreviewCommand.Stop ? _dangerButton : _smallButton))
                    HostCommand(cmd, _previewScope, state);
            }
            if (PreviewStopping)
            {
                GUILayout.Label("Save and end this world for all players?", _text);
                if (PreviewStopNotice.Length != 0) GUILayout.Label(PreviewStopNotice, _muted);
                Button("Save and stop", HostPreviewCommand.Stop);
                Button("Cancel", HostPreviewCommand.Cancel);
                return;
            }
            Button(state.Locked ? "Unlock session" : "Lock session", HostPreviewCommand.Lock);
            Button(state.Paused ? "Resume world" : "Pause world", HostPreviewCommand.Pause);
            Button(state.PassOutRecoverToPort ? "Pass out: At port (vanilla)" : "Pass out: On boat", HostPreviewCommand.PassOutMode);
            Button(state.ShopsOpenAtNight ? "Night shops: Open" : "Night shops: Closed (vanilla)", HostPreviewCommand.NightShops);
            if (ViewCanOpenPreviewRelayInvites && GUILayout.Button("Invite via Steam", _smallButton))
                OpenPreviewRelayInvites(_previewScope);
            if (PreviewInternetOffered)
            {
                if (!string.IsNullOrEmpty(PreviewInternetDetails)) GUILayout.Label(PreviewInternetDetails, _muted);
                if (PreviewInternetState == InternetAccess.Opening)
                {
                    GUILayout.Label(PreviewInternetButton, _muted);
                    Button("Close to internet", HostPreviewCommand.CloseInternet);
                }
                else Button(PreviewInternetButton, PreviewInternetCommand);
                if (PreviewInternetState == InternetAccess.Open) Button("Copy address", HostPreviewCommand.CopyInternet);
            }
            Button("Save checkpoint", HostPreviewCommand.Save);
            Button("Save and stop...", HostPreviewCommand.ConfirmStop);
        }
    }
}
#endif
