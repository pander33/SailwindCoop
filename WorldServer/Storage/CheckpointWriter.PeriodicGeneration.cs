using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace SailwindCoop.WorldServer
{
    public sealed partial class CheckpointWriter
    {
        // At most one failed attempt per active writer. No on-disk tag and no startup scavenging:
        // a writer that did not create an unpublished directory is never allowed to erase it.
        private PeriodicGeneration _unpublishedPeriodic;

        private sealed class PeriodicGeneration
        {
            internal readonly long Baseline;
            internal readonly byte[] Primary;
            internal long Generation;
            private string _dir, _sidecars, _interrupted;
            private readonly StringComparer _paths = Path.DirectorySeparatorChar == '\\' ?
                StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            private Dictionary<string, byte[]> _written;
            private Dictionary<string, string> _digests;

            internal PeriodicGeneration(long baseline, byte[] primary)
            {
                Baseline = baseline; Primary = primary;
                _written = new Dictionary<string, byte[]>(_paths);
            }

            internal void Claim(string parent, long generation)
            {
                if (!IsOrdinaryDirectory(parent)) throw new IOException("Periodic generations require a regular checkpoint directory.");
                string dest = Path.Combine(parent, generation.ToString("D6", CultureInfo.InvariantCulture));
                string claim = Path.Combine(parent, ".periodic-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(claim);
                try { Directory.Move(claim, dest); } // no replacement; cannot adopt an existing numeric directory
                catch { try { Directory.Delete(claim, recursive: false); } catch { } throw; }
                _dir = dest; _sidecars = Path.Combine(dest, "sidecars"); Generation = generation;
            }

            internal void Write(string path, byte[] bytes)
            {
                // Older ordinary projections may resolve to the same sanitized name.
                bool ours = _written.ContainsKey(path);
                using var output = new FileStream(path, ours ? FileMode.Truncate : FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
                _written[path] = bytes;
                _interrupted = path;
                output.Write(bytes, 0, bytes.Length);
                output.Flush(true);
                _interrupted = null;
            }

            // Healthy saves incur no extra content hashing. A failing writer retains only hashes,
            // not a detached copy of the live world while it waits for the next checkpoint.
            internal void Seal()
            {
                _digests = new Dictionary<string, string>(_paths);
                foreach (var p in _written)
                {
                    int length = p.Value.Length;
                    if (p.Key == _interrupted)
                    {
                        // A failed FileMode.CreateNew write can leave a short prefix. Its digest is
                        // derived from our own input, not from arbitrary files found in the directory.
                        try
                        {
                            long size = new FileInfo(p.Key).Length;
                            if (size >= 0 && size < length) length = (int)size;
                        }
                        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
                    }
                    using var hash = SHA256.Create();
                    _digests[p.Key] = IdentityCrypto.ToHex(hash.ComputeHash(p.Value, 0, length));
                }
                _written = null;
            }

            private bool OwnedFile(string path)
            {
                if (!_digests.TryGetValue(path, out string expected) || !IsRegularCheckpointEntry(path)) return false;
                using var input = File.OpenRead(path);
                using var hash = SHA256.Create();
                return string.Equals(IdentityCrypto.ToHex(hash.ComputeHash(input)), expected, StringComparison.Ordinal);
            }

            private bool RecoveryPointersExcludeCandidate(CheckpointWriter writer)
            {
                if (!writer.CurrentPointerStillMatches(Primary)) return false;
                foreach (string pointer in new[] { writer._currentManifestPath, writer._currentManifestPath + ".bak",
                    writer._previousManifestPath, writer._previousManifestPath + ".bak" })
                {
                    try { File.GetAttributes(pointer); }
                    catch (FileNotFoundException) { continue; }
                    catch (DirectoryNotFoundException) { continue; }
                    if (!IsRegularCheckpointEntry(pointer) || !TryReadManifestFile(pointer, out var m) ||
                        m.Generation == Generation) return false;
                }
                return true;
            }

            internal bool TryDiscard(CheckpointWriter writer)
            {
                if (writer._lockStream?.CanWrite != true) return false;
                try
                {
                    if (!IsOrdinaryDirectory(writer._generationsDir)) return false;
                    try { File.GetAttributes(_dir); }
                    // Even an operator-removed directory must not have its number reused
                    // while a recovery pointer still names that generation.
                    catch (FileNotFoundException) { return RecoveryPointersExcludeCandidate(writer); }
                    catch (DirectoryNotFoundException) { return RecoveryPointersExcludeCandidate(writer); }
                    if (!IsOrdinaryDirectory(_dir)) return false;
                    var entries = new List<string>();
                    bool hasSidecars = false;
                    foreach (string path in Directory.GetFileSystemEntries(_dir))
                    {
                        if (!_paths.Equals(path, _sidecars)) { entries.Add(path); continue; }
                        if (!IsOrdinaryDirectory(path)) return false;
                        hasSidecars = true;
                        entries.AddRange(Directory.GetFileSystemEntries(path));
                    }
                    if (entries.Count != _digests.Count || !entries.All(OwnedFile)) return false;
                    if (!RecoveryPointersExcludeCandidate(writer)) return false;
                    // Never recurse, even into a verified tree: newly appeared foreign entries
                    // make the empty-directory removals fail rather than being erased.
                    foreach (string file in entries)
                    {
                        if (!IsOrdinaryDirectory(_dir) || hasSidecars && !IsOrdinaryDirectory(_sidecars) || !OwnedFile(file)) return false;
                        File.Delete(file);
                        _digests.Remove(file); // retry safely after a later locked file or interrupted removal
                    }
                    if (hasSidecars) Directory.Delete(_sidecars, recursive: false);
                    Directory.Delete(_dir, recursive: false);
                    return true;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return false; }
            }
        }
    }
}
