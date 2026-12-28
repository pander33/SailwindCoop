using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        // Each presenter registers a real native page. Unimplemented partial hooks disappear at
        // compile time: no misleading entry or placeholder appears before its action is supported.
        private delegate string AdminPageBuilder(List<Entry> rows, out Entry primary);

        private sealed class AdminPage
        {
            internal readonly string Label, RequiredActionId;
            internal readonly AdminWindowSection Section;
            internal readonly AdminPageBuilder Build;
            internal readonly Action Reset, OnOpen;
            internal readonly Func<bool> Back;

            internal AdminPage(string label, string requiredActionId, AdminPageBuilder build,
                Action reset = null, Action onOpen = null, Func<bool> back = null, AdminWindowSection section = AdminWindowSection.Tests)
            {
                Label = label;
                RequiredActionId = requiredActionId;
                Build = build;
                Reset = reset;
                OnOpen = onOpen;
                Back = back;
                Section = section;
            }
        }

        partial void RegisterAdminObservationPages(List<AdminPage> pages);
        partial void RegisterAdminEntityPages(List<AdminPage> pages);
        partial void RegisterAdminPlayerVesselPages(List<AdminPage> pages);
        partial void RegisterAdminEnvironmentPages(List<AdminPage> pages);
        partial void RegisterAdminBodyPages(List<AdminPage> pages);
        partial void RegisterAdminInspectorPages(List<AdminPage> pages);
        partial void RegisterAdminObjectEditPages(List<AdminPage> pages);
        partial void RegisterAdminPlayerSupportPages(List<AdminPage> pages);
        partial void RegisterAdminV2EnvironmentPages(List<AdminPage> pages);
        partial void RegisterAdminLabPresetPages(List<AdminPage> pages);
        partial void InspectOpenEditor(AdminTargetRef target);

        private List<AdminPage> _adminPages;
        private AdminMenuScope _adminScope;
        private AdminPage _adminPage;
        private int _adminPageIndex, _adminViewEpoch;
        private string _adminNotice;
        private Dictionary<TextMesh, bool> _adminRichTextBefore;
        private Action<string> _adminTypingSubmit;
        private string _adminTypedText = "";
        private int _adminTypingLimit;
        private string AdminTypedText => _adminTypingSubmit != null ? _adminTypedText : null;

        private List<AdminPage> AdminPages
        {
            get
            {
                if (_adminPages != null) return _adminPages;
                var pages = new List<AdminPage>();
                RegisterAdminObservationPages(pages);
                RegisterAdminEntityPages(pages);
                RegisterAdminPlayerVesselPages(pages);
                RegisterAdminEnvironmentPages(pages);
                RegisterAdminBodyPages(pages);
                RegisterAdminInspectorPages(pages);
                RegisterAdminObjectEditPages(pages);
                RegisterAdminPlayerSupportPages(pages);
                RegisterAdminV2EnvironmentPages(pages);
                RegisterAdminLabPresetPages(pages);
                // Registration order within each section stays stable.
                _adminPages = pages;
                return pages;
            }
        }

        private DedicatedClientSession AdminWorldSession(bool requireMenu = true)
        {
            if (!GameState.playing || GameState.currentlyLoading || GameState.recovering || _coop.ReturningToMainMenu ||
                _coop.LeavingWorld || _coop.SavingBeforeJoin || _coop.ClientAwaitingWorldSync ||
                _coop.HostThisGameTransitionVisible || _coop.CoopMenuOpen || _coop.AvatarMenuOpen) return null;
            if (requireMenu && (_place != Place.World || _page == null || (!_adminWindowOpen && !_page.activeInHierarchy) || !GameState.inCursorMenu ||
                (_worldOpenedViaMenuPause && !GameMenuPause.HasOpenWorldMenu(_menu))))
                return null;
            var session = _coop.Dedicated;
            return _coop.IsDedicatedPlaying && session != null && session.IsConnected && session.SessionId != 0UL
                ? session : null;
        }

        private void RefreshAdminCapabilities()
        {
            // Client owns the throttling and the negotiated feature check, not the native menu.
            if (AdminPages.Count > 0) AdminWorldSession()?.AdminWorkbench.RefreshCapabilities();
        }

        private bool CanOpenAdminTools()
        {
            var workbench = AdminWorldSession()?.AdminWorkbench;
            var grant = workbench?.Grant;
            if (grant == null || grant.RunId == Guid.Empty || grant.Role == AdminWorkbenchRole.None || !workbench.CanOpen) return false;
            foreach (AdminPage page in AdminPages)
                if (workbench.HasAction(page.RequiredActionId)) return true;
            return false;
        }

        private void AddAdminToolsEntry(List<Entry> rows)
        {
            if (CanOpenAdminTools()) rows.Add(new Entry("Admin tools", OpenAdminTools));
        }

        private void OpenAdminTools()
        {
            // The grant may have expired between painting a button and activating it.
            if (CoopKeybinds.SuppressGameplayInput || !CanOpenAdminTools()) return;
            var session = AdminWorldSession();
            var grant = session?.AdminWorkbench.Grant;
            if (grant == null) return;
            var scope = AdminMenuScope.Capture(session, session.JoinTicket, session.SessionId,
                grant.RunId, (byte)grant.Role, grant.IsLab, grant.Actions);
            if (scope == null) return;
            CloseSubPages();
            _typing = false;
            ClearEndSessionConfirm();
            _adminScope = scope;
            _adminViewEpoch++;
            PlayUiSound(UISounds.buttonClick);
            OpenAdminWindowSurface();
            Refresh();
        }

        private bool MatchesAdminScope(AdminMenuScope scope, bool requireMenu = true)
        {
            if (scope == null) return false;
            var session = AdminWorldSession(requireMenu);
            var grant = session?.AdminWorkbench.Grant;
            return grant != null && scope.Matches(session, session.JoinTicket, session.SessionId,
                grant.RunId, (byte)grant.Role, grant.IsLab, grant.Actions);
        }

        private bool CheckAdminScope()
        {
            if (_adminScope == null) return false;
            if (MatchesAdminScope(_adminScope) && (_adminPage == null ||
                _coop.Dedicated.AdminWorkbench.HasAction(_adminPage.RequiredActionId))) return true;
            bool wasWindow = _adminWindowOpen;
            CloseAdminTools();
            if (wasWindow && !RestoreNativeAfterAdminWindow()) ClosePage();
            _window.Status = "Admin access changed or expired.";
            _refreshAt = 0f;
            return false;
        }

        private void CloseAdminLeaf()
        {
            AdminPage old = _adminPage;
            _adminPage = null;
            _adminViewEpoch++;
            EndAdminTyping();
            // Clear state before invoking the presenter: even a broken reset must not retain
            // a confirmation, capability scope or native input owner.
            if (old?.Reset != null)
            {
                try { old.Reset(); }
                catch (Exception e) { Report(e); }
            }
        }

        private void SetAdminPlainTextMode(bool plain)
        {
            if (plain)
            {
                if (_adminRichTextBefore != null) return;
                _adminRichTextBefore = new Dictionary<TextMesh, bool>();
                void Remember(TextMesh text)
                {
                    if (text == null || _adminRichTextBefore.ContainsKey(text)) return;
                    _adminRichTextBefore.Add(text, text.richText);
                    text.richText = false;
                }
                Remember(_body);
                Remember(_pageTitle);
                foreach (Row row in _rows) Remember(row?.Text);
                Remember(_primary?.Text);
            }
            else if (_adminRichTextBefore != null)
            {
                foreach (var remembered in _adminRichTextBefore)
                    if (remembered.Key != null) remembered.Key.richText = remembered.Value;
                _adminRichTextBefore = null;
            }
        }

        private void CloseAdminTools()
        {
            HideAdminWindowSurface();
            SetAdminPlainTextMode(false);
            if (_adminScope == null && _adminPage == null) return;
            _adminScope = null;
            _adminPageIndex = 0;
            _adminNotice = null;
            CloseAdminLeaf();
        }

        private bool BackAdminTools()
        {
            if (_adminScope == null) return false;
            if (!CheckAdminScope()) { Refresh(); return true; }
            if (_adminTypingSubmit != null) EndAdminTyping();
            else if (_adminPage != null)
            {
                try { if (_adminPage.Back?.Invoke() != true) CloseAdminLeaf(); }
                catch (Exception e) { Report(e); CloseAdminLeaf(); }
            }
            else CloseAdminTools();
            PlayUiSound(UISounds.buttonBack);
            Refresh();
            return true;
        }

        private void OpenAdminLeaf(AdminPage page, Action onOpenOverride = null)
        {
            if (!CheckAdminScope() || !_coop.Dedicated.AdminWorkbench.HasAction(page.RequiredActionId)) return;
            CloseAdminLeaf();
            _adminNotice = null;
            _adminPage = page;
            _adminViewEpoch++;
            if (_adminWindowOpen) ResetAdminWindowScroll();
            try { (onOpenOverride ?? page.OnOpen)?.Invoke(); }
            catch (Exception e)
            {
                Report(e);
                CloseAdminLeaf();
                _adminNotice = "Could not open that tool.";
            }
            PlayUiSound(UISounds.buttonClick);
            Refresh();
        }

        private string BuildAdminTools(List<Entry> rows, out Entry primary)
        {
            primary = default;
            _heading = "Admin tools";
            _rowsFromTop = true;
            if (!CheckAdminScope()) return "Admin access changed or expired.";
            var workbench = _coop.Dedicated.AdminWorkbench;
            var grant = workbench.Grant;
            if (grant == null) return "Admin access expired.";
            string scope = (grant.IsLab ? "LAB" : "LIVE") + " | " + grant.Role;
            if (_adminPage == null)
            {
                _window.PageWantsLanSearch = false;
                var actions = new List<Entry>();
                foreach (AdminPage page in AdminPages)
                    if (workbench.HasAction(page.RequiredActionId))
                        actions.Add(new Entry(page.Label, () => OpenAdminLeaf(page)));
                PaginateEntries(actions, rows, ref _adminPageIndex, delta => { _adminPageIndex += delta; Refresh(); });
                return scope + "\n" + (string.IsNullOrEmpty(_adminNotice) ? "Choose a tool. Back returns to Co-op." : _adminNotice);
            }

            _window.PageWantsLanSearch = false;
            _heading = _adminPage.Label;
            try
            {
                string body = _adminPage.Build(rows, out primary) ?? "";
                // Compact detail caption is already used by the native character prompt; its
                // eight lines are safe only with at most two bottom-aligned rows below it.
                _legacyPromptLayout = rows.Count <= 2;
                if (_legacyPromptLayout) _rowsFromTop = false;
                return _adminWindowOpen ? body : scope + (_adminTypingSubmit != null ? " | Enter / Esc" : "") + "\n" + body;
            }
            catch (Exception e)
            {
                // A faulty optional presenter must never disable the stock Escape menu.
                Report(e);
                CloseAdminLeaf();
                rows.Clear();
                primary = default;
                BeginPage();
                _heading = "Admin tools";
                _adminNotice = "This tool could not be displayed.";
                return scope + "\n" + _adminNotice;
            }
        }

        private Entry AdminEntry(string label, string actionId, Action action, bool enabled = true)
        {
            bool granted = enabled && _adminScope != null && _coop.Dedicated?.AdminWorkbench.HasAction(actionId) == true;
            return new Entry(label, () =>
            {
                if (CheckAdminScope() && _coop.Dedicated.AdminWorkbench.HasAction(actionId)) action?.Invoke();
            }, granted);
        }

        private bool AcceptAdminInput(AdminMenuScope scope, int epoch)
        {
            return ReferenceEquals(_adminScope, scope) && _adminViewEpoch == epoch &&
                _adminTypingSubmit == null && !CoopKeybinds.SuppressGameplayInput && CheckAdminScope();
        }

        private void GuardAdminEntries(List<Entry> rows, ref Entry primary)
        {
            if (_adminScope == null) return;
            AdminMenuScope scope = _adminScope;
            int epoch = _adminViewEpoch;
            Entry Guard(Entry entry)
            {
                string label = entry.Label == null ? null : AdminAuditText.Plain(entry.Label).Replace('\n', ' ');
                entry.Label = label;
                if (entry.Action == null) return entry;
                Action action = entry.Action;
                entry.Action = () => { if (AcceptAdminInput(scope, epoch)) action(); };
                entry.Enabled = entry.Enabled && _adminTypingSubmit == null;
                return entry;
            }
            for (int i = 0; i < rows.Count; i++) rows[i] = Guard(rows[i]);
            primary = Guard(primary);
            Action<int> step = _stepPage;
            if (step != null) _stepPage = delta =>
            {
                if (AcceptAdminInput(scope, epoch)) step(delta);
            };
        }

        private void CloseAdminMenuToGame(Action afterClose = null)
        {
            AdminMenuScope scope = _adminScope;
            if (!CheckAdminScope()) return;
            try
            {
                ClosePage();
                Invoke("SettingsToGame");
                // The shipped StartMenu method clears the cursor synchronously. An intercepted
                // or failing method may not: never enter the camera mode over a stuck menu.
                if (GameState.inCursorMenu)
                    throw new InvalidOperationException("The native Escape menu did not close.");
            }
            catch (Exception e)
            {
                Report(e);
                if (GameState.inCursorMenu) RestorePauseAfterSettingsFault();
                if (afterClose != null) _coop.NotifyAdminObservation("Could not close the native menu; action was not started.");
                return;
            }
            // The caller should capture the chosen ID before closing. A page reset or changed
            // session invalidates cached previews, not the already selected local camera mode.
            if (MatchesAdminScope(scope, requireMenu: false)) afterClose?.Invoke();
            else if (afterClose != null) _coop.NotifyAdminObservation("Admin access changed before the action could start.");
        }

        private void BeginAdminTyping(string initial, Action<string> onSubmit, int maxLength = 64)
        {
            if (!CheckAdminScope() || _adminPage == null || onSubmit == null) return;
            _adminTypingLimit = Math.Max(1, Math.Min(maxLength, 256));
            _adminTypedText = CleanAdminInput(initial, _adminTypingLimit);
            _adminTypingSubmit = onSubmit;
            _adminWindowFocusInput = _adminWindowDirty = _adminWindowOpen;
            _refreshAt = 0f;
        }

        private static string CleanAdminInput(string value, int limit)
        {
            if (limit <= 0 || string.IsNullOrEmpty(value)) return "";
            var result = new System.Text.StringBuilder(Math.Min(value.Length, limit));
            foreach (char c in value)
            {
                if (!char.IsControl(c)) result.Append(c);
                if (result.Length >= limit) break;
            }
            return result.ToString();
        }

        private void EndAdminTyping()
        {
            if (_adminTypingSubmit != null)
            {
                _typingEndedFrame = Time.frameCount;
                if (_adminWindowOpen) _adminWindowResetFocus = true;
            }
            _adminTypingSubmit = null;
            _adminTypedText = "";
            _adminTypingLimit = 0;
        }

        private void ReadAdminTyping()
        {
            if (!CheckAdminScope() || _adminTypingSubmit == null) return;
            if (Input.GetKeyDown(KeyCode.Escape)) { EndAdminTyping(); _refreshAt = 0f; return; }
            bool control = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            string before = _adminTypedText;
            if (control && Input.GetKeyDown(KeyCode.V))
                _adminTypedText += CleanAdminInput(GUIUtility.systemCopyBuffer, Math.Max(0, _adminTypingLimit - _adminTypedText.Length));
            foreach (char c in Input.inputString)
            {
                if (c == '\b')
                {
                    if (_adminTypedText.Length > 0) _adminTypedText = _adminTypedText.Substring(0, _adminTypedText.Length - 1);
                }
                else if (c == '\r' || c == '\n')
                {
                    var submit = _adminTypingSubmit;
                    string text = _adminTypedText;
                    EndAdminTyping();
                    // Text callbacks set local filters/reasons only; Apply is a separate native button.
                    if (CheckAdminScope()) submit(text);
                    _refreshAt = 0f;
                    return;
                }
                else if (!char.IsControl(c) && _adminTypedText.Length < _adminTypingLimit)
                    _adminTypedText += c;
            }
            if (_adminTypedText != before) _refreshAt = 0f;
        }
    }
}
