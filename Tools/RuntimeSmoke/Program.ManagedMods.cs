using System;
using System.IO;
using System.Linq;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;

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

    private static void RunManagedModTests(string workRoot)
    {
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
        Test("Persistent profile survives mod reinstall, BepInEx wipe, and migrates existing keys safely", () =>
        {
            string game = Path.Combine(workRoot, "persist-game");
            string bepInEx = Path.Combine(game, "BepInEx");
            string gameConfig = Path.Combine(bepInEx, "config");
            string pack = Path.Combine(workRoot, "persist-pack", "BepInEx");
            string packConfig = Path.Combine(pack, "config");
            string persistent = Path.Combine(workRoot, "persist-localappdata", "SailwindCoop", "profile");

            // 1. Existing manual install migrates non-destructively into persistent root.
            Directory.CreateDirectory(Path.Combine(gameConfig, "SailwindCoop", "embedded-worlds", "w1"));
            File.WriteAllText(Path.Combine(gameConfig, "SailwindCoop", "coop_identity.key"), "manual-key");
            File.WriteAllText(Path.Combine(gameConfig, "SailwindCoop", "known_servers.txt"), "srv1");
            File.WriteAllText(Path.Combine(gameConfig, "SailwindCoop", "embedded-worlds", "w1", "meta.txt"), "ok");
            Assert(CoopPaths.Resolve(game, bepInEx, gameConfig, persistent) == persistent, "existing manual profile migrates to persistent root");
            Assert(File.ReadAllText(Path.Combine(persistent, "SailwindCoop", "coop_identity.key")) == "manual-key", "identity key copied");
            Assert(File.ReadAllText(Path.Combine(persistent, "SailwindCoop", "known_servers.txt")) == "srv1", "known servers copied");
            Assert(File.ReadAllText(Path.Combine(persistent, "SailwindCoop", "embedded-worlds", "w1", "meta.txt")) == "ok", "embedded worlds copied");
            Assert(File.Exists(Path.Combine(gameConfig, "SailwindCoop", "coop_identity.key")), "legacy copy stays intact as backup");

            // 2. Wiping BepInEx or switching to a brand-new mod pack keeps the exact same profile.
            Directory.Delete(bepInEx, true);
            Directory.CreateDirectory(Path.Combine(packConfig, "SailwindCoop"));
            Assert(CoopPaths.Resolve(game, bepInEx, gameConfig, persistent) == persistent, "reinstalled BepInEx still uses persistent profile");
            Assert(CoopPaths.Resolve(game, pack, packConfig, persistent) == persistent, "fresh mod pack still uses persistent profile");
            Assert(File.ReadAllText(Path.Combine(persistent, "SailwindCoop", "coop_identity.key")) == "manual-key", "character key survived wipe");

            // 3. Existing 0.20.0 mod-pack profile migrates into a fresh persistent root.
            string persistentPack = Path.Combine(workRoot, "persist-localappdata-pack", "SailwindCoop", "profile");
            File.WriteAllText(Path.Combine(packConfig, "SailwindCoop", "coop_identity.key"), "pack-key");
            Assert(CoopPaths.Resolve(game, pack, packConfig, persistentPack) == persistentPack, "existing mod pack profile migrates to persistent root");
            Assert(File.ReadAllText(Path.Combine(persistentPack, "SailwindCoop", "coop_identity.key")) == "pack-key", "pack key preserved");

            // 4. Unwritable persistent root falls back to legacy without splitting the character.
            string persistentRO = Path.Combine(workRoot, "persist-localappdata-ro", "SailwindCoop", "profile");
            CoopPaths.ProbeWrite = _ => throw new IOException("read-only");
            try
            {
                Assert(CoopPaths.Resolve(game, pack, packConfig, persistentRO) == packConfig, "write failure keeps legacy profile");
                Assert(!File.Exists(Path.Combine(persistentRO, "SailwindCoop", "coop_identity.key")), "no partial identity marker left");
            }
            finally { CoopPaths.ProbeWrite = null; }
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
    }
}
