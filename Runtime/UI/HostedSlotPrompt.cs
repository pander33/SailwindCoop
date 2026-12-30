#if EMBEDDED_HOST
using System;
using System.Collections.Generic;

namespace SailwindCoop.Runtime
{
    // Shown instead of the game's slot list, which stays as it is underneath and comes back on Cancel.
    internal sealed partial class GameMenuUI
    {
        private HostedSlotRestore _hostedSlot;
        private HostThisGameOptions _hostedSlotOptions;
        private HostedSlotAnswer? _hostedSlotConfirming;
        private string _hostedSlotError = "";

        // True: the page now asks, and the game must not load the slot yet.
        private bool AskBeforeNativeLoad(int backupIndex)
        {
            if (_hostedSlot != null) return true; // a second click while the page is open
            if (_broken || _menu == null || _page == null || Field(_menu, "saveSlotUI") == null) return false;
            var restore = _coop.OpenHostedSlotRestore(backupIndex);
            if (restore == null) return false;
            try
            {
                if (_window.Visible) _window.Visible = false;
                _hostedSlot = restore;
                _hostedSlotConfirming = null;
                _hostedSlotError = "";
                SetSlotList(false);
                ShowPage(Place.Title);
                return true;
            }
            catch
            {
                CloseHostedSlotPrompt(backToSlots: true);
                throw;
            }
        }

        private void SetSlotList(bool visible)
        {
            var list = _menu == null ? null : Field(_menu, "saveSlotUI");
            if (list != null) list.SetActive(visible);
        }

        private void CloseHostedSlotPrompt(bool backToSlots)
        {
            if (_hostedSlot == null) return;
            ClearRestoreOptions();
            _hostedSlot = null;
            _hostedSlotConfirming = null;
            _hostedSlotError = "";
            SetSlotList(true);
            // The game slides its list in and out by a fixed distance, so it has to close it itself.
            if (backToSlots) ClosePage();
            else Invoke("DisableSlotMenu");
        }

        // The page goes away for another reason. Leave the game's own menu as after its own Back.
        private void DropHostedSlotPrompt()
        {
            _hostWithoutFriends = false;
            if (_hostedSlot == null) return;
            if (_menu != null) CloseHostedSlotPrompt(backToSlots: false);
            else ClearRestoreOptions();
            _hostedSlot = null;
        }

        private void ClearRestoreOptions()
        {
            if (_hostedSlotOptions == null) return;
            _hostedSlotOptions.Passcode = "";
            _hostedSlotOptions = null;
            _hostedSlotConfirming = null;
            EndHostField();
            _lanOptions = null;
        }

        private bool BackFromHostedSlotPrompt()
        {
            if (_hostedSlot == null) return false;
            PlayUiSound(UISounds.buttonBack);
            _hostedSlotError = "";
            if (_hostedSlotOptions != null)
            {
                if (_editingHost != null) EndHostField();
                else if (_lanOptions != null) _lanOptions = null;
                else ClearRestoreOptions();
                Refresh();
            }
            else if (_hostedSlotConfirming != null) { _hostedSlotConfirming = null; Refresh(); }
            else CloseHostedSlotPrompt(backToSlots: true);
            return true;
        }

        private void TickHostedSlotPrompt()
        {
            // The start failed before anybody played. There is nothing to ask about.
            if (_hostedSlot?.NeverPlayed == true && _hostedSlotError.Length == 0) PlayOldHostedSlot();
        }

        private void PlayOldHostedSlot()
        {
            var restore = _hostedSlot;
            if (restore == null) return;
            if (!restore.TryAbandon(out _hostedSlotError)) { _hostedSlotConfirming = null; Refresh(); return; }
            CloseHostedSlotPrompt(backToSlots: true);
            SaveSlots.currentSlot = restore.NativeSlot;
            // The closed link does not ask again, so this is the ordinary load.
            LoadNativeSlot?.Invoke(_menu, new object[] { 0 });
        }

