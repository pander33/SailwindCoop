using System;
using System.IO;
using System.Security.Cryptography;

namespace SailwindCoop.Runtime
{
    internal enum HostThisGameStage { Idle, Saving, ReturningToTitle, Importing, Starting, Failed, JoiningOwner, AskingCarryover }

    // One foreground operation. Only Update may poll an import; a stale save/title callback
    // must not take over a later operation. Neither Unity nor any global slot is needed here.
    internal sealed class HostThisGameFlow
    {
        internal static bool Offered = true;

        // SaveSlots and the Solo importer use native indices; T05 backups and T09 links
        // use the number printed on the slot button. Never pass a display number to Unity.
        internal static bool IsNativeSoloSlot(int slot) =>
            slot >= CoopSettingsLogic.MinSaveSlot && slot <= CoopSettingsLogic.MaxVanillaSaveSlot;
        internal static int NumberedSlot(int nativeSlot) => IsNativeSoloSlot(nativeSlot)
            ? nativeSlot + 1 : throw new ArgumentOutOfRangeException(nameof(nativeSlot));
        internal static int NativeSlot(int numberedSlot) => IsNativeSoloSlot(numberedSlot - 1)
            ? numberedSlot - 1 : throw new ArgumentOutOfRangeException(nameof(numberedSlot));

        internal struct Conditions
        {
            internal bool Playing, Coop, Bed, Shipyard, Recovering, Loading, SaveBusy, ImportBusy, Profile, CanSave;
            internal int Slot, QuestCount;
            internal bool Visible => Offered && Playing && !Coop && IsNativeSoloSlot(Slot);
            internal string Refusal => !Offered ? "Hosting this save is unavailable." :
                !Playing || !IsNativeSoloSlot(Slot) ? "Load a solo save in slot 1 to 6 first." :
                Coop ? "Leave the current co-op session first." :
                Bed ? "Leave your bed before hosting this game." :
                Shipyard ? "Leave the shipyard before hosting this game." :
                Recovering ? "Finish recovery before hosting this game." :
                Loading ? "Wait for the game to finish loading." :
                SaveBusy ? "Wait for the current save to finish." :
                ImportBusy ? "Finish the current Solo import or recovery first." :
                !Profile ? "Select an available local co-op profile first." :
                !CanSave ? "This game cannot be saved right now." :
                QuestCount < 0 ? "The game's quest list is not ready. Your game was not saved." : null;
        }

        // A masked title is not an invitation to select another slot or start a
        // new Solo world. Only the exact canonical owner Continue may run until
        // the foreground transition ends. Normal Solo and guest actions are unchanged.
        internal static bool AllowsNativeLoad(HostThisGameStage stage, bool isContinue, int backupIndex, bool ownsLoad) =>
            stage == HostThisGameStage.Idle || stage == HostThisGameStage.Failed ||
            stage == HostThisGameStage.JoiningOwner && isContinue && backupIndex == 0 && ownsLoad;

        internal enum ImportStep { Inspect, SetUpProfile, Stage, Deliver, Activate, Done }
        internal sealed class ImportPage
        {
            internal readonly ImportStep Next;
            internal readonly Guid World;
            internal readonly string Digest, Error;
            internal ImportPage(ImportStep next, Guid world, string digest, string error)
            { Next = next; World = world; Digest = digest; Error = error; }
        }

        internal interface IImport
        {
            ImportPage Poll(); // Null while background work is in flight.
            void Confirm();
            void Close();
        }

        internal interface IRun
        {
            bool Current(bool inSolo);
            bool TitleIdle { get; }
            void Save(Func<bool> saved, Action title, Action<string> failed);
            byte[] ReadSlot();
            void SetSource(byte[] bytes);
            IImport OpenImport();
            void CheckNewWorld(Guid world);
            // The friends of the last hosted game. Null: still reading. True: ready, or there are none. False: reason is set.
            bool? PrepareCarryover(Guid world, out string reason);
            void SkipCarryover();
            bool Start(Guid world, string digest);
            // Null while the exact accepted owner attempt is loading/catching up.
            // True only when this owner is Playing; false only after terminal teardown.
            bool? PollOwner(out string failure);
        }

        internal HostThisGameStage Stage { get; private set; }
        internal string Status { get; private set; } = "";
        internal bool Running => Stage != HostThisGameStage.Idle && Stage != HostThisGameStage.Failed;
        private IRun _run;
        private object _request;
        private IImport _import;
        private ImportStep? _last;
        private bool _createdProfile, _imported;
        private string _digest, _snapshotError;
        private Guid _world;
        private readonly Action<string> _notice;

