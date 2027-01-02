#if EMBEDDED_HOST
using System;
using System.Collections.Generic;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        private enum HostField { Port, Limit, Passcode }
        private HostField _hostField;
        private HostThisGameOptions _editingHost;
        private HostThisGameOptions _lanOptions;
        private HostThisGameOptions CurrentHostOptions => _hostedSlotOptions ?? _window.ViewHostThisGameConfirmation;
        private MainMenuExitApproval _hostControlsPageScope;
        private bool _hostControlsOpen;
        private string _mainMenuHostedSlotNotice = "";

        private void EditHostField(HostThisGameOptions options, HostField field)
        {
            _editingHost = options;
            _hostField = field;
            _typing = true;
        }

        private void EndHostField()
        {
            if (_editingHost == null) return;
            _editingHost = null;
            _typing = false;
            _typingEndedFrame = Time.frameCount;
            _refreshAt = 0f;
        }

        private void ReadHostField()
        {
            var options = _editingHost;
            if (options == null || !ReferenceEquals(options, CurrentHostOptions) || Input.GetKeyDown(KeyCode.Escape))
            {
                EndHostField();
                return;
            }
            string text = _hostField == HostField.Port ? options.PortText : _hostField == HostField.Limit ? options.LimitText : options.Passcode;
            int maxLen = _hostField == HostField.Port ? 5 : _hostField == HostField.Limit ? 3 : 64;
            bool Accept(char c) => _hostField == HostField.Passcode ? !char.IsControl(c) : c >= '0' && c <= '9';
            bool control = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (control && (Input.GetKeyDown(KeyCode.A) || Input.GetKeyDown(KeyCode.Backspace)))
            {
                text = "";
            }
            else if (control && Input.GetKeyDown(KeyCode.V))
            {
                string clip = (GUIUtility.systemCopyBuffer ?? "").Replace("\r", "").Replace("\n", "").Trim();
                foreach (char c in clip)
                {
                    if (text.Length >= maxLen) break;
                    if (Accept(c)) text += c;
                }
            }
            foreach (char c in Input.inputString)
            {
                if (c == '\n' || c == '\r') { EndHostField(); break; }
                if (c == '\b')
                {
                    if (text.Length > 0) text = text.Substring(0, text.Length - 1);
                }
                else if (text.Length < maxLen && Accept(c))
                {
                    text += c;
                }
            }
            if (_hostField == HostField.Port) options.PortText = text;
            else if (_hostField == HostField.Limit) options.LimitText = text;
            else options.Passcode = text;
            _refreshAt = 0f;
        }

        private string HostThisGameConfirmation(List<Entry> rows, out Entry primary)
        {
            var shown = CurrentHostOptions;
            bool restoring = _hostedSlotOptions != null;
            _heading = restoring ? "Continue hosted game" : CoopMenuUI.HostThisGameLabel;
            string code = shown.Passcode.Length > 0 ? new string('*', Math.Min(16, shown.Passcode.Length)) : "None";
            if (_editingHost != null)
            {
                primary = new Entry("Done", () => { EndHostField(); Refresh(); });
                if (_hostField == HostField.Limit)
                {
                    rows.Add(new Entry("Players: " + shown.LimitText + "_", EndHostField));
                    return "Players including you (" + HostThisGameOptions.LimitRange + "). Press Enter to finish.";
                }
                rows.Add(new Entry(_hostField == HostField.Port ? "Port: " + shown.PortText + "_" : "Passcode: " + code + "_", EndHostField));
                return _hostField == HostField.Port ? "UDP port (0 = automatic). Press Enter to finish." :
                    "Optional passcode for this hosted session. Press Enter to finish.";
            }
            void Change(Action change)
            {
                if (!ReferenceEquals(shown, CurrentHostOptions)) return;
                change();
                Refresh();
            }
            if (shown.UsesLan && ReferenceEquals(_lanOptions, shown))
            {
                rows.Add(new Entry("UDP port: " + shown.PortText, () => Change(() => EditHostField(shown, HostField.Port))));
                rows.Add(new Entry("Up to " + shown.LimitText + " players", () => Change(() => EditHostField(shown, HostField.Limit))));
                rows.Add(new Entry("Show on LAN: " + (shown.AdvertiseLan ? "On" : "Off"),
                    () => Change(() => shown.AdvertiseLan = !shown.AdvertiseLan)));
                primary = new Entry("Done", () => Change(() => _lanOptions = null));
                return shown.TryOptions(out _) ? shown.Access + " · Players including you (" + HostThisGameOptions.LimitRange + ")." : shown.ValidationError;
            }
            _hostSetupLayout = true;
            rows.AddRange(BuildHostThisGameRows(shown, code, Change,
                () => EditHostField(shown, HostField.Passcode),
                () => _lanOptions = shown,
                () =>
                {
                    if (restoring) ClearRestoreOptions();
                    else { shown.Passcode = ""; _window.CloseHostThisGameConfirmation(); }
                }));
            bool valid = shown.TryOptions(out _);
            if (restoring)
            {
                primary = new Entry("Continue hosted game", () => ContinueHostedSlot(shown), valid);
                return shown.ParchmentDetails(valid);
            }
            primary = new Entry(CoopMenuUI.HostThisGameLabel, () =>
            {
                // The automated departure must first observe the ready native title.
                // Reopening this page early disables that native screen.
                _window.ConfirmHostThisGame(shown);
                Refresh();
            }, valid);
            return shown.ParchmentDetails(valid);
        }

        // Fixed row order and explicitly disabled guest/LAN slots avoid shifting the other controls.
        private static Entry[] BuildHostThisGameRows(HostThisGameOptions options, string code, Action<Action> change,
            Action editPasscode, Action openLanSettings, Action cancel)
        {
            return new[]
            {
                new Entry("Guests: " + options.GuestStartLabel, options.AllowsGuests ? (Action)(() => change(options.ToggleGuestStartMode)) : null, options.AllowsGuests),
                new Entry("Access: " + options.Access, () => change(options.NextAccess)),
                new Entry("Passcode: " + code, options.AllowsGuests ? (Action)(() => change(editPasscode)) : null, options.AllowsGuests),
                new Entry("LAN settings...", options.UsesLan ? (Action)(() => change(openLanSettings)) : null, options.UsesLan),
                new Entry("Cancel", () => change(cancel))
            };
        }

        private string HostControls(List<Entry> rows, out Entry primary)
        {
            var picker = _window.ViewPreviewRelayInvites;
            if (picker != null) return BuildPreviewRelayInvites(picker, rows, out primary);
            var status = _window.PreviewStatus;
            var scope = _window.PreviewScope;
            Entry Control(string label, HostPreviewCommand command) => new Entry(label, () =>
            {
                _window.HostCommand(command, scope, status);
                Refresh();
            }, status.Stage == EmbeddedHostStage.Running);
            if (_window.PreviewStopping)
            {
                rows.Add(Control("Yes, save and stop", HostPreviewCommand.Stop));
                primary = Control("Cancel", HostPreviewCommand.Cancel);
                string notice = _window.PreviewStopNotice;
                _legacyPromptLayout = notice.Length != 0;
                return "Save and stop this world? All players will be disconnected." +
                    (notice.Length == 0 ? "" : "\n" + notice);
            }
            if (_hostControlsPageScope?.Matches(scope) != true) { _hostControlsPage = 0; _hostControlsOpen = false; }
            _hostControlsPageScope = scope;
            var actions = new List<Entry>(5);
            if (_hostControlsOpen)
            {
                _heading = "World controls";
                actions.Add(new Entry("Invite via Steam", () =>
                {
                    if (_place != Place.World || _crew.Open) return;
                    _window.OpenPreviewRelayInvites(scope);
                    Refresh();
                }, _window.ViewCanOpenPreviewRelayInvites));
                actions.Add(Control(status.Locked ? "Unlock session" : "Lock session", HostPreviewCommand.Lock));
                actions.Add(Control(status.Paused ? "Resume world" : "Pause world", HostPreviewCommand.Pause));
                actions.Add(Control(status.PassOutRecoverToPort ? "Pass out: At port" : "Pass out: On boat", HostPreviewCommand.PassOutMode));
                actions.Add(Control(status.ShopsOpenAtNight ? "Night shops: Open" : "Night shops: Closed", HostPreviewCommand.NightShops));
                if (_window.PreviewInternetOffered)
                {
                    if (_window.PreviewInternetState == InternetAccess.Opening)
                    {
                        actions.Add(new Entry(_window.PreviewInternetButton, () => { }, false));
                        actions.Add(Control("Close to internet", HostPreviewCommand.CloseInternet));
                    }
                    else actions.Add(Control(_window.PreviewInternetButton, _window.PreviewInternetCommand));
                    if (_window.PreviewInternetState == InternetAccess.Open)
                        actions.Add(Control("Copy address", HostPreviewCommand.CopyInternet));
                }
                actions.Add(Control("Save checkpoint", HostPreviewCommand.Save));
            }
            else
            {
                AddPlayerSupportEntries(actions);
                AddAdminToolsEntry(actions);
                AddCrewEntries(actions);
                AddHeraldScrollEntry(actions);
                actions.Add(new Entry("World controls...", () => { _hostControlsOpen = true; PlayUiSound(UISounds.buttonClick); Refresh(); }));
                actions.Add(SettingsEntry());
                actions.Add(HelpEntry());
            }
            _footerTeleport = TeleportEntry();
            PaginateEntries(actions, rows, ref _hostControlsPage, delta => { _hostControlsPage += delta; Refresh(); });
            _footerExit = Control("Save and stop...", HostPreviewCommand.ConfirmStop);
            primary = _hostControlsOpen ? new Entry("Done", Back) : new Entry("Resume", ResumeSession);
            return _hostControlsOpen && !string.IsNullOrEmpty(_window.PreviewInternetDetails)
                ? _window.PreviewInternetDetails : PlayerSupportCaption(_window.PreviewHostText);
        }
    }
}
#endif
