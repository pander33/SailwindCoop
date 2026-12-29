using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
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
            Assert(SelfUpdater.IsAbsoluteDirectory(workRoot.Replace('\\', '/')) &&
                   !SelfUpdater.IsAbsoluteDirectory("relative/plugins") &&
                   !SelfUpdater.IsAbsoluteDirectory(Path.Combine(workRoot, "..", "escape")),
                "IsAbsoluteDirectory must accept forward-slash absolute paths and reject relative/traversal paths");
            Assert(ModPendingUpdates.TryResolveManualPatcherPath(
                    Path.Combine(workRoot, "fwd").Replace('\\', '/'),
                    Path.Combine(workRoot, "fwd", "BepInEx").Replace('\\', '/'),
                    Path.Combine(workRoot, "fwd", "BepInEx", "plugins").Replace('\\', '/'),
                    out string fwdPatcher) &&
                   fwdPatcher == Path.Combine(workRoot, "fwd", "BepInEx", "patchers", "SailwindCoop", "SailwindCoop.Patcher.dll"),
                "TryResolveManualPatcherPath must accept forward-slash canonical absolute paths");
            Assert(!ModPendingUpdates.TryResolveManualPatcherPath("fwd", "fwd/BepInEx", "fwd/BepInEx/plugins", out _),
                "TryResolveManualPatcherPath must reject relative paths");
            Assert(ModVersions.SuggestedRelease("0.20.1", "0.20.0") == "0.20.1" &&
                   ModVersions.SuggestedRelease("0.19.0", "0.20.0") == "0.19.0" &&
                   ModVersions.SuggestedRelease("0.20.0", "0.20.0") == "" &&
                   ModVersions.SuggestedRelease("", "0.20.0") == "" &&
                   ModVersions.SuggestedRelease("0.20.1/other", "0.20.0") == "", "Only offer different, valid server releases in either direction");
            Assert(ModVersions.SuggestedAdvertisedRelease("v0.20.3", "0.20.2") == "0.20.3" &&
                   ModVersions.SuggestedAdvertisedRelease("V0.20.1", "0.20.2") == "0.20.1" &&
                   ModVersions.SuggestedAdvertisedRelease(" 0.20.1 ", "0.20.2") == "0.20.1" &&
                   ModVersions.SuggestedAdvertisedRelease("v0.20.2", "0.20.2") == "" &&
                   ModVersions.SuggestedAdvertisedRelease("v0.020.02", "0.20.2") == "" &&
                   ModVersions.SuggestedAdvertisedRelease("v0.20.3\n", "0.20.2") == "" &&
                   ModVersions.SuggestedAdvertisedRelease("", "0.20.2") == "" &&
                   ModVersions.SuggestedAdvertisedRelease("v0.20.3-beta.1", "0.20.2") == "" &&
                   ModVersions.SuggestedAdvertisedRelease("v", "0.20.2") == "",
                "SuggestedAdvertisedRelease must normalize leading v/V, allow upgrades/downgrades, and reject missing/non-plain/same versions");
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
                RunWindowsApplier(pendingRoot, pluginsRoot);
                Assert(!Directory.Exists(Path.Combine(pendingRoot, "_selfupdate_tmp")),
                    "apply.ps1 must clean _selfupdate_tmp even without ops.tsv");
                Assert(!Directory.Exists(Path.Combine(pendingRoot, "_trash")),
                    "apply.ps1 must clean _trash even without ops.tsv");
                SelfUpdater.StageFromZip(goodZip, version, pluginsRoot, currentPlugin, pendingRoot, ownOnly);
                File.WriteAllText(avatar, "final");
                RunWindowsApplier(pendingRoot, pluginsRoot);
                Assert(!ModPendingUpdates.HasPending(pendingRoot) && File.ReadAllText(avatar) == "final" &&
                    File.Exists(Path.Combine(currentPlugin, "local.bak")) && Directory.Exists(recovery),
                    "Windows exit applier must retain the latest avatar, local backups and recovery data");
            }
        });

        Test("Native protocol mismatch pages keep instructions, progress and errors visible", () =>
            WithRuntimeAssembly(assembly =>
            {
                const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
                var type = assembly.GetType("SailwindCoop.Runtime.GameMenuUI", true);
                object Empty(Type t) => System.Runtime.Serialization.FormatterServices.GetUninitializedObject(t);
                var menu = Empty(type);
                var window = Empty(type.GetField("_window", hidden).FieldType);
                type.GetField("_window", hidden).SetValue(menu, window);
                type.GetField("_coop", hidden).SetValue(menu, Empty(type.GetField("_coop", hidden).FieldType));
                var snapshot = window.GetType().GetField("_viewSelfUpdate", hidden);
                var build = type.GetMethod("BuildVersionMismatchPage", hidden);
                var wrap = type.GetMethod("Wrap", BindingFlags.Static | BindingFlags.NonPublic);
                var prompt = Activator.CreateInstance(type.GetNestedType("VersionMismatchPrompt", BindingFlags.NonPublic), true);
                prompt.GetType().GetField("ServerName", hidden).SetValue(prompt, "<size=99>" + new string('x', 90));
                prompt.GetType().GetField("Reason", hidden).SetValue(prompt, "Protocol mismatch: " + new string('y', 80));
                void Check(string version, bool failedJoin, string state, int count, string label, string expected, string active = null)
                {
                    prompt.GetType().GetField("TargetVersion", hidden).SetValue(prompt, version);
                    object update = Activator.CreateInstance(snapshot.FieldType);
                    var stateField = snapshot.FieldType.GetField("State");
                    stateField.SetValue(update, Enum.Parse(stateField.FieldType, state));
                    snapshot.FieldType.GetField("ActiveVersion").SetValue(update, active ?? version);
                    snapshot.FieldType.GetField("StatusText").SetValue(update, "In progress");
                    snapshot.FieldType.GetField("ErrorText").SetValue(update, "Archive missing");
                    snapshot.SetValue(window, update);
                    var rows = (System.Collections.IList)Activator.CreateInstance(build.GetParameters()[1].ParameterType);
                    object[] args = { prompt, rows, null, failedJoin };
                    string body = (string)build.Invoke(menu, args);
                    string shown = (string)wrap.Invoke(null, new object[] { body, 54, 8 });
                    string primary = (string)args[2].GetType().GetField("Label", hidden).GetValue(args[2]);
                    Assert((bool)type.GetField("_legacyPromptLayout", hidden).GetValue(menu) && rows.Count == count &&
                        primary == label && shown.Contains(expected) && !shown.Contains("<size="), primary + ": " + shown);
                    if (active != null)
                        Assert(shown.Contains("Server runs v" + version) && shown.Contains("Updating to v" + active),
                            "different server and active versions were conflated: " + shown);
                }
                Check("0.19.0", false, "Idle", 1, "Switch to v0.19.0 (GitHub)", "Server runs v0.19.0");
                Check("0.21.0", true, "Failed", 2, "Switch to v0.21.0 (GitHub)", "Archive missing");
                Check("0.21.0", true, "Downloading", 0, "Back to the list", "In progress");
                Check("0.19.0", true, "Downloading", 0, "Back to the list", "In progress", "0.21.0");
                Check("", false, "Idle", 0, "Back", "install it manually");
            }));

        RunPatcherUpdateTests(workRoot);
    }

    private static void RunWindowsApplier(string pending, string plugins, string protectedPath = null,
        string stagedFilter = null, string filterTarget = null, string manualPatcherPath = null)
    {
        string psExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            @"WindowsPowerShell\v1.0\powershell.exe");
        var startInfo = new ProcessStartInfo
        {
            FileName = File.Exists(psExe) ? psExe : "powershell.exe",
            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" +
                Path.Combine(pending, ModPendingUpdates.ScriptFileName) +
                "\" -TargetPid 0 -OpsFile \"" + Path.Combine(pending, ModPendingUpdates.OpsFileName) +
                "\" -PluginsRoot \"" + plugins + "\" -PendingDir \"" + pending + "\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (manualPatcherPath != null)
            startInfo.Arguments += " -ManualPatcherPath \"" + manualPatcherPath + "\"";
        if (stagedFilter != null)
            startInfo.Arguments += " -StagedSessionFilter \"" + stagedFilter + "\" -SessionFilterTarget \"" + filterTarget + "\"";
        const string key = "SAILWINDCOOP_PROTECTED_PLUGINS";
        startInfo.EnvironmentVariables.Remove(key);
        if (protectedPath != null)
            startInfo.EnvironmentVariables[key] = Convert.ToBase64String(Encoding.UTF8.GetBytes(protectedPath));
        using (var proc = Process.Start(startInfo))
            Assert(proc != null && proc.WaitForExit(30000) && proc.ExitCode == 0, "apply.ps1 failed");
    }

    private static void RunPatcherUpdateTests(string workRoot)
    {
        Test("Wine and Proton environment markers disable the Windows helper", () =>
        {
            foreach (string marker in new[] { "STEAM_COMPAT_DATA_PATH", "PROTON_VERSION", "WINEPREFIX", "WINELOADER" })
            {
                string previous = Environment.GetEnvironmentVariable(marker);
                try
                {
                    Environment.SetEnvironmentVariable(marker, "fixture");
                    Assert(!ModPendingUpdates.CanRelaunchHelper(), "ignored " + marker);
                }
                finally { Environment.SetEnvironmentVariable(marker, previous); }
            }
        });

        string root = Directory.CreateDirectory(Path.Combine(workRoot, "patcher updates")).FullName;
        string plugin = Path.Combine(FindRepoRoot(), "bin", "Full", "SailwindCoop.dll");
        string patcher = Path.Combine(FindRepoRoot(), "bin", "Patcher", "SailwindCoop.Patcher.dll");
        string version;
        using (var asm = Mono.Cecil.AssemblyDefinition.ReadAssembly(plugin))
            version = (string)asm.MainModule.GetType("SailwindCoop.Plugin").Fields.Single(f => f.Name == "Version").Constant;

        string MakeZip(string name, byte[] payload)
        {
            string path = Path.Combine(root, name + ".zip");
            using var zip = new ZipArchive(File.Create(path), ZipArchiveMode.Create);
            const string prefix = "BepInEx/plugins/SailwindCoop/";
            using (var output = zip.CreateEntry(prefix + "SailwindCoop.dll").Open())
            using (var input = File.OpenRead(plugin)) input.CopyTo(output);
            AddZipText(zip, prefix + "manifest.json", "{\"version_number\":\"" + version + "\"}");
            foreach (string asset in new[] { "LiteNetLib.dll", "Facepunch.Steamworks.Win64.dll", "steam_api64.dll",
                "native/sailwind_opus.dll", "native/sailwind_rnnoise.dll", "sounds/landho.wav" })
                AddZipText(zip, prefix + asset, "fixture");
            if (payload != null)
                using (var output = zip.CreateEntry("BepInEx/patchers/SailwindCoop/SailwindCoop.Patcher.dll").Open())
                    output.Write(payload, 0, payload.Length);
            return path;
        }

        Test("Manual patcher eligibility requires the actual game BepInEx and an absolute matching plugins root", () =>
        {
            string game = Directory.CreateDirectory(Path.Combine(root, "manual")).FullName;
            string bep = Path.Combine(game, "BepInEx");
            string plugins = Directory.CreateDirectory(Path.Combine(bep, "plugins")).FullName;
            string other = Path.Combine(root, "external", "BepInEx");
            string sep = Path.DirectorySeparatorChar.ToString();
            Assert(ModPendingUpdates.TryResolveManualPatcherPath(game + sep, bep + sep, plugins + sep, out _) &&
                !ModPendingUpdates.TryResolveManualPatcherPath("", bep, plugins, out _) &&
                !ModPendingUpdates.TryResolveManualPatcherPath(game, other, Path.Combine(other, "plugins"), out _) &&
                !ModPendingUpdates.TryResolveManualPatcherPath(game, bep, Path.Combine(other, "plugins"), out _) &&
                !ModPendingUpdates.TryResolveVerifiedPatcherPath(Path.Combine("relative", "plugins"), out _),
                "manual-install boundary failed");
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                Assert(ModPendingUpdates.TryResolveManualPatcherPath(game, bep.ToUpperInvariant(), plugins, out _),
                    "Windows comparison should ignore case");
            string instance = Directory.CreateDirectory(Path.Combine(root, "pack", "instance")).FullName;
            string managed = Path.Combine(instance, "BepInEx");
            File.WriteAllText(Path.Combine(root, "pack", "modpack.json"), "{}");
            Assert(!ModPendingUpdates.TryResolveManualPatcherPath(instance, managed, Path.Combine(managed, "plugins"), out _),
                "restored instance allowed");
        });

        string release = MakeZip("release", File.ReadAllBytes(patcher));
        string legacy = MakeZip("legacy", null);
        Test("SelfUpdater rejects unverified patcher destinations and malformed, spoofed or oversized DLLs", () =>
        {
            string plugins = Path.Combine(root, "bad", "BepInEx", "plugins");
            string target = Directory.CreateDirectory(Path.Combine(plugins, "SailwindCoop")).FullName;
            string pending = Path.Combine(root, "bad", "pending");
            string staged = Path.Combine(pending, "staged");
            Assert(ModPendingUpdates.TryResolveVerifiedPatcherPath(plugins + Path.DirectorySeparatorChar, out string allowed) &&
                !ModPendingUpdates.TryResolveVerifiedPatcherPath(target, out _) &&
                !ModPendingUpdates.TryResolveVerifiedPatcherPath("plugins", out _) &&
                !ModPendingUpdates.TryResolveVerifiedPatcherPath(Path.Combine(root, "bad", "plugins"), out _) &&
                !SelfUpdater.IsAbsoluteDirectory("") && !SelfUpdater.IsAbsoluteDirectory("relative"),
                "invalid plugins root accepted");
            void Reject(string zip, string destination)
            {
                try { SelfUpdater.StageFromZip(zip, version, plugins, target, pending, patcherTargetPath: destination); }
                catch (InvalidDataException)
                {
                    Assert(!ModPendingUpdates.HasPending(pending) &&
                        (!Directory.Exists(staged) || !Directory.EnumerateFileSystemEntries(staged).Any()),
                        "failed staging left pending files");
                    return;
                }
                throw new Exception("accepted invalid patcher: " + zip + " -> " + destination);
            }
            Reject(release, Path.Combine(plugins, "other.dll"));
            Reject(release, allowed + "\"");
            Reject(MakeZip("malformed", new byte[] { 1, 2 }), allowed);
            Reject(MakeZip("spoofed", File.ReadAllBytes(plugin)), allowed);
            Reject(MakeZip("oversized", new byte[4 * 1024 * 1024 + 1]), allowed);
            void RejectModified(string name, Action<Mono.Cecil.TypeDefinition> change)
            {
                using var asm = Mono.Cecil.AssemblyDefinition.ReadAssembly(patcher);
                using var bad = new MemoryStream();
                change(asm.MainModule.GetType("SailwindCoop.Patcher.ServerModVersions"));
                asm.Write(bad);
                Reject(MakeZip(name, bad.ToArray()), allowed);
            }
            RejectModified("bad-entry-point", t => t.Methods.Single(m => m.Name == "Patch").IsPrivate = true);
            RejectModified("renamed-getter", t => t.Properties.Single(p => p.Name == "TargetDLLs").GetMethod.Name = "Other");
            RejectModified("empty-body", t =>
            {
                var method = t.Methods.Single(m => m.Name == "Initialize");
                method.Body = new Mono.Cecil.Cil.MethodBody(method);
            });
            RejectModified("wrong-cecil", t =>
                t.Methods.Single(m => m.Name == "Patch").Parameters[0].ParameterType.Scope = t.Module);
            string duplicate = MakeZip("duplicate", File.ReadAllBytes(patcher));
            using (var zip = new ZipArchive(File.Open(duplicate, FileMode.Open, FileAccess.ReadWrite), ZipArchiveMode.Update))
                AddZipText(zip, "BepInEx/patchers/SailwindCoop/SailwindCoop.Patcher.dll", "second");
            Reject(duplicate, allowed);
            Directory.CreateDirectory(allowed);
            Reject(release, allowed);
        });

        Test("Failed patcher validation or queue publication preserves the staged pair without orphans", () =>
        {
            string home = Path.Combine(root, "preserve");
            string plugins = Path.Combine(home, "BepInEx", "plugins");
            string target = Directory.CreateDirectory(Path.Combine(plugins, "SailwindCoop")).FullName;
            string pending = Path.Combine(home, "pending");
            string queue = Path.Combine(pending, ModPendingUpdates.OpsFileName);
            Assert(ModPendingUpdates.TryResolveVerifiedPatcherPath(plugins, out string installed), "manual path unavailable");
            string before = SelfUpdater.StageFromZip(release, version, plugins, target, pending, patcherTargetPath: installed);
            string contents = File.ReadAllText(queue);
            void ExpectFailure(string zip)
            {
                bool failed = false;
                try { SelfUpdater.StageFromZip(zip, version, plugins, target, pending, patcherTargetPath: installed); }
                catch (InvalidDataException) { failed = true; }
                catch (IOException) { failed = true; }
                string[] files = Directory.GetFileSystemEntries(Path.Combine(pending, "staged"));
                Assert(failed && File.ReadAllText(queue) == contents && files.Length == 2 && files.Contains(before) &&
                    files.Contains(before + ModPendingUpdates.PatcherSuffix) && !Directory.EnumerateFiles(pending, "*.tmp").Any(),
                    "queue or payload lost after " + zip);
            }
            ExpectFailure(MakeZip("invalid-replacement", new byte[] { 1 }));
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                using (File.Open(queue, FileMode.Open, FileAccess.Read, FileShare.Read)) ExpectFailure(release);
        });

        Test("Managed installs and older releases update only the plugin and supersede any old patcher", () =>
        {
            string plugins = Path.Combine(root, "old", "BepInEx", "plugins");
            string target = Directory.CreateDirectory(Path.Combine(plugins, "SailwindCoop")).FullName;
            string pending = Path.Combine(root, "old", "pending");
            string queue = Path.Combine(pending, ModPendingUpdates.OpsFileName);
            string installed = Path.Combine(root, "old", "BepInEx", "patchers", "SailwindCoop", "SailwindCoop.Patcher.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(installed));
            File.WriteAllText(installed, "unchanged");
            void AssertPluginOnly()
            {
                Assert(File.ReadAllLines(queue).Single().EndsWith("\tSELF") &&
                    !Directory.EnumerateFiles(Path.Combine(pending, "staged")).Any(), "unexpected staged patcher");
                Assert(ModPendingUpdates.TryApplyPendingNow(pending, plugins) && !File.Exists(queue) &&
                    File.ReadAllText(installed) == "unchanged", "plugin-only update changed the patcher");
            }
            SelfUpdater.StageFromZip(release, version, plugins, target, pending, patcherTargetPath: null);
            AssertPluginOnly();
            SelfUpdater.StageFromZip(release, version, plugins, target, pending, patcherTargetPath: installed);
            SelfUpdater.StageFromZip(legacy, version, plugins, target, pending, patcherTargetPath: installed);
            AssertPluginOnly();
        });

        foreach (string mode in new[] { "CSharp", "PowerShell", "Proton" })
        {
            if (mode == "PowerShell" && Environment.OSVersion.Platform != PlatformID.Win32NT) continue;
            if (mode != "CSharp") Test(mode + " publishes manual filters atomically and recovers after failure", () =>
            {
                string home = Directory.CreateDirectory(Path.Combine(root, mode + "-filter")).FullName;
                string pending = Directory.CreateDirectory(Path.Combine(home, "pending")).FullName;
                string plugins = Directory.CreateDirectory(Path.Combine(home, "plugins")).FullName;
                string staged = Path.Combine(home, "filter.tsv");
                string target = ModSessionFilter.ManualFilePath(Path.Combine(home, "session-filters"));
                if (mode == "PowerShell")
                {
                    string script = (string)typeof(ModPendingUpdates).GetField("ApplyScriptBody",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetRawConstantValue();
                    File.WriteAllText(Path.Combine(pending, ModPendingUpdates.ScriptFileName), script, new UTF8Encoding(false));
                }
                void Publish()
                {
                    if (mode == "PowerShell") RunWindowsApplier(pending, plugins, null, staged, target);
                    else
                    {
                        ModPendingUpdates.RelaunchHelperOverride = () => false;
                        try { ModPendingUpdates.LaunchOnExit(pending, plugins,
                            stagedSessionFilterPath: staged, sessionFilterTargetPath: target); }
                        finally { ModPendingUpdates.RelaunchHelperOverride = null; }
                    }
                }
                File.WriteAllText(staged, "first");
                string parent = Path.GetDirectoryName(target);
                File.WriteAllText(parent, "occupied");
                Publish();
                Assert(File.ReadAllText(parent) == "occupied" && File.ReadAllText(staged) == "first",
                    "directory creation failure discarded the staged filter");
                File.Delete(parent);
                Publish();
                Assert(File.ReadAllText(target) == "first" && !File.Exists(staged), "missing filter directory");
                File.WriteAllText(staged, "second");
                if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                {
                    File.SetAttributes(target, FileAttributes.ReadOnly);
                    try { Publish(); }
                    finally { File.SetAttributes(target, FileAttributes.Normal); }
                    Assert(File.ReadAllText(target) == "first" && File.ReadAllText(staged) == "second" &&
                        !Directory.EnumerateFiles(Path.GetDirectoryName(target), "*.tmp").Any(),
                        "failed publication did not preserve the old and staged filters");
                }
                Publish();
                Assert(File.ReadAllText(target) == "second" && !File.Exists(staged), "failed to retry publication");
            });

            Test(mode + " applies the paired manual plugin and patcher update in order", () =>
            {
                string home = Directory.CreateDirectory(Path.Combine(root, mode)).FullName;
                string plugins = Path.Combine(home, "BepInEx", "plugins");
                string target = Directory.CreateDirectory(Path.Combine(plugins, "SailwindCoop")).FullName;
                string dll = Path.Combine(target, "SailwindCoop.dll");
                string installed = Path.Combine(home, "BepInEx", "patchers", "SailwindCoop", "SailwindCoop.Patcher.dll");
                string pending = Path.Combine(home, "pending");
                string queue = Path.Combine(pending, ModPendingUpdates.OpsFileName);
                string filter = Path.Combine(home, "staged filter.tsv");
                string manual = ModSessionFilter.ManualFilePath(home);
                File.WriteAllText(dll, "old plugin");
                File.WriteAllText(filter, "new filter");
                File.WriteAllText(manual, "old filter");
                SelfUpdater.StageFromZip(release, version, plugins, target, pending, patcherTargetPath: installed);
                string[] lines = File.ReadAllLines(queue);
                string staged = lines[1].Split('\t')[1];
                Assert(lines.Length == 2 && lines[0].StartsWith("FOLDER\t") && lines[0].EndsWith("\tSELF") &&
                    lines[1] == "PATCHER\t" + staged + "\t" + installed + "\t" + installed &&
                    File.ReadAllBytes(staged).SequenceEqual(File.ReadAllBytes(patcher)), "wrong paired queue");
                if (mode == "Proton")
                {
                    var logs = new List<string>();
                    ModPendingUpdates.RelaunchHelperOverride = () => false;
                    try
                    {
                        ModPendingUpdates.LaunchOnExit(pending, plugins, logs.Add,
                            stagedSessionFilterPath: filter, sessionFilterTargetPath: manual, manualPatcherPath: installed);
                        Assert(!File.Exists(filter) && File.ReadAllText(manual) == "new filter", "first filter was not published");
                        File.WriteAllText(manual, "stale");
                        File.WriteAllText(filter, "new filter");
                        ModPendingUpdates.LaunchOnExit(pending, plugins, logs.Add,
                            stagedSessionFilterPath: filter, sessionFilterTargetPath: manual, manualPatcherPath: installed);
                    }
                    finally { ModPendingUpdates.RelaunchHelperOverride = null; }
                    Assert(logs.Count == 0, string.Join("; ", logs));
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(installed));
                    File.WriteAllText(installed, "old patcher");
                    void Apply(string blocked = null, bool manualInstall = true)
                    {
                        string authorized = manualInstall ? installed : null;
                        if (mode == "PowerShell")
                        {
                            RunWindowsApplier(pending, plugins, blocked, filter, manual, authorized);
                            return;
                        }
                        if (blocked != null)
                            ModSessionFilter.PublishActivation(true, "Server", new[] { "other" },
                                new[] { new ModSessionFilter.SuppressedPluginLocation { Guid = "other", FullPath = blocked } }, null);
                        try { ModPendingUpdates.TryApplyPendingNow(pending, plugins, manualPatcherPath: authorized); }
                        finally { ModSessionFilter.PublishActivation(false, "", null, null, null); }
                    }
                    Apply(manualInstall: false);
                    Assert(File.ReadAllLines(queue).SequenceEqual(lines) && File.ReadAllText(dll) == "old plugin" &&
                        File.ReadAllText(installed) == "old patcher", "queue authorized its own patcher in an external profile");
                    Apply(dll);
                    Assert(File.ReadAllLines(queue).SequenceEqual(lines) && File.Exists(staged) &&
                        File.ReadAllText(dll) == "old plugin" && File.ReadAllText(installed) == "old patcher",
                        "patcher advanced despite failed SELF");
                    string outside = Path.Combine(home, "other.dll");
                    File.WriteAllText(outside, "unrelated");
                    string[] invalid = {
                        "PATCHER\t" + staged + "\t" + outside + "\t" + outside,
                        "PATCHER\t" + staged + "\t" + installed + "\t" + outside,
                        "PATCHER\t" + staged + "\t" + dll + "\t" + installed,
                        "PATCHER\t" + outside + "\t" + installed + "\t" + installed,
                        "PATCHER\t" + lines[0].Split('\t')[1] + "\t" + installed + "\t" + installed,
                    };
                    foreach (string op in invalid)
                    {
                        string[] pair = { lines[0], op };
                        File.WriteAllLines(queue, pair);
                        Apply();
                        Assert(File.ReadAllLines(queue).SequenceEqual(pair) && File.Exists(staged) &&
                            File.ReadAllText(dll) == "old plugin" && File.ReadAllText(outside) == "unrelated" &&
                            File.ReadAllText(installed) == "old patcher", "invalid pair applied: " + op);
                    }
                    File.WriteAllLines(queue, new[] { lines[1] });
                    Apply();
                    Assert(File.ReadAllLines(queue).Single() == lines[1] && File.ReadAllText(installed) == "old patcher",
                        "orphan patcher applied");
                    File.WriteAllLines(queue, lines);
                    Apply(installed);
                    Assert(File.ReadAllLines(queue).SequenceEqual(lines) && File.ReadAllText(dll) == "old plugin" &&
                        File.ReadAllText(manual) == "old filter", "protected patcher allowed a partial update");
                    if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                    {
                        using (File.Open(dll, FileMode.Open, FileAccess.Read, FileShare.Read)) Apply();
                        Assert(File.ReadAllLines(queue).SequenceEqual(lines) && File.Exists(staged) &&
                            File.ReadAllText(dll) == "old plugin" && File.ReadAllText(installed) == "old patcher" &&
                            File.ReadAllText(manual) == "old filter", "locked SELF advanced the patcher");
                        using (File.Open(installed, FileMode.Open, FileAccess.Read, FileShare.Read)) Apply();
                        Assert(File.ReadAllLines(queue).SequenceEqual(lines) && File.Exists(staged) &&
                            File.ReadAllText(dll) == "old plugin" && File.ReadAllText(installed) == "old patcher" &&
                            File.ReadAllText(manual) == "old filter", "locked patcher did not roll back both files");

                        string linked = Path.GetDirectoryName(installed);
                        string redirected = Path.Combine(home, "redirected");
                        Directory.Move(linked, redirected);
                        var junction = new ProcessStartInfo
                        {
                            FileName = "powershell.exe",
                            Arguments = "-NoProfile -NonInteractive -Command \"New-Item -ItemType Junction -Path $env:SMOKE_LINK -Target $env:SMOKE_DEST -ErrorAction Stop | Out-Null\"",
                            UseShellExecute = false, CreateNoWindow = true,
                        };
                        junction.EnvironmentVariables["SMOKE_LINK"] = linked;
                        junction.EnvironmentVariables["SMOKE_DEST"] = redirected;
                        using (var proc = Process.Start(junction))
                            Assert(proc.WaitForExit(15000) && proc.ExitCode == 0, "could not create fixture junction");
                        try
                        {
                            Assert(!ModPendingUpdates.TryResolveVerifiedPatcherPath(plugins, out _), "junction allowed at staging");
                            Apply();
                            Assert(File.ReadAllLines(queue).SequenceEqual(lines) && File.Exists(staged) &&
                                File.ReadAllText(dll) == "old plugin" && File.ReadAllText(installed) == "old patcher",
                                "patcher escaped through junction");
                        }
                        finally
                        {
                            Directory.Delete(linked, false);
                            Directory.Move(redirected, linked);
                        }
                    }
                    Apply();
                }
                Assert(!File.Exists(queue) && !File.Exists(staged) && !Directory.EnumerateFileSystemEntries(pending, "_backup_*").Any() &&
                    File.ReadAllBytes(installed).SequenceEqual(File.ReadAllBytes(patcher)) &&
                    File.ReadAllBytes(dll).SequenceEqual(File.ReadAllBytes(plugin)), "failed to install the pair");
                if (mode != "CSharp")
                    Assert(!File.Exists(filter) && File.ReadAllText(manual) == "new filter", "old manual filter survived");
            });
        }
    }

    private static void AddZipText(ZipArchive zip, string entryName, string content)
    {
        ZipArchiveEntry e = zip.CreateEntry(entryName);
        using (var w = new StreamWriter(e.Open(), new UTF8Encoding(false)))
            w.Write(content);
    }
}
