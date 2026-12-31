using System;
using System.IO;
using System.Security.Cryptography;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // The slot this session was started from. Save and stop writes the owner's game back into it.
    internal sealed class HostedSlotTarget
    {
        internal PlayerHomeSoloPin Home { get; set; }
        internal int Slot { get; set; }                  // the number on the slot button, 1 to 6: backups and links use it
        internal int NativeSlot => HostThisGameFlow.NativeSlot(Slot); // the number in the file name, 0 to 5
        internal int Profile { get; set; }
        internal string Path { get; set; }
        internal string ConfigRoot { get; set; }
        internal string SourceDigest { get; set; }       // SHA-256 of the slot when hosting began
        internal Action<string> Publishing { get; set; } // new digest, immediately before the replacement
        internal Action Published { get; set; }          // after it
        internal string BackupPath { get; set; }         // made by this session, reused when a stop is tried again
        internal OwnerPersonalRecorder Personal { get; set; } // the owner's journal, kept until the slot is written
    }

    public sealed partial class EmbeddedHostController
    {
        internal const string ChangedSlotMessage = "This save was changed outside the hosted game. It was not overwritten.";

        // Null: a world without a slot of its own. No slot is ever written then.
        internal HostedSlotTarget SlotTarget { get; set; }

        internal void ClearSlotTargetBeforeOrdinaryStart()
        {
            // A rejected start must not detach the target of a game that is still running.
            if (!RetainsHostedWorld) SlotTarget = null;
        }

        // Called only when the confirmation opens, on the main thread. The final stop will
        // take a fresh snapshot after applying the owner's last state.
        internal bool TryCountHostedSlotLeftBehind(out int boats, out int items)
        {
            boats = items = 0;
            if (SlotTarget == null || RecoveryRequired || _menuStopInProgress || _releasing) return false;
            try
            {
                using var homeFile = HoldPlayerHomeFile(SlotTarget);
                var link = _activeOwnerLink;
                return link?.Published == true && MatchesOwnerRoute(link.Owner, link.Ticket, out var scope) &&
                    _publishedOwnerScope.Equals(scope) &&
                    _startCandidates.TryCaptureOwnerPreview(link.Owner.Candidate, out var source) &&
                    (SlotTarget.Home == null ? TryCountHostedSlotSnapshot(source, out boats, out items) :
                     TryCountQualifiedHome(source, SlotTarget.Home, out boats, out items));
            }
            catch (Exception e) { LogHostedSlot("Could not read the hosted world for the stop preview: " + e.Message); return false; }
        }

        internal static bool TryCountHostedSlotSnapshot(OwnerExportSource source, out int boats, out int items)
        {
            boats = items = 0;
            if (source?.World == null || source.Owner == Guid.Empty) return false;
            var view = OwnerExportView.Create(source.World, source.Owner);
            boats = view.LeftVessels.Count;
            items = view.LeftItems.Count;
            return true;
        }

        private static bool TryCountQualifiedHome(OwnerExportSource source, PlayerHomeSoloPin home, out int boats, out int items)
        {
            boats = items = 0;
            if (source?.World == null || source.Owner == Guid.Empty) return false;
            var view = home.OwnerView(source.World, source.Owner);
            boats = view.LeftVessels.Count; items = view.LeftItems.Count;
            return true;
        }

        private sealed class HostedSlotWrite
        {
            internal Func<AtomicSaveFile.PreparedSlot> Stage;
            internal Action<WorldDatabase> RecordStop;
        }

        private HostedSlotWrite BeginHostedSlotWrite(EmbeddedStartCandidates.Ticket candidate) =>
            BeginHostedSlotWrite(() => _startCandidates.TryCaptureOwnerExport(candidate, out var source) ? source
                : throw new InvalidOperationException("The hosted world is not ready to be written into the save."),
                LiveSceneSaveMerger.TryCaptureFromLiveScene);

        private static IDisposable HoldPlayerHomeFile(HostedSlotTarget target)
        {
            if (target.Home != null) return target.Home.OpenWitness(target.Path);
            PlayerHomeSoloPin.RequireAbsent(target.Path, target.NativeSlot);
            return null;
        }

        // Stage runs on the main thread, after the owner's last state and the continuing checkpoint are safe.
        // The same view makes the save, verifies it and tells the final checkpoint what stayed in the world.
        private HostedSlotWrite BeginHostedSlotWrite(Func<OwnerExportSource> capture, Func<LiveSceneExportOverlay> captureScene)
        {
            HostedSlotTarget target = SlotTarget;
            if (target == null) return null;
            OwnerExportView view = null;
            return new HostedSlotWrite
            {
                Stage = () =>
                {
                    // A continued world was imported in an earlier game run, so list its scene now.
                    LiveFleetSlots.Capture();
                    LiveSceneExportOverlay scene = captureScene?.Invoke();
                    OwnerExportSource source = capture();
                    if (HostCrewRecord.Read(source.World)?.OwnerPlayerId != source.Owner)
                        throw new InvalidDataException("This world has no host crew, so it cannot be written into your save.");
                    using var homeFile = HoldPlayerHomeFile(target);
                    view = target.Home?.OwnerView(source.World, source.Owner) ?? OwnerExportView.Create(source.World, source.Owner);
                    var staged = AtomicSaveFile.PreparedSlot.Stage(target.Path, keepPersonalBytes: true,
                        current => BuildVerified(target, source, view, current, scene), preserveBackup: false);
                    try
                    {
                        if (!IsCurrentBackup(target))
                            target.BackupPath = HostedSlotBackup.Create(target.ConfigRoot, target.Slot, target.Path);
                    }
                    catch { staged.Dispose(); throw; }
                    staged.HoldExternalWitness = () => HoldPlayerHomeFile(target);
                    // An absent file cannot be opened FileShare.Read. Re-check immediately
                    // before replacing the native slot, including after the link callback.
                    if (target.Home == null) staged.VerifyExternalWitness = () => PlayerHomeSoloPin.RequireAbsent(target.Path, target.NativeSlot);
                    staged.Publishing = target.Publishing;
                    staged.Published = () => FinishHostedSlotWrite(target);
                    return staged;
                },
                RecordStop = db => HostLeftBehind.Store(db, view),
            };
        }

        private static byte[] BuildVerified(HostedSlotTarget target, OwnerExportSource source, OwnerExportView view,
            byte[] current, LiveSceneExportOverlay scene)
        {
            // These are the bytes Publish compares the slot with, so nothing can slip in between.
            if (!IsSource(target, current)) throw new IOException(ChangedSlotMessage);
            byte[] save = WorldPackExporter.BuildHostedSaveWithCatalog(view, source.Owner, source.TemplateBytes, current, scene, source.Catalog);
            target.Home?.RequirePublishedItems(WorldPackExporter.ReadTrustedLocalSave(save));
            if (!HostedSlotVerifier.Matches(save, view, out string difference))
                throw new InvalidDataException("The prepared save does not match the hosted game (" + difference +
                    "). Your save was not overwritten.");
            return save;
        }

        private static bool IsSource(HostedSlotTarget target, byte[] bytes)
        {
            if (bytes == null) return false;
            using (var sha = SHA256.Create())
                return string.Equals(BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", ""), target.SourceDigest,
                    StringComparison.OrdinalIgnoreCase);
        }

        // A repeated stop must not push older backups out with copies of the same save.
        private static bool IsCurrentBackup(HostedSlotTarget target)
        {
            try { return target.BackupPath != null && IsSource(target, File.ReadAllBytes(target.BackupPath)); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return false; }
        }

        // The slot is already replaced. Nothing here may turn that into a failed stop.
        private static void FinishHostedSlotWrite(HostedSlotTarget target)
        {
            try { target.Published?.Invoke(); }
            catch (Exception e) { LogHostedSlot("The save was written, but its hosting record was not updated: " + e.Message); }
            try { target.Personal?.Delete(); }
            catch (Exception e) { LogHostedSlot("The copy of the owner's journal was not removed: " + e.Message); }
            try { HostedSlotBackup.Prune(target.ConfigRoot, target.Slot, target.BackupPath); }
            catch (Exception e) { LogHostedSlot("Old save backups were not removed: " + e.Message); }
        }

        private static void LogHostedSlot(string message)
        {
            try { Plugin.Logger?.LogWarning("[EmbeddedHost] " + message); }
            catch { }
        }
    }
}
