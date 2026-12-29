#if EMBEDDED_HOST
using System;
using System.Globalization;
using SailwindCoop.WorldServer;
using UnityEngine;
using Audience = SailwindCoop.Runtime.EmbeddedHostController.StandardOwnerAudience;

namespace SailwindCoop.Runtime
{
    // One listing per explicit open. Neither repaint nor switching between choices reads disk.
    internal sealed class HostPreviewSetup
    {
        private readonly EmbeddedOwnedWorldSummary[] _worlds;
        private readonly LocalInstanceSlot.Lease _lease;
        private readonly int _revision;
        private int _index;
        internal LocalInstanceSlot.Lease Lease => _lease;
        internal HostPreviewSoloImport Import;
        internal Audience Audience { get; private set; } = Audience.DirectAndSteamFriends;
        internal bool Lan => Audience == Audience.LanGuests || Audience == Audience.DirectAndSteamFriends;
        internal bool Steam => Audience == Audience.SteamRelayOnly || Audience == Audience.DirectAndSteamFriends;
        internal bool Advertise = true;
        internal string Port;
        internal string Passcode = "";
        internal string Limit = "4";
        internal int Maximum => World?.MaxClients < 2 ? 1 : 250; // the choice is for this session; the world keeps its own default
        internal string LimitRange => Maximum < 2 ? "Owner only" : "2-" + Maximum;
        internal string ValidationError => World?.CanContinue == false ? Details :
            Maximum < 2 && Audience != Audience.OwnerOnly ? "This world allows the owner only." :
            Lan && !TryLimit(out _) ? "Enter a player limit of " + LimitRange + ", including you." :
            "Enter a UDP port from 0 to 65535.";
        internal EmbeddedOwnedWorldSummary World => _index == 0 ? null : _worlds[_index - 1];
        internal string Access => Lan && Steam ? "LAN + Steam friends" : Lan ? "LAN / VPN" : Steam ? "Steam friends" : Audience == Audience.LocalGuests ? "This PC" : "Owner only";
        internal string Choice => WorldLabel(_index);
        internal string StartLabel => World == null ? "Host new world" : "Continue";
        internal string Details => World?.CanContinue == false ? World.RefusalReason :
            Lan && Steam ? "Join by IP or by Steam invitation. World access rules still apply." :
            Lan ? "Listens on all interfaces. World access rules still apply." :
            Steam ? "Friends join by your Steam invitation. Steam must be running." :
            Audience == Audience.LocalGuests ? "Only clients on this PC can join." : "No guest connections.";

        // The world name already has its own button. Do not spend a caption line repeating it.
        internal string ParchmentDetails(bool valid)
        {
            if (!valid) return ValidationError;
            string summary = Lan && Steam ? "IP or Steam invite. Access rules apply." :
                Lan ? "All interfaces. World access rules apply." :
                Steam ? "Steam invite only. Steam must be running." : Details;
            return Lan ? summary + "\nUDP " + Port + " · Up to " + Limit + " · LAN list " +
                (Advertise ? "on" : "off") : summary;
        }

        internal HostPreviewSetup(EmbeddedOwnedWorldSummary[] worlds, LocalInstanceSlot.Lease lease,
            int revision, int port)
        {
            _worlds = worlds;
            _lease = lease;
            _revision = revision;
            Port = port.ToString(CultureInfo.InvariantCulture);
        }

        internal bool IsCurrent(CoopBehaviour coop) =>
            _revision == coop.ClientProfileRevision && LocalInstanceSlot.IsActiveOwnerLease(_lease);

        internal bool ChoosingWorld;
        internal int WorldPage;
        internal int ChoiceCount => _worlds.Length + 1;
        internal int SelectedIndex => _index;
        internal string WorldRow(int index, int width)
        {
            if (index == 0) return "New world";
            var world = _worlds[index - 1];
            string suffix = " · Day " + world.GameDay + " · " + world.WorldId.Substring(0, 6);
            int space = Math.Max(4, width - suffix.Length);
            string name = world.WorldName ?? "";
            return (name.Length > space ? name.Substring(0, space - 3) + "..." : name) + suffix;
        }
        internal string WorldLabel(int index)
        {
            if (index == 0) return "New world";
            var world = _worlds[index - 1];
            return world.WorldName + " · Day " + world.GameDay + " · " + world.WorldId.Substring(0, 8);
        }