        private void ReviewHostedSlotOptions(bool replace)
        {
            var restore = _hostedSlot;
            if (restore?.CanContinue != true || _hostedSlotOptions != null) return;
            _hostedSlotError = "";
            if (restore.Diverged && !replace) { _hostedSlotConfirming = HostedSlotAnswer.Continue; Refresh(); return; }
            _hostedSlotOptions = new HostThisGameOptions { Port = Plugin.Cfg.Port.Value };
            Refresh();
        }

        private void ContinueHostedSlot(HostThisGameOptions shown)
        {
            var restore = _hostedSlot;
            if (restore == null || shown == null || !ReferenceEquals(shown, _hostedSlotOptions)) return;
            bool replace = _hostedSlotConfirming == HostedSlotAnswer.Continue;
            bool started = _coop.TryContinueHostedSlot(restore, replace, shown, out _hostedSlotError);
            ClearRestoreOptions();
            if (started) CloseHostedSlotPrompt(backToSlots: false);
            Refresh();
        }

        private bool _hostWithoutFriends;

        private bool AskingCarryover => _place == Place.Title && _coop.HostThisGameStage == HostThisGameStage.AskingCarryover;

        private bool BackFromCarryoverQuestion()
        {
            if (!AskingCarryover) { _hostWithoutFriends = false; return false; }
            PlayUiSound(UISounds.buttonBack);
            if (_hostWithoutFriends) _hostWithoutFriends = false;
            else _coop.AnswerHostThisGameCarryover(hostWithout: false); // the page now shows that hosting was cancelled
            Refresh();
            return true;
        }

        private void HostWithoutFriends()
        {
            if (!AskingCarryover) return;
            PlayUiSound(UISounds.buttonClick);
            if (!_hostWithoutFriends) { _hostWithoutFriends = true; Refresh(); return; }
            _hostWithoutFriends = false;
            // The start needs the game's own title again, exactly as without the question.
            ClosePage();
            Invoke("EnableStartMenu");
            _coop.AnswerHostThisGameCarryover(hostWithout: true);
        }

        private string CarryoverPage(List<Entry> rows, out Entry primary)
        {
            _heading = CoopMenuUI.HostThisGameLabel;
            _legacyPromptLayout = true;
            if (_hostWithoutFriends)
            {
                rows.Add(new Entry("Host without it", HostWithoutFriends));
                primary = new Entry("Cancel", Back);
                return HostThisGameFlow.CarryoverWarning;
            }
            rows.Add(new Entry("Host without it", HostWithoutFriends));
            primary = new Entry("Stop", Back);
            return _coop.HostThisGameStatus;
        }

        private string HostedSlotPage(List<Entry> rows, out Entry primary)
        {
            if (_hostedSlotOptions != null) return HostThisGameConfirmation(rows, out primary);
            var shown = _hostedSlot;
            var confirming = _hostedSlotConfirming;
            _heading = "Continue";
            _legacyPromptLayout = true;
            Entry Row(string label, Action action, bool enabled = true) => new Entry(label, () =>
            {
                if (!ReferenceEquals(shown, _hostedSlot) || confirming != _hostedSlotConfirming || _hostedSlotOptions != null) return;
                PlayUiSound(UISounds.buttonClick);
                action();
            }, enabled);
            string text = shown.Text(_hostedSlotConfirming);
            if (_hostedSlotError.Length != 0) text += "\n" + _hostedSlotError;
            if (_hostedSlotConfirming == HostedSlotAnswer.PlayOld)
            {
                rows.Add(Row("Play the old save", PlayOldHostedSlot));
                primary = new Entry("Cancel", Back);
                return text;
            }
            if (_hostedSlotConfirming == HostedSlotAnswer.Continue)
            {
                rows.Add(new Entry("Cancel", Back));
                primary = Row("Continue hosted game", () => ReviewHostedSlotOptions(replace: true));
                return text;
            }
            rows.Add(Row("Play the old save", () => { _hostedSlotConfirming = HostedSlotAnswer.PlayOld; _hostedSlotError = ""; Refresh(); }));
            if (shown.Unavailable != null) { primary = new Entry("Cancel", Back); return text; }
            rows.Add(new Entry("Cancel", Back));
            primary = Row("Continue hosted game", () => ReviewHostedSlotOptions(replace: false), shown.CanContinue);
            return text;
        }
    }
}
#endif
