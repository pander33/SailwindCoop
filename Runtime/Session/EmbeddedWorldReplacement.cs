using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // Called with the live world lock held. Stage a complete checkpoint first.
    // Keep old artifacts recoverable rather than deleting the only checkpoint.
    internal sealed class EmbeddedWorldReplacement
    {
        private static readonly string[] Artifacts =
        {
            "generations", "operations", "template.save", "template.save.bak", CheckpointWriter.Pro6TemplateName,
            "previous.manifest", "previous.manifest.bak",
            "current.manifest", "current.manifest.bak",
            "server.config.json", "server.config.json.bak",
        };

        private readonly string _worldDir;
        private readonly string _markerToken;
        private readonly string _marker;
        private ulong _priorEpoch;
        private bool _markerWritten;
        private readonly List<string> _prior = new List<string>();
        private readonly List<string> _installed = new List<string>();
        private bool _installedAll;
        private bool _keep;

        internal string Candidate { get; }
        internal string RecoveryDirectory { get; }

        internal EmbeddedWorldReplacement(string worldDir)
        {
            _worldDir = Path.GetFullPath(worldDir);
            string id = Guid.NewGuid().ToString("N");
            _markerToken = id;
            _marker = Path.Combine(_worldDir, CheckpointWriter.PendingReplacementMarker);
            Candidate = Path.Combine(_worldDir, ".replacement-" + id);
            RecoveryDirectory = Path.Combine(_worldDir, ".prior-world-" + id);
            Directory.CreateDirectory(Candidate);
        }

        internal static ulong NextEpoch(string worldDir, CheckpointWriter live)
        {
            CheckpointWriter.RequireNoPendingReplacement(worldDir);
            if (live.TryLoadLatestValid(out WorldDatabase previous, out _, out _))
                return AdvanceEpoch(previous.WorldEpoch);

            foreach (string name in new[] { "current.manifest", "current.manifest.bak", "previous.manifest", "previous.manifest.bak" })
                if (File.Exists(Path.Combine(worldDir, name)))
                    throw new InvalidDataException("Cannot replace this world: its previous epoch could not be read.");
            foreach (string dirName in new[] { "generations", "operations" })
            {
                string dir = Path.Combine(worldDir, dirName);
                if (!Directory.Exists(dir)) continue;
                using (var files = Directory.EnumerateFileSystemEntries(dir).GetEnumerator())
                    if (files.MoveNext())
                        throw new InvalidDataException("Cannot replace this world: existing artifacts do not have a readable epoch.");
            }
            if (Directory.GetDirectories(worldDir, ".prior-world-*", SearchOption.TopDirectoryOnly).Length > 0)
                throw new InvalidDataException("Cannot replace this world: recovery backups exist without a readable live epoch.");
            return 1UL;
        }

        internal static ulong AdvanceEpoch(ulong previous)
            => checked(previous + 1UL);

        internal void PrepareConfig(ServerConfig config)
        {
            string primary = Path.Combine(Candidate, "server.config.json");
            foreach (string name in new[] { "server.config.json", "server.config.json.bak" })
            {
                string live = Path.Combine(_worldDir, name);
                if (File.Exists(live)) File.Copy(live, Path.Combine(Candidate, name));
            }
            config.Save(primary);
        }

        internal void Install(ulong epoch)
        {
            if (epoch == 0UL || !Verified(Candidate, epoch))
                throw new InvalidDataException("The replacement world could not be verified.");

            _priorEpoch = epoch - 1UL;
            Directory.CreateDirectory(RecoveryDirectory);
            // Never mutate live artifacts until the durable marker can stop a
            // restart from accidentally bootstrapping a blank world mid-switch.
            using (var stream = new FileStream(_marker, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                byte[] bytes = Encoding.ASCII.GetBytes(_markerToken);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
                _markerWritten = true;
            }
            foreach (string name in Artifacts)
                if (MoveIfPresent(_worldDir, RecoveryDirectory, name))
                    _prior.Add(name);
            foreach (string name in Artifacts)
                if (MoveIfPresent(Candidate, _worldDir, name))
                    _installed.Add(name);
            _installedAll = true;
        }

        internal void Complete(ulong epoch)
        {
            if (epoch != AdvanceEpoch(_priorEpoch) || !Verified(_worldDir, epoch))
                throw new InvalidDataException("Could not verify the installed world epoch.");
            ClearMarker();
            _keep = true;
        }

        internal void RollBack(CheckpointWriter alreadyLocked)
        {
            if (_keep || !_markerWritten) return;
            CheckpointWriter reacquired = null;
            try
            {
                if (alreadyLocked == null)
                {
                    reacquired = new CheckpointWriter(_worldDir);
                    reacquired.AcquireWorldLockForReplacementRollback(_markerToken);
                }
                RequireOwnMarker();
                RestoreArtifacts();
                bool restored = _priorEpoch != 0UL
                    ? Verified(_worldDir, _priorEpoch)
                    : !CheckpointWriter.TryLoadLatestValidReadOnly(_worldDir, out _, out _, out _);
                if (!restored)
                    throw new InvalidDataException("Could not verify the restored world epoch.");
                ClearMarker();
            }
            finally
            {
                reacquired?.Dispose();
            }
        }

        private void RequireOwnMarker()
        {
            if (!string.Equals(File.ReadAllText(_marker), _markerToken, StringComparison.Ordinal))
                throw new InvalidDataException("Replacement marker no longer matches.");
        }

        private void ClearMarker()
        {
            RequireOwnMarker();
            File.Delete(_marker);
            _markerWritten = false;
        }

        private static bool Verified(string worldDir, ulong epoch)
            => CheckpointWriter.TryLoadLatestValidReadOnly(worldDir, out WorldDatabase state, out _, out GenerationManifest manifest) &&
                state.WorldEpoch == epoch &&
                string.Equals(CheckpointWriter.ComputeSha256Hex(File.ReadAllBytes(CheckpointWriter.TemplatePath(worldDir))),
                    manifest.TemplateSha256, StringComparison.OrdinalIgnoreCase);

        private void RestoreArtifacts()
        {
            // Host startup can create an operations directory or new pointer backups.
            // In a completed switch these also belong to the candidate, not the old world.
            IEnumerable<string> installed = _installedAll ? Artifacts : _installed;
            foreach (string name in installed)
            {
                if (!Exists(_worldDir, name)) continue;
                if (Exists(Candidate, name))
                {
                    string extra = Path.Combine(Candidate, ".failed-startup");
                    Directory.CreateDirectory(extra);
                    MoveIfPresent(_worldDir, extra, name);
                }
                else
                {
                    MoveIfPresent(_worldDir, Candidate, name);
                }
            }
            for (int i = _prior.Count - 1; i >= 0; i--)
                MoveIfPresent(RecoveryDirectory, _worldDir, _prior[i]);
        }

        private static bool Exists(string dir, string name)
        {
            string path = Path.Combine(dir, name);
            return File.Exists(path) || Directory.Exists(path);
        }

        private static bool MoveIfPresent(string source, string destination, string name)
        {
            string from = Path.Combine(source, name);
            string to = Path.Combine(destination, name);
            if (Directory.Exists(from)) Directory.Move(from, to);
            else if (File.Exists(from)) File.Move(from, to);
            else return false;
            return true;
        }
    }
}
