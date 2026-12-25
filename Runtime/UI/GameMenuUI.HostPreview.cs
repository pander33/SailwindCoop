#if EMBEDDED_HOST
using System;
using System.Collections.Generic;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        private bool _editingHostPort;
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
            return CoopMenuUI.HostThisGamePrompt;
        }

        private void EditHostField(HostPreviewSetup setup, bool port)
        {
            _editingHost = setup;
            _editingHostPort = port;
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
            if (setup == null || !ReferenceEquals(setup, _window.PreviewSetup))
            {
                EndHostField();
                return;
            }
            string text = _editingHostPort ? setup.Port : setup.Passcode;
            int maxLen = _editingHostPort ? 5 : 64;
            Func<char, bool> filter = _editingHostPort ? (Func<char, bool>)(c => c >= '0' && c <= '9') : null;
            bool changed = GameMenuVisuals.ReadTextEdit(ref text, maxLen, allowPaste: true, allowChar: filter,
                out bool submitted, out bool cancelled);
            if (cancelled || submitted)
            {
                if (submitted)
                {
                    if (_editingHostPort) setup.Port = text;
                    else setup.Passcode = text;
                }
                EndHostField();
                return;
            }
            if (!changed) return;
            if (_editingHostPort) setup.Port = text;
            else setup.Passcode = text;
            _refreshAt = 0f;
        }

        private string HostSetup(List<Entry> rows, out Entry primary)
        {
            var setup = _window.PreviewSetup;
            if (setup.Import != null)
            {
                _heading = "From Solo";
                _breadcrumb = "Co-op › Host › From Solo";
                var import = setup.Import;
                var shown = import.Current;
                if (shown.Next == HostPreviewSoloImport.Step.Inspect)
                {
                    rows.Add(new Entry("Solo save: " + CoopSettingsLogic.FormatSaveSlot(import.Slot),
                        () => { import.NextSlot(shown); Refresh(); }, !import.Busy)
                        .WithHint("Cycle solo save slot to copy into a co-op world"));
                    rows.Add(new Entry("Resume from clipboard", () =>
                    { import.PasteRecovery(shown, () => GUIUtility.systemCopyBuffer); Refresh(); }, !import.Busy)
                        .WithHint("Resume an interrupted import using a copied recovery code"));
                }
                else if (shown.Import != null && shown.Next != HostPreviewSoloImport.Step.Done)
                    rows.Add(new Entry("Copy recovery code", () =>
                    { import.CopyRecovery(shown, value => GUIUtility.systemCopyBuffer = value); Refresh(); }, !import.Busy)
                        .WithHint("Copy recovery code to clipboard in case you cancel"));
                rows.Add(new Entry("Back to Host", () => { _window.CloseSoloImport(setup); Refresh(); }));
                primary = new Entry(shown.Action, () => { _window.ConfirmSoloImport(setup, shown); Refresh(); }, !import.Busy);
                return import.Busy ? "Checking the selected copy..." : shown.Text +
                    (import.RecoveryNotice == null ? "" : "\n" + import.RecoveryNotice);
            }
            string code = setup.Passcode.Length > 0 ? new string('*', Math.Min(16, setup.Passcode.Length)) : "None";
            void Change(Action change)
            {
                if (!ReferenceEquals(setup, _window.PreviewSetup)) return;
                change();
                Refresh();
            }
            bool editingPort = _editingHost != null && _editingHostPort;
            bool editingPass = _editingHost != null && !_editingHostPort;
            string caret = (int)(Time.unscaledTime * 2f) % 2 == 0 ? "_" : " ";

            if (setup.Lan && ReferenceEquals(_lanOptions, setup))
            {
                _heading = "LAN Settings";
                _breadcrumb = "Co-op › Host › LAN";
                Entry portRow = editingPort
                    ? new Entry("UDP port: " + setup.Port + caret, () => { EndHostField(); Refresh(); }).Active()
                        .WithHint("Type UDP port (0 = automatic), Paste, or press Enter")
                    : new Entry("UDP port: " + setup.Port, () => Change(() => EditHostField(setup, true)))
                        .WithHint("UDP port to listen on (0 = choose automatically)");
                rows.Add(portRow);
                rows.Add(new Entry("Up to " + setup.Limit + " players", () => Change(setup.NextLimit))
                    .WithCycle(d => Change(() => { if (d < 0) setup.PrevLimit(); else setup.NextLimit(); }))
                    .WithHint("Maximum concurrent players (use < > or scroll wheel)"));
                rows.Add(new Entry("Show on LAN: " + (setup.Advertise ? "On" : "Off"),
                    () => Change(() => setup.Advertise = !setup.Advertise))
                    .WithHint("Broadcast this world on the local network server list"));
                if (editingPort)
                {
                    SetTypingTools(
                        () => { string p = setup.Port; if (GameMenuVisuals.PasteInto(ref p, 5, c => c >= '0' && c <= '9')) { setup.Port = p; Refresh(); } },
                        () => { setup.Port = ""; Refresh(); });
                    primary = new Entry("Done", () => { EndHostField(); Refresh(); });
                    return "UDP port (0 = automatic). Press Enter to finish.";
                }
                primary = new Entry("Done", () => Change(() => _lanOptions = null));
                return setup.Access + " · Includes the owner. The world's player limit still applies.";
            }

            _heading = "Host World";
            _breadcrumb = "Co-op › Host";
            _hostSetupLayout = true;
            Entry[] built = BuildHostSetupRows(setup, code, Change,
                () => _window.OpenSoloImport(setup), () => EditHostField(setup, false), () => _lanOptions = setup);
            if (editingPass && built.Length > 3)
            {
                built[3] = new Entry("Passcode: " + code + caret, () => { EndHostField(); Refresh(); }).Active()
                    .WithHint("Type passcode, Paste (Ctrl+V), Clear (Ctrl+A), or press Enter");
                SetTypingTools(
                    () => { string p = setup.Passcode; if (GameMenuVisuals.PasteInto(ref p, 64)) { setup.Passcode = p; Refresh(); } },
                    () => { setup.Passcode = ""; Refresh(); });
            }
            rows.AddRange(built);
            bool valid = setup.TryOptions(out _);
            primary = editingPass
                ? new Entry("Done", () => { EndHostField(); Refresh(); })
                : new Entry(setup.StartLabel, () => { _window.StartHostPreview(setup); Refresh(); }, valid)
                    .WithHint(valid ? "Start hosting this world now" : "Fix invalid world or port settings first");
            return editingPass
                ? "Use the world's existing code if set. A new code applies to this session only."
                : setup.ParchmentDetails(valid);
        }

        // Fixed row order and an explicitly disabled LAN slot avoid shifting the other controls.
        private static Entry[] BuildHostSetupRows(HostPreviewSetup setup, string code, Action<Action> change,
            Action openImport, Action editPasscode, Action openLanSettings)
        {
            Entry worldRow = new Entry("World: " + Clip(setup.Choice, RowWidth - 7), () => change(setup.NextWorld))
                .WithHint("World " + (setup.WorldIndex + 1) + "/" + setup.WorldCount + " — click, < >, or scroll wheel to switch");
            if (setup.WorldCount > 1)
                worldRow = worldRow.WithCycle(d => change(() => { if (d < 0) setup.PrevWorld(); else setup.NextWorld(); }));

            Entry accessRow = new Entry("Access: " + setup.Access, () => change(setup.NextAccess))
                .WithCycle(d => change(() => { if (d < 0) setup.PrevAccess(); else setup.NextAccess(); }))
                .WithHint("Who can join this world — click, < >, or scroll wheel");

            return new[]
            {
                worldRow,
                new Entry("From Solo...", () => change(openImport))
                    .WithHint("Copy one of your solo save slots into a new co-op world"),
                accessRow,
                new Entry("Passcode: " + code, () => change(editPasscode))
                    .WithHint("Optional session passcode (click to edit inline or paste)"),
                new Entry("LAN settings...", setup.Lan ? (Action)(() => change(openLanSettings)) : null, setup.Lan)
                    .WithHint(setup.Lan ? "Configure UDP port, player limit and LAN discovery" : "Switch Access to LAN / VPN or LAN + Steam to edit")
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
                _heading = "Confirm Stop";
                _breadcrumb = "Co-op › Confirm";
                rows.Add(Control("Yes, save and stop", HostPreviewCommand.Stop).Danger()
                    .WithHint("Save world state and disconnect all players"));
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
                _heading = "Your world";
                _breadcrumb = "Co-op › Your world";
                actions.Add(new Entry("Invite via Steam", () =>
                {
                    if (_place != Place.World || _crew.Open) return;
                    _window.OpenPreviewRelayInvites(scope);
                    Refresh();
                }, _window.ViewCanOpenPreviewRelayInvites)
                    .WithHint(_window.ViewCanOpenPreviewRelayInvites
                        ? "Send a Steam invitation directly to a friend"
                        : "Requires Steam access and an unlocked running session"));
                actions.Add(Control(status.Locked ? "Unlock session" : "Lock session", HostPreviewCommand.Lock)
                    .WithHint(status.Locked ? "Allow new players to join again" : "Prevent new players from joining"));
                actions.Add(Control(status.Paused ? "Resume world" : "Pause world", HostPreviewCommand.Pause)
                    .WithHint(status.Paused ? "Resume world simulation for everyone" : "Pause world simulation for all players"));
                if (_window.PreviewInternetOffered)
                {
                    if (_window.PreviewInternetState == InternetAccess.Opening)
                    {
                        actions.Add(new Entry(_window.PreviewInternetButton, () => { }, false));
                        actions.Add(Control("Close to internet", HostPreviewCommand.CloseInternet));
                    }
                    else actions.Add(Control(_window.PreviewInternetButton, _window.PreviewInternetCommand)
                        .WithHint("Open or close UPnP/NAT-PMP internet port forwarding"));
                    if (_window.PreviewInternetState == InternetAccess.Open)
                        actions.Add(Control("Copy address", HostPreviewCommand.CopyInternet)
                            .WithHint("Copy your public internet endpoint to clipboard"));
                }
                actions.Add(Control("Save checkpoint", HostPreviewCommand.Save)
                    .WithHint("Write a world checkpoint to disk right now"));
            }
            else
            {
                AddCrewEntries(actions);
                actions.Add(new Entry("Invite, lock, save...", () => { _hostControlsOpen = true; PlayUiSound(UISounds.buttonClick); Refresh(); })
                    .WithHint("Steam invites, lock/pause world, internet access & save"));
                actions.Add(SettingsEntry());
                actions.Add(HelpEntry());
            }
            _footerTeleport = TeleportEntry();
            PaginateEntries(actions, rows, ref _hostControlsPage, delta => { _hostControlsPage += delta; Refresh(); });
            primary = Control("Save and stop...", HostPreviewCommand.ConfirmStop).Danger()
                .WithHint("Save this hosted world and end the multiplayer session");
            return _hostControlsOpen && !string.IsNullOrEmpty(_window.PreviewInternetDetails)
                ? _window.PreviewInternetDetails : _window.PreviewHostText;
        }
    }
}
#endif
