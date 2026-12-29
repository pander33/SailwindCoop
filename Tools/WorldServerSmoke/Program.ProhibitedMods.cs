using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using static SailwindCoop.Net.DedicatedManifestMeta;

internal static partial class Program
{
    private static void AssertProhibited(ModManifestMsg manifest, string policy, params string[] expected)
    {
        Assert(manifest != null, "A prohibited plugin alone must trigger the manifest");
        var parsed = ReadProhibitedMods(manifest.Settings);
        Assert(parsed.IsAuthoritativeComplete && parsed.Policy == policy && parsed.Total == expected.Length &&
            new HashSet<string>(expected, StringComparer.OrdinalIgnoreCase).SetEquals(parsed.Guids),
            $"Expected {policy} for {string.Join(", ", expected)}, got {parsed.Policy} for {string.Join(", ", parsed.Guids)}");
    }

    private static void TestProhibitedModRows()
    {
        string full = new string('a', ModLimits.MaxTextChars);
        var rows = PackProhibitedMods(new[] { " Example.A ", "example.a", "b", full }, 2, out int total, out bool complete);
        Assert(complete && total == 3 && rows.Count == 2 && rows[0].Value == "Example.A\nb" && rows[1].Value == full,
            "Trim and deduplicate, preserving whole GUIDs at the text limit");
        var partial = PackProhibitedMods(new[] { full + "b", "x\ny", "x\ry", "x\ty", "ok" }, 10, out total, out complete);
        Assert(!complete && total == 5 && partial.Single().Value == "ok", "Unrepresentable GUIDs count but never get clipped");
        partial = PackProhibitedMods(new[] { full, "b", "B", "c" }, 1, out total, out complete);
        Assert(!complete && total == 3 && partial.Single().Value == full, "Count distinct GUIDs beyond the row cap");

        ModSetting Meta(string key, string value) =>
            new ModSetting { Guid = MetaGuid, Section = Section, Key = key, Value = value };
        rows.Add(Meta(ProhibitedModsTotalKey, "3"));
        rows.Add(Meta(ProhibitedModsCompleteKey, "true"));
        rows.Add(Meta(ProhibitedModsPolicyKey, "refuse"));
        var writer = new NetDataWriter();
        new ModManifestMsg { Settings = rows.ToArray() }.Serialize(writer);
        var read = (ModManifestMsg)Protocol.ReadBody(MsgType.ModManifest, new NetDataReader(writer.CopyData()));
        AssertProhibited(read, "refuse", "Example.A", "b", full);
        Assert(!ReadProhibitedMods(null).HasMetadata && !ReadProhibitedMods(PackUnknownMods(new[] { "a" }).ToArray()).HasMetadata,
            "Older manifests are never authoritative");
        foreach (var bad in new[]
        {
            Meta(ProhibitedModsTotalKey, "x"), Meta(ProhibitedModsTotalKey, "2"), Meta(ProhibitedModsCompleteKey, "yes"),
            Meta(ProhibitedModsPolicyKey, "allow"), Meta(ProhibitedModsKeyPrefix + "0", "a\nA"),
            Meta(ProhibitedModsKeyPrefix + "0", "a\tq\nb"), Meta(ProhibitedModsKeyPrefix + "1", full + "x")
        })
        {
            var changed = rows.Select(r => r.Key == bad.Key ? bad : r).ToArray();
            Assert(!ReadProhibitedMods(changed).Complete, "Malformed " + bad.Key);
        }
        Assert(!ReadProhibitedMods(rows.Take(4).ToArray()).Complete &&
            !ReadProhibitedMods(rows.Append(Meta(ProhibitedModsPolicyKey, "ask")).ToArray()).Complete &&
            !ReadProhibitedMods(rows.Append(Meta(ProhibitedModsKeyPrefix + "0", "different")).ToArray()).Complete &&
            !ReadProhibitedMods(rows.Append(Meta(ProhibitedModsKeyPrefix + "x", "a")).ToArray()).Complete,
            "Missing headers, contradictory duplicates and invalid indices invalidate the declaration");
    }

