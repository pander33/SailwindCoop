#if EMBEDDED_HOST
using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    internal enum HostedSlotAnswer { Continue, PlayOld, Cancel }

    // A slot whose hosted game ended without Save and stop. Asked once, before the game loads that slot.
    internal sealed class HostedSlotRestore
    {
        internal const string Question = "Your last hosted game was not written back to this save.";
        internal const string AccessNote = "Review session settings next. Set your passcode again if needed.";
        internal const string PlayOldWarning = "Everyone's progress from that hosted game will be left out.";
        internal const string ReplaceWarning = "The solo progress will be replaced when you save and stop. A backup is kept.";

        private readonly string _config, _slotPath, _privateRoot, _identity, _reviewedDigest;
        private readonly HostedSlotLink _link;
        private volatile Result _result;

        private sealed class Result
        {
            internal EmbeddedOwnedWorldSummary World;
            internal string Unavailable;
            internal int SoloDay;
        }

        internal readonly int NativeSlot, Profile;
        internal HostedSlotDecision Decision { get; }
        internal Guid World { get; }
        internal bool Checking => _result == null;
        internal EmbeddedOwnedWorldSummary Summary => _result?.World;
        internal string Unavailable => _result?.Unavailable;
        internal int SoloDay => _result?.SoloDay ?? 0;
        internal int HostedDay => _result?.World?.GameDay ?? 0;
        // The start failed before anybody played: there is nothing to continue and nothing to lose.
        internal bool NeverPlayed => _result?.Unavailable == null && _result?.World?.OwnerHasPlayed == false;
        internal bool CanContinue => _result != null && _result.Unavailable == null && !NeverPlayed;
        internal bool Diverged => Decision == HostedSlotDecision.OfferRestoreDiverged;

        private HostedSlotRestore(string config, string slotPath, int nativeSlot, int profile, HostedSlotLink link, HostedSlotDecision decision, string reviewedDigest)
        {
            _config = config; _slotPath = slotPath; NativeSlot = nativeSlot; Profile = profile;
            _link = link; World = link.WorldId; Decision = decision; _reviewedDigest = reviewedDigest;
            _privateRoot = EmbeddedLocalProfilePaths.WorldsUnder(config);
            _identity = Path.Combine(config, "SailwindCoop", EmbeddedLocalProfilePaths.FormatSlotFileName("coop_identity.key", profile));
        }

        // Null: load as usual. Never throws; every failure is logged and lets the game go on.
        internal static HostedSlotRestore TryOpen(string configRoot, string nativeRoot, string observedPath, int nativeSlot, int profile, int backupIndex)
        {
            if (backupIndex != 0 || !HostThisGameFlow.IsNativeSoloSlot(nativeSlot)) return null;
            try
            {
                // SaveSlots returns forward slashes on Windows. Bind the same canonical primary as a
                // fresh Host this game, before even a matching digest may close a publishing link.
                string slotPath = Path.Combine(HostPreviewSoloImport.Source.CanonicalRoot(nativeRoot),
                    "slot" + nativeSlot.ToString(CultureInfo.InvariantCulture) + ".save");
                if (!HostPreviewSoloImport.Source.SamePath(slotPath, observedPath)) return null;
                var link = HostedSlotLink.Read(configRoot, HostThisGameFlow.NumberedSlot(nativeSlot), profile);
                if (link == null || link.CaptureUnpublished() == null) return null;
                string digest = Digest(slotPath);
                if (link.CompleteIfPublished(digest)) { link.Write(configRoot); return null; }
                var decision = link.Decide(digest);
                if (decision == HostedSlotDecision.None) return null;
                var restore = new HostedSlotRestore(configRoot, slotPath, nativeSlot, profile, link, decision, digest);
                ThreadPool.QueueUserWorkItem(_ => restore.Inspect());
                return restore;
            }
            catch (Exception e) { Warn("Could not check the last hosted game of this save: " + e.Message); return null; }
        }

        private void Inspect()
        {
            var result = new Result();
            try
            {
                result.World = EmbeddedOwnedWorld.InspectOne(_privateRoot, World, _identity);
                if (!result.World.CanContinue) result.Unavailable = result.World.RefusalReason;
            }
            catch (Exception e) { result.Unavailable = e.Message; }
            if (result.Unavailable != null && result.Unavailable.Length == 0) result.Unavailable = "The hosted world cannot be read.";
            if (Diverged)
                try { result.SoloDay = Math.Max(0, ReadReviewedSlot().day); }
                catch (Exception e) { Warn("Could not read the day of this save: " + e.Message); }
            _result = result;
        }

        internal string Text(HostedSlotAnswer? confirming)
        {
            if (confirming == HostedSlotAnswer.PlayOld) return PlayOldWarning;
            if (confirming == HostedSlotAnswer.Continue) return ReplaceWarning;
            string text = Question;
            if (Checking) return text + "\nChecking the hosted game...";
            if (Unavailable != null) return text + "\nIt cannot be continued: " + Unavailable;
            if (Diverged && SoloDay > 0 && HostedDay > 0)
                text += "\n" + string.Format(CultureInfo.InvariantCulture,
                    "This save was also played alone since then: day {0} here, day {1} in the hosted game.", SoloDay, HostedDay);
            return CanContinue ? text + "\n" + AccessNote : text;
        }

        // The hosted world stays on disk; only the question goes away.
        internal bool TryAbandon(out string error)
        {
            error = "";
            try { _link.Abandon(); _link.Write(_config); return true; }
            catch (Exception e)
            {
                Warn("Could not store the answer: " + e.Message);
                error = "Your answer could not be saved: " + e.Message;
                return false;
            }
        }

        private SaveContainer ReadReviewedSlot()
        {
            using var primary = PreparedSoloWorldImport.OpenPrimary(_slotPath);
            byte[] bytes;
            try { bytes = PreparedSoloWorldImport.ReadApprovedBytes(primary, _reviewedDigest); }
            catch (InvalidDataException e) { throw new InvalidDataException("This save changed. Open Continue again.", e); }
            return WorldPackExporter.ReadTrustedLocalSave(bytes);
        }

        internal SaveContainer ReadPersonal() => OwnerPersonalJournal.ForContinue(
            OwnerPersonalJournal.TryRead(OwnerPersonalJournal.PathFor(_config, HostThisGameFlow.NumberedSlot(NativeSlot), Profile, World), World),
            ReadReviewedSlot());

        internal HostThisGameLink OpenLink() =>
            new HostThisGameLink(_config, HostThisGameFlow.NumberedSlot(NativeSlot), Profile, _slotPath, _reviewedDigest);

        // An accepted new vanilla game takes the slot over, also after an ordinary Save and stop.
        internal static void AbandonForNewGame(string configRoot, int nativeSlot, int profile)
        {
            if (!HostThisGameFlow.IsNativeSoloSlot(nativeSlot)) return;
            try
            {
                var link = HostedSlotLink.Read(configRoot, HostThisGameFlow.NumberedSlot(nativeSlot), profile);
                if (link == null) return;
                link.StartOver();
                link.Write(configRoot);
            }
            catch (Exception e) { Warn("Could not close the last hosted game of this save: " + e.Message); }
        }

        private static string Digest(string path)
        {
            using (var file = PreparedSoloWorldImport.OpenPrimary(path))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
        }

        private static void Warn(string message) => Plugin.Logger?.LogWarning("[Hosted slot] " + message);
    }

    public sealed partial class CoopBehaviour
    {
        internal HostedSlotRestore OpenHostedSlotRestore(int backupIndex)
        {
            // A load which our own host or join started is not the player's choice of a slot.
            if (HostThisGameTransitionVisible || _loadingDedicatedStagedWorld || GameState.playing) return null;
            var lease = LocalInstanceSlot.ReadActiveOwnerLease();
            int slot = SaveSlots.currentSlot;
            return lease == null ? null : HostedSlotRestore.TryOpen(CoopPaths.ProfileRoot,
                UnityEngine.Application.persistentDataPath, SaveSlots.GetSlotSavePath(slot), slot, lease.Slot, backupIndex);
        }

        internal void CloseHostedSlotForNewGame()
        {
            var lease = LocalInstanceSlot.ReadActiveOwnerLease();
            if (lease != null) HostedSlotRestore.AbandonForNewGame(CoopPaths.ProfileRoot, SaveSlots.currentSlot, lease.Slot);
        }

        internal bool TryContinueHostedSlot(HostedSlotRestore restore, bool replaceDiverged, HostThisGameOptions access, out string error)
        {
            error = "The hosted game could not be started. Try again.";
            if (restore?.CanContinue != true || LocalInstanceSlot.ReadActiveOwnerLease()?.Slot != restore.Profile) return false;
            if (access == null || !access.TryOptions(out var lan)) return false;
            CancelHostThisGameForTitleAction();
            try
            {
                SaveContainer personal = restore.ReadPersonal();
                int quests = Quests.instance?.currentQuests?.Length ?? 0;
                if (quests == 0) quests = personal.quests?.Length ?? 0;
                if (!restore.OpenLink().StartLinked(restore.World, replaceDiverged, personal, quests,
                        (source, count) => HostActions.TryStartContinue(restore.Summary, access.Audience, lan, access.Passcode,
                            ownerPersonalSource: source, nativeQuestCount: count, guestsStartInHostCrew: access.GuestsStartInHostCrew),
                        EmbeddedHost)) return false;
                error = "";
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Hosted slot] Could not continue the hosted game: " + e);
                error = e.Message;
                return false;
            }
        }

        private void TickOwnerPersonalJournal()
        {
            var journal = EmbeddedHost?.SlotTarget?.Personal;
            if (journal == null || !EmbeddedOwnerPlaying || UnityEngine.Time.unscaledTime < journal.NextAt) return;
            // Not in the first minute: until then the file of the last session, or the slot, is the better copy.
            bool first = journal.NextAt == 0f;
            journal.NextAt = UnityEngine.Time.unscaledTime + OwnerPersonalRecorder.IntervalSeconds;
            if (!first) OfferOwnerPersonalJournal(journal, now: false);
        }

        private void FlushOwnerPersonalJournal()
        {
            var journal = EmbeddedHost?.SlotTarget?.Personal;
            if (journal != null && journal.NextAt != 0f && EmbeddedOwnerPlaying) OfferOwnerPersonalJournal(journal, now: true);
        }

        private static void OfferOwnerPersonalJournal(OwnerPersonalRecorder journal, bool now)
        {
            try { journal.Offer(LiveSceneSaveMerger.TryCapturePersonal(), now); }
            catch (Exception e) { Plugin.Logger?.LogWarning("[Hosted slot] Could not copy the owner's journal: " + e.Message); }
        }
    }
}
#endif
