using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // One explicit offline preparation of an already staged copy. The intent
    // describes exactly what was inspected; it isn't a capability to move,
    // start, advertise or install the copy. This owns both stopped leases.
    internal sealed class StoppedWorldPackPreparation : IDisposable
    {
        internal enum TargetShell { Dedicated = 1, Embedded = 2 }

        internal sealed class Intent
        {
            internal readonly string Source, Stage, Destination, Fingerprint;
            internal readonly TargetShell Shell;
            internal readonly Guid WorldId, OwnerPlayerId;
            internal readonly ulong WorldEpoch, OperationId;
            internal readonly long Generation;
            internal readonly Guid? PendingRecipient;

            internal Intent(string source, string stage, string destination, TargetShell shell, StoppedWorldCopyCut cut)
            {
                Source = source;
                Stage = stage;
                Destination = destination;
                Shell = shell;
                WorldId = Guid.Parse(cut.WorldId);
                OwnerPlayerId = cut.OwnerPlayerId;
                WorldEpoch = cut.WorldEpoch;
                Generation = cut.Generation;
                OperationId = cut.OperationId;
                Fingerprint = cut.Fingerprint;
                PendingRecipient = cut.PendingRecipient;
            }
        }

        private readonly object _gate = new object();
        private CheckpointWriter _source, _stage;
        private readonly StoppedWorldCopyCut.PreparedStage _verified;
        private readonly StoppedWorldPackCopy _createdCopy;
        internal Intent Preview { get; }

        private StoppedWorldPackPreparation(CheckpointWriter source, CheckpointWriter stage,
            StoppedWorldCopyCut.PreparedStage verified, Intent preview, StoppedWorldPackCopy createdCopy)
        {
            _source = source;
            _stage = stage;
            _verified = verified;
            _createdCopy = createdCopy;
            Preview = preview;
        }

        internal static StoppedWorldPackPreparation Prepare(string sourceDirectory, string stagedDirectory,
            string proposedDestination, TargetShell shell, string selectedCurrentFingerprint, string selectedLocalIdentityPath)
            => PrepareCore(sourceDirectory, stagedDirectory, proposedDestination, shell,
                selectedCurrentFingerprint, selectedLocalIdentityPath, createCopy: false);

        // Write only to an explicitly chosen empty scratch sibling. Keep the
        // two ordinary leases so the owner can still decline confirmation.
        internal static StoppedWorldPackPreparation CreateVerifiedStage(string sourceDirectory, string emptyStageDirectory,
            string proposedDestination, TargetShell shell, string selectedCurrentFingerprint, string selectedLocalIdentityPath)
            => PrepareCore(sourceDirectory, emptyStageDirectory, proposedDestination, shell,
                selectedCurrentFingerprint, selectedLocalIdentityPath, createCopy: true);

        private static StoppedWorldPackPreparation PrepareCore(string sourceDirectory, string stagedDirectory,
            string proposedDestination, TargetShell shell, string selectedCurrentFingerprint, string selectedLocalIdentityPath,
            bool createCopy)
        {
            string source = ResolveNamedDirectory(sourceDirectory);
            string stage = ResolveNamedDirectory(stagedDirectory);
            string destination = ResolveNamedDirectory(proposedDestination);
            if (shell != TargetShell.Dedicated && shell != TargetShell.Embedded)
                throw new ArgumentOutOfRangeException(nameof(shell));
            RequirePrivateLayout(source, stage, destination);

            CheckpointWriter sourceLease = null, stageLease = null;
            StoppedWorldPackCopy copy = null;
            try
            {
                sourceLease = CheckpointWriter.OpenExistingStoppedWorld(source);
                var cut = StoppedWorldCopyCut.Capture(sourceLease, selectedCurrentFingerprint, selectedLocalIdentityPath);
                if (shell == TargetShell.Embedded &&
                    !string.Equals(Path.GetFileName(destination), cut.WorldId, StringComparison.Ordinal))
                    throw new InvalidDataException("An Embedded destination must be named for the selected world UUID.");
                if (createCopy)
                {
                    copy = new StoppedWorldPackCopy(source, stage);
                    stageLease = copy.ClaimStage();
                    copy.Write(sourceLease, stageLease, cut);
                }
                else stageLease = CheckpointWriter.OpenExistingStoppedWorld(stage);

                copy?.RecheckFiles();
                var verified = cut.VerifyStage(stageLease);
                copy?.RequireExactStagedConfig(verified);
                if (shell == TargetShell.Embedded && verified.RequiresStandalonePlugins)
                    throw new InvalidDataException("This staged configuration requires server plugins and a Dedicated destination.");
                RequirePrivateLayout(source, stage, destination);
                return new StoppedWorldPackPreparation(sourceLease, stageLease, verified,
                    new Intent(source, stage, destination, shell, cut), copy);
            }
            catch
            {
                try { copy?.RemovePartialFiles(); }
                finally
                {
                    try { stageLease?.Dispose(); }
                    finally
                    {
                        try { copy?.RemoveEmptyLockAfterRelease(); }
                        finally { sourceLease?.Dispose(); }
                    }
                }
                throw;
            }
        }

        // A successful call means this exact preparation just rechecked. The
        // attempt is consumed on success or refusal. Neither directory is
        // changed, and there is no permission to publish after releasing its lease.
        internal void ConfirmPreparation(Intent confirmed)
        {
            lock (_gate)
            {
                if (_source == null || _stage == null)
                    throw new InvalidOperationException("The stopped transfer preparation ended. Prepare it again.");
                try
                {
                    if (!ReferenceEquals(Preview, confirmed))
                        throw new InvalidDataException("The exact stopped transfer preview must be confirmed again.");
                    RequirePrivateLayout(Preview.Source, Preview.Stage, Preview.Destination);
                    _createdCopy?.RecheckFiles();
                    _verified.Recheck();
                    RequirePrivateLayout(Preview.Source, Preview.Stage, Preview.Destination);
                }
                finally { Release(); }
            }
        }

        public void Dispose()
        {
            lock (_gate) Release();
        }

        private void Release()
        {
            var stage = _stage;
            var source = _source;
            _stage = null;
            _source = null;
            try { stage?.Dispose(); }
            finally { source?.Dispose(); }
        }

        private static string ResolveNamedDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Select the exact world directory.");
            // Win32 GetFullPath can silently remove a trailing dot or space,
            // so reject the nonliteral leaf before the OS canonicalizes it.
            string supplied = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(supplied) || supplied == "." || supplied == ".." ||
                supplied.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                (Path.DirectorySeparatorChar == (char)92 && (supplied.EndsWith(".", StringComparison.Ordinal) ||
                     supplied.EndsWith(" ", StringComparison.Ordinal))))
                throw new ArgumentException("A literal named world directory, not a root or a path alias, is required.");
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.IsNullOrEmpty(Path.GetDirectoryName(full)))
                throw new ArgumentException("A named world directory, not a filesystem root, is required.");
            return full;
        }

        private const string StagePrefix = CheckpointWriter.WorldPackStagePrefix;
        private static void RequirePrivateLayout(string source, string stage, string destination)
        {
            string stageName = Path.GetFileName(stage);
            string parent = Path.GetDirectoryName(destination);
            if (!stageName.StartsWith(StagePrefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(stageName.Substring(StagePrefix.Length), "N", out var stageId) ||
                stageId == Guid.Empty ||
                !string.Equals(Path.GetDirectoryName(stage), parent, EmbeddedLocalOwnerPin.PathComparison) ||
                Overlaps(source, stage) || Overlaps(source, destination) || Overlaps(stage, destination))
                throw new InvalidDataException("Select a private staged sibling and a distinct new world destination.");

            EmbeddedOwnedWorld.RequireUnlinkedDirectory(parent, allowMissing: false);
            for (var dir = new DirectoryInfo(parent); dir != null; dir = dir.Parent)
            {
                CheckpointWriter.RequireUnstagedForHosting(dir.FullName);
                CheckpointWriter.RequireNoPendingReplacement(dir.FullName);
                // Use canonical world markers rather than the startup heuristic for
                // a selected world root: arbitrary ancestors can contain unrelated
                // operations/generations directories. A failed New or incomplete
                // copy can leave the durable fence before a lock or pointer exists.
                if (Exists(Path.Combine(dir.FullName, CheckpointWriter.DurableCommandArchiveMarker)) ||
                    Exists(Path.Combine(dir.FullName, "world.lock")) ||
                    Exists(Path.Combine(dir.FullName, "current.manifest")) ||
                    Exists(Path.Combine(dir.FullName, "previous.manifest")) ||
                    Exists(Path.Combine(dir.FullName, "current.manifest.bak")) ||
                    Exists(Path.Combine(dir.FullName, "previous.manifest.bak")))
                    throw new InvalidDataException("Prepare the copy outside existing world directories.");
            }
            if (Exists(destination))
                throw new IOException("The proposed world destination already exists. Prepare a different destination explicitly.");
        }

        private static bool Overlaps(string first, string second)
        {
            first += Path.DirectorySeparatorChar;
            second += Path.DirectorySeparatorChar;
            return first.StartsWith(second, EmbeddedLocalOwnerPin.PathComparison) ||
                second.StartsWith(first, EmbeddedLocalOwnerPin.PathComparison);
        }

        private static bool Exists(string path)
        {
            try { File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }
    }
}