    private static void TestProhibitedModBudget()
    {
        var cfg = new ServerConfig { RequiredModGuids = new List<string> { "required@1.2" }, ServerModVersion = "0.20.2" };
        var sharing = new ServerModSharing(cfg, "");
        var catalog = new ServerModCatalogSnapshot { Entries = new[] { new ModEntry { Plugins = new[]
            { new ModPlugin { Guid = EncounterGuid } } } } };
        var rule = new ModSetting { Guid = MetaGuid, Section = Section, Key = RuleProfileKey + EncounterGuid, Value = "first" };
        string full = new string('a', ModLimits.MaxTextChars);
        var extras = new List<string> { MetaGuid, "com.sailwind.coop.devconsole", "REQUIRED", EncounterGuid, full, "other" };
        ModSetting[] Build(List<ModSetting> source) => sharing.BuildManifestSettings("", "blocked", new[] { rule }, source,
            catalog, new List<ModCapabilityEntry> { new ModCapabilityEntry { Guid = "other" } }, prohibitedMods: extras);
        var normal = Build(new List<ModSetting>());
        AssertProhibited(new ModManifestMsg { Settings = normal }, "refuse", full, "other");
        Assert(normal.Any(r => r.Key == CoopVersionKey) && ReadUnknownMods(normal).Single() == "other", "Keep legacy metadata");
        Assert(ReadProhibitedMods(normal).KeepGuids.Contains("required"), "Unshared requirements must survive dependency planning");
        int fixedCount = normal.Count(r => !r.Key.StartsWith(ProhibitedModsKeyPrefix) && !r.Key.StartsWith(ProtectedModsKeyPrefix) &&
            !r.Key.StartsWith(UnknownModsKeyPrefix) && r.Key != CoopVersionKey);
        for (int slots = 0; slots <= 6; slots++)
        {
            var shared = Enumerable.Range(0, ModLimits.MaxSettings - fixedCount - slots)
                .Select(i => new ModSetting { Guid = "simulation", Key = "k" + i }).ToList();
            var settings = Build(shared);
            var parsed = ReadProhibitedMods(settings);
            Assert(settings.Length == ModLimits.MaxSettings && shared.All(settings.Contains) && settings.Contains(rule) &&
                settings.Any(r => r.Section == ModPlayableAssets.OwnerSection) && settings.Any(r => r.Key == BlockingProblemKeyPrefix + "0"),
                "Budget must preserve simulation, rule, owner and problem rows");
            Assert(parsed.IsAuthoritativeComplete == (slots == 6) && parsed.HasMetadata == (slots > 0) &&
                (slots == 0 || parsed.Total == 2) && parsed.Guids.Count == Math.Max(0, slots - 4),
                "Accurate declaration with " + slots + " free slots");
        }
        var ask = sharing.BuildManifestSettings("", "", sourceSettings: Enumerable.Range(0, ModLimits.MaxSettings - 5)
            .Select(i => new ModSetting { Guid = "simulation", Key = "k" + i }).ToList(),
            unknownMods: new List<ModCapabilityEntry> { new ModCapabilityEntry { Guid = "extra" } }, askUnknownMods: true,
            prohibitedMods: new List<string> { "extra" }, prohibitedPolicy: ProhibitedPolicyAsk);
        Assert(AsksAboutUnknownMods(ask) && ReadUnknownMods(ask).Single() == "extra" && !ReadProhibitedMods(ask).Complete,
            "The optional offer must not displace a required consent prompt");
    }

    private static void TestProhibitedModAdmission(string tempRoot)
    {
        const string banned = "com.terraincognita", shuffled = "com.skeptic043.sailwind.shipshuffle";
        var cfg = new ServerConfig { WorldId = "prohibited", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), wire, cfg);
        ModManifestMsg Offer(uint sid, params string[] mods) => ConnectWithMods(host, wire, cfg.WorldId, sid, true, null, mods);
        var manifest = Offer(1, banned);
        AssertProhibited(manifest, "refuse", banned);
        Assert(ExtractDedicatedBlockingProblem(manifest).Contains("Unsupported mod"), "Keep the original refusal");
        cfg.UnknownModPolicy = ServerConfig.UnknownModsRefuse;
        manifest = Offer(2, banned, shuffled, UnknownModGuid, KnownLocalModGuid);
        AssertProhibited(manifest, "refuse", banned, shuffled, UnknownModGuid);
        Assert(ReadUnknownMods(manifest.Settings).Single() == UnknownModGuid, "Legacy list only contains unknown plugins");
        cfg.UnknownModPolicy = ServerConfig.UnknownModsAsk;
        AssertProhibited(Offer(3, banned, UnknownModGuid), "refuse", banned);
        cfg.RequiredModGuids.Add(banned + "@2.0");
        cfg.RequiredModGuids.Add("com.test.missing");
        manifest = Offer(4, banned, UnknownModGuid);
        string problem = ExtractDedicatedBlockingProblem(manifest);
        Assert(problem.Contains("Missing required mod") && problem.Contains("version mismatch") &&
            !ReadProhibitedMods(manifest.Settings).HasMetadata, "Neither missing nor mismatched requirements can be removed");
        cfg.RequiredModGuids.Clear();
        cfg.UnknownModPolicy = ServerConfig.UnknownModsRefuse;
        cfg.ApprovedModGuids.Add("com.operator.approved.hud");
        Assert(KnownMods.IsClientOnly("raicuparta.uuvr-legacy") && KnownMods.IsClientOnly("pr0skynesis.cookedinfo") &&
            !KnownMods.IsClientOnly("com.nandbrew.bettertables"), "Client-only classification separates local UI/VR from shared content");
        manifest = Offer(7, "raicuparta.uuvr-legacy", ModCapabilityMap.HelmVrGuid, "com.bepis.bepinex.configurationmanager",
            "pr0skynesis.cookedinfo", "com.keevi.performancetweaks", "com.operator.approved.hud", UnknownModGuid);
        AssertProhibited(manifest, "refuse", UnknownModGuid);
        cfg.ApprovedModGuids.Clear();
        cfg.UnknownModPolicy = ServerConfig.UnknownModsAsk;
        var package = MakeModRec("com.test.unapproved", ModRequirementPolicy.WorldCritical);
        package.Flags = ModConsumable.WorldContentRegistrationFlag;
        manifest = ConnectWithMods(host, wire, cfg.WorldId, 5, true, new[] { package }, new[] { package.ModGuid, banned });
        AssertProhibited(manifest, "refuse", package.ModGuid, banned);
        cfg.AllowUnsupportedDedicatedMods = true;
        Assert(Offer(6, banned) == null, "An allowed map mod does not trigger a prohibited offer");
    }
}
