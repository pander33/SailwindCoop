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
        internal int Slot { get; set; }
        internal string Path { get; set; }
        internal string ConfigRoot { get; set; }
        internal string SourceDigest { get; set; }       // SHA-256 of the slot when hosting began
        internal Action<string> Publishing { get; set; } // new digest, immediately before the replacement
        internal Action Published { get; set; }          // after it
        internal string BackupPath { get; set; }         // made by this session, reused when a stop is tried again
    }

    public sealed partial class EmbeddedHostController
    {
        internal const string ChangedSlotMessage = "This save was changed outside the hosted game. It was not overwritten.";

        // Null: a world without a slot of its own. No slot is ever written then.
        internal HostedSlotTarget SlotTarget { get; set; }

        private sealed class HostedSlotWrite
        {
            internal Func<AtomicSaveFile.PreparedSlot> Stage;
            internal Action<WorldDatabase> RecordStop;
        }

        private HostedSlotWrite BeginHostedSlotWrite(EmbeddedStartCandidates.Ticket candidate) =>
            BeginHostedSlotWrite(() => _startCandidates.TryCaptureOwnerExport(candidate, out var source) ? source
                : throw new InvalidOperationException("The hosted world is not ready to be written into the save."),
                LiveSceneSaveMerger.TryCaptureFromLiveScene);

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
                    LiveSceneExportOverlay scene = captureScene?.Invoke();
                    OwnerExportSource source = capture();
                    if (HostCrewRecord.Read(source.World)?.OwnerPlayerId != source.Owner)
                        throw new InvalidDataException("This world has no host crew, so it cannot be written into your save.");
                    view = OwnerExportView.Create(source.World, source.Owner);
                    var staged = AtomicSaveFile.PreparedSlot.Stage(target.Path, keepPersonalBytes: true,
                        current => BuildVerified(target, source, view, current, scene), preserveBackup: false);
                    try
                    {
                        if (!IsCurrentBackup(target))
                            target.BackupPath = HostedSlotBackup.Create(target.ConfigRoot, target.Slot, target.Path);
                    }
                    catch { staged.Dispose(); throw; }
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
            byte[] save = WorldPackExporter.BuildHostedSave(view, source.Owner, source.TemplateBytes, current, scene);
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
            try { HostedSlotBackup.Prune(target.ConfigRoot, target.Slot); }
            catch (Exception e) { LogHostedSlot("Old save backups were not removed: " + e.Message); }
        }

        private static void LogHostedSlot(string message)
        {
            try { Plugin.Logger?.LogWarning("[EmbeddedHost] " + message); }
            catch { }
        }
    }
}
