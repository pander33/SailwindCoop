using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // Every Host makes a new world. A slot keeps its newest three; only worlds from its own link are ever removed.
    internal static class HostedWorldRetention
    {
        internal const int Keep = 3;
        internal const string RemovingPrefix = ".owned-removing-";

        // Older than the newest three, in order of creation, and not needed for the question or for the friends.
        internal static IReadOnlyList<Guid> Select(HostedSlotLink link) =>
            link.CreatedWorlds.Take(Math.Max(0, link.CreatedWorlds.Count - Keep))
                .Where(id => id != link.WorldId && id != link.WrittenBackWorldId).ToList();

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
            var old = Select(link);
            var gone = old.Where(id => !Directory.Exists(Folder(root, id)) && !Directory.Exists(Removing(root, id))).ToList();
            if (gone.Count == 0) return old;
            link.Forget(gone);
            link.Write(configRoot);
            return old.Except(gone).ToList();
        }

        private static void Remove(string configRoot, int slot, int profile, string root, string key, IReadOnlyList<Guid> old)
        {
            foreach (Guid id in old)
                try
                {
                    EmbeddedOwnedWorld.RequireUnlinkedDirectory(root, allowMissing: false);
                    string folder = Folder(root, id), removing = Removing(root, id);
                    if (Directory.Exists(removing)) DeleteTree(removing); // interrupted last time, already checked
                    if (Directory.Exists(folder))
                    {
                        RequireOwnStoppedWorld(folder, id, key);
                        Directory.Move(folder, removing); // fails while anything inside is open
                        DeleteTree(removing);
                    }
                    File.Delete(OwnerPersonalJournal.PathFor(configRoot, slot, profile, id));
                    Log("Removed the old hosted world " + id.ToString("N") + ".");
                }
                catch (Exception e) { Log("The old hosted world " + id.ToString("N") + " was not removed: " + e.Message); }
        }

        private static void RequireOwnStoppedWorld(string folder, Guid id, string key)
        {
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(folder, allowMissing: false);
            using (var stopped = CheckpointWriter.OpenExistingStoppedWorld(folder))
            {
                stopped.ReadStoppedEmbeddedCurrent(out var world, out _, verifyTemplate: false);
                if (!string.Equals(world.WorldId, id.ToString("N"), StringComparison.Ordinal))
                    throw new InvalidDataException("The folder contains another world.");
                EmbeddedLocalOwnerPin.ReadExisting(key).RequireExistingOrigin(world);
            }
        }

        // A link inside the folder is removed itself, never what it points at.
        private static void DeleteTree(string directory)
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
