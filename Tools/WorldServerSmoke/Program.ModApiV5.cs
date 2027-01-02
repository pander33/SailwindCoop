using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private const string V5Guid = "com.smoke.v5mod";

    private static void RunModApiV5Tests(string tempRoot)
    {
        Test("Optional mod requests go only to a compatible current leader and replies stay on the original connection", TestOptionalModLeaderDelivery);
        Test("Keepsakes firefly visual follows only a committed nearby jar release", () => TestKeepsakesFireflyVisual(tempRoot));
        Test("Keepsakes firefly visual remains optional when a qualified leader pins the world", () => TestKeepsakesFireflyVisual(tempRoot, qualifiedFirst:true));
        Test("Mod API v5: only world operation requests have the fixed ordered interactive ingress", TestModWorldOperationIngressLane);
        Test("Mod API v5: mixed legacy routing reserves operation IDs only for negotiated peers", TestLegacyOperationMessages);
        Test("Mod compatibility SDK: optional schema fence protects running peers", () => TestSdkSchemaFence(tempRoot, false));
        Test("Mod compatibility SDK: optional schema fence protects reloaded state", () => TestSdkSchemaFence(tempRoot, true));
        Test("Mod compatibility SDK: first admitted schema wins, not preflight or inactive peers", TestSdkFirstActiveSchema);
        Test("Mod compatibility SDK: server writers cannot seize an active empty namespace", () => TestSdkServerWriters(tempRoot));
        Test("Mod compatibility SDK: mixed historical WAL and SMA1 quarantine survives reload", TestSdkMixedSchemaStore);
        Test("Mod compatibility SDK: current optional registrations under strict pins", TestSdkCurrentOptionalPins);
        Test("Player Home: new handshake capability admits an old capability pin without accepting a legacy buyer", () => PlayerHomeHandshakeCapability(tempRoot));
        Test("Player Home: old client lists cannot create unpaid deeds", PlayerHomeRejectsUnpaidOwnership);
        Test("Player Home: two crews race a deed, checkpoint and reconnect", () => PlayerHomeServerRoundTrip(tempRoot));
        Test("Player Home: state-only deeds also work on durable worlds without native consumption", () => PlayerHomeServerRoundTrip(tempRoot, false));
        Test("Player Home: legacy schema recovers no partial property and changes no funds", PlayerHomeLegacyProof);
        Test("Player Home: seeded Solo deed preserves buyer and native wallet, generic exports cannot claim its sidecar", PlayerHomeVerifiedSoloSeed);
        Test("Vittles native recipes and Player Home: joint native genesis and independent title/recipe proofs",PlayerHomeAndVittlesVerifiedSoloSeed);
        Test("Player Home: an offline buyer retains title when changing crews", PlayerHomeCrewAccess);
        Test("Player Home: partial JSON cannot drop canonical house titles", () => TestPlayerHomePortableLayout(tempRoot));
        Test("Mod API v5: durable world operations", () => TestModApiV5WorldOperation(tempRoot));
        if (StoppedWorldPackProof.SupportsActivationVolume(tempRoot))
        {
            Test("Player Home: full World Pack preserves a paid deed, stored item and receipt", () => TestPlayerHomeFullPack(tempRoot));
            Test("M5/M7: an owned World Pack preserves a mod purchase and its queryable receipt", () => TestModWorldOperationWorldPack(tempRoot));
            Test("M7: one pinned portable repair rule is elected by both game shells", () => TestModWorldOperationPortableRepair(tempRoot));
        }
        else Console.WriteLine("SKIP M5/M7 mod World Pack: requires local Windows NTFS.");
        Test("Mod API v5: the server assigns required mods and leaves the rest optional or inactive",
            () => TestModApiV5WorldPolicy(tempRoot));
        Test("Mod API v5: requirements follow the server config and the Embedded host's version",
            () => TestModApiV5AssignmentFollowsConfig(tempRoot));
        Test("Mod API v5: a self-synchronizing mod replaces the built-in adapter", () => TestModApiV5SelfSynced(tempRoot));
        Test("Mod API v5: one player owns the world, each place and each loose item", () => TestModApiV5ScopeAuthority(tempRoot));
        Test("Mod API v5: two groups keep one last value through meeting, parting and a crash", () => TestModApiV5TwoGroups(tempRoot));
        Test("Mod API v5: the author sample counts visits and days once through merge, split, handover and a crash", () => TestModApiV5AuthorCounters(tempRoot));
        Test("Mod API v5: the author sample buys a place and swaps one item for two exactly once", () => TestModApiV5AuthorActions(tempRoot));
        Test("Mod API v5: the author sample marks a world once after a pause", () => TestModApiV5AuthorMarkPaused(tempRoot));
        Test("Mod API v5: the author sample stops after its world mark is denied", () => TestModApiV5AuthorMarkDenied(tempRoot));
        Test("Mod API v5: the author sample keeps a paid result until its handler is done", () => TestModApiV5AuthorHandler(tempRoot));
        Test("Mod API v5: the author sample repeats a shore exchange after the origin moved", () => TestModApiV5AuthorOrigin(tempRoot));
        Test("Mod API v5: the author sample never denies a purchase that can still run", () => TestModApiV5AuthorNotStarted(tempRoot));
        Test("Mod API v5: the author sample's file survives a failed or interrupted save", () => TestModApiV5AuthorFile(tempRoot));
        Test("Mod API v5: the author sample keeps a damaged file and does not buy", () => TestModApiV5AuthorDamagedFile(tempRoot));
    }

    private static void TestLegacyOperationMessages()
    {
        var transport = new ModApiSmokeTransport();
        var router = new ModApiRouter(transport);
        var mod = MakeModRec(V5Guid, ModRequirementPolicy.ClientOptional);
        WorldClientSession Peer(uint id, uint flags) => new WorldClientSession {
            SessionId = id, NetId = id, Stage = PeerJoinStage.Playing, ModApis = new[] { mod },
            EffectiveModApis = new[] { new NegotiatedModApiEntry { ModId = mod.ModId, NegotiatedFlags = flags } }
        };
        var legacy = Peer(2, 0);
        var other = Peer(3, 0);
        var writer = Peer(4, ModWorldOperationWire.NegotiatedFlag);
        var peers = new[] { legacy, other, writer }.ToDictionary(p => p.NetId);
        void Broadcast(WorldClientSession sender, ushort opcode)
        {
            router.RouteReliablePacket(sender, sender.ModApis, null, peers, p => p.ModApis,
                new ModPacketReliableMsg { ModId = mod.ModId, MessageId = opcode,
                    RoutingTarget = ModRoutingTarget.ToAllSessionPeers, Payload = new byte[] { 7 } }, 1000);
            router.RouteUnreliablePacket(sender, sender.ModApis, null, peers, p => p.ModApis,
                new ModPacketUnreliableMsg { ModId = mod.ModId, MessageId = opcode,
                    RoutingTarget = ModRoutingTarget.ToAllSessionPeers, Payload = new byte[] { 7 } }, 1000);
        }
        foreach (var opcode in new[] { ModWorldOperationWire.RequestId, ModWorldOperationWire.ResponseId })
        {
            transport.Sent.Clear();
            Broadcast(legacy, opcode);
            Assert(transport.Sent.Count == 2 && transport.Sent.All(x => x.SessionId == other.SessionId),
                "Both legacy lanes deliver to legacy peers only.");
            Broadcast(writer, opcode);
            Assert(transport.Sent.Count == 2, "Negotiated operation messages cannot escape as legacy traffic.");
        }
    }

    private static void TestModWorldOperationIngressLane()
    {
        var session = new WorldClientSession { EffectiveModApis = new[] {
            new NegotiatedModApiEntry { ModId = 11, NegotiatedFlags = ModWorldOperationWire.NegotiatedFlag },
            new NegotiatedModApiEntry { ModId = 12 }
        }};
        foreach (DeliveryMethod method in Enum.GetValues(typeof(DeliveryMethod)))
            for (byte channel = 0; channel < PeerExt.ChannelCount; channel++)
            {
                bool exact = channel == PeerExt.InteractiveChannel && method == DeliveryMethod.ReliableOrdered;
                Assert(ModPlatformDomainService.MatchesReliableModIngressLane(session, 11, ModWorldOperationWire.RequestId, channel, method) == exact,
                    "The world operation request must match the writer's exact lane.");
                Assert(ModPlatformDomainService.MatchesReliableModIngressLane(session, 11, 7, channel, method) &&
                    ModPlatformDomainService.MatchesReliableModIngressLane(session, 12, ModWorldOperationWire.RequestId, channel, method),
                    "The world operation lane rule must not change ordinary mod packet routing.");
            }
    }

    private static ModCapabilityEntry V5Cap(string guid, string version = "1.0.0", ulong flags = 0UL) =>
        new ModCapabilityEntry { Guid = guid, Version = version, FeatureFlags = flags };

    private static WorldServerHost V5Host(string tempRoot, string name, ModApiSmokeTransport transport,
        List<string> log, params string[] required)
    {
        var cfg = new ServerConfig { WorldId = name, WorldName = name, Port = 0, UseRealStarterWorld = false, ShareMods = false };
        cfg.RequiredModGuids.AddRange(required);
        return V5Host(tempRoot, transport, log, cfg);
    }

    private static WorldServerHost V5Host(string tempRoot, ModApiSmokeTransport transport, List<string> log, ServerConfig cfg)
    {
        var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), transport, cfg);
        if (log != null) host.LogSink = log.Add;
        return host;
    }

    private static uint V5Join(WorldServerHost host, ModApiSmokeTransport t, uint sid, ClientIdentity id,
        ModRegistrationRecord[] mods, ModCapabilityEntry[] caps, out string reject, Vector3? at = null,
        ClientPrefabGroup[] prefabs = null)
    {
        PlayerRecord p = host.Economy.EnsurePlayerCreated(id.PlayerId, "Sailor" + sid, "", 1000L);
        if (at.HasValue || p.SupportKind != SupportAnchorKind.Shore)
        {
            p.SupportKind = SupportAnchorKind.Shore;
            p.SupportPos = at ?? Vector3.zero;
        }
        int before = t.Disconnects.Count;
        uint net = AuthenticateModClient(host, t, sid, id, "Sailor" + sid, mods, out bool rejected, caps,
            configureSignedHello: (hello, _) => hello.ClientPrefabGroups = prefabs ?? Array.Empty<ClientPrefabGroup>());
        reject = rejected ? (t.Disconnects.Count > before ? t.Disconnects.Last().Detail : "rejected") : null;
        return net;
    }

    private static HelloExtAckMsg V5Ack(ModApiSmokeTransport t, uint sid) =>
        t.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<HelloExtAckMsg>().Last(a => a.Mode == 1);

    private static ModWorldStatus V5Negotiated(ModApiSmokeTransport t, uint sid, string guid)
    {
        uint id = ModIdHasher.ComputeModId(guid);
        return ModWorldPolicy.StatusFromFlags(V5Ack(t, sid).EffectiveModApis.Single(e => e.ModId == id).NegotiatedFlags);
    }

    private static Dictionary<string, ModWorldStatus> V5StatusList(ModApiSmokeTransport t, uint sid)
    {
        var frame = t.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<BubbleControlEnvelopeMsg>()
            .LastOrDefault(e => e.SubType == (ushort)ModBubbleControlSubType.ModWorldStatusList);
        if (frame == null) return new Dictionary<string, ModWorldStatus>(StringComparer.OrdinalIgnoreCase);
        Assert(ModScopeWire.TryReadStatusList(frame.Payload, out var rows), "Status list must decode");
        return rows.ToDictionary(r => r.Key, r => r.Value, StringComparer.OrdinalIgnoreCase);
    }

    private static void TestModApiV5WorldPolicy(string tempRoot)
    {
        // 1. The complete decision table.
        foreach (ModRequirementPolicy declared in Enum.GetValues(typeof(ModRequirementPolicy)))
            foreach (bool matches in new[] { true, false })
                Assert(ModWorldPolicy.Resolve(true, declared, matches) == ModWorldStatus.Required,
                    "A server-assigned mod is required whatever its author declared");
        Assert(ModWorldPolicy.Resolve(false, ModRequirementPolicy.WorldCritical, true) == ModWorldStatus.Inactive &&
            ModWorldPolicy.Resolve(false, ModRequirementPolicy.WorldCritical, false) == ModWorldStatus.Inactive,
            "An unassigned WorldCritical mod is inactive");
        Assert(ModWorldPolicy.Resolve(false, ModRequirementPolicy.SessionSymmetric, true) == ModWorldStatus.Optional &&
            ModWorldPolicy.Resolve(false, ModRequirementPolicy.ClientOptional, true) == ModWorldStatus.Optional,
            "A matching unassigned mod is optional");
        Assert(ModWorldPolicy.Resolve(false, ModRequirementPolicy.SessionSymmetric, false) == ModWorldStatus.Inactive &&
            ModWorldPolicy.Resolve(false, ModRequirementPolicy.ClientOptional, false) == ModWorldStatus.Optional,
            "Only the symmetric mod turns off on a mismatch");

        // Wire bounds.
        var rows = Enumerable.Range(0, 128).Select(i =>
            new KeyValuePair<string, ModWorldStatus>("com.smoke.row" + i, i % 2 == 0 ? ModWorldStatus.Required : ModWorldStatus.Inactive)).ToArray();
        BubbleControlEnvelopeMsg packed = ModScopeWire.WriteStatusList(rows);
        Assert(ModScopeWire.TryReadStatusList(packed.Payload, out var back) && back.SequenceEqual(rows), "Status list round-trips 128 rows");
        Assert(!ModScopeWire.TryReadStatusList(packed.Payload.Take(packed.Payload.Length - 1).ToArray(), out _) &&
            !ModScopeWire.TryReadStatusList(packed.Payload.Concat(new byte[1]).ToArray(), out _) &&
            !ModScopeWire.TryReadStatusList(null, out _), "Truncated, padded and missing lists are refused");

        var a = IdentityCrypto.GenerateIdentity();
        var b = IdentityCrypto.GenerateIdentity();
        var c = IdentityCrypto.GenerateIdentity();
        ModRegistrationRecord critical = MakeModRec(V5Guid, ModRequirementPolicy.WorldCritical, schema: 2);

        critical.Flags |= ModScopeWire.ScopeAwareRegistration;
        // 2. The first visitor cannot impose a mod on an empty world.
        var t = new ModApiSmokeTransport();
        var log = new List<string>();
        using (WorldServerHost host = V5Host(tempRoot, "v5-policy-open", t, log))
        {
            uint first = V5Join(host, t, 10, a, new[] { critical }, new[] { V5Cap(V5Guid) }, out string reject);
            Assert(first != 0 && reject == null, "An unassigned WorldCritical mod does not block its owner: " + reject);
            Assert(V5Negotiated(t, 10, V5Guid) == ModWorldStatus.Inactive && V5StatusList(t, 10)[V5Guid] == ModWorldStatus.Inactive,
                "Its status is inactive in both the acknowledgement and the list");
            Assert(V5Ack(t, 10).EffectiveModApis.Single(e => e.ModId == critical.ModId).NegotiatedFlags == ModWorldPolicy.InactiveFlag,
                "An inactive scope-aware mod has no negotiated write or endpoint capability");
            int ackAt = t.Sent.FindIndex(p => p.SessionId == 10 && p.Msg is HelloExtAckMsg h && h.Mode == 1);
            int listAt = t.Sent.FindIndex(p => p.SessionId == 10 && p.Msg is BubbleControlEnvelopeMsg e &&
                e.SubType == (ushort)ModBubbleControlSubType.ModWorldStatusList);
            int bootstrapAt = t.Sent.FindIndex(p => p.SessionId == 10 && p.Msg is JoinBootstrapBeginMsg);
            Assert(ackAt >= 0 && ackAt < listAt && listAt < bootstrapAt, "Statuses arrive before the world bootstrap");
            Assert(V5Join(host, t, 11, b, Array.Empty<ModRegistrationRecord>(), null, out reject) != 0,
                "A player without the mod joins: " + reject);
            Assert(host.ModCompat.GetPinnedModApisSnapshot().Length == 0, "Nothing was pinned");

            // An old client does not know the statuses, so the server refuses its traffic itself.
            V5Join(host, t, 12, c, new[] { critical }, new[] { V5Cap(V5Guid) }, out reject);
            Assert(reject == null, "A second owner of the mod joins too: " + reject);
            t.Sent.Clear();
            uint modId = critical.ModId;
            SendModWireMsg(host, 10, new ModPacketReliableMsg { ModId = modId, MessageId = 7, Flags = 0,
                RoutingTarget = ModRoutingTarget.ToAllSessionPeers, Payload = new byte[] { 1 } });
            Assert(!t.Sent.Any(p => p.Msg is ModPacketReliableMsg), "Packets of an inactive mod are not relayed");
            Guid request = Guid.NewGuid();
            SendModWireMsg(host, 10, new ModStateWriteMsg { ModId = modId, ClientRequestGuid = request,
                Ops = new[] { new ModStateWriteOp { Scope = ModStateScope.Global, KeyId = 1,
                    WritePolicy = ModWritePolicy.AnyAuthenticatedPeer, Value = new byte[] { 9 } } } });
            var receipt = t.Sent.Select(p => p.Msg).OfType<OperationReceiptMsg>().Single(r => r.ClientRequestGuid == request);
            Assert(receipt.Status == (byte)OperationReceiptStatus.Rejected && host.ModApi.EntryCount == 0,
                "State of an inactive mod is not stored");

            string line = "Mod " + V5Guid + "@1.0.0 is inactive in this world. To enable it for everyone, add \"" +
                V5Guid + "@1.0.0\" to RequiredModGuids.";
            Assert(log.Count(m => m.Contains(line)) == 1, "The operator gets one ready-to-paste line, got " +
                string.Join(" | ", log.Where(m => m.Contains("inactive"))));
        }

        // Unmatched schema delivery must not leak into an inactive or incompatible peer.
        var optional = MakeModRec(V5Guid, ModRequirementPolicy.ClientOptional);
        t = new ModApiSmokeTransport();
        using (WorldServerHost host = V5Host(tempRoot, "v5-policy-mixed", t, null))
        {
            V5Join(host, t, 10, a, new[] { optional }, null, out _);
            V5Join(host, t, 11, b, new[] { critical }, null, out _);
            t.Sent.Clear();
            SendModWireMsg(host, 10, new ModPacketReliableMsg { ModId = optional.ModId, MessageId = 7, Flags = 0,
                RoutingTarget = ModRoutingTarget.ToAllSessionPeers, Payload = new byte[] { 1 } });
            Assert(!t.Sent.Any(p => p.SessionId == 11 && p.Msg is ModPacketReliableMsg),
                "An inactive mod receives nothing even from a sender that skips the schema match");
        }

        // 3. An assigned mod is required, with a readable reason.
        t = new ModApiSmokeTransport();
        using (WorldServerHost host = V5Host(tempRoot, "v5-policy-required", t, null, V5Guid + "@1.0.0"))
        {
            V5Join(host, t, 10, b, Array.Empty<ModRegistrationRecord>(), null, out string missing);
            Assert(missing != null && missing.Contains(V5Guid) && missing.Contains("1.0.0"),
                "The refusal names the mod and version, got: " + missing);
            Assert(V5Join(host, t, 11, a, new[] { critical }, new[] { V5Cap(V5Guid) }, out string reject) != 0, "Owner joins: " + reject);
            Assert(V5Negotiated(t, 11, V5Guid) == ModWorldStatus.Required && V5StatusList(t, 11)[V5Guid] == ModWorldStatus.Required,
                "The assigned mod is required");
            Assert(V5Join(host, t, 14, c, new[] { critical }, null, out reject) != 0,
                "A registration under a GUID other than the plugin's satisfies the requirement: " + reject);
            ModRegistrationRecord older = MakeModRec(V5Guid, ModRequirementPolicy.WorldCritical, schema: 1);
            V5Join(host, t, 12, b, new[] { older }, new[] { V5Cap(V5Guid) }, out string schema);
            Assert(schema != null && schema.Contains("v2") && schema.Contains("v1"), "The refusal names both schemas, got: " + schema);
            V5Join(host, t, 13, b, Array.Empty<ModRegistrationRecord>(), new[] { V5Cap(V5Guid) }, out string unregistered);
            Assert(unregistered != null && unregistered.Contains(V5Guid), "The accepted registration is the reference, got: " + unregistered);
        }

        // 4. A symmetric mod with other settings turns off for the late player only.
        ModRegistrationRecord symA = MakeModRec(V5Guid, ModRequirementPolicy.SessionSymmetric);
        ModRegistrationRecord symB = symA.Clone();
        symB.ConfigFingerprint = 77u;
        t = new ModApiSmokeTransport();
        using (WorldServerHost host = V5Host(tempRoot, "v5-policy-symmetric", t, null))
        {
            V5Join(host, t, 10, a, new[] { symA }, new[] { V5Cap(V5Guid) }, out _);
            Assert(V5Join(host, t, 11, b, new[] { symB }, new[] { V5Cap(V5Guid) }, out string reject) != 0,
                "Different settings do not block the join: " + reject);
            Assert(V5Negotiated(t, 10, V5Guid) == ModWorldStatus.Optional && V5Negotiated(t, 11, V5Guid) == ModWorldStatus.Inactive,
                "The first registration stays active, the different one is inactive");
            // The reference follows the players who actually run it, not the first visitor of the day.
            host.OnPeerDisconnected(10, "bye");
            Assert(V5Join(host, t, 12, c, new[] { symB }, new[] { V5Cap(V5Guid) }, out _) != 0 &&
                V5Negotiated(t, 12, V5Guid) == ModWorldStatus.Optional, "The reference leaves with its last player");
        }

        // 5. A mod pinned by an earlier version stays required until the operator releases it.
        t = new ModApiSmokeTransport();
        string pinnedWorld = "v5-policy-legacy-pin";
        using (WorldServerHost host = V5Host(tempRoot, pinnedWorld, t, null))
        {
            host.Database.Sidecars[ServerModCompatCoordinator.SidecarPinnedCaps] = V5LegacyPins(critical);
            host.DrainAndSave();
        }
        t = new ModApiSmokeTransport();
        using (WorldServerHost host = V5Host(tempRoot, pinnedWorld, t, null))
        {
            V5Join(host, t, 10, b, Array.Empty<ModRegistrationRecord>(), null, out string missing);
            Assert(missing != null && missing.Contains(V5Guid), "The earlier pin survives an update, got: " + missing);
            Assert(V5Join(host, t, 11, a, new[] { critical }, new[] { V5Cap(V5Guid) }, out _) != 0 &&
                V5Negotiated(t, 11, V5Guid) == ModWorldStatus.Required, "The pinned mod remains required");
            string busy = host.ExecuteAdminCommand("modapi release " + V5Guid);
            Assert(host.ModCompat.GetPinnedModApisSnapshot().Length == 1 && busy.Contains("online"),
                "A mod in use is not released under its players: " + busy);
            host.OnPeerDisconnected(11, "bye");
            string released = host.ExecuteAdminCommand("modapi release " + V5Guid);
            Assert(released.Contains("Released") && host.ModCompat.GetPinnedModApisSnapshot().Length == 0, "Release: " + released);
            Assert(host.ExecuteAdminCommand("modapi release com.smoke.none").Contains("not pinned") &&
                host.ExecuteAdminCommand("modapi release").StartsWith("Usage:"), "Unknown and missing GUIDs are explained");
            host.SimulateCrashDispose();
        }
        t = new ModApiSmokeTransport();
        using (WorldServerHost host = V5Host(tempRoot, pinnedWorld, t, null))
            Assert(V5Join(host, t, 10, b, Array.Empty<ModRegistrationRecord>(), null, out string reject) != 0,
                "The release is durable: " + reject);

        // 6. Vittles and Player Home are no longer refused by name.
        t = new ModApiSmokeTransport();
        using (WorldServerHost host = V5Host(tempRoot, t, null, new ServerConfig { WorldId="v5-policy-unblocked-vittles", ShareMods=false, DurableCommandWorld=true }))
        {
            Assert(!host.Config.AllowUnsupportedDedicatedMods, "The override stays off");
            var galley=MakeModRec(GalleyScopedItem.Guid,ModRequirementPolicy.ClientOptional);galley.ModVersion="1.0.80";galley.Flags=ModScopeWire.ScopeAwareRegistration;
            Assert(V5Join(host,t,10,a,new[]{galley},new[]{V5Cap("com.dixiecapt.sailwind.vittles","1.0.80",(ulong)ModFeatures.VittlesSoup)},out string reject)!=0,
                "Current scoped Vittles joins: "+reject);
        }
        t = new ModApiSmokeTransport();
        using(WorldServerHost host=V5Host(tempRoot,"v5-policy-unblocked-home",t,null))
        {
            var deeds=MakeModRec(PlayerHomeDeed.Adapter,ModRequirementPolicy.ClientOptional);
            deeds.SchemaVersion=PlayerHomeDeed.Schema; deeds.Flags|=ModWorldOperationWire.RegistrationFlag|PlayerHomeDeed.Flag;
            Assert(V5Join(host,t,10,a,new[]{deeds},new[]{V5Cap("com.yourname.playerhome")},out string reject)!=0,
                "Player Home joins: "+reject);
        }

        // 7. The built-in adapter handler refuses a mod that is inactive here.
        const string colors = "com.nandbrew.boatcolors";
        t = new ModApiSmokeTransport();
        using (WorldServerHost host = V5Host(tempRoot, "v5-policy-adapter", t, null))
        {
            ulong feature = (ulong)ModFeatures.BoatColors;
            V5Join(host, t, 10, a, new[] { MakeModRec(colors, ModRequirementPolicy.WorldCritical) },
                new[] { V5Cap(colors, flags: feature) }, out _);
            V5Join(host, t, 11, b, Array.Empty<ModRegistrationRecord>(), new[] { V5Cap(colors, flags: feature) }, out _);
            Assert((V5Ack(t, 10).EffectiveModFeatures & feature) == 0 && (V5Ack(t, 11).EffectiveModFeatures & feature) != 0,
                "The adapter feature is withheld from the inactive mod only");
            t.Sent.Clear();
            var paint = new BoatColorStateMsg { Key = "hull", R = 1f };
            SendModWireMsg(host, 10, paint);
            Assert(!host.Database.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarBoatColors),
                "The adapter handler ignores the inactive mod");
        }
    }

    // The host's installed mods decide an Embedded world; an update or removal there must not lock the host out.
    private static void TestModApiV5AssignmentFollowsConfig(string tempRoot)
    {
        var owner = IdentityCrypto.GenerateIdentity();
        var guest = IdentityCrypto.GenerateIdentity();
        ModRegistrationRecord v1 = MakeModRec(V5Guid, ModRequirementPolicy.SessionSymmetric, schema: 1);
        ModRegistrationRecord v2 = MakeModRec(V5Guid, ModRequirementPolicy.SessionSymmetric, schema: 2, version: "2.0.0");
        const string world = "v5-policy-follows-config";
        var t = new ModApiSmokeTransport();
        using (WorldServerHost host = V5Host(tempRoot, world, t, null, V5Guid + "@1.0.0"))
        {
            Assert(V5Join(host, t, 10, owner, new[] { v1 }, new[] { V5Cap(V5Guid) }, out _) != 0, "Owner starts with version 1");
            host.DrainAndSave();
        }
        t = new ModApiSmokeTransport();
        using (WorldServerHost host = V5Host(tempRoot, world, t, null, V5Guid + "@2.0.0"))
        {
            host.EmbeddedOwnerPlayerId = owner.PlayerId;
            Assert(V5Join(host, t, 10, guest, new[] { v2 }, new[] { V5Cap(V5Guid, "2.0.0") }, out _) == 0,
                "Only the host replaces the reference");
            Assert(V5Join(host, t, 11, owner, new[] { v2 }, new[] { V5Cap(V5Guid, "2.0.0") }, out string reject) != 0,
                "The host's update is accepted: " + reject);
            Assert(V5Join(host, t, 12, guest, new[] { v2 }, new[] { V5Cap(V5Guid, "2.0.0") }, out reject) != 0,
                "Guests follow the host's version: " + reject);
            host.DrainAndSave();
        }
        t = new ModApiSmokeTransport();
        using (WorldServerHost host = V5Host(tempRoot, world, t, null))
        {
            Assert(V5Join(host, t, 10, owner, Array.Empty<ModRegistrationRecord>(), null, out string reject) != 0,
                "Removing the mod from the requirements removes its pin: " + reject);
            Assert(host.ModCompat.GetPinnedModApisSnapshot().Length == 0, "No stale pin remains");
        }
    }

    private static ModRegistrationRecord V5SelfSynced(string guid, ModRequirementPolicy policy, string version = "2.0.0")
    {
        ModRegistrationRecord row = MakeModRec(guid, policy, version: version);
        row.Flags |= ModScopeWire.SelfSyncedRegistration;
        return row;
    }

    private static void TestModApiV5SelfSynced(string tempRoot)
    {
        const string terra = "com.terraincognita";
        const string colors = "com.nandbrew.boatcolors";
        ulong feature = (ulong)ModFeatures.BoatColors;
        var a = IdentityCrypto.GenerateIdentity();
        var b = IdentityCrypto.GenerateIdentity();
        var c = IdentityCrypto.GenerateIdentity();

        // 1. A mod without a working adapter joins as soon as it synchronizes itself.
        var t = new ModApiSmokeTransport();
        using (WorldServerHost host = V5Host(tempRoot, "v5-self-blocked", t, null))
        {
            Assert(!host.Config.AllowUnsupportedDedicatedMods, "The override stays off");
            V5Join(host, t, 10, a, new[] { MakeModRec(terra, ModRequirementPolicy.SessionSymmetric) }, new[] { V5Cap(terra) }, out string plain);
            Assert(plain != null && plain.Contains("Terra Incognita"), "Registering alone does not lift the refusal, got: " + plain);
            Assert(V5Join(host, t, 11, b, new[] { V5SelfSynced(terra, ModRequirementPolicy.SessionSymmetric) },
                new[] { V5Cap(terra, "2.0.0") }, out string reject) != 0, "A self-synchronizing mod joins: " + reject);
        }

        // 2. One required mod never runs both ways in a world. The players who are there decide.
        t = new ModApiSmokeTransport();
        var adapterCap = V5Cap(colors, "1.0.0", feature);
        ModRegistrationRecord self = V5SelfSynced(colors, ModRequirementPolicy.SessionSymmetric);
        using (WorldServerHost host = V5Host(tempRoot, "v5-self-required", t, null, colors))
        {
            Assert(V5Join(host, t, 10, a, Array.Empty<ModRegistrationRecord>(), new[] { adapterCap }, out string reject) != 0,
                "The adapter player starts the world: " + reject);
            V5Join(host, t, 11, b, new[] { self }, new[] { V5Cap(colors, "2.0.0") }, out reject);
            Assert(reject != null && reject.Contains("synchronizes itself in version 2.0.0") && reject.Contains("built-in adapter"),
                "The self-synchronizing player gets the reason and version, got: " + reject);
            host.OnPeerDisconnected(10, "bye");
            Assert(V5Join(host, t, 12, b, new[] { self }, new[] { V5Cap(colors, "2.0.0") }, out reject) != 0,
                "With the adapter player gone the other version may start: " + reject);
            V5Join(host, t, 13, a, Array.Empty<ModRegistrationRecord>(), new[] { adapterCap }, out reject);
            Assert(reject != null && reject.Contains("uses the built-in adapter in version 1.0.0") && reject.Contains("2.0.0"),
                "The adapter player gets both versions, got: " + reject);
            V5Join(host, t, 14, c, new[] { MakeModRec(colors, ModRequirementPolicy.SessionSymmetric) }, new[] { adapterCap }, out reject);
            Assert(reject != null && reject.Contains("uses the built-in adapter in version 1.0.0"),
                "Registering without the flag counts as using the adapter, got: " + reject);
        }

        // 3. An optional one turns off instead of mixing two kinds of synchronization.
        t = new ModApiSmokeTransport();
        using (WorldServerHost host = V5Host(tempRoot, "v5-self-optional", t, null))
        {
            V5Join(host, t, 10, a, Array.Empty<ModRegistrationRecord>(), new[] { adapterCap }, out _);
            Assert(V5Join(host, t, 11, b, new[] { self }, new[] { V5Cap(colors, "2.0.0") }, out string reject) != 0 &&
                V5Negotiated(t, 11, colors) == ModWorldStatus.Inactive, "The late optional version is inactive: " + reject);
        }

        // 4. The server adapter ignores such a mod even if its client still advertises the feature.
        t = new ModApiSmokeTransport();
        using (WorldServerHost host = V5Host(tempRoot, "v5-self-adapter", t, null))
        {
            V5Join(host, t, 10, a, new[] { self }, new[] { V5Cap(colors, "2.0.0", feature) }, out _);
            Assert(V5Negotiated(t, 10, colors) == ModWorldStatus.Optional && (V5Ack(t, 10).EffectiveModFeatures & feature) == 0,
                "The active self-synchronizing mod gets no adapter feature");
            SendModWireMsg(host, 10, new BoatColorStateMsg { Key = "hull", R = 1f });
            Assert(!host.Database.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarBoatColors), "The adapter handler stores nothing");
        }
    }

    // SMC3 exactly as v4 servers wrote it, with one API pin.
    private static byte[] V5LegacyPins(ModRegistrationRecord m)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, System.Text.Encoding.UTF8);
        w.Write(0x534D4333u);
        w.Write(false);
        w.Write(0);
        w.Write(true);
        w.Write(1);
        w.Write(m.ModGuid); w.Write(m.DisplayName); w.Write(m.ModVersion);
        w.Write(m.ModId); w.Write(m.SchemaVersion); w.Write((byte)m.Requirement);
        w.Write(m.ConfigFingerprint); w.Write(m.PrefabFingerprint); w.Write(m.Flags);
        w.Flush();
        return ms.ToArray();
    }
}