        internal void SelectWorld(int index)
        {
            ChoosingWorld = false;
            if (index == _index) return;
            _index = index;
            Passcode = "";
            if (Maximum >= 2 && !TryLimit(out _))
                Limit = Math.Min(4, Maximum).ToString(CultureInfo.InvariantCulture);
        }

        internal void NextWorld() => SelectWorld((_index + 1) % ChoiceCount);

        internal bool SelectImported(Guid id)
        {
            for (int i = 0; i < _worlds.Length; ++i)
                if (_worlds[i].WorldGuid == id && _worlds[i].CanContinue)
                { SelectWorld(i + 1); return true; }
            return false;
        }

        internal void NextAccess()
        {
            Audience = Audience == Audience.OwnerOnly ? Audience.LocalGuests :
                Audience == Audience.LocalGuests ? Audience.LanGuests :
                Audience == Audience.LanGuests ? Audience.SteamRelayOnly :
                Audience == Audience.SteamRelayOnly ? Audience.DirectAndSteamFriends : Audience.OwnerOnly;
            Advertise = false;
        }

        private bool TryLimit(out int value) =>
            int.TryParse(Limit, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
            value >= 2 && value <= Maximum;

        internal bool TryOptions(out EmbeddedHostController.EmbeddedLanBindConfig config)
        {
            config = default;
            if (World?.CanContinue == false || (Audience != Audience.OwnerOnly && Maximum < 2)) return false;
            if (!Lan) return true;
            if (!TryLimit(out int limit) || !int.TryParse(Port, NumberStyles.None, CultureInfo.InvariantCulture, out int port)) return false;
            config = new EmbeddedHostController.EmbeddedLanBindConfig(port, Advertise, limit);
            return config.IsValid;
        }
    }

    internal enum HostPreviewCommand { Lock, Pause, PassOutMode, Save, ConfirmStop, Cancel, Stop, OpenInternet, CloseInternet, CopyInternet }

    public sealed partial class CoopMenuUI
    {
        private HostPreviewSetup _previewSetup;
        private EmbeddedHostStatus _previewStatus;
        private bool _previewHosting;
        private MainMenuExitApproval _previewScope, _previewStop;
        private string _previewStopNotice = "";

        internal const string HostThisGameLabel = "Host this game";
        internal const string HostThisGamePrompt = "Your game will be saved and reloaded, then opened to LAN and Steam friends. Save and stop writes the progress back to this save; the old one is kept as a backup.";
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
        internal HostPreviewSetup PreviewSetup => _previewSetup;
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
        private const string StartingWorldMessage = "Connecting to your world...";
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
        internal bool CanOfferHostPreview => !IsolatedUnityQa.FixtureBuild && !GameState.playing &&
#if !THUNDERSTORE
            !Sync.ModSessionFilter.IsActive &&
#endif
            !GameState.currentlyLoading && !_coop.HasPendingWorldJoin && !_coop.LeavingWorld &&
            _coop.Dedicated?.State == DedicatedClientState.Idle && _coop.EmbeddedHost?.RetainsHostedWorld == false &&
            !_coop.EmbeddedHost.RecoveryRequired && LocalInstanceSlot.ReadActiveOwnerLease() != null;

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
            CloseHostThisGameConfirmation();
            bool accepted = _coop.TryHostThisGame(shown, out string error);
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
            if (!ViewHostThisGameVisible) CloseHostThisGameConfirmation();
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
            if (_previewSetup != null && (!CanOfferHostPreview || !_previewSetup.IsCurrent(_coop))) CloseHostSetup();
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
                    "Set Passcode in Host setup before restarting.";
            }
            if (!_previewHosting || _previewStop?.Matches(_previewScope) != true) _previewStop = null;
            SnapshotRelayInvitePreview();
        }

