using System;
using System.IO;
using System.Linq;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;

internal static partial class Program
{
    /// <summary>A Sailwind Mod Synchronizer pack: it restores its DLLs and removes foreign ones on launch.</summary>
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
        });
        Test("A version published only as a pre-release is found by its plain number", () =>
        {
            string Entry(string tag, string draft) => "{\"tag_name\":\"" + tag + "\",\"draft\":" + draft + ",\"assets\":[{\"browser_download_url\":" +
                "\"https://github.com/pander33/SailwindCoop/releases/download/" + tag + "/SailwindCoop-0.20.0.zip\"}]}";
            string list = "[" + string.Join(",", Entry("v0.20.0-beta.3", "true"), Entry("v0.20.0-beta.2", "false"), Entry("v0.20.0-beta.1", "false"), Entry("v0.14.5", "false")) + "]";
            Assert(UpdateVersionCheck.TryParsePreReleaseArchive(list, "0.20.0", out string url, out _, out _, out _) &&
                   url.Contains("/v0.20.0-beta.2/"), "expected the newest published pre-release, got " + url);
            Assert(!UpdateVersionCheck.TryParsePreReleaseArchive(list, "0.20", out _, out _, out _, out _) &&
                   !UpdateVersionCheck.TryParsePreReleaseArchive(list, "0.14.5", out _, out _, out _, out _) &&
                   !UpdateVersionCheck.TryParsePreReleaseArchive("{}", "0.20.0", out _, out _, out _, out _), "unrelated versions");
        });
    }
}
