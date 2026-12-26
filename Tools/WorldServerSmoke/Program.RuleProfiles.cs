using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestPlayableOwnerManifest(string tempRoot)
    {
        const string guid = "com.raddude.climate";
        string plugins = Directory.CreateDirectory(Path.Combine(tempRoot, "owner-package")).FullName;
        string file = Path.Combine(plugins, "Package", "Climate.dll");
        string asset = Path.Combine(Path.GetDirectoryName(file), "Assets", "meteorology_tools");
        Directory.CreateDirectory(Path.GetDirectoryName(asset));
        File.WriteAllText(file, "actual owner"); File.WriteAllText(asset, "actual bundle");
        var loaded = new SailwindCoop.Sync.LoadedPlugin { Guid = guid, Version = "1.5.1", Location = file };
        var cfg = new ServerConfig { WorldId = "playable-owner-manifest", Port = 0, UseRealStarterWorld = false,
            PinFirstClientMods = false, AutoRequireSharedClientMods = false, EnforceSimulationConfigs = false };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), wire, cfg, null, deferModSharingScan: true);
        host.ModSharing.ConfigureExplicitHostPlugins(plugins, () => new List<SailwindCoop.Sync.LoadedPlugin> { loaded },
            null, () => false, () => new List<ModSetting>());
        const uint sid = 1;
        var id = IdentityCrypto.GenerateIdentity();
        host.OnPeerConnected(sid, "localhost");
        var hello = new HelloExtMsg { ProtocolVersion = Protocol.Version, WorldId = cfg.WorldId, RequestedMode = 0,
            IdentityPubKey = id.PublicKey, PlayerName = "Legacy peer" };
        SendModWireMsg(host, sid, hello);
        var challenge = (HelloExtAckMsg)wire.Sent.Single(p => p.SessionId == sid && p.Msg is HelloExtAckMsg).Msg;
        hello.RequestedMode = (byte)(1 | HelloExtMsg.ModeFlagModCheck);
        hello.AuthSignature = IdentityCrypto.Sign(id.PrivateKey, IdentityCrypto.BuildHelloSignaturePayload(
            Protocol.Version, cfg.WorldId, id.PublicKey, challenge.ChallengeOrAck));
        SendModWireMsg(host, sid, hello);
        var offer = (ModManifestMsg)wire.Sent.Single(p => p.SessionId == sid && p.Msg is ModManifestMsg).Msg;
        var writer = new NetDataWriter();
        offer.Serialize(writer);
        var received = (ModManifestMsg)Protocol.ReadBody(MsgType.ModManifest, new NetDataReader(writer.CopyData()));
        var owner = received.Mods.Single().Plugins.Single();
        Assert(received.Settings.Any(s => s.Section == ModPlayableAssets.OwnerSection && s.Key == guid) &&
            DedicatedManifestMeta.IsRuleDigest(owner.PlayableOwnerWitness), "actual server 107 carries usable witness");
        Assert(SailwindCoop.Sync.ModCatalog.Compare(received.Mods, plugins, new[] { loaded }).Single().Kind ==
            SailwindCoop.Sync.ModDiffKind.Same, "actual host package remains identical");
        // An older 108 has no knowledge of the informational owner metadata. No new required
        // inventory/proof was requested, therefore the original Proceed must complete admission.
        SendModWireMsg(host, sid, new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
        Assert(wire.Sent.Any(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode != 0 && a.AssignedNetId != 0),
            "legacy 108 remains accepted with the informational witness");
    }

    private static void TestExplicitSimulationProfiles(string tempRoot)
    {
        const string re = DedicatedManifestMeta.EncounterGuid, hh = DedicatedManifestMeta.HooksGuid;
        var rows = new List<ModSetting>();
        foreach (var rule in SailwindCoop.Sync.ModCatalog.SimulationSettings)
            if (rule.Guid == re || rule.Guid == hh)
                rows.Add(new ModSetting { Guid = rule.Guid, Section = rule.Section, Key = rule.Key,
                    Value = rule.Section == "Encounter Types" || rule.Guid == hh ? "False" : "17" });
        var hello = new HelloExtMsg { Capabilities = new[] { new ModCapabilityEntry { Guid = re, Version = "2.0.1" },
            new ModCapabilityEntry { Guid = hh, Version = "2.3.1" } } };
        var cfg = new ServerConfig { EnforceSimulationConfigs = false, PinFirstClientMods = false, AutoRequireSharedClientMods = false };
        var folder = Directory.CreateDirectory(Path.Combine(tempRoot, "explicit-rule-profiles")).FullName;
        var repo = new ServerModSharing(cfg, folder);
        var installed = new ServerModCatalogSnapshot { Entries = new[] { new ModEntry { Plugins = new[] {
            new ModPlugin { Guid = re }, new ModPlugin { Guid = hh } } } } };
        repo.ConfigureExplicitHostPlugins(folder, () => new List<SailwindCoop.Sync.LoadedPlugin>(), null, () => false, () => rows);
        var offers = repo.PrepareRuleOffers(hello, installed, out var actual);
        var manifest = new ModManifestMsg { Settings = repo.BuildManifestSettings("Profile world", "", offers, actual) };
        T Round<T>(T msg) where T : INetMessage
        {
            var w = new NetDataWriter();
            msg.Serialize(w);
            return (T)Protocol.ReadBody(msg.Type, new NetDataReader(w.CopyData()));
        }
        var remote = Round(manifest).Settings;
        ModRegistrationRecord[] Proof(IEnumerable<ModSetting> local, out string problem) =>
            ModSyncResultMsg.BuildRuleProof(remote, guid => SailwindCoop.Sync.ModCatalog.RuleDigest(guid, local), out problem);
        var matching = Proof(rows, out var error);
        Assert(error == null && matching.Length == 2 && repo.RuleProofProblem(offers, Round(new ModSyncResultMsg {
            Decision = ModSyncDecision.Proceed, ClientModApis = matching }).ClientModApis) == null, "configured actual Embedded host values round-trip via 107/108");
        foreach (var row in rows)
        {
            string original = row.Value; row.Value = original == "False" ? "True" : "99";
            var opposite = Proof(rows, out error);
            Assert(error != null && repo.RuleProofProblem(offers, opposite) != null, "producer setting mismatch: " + row.Key);
            row.Value = original;
        }
        var chance = rows.First(r => r.Guid == re && r.Key == "Chance an encounter occurs");
        chance.Value = "017";
        Assert(Proof(rows, out error) != null && error == null, "equivalent serialized numbers do not reject matching live settings");
        chance.Value = "not a number";
        Assert(Proof(rows, out error) != null && error != null, "malformed configured numbers cannot be approved");
        chance.Value = "17";
        Assert(Proof(rows.Skip(1), out error) != null && error != null, "unreadable local keys cannot verify");
        Assert(ModSyncResultMsg.BuildRuleProof(rows.ToArray(), _ => throw new Exception("old offer solicited proof"), out _) == null,
            "a new client speaking to an old 107 keeps its ordinary 108 inventory");
        rows.RemoveAt(0);
        offers = repo.PrepareRuleOffers(hello, installed, out _);
        Assert(offers.Any(r => r.Value == DedicatedManifestMeta.InvalidRuleProfile) && repo.RuleProofProblem(offers, matching) != null,
            "unreadable Embedded config cannot adopt a guest default");
        var standalone = new ServerModSharing(cfg, folder);
        var dir = Directory.CreateDirectory(Path.Combine(folder, "client_configs")).FullName;
        File.WriteAllText(Path.Combine(dir, hh + ".cfg"), "[Settings]\nKnife hangs down = False\n");
        offers = standalone.PrepareRuleOffers(hello, ServerModCatalogSnapshot.Empty, out actual);
        Assert(offers == null && actual.Any(s => s.Guid == hh && s.Key == "Knife hangs down"), "optional standalone .cfg is advisory unless explicitly enforced");
        cfg.RequiredModGuids = new List<string> { hh };
        offers = standalone.PrepareRuleOffers(hello, ServerModCatalogSnapshot.Empty, out actual);
        Assert(offers.Length == 1 && offers[0].Key.EndsWith(hh) && offers[0].Value ==
            SailwindCoop.Sync.ModCatalog.RuleDigest(hh, rows), "standalone picks only the explicitly configured mod and actual value");
        File.WriteAllText(Path.Combine(dir, hh + ".cfg"), "[UI]\nColor = Blue\n");
        offers = standalone.PrepareRuleOffers(hello, ServerModCatalogSnapshot.Empty, out _);
        Assert(offers[0].Value == DedicatedManifestMeta.InvalidRuleProfile, "partial standalone source fails closed without stock defaults");
    }

    private static void TestSimulationRuleAdmission(string tempRoot)
    {
        const string re = "com.raddude.randomencounters", hh = "com.raddude.hookshangmore";
        const string prefix = "com.sailwind.coop.ruleproof.v1.";
        string a = new string('A', 64), b = new string('B', 64);
        var cfg = new ServerConfig { WorldId = "rule-check", Port = 0, UseRealStarterWorld = false,
            PinFirstClientMods = false, EnforceSimulationConfigs = true, AutoRequireSharedClientMods = false };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), wire, cfg, null, deferModSharingScan: true);
        bool Joined(uint sid) => wire.Sent.Any(p => p.SessionId == sid && p.Msg is HelloExtAckMsg m && m.Mode != 0 && m.AssignedNetId != 0);
        ModManifestMsg Check(uint sid, bool hasMods = true, bool modCheck = true)
        {
            var id = IdentityCrypto.GenerateIdentity();
            host.OnPeerConnected(sid, "localhost");
            var hello = new HelloExtMsg { ProtocolVersion = Protocol.Version, WorldId = cfg.WorldId, RequestedMode = 0,
                IdentityPubKey = id.PublicKey, PlayerName = "Check" + sid, Capabilities = !hasMods ? Array.Empty<ModCapabilityEntry>() :
                new[] { new ModCapabilityEntry { Guid = re, Version = "2.0.1", FeatureFlags = (ulong)ModFeatures.RandomEncounters },
                        new ModCapabilityEntry { Guid = hh, Version = "2.3.1", FeatureFlags = (ulong)ModFeatures.HooksHangMore } } };
            SendModWireMsg(host, sid, hello);
            var challenge = (HelloExtAckMsg)wire.Sent.Single(p => p.SessionId == sid && p.Msg is HelloExtAckMsg).Msg;
            hello.RequestedMode = (byte)(1 | (modCheck ? HelloExtMsg.ModeFlagModCheck : 0));
            hello.AuthSignature = IdentityCrypto.Sign(id.PrivateKey, IdentityCrypto.BuildHelloSignaturePayload(
                Protocol.Version, cfg.WorldId, id.PublicKey, challenge.ChallengeOrAck));
            SendModWireMsg(host, sid, hello);
            return wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<ModManifestMsg>().SingleOrDefault();
        }
        void Reply(uint sid, params string[] profiles)
        {
            string[] guids = { re, hh };
            SendModWireMsg(host, sid, new ModSyncResultMsg { Decision = ModSyncDecision.Proceed,
                ClientModApis = profiles.Select((digest,i) => new ModRegistrationRecord { ModGuid = prefix + guids[i],
                    DisplayName = digest, ModVersion = "1" }).ToArray() });
        }

        var first = Check(1);
        Assert(first != null && !Joined(1) && first.Settings.Any(s => s.Key == "RuleProfileV1:" + re && s.Value == "first"),
            "required profile must use a real 107 offer even on a headless server with an empty file catalog");
        var concurrent = Check(2);
        Assert(concurrent != null, "two first-use offers can be in flight");
        Reply(1, a, b);
        Assert(Joined(1), "first fully admitted participant approves the non-stock RE + knife settings");
        Reply(2, b, b);
        Assert(!Joined(2) && wire.Disconnects.Any(d => d.SessionId == 2), "different concurrent RE profile must not win a second pin");
        var next = Check(3);
        Assert(next.Settings.Any(s => s.Key == "RuleProfileV1:" + re && s.Value == a), "later leaders see the approved profile");
        Reply(3, a, a);
        Assert(!Joined(3), "different knife orientation rejects before spawn");
        Check(4); Reply(4, a,b); Assert(Joined(4), "matching late join may enter any bubble");
        Check(5); Reply(5); Assert(!Joined(5), "legacy 108 Proceed cannot bypass an explicit profile");
        Check(6, modCheck: false); Assert(!Joined(6) && wire.Disconnects.Any(d => d.SessionId == 6), "legacy fast join cannot bypass enforcement");
        Assert(Check(7, hasMods: false) == null && Joined(7), "optional installation remains optional");
        cfg.EnforceSimulationConfigs = false;
        Assert(Check(8, modCheck: false) == null && Joined(8), "unconfigured older client is not required to prove a stock default");
    }
}
