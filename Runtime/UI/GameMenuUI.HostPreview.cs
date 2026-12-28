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
        private HostPreviewSetup _editingHost;
        private HostPreviewSetup _lanOptions;
        private MainMenuExitApproval _hostControlsPageScope;
        private bool _hostControlsOpen;
        private string _mainMenuHostedSlotNotice = "";

        private string HostThisGameConfirmation(List<Entry> rows, out Entry primary)
        {
            var shown = _window.ViewHostThisGameConfirmation;
            _heading = CoopMenuUI.HostThisGameLabel;
            _legacyPromptLayout = true;
            rows.Add(new Entry("Cancel", () => { _window.CloseHostThisGameConfirmation(); Refresh(); }));
            primary = new Entry(CoopMenuUI.HostThisGameLabel, () =>
            {
                // The automated departure must first observe the ready native title.
                // Reopening this page early disables that native screen.
                _window.ConfirmHostThisGame(shown);
                Refresh();
            });
            return CoopMenuUI.HostThisGamePrompt + CoopMenuUI.HostThisGameNote(shown);
        }

        private void EditHostField(HostPreviewSetup setup, HostField field)
        {
            _editingHost = setup;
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
            var setup = _editingHost;
            if (setup == null || !ReferenceEquals(setup, _window.PreviewSetup) || Input.GetKeyDown(KeyCode.Escape))
            {
                EndHostField();
                return;
            }
            string text = _hostField == HostField.Port ? setup.Port : _hostField == HostField.Limit ? setup.Limit : setup.Passcode;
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
            if (_hostField == HostField.Port) setup.Port = text;
            else if (_hostField == HostField.Limit) setup.Limit = text;
            else setup.Passcode = text;
            _refreshAt = 0f;
        }

        private string HostSetup(List<Entry> rows, out Entry primary)
        {
            var setup = _window.PreviewSetup;
            if (setup.ChoosingWorld)
            {
                _heading = "Choose world";
                _rowsFromTop = true;
                var choices = new List<Entry>(setup.ChoiceCount);
                for (int i = 0; i < setup.ChoiceCount; i++)
                {
                    int index = i;
                    choices.Add(new Entry(setup.WorldRow(index, RowWidth), () => Change(() => setup.SelectWorld(index))));
                }
                PaginateEntries(choices, rows, ref setup.WorldPage, delta => { setup.WorldPage += delta; Refresh(); });
                primary = new Entry("Cancel", Back);
                return "Selected: " + setup.WorldRow(setup.SelectedIndex, BodyWidth - 10);
            }
            _heading = "Host a world";
            if (setup.Import != null)
            {
                var import = setup.Import;
                var shown = import.Current;
                if (shown.Next == HostPreviewSoloImport.Step.Inspect)
                {
                    rows.Add(new Entry("Solo save: " + CoopSettingsLogic.FormatSaveSlot(import.Slot),
                        () => { import.NextSlot(shown); Refresh(); }, !import.Busy));
                    rows.Add(new Entry("Resume from clipboard", () =>
                    { import.PasteRecovery(shown, () => GUIUtility.systemCopyBuffer); Refresh(); }, !import.Busy));
                }
                else if (shown.Import != null && shown.Next != HostPreviewSoloImport.Step.Done)
                    rows.Add(new Entry("Copy recovery code", () =>
                    { import.CopyRecovery(shown, value => GUIUtility.systemCopyBuffer = value); Refresh(); }, !import.Busy));
                rows.Add(new Entry("Back to Host", () => { _window.CloseSoloImport(setup); Refresh(); }));
                primary = new Entry(shown.Action, () => { _window.ConfirmSoloImport(setup, shown); Refresh(); }, !import.Busy);
                return import.Busy ? "Checking the selected copy..." : shown.Text +
                    (import.RecoveryNotice == null ? "" : "\n" + import.RecoveryNotice);
            }
            string code = setup.Passcode.Length > 0 ? new string('*', Math.Min(16, setup.Passcode.Length)) : "None";
            if (_editingHost != null)
            {
                primary = new Entry("Done", () => { EndHostField(); Refresh(); });
                if (_hostField == HostField.Limit)
                {
                    rows.Add(new Entry("Players: " + setup.Limit + "_", EndHostField));
                    return "Players including you (" + setup.LimitRange + "). Press Enter to finish.";
                }
                rows.Add(new Entry(_hostField == HostField.Port ? "Port: " + setup.Port + "_" : "Passcode: " + code + "_", EndHostField));
                return _hostField == HostField.Port ? "UDP port (0 = automatic). Press Enter to finish." :
                    "Use the world's existing code if set. A new code applies to this session only.";
            }
            void Change(Action change)
            {
                if (!ReferenceEquals(setup, _window.PreviewSetup)) return;
                change();
                Refresh();
            }
            if (setup.Lan && ReferenceEquals(_lanOptions, setup))
            {
                rows.Add(new Entry("UDP port: " + setup.Port, () => Change(() => EditHostField(setup, HostField.Port))));
                rows.Add(new Entry("Up to " + setup.Limit + " players", () => Change(() => EditHostField(setup, HostField.Limit)), setup.Maximum >= 2));
                rows.Add(new Entry("Show on LAN: " + (setup.Advertise ? "On" : "Off"),
                    () => Change(() => setup.Advertise = !setup.Advertise)));
                primary = new Entry("Done", () => Change(() => _lanOptions = null));
                return setup.TryOptions(out _) ? setup.Access + " · Players including you (" + setup.LimitRange + ")." : setup.ValidationError;
            }
            _hostSetupLayout = true;
            rows.AddRange(BuildHostSetupRows(setup, code, Change,
                () => _window.OpenSoloImport(setup), () => EditHostField(setup, HostField.Passcode), () => _lanOptions = setup));
            bool valid = setup.TryOptions(out _);
            primary = new Entry(setup.StartLabel, () => { _window.StartHostPreview(setup); Refresh(); }, valid);
            return setup.ParchmentDetails(valid);
        }

        // Fixed row order and an explicitly disabled LAN slot avoid shifting the other controls.
        private static Entry[] BuildHostSetupRows(HostPreviewSetup setup, string code, Action<Action> change,
            Action openImport, Action editPasscode, Action openLanSettings)
        {
            return new[]
            {
                new Entry("World: " + setup.WorldRow(setup.SelectedIndex, RowWidth - 7), () => change(() => setup.ChoosingWorld = true)),
                new Entry("From Solo...", () => change(openImport)),
                new Entry("Access: " + setup.Access, () => change(setup.NextAccess)),
                new Entry("Passcode: " + code, () => change(editPasscode)),
                new Entry("LAN settings...", setup.Lan ? (Action)(() => change(openLanSettings)) : null, setup.Lan)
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
