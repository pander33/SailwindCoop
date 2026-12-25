using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using SailwindCoop.Avatar;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    // Native Sailwind 2-panel side wing (styled after StartMenu.settingsUI's multi-scroll triptych):
    // provides 1-click quick navigation tabs, live sailor/crew summary, and hovered server/host details.
    internal sealed partial class GameMenuUI
    {
        private const int SideTabCount = 5;
        private const float SideScaleFactor = 0.80f;
        private const float SideOffsetX = -1.42f;
        private const float SideOffsetY = -0.02f;
        private const float SideOffsetZ = -0.14f;
        private const float MainShiftWhenSideOpen = 0.46f;
        private const float SideFirstTabY = 0.56f;
        private const float SideTabStep = 0.225f;

        private static readonly FieldInfo SideToggleOnMat = AccessTools.Field(typeof(GPButtonControlToggle), "onMaterial");
        private static readonly FieldInfo SideToggleOffMat = AccessTools.Field(typeof(GPButtonControlToggle), "offMaterial");

        private readonly struct SideTabSpec
        {
            internal readonly Entry Entry;
            internal readonly bool Active;
            internal SideTabSpec(Entry entry, bool active) { Entry = entry; Active = active; }
        }

        private sealed class SideTabView
        {
            internal Row Row;
            internal Renderer FaceRenderer;
            internal bool Active;
        }

        private GameObject _sidePanel;
        private TextMesh _sideTitle;
        private TextMesh _sideHeader;
        private TextMesh _sideFooter;
        private readonly SideTabView[] _sideTabs = new SideTabView[SideTabCount];
        private Material _sideTabOnMat;
        private Material _sideTabOffMat;
        private Vector3 _sideRestPos;
        private bool _sideVisible;
        private bool _lastSideModeWasSession;
        private string _sideDefaultFooter = "";

        private void BuildSidePanel(StartMenu menu, GameObject recovery, GameObject rowSource)
        {
            _sideTabOnMat = null;
            _sideTabOffMat = null;
            if (_settingsUI != null)
            {
                GPButtonControlToggle toggle = _settingsUI.GetComponentInChildren<GPButtonControlToggle>(true);
                if (toggle != null)
                {
                    _sideTabOnMat = SideToggleOnMat?.GetValue(toggle) as Material;
                    _sideTabOffMat = SideToggleOffMat?.GetValue(toggle) as Material;
                }
            }

            _sidePanel = UnityEngine.Object.Instantiate(recovery, _kit.transform);
            _sidePanel.name = "coop side UI";
            Transform panel = _sidePanel.transform;

            Transform recover = panel.Find("button recover");
            if (recover != null) recover.gameObject.SetActive(false);
            Transform back = panel.Find("button back");
            if (back != null) back.gameObject.SetActive(false);

            _sideTitle = panel.Find("bg (1)")?.GetComponentInChildren<TextMesh>(true);
            if (_sideTitle != null)
                _sideTitle.text = "Overview";

            _sideHeader = panel.Find("text")?.GetComponent<TextMesh>();
            if (_sideHeader != null)
            {
                StyleParchmentText(_sideHeader, _sideTitle);
                _sideHeader.anchor = TextAnchor.UpperCenter;
                _sideHeader.alignment = TextAlignment.Center;
                _sideHeader.transform.localPosition = new Vector3(0f, 1.28f, LabelZ);
                _sideHeader.transform.localScale = Vector3.one * 0.0108f;
                _sideHeader.text = "";

                int uiLayer = _sideHeader.gameObject.layer;
                Quaternion headerRot = _sideHeader.transform.localRotation;
                GameMenuVisuals.CreateDivider(panel, "side divider top", 0.72f, 1.56f, LabelZ, _dividerMat, uiLayer, localRotation: headerRot);
                GameMenuVisuals.CreateDivider(panel, "side divider bottom", -0.49f, 1.56f, LabelZ, _dividerMat, uiLayer, localRotation: headerRot);

                GameObject footerObj = UnityEngine.Object.Instantiate(_sideHeader.gameObject, panel);
                footerObj.name = "side footer text";
                footerObj.SetActive(true);
                footerObj.transform.localPosition = new Vector3(0f, -0.54f, LabelZ);
                footerObj.transform.localScale = Vector3.one * 0.0098f;
                _sideFooter = footerObj.GetComponent<TextMesh>();
                if (_sideFooter != null)
                {
                    _sideFooter.anchor = TextAnchor.UpperCenter;
                    _sideFooter.alignment = TextAlignment.Center;
                    _sideFooter.color = GameMenuVisuals.MutedInkColor;
                    _sideFooter.text = "";
                }
            }

            for (int i = 0; i < SideTabCount; i++)
            {
                int index = i;
                Row row = Copy(rowSource, panel, () => PressSideTab(index));
                row.Root.name = "side tab " + i;
                row.Root.transform.localScale = Vector3.one;
                Arrange(row.Root.transform, SideFirstTabY - SideTabStep * i, 0.195f, 0.0118f);
                SetWidth(row.Root.transform, 1.56f);
                row.Root.SetActive(false);
                _sideTabs[i] = new SideTabView
                {
                    Row = row,
                    FaceRenderer = row.Button != null ? row.Button.GetComponent<Renderer>() : null,
                };
            }

            RegisterScrollBackground(_sidePanel);
            panel.SetParent(menu.transform, false);
            float sx = _page != null ? Mathf.Max(0.01f, _page.transform.localScale.x) : 1f;
            panel.localScale = (_page != null ? _page.transform.localScale : Vector3.one) * SideScaleFactor;
            panel.localRotation = (_page != null ? _page.transform.localRotation : Quaternion.identity) * Quaternion.Euler(0f, -10f, 0f);
            _sideRestPos = _pageRestPos + new Vector3(SideOffsetX * sx, SideOffsetY * sx, SideOffsetZ * sx);
            panel.localPosition = _sideRestPos;
            _sidePanel.SetActive(false);
            _sideVisible = false;
        }

        private void DestroySidePanel()
        {
            if (_sidePanel != null)
            {
                _animator.Remove(_sidePanel.transform);
                UnityEngine.Object.Destroy(_sidePanel);
            }
            _sidePanel = null;
            _sideTitle = null;
            _sideHeader = null;
            _sideFooter = null;
            _sideTabOnMat = null;
            _sideTabOffMat = null;
            _sideVisible = false;
            for (int i = 0; i < SideTabCount; i++) _sideTabs[i] = null;
        }

        private Vector3 TargetMainPageLocalPos()
        {
            if (!_sideVisible || _page == null) return _pageRestPos;
            float sx = Mathf.Max(0.01f, _page.transform.localScale.x);
            return _pageRestPos + new Vector3(MainShiftWhenSideOpen * sx, 0f, 0f);
        }

        private void AnimateSidePanelOpen()
        {
            if (!_sideVisible || _sidePanel == null || !_sidePanel.activeSelf) return;
            float sx = _page != null ? Mathf.Max(0.01f, _page.transform.localScale.x) : 1f;
            _animator.Start(_sidePanel.transform, _sideRestPos + new Vector3(-0.28f * sx, 0f, 0f), _sideRestPos, 0.22f);
        }

        private void HideSidePanel(bool immediate)
        {
            _sideVisible = false;
            if (_sidePanel != null)
            {
                _animator.Remove(_sidePanel.transform);
                _sidePanel.transform.localPosition = _sideRestPos;
                if (_sidePanel.activeSelf) _sidePanel.SetActive(false);
            }
            if (immediate && _page != null)
                _animator.Snap(_page.transform, _pageRestPos);
        }

        private void PressSideTab(int index)
        {
            if (index < 0 || index >= SideTabCount) return;
            SideTabView tab = _sideTabs[index];
            if (tab?.Row?.Action == null) return;
            PlayUiSound(UISounds.buttonClick);
            tab.Row.Action();
            _refreshAt = 0f;
        }

        private bool ShouldShowSidePanel(CoopMenuUI.Mode mode)
        {
            if (_sidePanel == null || _place == Place.Closed) return false;
            if (mode == CoopMenuUI.Mode.Connecting) return false;
            if (_window.ViewConfirmWorldJoin || _window.ViewHostedSlotChoice ||
                (_window.ViewModsPrompt && _window.ViewMods.Deciding) ||
                _confirmEndSession || _coop.NeedsServerKeyPrompt ||
                _window.ViewNeedsPasscode || _coop.NeedsPasscodePrompt ||
                _window.ViewJoinFailure.Length > 0 || _coop.Reconnect.Active)
                return false;
#if !THUNDERSTORE
            if (_window.ViewRestartPending) return false;
#endif
#if EMBEDDED_HOST
            if (_window.ViewHostThisGameConfirmation != null || _window.ViewHostThisGameBusy ||
                _window.RecoveryScope != null || _window.PreviewStopping)
                return false;
#endif
            return true;
        }

        private void UpdateSidePanel(CoopMenuUI.Mode mode, string mainBody)
        {
            bool want = ShouldShowSidePanel(mode);
            if (!want)
            {
                if (_sideVisible)
                {
                    HideSidePanel(immediate: false);
                    if (_page != null && _page.activeSelf)
                        _animator.Start(_page.transform, _page.transform.localPosition, _pageRestPos, 0.18f);
                }
                return;
            }

            bool wasVisible = _sideVisible;
            _sideVisible = true;
            if (!_sidePanel.activeSelf) _sidePanel.SetActive(true);
            if (!wasVisible)
            {
                Vector3 mainTarget = TargetMainPageLocalPos();
                if (_page != null && _page.activeSelf)
                    _animator.Start(_page.transform, _page.transform.localPosition, mainTarget, 0.18f);
                AnimateSidePanelOpen();
            }

            bool inSession = mode == CoopMenuUI.Mode.Joined || mode == CoopMenuUI.Mode.Hosting;
            _lastSideModeWasSession = inSession;
            if (inSession) PopulateSessionSidePanel(mode);
            else PopulateOfflineSidePanel();
            UpdateSidePanelHoverDetails();
        }

        private void PopulateOfflineSidePanel()
        {
            if (_sideTitle != null) _sideTitle.text = "Overview";

            string sailor = Clip(_coop.LocalPlayerName ?? "Player", 18);
            string avatar = Clip(AvatarCatalog.DisplayNameFor(AvatarCatalog.CurrentSelection), 18);
            string steam = _window.SteamReady ? "Connected" : "Offline";
            if (_sideHeader != null)
            {
                _sideHeader.text = Wrap(
                    "Sailor: " + sailor + "\nAvatar: " + avatar + "\nSteam: " + steam,
                    30, 4);
            }

            int serverCount = _lastAvailableServerCount;
            bool inHost = false;
            bool inRelay = false;
#if EMBEDDED_HOST
            inHost = _window.PreviewSetup != null;
            inRelay = _relayJoinWindow != null;
#endif
            bool inHome = !_serversSubPageOpen && !_typing && !inHost && !inRelay;

            var tabs = new List<SideTabSpec>(SideTabCount);
            tabs.Add(new SideTabSpec(new Entry("Home", JumpToOfflineHome).WithHint("Main co-op hub"), inHome));
            tabs.Add(new SideTabSpec(new Entry("Servers (" + serverCount + ")", JumpToServers).WithHint("Browse live LAN, Steam friend & saved servers"), _serversSubPageOpen));
#if EMBEDDED_HOST
            if (_place == Place.Title)
            {
                bool canHost = PatchHealth.Blocker == null && !_coop.LeavingWorld && _window.CanOfferHostPreview;
                tabs.Add(new SideTabSpec(new Entry("Host a world", JumpToHostSetup, canHost)
                    .WithHint(canHost ? "Configure and start your own co-op world" : "Cannot host right now"), inHost));
            }
#endif
            bool canDirect = PatchHealth.Blocker == null && !_coop.LeavingWorld;
            tabs.Add(new SideTabSpec(new Entry("Direct Join", JumpToDirectJoin, canDirect)
                .WithHint("Enter an IP/domain or paste a Steam server invite"), _typing));
            tabs.Add(new SideTabSpec(new Entry("Settings", OpenSettings)
                .WithHint("Name, avatar, audio, voice & keybinds"), false));

            FillSideTabs(tabs);

#if EMBEDDED_HOST
            if (inHost && _window.PreviewSetup != null)
            {
                HostPreviewSetup s = _window.PreviewSetup;
                string passState = s.Passcode.Length > 0 ? "Set" : "None";
                _sideDefaultFooter = Wrap(
                    "World: " + Clip(s.Choice, 22) +
                    "\nAccess: " + s.Access +
                    (s.Lan ? "\nUDP " + s.Port + " · Max " + s.Limit : "") +
                    "\nPasscode: " + passState,
                    30, 4);
                return;
            }
#endif
            _sideDefaultFooter = Wrap(
                _serversSubPageOpen
                    ? "Hover any server row\nto view full address\nand player details."
                    : (serverCount > 0
                        ? serverCount + " live server(s) found.\nSwitch tabs anytime\nin one click."
                        : "Searching LAN & Steam...\nUse Direct Join for\nremote IP servers."),
                30, 4);
        }

        private void PopulateSessionSidePanel(CoopMenuUI.Mode mode)
        {
            if (_sideTitle != null) _sideTitle.text = "Session";

            CrewRosterStateMsg roster = _window.ViewCrewRoster;
            int onlineCount = roster?.OnlinePlayers?.Length ?? 0;
            OnlinePlayerEntryDto me = roster != null ? CrewMenu.Online(roster, roster.LocalPlayerId) : null;
            string ping = me != null ? CrewMenu.Ping(me) : "";
            var sb = new StringBuilder();
            string label = mode == CoopMenuUI.Mode.Hosting ? "Hosting World" : Clip(HostName(), 20);
            sb.Append(label);
            if (onlineCount > 0)
            {
                sb.Append('\n').Append(onlineCount).Append(" online");
                if (ping.Length > 0) sb.Append(" · ").Append(ping);
            }
            if (roster != null)
            {
                int shown = 0;
                foreach (OnlinePlayerEntryDto p in roster.OnlinePlayers ?? Array.Empty<OnlinePlayerEntryDto>())
                {
                    if (p == null || shown >= 2) break;
                    bool speaking = p.NetId != 0 && _coop.Voice != null && _coop.Voice.IsPeerSpeaking(p.NetId);
                    sb.Append('\n').Append(speaking ? "[*] " : "· ").Append(Clip(p.Name ?? "?", 20));
                    shown++;
                }
            }
            if (_sideHeader != null)
                _sideHeader.text = Wrap(sb.ToString(), 30, 4);

            bool inPlayers = _crew.Open && string.Equals(_heading, "Players", StringComparison.Ordinal);
            bool inTeams = _crew.Open && !inPlayers;
            bool inHostPanel = false;
#if EMBEDDED_HOST
            inHostPanel = mode == CoopMenuUI.Mode.Hosting && _window.PreviewHosting && _hostControlsOpen && !_crew.Open && !_helpOpen;
#endif
            bool inOverview = !_crew.Open && !_helpOpen && _steamInvites == null && !inHostPanel;

            var tabs = new List<SideTabSpec>(SideTabCount);
            tabs.Add(new SideTabSpec(new Entry("Overview", JumpToSessionOverview).WithHint("Session overview & actions"), inOverview));
            tabs.Add(new SideTabSpec(new Entry("Players (" + onlineCount + ")", JumpToPlayers, roster != null)
                .WithHint("Voice mute/volume, invites & item handoff"), inPlayers));
            int news = CrewMenu.NewCount(roster);
            tabs.Add(new SideTabSpec(new Entry(news > 0 ? "Teams (" + news + ")" : "Teams", JumpToTeams, roster != null)
                .WithHint("Teams, boats, treasury & requests"), inTeams));
#if EMBEDDED_HOST
            if (mode == CoopMenuUI.Mode.Hosting && _window.PreviewHosting)
            {
                tabs.Add(new SideTabSpec(new Entry("Your world", JumpToHostControls)
                    .WithHint("Invite via Steam, lock, pause, internet & save"), inHostPanel));
            }
            else
#endif
            {
                tabs.Add(new SideTabSpec(new Entry("Help", OpenHelpSubPage)
                    .WithHint("Co-op Guide & controls"), _helpOpen));
            }
            tabs.Add(new SideTabSpec(new Entry("Settings", OpenSettings)
                .WithHint("Audio, voice chat, avatar & keybinds"), false));

            FillSideTabs(tabs);

            // Session footer: live badges (locked/paused, wallet, or address).
            var foot = new StringBuilder();
#if EMBEDDED_HOST
            if (mode == CoopMenuUI.Mode.Hosting && _window.PreviewHosting)
            {
                var st = _window.PreviewStatus;
                foot.Append(st.Locked ? "Access: Locked" : "Access: Open");
                if (st.Paused) foot.Append("\nWorld: Paused");
                if (_window.PreviewInternetState == InternetAccess.Open) foot.Append("\nInternet: Open");
            }
            else
#endif
            {
                foot.Append(_window.ViewSharedWallet ? "Money: Shared treasury" : "Money: Personal wallet");
                if (_coop.WorldGameplayPaused) foot.Append("\nWorld: Paused");
            }
            foot.Append("\nClick any tab to switch.");
            _sideDefaultFooter = Wrap(foot.ToString(), 30, 4);
        }

        private void FillSideTabs(List<SideTabSpec> tabs)
        {
            for (int i = 0; i < SideTabCount; i++)
            {
                SideTabView tab = _sideTabs[i];
                if (tab == null) continue;
                if (i < tabs.Count)
                {
                    tab.Active = tabs[i].Active;
                    Fill(tab.Row, tabs[i].Entry);
                    if (tab.FaceRenderer != null)
                    {
                        Material mat = tab.Active ? _sideTabOnMat : _sideTabOffMat;
                        if (mat != null) tab.FaceRenderer.sharedMaterial = mat;
                    }
                    if (tab.Row.Text != null && tab.Active)
                        tab.Row.Text.color = GameMenuVisuals.AccentInkColor;
                }
                else
                {
                    tab.Active = false;
                    Fill(tab.Row, default(Entry));
                }
            }
        }

        private void UpdateSidePanelHoverDetails()
        {
            if (_sideFooter == null || !_sideVisible) return;
            if (!_lastSideModeWasSession && _serversSubPageOpen && !string.IsNullOrEmpty(_hoveredServerDetails))
            {
                _sideFooter.color = GameMenuVisuals.InkColor;
                _sideFooter.text = Wrap(_hoveredServerDetails, 30, 4);
            }
            else
            {
                _sideFooter.color = GameMenuVisuals.MutedInkColor;
                _sideFooter.text = _sideDefaultFooter;
            }
        }

        // 1-click navigation jumps from side tabs

        private void JumpToOfflineHome()
        {
#if EMBEDDED_HOST
            EndHostField();
            _lanOptions = null;
            CloseRelayJoinPreview();
            _window?.CloseHostSetup();
#endif
            _typing = false;
            _serversSubPageOpen = false;
            _serversPageIndex = 0;
            Refresh();
        }

        private void JumpToServers()
        {
#if EMBEDDED_HOST
            EndHostField();
            _lanOptions = null;
            CloseRelayJoinPreview();
            _window?.CloseHostSetup();
#endif
            _typing = false;
            if (!_serversSubPageOpen)
            {
                _serversSubPageOpen = true;
                _serverRows.Clear();
                _serversPageIndex = 0;
            }
            Refresh();
        }

#if EMBEDDED_HOST
        private void JumpToHostSetup()
        {
            _typing = false;
            _serversSubPageOpen = false;
            CloseRelayJoinPreview();
            if (_window.PreviewSetup == null) _window.OpenHostSetup();
            Refresh();
        }

        private void JumpToHostControls()
        {
            _typing = false;
            _crew.Close();
            _helpOpen = false;
            _steamInvites = null;
            _hostControlsOpen = true;
            _hostControlsPage = 0;
            Refresh();
        }
#endif

        private void JumpToDirectJoin()
        {
#if EMBEDDED_HOST
            EndHostField();
            _lanOptions = null;
            CloseRelayJoinPreview();
            _window?.CloseHostSetup();
#endif
            _serversSubPageOpen = false;
            StartTyping();
            Refresh();
        }

        private void JumpToSessionOverview()
        {
            _typing = false;
            _crew.Close();
            _helpOpen = false;
            _steamInvites = null;
#if EMBEDDED_HOST
            _hostControlsOpen = false;
            _window.ClosePreviewRelayInvites();
#endif
            Refresh();
        }

        private void JumpToPlayers()
        {
            _helpOpen = false;
            _steamInvites = null;
#if EMBEDDED_HOST
            _hostControlsOpen = false;
            _window.ClosePreviewRelayInvites();
#endif
            OpenPlayersPage();
        }

        private void JumpToTeams()
        {
            _helpOpen = false;
            _steamInvites = null;
#if EMBEDDED_HOST
            _hostControlsOpen = false;
            _window.ClosePreviewRelayInvites();
#endif
            OpenCrewSubPage();
        }
    }
}
