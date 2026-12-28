using System;
using System.Linq;
using System.IO;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestSdkSchemaFence(string root, bool reload)
    {
        ModRegistrationRecord Row(ushort schema) => MakeModRec(V5Guid, ModRequirementPolicy.ClientOptional, schema);
        var a = IdentityCrypto.GenerateIdentity();
        var b = IdentityCrypto.GenerateIdentity();
        const ushort key = 7;
        using var first = new V5World(root, reload ? "sdk-import" : "sdk-session");
        first.Join(10, a, Vector3.zero, Row(1));
        Assert(first.Write(10, ModStateScope.Global, 42, policy: ModWritePolicy.AnyAuthenticatedPeer, key: key) ==
            OperationReceiptStatus.Applied, "Schema 1 establishes the shared global row: " + first.LastError);
        first.Host.ModApi.SaveToSidecar(first.Host.Database);
        using var restored = reload ? new V5World(root, "sdk-restored") : null;
        var w = restored ?? first;
        if (reload)
            w.Host.ModApi.LoadFromSidecar(first.Host.Database);
        w.Join(11, b, Vector3.zero, Row(2));
        bool receivedRow = w.T.Sent.Where(p => p.SessionId == 11).Select(p => p.Msg).OfType<ModStateBaselineMsg>()
            .SelectMany(p => p.Entries).Any(row => row.ModId == w.ModId && row.KeyId == key);
        Assert(V5Negotiated(w.T, 11, V5Guid) == ModWorldStatus.Inactive && !receivedRow,
            "Schema 2 may join the game, not a schema 1 mod namespace or baseline. Baseline exposed: " + receivedRow);
        w.Host.Config.RequiredModGuids.Add(V5Guid);
        uint failed = V5Join(w.Host, w.T, 19, IdentityCrypto.GenerateIdentity(), new[] { Row(2) }, null, out var reason);
        Assert(failed == 0 && reason != null && reason.Contains("Schema"), "A required mismatch must reject, not become inactive: " + reason);
        w.Host.Config.RequiredModGuids.Remove(V5Guid);
        if (reload) w.Join(10, a, Vector3.zero, Row(1));
        w.T.Sent.Clear();
        Assert(w.Write(11, ModStateScope.Global, 99, policy: ModWritePolicy.AnyAuthenticatedPeer, key: key) ==
            OperationReceiptStatus.Rejected, "Inactive schema cannot replace the old row");
        Assert(w.Host.ModApi.TryGetGlobal(w.ModId, key, out var value, out uint rev) && value.SequenceEqual(new byte[] { 42 }),
            "The original payload survives the refused write");
        Assert(w.Write(10, ModStateScope.Global, 43, policy: ModWritePolicy.AnyAuthenticatedPeer, key: key) ==
            OperationReceiptStatus.Applied, "Compatible writer remains active");
        Assert(!w.T.Sent.Where(p => p.SessionId == 11).Select(p => p.Msg).OfType<ModStateDeltaMsg>().Any(p => p.ModId == w.ModId),
            "An incompatible participant cannot observe future live deltas");
        w.Host.ModApi.SaveToSidecar(w.Host.Database);
        var copy = new ModStateStore(w.Host.Database);
        Assert(copy.TryGetGlobal(w.ModId, key, out value, out uint after) && value[0] == 43 && after > rev,
            "Only compatible revisions survived the SMA1 round trip");
        Assert(!copy.BuildWorldJoinBaselines(b.PlayerId, new[] { Row(2) }, null).SelectMany(p => p.Entries).Any(entry => entry.ModId == w.ModId),
            "The store itself must never produce a mismatched baseline, including during reconnect");
    }

    private static void TestSdkFirstActiveSchema()
    {
        var config = new ServerConfig { PinFirstClientMods = false };
        var compat = new ServerModCompatCoordinator(WorldDatabase.CreateStarterWorld("cohort", 0), config);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        ModWorldStatus Enter(Guid player, ushort schema, bool commit)
        {
            var row = MakeModRec(V5Guid, ModRequirementPolicy.ClientOptional, schema);
            Assert(compat.EvaluateClientModApis(player, new[] { row }, config, null, commit,
                out _, out var reason, out var effective), reason);
            return ModWorldPolicy.StatusFromFlags(effective.Single().NegotiatedFlags);
        }
        Assert(Enter(first, 1, false) == ModWorldStatus.Optional && Enter(second, 2, true) == ModWorldStatus.Optional &&
            Enter(first, 1, true) == ModWorldStatus.Inactive, "Only the first committed active peer selects the shared schema");
        compat.OnSessionPeerDisconnected(second);
        Assert(Enter(Guid.NewGuid(), 1, true) == ModWorldStatus.Optional, "Without rows or active owners, the next cohort can adopt a schema");
    }

    private sealed class SdkSchemaEndpoint : IServerModEndpoint
    {
        public void OnModPacket(PeerSessionSnapshot sender, ushort messageId, byte[] payload, bool reliable) { }
    }

    private static void TestSdkServerWriters(string root)
    {
        foreach (ushort endpointSchema in new ushort[] { 0, 1, 2 })
        {
            using var w = new V5World(root, "sdk-active-empty-" + endpointSchema);
            if (endpointSchema != 0)
                w.Host.PluginHost.RegisterEndpoint(null, V5Guid, endpointSchema, new SdkSchemaEndpoint());
            w.Join(10, IdentityCrypto.GenerateIdentity(), Vector3.zero, MakeModRec(V5Guid, ModRequirementPolicy.ClientOptional, schema: 2));
            Assert(V5Negotiated(w.T, 10, V5Guid) == ModWorldStatus.Optional && w.Host.ModApi.EnumerateKeys(w.ModId).Count == 0,
                "The established schema 2 client starts active without any rows");
            bool wrote = w.Host.ModApi.TryWriteState(w.ModId, ModStateScope.Global, 1, Guid.Empty, 0, "",
                new byte[] { 99 }, ModVisibility.Public, ModWritePolicy.AnyAuthenticatedPeer, true, false, out _);
            bool submitted = w.Host.ModApi.TrySubmitServerTransaction(w.ModId, new[] {
                new ServerStateWriteOp { Scope = ModStateScope.Global, KeyId = 2, Value = new byte[] { 12 } },
                new ServerStateWriteOp { Scope = ModStateScope.Global, KeyId = 3, Value = new byte[] { 13 } } }, out _, out _);
            var receipt = w.Write(10, ModStateScope.Global, 42, policy: ModWritePolicy.AnyAuthenticatedPeer);
            bool compatible = endpointSchema == 2;
            Assert(wrote == compatible && submitted == compatible && receipt == OperationReceiptStatus.Applied,
                "The server writer must share the active schema: endpoint=" + endpointSchema + "; single=" + wrote + "; batch=" + submitted + "; client=" + receipt);
            Assert(w.Host.ModApi.EnumerateKeys(w.ModId).Count == (compatible ? 3 : 1), "Only compatible state was committed");
            w.Leave(10);
            Assert(w.Host.ModApi.TryWriteState(w.ModId, ModStateScope.Global, 1, Guid.Empty, 0, "",
                new byte[] { 99 }, ModVisibility.Public, ModWritePolicy.AnyAuthenticatedPeer, true, false, out _) == compatible,
                "After disconnect, stored schema 2 still constrains server writes");
        }
    }

    private static void TestSdkMixedSchemaStore()
    {
        // Old servers legitimately wrote multiple schema tags under the same mod id.
        // Feed the actual v1 WAL decoder, checkpoint its result, then exercise the live store API.
        var db = WorldDatabase.CreateStarterWorld("mixed-legacy", 0);
        uint mod = ModIdHasher.ComputeModId(V5Guid);
        var store = new ModStateStore(db);
        using var facts = new MemoryStream();
        using (var b = new BinaryWriter(facts, System.Text.Encoding.UTF8, true))
        {
            b.Write((byte)1); b.Write(mod); b.Write((ushort)2);
            foreach (ushort schema in new ushort[] { 1, 2 })
            {
                b.Write((byte)ModStateScope.Global); b.Write(schema); b.Write(Guid.Empty.ToByteArray()); b.Write(0u); b.Write("");
                b.Write(schema); b.Write((byte)ModVisibility.Public); b.Write((byte)ModWritePolicy.AnyAuthenticatedPeer);
                b.Write(true); b.Write(false); b.Write((uint)schema); b.Write(1); b.Write((byte)(40 + schema));
            }
        }
        store.ApplyWalReplay(new WalRecord { OpKind = (ushort)WalOpKind.ModStateTransaction,
            OperationId = db.LastOperationId + 1, Facts = facts.ToArray() });
        store.SaveToSidecar(db);
        var original = (byte[])db.Sidecars[ModStateStore.SidecarKey].Clone();
        foreach (ModStateStore test in new[] { store, new ModStateStore(db) })
        {
            Assert(test.EnumerateKeys(mod).Count == 2, "Both legacy rows remain available for operator inspection");
            foreach (ushort schema in new ushort[] { 1, 2 })
            {
                var regs = new[] { MakeModRec(V5Guid, ModRequirementPolicy.ClientOptional, schema) };
                Assert(!test.BuildWorldJoinBaselines(Guid.NewGuid(), regs, null).SelectMany(p => p.Entries).Any(p => p.ModId == mod),
                    "A mixed namespace cannot leak even the subset whose row schema matches the viewer");
                var write = new ModStateWriteMsg { ModId = mod, ClientRequestGuid = Guid.NewGuid(),
                    WriteMode = ModStateWriteMode.DurableWalTransaction, Ops = new[] { new ModStateWriteOp {
                    Scope = ModStateScope.Global, KeyId = schema, WritePolicy = ModWritePolicy.AnyAuthenticatedPeer,
                    OpFlags = ModStateOpFlags.Persistent, Value = new byte[] { 99 } } } };
                Assert(!test.ApplyClientWrite(Guid.NewGuid(), 7, null, false, 0, null, regs, write, 100,
                    out var receipt, out var delta) && receipt.Status == (byte)OperationReceiptStatus.Rejected && delta.Count == 0,
                    "Even a stale active registration cannot replace or read mixed stored data");
            }
            Assert(!test.TryGetGlobal(mod, 1, out _, out _) &&
                !test.TryWriteState(mod, ModStateScope.Global, 1, Guid.Empty, 0, "", new byte[] { 99 }, ModVisibility.Public,
                    ModWritePolicy.AnyAuthenticatedPeer, true, false, out _),
                "Untyped server state access cannot expose or relabel historical rows");
            test.SaveToSidecar(db);
            Assert(original.SequenceEqual(db.Sidecars[ModStateStore.SidecarKey]), "The two stored schemas and their bytes remain untouched");
        }
    }

    private static void TestSdkCurrentOptionalPins()
    {
        const string herald = "com.pander33.sailwind.heraldchat", fireworks = "com.pander33.sailwind.newyearfireworks";
        const string mirror = herald + ".page-view";
        ModRegistrationRecord Row(string guid, string version)
        {
            var r = MakeModRec(guid, ModRequirementPolicy.ClientOptional, schema: 1, version: version);
            r.Flags = ModScopeWire.ScopeAwareRegistration | ModWorldOperationWire.RegistrationFlag;
            return r;
        }
        foreach (bool strict in new[] { true, false })
        foreach (bool modFirst in new[] { true, false })
        foreach (var release in new[] { (herald, "0.1.3"), (herald, "0.1.4"), (fireworks, "1.0.1"), (fireworks, "1.0.2") })
        {
            var cfg = new ServerConfig { PinFirstClientMods = strict };
            var db = WorldDatabase.CreateStarterWorld("actual-inventory", 0);
            var (guid, version) = release;
            var optional = new HelloExtMsg { Capabilities = new[] { V5Cap(guid, version) }, ClientModApis =
                guid == herald ? new[] { Row(guid, version), Row(mirror, version) } : new[] { Row(guid, version) } };
            var vanilla = new HelloExtMsg();
            bool Join(ServerModCompatCoordinator c, HelloExtMsg h)
            {
                Guid player = Guid.NewGuid();
                return c.EvaluateClientModApis(player, h.ClientModApis, cfg, null, false, out _, out _, out _, h.Capabilities) &&
                    c.EvaluateCapabilities(h, cfg, out _, out _, out _) &&
                    c.EvaluateClientModApis(player, h.ClientModApis, cfg, null, true, out _, out _, out _, h.Capabilities);
            }
            var coord = new ServerModCompatCoordinator(db, cfg);
            Assert(Join(coord, modFirst ? optional : vanilla) && Join(coord, modFirst ? vanilla : optional) &&
                Join(new ServerModCompatCoordinator(db, cfg), modFirst ? vanilla : optional),
                guid + " is optional in either join order and after reload; strict=" + strict + " modFirst=" + modFirst);
        }
        var config = new ServerConfig { PinFirstClientMods = true };
        bool IsPinned(HelloExtMsg h)
        {
            var c = new ServerModCompatCoordinator(WorldDatabase.CreateStarterWorld("contract-control", 0), config);
            return c.EvaluateCapabilities(h, config, out _, out _, out var result) && result.Any(x => x.Guid == herald);
        }
        // A stored inventory pin records no reason. Loading it cannot authorize an implicit migration.
        var legacyWorld = WorldDatabase.CreateStarterWorld("recorded-herald", 0);
        var recorded = new ServerModCompatCoordinator(legacyWorld, config);
        // Only a shared registration still pins Herald; the stored pin itself carries no reason.
        var old = new HelloExtMsg { Capabilities = new[] { V5Cap(herald, "0.1.3") },
            ClientModApis = new[] { MakeModRec(herald, ModRequirementPolicy.WorldCritical, schema: 1, version: "0.1.3") } };
        Assert(recorded.EvaluateCapabilities(old, config, out _, out _, out var oldPins) && oldPins.Length == 1, "Create an inventory-only pin");
        byte[] before = (byte[])legacyWorld.Sidecars[ServerModCompatCoordinator.SidecarPinnedCaps].Clone();
        var reopened = new ServerModCompatCoordinator(legacyWorld, config);
        Assert(!reopened.EvaluateCapabilities(new HelloExtMsg(), config, out _, out _, out _) &&
            before.SequenceEqual(legacyWorld.Sidecars[ServerModCompatCoordinator.SidecarPinnedCaps]), "The old SMC3 pin stays byte-for-byte unchanged");
        Assert(reopened.ReleasePinnedMod(herald) == ServerModCompatCoordinator.ModReleaseResult.Released &&
            new ServerModCompatCoordinator(legacyWorld, config).EvaluateCapabilities(new HelloExtMsg(), config, out _, out _, out _),
            "Only explicit release retires the historical inventory requirement");

        foreach (var version in new[] { "1.0.1", "1.0.2", "1.0.3" })
        {
            var fireworksDb = WorldDatabase.CreateStarterWorld("fireworks-" + version, 0);
            var check = new ServerModCompatCoordinator(fireworksDb, config);
            var report = new HelloExtMsg { Capabilities = new[] { V5Cap(fireworks, version) }, ClientModApis = new[] { Row(fireworks, version) } };
            Assert(check.EvaluateCapabilities(report, config, out _, out _, out var inv) &&
                !inv.Any(c => c.Guid == fireworks), "optional Fireworks is not pinned in any release: " + version);
        }
        var explicitFireworks = new ServerConfig { PinFirstClientMods = true };
        explicitFireworks.RequiredModGuids.Add(fireworks + "@1.0.1");
        var explicitCoord = new ServerModCompatCoordinator(new WorldDatabase(), explicitFireworks);
        var newer = new HelloExtMsg { Capabilities = new[] { V5Cap(fireworks, "1.0.2") }, ClientModApis = new[] { Row(fireworks, "1.0.2") } };
        Assert(!explicitCoord.EvaluateCapabilities(newer, explicitFireworks, out _, out _, out _), "Fireworks 1.0.2 cannot replace an explicit 1.0.1 pin");

        var baseRow = Row(herald, "0.1.3");
        var hello = new HelloExtMsg { Capabilities = new[] { V5Cap(herald, "0.1.3") }, ClientModApis = new[] { baseRow } };
        baseRow.Requirement = ModRequirementPolicy.WorldCritical;
        Assert(IsPinned(hello), "A WorldCritical base registration cannot be disguised as an optional inventory entry");
        baseRow.Requirement = ModRequirementPolicy.ClientOptional;
        baseRow.SchemaVersion = 2;
        Assert(IsPinned(hello), "An unreviewed schema with a known optional GUID/version is not trusted");
        baseRow.SchemaVersion = 1;
        hello.ClientModApis = Array.Empty<ModRegistrationRecord>();
        Assert(!IsPinned(hello), "A known optional mod without registrations stays optional");
        baseRow.Flags |= ModScopeWire.SelfSyncedRegistration;
        hello.ClientModApis = new[] { baseRow };
        Assert(!IsPinned(hello), "Registration flags do not turn an optional mod into a required one");
        baseRow.Flags &= ~ModScopeWire.SelfSyncedRegistration;
        baseRow.ConfigFingerprint = 17;
        Assert(IsPinned(hello), "A new simulation contract must not waive a strict pin");
        baseRow.ConfigFingerprint = 0;
        var page = Row(mirror, "0.1.3");
        page.Requirement = ModRequirementPolicy.SessionSymmetric;
        hello.ClientModApis = new[] { baseRow, page };
        Assert(IsPinned(hello), "A different shared page-view contract must not waive a strict inventory pin");
        hello.ClientModApis = new[] { baseRow };
        config.RequiredModGuids.Add(herald + "@0.1.3");
        Assert(IsPinned(hello), "Explicit operator requirements always override the optional exemption");

        string content = herald + ".content";
        var withContent = MakeModRec(content, ModRequirementPolicy.WorldCritical, schema: 1);
        var cfgContent = new ServerConfig { PinFirstClientMods = true };
        cfgContent.RequiredModGuids.Add(content);
        var withScrolls = new ServerModCompatCoordinator(WorldDatabase.CreateStarterWorld("required-scroll", 0), cfgContent);
        Assert(withScrolls.EvaluateClientModApis(Guid.NewGuid(), new[] { baseRow, withContent }, cfgContent, null,
            true, out _, out _, out var apis) && (apis.Single(x => x.ModId == withContent.ModId).NegotiatedFlags & ModWorldPolicy.RequiredFlag) != 0 &&
            !withScrolls.EvaluateClientModApis(Guid.NewGuid(), new[] { baseRow }, cfgContent, null, false, out _, out _, out _),
            "The separate WorldCritical scroll package, when required by this world, cannot be waived by optional chat");
    }
}
