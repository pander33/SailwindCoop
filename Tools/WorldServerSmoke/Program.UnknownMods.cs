using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private const string UnknownModGuid = "com.test.never-heard-of-it", KnownLocalModGuid = "pr0skynesis.sailinfo";

    private static void TestUnknownModConfig()
    {
        var defaults = ServerConfig.FromJson(new ServerConfig().ToJson());
        Assert(defaults.UnknownModPolicy == ServerConfig.UnknownModsAllow && defaults.ApprovedModGuids.Count == 0,
            "Unknown mods are let in by default");
        Assert(!new ServerConfig().ToJson().Contains("UnknownModPolicy"), "A default is not written to the file");
        var set = ServerConfig.FromJson(new ServerConfig { UnknownModPolicy = ServerConfig.UnknownModsRefuse,
            ApprovedModGuids = new List<string> { UnknownModGuid } }.ToJson());
        Assert(set.UnknownModPolicy == ServerConfig.UnknownModsRefuse && set.ApprovedModGuids.Single() == UnknownModGuid,
            "The policy and approved mods must survive a save");
        Assert(ServerConfig.FromJson("{\"UnknownModPolicy\":\" ask \"}").UnknownModPolicy == ServerConfig.UnknownModsAsk,
            "The policy ignores case and spaces");
        Assert(set.UnknownModPolicyProblem == "", "A valid policy has no complaint");

        // A typo must neither open the server nor make the loader fall back to an older backup file.
        string dir = Path.Combine(Path.GetTempPath(), "coop-unknown-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "server.config.json");
            File.WriteAllText(file + ".bak", new ServerConfig { WorldName = "Old backup" }.ToJson());
            foreach (string value in new[] { "\"Refused\"", "true" })
            {
                File.WriteAllText(file, "{\"WorldId\":\"w\",\"WorldName\":\"Current\",\"UnknownModPolicy\":" + value + "}");
                ServerConfig typo = ServerConfig.LoadOrCreateFromFile(file);
                Assert(typo.WorldName == "Current" && typo.UnknownModPolicy == ServerConfig.UnknownModsRefuse,
                    "A misspelled policy keeps the file and is strict: " + typo.WorldName + ", " + typo.UnknownModPolicy);
                Assert(typo.UnknownModPolicyProblem.Contains("Allow, Ask or Refuse"), "The operator is told: " + typo.UnknownModPolicyProblem);
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    // A mod with an adapter but without a ModFeatures flag has to be listed in KnownMods by hand.
    private static void TestAdaptedModsAreKnown()
    {
        DirectoryInfo root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "SailwindCoop.csproj"))) root = root.Parent;
        Assert(root != null, "Repository root not found");
        var guid = new System.Text.RegularExpressions.Regex("string (?!ModGuid)\\w*Guid = \"([^\"]+)\"");
        var found = Directory.GetFiles(Path.Combine(root.FullName, "Sync"), "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => guid.Matches(File.ReadAllText(f)).Cast<System.Text.RegularExpressions.Match>())
            .Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Assert(found.Count > 25, "The scan must find the adapters, found " + found.Count);
        var missing = found.Where(g => !KnownMods.Contains(g)).ToList();
        Assert(missing.Count == 0, "Add to KnownMods: " + string.Join(", ", missing));
        Assert(KnownMods.Contains("com.bepis.bepinex.configurationmanager"), "A settings window is not a gameplay mod");
    }

    private static void TestPinnedUnknownMod(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "pinned-unknown", Port = 0, UseRealStarterWorld = false, ShareMods = false, PinFirstClientMods = true };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), wire, cfg);
        bool Join(uint sid, params string[] mods)
        {
            ConnectWithMods(host, wire, cfg.WorldId, sid, true, null, mods);
            SendModWireMsg(host, sid, new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
            return wire.Sent.Any(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode != 0 && a.AssignedNetId != 0);
        }
        Assert(Join(1, UnknownModGuid), "The first player pins the mod");
        cfg.UnknownModPolicy = ServerConfig.UnknownModsRefuse;
        Assert(Join(2, UnknownModGuid), "A mod that the world requires cannot be refused as unknown");
        Assert(!Join(3, UnknownModGuid, "com.test.another"), "Another unknown mod is still refused");
        var extra = ConnectWithMods(host, wire, cfg.WorldId, 4, true, null,
            new[] { UnknownModGuid, "com.winter.betterports", "com.raddude.climate" });
        AssertProhibited(extra, "refuse", "com.winter.betterports", "com.raddude.climate");
        Assert(ExtractDedicatedBlockingProblem(extra).Contains("Extra incompatible mod"), "Pinned simulation extras are blocked");
    }

    private static void TestUnknownModManifestRows()
    {
        var guids = Enumerable.Range(0, 90).Select(i => "com.example.author" + i + ".some-mod").ToList();
        guids.Add(new string('x', 128));
        var rows = DedicatedManifestMeta.PackUnknownMods(guids);
        Assert(rows.All(r => r.Value.Length <= ModLimits.MaxTextChars) && rows.Count < 45, "Rows fit the manifest: " + rows.Count);
        var w = new NetDataWriter();
        new ModManifestMsg { Settings = rows.ToArray() }.Serialize(w);
        var read = (ModManifestMsg)Protocol.ReadBody(MsgType.ModManifest, new NetDataReader(w.CopyData()));
        Assert(DedicatedManifestMeta.ReadUnknownMods(read.Settings).SequenceEqual(guids), "Every GUID survives the wire in order");
        Assert(DedicatedManifestMeta.ReadUnknownMods(null).Count == 0, "An older server lists nothing");
    }

    private static ModManifestMsg ConnectWithMods(WorldServerHost host, ModApiSmokeTransport wire, string worldId, uint sid,
        bool modCheck, ModRegistrationRecord[] apis, string[] mods, bool isOwner = false)
    {
        var id = IdentityCrypto.GenerateIdentity();
        if (isOwner) host.EmbeddedOwnerPlayerId = IdentityCrypto.DerivePlayerId(id.PublicKey);
        host.OnPeerConnected(sid, "localhost");
        var hello = new HelloExtMsg { ProtocolVersion = Protocol.Version, WorldId = worldId, RequestedMode = 0,
            IdentityPubKey = id.PublicKey, PlayerName = "Guest" + sid };
        SendModWireMsg(host, sid, hello);
        var challenge = (HelloExtAckMsg)wire.Sent.Single(p => p.SessionId == sid && p.Msg is HelloExtAckMsg).Msg;
        hello.RequestedMode = (byte)(1 | (modCheck ? HelloExtMsg.ModeFlagModCheck : 0));
        hello.Capabilities = mods.Select(g => new ModCapabilityEntry { Guid = g, Version = "1.2" }).ToArray();
        hello.ClientModApis = apis ?? Array.Empty<ModRegistrationRecord>();
        hello.AuthSignature = IdentityCrypto.Sign(id.PrivateKey, IdentityCrypto.BuildHelloSignaturePayload(
            Protocol.Version, worldId, id.PublicKey, challenge.ChallengeOrAck));
        SendModWireMsg(host, sid, hello);
        return (ModManifestMsg)wire.Sent.SingleOrDefault(p => p.SessionId == sid && p.Msg is ModManifestMsg).Msg;
    }

    // The join dispatch path with a client that carries one known and one unknown mod.
    private static void TestUnknownModAdmission(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "unknown-mods", WorldName = "Unknown Bay", Port = 0,
            UseRealStarterWorld = false, ShareMods = false };
        var wire = new ModApiSmokeTransport();
        var log = new List<string>();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), wire, cfg) { LogSink = log.Add };

        bool nextIsOwner = false;
        ModManifestMsg Connect(uint sid, bool modCheck, ModRegistrationRecord[] apis, params string[] mods) =>
            ConnectWithMods(host, wire, cfg.WorldId, sid, modCheck, apis, mods, nextIsOwner);
        bool Joined(uint sid) => wire.Sent.Any(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode != 0 && a.AssignedNetId != 0);
        void Proceed(uint sid) => SendModWireMsg(host, sid, new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
        string Refusal(uint sid) => wire.Disconnects.LastOrDefault(d => d.SessionId == sid).Detail ?? "";

        Assert(Connect(1, true, null, KnownLocalModGuid) == null && Joined(1), "Known mods need no question or notice");
        Assert(!log.Any(l => l.Contains("does not know")), "Known mods are not reported");

        // Allow: told to the player and the operator, never a blocker.
        var manifest = Connect(2, true, null, KnownLocalModGuid, UnknownModGuid);
        Assert(manifest != null && DedicatedManifestMeta.ReadUnknownMods(manifest.Settings).SequenceEqual(new[] { UnknownModGuid }),
            "The player is told which mod the server does not know");
        Assert(!DedicatedManifestMeta.AsksAboutUnknownMods(manifest.Settings) &&
            string.IsNullOrEmpty(ExtractDedicatedBlockingProblem(manifest)), "Allow neither asks nor blocks");
        Assert(!DedicatedManifestMeta.ReadProhibitedMods(manifest.Settings).HasMetadata, "Allow keeps unknown mods informational");
        Proceed(2);
        Assert(Joined(2), "An unknown mod is let in");
        Assert(log.Count(l => l.Contains("Guest2") && l.Contains(UnknownModGuid + " 1.2") && !l.Contains(KnownLocalModGuid)) == 1,
            "One log line names the player and the mod");
        string listed = host.ExecuteAdminCommand("players");
        Assert(listed.Split('\n').Single(l => l.Contains("Guest2")).Contains(UnknownModGuid) &&
            !listed.Split('\n').Single(l => l.Contains("Guest1")).Contains("Unknown mods"), "The players command shows it: " + listed);
        var status = SimpleJson.ParseObject(host.ExecuteAdminCommand("panel-snapshot"));
        var online = ((System.Collections.IEnumerable)status["onlinePlayers"]).Cast<Dictionary<string, object>>().ToList();
        Assert(((System.Collections.IEnumerable)online.Single(p => (string)p["name"] == "Guest2")["unknownMods"]).Cast<object>()
            .Single().ToString() == UnknownModGuid + " 1.2", "The panel status names it");
        Assert((string)status["unknownModPolicy"] == ServerConfig.UnknownModsAllow, "The panel status has the policy");

        // Known by registration, requirement or the operator's own list.
        Assert(Connect(3, true, new[] { new ModRegistrationRecord { ModGuid = UnknownModGuid, ModVersion = "1.2",
            ModId = ModIdHasher.ComputeModId(UnknownModGuid), SchemaVersion = 1, Requirement = ModRequirementPolicy.ClientOptional } },
            UnknownModGuid) == null && Joined(3), "A mod that uses the Mod API is not unknown");
        cfg.RequiredModGuids.Add(UnknownModGuid + "@1.2");
        Assert(Connect(4, true, null, UnknownModGuid) == null && Joined(4), "A required mod is not unknown");
        cfg.RequiredModGuids.Clear();

        cfg.UnknownModPolicy = ServerConfig.UnknownModsAsk;
        manifest = Connect(5, true, null, UnknownModGuid);
        Assert(DedicatedManifestMeta.AsksAboutUnknownMods(manifest.Settings) && string.IsNullOrEmpty(ExtractDedicatedBlockingProblem(manifest)) &&
            !Joined(5), "Ask waits for the player");
        AssertProhibited(manifest, "ask", UnknownModGuid);
        Proceed(5);
        Assert(Joined(5), "The player may agree");

        cfg.UnknownModPolicy = ServerConfig.UnknownModsRefuse;
        manifest = Connect(6, true, null, KnownLocalModGuid, UnknownModGuid);
        string problem = ExtractDedicatedBlockingProblem(manifest);
        Assert(problem.Contains(UnknownModGuid) && !problem.Contains(KnownLocalModGuid), "The refusal names the mod: " + problem);
        AssertProhibited(manifest, "refuse", UnknownModGuid);
        Proceed(6);
        Assert(!Joined(6) && Refusal(6).Contains(UnknownModGuid), "Proceed cannot bypass the refusal");
        Connect(7, false, null, UnknownModGuid);
        Assert(!Joined(7) && Refusal(7).Contains(UnknownModGuid), "A client without the mod check is refused too");
        nextIsOwner = true;
        manifest = Connect(10, true, null, UnknownModGuid);
        nextIsOwner = false;
        Assert(string.IsNullOrEmpty(ExtractDedicatedBlockingProblem(manifest)), "The host is not blocked");
        Assert(!DedicatedManifestMeta.ReadProhibitedMods(manifest.Settings).HasMetadata, "The owner's own unknown mods are exempt");
        Proceed(10);
        Assert(Joined(10), "The host's own mods cannot lock them out of their world");
        var many = Enumerable.Range(0, 20).Select(i => "com.example.some-author.long-mod-name-" + i).ToArray();
        Connect(11, false, null, many);
        Assert(Refusal(11).Substring(0, 240).Contains("ask the server operator to approve") && Refusal(11).Substring(0, 240).Contains(many[0]),
            "The transport keeps 240 characters: advice and a name must fit: " + Refusal(11));
        Assert(Connect(8, true, null, KnownLocalModGuid) == null && Joined(8), "Refuse does not touch known mods");
        cfg.ApprovedModGuids.Add(" " + UnknownModGuid.ToUpperInvariant() + " ");
        Assert(Connect(9, true, null, UnknownModGuid) == null && Joined(9), "The operator can approve one mod");
    }
}
