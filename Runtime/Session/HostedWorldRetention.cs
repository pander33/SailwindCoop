using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // Every Host makes a new world. A slot keeps its newest three. An older one is removed only when it comes from the slot's own
    // link, was written back to the save and nobody has played in it since, for example from the ordinary world list.
    internal static class HostedWorldRetention
    {
        internal const int Keep = 3;
        internal const string RemovingPrefix = ".owned-removing-";

        // Older than the newest three, in order of creation, and not needed for the question or for the friends.
        internal static IReadOnlyList<Guid> Select(HostedSlotLink link) =>
            link.CreatedWorlds.Take(Math.Max(0, link.CreatedWorlds.Count - Keep))
                .Where(id => id != link.WorldId && id != link.WrittenBackWorldId).ToList();

        // Which files the world had right after its write-back. A world without this record, or with other files now, stays.
        internal static string EndPath(string configRoot, int slot, int profile, Guid world) =>
            Path.ChangeExtension(OwnerPersonalJournal.PathFor(configRoot, slot, profile, world), ".written-back");

        // Every checkpoint replaces the manifest and every operation grows a journal file, so playing changes this.
        private static string FilesOf(string folder)
        {
            var files = new List<string> { Path.Combine(folder, "current.manifest") };
            string operations = Path.Combine(folder, "operations");
            if (Directory.Exists(operations)) files.AddRange(Directory.GetFiles(operations).OrderBy(f => f, StringComparer.Ordinal));
            var text = new StringBuilder(Convert.ToBase64String(File.ReadAllBytes(files[0])));
            foreach (var file in files.Select(f => new FileInfo(f)))
                text.Append('|').Append(file.Name).Append(':').Append(file.Length).Append(':').Append(file.LastWriteTimeUtc.Ticks);
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToString()))).Replace("-", "");
        }

        // After a confirmed write-back, when the server has released its world. Main thread, the removal itself is not.
        internal static void Start(string configRoot, int slot, int profile)
        {
            try
            {
                string root = EmbeddedLocalProfilePaths.WorldsUnder(configRoot);
                string key = Path.Combine(configRoot, "SailwindCoop", EmbeddedLocalProfilePaths.FormatSlotFileName("coop_identity.key", profile));
                var old = Prepare(configRoot, slot, profile, root);
                if (old.Count != 0) ThreadPool.QueueUserWorkItem(_ => Remove(configRoot, slot, profile, root, key, old));
            }
            catch (Exception e) { Log("Old hosted worlds were not removed: " + e.Message); }
        }

        internal static void Run(string configRoot, int slot, int profile, string privateRoot, string selectedLocalIdentityPath) =>
            Remove(configRoot, slot, profile, privateRoot, selectedLocalIdentityPath, Prepare(configRoot, slot, profile, privateRoot));

        // The link is written only here, before the worker starts: a write from the worker could collide with the next Host,
        // which holds the link from its confirmation to its start. A removed world is therefore forgotten at the next stop.
        private static IReadOnlyList<Guid> Prepare(string configRoot, int slot, int profile, string root)
        {
            var link = HostedSlotLink.Read(configRoot, slot, profile);
            if (link == null) return new Guid[0];
            if (link.State == HostedSlotState.Closed && link.WorldId == link.WrittenBackWorldId) RecordEnd(configRoot, slot, profile, root, link.WorldId);
            var old = Select(link);
            // If cleanup stopped after removing a world but before deleting its personal files,
            // the completion marker keeps the task retryable. Treat inaccessible as unknown, not absent.
            var gone = old.Where(id => IsMissing(Folder(root, id)) && IsMissing(Removing(root, id)) &&
                IsMissing(EndPath(configRoot, slot, profile, id))).ToList();
            if (gone.Count == 0) return old;
            link.Forget(gone);
            link.Write(configRoot);
            return old.Except(gone).ToList();
        }

        private static bool IsMissing(string path)
        {
            try { File.GetAttributes(path); return false; }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
        }

        // Before anybody can open the world again. Without the record the world is kept.
        private static void RecordEnd(string configRoot, int slot, int profile, string root, Guid world)
        {
            try
            {
                byte[] files = Encoding.ASCII.GetBytes(FilesOf(Folder(root, world)));
                AtomicSaveFile.Write(EndPath(configRoot, slot, profile, world), stream => stream.Write(files, 0, files.Length));
            }
            catch (Exception e) { Log("The hosted world " + world.ToString("N") + " will not be removed automatically: " + e.Message); }
        }

        private static void Remove(string configRoot, int slot, int profile, string root, string key, IReadOnlyList<Guid> old)
        {
            foreach (Guid id in old)
                try
                {
                    EmbeddedOwnedWorld.RequireUnlinkedDirectory(root, allowMissing: false);
                    string end = EndPath(configRoot, slot, profile, id);
                    string folder = Folder(root, id), removing = Removing(root, id);
                    bool interrupted = !IsMissing(removing);
                    if (interrupted) DeleteTree(removing); // interrupted last time, already checked
                    if (!IsMissing(folder))
                    {
                        if (IsMissing(end)) continue; // never written back: no save holds what was done there
                        if (!RequireOwnStoppedWorld(folder, id, key, File.ReadAllText(end))) continue; // played since
                        Directory.Move(folder, removing); // fails while anything inside is open
                        DeleteTree(removing);
                    }
                    else if (!interrupted && IsMissing(end)) continue; // no proof of completed world removal
                    OwnerPersonalJournal.Delete(OwnerPersonalJournal.PathFor(configRoot, slot, profile, id), id);
                    // The retired world's original house proof has no remaining consumer.
                    // Keep the cooperating writer lock name, and keep the end marker until all
                    // owner-file cleanup succeeds so an interrupted removal can be retried.
                    File.Delete(PlayerHomeSoloPin.HostedPinPath(configRoot, slot, profile, id));
                    File.Delete(end);
                    Log("Removed the old hosted world " + id.ToString("N") + ".");
                }
                catch (Exception e) { Log("The old hosted world " + id.ToString("N") + " was not removed: " + e.Message); }
        }

        // False when somebody has played in it since its write-back.
        private static bool RequireOwnStoppedWorld(string folder, Guid id, string key, string end)
        {
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(folder, allowMissing: false);
            using (var stopped = CheckpointWriter.OpenExistingStoppedWorld(folder))
            {
                if (!string.Equals(FilesOf(folder), end, StringComparison.Ordinal)) return false;
                stopped.ReadStoppedEmbeddedCurrent(out var world, out _, verifyTemplate: false);
                if (!string.Equals(world.WorldId, id.ToString("N"), StringComparison.Ordinal))
                    throw new InvalidDataException("The folder contains another world.");
                EmbeddedLocalOwnerPin.ReadExisting(key).RequireExistingOrigin(world);
                return true;
            }
        }

        // A link inside the folder is removed itself, never what it points at.
        internal static void DeleteTree(string directory)
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
            {
                foreach (string file in Directory.GetFiles(directory))
                {
                    if ((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, FileAttributes.Normal);
                    File.Delete(file);
                }
                foreach (string child in Directory.GetDirectories(directory)) DeleteTree(child);
            }
            Directory.Delete(directory, recursive: false);
        }

        private static string Folder(string root, Guid id) => Path.Combine(root, id.ToString("N"));
        private static string Removing(string root, Guid id) => Path.Combine(root, RemovingPrefix + id.ToString("N"));
        private static void Log(string message) => Plugin.Logger?.LogInfo("[Hosted slot] " + message);
    }
}