        internal HostThisGameFlow(Action<string> notice = null) { _notice = notice; }
        internal static string Digest(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        private void Enter(HostThisGameStage stage, string message)
        {
            Stage = stage; Status = message;
            if (message.Length != 0) _notice?.Invoke(message);
        }

        internal bool Begin(IRun run, out string error)
        {
            if (Running) { error = "Hosting this game is already in progress."; return false; }
            if (run == null || !run.Current(true))
            { error = "The loaded slot or local profile changed. Open Host this game again."; return false; }
            _run = run;
            var request = _request = new object();
            _last = null; _createdProfile = _imported = false; _digest = _snapshotError = null; _world = Guid.Empty;
            Enter(HostThisGameStage.Saving, "Saving your game...");
            try
            {
                run.Save(() =>
                {
                    if (_request != request || Stage != HostThisGameStage.Saving) return false;
                    if (!run.Current(true)) { Fail("The loaded slot or local profile changed before leaving."); return false; }
                    // Pin the just-confirmed save before another scene or title action can replace it.
                    // A read/parse error is reported on the fresh title: the native save did succeed.
                    try
                    {
                        byte[] bytes = run.ReadSlot();
                        _digest = Digest(bytes);
                        run.SetSource(bytes);
                    }
                    catch (Exception ex) { _snapshotError = ex.Message; }
                    Enter(HostThisGameStage.ReturningToTitle, "Returning to the title...");
                    return true;
                }, () =>
                {
                    if (_request != request || Stage != HostThisGameStage.ReturningToTitle) return;
                    if (!run.TitleIdle || !run.Current(false)) { Fail("The title or the local co-op profile changed."); return; }
                    if (_snapshotError != null) { Fail(_snapshotError); return; }
                    Enter(HostThisGameStage.Importing, "Preparing the hosted world...");
                }, reason =>
                {
                    if (_request == request && (Stage == HostThisGameStage.Saving ||
                        Stage == HostThisGameStage.ReturningToTitle)) Fail(reason);
                });
            }
            catch (Exception ex) { if (_request == request) Fail(ex.Message); }
            error = Stage == HostThisGameStage.Failed ? Status : "";
            return Stage != HostThisGameStage.Failed;
        }

        internal void Tick()
        {
            if (Stage != HostThisGameStage.Importing && Stage != HostThisGameStage.Starting &&
                Stage != HostThisGameStage.JoiningOwner && Stage != HostThisGameStage.AskingCarryover) return;
            try
            {
                if (Stage == HostThisGameStage.JoiningOwner)
                {
                    bool? playing = _run.PollOwner(out string failure);
                    if (playing == true) { Finish(); Enter(HostThisGameStage.Idle, ""); }
                    else if (playing == false) Fail(failure);
                    return;
                }
                RequireTitle();
                if (Stage == HostThisGameStage.Starting)
                {
                    if (!_run.Start(_world, _digest)) throw new InvalidOperationException("The imported world could not be started.");
                    if (Stage == HostThisGameStage.Starting)
                        Enter(HostThisGameStage.JoiningOwner, "Joining your hosted world...");
                    return;
                }
                if (Stage == HostThisGameStage.AskingCarryover) return;
                if (_imported)
                {
                    bool? ready = _run.PrepareCarryover(_world, out string reason);
                    if (ready == true) Enter(HostThisGameStage.Starting, "Starting...");
                    else if (ready == false) Enter(HostThisGameStage.AskingCarryover, CarryoverQuestion(reason));
                    return;
                }
                if (_import == null)
                {
                    _import = _run.OpenImport() ?? throw new InvalidOperationException("The Solo import is unavailable.");
                }
                var page = _import.Poll();
                if (page == null) return;
                RequireTitle(); // Poll may commit the first profile on the main thread.
                if (page.Error != null) throw new InvalidOperationException(page.Error);
                if (page.Next >= ImportStep.Stage)
                {
                    if (page.World == Guid.Empty || (_world != Guid.Empty && page.World != _world) ||
                        !string.Equals(page.Digest, _digest, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("This slot differs from the save approved for import. No server was started.");
                    if (_world == Guid.Empty) _run.CheckNewWorld(page.World); // before staging, delivery or activation
                    _world = page.World;
                }
                if (!NextIsExpected(page.Next)) throw new InvalidOperationException(
                    "A previous Solo import is unfinished or changed. No server was started.");
                if (page.Next == ImportStep.Done)
                {
                    _import.Close(); _import = null;
                    _imported = true; return;
                }
                if (page.Next == ImportStep.SetUpProfile) _createdProfile = true;
                _last = page.Next;
                _import.Confirm();
            }
            catch (Exception ex) { Fail(ex.Message); }
        }

        private bool NextIsExpected(ImportStep next) =>
            _last == null ? next == ImportStep.Inspect :
            _last == ImportStep.Inspect ? next == ImportStep.Stage || (next == ImportStep.SetUpProfile && !_createdProfile) :
            _last == ImportStep.SetUpProfile ? next == ImportStep.Inspect :
            (int)next == (int)_last.Value + 1;

        private void RequireTitle()
        {
            if (!_run.TitleIdle || !_run.Current(false))
                throw new InvalidOperationException("The title is no longer idle or the local co-op profile changed. Hosting was cancelled.");
        }

        internal const string CarryoverWarning = "Your friends will start without their boats, items and money from that game.";
        internal static string CarryoverQuestion(string reason) =>
            "Friends' progress from the last hosted game could not be loaded: " +
            (string.IsNullOrWhiteSpace(reason) ? "unknown error" : reason.Trim().TrimEnd('.')) + ".";

        // Nothing is written yet: the slot, its link and both worlds are as before.
        internal void AnswerCarryover(bool hostWithout)
        {
            if (Stage != HostThisGameStage.AskingCarryover) return;
            if (!hostWithout) { Fail("Hosting was cancelled. Your solo save was not replaced."); return; }
            try { _run.SkipCarryover(); Enter(HostThisGameStage.Starting, "Starting..."); }
            catch (Exception ex) { Fail(ex.Message); }
        }

        internal void Cancel(string reason) { if (Running) Fail(reason); }
        internal void Shutdown() { Finish(); Enter(HostThisGameStage.Idle, ""); }
        private void Fail(string reason)
        {
            Finish();
            Enter(HostThisGameStage.Failed, string.IsNullOrEmpty(reason) ? "Hosting was cancelled." : reason);
        }

        private void Finish()
        {
            _request = null; _run = null;
            var import = _import; _import = null;
            import?.Close();
        }
    }
}