        internal void OpenHostSetup()
        {
            CloseHostSetup();
            CloseRelayJoin(_relayJoinWindow);
            if (!CanOfferHostPreview) return;
            _coop.CancelHostThisGameForTitleAction();
            var lease = LocalInstanceSlot.ReadActiveOwnerLease();
            int revision = _coop.ClientProfileRevision;
            if (!_coop.HostActions.TryListOwnedWorlds(out var worlds, out _status)) return;
            var setup = new HostPreviewSetup(worlds, lease, revision, Plugin.Cfg.Port.Value);
            if (setup.IsCurrent(_coop)) _previewSetup = setup;
        }

        internal bool CloseHostSetup()
        {
            bool open = _previewSetup != null || _previewStop != null;
            open |= CloseHostThisGameConfirmation();
            open |= ClosePreviewRelayInvites();
            if (_previewSetup != null)
            {
                _previewSetup.Passcode = "";
                CloseSoloImport(_previewSetup);
            }
            _previewSetup = null;
            _previewStop = null;
            _previewStopNotice = "";
            return open;
        }

        // A confirmed profile commit belongs in Unity Update, never in the 3D
        // presentation or the legacy F8 window's OnGUI/Layout snapshot.
        internal void TickSoloImport()
        {
            var setup = _previewSetup;
            if (setup?.Import == null) return;
            if (!CanOfferHostPreview || !setup.IsCurrent(_coop)) { CloseSoloImport(setup); return; }
            setup.Import.Poll();
        }

        internal void OpenSoloImport(HostPreviewSetup setup)
        {
            if (setup == null || !ReferenceEquals(_previewSetup, setup) || setup.Import != null ||
                !CanOfferHostPreview || !setup.IsCurrent(_coop)) return;
            _coop.EmbeddedHost.ClearSlotTargetBeforeOrdinaryStart();
            ClosePreviewRelayInvites();
            setup.Import = new HostPreviewSoloImport(setup.Lease, () => setup.IsCurrent(_coop), SaveSlots.currentSlot);
        }

        internal void ConfirmSoloImport(HostPreviewSetup setup, HostPreviewSoloImport.Page shown)
        {
            if (setup == null || !ReferenceEquals(_previewSetup, setup) || !CanOfferHostPreview ||
                !setup.IsCurrent(_coop) || setup.Import == null || !ReferenceEquals(setup.Import.Current, shown)) return;
            if (shown.Next != HostPreviewSoloImport.Step.Done) { setup.Import.Confirm(shown); return; }
            // Refresh the ordinary owner listing and select its exact new UUID.
            // Never call a startup or admission API as part of import.
            var id = shown.Import.WorldId;
            OpenHostSetup();
            if (_previewSetup?.SelectImported(id) != true)
                _status = "The imported world is not available in the current profile. Reopen Host to refresh.";
        }

        internal bool CloseSoloImport(HostPreviewSetup setup)
        {
            if (setup == null || !ReferenceEquals(setup, _previewSetup) || setup.Import == null) return false;
            setup.Import.Close();
            setup.Import = null;
            return true;
        }

