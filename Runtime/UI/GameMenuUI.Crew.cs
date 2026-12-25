using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    // The crew pages of the 3D menu (their content is CrewMenu's), and paging shared by every list.
    internal sealed partial class GameMenuUI
    {
        private const float PagerX = 0.65f, PagerWidth = 0.40f, PagedPrimaryWidth = 0.78f, PagerText = 0.0115f, PagedPrimaryText = 0.0124f;
        private const float WheelInterval = 0.12f, RosterInterval = 10f;

        private readonly CrewMenu _crew;
        private readonly StableList<Entry> _serverRows = new StableList<Entry>();
        private TextMesh _pageTitle;
        private Row _prevRow, _nextRow;
        private float _primaryWidth;
        private bool _pagerShown, _layoutChanged;
        private int _hostControlsPage;
        // Set while a page is worked out, drawn by Show.
        private string _heading = "Co-op";
        private bool _rowsFromTop;
        private int _pageIndex, _pageCount = 1;
        private Action<int> _stepPage;
        private float _wheelAt, _rosterAt;

        private sealed class CrewHost : ICrewMenuHost
        {
            private readonly GameMenuUI _ui;
            internal CrewHost(GameMenuUI ui) { _ui = ui; }
            private VoiceSync Voice => _ui._coop.Voice;
            public CrewRosterStateMsg Roster => _ui._coop.IsDedicatedPlaying ? _ui._coop.Dedicated?.LatestCrewRoster : null;
            public void Send(CrewActionRequestMsg request) => _ui._coop.Dedicated?.SendCrewAction(request);
            public void Status(string text) => _ui._window.Status = text;
            public void CloseMenu()
            {
                _ui.ClosePage();
                _ui.Invoke("SettingsToGame");
            }
            public uint HeldItem(CrewRosterStateMsg roster, out ItemAccessMode mode) => ItemOwnership.HeldForTransfer(roster, out mode);
            public bool IsSpeaking(uint netId) => netId != 0 && Voice != null && Voice.IsPeerSpeaking(netId);
            public bool IsMuted(uint netId) => Voice != null && Voice.IsPeerMuted(netId);
            public float Volume(uint netId) => Voice != null ? Voice.GetPeerVolume(netId) : 1f;
            public void SetMuted(uint netId, bool muted) => Voice?.SetPeerMuted(netId, muted);
            public void SetVolume(uint netId, float volume) => Voice?.SetPeerVolume(netId, volume);
            public string Currency(int region) => FormatCompactCurrencyLabel(region);
            public string Hull(int prefabIndex) => WorldServerHost.DescribeBoatSceneIndex(prefabIndex);
        }

        private void CloseSubPages()
        {
            _crew.Close();
            _steamInvites = null;
            _helpOpen = false;
            _helpPageIndex = 0;
            _joinedPageIndex = 0;
            _serversSubPageOpen = false;
            _serversPageIndex = 0;
            _hostControlsPage = 0;
#if EMBEDDED_HOST
            _hostControlsOpen = false;
#endif
        }

        private void AddCrewEntries(List<Entry> rows)
        {
            KeepRosterFresh();
            CrewRosterStateMsg roster = _window.ViewCrewRoster;
            int news = CrewMenu.NewCount(roster);
            rows.Add(new Entry("Players (" + (roster?.OnlinePlayers?.Length ?? 0) + ")", OpenPlayersPage, roster != null)
                .WithHint(roster != null ? "Online sailors, voice mute/volume, team invites & item handoff" : "Waiting for crew roster from server"));
            rows.Add(new Entry(news > 0 ? "Teams (" + news + " new)" : "Teams", OpenCrewSubPage, roster != null)
                .WithHint(roster != null ? "Manage your team, boats, treasury, requests & settings" : "Waiting for crew roster from server"));
        }

        // The server sends ping and the online list only when asked or when a team changes.
        private void KeepRosterFresh()
        {
            if (Time.unscaledTime < _rosterAt) return;
            _rosterAt = Time.unscaledTime + RosterInterval;
            _coop.Dedicated?.SendCrewAction(new CrewActionRequestMsg { Action = CrewActionKind.RefreshOnlineRoster });
        }

        private Entry TeleportEntry() =>
            new Entry("Teleport to boat", TeleportToBoat, _coop.Teleport.Available && !GameState.inBed)
                .WithHint(GameState.inBed ? "Unavailable while in bed"
                    : !_coop.Teleport.Available ? "No boat available to teleport to"
                    : "Teleport directly aboard your boat");

        private string CrewSummary()
        {
            CrewRosterStateMsg roster = _window.ViewCrewRoster;
            if (roster == null) return "";
            OnlinePlayerEntryDto me = CrewMenu.Online(roster, roster.LocalPlayerId);
            string ping = me != null ? CrewMenu.Ping(me) : "";
            return "\nOnline: " + (roster.OnlinePlayers?.Length ?? 0) + (ping.Length > 0 ? " | ping " + ping : "");
        }

        private void OpenCrewSubPage()
        {
#if EMBEDDED_HOST
            _window?.CloseHostSetup();
#endif
            PlayUiSound(UISounds.buttonClick);
            _typing = false;
            _crew.OpenTeam();
            Refresh();
        }

        private void OpenPlayersPage()
        {
#if EMBEDDED_HOST
            _window?.CloseHostSetup();
#endif
            PlayUiSound(UISounds.buttonClick);
            _typing = false;
            _crew.OpenPlayers();
            Refresh();
        }

        private string BuildCrewSubPage(List<Entry> rows, out Entry primary)
        {
            primary = default(Entry);
            KeepRosterFresh();
            CrewMenu.View view = _crew.Build();
            if (view == null) return "Crew state is not available yet.";
            _heading = view.Heading;
            _breadcrumb = "Co-op › " + view.Heading;
            var all = new List<Entry>(view.Choices.Count + 1);
            if (_crew.Editing)
            {
                string caret = (int)(Time.unscaledTime * 2f) % 2 == 0 ? "_" : " ";
                all.Add(new Entry("Name: " + Tail(_crew.Draft ?? "", RowWidth - 8) + caret, () => { }).Active()
                    .WithHint("Type a name, Paste from clipboard, or press Enter"));
                SetTypingTools(
                    () =>
                    {
                        string draft = _crew.Draft ?? "";
                        if (GameMenuVisuals.PasteInto(ref draft, _crew.DraftLimit)) { _crew.Draft = draft; Refresh(); }
                    },
                    () => { _crew.Draft = ""; Refresh(); });
            }
            foreach (CrewMenu.Choice choice in view.Choices)
            {
                Entry item = new Entry(choice.Label, choice.Run, choice.Enabled);
                if (IsDangerChoice(choice.Label)) item = item.Danger();
                all.Add(item);
            }
            int page = _crew.ListPage;
            PaginateEntries(all, rows, ref page, delta => { _crew.ListPage += delta; Refresh(); });
            _crew.ListPage = page;
            _rowsFromTop = !view.Question;
            if (view.Primary != null) primary = new Entry(view.Primary.Label, view.Primary.Run, view.Primary.Enabled);
            return view.Text;
        }

        private static bool IsDangerChoice(string label)
        {
            if (string.IsNullOrEmpty(label)) return false;
            return label.StartsWith("Yes, ", StringComparison.Ordinal) ||
                   label == "Leave team" || label == "Remove from team" ||
                   label.StartsWith("Sell for ", StringComparison.Ordinal);
        }

        private void ReadCrewTyping()
        {
            string field = _crew.Draft ?? "";
            bool changed = GameMenuVisuals.ReadTextEdit(ref field, _crew.DraftLimit, allowPaste: true, allowChar: null,
                out bool submitted, out bool cancelled);
            if (cancelled)
            {
                _crew.Back();
                _typingEndedFrame = Time.frameCount;
                _refreshAt = 0f;
                return;
            }
            _crew.Draft = field;
            if (submitted) _crew.Submit();
            if (submitted || changed) _refreshAt = 0f;
        }

        // Paging: two buttons beside the main one, and the mouse wheel. All five rows are for content.
        // While typing in a 3D field, the same two side slots act as clickable Paste and Clear helpers.

        private void BuildPager(GameObject rowSource, Transform page)
        {
            Transform face = _primary.Root.GetComponentInChildren<CoopMenuButton>(true)?.transform;
            _primaryWidth = face != null ? face.localScale.x : 1.18f;
            _prevRow = PagerButton(rowSource, page, "previous page", -PagerX, -1);
            _nextRow = PagerButton(rowSource, page, "next page", PagerX, 1);
        }

        private Row PagerButton(GameObject rowSource, Transform page, string name, float x, int delta)
        {
            Row row = Copy(rowSource, page, () => PressAuxiliarySlot(delta));
            row.Root.name = name;
            row.Root.transform.localScale = Vector3.one;
            Arrange(row.Root.transform, PrimaryY, 0.22f, PagerText);
            row.Root.transform.localPosition = new Vector3(x, PrimaryY, FrontZ);
            SetWidth(row.Root.transform, PagerWidth);
            row.Root.SetActive(false);
            return row;
        }

        private void PressAuxiliarySlot(int delta)
        {
            if (delta < 0 && _typingPasteAction != null)
            {
                PlayUiSound(UISounds.buttonClick);
                _typingPasteAction();
                return;
            }
            if (delta > 0 && _typingClearAction != null)
            {
                PlayUiSound(UISounds.buttonClick);
                _typingClearAction();
                return;
            }
            TurnPage(delta);
        }

        private void SetTypingTools(Action paste, Action clear)
        {
            _typingPasteAction = paste;
            _typingClearAction = clear;
        }

        private void BeginPage()
        {
            _heading = "Co-op";
            _breadcrumb = "";
            _rowsFromTop = false;
            _hostSetupLayout = false;
            _helpLayout = false;
            _legacyPromptLayout = false;
            _footerTeleport = default(Entry);
            _typingPasteAction = null;
            _typingClearAction = null;
            SetPager(0, 1, null);
        }

        private void SetPager(int index, int count, Action<int> step)
        {
            _pageIndex = index;
            _pageCount = Math.Max(1, count);
            _stepPage = step;
        }

        private void ShowPager()
        {
            bool typingTools = _typingPasteAction != null || _typingClearAction != null;
            bool paged = !typingTools && _pageCount > 1 && _stepPage != null;
            bool shown = typingTools || paged;
            if (typingTools)
            {
                Fill(_prevRow, _typingPasteAction != null
                    ? new Entry("Paste", _typingPasteAction, true).WithHint("Paste text from clipboard (Ctrl+V)")
                    : default(Entry));
                Fill(_nextRow, _typingClearAction != null
                    ? new Entry("Clear", _typingClearAction, true).WithHint("Clear this input field (Ctrl+A)")
                    : default(Entry));
            }
            else
            {
                Fill(_prevRow, paged ? new Entry("< Prev", () => { }, _pageIndex > 0).WithHint("Previous page (or scroll wheel up)") : default(Entry));
                Fill(_nextRow, paged ? new Entry("Next >", () => { }, _pageIndex + 1 < _pageCount).WithHint("Next page (or scroll wheel down)") : default(Entry));
            }
            if (_pagerShown == shown) return;
            _pagerShown = shown;
            _layoutChanged = true;
            SetWidth(_primary.Root.transform, shown ? PagedPrimaryWidth : _primaryWidth);
            Arrange(_primary.Root.transform, PrimaryY, 0.24f, shown ? PagedPrimaryText : 0.0138f);
        }

        private void TurnPage(int delta)
        {
            if (_stepPage == null || _pageIndex + delta < 0 || _pageIndex + delta >= _pageCount) return;
            PlayUiSound(UISounds.buttonClick);
            _stepPage(delta);
        }

        private void UpdateHoverAndWheel()
        {
            GoPointerButton hovered = GameMenuVisuals.RaycastHoveredUiButton();
            CoopMenuButton coopBtn = hovered as CoopMenuButton;
            string hint = coopBtn != null ? (coopBtn.HoverHint ?? "") : "";
            string serverDetails = FindHoveredServerDetails(coopBtn);
            bool hintChanged = !string.Equals(hint, _lastHoverHint, StringComparison.Ordinal);
            bool serverChanged = !string.Equals(serverDetails, _hoveredServerDetails, StringComparison.Ordinal);
            if (hintChanged || serverChanged)
            {
                _lastHoverHint = hint;
                _hoveredServerDetails = serverDetails;
                if (hintChanged)
                {
                    string message = _window.ViewMessage;
#if EMBEDDED_HOST
                    if (_window.ViewHostThisGameConfirmation != null || _window.ViewHostThisGameBusy) message = "";
#endif
                    UpdateStatusLine(message);
                }
                if (serverChanged)
                    UpdateSidePanelHoverDetails();
            }

            float wheel = Input.mouseScrollDelta.y;
            if (wheel == 0f || Time.unscaledTime < _wheelAt) return;
            _wheelAt = Time.unscaledTime + WheelInterval;
            if (coopBtn != null && coopBtn.Scrolled != null)
            {
                coopBtn.Scrolled(wheel);
                return;
            }
            if (_pageCount > 1)
                TurnPage(wheel > 0f ? -1 : 1);
        }

        private string FindHoveredServerDetails(CoopMenuButton button)
        {
            if (button == null) return "";
            for (int i = 0; i < Rows; i++)
            {
                Row r = _rows[i];
                if (r != null && r.Button == button && !string.IsNullOrEmpty(r.ServerDetails))
                    return r.ServerDetails;
            }
            return "";
        }

        private string WithPageNumber(string body)
        {
            if (_pageCount <= 1) return body;
            int end = body.IndexOf('\n');
            string number = " (page " + (_pageIndex + 1) + "/" + _pageCount + ")";
            return end < 0 ? body + number : body.Substring(0, end) + number + body.Substring(end);
        }

        private void PaginateEntries(List<Entry> all, List<Entry> rows, ref int pageIndex, Action<int> stepPage)
        {
            int count = Math.Max(1, (all.Count + Rows - 1) / Rows);
            pageIndex = Math.Max(0, Math.Min(pageIndex, count - 1));
            for (int i = pageIndex * Rows; i < Math.Min(all.Count, (pageIndex + 1) * Rows); i++) rows.Add(all[i]);
            // From the top on a list of several pages, so a short last page does not sink.
            if (count > 1) _rowsFromTop = true;
            SetPager(pageIndex, count, stepPage);
        }
    }
}
