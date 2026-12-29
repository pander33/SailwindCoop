using System;
using System.IO;
using System.Linq;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;

[BepInEx.BepInPlugin("smoke.staged", "Staged", "1.0.0")]
[BepInEx.BepInDependency("smoke.required", "1.1.0")]
[BepInEx.BepInDependency("smoke.optional", BepInEx.BepInDependency.DependencyFlags.SoftDependency)]
internal sealed class StagedPluginMetadataFixture { }

internal static partial class Program
{
    /// <summary>A Sailwind Mod Synchronizer pack: on launch it restores the DLLs of its mods and removes foreign ones from their folders.</summary>
    private sealed class ManagedPack
    {
        public readonly string Root, Plugins, Overrides, Staged;
        public ManagedPack(string workRoot)
        {
            Root = Path.Combine(workRoot, "pack-" + Guid.NewGuid().ToString("N"));
            string bepInEx = Path.Combine(Root, "instance", "BepInEx");
            Plugins = Path.Combine(bepInEx, "plugins");
            Overrides = ManagedModOverrides.RootUnder(Path.Combine(bepInEx, "cache"));
            Staged = Path.Combine(Root, "staged");
            Directory.CreateDirectory(Plugins);
            File.WriteAllText(Path.Combine(Root, "modpack.json"), "{}");
            Launch("v1");
            Put("Herald/content.json", "v1");
            Put("Herald/player.json", "mine");
        }
        public void Put(string path, string text)
        {
            string file = Path.Combine(Plugins, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, text);
        }
        public string Get(string path)
        {
            string file = Path.Combine(Plugins, path);
            return File.Exists(file) ? File.ReadAllText(file) : null;
        }
        public void Launch(string version)
        {
            foreach (string dll in new[] { "Herald/Herald.dll", "Herald/Old.dll" }) Put(dll, version + dll);
            File.Delete(Path.Combine(Plugins, "Herald/New.dll"));
        }
        public void Disable()
        {
            foreach (string dll in Directory.GetFiles(Path.Combine(Plugins, "Herald"), "*.dll")) File.Delete(dll);
        }
        public void UpdateFromServer(string version)
        {
            Directory.CreateDirectory(Staged);
            foreach (string name in new[] { "Herald.dll", "New.dll", "content.json" })
                File.WriteAllText(Path.Combine(Staged, name), version + name);
            string target = Path.Combine(Plugins, "Herald");
            var prepared = ManagedModOverrides.Prepare(Overrides, Plugins, target, target, Staged);
            Directory.Delete(target, true);
            Directory.Move(Staged, target);
            Put("Herald/player.json", "mine");
            ManagedModOverrides.Publish(prepared);
        }
        public int Start() => ManagedModOverrides.Apply(Overrides, Plugins, null);
        public bool Has(string version) =>
            Get("Herald/Herald.dll") == version + "Herald.dll" && Get("Herald/New.dll") == version + "New.dll" &&
            Get("Herald/content.json") == version + "content.json" && Get("Herald/Old.dll") == null &&
            Get("Herald/player.json") == "mine";
    }

    private sealed class ProfileFixture
    {
        internal readonly string Game, Bep, Config, Target;

        internal ProfileFixture(string root)
        {
            Game = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Bep = Path.Combine(Game, "BepInEx");
            Config = Path.Combine(Bep, "config");
            Target = Path.Combine(Game, "profile");
        }

        internal void Put(string name, string value)
        {
            string path = Path.Combine(Config, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, value);
        }

        internal string Read(string name) => File.ReadAllText(Path.Combine(Target, name));
        internal string Resolve() => CoopPaths.Resolve(Game, Bep, Config, Target);
    }