        internal void StartHostPreview(HostPreviewSetup setup)
        {
            if (setup == null || !ReferenceEquals(_previewSetup, setup) || !CanOfferHostPreview ||
                setup.Import != null || !setup.IsCurrent(_coop) || !setup.TryOptions(out var config)) return;
            string passcode = setup.Passcode;
            CloseHostSetup();
            try
            {
                var gateway = _coop.HostActions;
                bool started = setup.World == null
                    ? gateway.TryStartNew(setup.Audience, config, passcode)
                    : gateway.TryStartContinue(setup.World, setup.Audience, config, passcode);
                _status = started ? StartingWorldMessage :
                    setup.Steam && !setup.Lan ? "Could not start this world. Check that Steam is running and signed in, then reopen Host." :
                    "Could not start this world. Check the profile, saved world and port, then reopen Host.";
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogError("[EmbeddedHost] Start: " + e);
                _status = "Could not start this world. See the game log.";
            }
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
                live.Paused != displayed.Paused || live.PassOutRecoverToPort != displayed.PassOutRecoverToPort)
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
            GUILayout.Label(HostThisGamePrompt + HostThisGameNote(shown), _text);
            if (GUILayout.Button(HostThisGameLabel, _primaryButton)) ConfirmHostThisGame(shown);
            if (GUILayout.Button("Cancel", _smallButton)) CloseHostThisGameConfirmation();
        }

        private void DrawHostSetup()
        {
            var setup = _previewSetup;
            GUILayout.Label("HOST WORLD", _caption);
            if (setup.Import != null)
            {
                var import = setup.Import;
                var shown = import.Current;
                GUILayout.Label("FROM SOLO", _caption);
                GUILayout.Label(import.Busy ? "Checking the selected copy..." : shown.Text, _text);
                if (import.RecoveryNotice != null) GUILayout.Label(import.RecoveryNotice, _muted);
                bool original = GUI.enabled;
                GUI.enabled = original && !import.Busy;
                if (shown.Next == HostPreviewSoloImport.Step.Inspect &&
                    GUILayout.Button("Solo save: " + CoopSettingsLogic.FormatSaveSlot(import.Slot), _smallButton))
                    import.NextSlot(shown);
                if (shown.Next == HostPreviewSoloImport.Step.Inspect &&
                    GUILayout.Button("Resume from clipboard", _smallButton))
                    import.PasteRecovery(shown, () => GUIUtility.systemCopyBuffer);
                else if (shown.Import != null && shown.Next != HostPreviewSoloImport.Step.Done &&
                    GUILayout.Button("Copy recovery code", _smallButton))
                    import.CopyRecovery(shown, code => GUIUtility.systemCopyBuffer = code);
                if (GUILayout.Button(shown.Action, _primaryButton)) ConfirmSoloImport(setup, shown);
                GUI.enabled = original;
                if (GUILayout.Button("Back to Host", _smallButton)) CloseSoloImport(setup);
                return;
            }
            if (GUILayout.Button("World: " + setup.Choice, _smallButton)) setup.NextWorld();
            if (GUILayout.Button("From Solo...", _smallButton)) OpenSoloImport(setup);
            if (GUILayout.Button("Access: " + setup.Access, _smallButton)) setup.NextAccess();
            // Fixed space for access hints and the LAN controls. Keep the IMGUI tree identical
            // when Access is clicked, including on the MouseUp event before the next Layout.
            if (setup.World?.CanContinue == false) GUILayout.Label(setup.Details, _muted);
            else GUILayout.Label(setup.Details, _muted, GUILayout.Height(48f));
            bool controlsEnabled = GUI.enabled;
            GUI.enabled = controlsEnabled && setup.Lan;
            GUILayout.BeginHorizontal();
            GUILayout.Label("UDP port (0 = auto)", _muted);
            GUI.SetNextControlName("CoopMenuField_HostPort");
            string port = GUILayout.TextField(setup.Port, 5, _textField, GUILayout.Width(76f));
            GUILayout.Label("Players (" + setup.LimitRange + ")", _muted);
            GUI.SetNextControlName("CoopMenuField_HostLimit");
            string limit = GUILayout.TextField(setup.Limit, 3, _textField, GUILayout.Width(54f));
            GUILayout.EndHorizontal();
            bool advertise = GUILayout.Toggle(setup.Advertise, "Show in LAN search");
            GUI.enabled = controlsEnabled;
            if (setup.Lan) { setup.Port = port; setup.Limit = limit; setup.Advertise = advertise; }
            GUILayout.BeginHorizontal();
            GUILayout.Label("Passcode", _muted, GUILayout.Width(CaptionWidth));
            GUI.SetNextControlName("CoopMenuField_HostPasscode");
            setup.Passcode = GUILayout.PasswordField(setup.Passcode, '*', 64, _textField);
            GUILayout.EndHorizontal();
            GUILayout.Label("Use the existing world passcode if set. A new code applies to this session only.", _muted);
            bool valid = setup.TryOptions(out _);
            GUILayout.Label(!valid && setup.World?.CanContinue != false ? setup.ValidationError : " ",
                _muted, GUILayout.Height(24f));
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Back", _smallButton)) CloseHostSetup();
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && valid;
            if (GUILayout.Button(setup.StartLabel, _primaryButton)) StartHostPreview(setup);
            GUI.enabled = enabled;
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
