using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunSelfUpdateTests(string workRoot)
    {
        Test("ModVersions formats and parses dedicated and legacy protocol mismatch versions", () =>
        {
            Assert(ModVersions.SuggestedRelease("0.20.1", "0.20.0") == "0.20.1" &&
                   ModVersions.SuggestedRelease("0.19.0", "0.20.0") == "0.19.0" &&
                   ModVersions.SuggestedRelease("0.20.0", "0.20.0") == "" &&
                   ModVersions.SuggestedRelease("", "0.20.0") == "" &&
                   ModVersions.SuggestedRelease("0.20.1/other", "0.20.0") == "", "Only offer different, valid server releases in either direction");
            string formatted = ModVersions.DedicatedProtocolMismatch(153, 152, "0.20.1");
            Assert(formatted == "Dedicated protocol mismatch: server v0.20.1 (protocol 153), client protocol 152.",
                "unexpected dedicated mismatch format: " + formatted);

            Assert(ModVersions.TryParseServerVersionFromMismatch(formatted, out string ver, out int srvProto, out int cliProto),
                "must parse dedicated mismatch");
            Assert(ver == "0.20.1" && srvProto == 153 && cliProto == 152,
                $"parsed mismatch fields wrong: ver={ver} srv={srvProto} cli={cliProto}");

            string legacyOlder = ModVersions.ProtocolMismatch(153, 152, "0.20.2");
            Assert(ModVersions.TryParseServerVersionFromMismatch(legacyOlder, out string ver2, out int srv2, out int cli2),
                "must parse legacy newer-host mismatch");
            Assert(ver2 == "0.20.2" && srv2 == 153 && cli2 == 152,
                $"legacy parsed wrong: ver={ver2} srv={srv2} cli={cli2}");

            string legacyNewer = ModVersions.ProtocolMismatch(150, 152, "0.19.4");
            Assert(ModVersions.TryParseServerVersionFromMismatch(legacyNewer, out string ver3, out int srv3, out int cli3),
                "must parse legacy older-host mismatch");
            Assert(ver3 == "0.19.4" && srv3 == 150 && cli3 == 152,
                $"legacy older-host parsed wrong: ver={ver3} srv={srv3} cli={cli3}");

            string noVer = ModVersions.DedicatedProtocolMismatch(153, 152, "");
            Assert(!ModVersions.TryParseServerVersionFromMismatch(noVer, out _, out _, out _),
                "missing version must not parse");

            Assert(!ModVersions.TryParseServerVersionFromMismatch("server v0.20.1-evil/../../bad", out _, out _, out _),
                "suffixed evil version must not parse");
            Assert(!ModVersions.TryParseServerVersionFromMismatch("Dedicated protocol mismatch: server v0.20.1-rc1 (protocol 153), client protocol 152.", out _, out _, out _),
                "prerelease version must not parse as plain release");
            Assert(!ModVersions.TryParseServerVersionFromMismatch("your mod is older than the host's 0.20.1+dev (protocol 151, host 152)", out _, out _, out _),
                "legacy suffixed version must not parse");

            Assert(!ModVersions.IsPlainReleaseVersion("0.20") &&
                   !ModVersions.IsPlainReleaseVersion("0.20.1.0") &&
                   !ModVersions.IsPlainReleaseVersion("0.20.1\n") &&
                   !ModVersions.IsPlainReleaseVersion("../0.20.1"),
                "IsPlainReleaseVersion must reject non-3-part or unsafe strings");
        });

        Test("UpdateVersionCheck pins official GitHub release hosts, prefers exact sha256 and handles BOM", () =>
        {
            Assert(UpdateVersionCheck.IsAllowedGitHubUrl("https://api.github.com/repos/pander33/SailwindCoop/releases/tags/v0.20.1"),
                "api.github.com allowed");
            Assert(UpdateVersionCheck.IsAllowedGitHubUrl("https://github.com/pander33/SailwindCoop/releases/download/v0.20.1/SailwindCoop-0.20.1.zip"),
                "github.com allowed");
            Assert(UpdateVersionCheck.IsAllowedGitHubUrl("https://objects.githubusercontent.com/github-production-release-asset-123/file"),
                "objects.githubusercontent.com allowed");
            Assert(UpdateVersionCheck.IsAllowedGitHubUrl("https://release-assets.githubusercontent.com/file"),
                "release-assets.githubusercontent.com allowed");
            Assert(UpdateVersionCheck.IsAllowedGitHubUrl("https://github-releases.githubusercontent.com/file"),
                "github-releases.githubusercontent.com allowed");

            Assert(!UpdateVersionCheck.IsAllowedGitHubUrl("http://github.com/pander33/SailwindCoop/releases/download/v0.20.1/SailwindCoop-0.20.1.zip"),
                "plain http rejected");
            Assert(!UpdateVersionCheck.IsAllowedGitHubUrl("https://github.com.evil.example/SailwindCoop-0.20.1.zip"),
                "lookalike host rejected");
            Assert(!UpdateVersionCheck.IsAllowedGitHubUrl("https://evil@github.com/pander33/SailwindCoop/releases"),
                "userinfo rejected");

            // Exact .zip.sha256 must win even when SHA256SUMS.txt appears earlier in the JSON.
            string sampleJson = @"{
                ""tag_name"": ""v0.20.1"",
                ""assets"": [
                    { ""browser_download_url"": ""https://github.com/pander33/SailwindCoop/releases/download/v0.20.1/SHA256SUMS.txt"" },
                    { ""browser_download_url"": ""https://github.com/pander33/SailwindCoop/releases/download/v0.20.1/SailwindCoop-0.20.1-thunderstore.zip"" },
                    { ""browser_download_url"": ""https://github.com/pander33/SailwindCoop/releases/download/v0.20.1/SailwindCoop-Server-0.20.1-win-x64.zip"" },
                    { ""browser_download_url"": ""https://github.com/pander33/SailwindCoop/releases/download/v0.20.1/SailwindCoop-0.20.1.zip"" },
                    { ""browser_download_url"": ""https://github.com/pander33/SailwindCoop/releases/download/v0.20.1/SailwindCoop-0.20.1.zip.sha256"" }
                ]
            }";
            Assert(UpdateVersionCheck.TryParseReleaseArchive(sampleJson, "0.20.1", out string zipUrl, out string shaUrl, out bool isExact, out _),
                "must find Full archive in GitHub release JSON");
            Assert(zipUrl.EndsWith("/SailwindCoop-0.20.1.zip", StringComparison.Ordinal), "must pick Full zip, got: " + zipUrl);
            Assert(isExact && shaUrl.EndsWith("/SailwindCoop-0.20.1.zip.sha256", StringComparison.Ordinal),
                "must prefer exact .zip.sha256 over SHA256SUMS.txt, got: " + shaUrl);

            // Fallback to SHA256SUMS.txt when no exact .sha256 asset exists.
            string fallbackJson = @"{
                ""tag_name"": ""v0.20.1"",
                ""assets"": [
                    { ""browser_download_url"": ""https://github.com/pander33/SailwindCoop/releases/download/v0.20.1/SailwindCoop-0.20.1.zip"" },
                    { ""browser_download_url"": ""https://github.com/pander33/SailwindCoop/releases/download/v0.20.1/SHA256SUMS.txt"" }
                ]
            }";
            Assert(UpdateVersionCheck.TryParseReleaseArchive(fallbackJson, "0.20.1", out _, out string fbSha, out bool fbExact, out _),
                "must find archive with SHA256SUMS fallback");
            Assert(!fbExact && fbSha.EndsWith("/SHA256SUMS.txt", StringComparison.Ordinal), "must use SHA256SUMS fallback");

            // Mismatched tag_name or mismatched download tag path must be rejected.
            string wrongTagJson = sampleJson.Replace("\"tag_name\": \"v0.20.1\"", "\"tag_name\": \"v0.20.2\"");
            Assert(!UpdateVersionCheck.TryParseReleaseArchive(wrongTagJson, "0.20.1", out _, out _, out _, out _),
                "mismatched tag_name must be rejected");
            string wrongPathJson = @"{
                ""tag_name"": ""v0.20.1"",
                ""assets"": [
                    { ""browser_download_url"": ""https://github.com/pander33/SailwindCoop/releases/download/v0.19.0/SailwindCoop-0.20.1.zip"" }
                ]
            }";
            Assert(!UpdateVersionCheck.TryParseReleaseArchive(wrongPathJson, "0.20.1", out _, out _, out _, out _),
                "archive under wrong release tag path must be rejected");

            // UTF-8 BOM at the beginning of SHA256SUMS or .sha256 must not break extraction.
            string sums = "\uFEFF0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef *SailwindCoop-0.20.1.zip\n" +
                          "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  SailwindCoop-0.20.1-thunderstore.zip\n";
            Assert(UpdateVersionCheck.TryExtractExpectedSha256(sums, "SailwindCoop-0.20.1.zip", out string hex),
                "must extract matching SHA256 line with leading BOM");
            Assert(hex == "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "wrong sha256 extracted");

            Assert(UpdateVersionCheck.TryParseManifestVersion("{\"name\":\"SailwindCoop\",\"version_number\":\"0.20.1\"}", out string mv) && mv == "0.20.1",
                "must parse valid manifest version");
            Assert(!UpdateVersionCheck.TryParseManifestVersion("{\"version_number\":\"0.20.1-beta\"}", out _),
                "must reject non-plain manifest version");
            Assert(!UpdateVersionCheck.TryParseManifestVersion("{\"other\":{\"version_number\":\"0.20.1\"}}", out _),
                "nested version does not identify this package");
        });

        Test("SelfUpdater verifies the Full asset digest independently of server checksums", () =>
        {
            string path = Path.Combine(workRoot, "digest.zip");
            File.WriteAllText(path, "abc", new UTF8Encoding(false));
            const string hash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
            string other = new string('a', 64);
            const string prefix = "https://github.com/pander33/SailwindCoop/releases/download/v1.2.3/";
            string json = "{\"tag_name\":\"v1.2.3\",\"assets\":[" +
                "{\"digest\":\"sha256:" + other + "\",\"browser_download_url\":\"" + prefix + "SailwindCoop-Server.zip\"}," +
                "{\"browser_download_url\":\"" + prefix + "SailwindCoop-1.2.3.zip\",\"digest\":\"sha256:" + hash + "\"}]}";
            Assert(UpdateVersionCheck.TryParseReleaseArchive(json, "1.2.3", out _, out _, out _, out string digest)
                && digest == hash, "wrong asset digest");
            Assert(!UpdateVersionCheck.TryParseReleaseArchive(json.Replace(hash, "bad"), "1.2.3", out _, out _, out _, out _),
                "malformed asset digest must fail");
            Assert(!UpdateVersionCheck.TryParseReleaseArchive(json.Replace("\"v1.2.3\"", "\"v1.2.3-rc\""), "1.2.3",
                out _, out _, out _, out _), "prerelease tag accepted");
            string serverSums = other + "  SailwindCoop-Server.zip\n";
            SelfUpdater.VerifyArchiveChecksum(path, "1.2.3", digest, serverSums, false);
            SelfUpdater.VerifyArchiveChecksum(path, "1.2.3", "", serverSums, false);
            void ExpectMismatch(string supplied, string sums, bool exact)
            {
                try { SelfUpdater.VerifyArchiveChecksum(path, "1.2.3", supplied, sums, exact); }
                catch (InvalidDataException) { return; }
                throw new Exception("inconsistent checksums accepted");
            }
            ExpectMismatch(other, hash, true);
            ExpectMismatch(hash, other, true);
            ExpectMismatch(hash, "broken  SailwindCoop-1.2.3.zip", false);
            File.AppendAllText(path, "changed");
            ExpectMismatch(hash, serverSums, false);
        });

        Test("A failed queue publication preserves the previous update and its payload", () =>
        {
            string root = Path.Combine(workRoot, "publish");
            string pending = Path.Combine(root, "pending");
            string plugins = Path.Combine(root, "plugins");
            string target = Directory.CreateDirectory(Path.Combine(plugins, "Mod")).FullName;
            ModPendingOp MakeOp(string version)
            {
                string stage = Directory.CreateDirectory(Path.Combine(pending, "staged", version)).FullName;
                File.WriteAllText(Path.Combine(stage, "value"), version);
                return new ModPendingOp { IsFolder = true, StagedPath = stage, TargetPath = target, ReplacePath = target };
            }
            var old = MakeOp("one");
            ModPendingUpdates.WritePending(pending, new[] { old });
            string queue = Path.Combine(pending, ModPendingUpdates.OpsFileName);
            string before = File.ReadAllText(queue);
            string script = Path.Combine(pending, ModPendingUpdates.ScriptFileName);
            foreach (string locked in new[] { script, queue })
            {
                bool failed = false;
                var next = MakeOp("two");
                using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    try { ModPendingUpdates.WritePending(pending, new[] { next }); }
                    catch (IOException) { failed = true; }
                }
                Assert(failed && File.ReadAllText(queue) == before && Directory.Exists(old.StagedPath),
                    "lost old version after write failed: " + locked);
            }
            Assert(ModPendingUpdates.TryApplyPendingNow(pending, plugins) &&
                File.ReadAllText(Path.Combine(target, "value")) == "one", "old queue no longer usable");
        });

        Test("SelfUpdater validates manifest version, protects sibling plugins, and atomically replaces SailwindCoop", () =>
        {
            string root = Path.Combine(workRoot, "selfupdate-" + Guid.NewGuid().ToString("N"));
            string pluginsRoot = Path.Combine(root, "BepInEx", "plugins");
            string currentPlugin = Path.Combine(pluginsRoot, "SailwindCoop");
            string pendingRoot = Path.Combine(root, "pending");
            Directory.CreateDirectory(currentPlugin);
            File.WriteAllText(Path.Combine(currentPlugin, "SailwindCoop.dll"), "OLD_DLL", Encoding.UTF8);
            File.WriteAllText(Path.Combine(currentPlugin, "manifest.json"), "{\"version_number\":\"0.20.0\"}", Encoding.UTF8);

            string plugin = Path.Combine(FindRepoRoot(), "bin", "Full", "SailwindCoop.dll");
            string version;
            using (var asm = Mono.Cecil.AssemblyDefinition.ReadAssembly(plugin))
                version = (string)asm.MainModule.GetType("SailwindCoop.Plugin").Fields.Single(f => f.Name == "Version").Constant;
            string goodZip = Path.Combine(root, "SailwindCoop-" + version + ".zip");
            using (var fs = new FileStream(goodZip, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                AddZipText(zip, "winhttp.dll", "LOADER_IGNORED");
                using (var output = zip.CreateEntry("BepInEx/plugins/SailwindCoop/SailwindCoop.dll").Open())
                using (var input = File.OpenRead(plugin)) input.CopyTo(output);
                AddZipText(zip, "BepInEx/plugins/SailwindCoop/manifest.json", "{\"version_number\":\"" + version + "\"}");
                AddZipText(zip, "BepInEx/plugins/SailwindCoop/native/sailwind_opus.dll", "OPUS_NEW");
            }

            bool incomplete = false;
            try { SelfUpdater.StageFromZip(goodZip, version, pluginsRoot, currentPlugin, pendingRoot); }
            catch (InvalidDataException e) { incomplete = e.Message.Contains("LiteNetLib.dll"); }
            Assert(incomplete && !ModPendingUpdates.HasPending(pendingRoot), "missing transport would break the install");
            using (var fs = new FileStream(goodZip, FileMode.Open, FileAccess.ReadWrite))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Update))
                foreach (string asset in new[] { "LiteNetLib.dll", "Facepunch.Steamworks.Win64.dll", "steam_api64.dll",
                    "native/sailwind_rnnoise.dll", "sounds/landho.wav" })
                    AddZipText(zip, "BepInEx/plugins/SailwindCoop/" + asset, "fixture");

            // Refuse replacing a folder that also holds another loaded BepInEx plugin.
            var sharedPlugins = new List<LoadedPlugin>
            {
                new LoadedPlugin { Guid = "com.sailwind.coop", Name = "SailwindCoop", Location = Path.Combine(currentPlugin, "SailwindCoop.dll") },
                new LoadedPlugin { Guid = "com.example.other", Name = "OtherMod", Location = Path.Combine(currentPlugin, "OtherMod.dll") },
            };
            bool sharedThrew = false;
            try { SelfUpdater.StageFromZip(goodZip, version, pluginsRoot, currentPlugin, pendingRoot, sharedPlugins); }
            catch (InvalidDataException) { sharedThrew = true; }
            Assert(sharedThrew, "must refuse auto-update when another loaded plugin shares the SailwindCoop folder");
            Assert(!ModPendingUpdates.HasPending(pendingRoot), "shared-folder refusal must not queue pending ops");
            ModSessionFilter.PublishActivation(true, "Server", new[] { "other" },
                new[] { new ModSessionFilter.SuppressedPluginLocation { Guid = "other", FullPath = sharedPlugins[1].Location } }, null);
            bool protectedSibling = false;
            try { SelfUpdater.StageFromZip(goodZip, version, pluginsRoot, currentPlugin, pendingRoot); }
            catch (InvalidDataException e) { protectedSibling = e.Message.Contains("suppressed"); }
            finally { ModSessionFilter.PublishActivation(false, "", null, null, null); }
            Assert(protectedSibling && !ModPendingUpdates.HasPending(pendingRoot), "suppressed self-update sibling was not protected");

            // Refuse flat installation directly inside BepInEx/plugins/.
            bool flatThrew = false;
            try { SelfUpdater.StageFromZip(goodZip, version, pluginsRoot, pluginsRoot, pendingRoot, null); }
            catch (InvalidDataException) { flatThrew = true; }
            Assert(flatThrew, "must refuse flat installation directly in BepInEx/plugins");

            // Refuse archive whose manifest.json version does not match targetVersion.
            string wrongManifestZip = Path.Combine(root, "SailwindCoop-wrong-manifest.zip");
            using (var fs = new FileStream(wrongManifestZip, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                AddZipText(zip, "BepInEx/plugins/SailwindCoop/SailwindCoop.dll", "NEW_DLL_0209");
                AddZipText(zip, "BepInEx/plugins/SailwindCoop/manifest.json", "{\"version_number\":\"0.20.9\"}");
            }
            bool manifestThrew = false;
            try { SelfUpdater.StageFromZip(wrongManifestZip, "0.20.1", pluginsRoot, currentPlugin, pendingRoot, null); }
            catch (InvalidDataException) { manifestThrew = true; }
            Assert(manifestThrew, "must reject archive whose manifest version differs from requested version");
            Assert(!ModPendingUpdates.HasPending(pendingRoot), "mismatched manifest must not queue pending ops");

            string wrongBuild = version == "1.2.3" ? "1.2.4" : "1.2.3";
            using (var fs = new FileStream(wrongManifestZip, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                using (var output = zip.CreateEntry("SailwindCoop.dll").Open())
                using (var input = File.OpenRead(plugin)) input.CopyTo(output);
                AddZipText(zip, "manifest.json", "{\"version_number\":\"" + wrongBuild + "\"}");
            }
            bool buildThrew = false;
            try { SelfUpdater.StageFromZip(wrongManifestZip, wrongBuild, pluginsRoot, currentPlugin, pendingRoot); }
            catch (InvalidDataException e) { buildThrew = e.Message.Contains("Full v" + wrongBuild); }
            Assert(buildThrew && !ModPendingUpdates.HasPending(pendingRoot), "manifest must not mask a wrong plugin build");

            // Succeed when only com.sailwind.coop itself is in the folder.
            var ownOnly = new List<LoadedPlugin>
            {
                new LoadedPlugin { Guid = "com.sailwind.coop", Name = "SailwindCoop", Location = Path.Combine(currentPlugin, "SailwindCoop.dll") },
            };
            string avatar = Path.Combine(currentPlugin, "selected_avatar.txt");
            File.WriteAllText(avatar, "before");
            string staged = SelfUpdater.StageFromZip(goodZip, version, pluginsRoot, currentPlugin, pendingRoot, ownOnly);
            File.WriteAllText(avatar, "after");
            File.WriteAllText(Path.Combine(currentPlugin, "local.bak"), "backup");
            string recovery = Directory.CreateDirectory(Path.Combine(pendingRoot, "_backup_recovery")).FullName;
            Assert(Directory.Exists(staged), "staged folder must exist");
            Assert(!File.Exists(Path.Combine(staged, "winhttp.dll")), "loader files outside plugin folder must not be staged");
            Assert(ModPendingUpdates.HasPending(pendingRoot), "pending ops must be queued");

            Directory.CreateDirectory(Path.Combine(pendingRoot, "_selfupdate_tmp"));
            bool applied = ModPendingUpdates.TryApplyPendingNow(pendingRoot, pluginsRoot);
            Assert(applied, "TryApplyPendingNow must apply staged SailwindCoop replacement");
            Assert(!ModPendingUpdates.HasPending(pendingRoot), "pending queue must be empty after apply");
            Assert(!Directory.Exists(Path.Combine(pendingRoot, "_selfupdate_tmp")), "_selfupdate_tmp must be cleaned on apply");
            Assert(File.ReadAllText(avatar) == "after" && File.ReadAllText(Path.Combine(currentPlugin, "local.bak")) == "backup",
                "must preserve local state as of exit");
            Assert(Directory.Exists(recovery), "another operation's recovery backup was erased");
            Assert(File.ReadAllBytes(Path.Combine(currentPlugin, "SailwindCoop.dll")).SequenceEqual(File.ReadAllBytes(plugin)),
                "SailwindCoop.dll must be replaced");
            Assert(File.ReadAllText(Path.Combine(currentPlugin, "native", "sailwind_opus.dll"), Encoding.UTF8) == "OPUS_NEW",
                "nested native asset must be replaced");

            // Zip-slip archive must be rejected before staging.
            string slipZip = Path.Combine(root, "slip.zip");
            using (var fs = new FileStream(slipZip, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                AddZipText(zip, "BepInEx/plugins/SailwindCoop/SailwindCoop.dll", "X");
                AddZipText(zip, "BepInEx/plugins/SailwindCoop/manifest.json", "{\"version_number\":\"0.20.1\"}");
                AddZipText(zip, "BepInEx/plugins/SailwindCoop/../../evil.dll", "EVIL");
            }
            bool slipThrew = false;
            try { SelfUpdater.StageFromZip(slipZip, "0.20.1", pluginsRoot, currentPlugin, pendingRoot, ownOnly); }
            catch (InvalidDataException) { slipThrew = true; }
            Assert(slipThrew, "zip-slip entry must throw InvalidDataException");
            Assert(!ModPendingUpdates.HasPending(pendingRoot), "rejected zip-slip must not queue pending ops");

            // PowerShell applier must exit cleanly and clean temp folders even when ops.tsv is absent (immediate-install relaunch path).
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                string scriptPath = Path.Combine(pendingRoot, ModPendingUpdates.ScriptFileName);
                Assert(File.Exists(scriptPath), "apply.ps1 must have been written");
                Directory.CreateDirectory(Path.Combine(pendingRoot, "_selfupdate_tmp"));
                Directory.CreateDirectory(Path.Combine(pendingRoot, "_trash"));
                string psExe = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    @"WindowsPowerShell\v1.0\powershell.exe");
                if (!File.Exists(psExe)) psExe = "powershell.exe";
                var startInfo = new ProcessStartInfo
                {
                    FileName = psExe,
                    Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + scriptPath +
                                "\" -TargetPid 0 -OpsFile \"" + Path.Combine(pendingRoot, ModPendingUpdates.OpsFileName) +
                                "\" -PluginsRoot \"" + Path.GetFullPath(pluginsRoot).TrimEnd('\\', '/') +
                                "\" -PendingDir \"" + Path.GetFullPath(pendingRoot).TrimEnd('\\', '/') + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                void RunApplier()
                {
                    using (var proc = Process.Start(startInfo))
                        Assert(proc != null && proc.WaitForExit(30000) && proc.ExitCode == 0, "apply.ps1 failed");
                }
                RunApplier();
                Assert(!Directory.Exists(Path.Combine(pendingRoot, "_selfupdate_tmp")),
                    "apply.ps1 must clean _selfupdate_tmp even without ops.tsv");
                Assert(!Directory.Exists(Path.Combine(pendingRoot, "_trash")),
                    "apply.ps1 must clean _trash even without ops.tsv");
                SelfUpdater.StageFromZip(goodZip, version, pluginsRoot, currentPlugin, pendingRoot, ownOnly);
                File.WriteAllText(avatar, "final");
                RunApplier();
                Assert(!ModPendingUpdates.HasPending(pendingRoot) && File.ReadAllText(avatar) == "final" &&
                    File.Exists(Path.Combine(currentPlugin, "local.bak")) && Directory.Exists(recovery),
                    "Windows exit applier must retain the latest avatar, local backups and recovery data");
            }
        });
    }

    private static void AddZipText(ZipArchive zip, string entryName, string content)
    {
        ZipArchiveEntry e = zip.CreateEntry(entryName);
        using (var w = new StreamWriter(e.Open(), new UTF8Encoding(false)))
            w.Write(content);
    }
}