    private static void RunManagedModTests(string workRoot)
    {
        Test("Managed mod cache preserves stored files when its index is newer or damaged", () =>
        {
            foreach (string bad in new[] { "SailwindCoop mod overrides 2\nfuture rows", "SailwindCoop mod overrides 1\nMOD\tHerald\tHerald\nFILE\ttruncated", "SailwindCoop mod overrides 1\nMOD\tHerald\tHerald\n" })
            {
                var pack = new ManagedPack(workRoot);
                pack.UpdateFromServer("A");
                string index = Path.Combine(pack.Overrides, "index.tsv"), good = File.ReadAllText(index);
                string[] files = Directory.GetFiles(Path.Combine(pack.Overrides, "files"));
                Assert(files.Length > 0, "seed stored files");
                File.WriteAllText(index, bad);
                pack.Launch("v1");
                Assert(pack.Start() == 0 && File.ReadAllText(index) == bad && files.All(File.Exists), "keep the unrecognized index and its referenced files");
                Assert(pack.Get("Herald/Herald.dll") == "v1Herald/Herald.dll", "no change to installed mod");
                File.WriteAllText(index, good);
                Assert(pack.Start() == 1 && pack.Has("A"), "an understood index again restores the server version");
            }
        });
        Test("Managed mod cache rejects impossible absent pairs and empty paths", () =>
        {
            foreach (string damagedRow in new[] { "both absent", "empty target", "empty replace", "empty file" })
            {
                var pack = new ManagedPack(workRoot);
                pack.UpdateFromServer("A");
                string index = Path.Combine(pack.Overrides, "index.tsv"), good = File.ReadAllText(index);
                string[] files = Directory.GetFiles(Path.Combine(pack.Overrides, "files"));
                string dll = File.ReadAllLines(index).Single(row => row.StartsWith("FILE\tHerald/Herald.dll\t", StringComparison.Ordinal));
                string bad = damagedRow == "both absent" ? good.Replace(dll, "FILE\tHerald/Herald.dll\t-\t-")
                    : damagedRow == "empty target" ? good.Replace("MOD\tHerald\tHerald", "MOD\t\tHerald")
                    : damagedRow == "empty replace" ? good.Replace("MOD\tHerald\tHerald", "MOD\tHerald\t")
                    : good.Replace(dll, dll.Replace("Herald/Herald.dll", ""));
                Assert(bad != good, damagedRow + ": damaged fixture");
                File.WriteAllText(index, bad);
                pack.Launch("v1");
                Assert(pack.Start() == 0 && File.ReadAllText(index) == bad && files.Length > 0 && files.All(File.Exists),
                    damagedRow + ": preserve an index with invalid rows and all its files");
                Assert(pack.Get("Herald/Herald.dll") == "v1Herald/Herald.dll" && pack.Get("Herald/player.json") == "mine" &&
                    pack.Get("Herald/Old.dll") == "v1Herald/Old.dll" && pack.Get("Herald/New.dll") == null,
                    damagedRow + ": leave the installed files alone");
                Directory.CreateDirectory(pack.Staged);
                File.WriteAllText(Path.Combine(pack.Staged, "Herald.dll"), "B");
                string target = Path.Combine(pack.Plugins, "Herald");
                Assert(ManagedModOverrides.TryPrepare(pack.Overrides, pack.Plugins, target, target, pack.Staged, null) == null,
                    damagedRow + ": cannot prepare over an invalid index");
                File.WriteAllText(index, good);
                Assert(pack.Start() == 1 && pack.Has("A"), damagedRow + ": a valid index still restores added and removed DLLs");
            }
        });
        Test("Managed mod cache distinguishes an unreadable index from a missing one", () =>
        {
            var pack = new ManagedPack(workRoot);
            pack.UpdateFromServer("A");
            string index = Path.Combine(pack.Overrides, "index.tsv");
            string[] files = Directory.GetFiles(Path.Combine(pack.Overrides, "files"));
            File.Move(index, index + ".saved");
            Directory.CreateDirectory(index);
            pack.Launch("v1");
            Assert(pack.Start() == 0 && files.Length > 0 && files.All(File.Exists), "do not prune when the index cannot be opened");
            Directory.Delete(index);
            File.Move(index + ".saved", index);
            Assert(pack.Start() == 1 && pack.Has("A"), "original index can restore the retained files");
        });
        Test("Managed mod cache cannot publish over a replaced unreadable index", () =>
        {
            var pack = new ManagedPack(workRoot);
            pack.UpdateFromServer("A");
            Directory.CreateDirectory(pack.Staged);
            File.WriteAllText(Path.Combine(pack.Staged, "Herald.dll"), "B");
            string target = Path.Combine(pack.Plugins, "Herald"), index = Path.Combine(pack.Overrides, "index.tsv");
            var prepared = ManagedModOverrides.Prepare(pack.Overrides, pack.Plugins, target, target, pack.Staged);
            string bad = "SailwindCoop mod overrides 2\nfuture rows";
            File.WriteAllText(index, bad);
            ManagedModOverrides.TryPublish(prepared, null);
            Assert(File.ReadAllText(index) == bad, "publish must not overwrite an unknown index");
            Assert(ManagedModOverrides.TryPrepare(pack.Overrides, pack.Plugins, target, target, pack.Staged, null) == null, "cannot prepare against an unknown index");
        });
        Test("A server's mod version survives the launch of a mod manager that restores its own files", () =>
        {
            var pack = new ManagedPack(workRoot);
            Assert(ManagedModOverrides.IsRestoringProfile(Path.Combine(pack.Root, "instance", "BepInEx")) &&
                   !ManagedModOverrides.IsRestoringProfile(Path.Combine(workRoot, "Sailwind", "BepInEx")), "profile detection");
            Assert(pack.Start() == 0, "nothing to restore without an update");
            pack.UpdateFromServer("A");
            Assert(pack.Start() == 0 && pack.Has("A"), "an untouched update needs no work");
            for (int launch = 0; launch < 2; launch++)
            {
                pack.Launch("v1");
                Assert(pack.Start() == 1 && pack.Has("A"), "the server's version must return on every launch");
            }
        });
        Test("Another server's version replaces the kept one and still recognizes the manager's files", () =>
        {
            var pack = new ManagedPack(workRoot);
            pack.UpdateFromServer("A");
            pack.UpdateFromServer("B");
            pack.Launch("v1");
            Assert(pack.Start() == 1 && pack.Has("B"), "the last joined server decides");
            Assert(Directory.GetFiles(Path.Combine(pack.Overrides, "files")).Length == 3, "files of the previous server must be removed");
        });
        Test("A version chosen in the mod manager wins over the kept server version", () =>
        {
            var pack = new ManagedPack(workRoot);
            pack.UpdateFromServer("A");
            pack.Launch("v2");
            Assert(pack.Start() == 0 && pack.Get("Herald/Herald.dll") == "v2Herald/Herald.dll", "the new version must stay");
            pack.Launch("v1");
            Assert(pack.Start() == 0 && pack.Get("Herald/Herald.dll") == "v1Herald/Herald.dll", "a dropped override must not come back");
        });
        Test("A mod disabled in the mod manager stays disabled and gets the server version when enabled again", () =>
        {
            var pack = new ManagedPack(workRoot);
            pack.UpdateFromServer("A");
            pack.Disable();
            Assert(pack.Start() == 0 && pack.Get("Herald/Herald.dll") == null && pack.Get("Herald/New.dll") == null, "must not be revived");
            pack.Launch("v1");
            Assert(pack.Start() == 1 && pack.Has("A"), "enabled again");
        });
        Test("Every mod of one server update survives the launch, not only the first one", () =>
        {
            var pack = new ManagedPack(workRoot);
            var prepared = new System.Collections.Generic.List<ManagedModOverrides.Prepared>();
            foreach (string mod in new[] { "One", "Two" })
            {
                pack.Put(mod + "/" + mod + ".dll", "v1");
                string staged = Path.Combine(pack.Root, "staged-" + mod), target = Path.Combine(pack.Plugins, mod);
                Directory.CreateDirectory(staged);
                File.WriteAllText(Path.Combine(staged, mod + ".dll"), "server" + mod);
                prepared.Add(ManagedModOverrides.Prepare(pack.Overrides, pack.Plugins, target, target, staged));
            }
            foreach (var one in prepared) ManagedModOverrides.Publish(one);
            Assert(pack.Start() == 2 && pack.Get("One/One.dll") == "serverOne" && pack.Get("Two/Two.dll") == "serverTwo", "both mods must be restored");
        });
        Test("A disabled mod stays disabled when the server ships its DLL under another path", () =>
        {
            var pack = new ManagedPack(workRoot);
            pack.Put("Lone.dll", "v1");
            Directory.CreateDirectory(pack.Staged);
            File.WriteAllText(Path.Combine(pack.Staged, "Lone.dll"), "server");
            string loose = Path.Combine(pack.Plugins, "Lone.dll");
            ManagedModOverrides.Publish(ManagedModOverrides.Prepare(pack.Overrides, pack.Plugins, loose, Path.Combine(pack.Plugins, "Lone"), pack.Staged));
            File.Delete(loose);
            Assert(pack.Start() == 0 && pack.Get("Lone/Lone.dll") == null, "must not be revived");
            pack.Put("Lone.dll", "v1");
            Assert(pack.Start() == 1 && pack.Get("Lone/Lone.dll") == "server" && pack.Get("Lone.dll") == null, "enabled again");
        });
        Test("A damaged kept file leaves the mod manager's files untouched", () =>
        {
            var pack = new ManagedPack(workRoot);
            pack.UpdateFromServer("A");
            foreach (string file in Directory.GetFiles(Path.Combine(pack.Overrides, "files"))) File.WriteAllText(file, "broken");
            pack.Launch("v1");
            Assert(pack.Start() == 0 && pack.Get("Herald/Herald.dll") == "v1Herald/Herald.dll" && pack.Get("Herald/New.dll") == null, "partial restore");
            File.WriteAllText(Path.Combine(pack.Overrides, "index.tsv"), "SailwindCoop mod overrides 1\nMOD\tHerald\tHerald\nFILE\t../../escape.dll\t-\t-\n");
            Assert(pack.Start() == 0 && !File.Exists(Path.Combine(pack.Root, "escape.dll")), "path outside plugins");
        });
        Test("Personal files are shared between mod packs, except in a pack that already has a character", () =>
        {
            string game = Path.Combine(workRoot, "profile-game"), pack = Path.Combine(workRoot, "profile-pack", "BepInEx");
            string own = Path.Combine(game, "BepInEx", "config"), config = Path.Combine(pack, "config");
            Directory.CreateDirectory(game);
            Directory.CreateDirectory(Path.Combine(config, "SailwindCoop"));
            Assert(CoopPaths.Resolve(game, Path.Combine(game, "BepInEx"), own) == own, "an ordinary installation must not change");
            Assert(CoopPaths.Resolve(game, pack, config) == own && !Directory.GetFiles(Path.Combine(own, "SailwindCoop")).Any(), "a new pack uses the game folder");
            File.WriteAllText(Path.Combine(config, "SailwindCoop", "coop_identity.key"), "key");
            Assert(CoopPaths.Resolve(game, pack, config) == config, "an existing character must stay");
            File.Delete(Path.Combine(config, "SailwindCoop", "coop_identity.key"));
            Directory.CreateDirectory(Path.Combine(config, "SailwindCoop", "embedded-worlds", "world"));
            Assert(CoopPaths.Resolve(game, pack, config) == config, "hosted worlds must stay reachable");
            Directory.Delete(Path.Combine(config, "SailwindCoop", "embedded-worlds"), true);
            Directory.CreateDirectory(Path.Combine(config, "SailwindCoop", ".coop-reset-0"));
            Assert(CoopPaths.Resolve(game, pack, config) == config, "a reset character must not turn into the shared one");
            Directory.Delete(Path.Combine(config, "SailwindCoop", ".coop-reset-0"));
            string key = Path.Combine(own, "SailwindCoop", "coop_identity.key");
            File.WriteAllText(key, "shared");
            // A folder that cannot be written right now must not start a second character in the pack.
            CoopPaths.ProbeWrite = _ => throw new IOException("locked");
            try
            {
                Assert(CoopPaths.Resolve(game, pack, config) == own, "a write failure must not split the profile");
                File.Delete(key);
                Assert(CoopPaths.Resolve(game, pack, config) == config, "a read-only game folder without a profile falls back to the pack");
            }
            finally { CoopPaths.ProbeWrite = null; }
        });
        Test("Hosted Solo keeps its real activation proof and owner path, with a personal backup after a wipe", () =>
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT ||
                new DriveInfo(Path.GetPathRoot(workRoot)).DriveFormat != "NTFS") return;
            // The .NET 4.6 stopped-world backup needs room for its generation and sidecar suffixes.
            string game = Path.Combine(Path.GetTempPath(), "sw-" + Guid.NewGuid().ToString("N").Substring(0, 16));
            Directory.CreateDirectory(game);
            try { WithVanillaSaveTypes((plugin, save) =>
            {
                string bep = Path.Combine(game, "BepInEx");
                var f = new M5SoloFixture(plugin, save, bep);
                var cut = M5SoloMakeDeliveryStage(f);
                using (var delivery = M5SoloPrepareActivation(f, cut)) f.Deliver(delivery);
                using (var activation = M5SoloPrepareActivation(f, cut))
                    Assert(M5SoloActivate(f, activation) == "Activated", "real Solo activation");
                string target = Path.Combine(workRoot, "host-backup");
                string key = Path.Combine(target, "SailwindCoop", Path.GetFileName(f.Key));
                string pack = Path.Combine(workRoot, "fresh-pack", "BepInEx");
                File.WriteAllText(Path.Combine(f.ConfigPath, "SailwindCoop.hosts.txt"), "crew");
                string Resolve() => CoopPaths.Resolve(game, bep, f.ConfigPath, target);
                Assert(Resolve() == f.ConfigPath && Resolve() == f.ConfigPath &&
                    CoopPaths.Resolve(game, pack, Path.Combine(pack, "config"), target) == f.ConfigPath,
                    "the presence of a backup must not divert manual or new pack starts");
                using (var activation = M5SoloPrepareActivation(f, cut))
                    Assert(M5SoloActivate(f, activation) == "AlreadyActive", "lost reply still reconciles");
                using (var owner = M5SoloOpenOrdinaryOwner(f, M5SoloPrepareOrdinaryOwner(f, cut)))
                    Assert(M5SoloFinalizeOwner(owner) > 1, "ordinary Continue must open and save the pinned world");
                f.AssertOriginals();
                Assert(!Directory.Exists(Path.Combine(target, "SailwindCoop", "embedded-worlds")) &&
                    File.ReadAllText(Path.Combine(target, "SailwindCoop.hosts.txt")) == "crew", "only personal files travel");
                Directory.Delete(bep, true);
                Assert(Resolve() == target && File.ReadAllBytes(key).SequenceEqual(f.Initial[f.Key]) &&
                    File.ReadAllBytes(key + ".bak").SequenceEqual(f.Initial[f.Key + ".bak"]), "original owner key survives reinstall");
            }); }
            finally { Directory.Delete(game, true); }
        });
        Test("World Pack fences, interrupted Solo imports and host links retain their local owner", () =>
        {
            foreach (string marker in new[] { "worlds/w/.world-pack-activated", "SailwindCoop/worlds/w/current.manifest",
                "SailwindCoop/embedded-worlds/w/.world-pack-activation-pending", "solo-import-staging/.world-pack-stage-x/.world-pack-solo-import",
                "SailwindCoop/.world-pack-staged", ".world-pack-activated", "SailwindCoop/host-links/slot1-p0.json" })
            {
                var p = new ProfileFixture(workRoot);
                p.Put(marker, "proof");
                p.Put("SailwindCoop/coop_identity.key", "original");
                Assert(p.Resolve() == p.Config && p.Read("SailwindCoop/coop_identity.key") == "original" &&
                    !File.Exists(Path.Combine(p.Target, marker)), marker);
                p.Put("SailwindCoop/coop_identity.key", "changed");
                Assert(p.Resolve() == p.Config && p.Read("SailwindCoop/coop_identity.key") == "original", "never replace another identity");
            }
        });
        Test("Dedicated-only player migrates all personal files, preserves preferences and survives BepInEx removal", () =>
        {
            var p = new ProfileFixture(workRoot);
            string[] files = { "SailwindCoop.hosts.txt", "SailwindCoop.hosts.txt.bak", "SailwindCoop/coop_identity.key",
                "SailwindCoop/coop_identity.2.key.bak", "SailwindCoop/server_identity.key", "SailwindCoop/server_identity.2.key.bak",
                "SailwindCoop/known_servers.2.txt", "SailwindCoop/known_servers.txt.bak",
                "SailwindCoop/player-identity.txt", "SailwindCoop/player-name.2.txt", "SailwindCoop/outfits.txt",
                "SailwindCoop/voice_peers.txt", "SailwindCoop/selected_avatar.txt", "SailwindCoop/selected_avatar.2.txt",
                "SailwindCoop/.coop-reset-123/coop_identity.5.key" };
            foreach (string file in files) p.Put(file, file);
            p.Put("SailwindCoop/other.cfg", "private");
            Directory.CreateDirectory(Path.Combine(p.Config, "SailwindCoop", "embedded-worlds"));
            Assert(p.Resolve() == p.Target && !File.Exists(Path.Combine(p.Target, "SailwindCoop/other.cfg")), "only the personal inventory");
            foreach (string file in files)
                Assert(p.Read(file) == file && File.ReadAllText(Path.Combine(p.Config, file)) == file, file);
            File.WriteAllText(Path.Combine(p.Target, "SailwindCoop.hosts.txt"), "newer");
            Assert(p.Resolve() == p.Target && p.Read("SailwindCoop.hosts.txt") == "newer", "no stale replay");
            Directory.Delete(p.Bep, true);
            Assert(p.Resolve() == p.Target && p.Read(files[2]) == files[2], "same key after a wipe");
        });
        Test("New installs, bookmarks, preferences and reset-only profiles choose persistent storage", () =>
        {
            var fresh = new ProfileFixture(workRoot);
            Assert(fresh.Resolve() == fresh.Target && !Directory.Exists(fresh.Bep), "new install never creates a local profile");
            fresh.Put("SailwindCoop.hosts.txt", "legacy");
            Assert(fresh.Resolve() == fresh.Target && fresh.Read("SailwindCoop.hosts.txt") == "legacy", "empty destination");
            File.WriteAllText(Path.Combine(fresh.Target, "SailwindCoop.hosts.txt"), "newer");
            fresh.Put("SailwindCoop/coop_identity.key", "owner");
            Assert(fresh.Resolve() == fresh.Target && fresh.Read("SailwindCoop.hosts.txt") == "newer" &&
                fresh.Read("SailwindCoop/coop_identity.key") == "owner", "recover the login without replacing newer bookmarks");
            foreach (string file in new[] { "SailwindCoop.hosts.txt", "SailwindCoop/voice_peers.txt", "SailwindCoop/known_servers.txt",
                "SailwindCoop/selected_avatar.txt", "SailwindCoop/player-identity.txt", "SailwindCoop/.coop-reset-1/coop_identity.key" })
            {
                var p = new ProfileFixture(workRoot);
                p.Put(file, "saved");
                Assert(p.Resolve() == p.Target && p.Read(file) == "saved", file);
                p.Put("SailwindCoop/coop_identity.key", "login");
                Assert(p.Resolve() == p.Target && p.Read(file) == "saved" &&
                    File.Exists(Path.Combine(p.Target, "SailwindCoop/coop_identity.key")) == !file.Contains(".coop-reset-"),
                    "only an actual identity or reset blocks recovery: " + file);
            }
        });
        Test("Interrupted staging publishes nothing, preserves other attempts and retries cleanly", () =>
        {
            var p = new ProfileFixture(workRoot);
            p.Put("SailwindCoop/coop_identity.key", "key");
            p.Put("SailwindCoop.hosts.txt", "hosts");
            p.Put("SailwindCoop/.coop-reset-1/coop_identity.key", "old");
            string abandoned = p.Target + ".stage-abandoned";
            Directory.CreateDirectory(abandoned);
            int writes = 0;
            CoopPaths.ProbeWrite = path =>
            {
                if (!path.StartsWith(p.Target + ".stage-", StringComparison.Ordinal)) return;
                if (++writes == 3) throw new IOException("injected mid-copy failure");
            };
            try
            {
                Assert(p.Resolve() == p.Config && writes == 3 && !Directory.Exists(p.Target), "no partial root");
                Assert(Directory.GetDirectories(p.Game, "profile.stage-*").Single() == abandoned, "only this attempt is cleaned up");
            }
            finally { CoopPaths.ProbeWrite = null; }
            Assert(p.Resolve() == p.Target && p.Read("SailwindCoop/coop_identity.key") == "key", "retry from intact source");
        });
        Test("Startup restores parked preferences and never publishes a profile that changes during copy", () =>
        {
            var p = new ProfileFixture(workRoot);
            p.Put("SailwindCoop/coop_identity.key", "key");
            Directory.CreateDirectory(p.Target + ".previous");
            File.WriteAllText(Path.Combine(p.Target + ".previous", "SailwindCoop.hosts.txt"), "previous");
            CoopPaths.ProbeWrite = _ => p.Put("SailwindCoop/known_servers.txt", "added-late");
            try
            {
                Assert(p.Resolve() == p.Config && p.Read("SailwindCoop.hosts.txt") == "previous" &&
                    !File.Exists(Path.Combine(p.Target, "SailwindCoop/coop_identity.key")), "a source change cancels publication");
            }
            finally { CoopPaths.ProbeWrite = null; }
            Assert(p.Resolve() == p.Target && p.Read("SailwindCoop/known_servers.txt") == "added-late" &&
                p.Read("SailwindCoop.hosts.txt") == "previous", "retry uses both complete inputs");
        });
        Test("Profile migration refuses a changed character file with the same name and length", () =>
        {
            var p = new ProfileFixture(workRoot);
            p.Put("SailwindCoop/coop_identity.key", "old1");
            p.Put("SailwindCoop/coop_identity.1.key", "old2");
            string copied = null;
            bool changed = false;
            CoopPaths.ProbeWrite = path =>
            {
                if (!path.StartsWith(p.Target + ".stage-", StringComparison.Ordinal)) return;
                if (copied == null) { copied = Path.Combine("SailwindCoop", Path.GetFileName(path)); return; }
                string source = Path.Combine(p.Config, copied);
                DateTime stamp = File.GetLastWriteTimeUtc(source);
                p.Put(copied, "next");
                File.SetLastWriteTimeUtc(source, stamp);
                changed = true;
            };
            try
            {
                Assert(p.Resolve() == p.Config && changed && !Directory.Exists(p.Target), "published the earlier character bytes");
            }
            finally { CoopPaths.ProbeWrite = null; }
            Assert(p.Resolve() == p.Target && p.Read(copied) == "next", "retry publishes the current character");
        });

        Test("Profile migration preserves a preference created in the destination during copy", () =>
        {
            var p = new ProfileFixture(workRoot);
            p.Put("SailwindCoop/coop_identity.key", "owner");
            Directory.CreateDirectory(p.Target);
            File.WriteAllText(Path.Combine(p.Target, "SailwindCoop.hosts.txt"), "bookmarks");
            string preference = Path.Combine(p.Target, "late-setting.txt");
            CoopPaths.ProbeWrite = path =>
            {
                if (Path.GetFileName(path) == "coop_identity.key") File.WriteAllText(preference, "mine");
            };
            try
            {
                Assert(p.Resolve() == p.Config && File.ReadAllText(preference) == "mine" &&
                    !File.Exists(Path.Combine(p.Target, "SailwindCoop/coop_identity.key")), "a newer preference was parked and hidden");
            }
            finally { CoopPaths.ProbeWrite = null; }
            Assert(p.Resolve() == p.Target && File.ReadAllText(preference) == "mine" &&
                p.Read("SailwindCoop/coop_identity.key") == "owner", "retry merges both inputs");
        });

        Test("Profile migration restores late destination writes from the exact parked directory", () =>
        {
            foreach (bool modify in new[] { false, true })
            {
                var p = new ProfileFixture(workRoot);
                p.Put("SailwindCoop/coop_identity.key", "owner");
                Directory.CreateDirectory(p.Target);
                string bookmarks = Path.Combine(p.Target, "SailwindCoop.hosts.txt");
                File.WriteAllText(bookmarks, "old1");
                string late = modify ? bookmarks : Path.Combine(p.Target, "late-setting.txt");
                bool injected = false;
                CoopPaths.ProbeWrite = path =>
                {
                    if (path != p.Target + ".previous") return;
                    File.WriteAllText(late, "new2");
                    injected = true;
                };
                try
                {
                    string selected = p.Resolve();
                    Assert(injected && selected == p.Config && File.ReadAllText(late) == "new2" &&
                        !File.Exists(Path.Combine(p.Target, "SailwindCoop/coop_identity.key")), "a stale staged profile was published");
                }
                finally { CoopPaths.ProbeWrite = null; }
                Assert(p.Resolve() == p.Target && File.ReadAllText(late) == "new2", "retry uses updated parked preferences");
            }
        });

        Test("Profile migration never overwrites a directory recreated while the original is parked", () =>
        {
            var p = new ProfileFixture(workRoot);
            p.Put("SailwindCoop/coop_identity.key", "source");
            Directory.CreateDirectory(p.Target);
            const string original = "SailwindCoop.hosts.txt";
            File.WriteAllText(Path.Combine(p.Target, original), "original");
            CoopPaths.ProbeWrite = path =>
            {
                if (path != p.Target) return;
                Directory.CreateDirectory(p.Target);
                File.WriteAllText(Path.Combine(p.Target, "winner.txt"), "winner");
            };
            try
            {
                string selected = p.Resolve();
                Assert(selected == p.Config && File.ReadAllText(Path.Combine(p.Target, "winner.txt")) == "winner" &&
                    File.ReadAllText(Path.Combine(p.Target + ".previous", original)) == "original" && Directory.Exists(p.Target + ".stage-pending") &&
                    !File.Exists(Path.Combine(p.Target, "SailwindCoop/coop_identity.key")), "overwrote the concurrent destination or lost the original");
            }
            finally { CoopPaths.ProbeWrite = null; }
            Assert(p.Resolve() == p.Config && File.ReadAllText(Path.Combine(p.Target, "winner.txt")) == "winner" &&
                !File.Exists(Path.Combine(p.Target, "SailwindCoop/coop_identity.key")), "a restart published the competing incomplete destination");
            Directory.Move(p.Target, p.Target + ".winner");
            Assert(p.Resolve() == p.Target && File.ReadAllText(Path.Combine(p.Target, original)) == "original" &&
                File.ReadAllText(Path.Combine(p.Target + ".winner", "winner.txt")) == "winner", "retry after the conflict is resolved loses the original");
        });

        Test("Profile migration refuses a competing identity after interruption before rollback", () =>
        {
            var p = new ProfileFixture(workRoot);
            var restart = new ProfileFixture(workRoot);
            const string bookmarks = "SailwindCoop.hosts.txt";
            p.Put("SailwindCoop/coop_identity.key", "source");
            restart.Put("SailwindCoop/coop_identity.key", "source");
            Directory.CreateDirectory(p.Target);
            File.WriteAllText(Path.Combine(p.Target, bookmarks), "original");
            bool captured = false;
            CoopPaths.ProbeWrite = path =>
            {
                if (path != p.Target) return;
                // Snapshot both directories as they would be on disk if the process died here,
                // before the migration can catch a failed publish or run its cleanup.
                string parked = Directory.GetDirectories(p.Game, "profile.previous*").Single();
                string snapshot = restart.Target + parked.Substring(p.Target.Length);
                Directory.CreateDirectory(snapshot);
                File.Copy(Path.Combine(parked, bookmarks), Path.Combine(snapshot, bookmarks));
                foreach (string stage in Directory.GetDirectories(p.Game, "profile.stage-*"))
                    Directory.CreateDirectory(restart.Target + stage.Substring(p.Target.Length));
                foreach (string target in new[] { p.Target, restart.Target })
                {
                    Directory.CreateDirectory(Path.Combine(target, "SailwindCoop"));
                    File.WriteAllText(Path.Combine(target, "SailwindCoop", "coop_identity.key"), "other");
                }
                captured = true;
            };
            try { p.Resolve(); }
            finally { CoopPaths.ProbeWrite = null; }
            Assert(captured && restart.Resolve() == restart.Config &&
                restart.Read("SailwindCoop/coop_identity.key") == "other", "restart selected or replaced the competing identity");
            Directory.Move(restart.Target, restart.Target + ".winner");
            Assert(restart.Resolve() == restart.Target && restart.Read(bookmarks) == "original" &&
                restart.Read("SailwindCoop/coop_identity.key") == "source", "could not retry with the exact parked preferences");
        });

        Test("Profile migration finalizes an interrupted committed destination without falling back", () =>
        {
            var p = new ProfileFixture(workRoot);
            p.Put("SailwindCoop/coop_identity.key", "source");
            Directory.CreateDirectory(p.Target + ".previous");
            File.WriteAllText(Path.Combine(p.Target + ".previous", "SailwindCoop.hosts.txt"), "bookmarks");
            Directory.CreateDirectory(Path.Combine(p.Target, "SailwindCoop"));
            File.WriteAllText(Path.Combine(p.Target, "SailwindCoop", "coop_identity.key"), "published");
            File.WriteAllText(Path.Combine(p.Target, "SailwindCoop.hosts.txt"), "bookmarks");
            // The final rename removed stage-pending; a preserved .previous alone is not a conflict.
            Assert(p.Resolve() == p.Target && p.Read("SailwindCoop/coop_identity.key") == "published" &&
                !Directory.Exists(p.Target + ".stage-pending") &&
                File.ReadAllText(Path.Combine(p.Target + ".previous", "SailwindCoop.hosts.txt")) == "bookmarks",
                "a previously committed destination was rejected or overwritten");
        });

        Test("Two populated mod packs remain independent of each other and the shared profile", () =>
        {
            var p = new ProfileFixture(workRoot);
            void Pack(string id)
            {
                string bep = Path.Combine(workRoot, "manager-" + id, "BepInEx");
                string config = Path.Combine(bep, "config");
                Directory.CreateDirectory(Path.Combine(config, "SailwindCoop"));
                string key = Path.Combine(config, "SailwindCoop", "coop_identity.key");
                if (!File.Exists(key)) File.WriteAllText(key, id);
                Assert(CoopPaths.Resolve(p.Game, bep, config, p.Target) == config && File.ReadAllText(key) == id, id);
            }
            Pack("A"); Pack("B");
            Assert(!Directory.Exists(p.Target), "neither pack may seed shared storage");
            p.Put("SailwindCoop/coop_identity.key", "shared");
            Assert(p.Resolve() == p.Target, "manual profile migrates independently");
            Pack("B"); Pack("A");
            Assert(p.Read("SailwindCoop/coop_identity.key") == "shared", "neither pack may replace the shared key");
        });
        Test("Startup waits for the profile lock and rechecks the winner before copying", () =>
        {
            var p = new ProfileFixture(workRoot);
            p.Put("SailwindCoop/coop_identity.key", "loser");
            using var started = new System.Threading.ManualResetEventSlim();
            System.Threading.Tasks.Task<string> pending;
            using (new FileStream(p.Target + ".lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                pending = System.Threading.Tasks.Task.Run(() => { started.Set(); return p.Resolve(); });
                Assert(started.Wait(2000) && !pending.Wait(150) && !Directory.Exists(p.Target), "exclusive lock blocks publication");
                Directory.CreateDirectory(Path.Combine(p.Target, "SailwindCoop"));
                File.WriteAllText(Path.Combine(p.Target, "SailwindCoop", "coop_identity.key"), "winner");
            }
            Assert(pending.Wait(4000) && pending.Result == p.Target && p.Read("SailwindCoop/coop_identity.key") == "winner",
                "the second process must accept the completed profile");
        });
        Test("Files written before the first login do not split a mod pack from the shared character", () =>
        {
            // The game writes player-identity.txt on every start, and an exported pack carries .txt files but no .key.
            foreach (string file in new[] { "SailwindCoop/player-identity.txt", "SailwindCoop/player-name.2.txt",
                "SailwindCoop/known_servers.txt", "SailwindCoop.hosts.txt" })
            {
                var p = new ProfileFixture(workRoot);
                string bep = Path.Combine(workRoot, "manager-" + Guid.NewGuid().ToString("N"), "BepInEx"), config = Path.Combine(bep, "config");
                Directory.CreateDirectory(Path.Combine(config, "SailwindCoop"));
                File.WriteAllText(Path.Combine(config, file), "display only");
                p.Put("SailwindCoop/coop_identity.key", "shared");
                Assert(CoopPaths.Resolve(p.Game, bep, config) == p.Config, "without persistent storage: " + file);
                Assert(CoopPaths.Resolve(p.Game, bep, config, p.Target) == p.Target &&
                    p.Read("SailwindCoop/coop_identity.key") == "shared", file);
            }
        });
        Test("A completed profile stays selected while the migration lock is unavailable", () =>
        {
            var p = new ProfileFixture(workRoot);
            p.Put("SailwindCoop/coop_identity.key", "key");
            Assert(p.Resolve() == p.Target, "migration");
            Directory.Delete(p.Bep, true);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using (new FileStream(p.Target + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert(p.Resolve() == p.Target && watch.ElapsedMilliseconds < 1000, "a busy lock must not start a second character");
                p.Put("SailwindCoop/embedded-worlds/w/current.manifest", "world");
                Assert(p.Resolve() == p.Config, "hosted worlds still decide");
            }
        });
        Test("Unavailable persistent storage keeps the fallback order of a mod pack", () =>
        {
            var p = new ProfileFixture(workRoot);
            string bep = Path.Combine(workRoot, "manager-" + Guid.NewGuid().ToString("N"), "BepInEx"), config = Path.Combine(bep, "config");
            Directory.CreateDirectory(p.Game);
            File.WriteAllText(Path.Combine(p.Game, "blocked"), "a file, so no folder can be created under it");
            string target = Path.Combine(p.Game, "blocked", "profile");
            Assert(CoopPaths.Resolve(p.Game, bep, config, target) == p.Config, "a writable game folder is shared");
            CoopPaths.ProbeWrite = _ => throw new IOException("read-only");
            try
            {
                Assert(CoopPaths.Resolve(p.Game, bep, config, target) == config, "a read-only game folder falls back to the pack");
                p.Put("SailwindCoop/coop_identity.key", "shared");
                Assert(CoopPaths.Resolve(p.Game, bep, config, target) == p.Config, "an existing shared character stays");
            }
            finally { CoopPaths.ProbeWrite = null; }
        });
        Test("Manual slot zero imports a valid legacy avatar once and saves it in the profile", () => WithRuntimeAssembly(plugin =>
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            string root = Path.Combine(workRoot, "avatar-profile"), mod = Path.Combine(workRoot, "avatar-plugin");
            string legacy = Path.Combine(mod, "selected_avatar.txt"), saved = Path.Combine(root, "SailwindCoop", "selected_avatar.txt");
            Directory.CreateDirectory(mod);
            File.WriteAllText(legacy, "npc:auto");
            var paths = plugin.GetType("SailwindCoop.Runtime.CoopPaths", true);
            paths.GetField("_profileRoot", flags).SetValue(null, root);
            var avatar = plugin.GetType("SailwindCoop.Avatar.AvatarCatalog", true);
            avatar.GetField("_modDir", flags).SetValue(null, mod);
            var slots = plugin.GetType("SailwindCoop.Runtime.LocalInstanceSlot", true);
            using var lease = (IDisposable)slots.GetMethod("AcquireInDirectory").Invoke(null, new object[] { Path.Combine(root, "locks") });
            slots.GetField("_processLease", flags).SetValue(null, lease);
            avatar.GetMethod("LoadSelection", flags).Invoke(null, null);
            Assert(File.ReadAllText(saved) == "npc:auto", "legacy selection must survive the next reinstall");
            File.WriteAllText(legacy, "obsolete");
            avatar.GetMethod("SaveSelection", flags).Invoke(null, null);
            Assert(File.ReadAllText(legacy) == "obsolete" && File.ReadAllText(saved) == "npc:auto", "plugin folder is read-only");
        }));
        Test("Only the retail Unity product uses the production profile", () =>
        {
            var p = new ProfileFixture(workRoot);
            try
            {
                foreach (string product in new[] { null, " ", "Unknown" })
                {
                    CoopPaths.SetProductName(product);
                    Assert(CoopPaths.DefaultPersistentRoot() == null &&
                        CoopPaths.Resolve(p.Game, p.Bep, p.Config, CoopPaths.DefaultPersistentRoot()) == p.Config, "copy-local fallback");
                }
                CoopPaths.SetProductName("Sailwind");
                string retail = CoopPaths.DefaultPersistentRoot();
                CoopPaths.SetProductName("Sailwind-Acceptance");
                Assert(retail == Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SailwindCoop", "profile") &&
                    CoopPaths.DefaultPersistentRoot() != retail, "renamed acceptance game must be isolated");
            }
            finally { CoopPaths.SetProductName(null); }
        });
        Test("A version published only as a pre-release is found by its plain number", () =>
        {
            string Entry(string tag, string draft) => "{\"tag_name\":\"" + tag + "\",\"draft\":" + draft + ",\"assets\":[{\"browser_download_url\":" +
                "\"https://github.com/pander33/SailwindCoop/releases/download/" + tag + "/SailwindCoop-0.20.0.zip\"}]}";
            string list = "[" + string.Join(",", Entry("v0.20.0-beta.3", "true"), Entry("v0.20.0-beta.2", "false"), Entry("v0.20.0-beta.1", "false"), Entry("v0.14.5", "false")) + "]";
            Assert(UpdateVersionCheck.TryParsePreReleaseArchive(list, "0.20.0", out string url, out _, out _, out _) &&
                   url.Contains("/v0.20.0-beta.2/"), "expected the newest published pre-release, got " + url);
            string noClient = "[{\"tag_name\":\"v0.20.0-beta.4\",\"draft\":false,\"assets\":[]}," + list.Substring(1);
            Assert(UpdateVersionCheck.TryParsePreReleaseArchive(noClient, "0.20.0", out url, out _, out _, out _) &&
                   url.Contains("/v0.20.0-beta.2/"), "a pre-release without a client archive must be skipped, got " + url);
            Assert(!UpdateVersionCheck.TryParsePreReleaseArchive(list, "0.20", out _, out _, out _, out _) &&
                   !UpdateVersionCheck.TryParsePreReleaseArchive(list, "0.14.5", out _, out _, out _, out _) &&
                   !UpdateVersionCheck.TryParsePreReleaseArchive("{}", "0.20.0", out _, out _, out _, out _), "unrelated versions");
        });
        RunSessionFilterTests(workRoot);
    }

    private static void RunSessionFilterTests(string workRoot)
    {
        Test("Session filter patcher inserts exactly one stack-compatible call after plugin discovery", () =>
        {
            var find = typeof(BepInEx.Bootstrap.TypeLoader).GetMethods().Single(m =>
                m.Name == "FindPluginTypes" && m.IsGenericMethod).MakeGenericMethod(typeof(BepInEx.PluginInfo));
            var call = new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Call, find);
            var instructions = SailwindCoop.Patcher.ServerModVersions.TranspileChainloaderStart(
                new[] { call, new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Pop) }).ToArray();
            Assert(instructions.Length == 3 && instructions[0] == call &&
                instructions[1].opcode == System.Reflection.Emit.OpCodes.Call &&
                instructions[1].operand is System.Reflection.MethodInfo hook && hook.IsStatic &&
                hook.ReturnType == find.ReturnType && hook.GetParameters().Single().ParameterType == find.ReturnType,
                "the filter must consume and return exactly the discovery result");
            foreach (var bad in new[] { Array.Empty<HarmonyLib.CodeInstruction>(), new[] { call, call } })
            {
                bool rejected = false;
                try { SailwindCoop.Patcher.ServerModVersions.TranspileChainloaderStart(bad).ToArray(); }
                catch (InvalidOperationException) { rejected = true; }
                Assert(rejected, "ambiguous Chainloader discovery must not be patched");
            }
            using var assembly = Mono.Cecil.AssemblyDefinition.ReadAssembly(typeof(Program).Assembly.Location);
            var init = assembly.MainModule.GetType("SailwindCoop.Patcher.ServerModVersions").Methods.Single(m => m.Name == "Initialize");
            Assert(!init.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MemberReference member &&
                (member.FullName.Contains("UnityEngine") || member.FullName.Contains("Bootstrap.Chainloader"))),
                "Initialize cannot touch the entrypoint before BepInEx patches it");
        });

        Test("Session filter distinguishes staged hard, versioned and soft dependencies via Cecil", () =>
        {
            var staged = ModSessionFilter.InspectAssemblyPlugins(typeof(Program).Assembly.Location)
                .Single(x => x.Guid == "smoke.staged");
            Assert(staged.HardDependencies.SequenceEqual(new[] { "smoke.required" }), "soft dependencies must not block a filter");
        });

        Test("Session filter restart notices cover all combinations and partial success", () =>
        {
            for (int mask = 0; mask < 16; ++mask)
            {
                string text = ModSessionFilter.RestartSummary((mask & 1) != 0 ? "1.2.3" : "",
                    (mask & 2) != 0 ? "Herald" : "", mask & 4, (mask & 8) != 0 ? "warning" : "");
                Assert(text.Length > 0 && text.Contains("1.2.3") == ((mask & 1) != 0) &&
                    text.Contains("host mods") == ((mask & 2) != 0) && text.Contains("skip") == ((mask & 4) != 0) &&
                    text.Contains("warning") == ((mask & 8) != 0), "missing restart reason " + mask);
            }
        });

        Test("Session filter enforces exclusive token claims, manual fallback isolation, TTL and clock skew", () =>
        {
            string root = Path.Combine(workRoot, "sf-" + Guid.NewGuid().ToString("N"));
            long now = 1_750_000_000L;
            string tokenA = ModSessionFilter.NewToken();
            string tokenB = ModSessionFilter.NewToken();
            ModSessionFilter.WriteTokenFilter(root, tokenA, "Server A", new[] { "com.extra.one", "com.extra.two" }, new[] { "com.server.keep" }, now);
            ModSessionFilter.WriteManualFilter(root, "Manual Server", new[] { "com.manual.mod" }, null, now);

            // A mismatched token MUST be rejected unconditionally even when a fresh manual file exists.
            Assert(ModSessionFilter.ClaimForLaunch(root, tokenB, 1001, now + 5, null) == null, "mismatched token must not fall back to manual");
            Assert(ModSessionFilter.ClaimForLaunch(root, "", 1001, now + 5, null) == null, "an empty environment token must not claim manual mode");
            Assert(File.Exists(ModSessionFilter.ManualFilePath(root)), "manual file must stay untouched when token is mismatched");

            // Exact token succeeds once and is atomically consumed.
            var claimedA = ModSessionFilter.ClaimForLaunch(root, tokenA, 1002, now + 10, null);
            Assert(claimedA != null && claimedA.ServerLabel == "Server A" && claimedA.SuppressGuids.Count == 2 && claimedA.KeepGuids.Count == 1,
                "valid token claim");
            Assert(ModSessionFilter.ClaimForLaunch(root, tokenA, 1003, now + 11, null) == null, "second claim of consumed token must fail");

            // Manual launch (empty env token) consumes manual filter once.
            var claimedManual = ModSessionFilter.ClaimForLaunch(root, null, 1004, now + 12, null);
            Assert(claimedManual != null && claimedManual.ServerLabel == "Manual Server" && claimedManual.SuppressGuids.Count == 1,
                "manual claim succeeds once");
            Assert(ModSessionFilter.ClaimForLaunch(root, null, 1005, now + 13, null) == null, "manual claim is one-shot");
            ModSessionFilter.WriteTokenFilter(root, tokenB, "B", new[] { "other" }, null, now);
            ModSessionFilter.WriteTokenFilter(root, tokenA, "A", new[] { "one" }, null, now);
            int winners = 0;
            System.Threading.Tasks.Parallel.For(0, 8, i =>
            {
                if (ModSessionFilter.ClaimForLaunch(root, tokenA, i, now, null) != null)
                    System.Threading.Interlocked.Increment(ref winners);
            });
            Assert(winners == 1, "concurrent claim winners: " + winners);
            Assert(ModSessionFilter.ClaimForLaunch(root, tokenB, 42, now, null)?.ServerLabel == "B",
                "another copy's filter must survive the race");
            File.WriteAllText(ModSessionFilter.ManualFilePath(root), "bad header");
            Assert(ModSessionFilter.ClaimForLaunch(root, null, 1, now, null) == null, "corrupt filter must fail open");

            // Expired and future-skewed filters are rejected and cleaned up.
            string expToken = ModSessionFilter.NewToken();
            ModSessionFilter.WriteTokenFilter(root, expToken, "Old", new[] { "com.old.mod" }, null, now - ModSessionFilter.TokenTtlSeconds - 5);
            Assert(ModSessionFilter.ClaimForLaunch(root, expToken, 1006, now, null) == null, "expired token rejected");
            string futureToken = ModSessionFilter.NewToken();
            ModSessionFilter.WriteTokenFilter(root, futureToken, "Future", new[] { "com.future.mod" }, null, now + ModSessionFilter.FutureSkewSeconds + 30);
            Assert(ModSessionFilter.ClaimForLaunch(root, futureToken, 1007, now, null) == null, "future timestamp rejected");

            // InvalidateAllPending clears pending files on restore.
            string pendingToken = ModSessionFilter.NewToken();
            ModSessionFilter.WriteTokenFilter(root, pendingToken, "Pending", new[] { "com.pending.mod" }, null, now);
            ModSessionFilter.WriteManualFilter(root, "PendingManual", new[] { "com.pending.m" }, null, now);
            ModSessionFilter.InvalidateAllPending(root);
            Assert(ModSessionFilter.ClaimForLaunch(root, pendingToken, 1008, now, null) == null &&
                   ModSessionFilter.ClaimForLaunch(root, null, 1009, now, null) == null, "restore invalidates all pending filters");
        });

        Test("Session filter removes suppressed plugins by dictionary key, protects core plugins and re-checks hard deps", () =>
        {
            BepInEx.PluginInfo MakeInfo(string guid, params string[] hardDeps)
            {
                var info = new BepInEx.PluginInfo();
                const System.Reflection.BindingFlags bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                typeof(BepInEx.PluginInfo).GetProperty("Metadata", bf).SetValue(info, new BepInEx.BepInPlugin(guid, guid, "1.0.0"));
                typeof(BepInEx.PluginInfo).GetProperty("Dependencies", bf).SetValue(info,
                    hardDeps.Select(d => new BepInEx.BepInDependency(d, BepInEx.BepInDependency.DependencyFlags.HardDependency)).ToList());
                return info;
            }

            string extraPath = Path.Combine(workRoot, "plugins", "ExtraMod", "Extra.dll");
            string sharedPath = Path.Combine(workRoot, "plugins", "SharedPack", "Shared.dll");
            string keepPath = Path.Combine(workRoot, "plugins", "ServerMod", "Server.dll");
            string coopPath = Path.Combine(workRoot, "plugins", "SailwindCoop", "SailwindCoop.dll");

            var discovered = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<BepInEx.PluginInfo>>(StringComparer.OrdinalIgnoreCase)
            {
                [extraPath] = new System.Collections.Generic.List<BepInEx.PluginInfo> { MakeInfo("com.extra.solo") },
                [sharedPath] = new System.Collections.Generic.List<BepInEx.PluginInfo> { MakeInfo("com.shared.keep"), MakeInfo("com.shared.drop") },
                [keepPath] = new System.Collections.Generic.List<BepInEx.PluginInfo> { MakeInfo("com.server.mod") },
                [coopPath] = new System.Collections.Generic.List<BepInEx.PluginInfo> { MakeInfo(ModSessionFilter.CoopGuid) },
            };

            var payload = new ModSessionFilter.Payload { ServerLabel = "Test" };
            payload.SuppressGuids.Add("com.extra.solo");
            payload.SuppressGuids.Add("com.shared.drop");
            payload.SuppressGuids.Add(ModSessionFilter.CoopGuid); // core must never be suppressed
            payload.KeepGuids.Add("com.server.mod");

            var filtered = ModSessionFilter.FilterDiscovered(discovered, payload, out var suppressedPaths, out string err);
            Assert(string.IsNullOrEmpty(err), "clean filter should not fail: " + err);
            Assert(!filtered.ContainsKey(extraPath), "empty assembly key must be removed so Chainloader never loads it");
            Assert(filtered.ContainsKey(sharedPath) && filtered[sharedPath].Count == 1 && filtered[sharedPath][0].Metadata.GUID == "com.shared.keep",
                "retained sibling in shared DLL must remain");
            Assert(filtered.ContainsKey(coopPath) && filtered[coopPath].Count == 1, "SailwindCoop must never be suppressed");
            Assert(suppressedPaths.Length == 2 &&
                   suppressedPaths.Any(p => p.Guid == "com.extra.solo" && p.FullPath == extraPath) &&
                   suppressedPaths.Any(p => p.Guid == "com.shared.drop" && p.FullPath == sharedPath),
                "suppressed plugin paths must be recorded from dictionary keys");

            // Hard-dependency safety re-check aborts cleanly and returns original dictionary unchanged.
            discovered[keepPath] = new System.Collections.Generic.List<BepInEx.PluginInfo> { MakeInfo("com.server.mod", "com.extra.solo") };
            var aborted = ModSessionFilter.FilterDiscovered(discovered, payload, out var abortedPaths, out string depErr);
            Assert(ReferenceEquals(aborted, discovered) && !string.IsNullOrEmpty(depErr) && abortedPaths.Length == 0,
                "retained hard dependency conflict must abort filtering safely");
            discovered[keepPath][0] = MakeInfo("com.server.mod", "com.shared.keep");
            discovered[sharedPath][0] = MakeInfo("com.shared.keep", "com.extra.solo");
            Assert(ReferenceEquals(discovered, ModSessionFilter.FilterDiscovered(discovered, payload, out _, out depErr)) &&
                depErr != null, "a new transitive hard dependency must block suppression");
            payload.KeepGuids.Add("com.shared.drop");
            Assert(ReferenceEquals(discovered, ModSessionFilter.FilterDiscovered(discovered, payload, out _, out depErr)) &&
                depErr.Contains("also marked"), "a contradictory KEEP row must abort the whole filter");
        });

        Test("Session filter planner enforces completeness, hard-dependency closure and exclusion guards", () =>
        {
            ModSessionFilter.DiscoveredPluginMeta Meta(string guid, string path, params string[] hardDeps)
            {
                var m = new ModSessionFilter.DiscoveredPluginMeta { Guid = guid, Name = guid, Version = "1.0.0", AssemblyPath = path };
                m.HardDependencies.AddRange(hardDeps);
                return m;
            }

            var loaded = new[]
            {
                Meta(ModSessionFilter.CoopGuid, Path.Combine(workRoot, "SailwindCoop", "SailwindCoop.dll")),
                Meta("com.server.req", Path.Combine(workRoot, "ServerReq", "Req.dll")),
                Meta("com.extra.base", Path.Combine(workRoot, "ExtraBase", "Base.dll")),
                Meta("com.extra.child", Path.Combine(workRoot, "ExtraChild", "Child.dll"), "com.extra.base"),
                Meta("com.allowed.opt", Path.Combine(workRoot, "AllowedOpt", "Opt.dll")),
            };

            // Incomplete server list is refused.
            var incomplete = ModSessionFilter.BuildPlan(loaded, new[] { "com.extra.base" }, false, 1, new[] { "com.server.req" }, new[] { ModSessionFilter.CoopGuid });
            Assert(!incomplete.CanSuppress && !string.IsNullOrEmpty(incomplete.Problem), "incomplete list must refuse auto-suppression");

            // Complete list cascades local child dependent while preserving allowed optional mod.
            var ok = ModSessionFilter.BuildPlan(loaded, new[] { "com.extra.base" }, true, 1, new[] { "com.server.req" }, new[] { ModSessionFilter.CoopGuid });
            Assert(ok.CanSuppress && ok.SuppressGuids.Count == 2 &&
                   ok.SuppressGuids.Contains("com.extra.base") && ok.SuppressGuids.Contains("com.extra.child") &&
                   !ok.SuppressGuids.Contains("com.allowed.opt") && ok.CascadedGuids.Contains("com.extra.child"),
                "planner must cascade hard-dependent local plugin and keep approved optional mod");

            // Incoming staged server mod depending on prohibited mod blocks suppression.
            var staged = new[] { Meta("com.server.new", Path.Combine(workRoot, "New.dll"), "com.extra.base") };
            var conflict = ModSessionFilter.BuildPlan(loaded, new[] { "com.extra.base" }, true, 1, new[] { "com.server.req" }, new[] { ModSessionFilter.CoopGuid }, staged);
            Assert(!conflict.CanSuppress && conflict.Problem.Contains("com.server.new"), "staged hard dependency conflict must block");
            var duplicate = ModSessionFilter.BuildPlan(loaded, new[] { "com.extra.base" }, true, 1, null, null,
                new[] { Meta("com.extra.base", "incidental.dll") });
            Assert(!duplicate.CanSuppress, "an incoming sibling must not be both kept and disabled");
            var pin = ModSessionFilter.BuildPlan(loaded, new[] { "com.extra.base" }, true, 1,
                new[] { "com.extra.child" }, null);
            Assert(!pin.CanSuppress, "an unshared pinned plugin must not be disabled by a dependency cascade");

            // Prohibited mod in ModSyncExclude is refused with explanation rather than silently overridden.
            var exclConflict = ModSessionFilter.BuildPlan(loaded, new[] { "com.extra.base" }, true, 1, new[] { "com.server.req" }, new[] { ModSessionFilter.CoopGuid, "com.extra.base" });
            Assert(!exclConflict.CanSuppress && exclConflict.Problem.Contains("ModSyncExclude"), "excluded prohibited mod must be surfaced as conflict");
        });

        Test("Cecil verifies Chainloader.Start() in installed BepInEx.dll", () =>
        {
            string bepDll = Path.Combine(Path.GetDirectoryName(typeof(BepInEx.Paths).Assembly.Location), "BepInEx.dll");
            Assert(ModSessionFilter.VerifyChainloaderAssembly(bepDll, out string err),
                "expected BepInEx.dll Chainloader.Start() verification to pass: " + err);
        });

        Test("Suppressed plugins protect their folders from overwrite and embedded sharing", () =>
        {
            string plugins = Path.Combine(workRoot, "sup-guard-" + Guid.NewGuid().ToString("N"));
            string sharedDir = Path.Combine(plugins, "SharedPack");
            Directory.CreateDirectory(sharedDir);
            string keptDll = Path.Combine(sharedDir, "Kept.dll");
            string supDll = Path.Combine(sharedDir, "Suppressed.dll");
            File.WriteAllText(keptDll, "kept-v1");
            File.WriteAllText(supDll, "suppressed-data");

            var local = new[] { new LoadedPlugin { Guid = "com.shared.kept", Name = "Kept", Version = "1.0.0", Location = keptDll } };
            var suppressed = new[] { new ModSessionFilter.SuppressedPluginLocation { Guid = "com.shared.sup", FullPath = supDll } };

            // Embedded sharing must omit folders holding suppressed plugins.
            var built = ModCatalog.Build(plugins, local, Array.Empty<string>(), null, new[] { supDll });
            Assert(built.Count == 0, "ModCatalog.Build must exclude folder containing a suppressed plugin");
            string flatDll = Path.Combine(plugins, "Flat.dll");
            File.WriteAllText(flatDll, "two plugins");
            var flat = new[] { new LoadedPlugin { Guid = "keep", Location = flatDll } };
            Assert(ModCatalog.Build(plugins, flat, Array.Empty<string>(), null, new[] { flatDll }).Count == 0,
                "a root-level DLL shared by two plugins must not be offered");

            // Update target resolution must refuse overwriting a folder holding a suppressed plugin.
            var entry = new SailwindCoop.Net.ModEntry
            {
                Folder = "SharedPack",
                Complete = true,
                Plugins = new[] { new SailwindCoop.Net.ModPlugin { Guid = "com.shared.kept", Name = "Kept", Version = "2.0.0" } },
                Files = new[] { new SailwindCoop.Net.ModListFile { Path = "Kept.dll", Size = 7, Hash = new byte[32] } },
            };
            var diff = new ModDiff { Index = 0, Entry = entry, Kind = ModDiffKind.Different, Detail = "version" };
            bool canUpdate = ModUpdateResolver.TryResolveUpdateTarget(diff, plugins, local, Array.Empty<string>(), suppressed, out _, out string problem);
            Assert(!canUpdate && !string.IsNullOrEmpty(problem) && problem.Contains("com.shared.sup"),
                "ModUpdateResolver must refuse replacing a folder containing a suppressed plugin");

            // Relaunch arg preservation keeps slot flags and drops -coop-fresh / unsafe quotes.
            string preserved = ModPendingUpdates.CollectPreservedRelaunchArgs(
                new[] { "Sailwind.exe", "-coop-slot", "2", "-coop-fresh", "-coop-name", "Captain", "-coop-profile", "bad\"val" });
            Assert(preserved == "-coop-slot 2 -coop-name Captain", "unexpected preserved args: " + preserved);
        });
    }
}
