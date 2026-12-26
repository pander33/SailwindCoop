using System;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.ModApi;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunModBondTests(string tempRoot)
    {
        Test("Bubble adapters: legacy and negotiated producer frames", TestProducerFrames);
        Test("Bubble adapters: mixed profiles and producer handoff", () => TestProducerRouting(tempRoot));
        Test("HHM: two actors converge, legacy sidecar normalization and late join", TestHookConvergence);
        Test("HHM: delayed replica, vessel rebuild, detach and Classic host acceptance", TestHookClientReplay);
        Test("ModAPI: the server endpoint follows session transitions", TestModServerPeer);
        Test("Encounters: scoped replacement, repeated crossing and fresh restart", TestTransientEncounters);
        Test("Compat rules: actual owner witness is informational in 107/108", () => TestPlayableOwnerManifest(tempRoot));
        Test("Compat rules: Embedded and configured standalone profile values", () => TestExplicitSimulationProfiles(tempRoot));
        Test("Compat rules: profile admission, optional inventory and legacy handshake", () => TestSimulationRuleAdmission(tempRoot));
        Test("Compat rules: native and replica wreckage teardown", () =>
        {
            var set = new EncounterWreckageSet<string>();
            var retired = new System.Collections.Generic.List<string>();
            for (int i = 0; i < 33; ++i)
            {
                var spawn = new EncounterStateMsg { Kind = EncounterSyncKind.WreckageSpawn, X = i };
                Assert(set.Add(spawn, i == 0 ? "native" : i.ToString(), retired.Add), "track native and remote identically");
                Assert(!set.Add(spawn, "second-copy", retired.Add), "server echo cannot create a duplicate");
            }
            Assert(retired.SequenceEqual(new[] { "native" }), "local producer visual retired at the same cap");
            set.Clear(retired.Add);
            Assert(set.Count == 0 && retired.Count == 33, "scoped replacement retires every tracked owner/replica exactly once");
        });
        Test("Compat rules: wreckage retention stays bounded and identical across handoff and bubble crossings", () =>
        {
            const ModFeatures feature = ModFeatures.RandomEncounters;
            var compat = new ServerModCompatCoordinator(new WorldDatabase(), new ServerConfig());
            var sender = new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = true, BubbleId = 10,
                NetId = 2, SessionId = 17, ModFeatures = feature };
            void Add(uint bubble, int x, EncounterSyncKind kind = EncounterSyncKind.WreckageSpawn)
            {
                sender.BubbleId = bubble;
                Assert(compat.HandleModMessage(new EncounterStateMsg { Kind = kind, X = x, Index = (byte)(x % 64) },
                    sender, null, null), "leader publishes");
            }
            int[] Wrecks(uint bubble) => compat.BuildBubbleScopedMessages(feature, bubble).Select(b => b.Message)
                .OfType<EncounterStateMsg>().Where(e => e.Kind == EncounterSyncKind.WreckageSpawn).Select(e => (int)e.X).ToArray();
            for (int i = 1; i <= 33; ++i) Add(10, i);
            Add(10, 22);  // same pose = same transient visual, not a new cargo item
            Assert(Wrecks(10).SequenceEqual(Enumerable.Range(2, 32)), "late join: expected latest 32, got " + Wrecks(10).Length);
            // Other bubbles and recycled whale slots must not evict bubble 10's visuals.
            for (uint b = 11; b < 20; ++b)
                for (int i = 1; i <= 40; ++i) { Add(b, i); Add(b, i, EncounterSyncKind.WhaleSpawn); }
            sender.NetId = 3; sender.SessionId = 18;
            Add(10, 34);
            Assert(Wrecks(10).SequenceEqual(Enumerable.Range(3, 32)) && Wrecks(11).SequenceEqual(Enumerable.Range(9, 32)),
                "handover and a return visit observe each bubble's independent latest 32");
            compat.OnActiveBubblesChanged(new uint[] { 10 });
            Assert(Wrecks(11).Length == 0 && Wrecks(10).SequenceEqual(Enumerable.Range(3, 32)), "retired bubble removes its own visuals");
        });
    }

    private static void TestProducerFrames()
    {
        var msg = new BubbleAssignMsg { BubbleId = 4, BubbleEpoch = 5, LeaderNetId = 6,
            MemberNetIds = new uint[] { 6, 7 }, SimulatedBoatIndices = new ushort[] { 8 } };
        byte[] Encode()
        {
            var w = new NetDataWriter();
            msg.Serialize(w);
            return w.CopyData();
        }
        var copy = new BubbleAssignMsg();
        void Decode(byte[] data) => copy.Deserialize(new NetDataReader(data));
        void Reject(byte[] data)
        {
            try { Decode(data); } catch (InvalidDataException) { return; }
            throw new Exception("Invalid bubble producer extension accepted");
        }
        foreach (bool deck in new[] { false, true })
        {
            msg.PendingHandoverBoatIndices = deck ? new ushort[] { 8 } : null;
            msg.ProducerFeatures = null;
            var legacy = Encode();
            Assert(legacy.Length == (deck ? 34 : 29), "legacy assignment size");
            foreach (var mask in new[] { ModFeatures.None, ModFeatures.SeaLife, BubbleAssignMsg.ProducerMask })
            {
                msg.ProducerFeatures = mask;
                byte[] data = Encode();
                Decode(data);
                Assert(data.Length == legacy.Length + 9 && data.Take(legacy.Length).SequenceEqual(legacy) &&
                    copy.ProducerFeatures == mask && (copy.PendingHandoverBoatIndices != null) == deck,
                    "independent optional trailers");
                Reject(data.Take(data.Length - 1).ToArray());
                Reject(data.Concat(new byte[] { 0 }).ToArray());
                data[data.Length - 1] = 128;
                Reject(data);
                Decode(legacy);
                Assert(!copy.ProducerFeatures.HasValue, "legacy frame clears previous mask");
            }
        }
        const ModFeatures all = BubbleAssignMsg.ProducerMask | ModFeatures.SharedMarkets;
        Assert(BubbleAssignMsg.FilterRemoteFeatures(all, false, null) == all &&
            BubbleAssignMsg.FilterRemoteFeatures(all, true, null) == ModFeatures.SharedMarkets &&
            BubbleAssignMsg.FilterRemoteFeatures(all, true, ModFeatures.BetterNpcBoats) ==
                (ModFeatures.SharedMarkets | ModFeatures.BetterNpcBoats) &&
            BubbleAssignMsg.FilterRemoteFeatures(ModFeatures.None, true, all) == ModFeatures.None,
            "legacy, pre-assignment and local feature intersection");
    }

    private static void TestProducerRouting(string tempRoot)
    {
        var transport = new ModApiSmokeTransport();
        var config = new ServerConfig { WorldId = "mod-producer", PinFirstClientMods = false, Port = 0 };
        using var host = new WorldServerHost(Path.Combine(tempRoot, "mod-producer"), transport, config);
        uint Join(uint sid, ModFeatures features, HelloExtClientFeatures flags)
        {
            var id = IdentityCrypto.GenerateIdentity();
            string name = "Player" + sid;
            var player = host.Database.GetOrCreatePlayer(id.PlayerId, name, "");
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = new Vector3(sid, 0, 0);
            ModCapabilityEntry Entry(string guid) => new ModCapabilityEntry
            {
                Guid = guid, Version = "1.0", FeatureFlags = (ulong)(features & ModCapabilityMap.FeatureFlagsForGuid(guid))
            };
            var caps = new[] { Entry("com.yourname.sailwind.sealifeplugin"), Entry("com.raddude.randomencounters"),
                Entry("com.raddude.betternpcboats"), Entry("optional.cosmetic") };
            uint netId = AuthenticateModClient(host, transport, sid, id, name, null, out bool rejected, caps, coreFeatures: flags);
            Assert(!rejected && netId != 0, "mixed adapter profiles must not block gameplay");
            var acks = transport.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<HelloExtAckMsg>();
            bool Offered(HelloExtAckMsg ack) => (ack.ServerFlags & (uint)HelloExtServerFlags.BubbleModProducers) != 0;
            Assert(Offered(acks.First()) && Offered(acks.Last()) == ((flags & HelloExtClientFeatures.BubbleModProducers) != 0),
                "producer capability offered first and acknowledged only for opt-in clients");
            return netId;
        }
        BubbleAssignMsg Latest(uint sid) => transport.Sent.Where(p => p.SessionId == sid)
            .Select(p => p.Msg).OfType<BubbleAssignMsg>().Last();

        const HelloExtClientFeatures route = HelloExtClientFeatures.BubbleModProducers;
        uint a = Join(11, ModFeatures.SeaLife | ModFeatures.RandomEncounters, HelloExtClientFeatures.None);
        uint b = Join(12, ModFeatures.None, route);
        uint c = Join(13, BubbleAssignMsg.ProducerMask, route | HelloExtClientFeatures.DeckHandoverFence);
        uint d = Join(14, ModFeatures.RandomEncounters, route);
        var originalBubble = Latest(13).BubbleId;
        Assert(host.ModCompat.HandleModMessage(new EncounterStateMsg { Kind = EncounterSyncKind.WreckageSpawn, X = 123 },
            new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = true, BubbleId = originalBubble, NetId = a,
                SessionId = 11, ModFeatures = ModFeatures.RandomEncounters }, null, null), "leader publishes a retained wreck");
        var source = new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = true, BubbleId = originalBubble,
            NetId = a, SessionId = 11, ModFeatures = ModFeatures.RandomEncounters };
        Assert(host.ModCompat.HandleModMessage(new EncounterStateMsg { Kind = EncounterSyncKind.WhaleSpawn, Index = 4, X = 5 }, source, null, null), "retained whale slot");
        Assert(host.ModCompat.HandleModMessage(new EncounterStateMsg { Kind = EncounterSyncKind.WhaleSpawn, Index = 255, Flag = true }, source, null, null), "transient whale audio edge");
        Assert(Latest(11).ProducerFeatures == null && Latest(12).ProducerFeatures == ModFeatures.None &&
            Latest(13).LeaderNetId == a && Latest(13).ProducerFeatures == (ModFeatures.SeaLife | ModFeatures.RandomEncounters) &&
            Latest(13).PendingHandoverBoatIndices != null, "project only the leader/follower intersection");
        host.OnPeerDisconnected(11, "handoff");
        host.Tick(host.ClockMs + 500);
        Assert(Latest(13).LeaderNetId == b && Latest(13).ProducerFeatures == ModFeatures.None,
            "follower retains gameplay but stops suppressing mods when the new leader has none");
        int cut = transport.Sent.Count;
        host.OnPeerDisconnected(12, "promotion");
        host.Tick(host.ClockMs + 500);
        Assert(Latest(13).LeaderNetId == c && Latest(13).ProducerFeatures == BubbleAssignMsg.ProducerMask,
            "now the adapter-equipped leader can send each stream");
        Assert(Latest(14).BubbleId == originalBubble && Latest(14).LeaderNetId == c, "same bubble, previously incapable producer replaced");
        var after = transport.Sent.Skip(cut).Where(p => p.SessionId == 14).Select(p => p.Msg).ToList();
        var replay = after.OfType<EncounterStateMsg>().ToArray();
        int assignAt = after.FindIndex(m => m is BubbleAssignMsg assign && assign.LeaderNetId == c);
        Assert(assignAt >= 0 && after.FindIndex(m => m is EncounterStateMsg) > assignAt &&
            replay.Count(e => e.Kind == EncounterSyncKind.ClearAll) == 1 &&
            replay.Count(e => e.Kind == EncounterSyncKind.WreckageSpawn && e.X == 123) == 1,
            "follower regaining producer receives retained wreckage once after assign");
        Assert(replay.Count(e => e.Kind == EncounterSyncKind.WhaleSpawn && e.Index == 4) == 1 &&
            !replay.Any(e => e.Kind == EncounterSyncKind.WhaleSpawn && e.Index == 255),
            "replay updates one existing slot without repeating entrance sound or spawning another whale");
    }

    private static HookAttachmentMsg Tool(int hook, int item, bool attached = true) => new HookAttachmentMsg
    {
        Attached = attached, HookId = hook, HookPrefab = 77, ItemId = item, ItemPrefab = 88,
    };

    private static void TestHookConvergence()
    {
        const ModFeatures feature = ModFeatures.HooksHangMore;
        var db = new WorldDatabase();
        var compat = new ServerModCompatCoordinator(db, new ServerConfig());
        var transport = new CapturingTransport();
        var peers = new[]
        {
            new ModCompatSenderContext { IsPlaying = true, SessionId = 101, NetId = 2, ModFeatures = feature },
            new ModCompatSenderContext { IsPlaying = true, SessionId = 102, NetId = 3, ModFeatures = feature },
            new ModCompatSenderContext { IsPlaying = true, SessionId = 103, NetId = 4, ModFeatures = ModFeatures.None },
        };
        void Send(int index, HookAttachmentMsg msg)
        {
            var writer = new NetDataWriter();
            msg.Serialize(writer);
            Assert(compat.HandleModMessage(msg.Type, writer.CopyData(), peers[index], transport, peers), "hook accepted");
        }
        HookAttachmentMsg[] Current() => compat.BuildBaselineMessages(feature)
            .Select(b => b.Message).OfType<HookAttachmentMsg>().Where(h => h.Attached).ToArray();

        Send(0, Tool(703, 700));
        Send(1, Tool(703, 701));
        Send(0, Tool(704, 701));
        Send(1, Tool(703, 701, false));
        Assert(transport.Sent.All(p => p.SessionId != 103), "skip unsupported peers");
        foreach (var actor in peers.Take(2))
        {
            var messages = transport.Sent.Where(p => p.SessionId == actor.SessionId)
                .Select(p => (HookAttachmentMsg)p.Msg).ToArray();
            Assert(messages.Length == 6 && messages[0].Attached && !messages[1].Attached &&
                messages[2].Attached && !messages[3].Attached && messages[4].Attached &&
                !messages[5].Attached, "ordered decisions include sender and replaced pair");
            var replica = new HookBondTracker();
            foreach (var msg in messages) replica.Observe(msg, null, false, 0f);
            Assert(replica.TryGetTool(701, out var tool) && tool.HookId == 704 &&
                !replica.TryGetTool(700, out _) && !replica.TryGetHook(703, out _), "clients converge");
        }
        compat.BindDatabase(db, new ServerConfig());
        Assert(Current().Single().SameBond(Tool(704, 701)), "restart restores current pair only");
        transport.Sent.Clear();
        compat.SendHookBaseline(transport, 104);
        Assert(transport.Sent.Count == 2 && transport.Sent[0].Msg is HookAttachmentMsg reset &&
            reset.Kind == HookAttachmentKind.ClearAll && transport.Sent[1].Msg is HookAttachmentMsg live &&
            live.SameBond(Tool(704, 701)), "post-ACK snapshot is current and scoped");

        var anchor = new HookAttachmentMsg { Kind = HookAttachmentKind.Anchor, Attached = true,
            HookId = 704, HookPrefab = 77, BoatIndex = 5 };
        Send(0, anchor);
        anchor.HookId = 705;
        Send(0, anchor);
        anchor.BoatIndex = 6;
        anchor.HookId = 706;
        Send(0, anchor);
        Assert(Current().Length == 2 && Current().All(h => h.Kind == HookAttachmentKind.Anchor) &&
            Current().Any(h => h.BoatIndex == 5 && h.HookId == 705), "anchor identity is per vessel");

        string key = ServerModCompatCoordinator.SidecarHooksHangMore;
        var bytes = db.Sidecars[key];
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(bytes, 0, 4);
            writer.Write(3);
            foreach (var row in new[] { Tool(703, 700), Tool(704, 700), Tool(704, 701) })
            {
                var data = new NetDataWriter();
                row.Serialize(data);
                writer.Write(data.CopyData());
            }
            db.Sidecars[key] = stream.ToArray();
        }
        compat.BindDatabase(db, new ServerConfig());
        Assert(Current().Single().SameBond(Tool(704, 701)) && BitConverter.ToInt32(db.Sidecars[key], 4) == 1,
            "legacy overlapping pairs normalized in serialized order");
        Send(0, Tool(704, 701, false));
        compat.BindDatabase(db, new ServerConfig());
        Assert(Current().Length == 0, "detach survives reload");
    }

    private static void TestHookClientReplay()
    {
        var client = new HookBondTracker();
        var msg = Tool(703, 700);
        client.Observe(msg, null, false, 0f);
        int applied = 0;
        client.Poll(0f, _ => false, null);
        client.Poll(16f, _ => false, null);
        client.Poll(20f, _ => ++applied > 0, null);
        client.Poll(35f, _ => false, null);
        client.Poll(50f, _ => ++applied > 0, null);
        Assert(applied == 2, "late materialization and vessel rebuild");
        client.Observe(msg.CopyBond(false), null, false, 51f);
        client.Poll(60f, _ => ++applied > 0, null);
        Assert(applied == 2, "detached tool cannot reappear");
        for (int i = 0; i < 80; i++) client.Observe(Tool(100 + i, 200 + i), null, false, 65f);
        int attempts = 0;
        client.Poll(70f, _ => ++attempts > 0, null);
        Assert(attempts == 32, "bounded per-tick work");
        client.Clear();
        Assert(!client.TryGetTool(200, out _), "clear retires previous session");

        var requests = new HookBondTracker();
        int accepted = 0;
        requests.Observe(msg, null, true, 0f);
        requests.Poll(1f, _ => false, _ => accepted++);
        requests.Poll(2f, _ => true, _ => accepted++);
        requests.Poll(3f, _ => true, _ => accepted++);
        requests.Observe(msg, null, true, 4f);
        requests.CancelPending(msg.CopyBond(false));
        requests.Poll(5f, _ => true, _ => accepted++);
        Assert(accepted == 1, "Classic relay once on drop and never after cancellation");
    }

    private static void TestTransientEncounters()
    {
        const ModFeatures feature = ModFeatures.RandomEncounters;
        var db = new WorldDatabase();
        var compat = new ServerModCompatCoordinator(db, new ServerConfig());
        var sender = new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = true, BubbleId = 10,
            NetId = 2, SessionId = 17, ModFeatures = feature };
        void Send(EncounterStateMsg msg) => Assert(compat.HandleModMessage(msg, sender, null, null), "encounter accepted");
        EncounterStateMsg[] Baseline(uint bubble) => compat.BuildBubbleScopedMessages(feature, bubble)
            .Select(b => b.Message).OfType<EncounterStateMsg>().ToArray();
        var wreck = new EncounterStateMsg { Kind = EncounterSyncKind.WreckageSpawn, X = 2, Y = 4, Z = 5 };
        Send(new EncounterStateMsg { Kind = EncounterSyncKind.DenseFog, Flag = true });
        Send(new EncounterStateMsg { Kind = EncounterSyncKind.FishingBonanza, Flag = true, FloatArg = 200 });
        Send(wreck);
        Send(wreck);
        Send(new EncounterStateMsg { Kind = EncounterSyncKind.WhaleSpawn, Index = 4, X = 100 });
        Send(new EncounterStateMsg { Kind = EncounterSyncKind.WhaleSpawn, Index = 4, X = 101 });
        Send(new EncounterStateMsg { Kind = EncounterSyncKind.WhaleSpawn, Index = 255, Flag = true });
        sender.BubbleId = 11;
        Send(new EncounterStateMsg { Kind = EncounterSyncKind.IntenseStorm, Index = 1 });
        Assert(Baseline(0).Single().Kind == EncounterSyncKind.ClearAll, "no wildcard replay before assignment");
        for (int crossing = 0; crossing < 2; crossing++)
        {
            var a = Baseline(10);
            Assert(a.Length == 5 && a[0].Kind == EncounterSyncKind.ClearAll &&
                a.Count(m => m.SameWreckage(wreck)) == 1 && a.Single(m => m.Kind == EncounterSyncKind.WhaleSpawn).X == 101,
                "A replaces replicas and retains only latest whale state");
            var b = Baseline(11);
            Assert(b.Length == 2 && b[0].Kind == EncounterSyncKind.ClearAll &&
                b[1].Kind == EncounterSyncKind.IntenseStorm, "B does not inherit A");
        }
        Send(new EncounterStateMsg { Kind = EncounterSyncKind.IntenseStorm, Index = 0 });
        Assert(Baseline(11).Length == 1, "neutral producer retires previous storm");
        Assert(!db.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarEncounters), "transient encounters not persisted");
        var writer = new NetDataWriter();
        wreck.Serialize(writer);
        using (var stream = new MemoryStream())
        using (var legacy = new BinaryWriter(stream))
        {
            legacy.Write(0x534D4331u); // Legacy "SMC1" sidecar header.
            legacy.Write(1);
            legacy.Write(writer.Length);
            legacy.Write(writer.CopyData());
            db.Sidecars[ServerModCompatCoordinator.SidecarEncounters] = stream.ToArray();
        }
        compat.BindDatabase(db, new ServerConfig());
        Assert(Baseline(10).Length == 1 && Baseline(11).Length == 1 &&
            !db.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarEncounters), "restart ignores obsolete wildcard history");

    }

    private static void TestModServerPeer()
    {
        var registry = new ModEndpointRegistry();
        const uint mod = 37;
        registry.ResetForDedicatedHandshake(null, 2, Guid.NewGuid());
        Assert(!registry.IsPeerCompatible(mod, 3, 1) && !registry.HasServerEndpoint(mod) &&
            !registry.HasActiveRemotePeer(mod, 3, 2), "a server without the mod is no peer for it");
        registry.ResetForDedicatedHandshake(new[] { new NegotiatedModApiEntry
            { ModId = mod, SchemaVersion = 3, NegotiatedFlags = 1 } }, 2, Guid.NewGuid());
        Assert(registry.IsPeerCompatible(mod, 3, 1) && registry.HasServerEndpoint(mod) &&
            !registry.IsPeerCompatible(mod, 2, 1), "the server endpoint is peer 1");
        registry.Clear();
        Assert(!registry.IsPeerCompatible(mod, 3, 1) && !registry.HasServerEndpoint(mod), "nothing is left after the session");
    }
}
