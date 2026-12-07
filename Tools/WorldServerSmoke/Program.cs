using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static void Assert(bool cond, string message)
    {
        if (!cond) throw new Exception(message);
    }

    private static void Test(string name, Action body)
    {
        try
        {
            body();
            _passed++;
            Console.WriteLine("PASS " + name);
        }
        catch (Exception ex)
        {
            _failed++;
            Console.Error.WriteLine("FAIL " + name + ": " + ex);
        }
    }

    private static int Main()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "sailwind-worldserver-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            Test("Zero-Unity dependency audit and Crc32 / SteamJoinLink sanity", TestZeroUnityAndPrimitives);
            Test("IdentityStore secp256k1 Schnorr auth, tamper rejection, reload, and banlist", () => TestIdentity(tempRoot));
            Test("WalJournal crash tail recovery and idempotent ReceiptCache", () => TestWalRecovery(tempRoot));
            Test("CheckpointWriter corrupt current generation falls back to previous.manifest + WAL replay", () => TestCheckpointFallback(tempRoot));
            Test("BubbleClusterer 900/1350 hysteresis, 10s split hold, hard edges, chain merge, rings, Parked", TestClusterer);
            Test("LeaderElection +50 sticky and HandoverCoordinator 1500 ms failover synthesis", TestLeaderAndFailover);
            Test("Economy 50-thread contention, disconnect PlayerHand rollback, and LiarDice hidden hands", () => TestEconomyAndDice(tempRoot));
            Test("Live 3-client LiteNetLib UDP session isolation, VoiceData filter, MarketQuery, and DrainAndSave", () => TestLiveUdpSession(tempRoot));
            Test("JoinBootstrapCodec binary round-trip and corrupt-magic rejection", TestJoinBootstrapCodec);
            Test("EmbeddedWorldServer 2-peer in-process session, bubble relay envelope, and DrainAndSave", () => TestEmbeddedWorldServer(tempRoot));
            Test("Live UDP template cache-miss stream and ResumeChunkIndex=-1 cache-hit bypass", () => TestLiveTemplateTransferAndBypass(tempRoot));
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }

        Console.WriteLine("WorldServer smoke: " + _passed + " passed, " + _failed + " failed");
        return _failed == 0 ? 0 : 1;
    }

    private static void TestZeroUnityAndPrimitives()
    {
        Assembly asm = typeof(WorldServerHost).Assembly;
        string[] refs = asm.GetReferencedAssemblies().Select(a => a.Name).ToArray();
        foreach (string forbidden in new[] { "UnityEngine", "UnityEngine.CoreModule", "Assembly-CSharp", "Crest", "BepInEx", "0Harmony", "Facepunch.Steamworks.Win64" })
            Assert(!refs.Any(r => string.Equals(r, forbidden, StringComparison.OrdinalIgnoreCase)),
                "Forbidden assembly reference found: " + forbidden);

        uint crc = Crc32.Compute(Encoding.ASCII.GetBytes("123456789"));
        Assert(crc == 0xCBF43926u, "Crc32 standard vector mismatch: " + crc.ToString("X8"));

        string srv = SteamJoinLink.FormatServer("127.0.0.1", 7777);
        Assert(SteamJoinLink.TryParseTarget(srv, out JoinLinkTarget t) && t.Kind == JoinLinkTargetKind.DedicatedServer && t.Host == "127.0.0.1" && t.Port == 7777,
            "SteamJoinLink srv parse failed");
    }

    private static void TestIdentity(string tempRoot)
    {
        string keyPath = Path.Combine(tempRoot, "auth", "coop_identity.key");
        ClientIdentity id1 = IdentityCrypto.LoadOrCreateKeyFile(keyPath);
        Assert(id1.PrivateKey.Length == 32 && id1.PublicKey.Length == 32 && id1.PlayerId != Guid.Empty, "generated identity lengths invalid");

        ClientIdentity id2 = IdentityCrypto.LoadOrCreateKeyFile(keyPath);
        Assert(id1.PlayerId == id2.PlayerId && id1.PublicKey.SequenceEqual(id2.PublicKey), "reloaded identity mismatch");

        byte[] challenge = Array.Empty<byte>();
        byte[] payloadHash = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, "w1", id1.PublicKey, challenge);
        byte[] sig = IdentityCrypto.Sign(id1.PrivateKey, payloadHash);
        Assert(IdentityCrypto.Verify(id1.PublicKey, payloadHash, sig), "Schnorr verify failed");

        byte[] tamperedSig = (byte[])sig.Clone();
        tamperedSig[10] ^= 0x01;
        Assert(!IdentityCrypto.Verify(id1.PublicKey, payloadHash, tamperedSig), "tampered signature must fail");

        var cfg = new ServerConfig { WorldId = "w1", Passcode = "secret42" };
        var store = new IdentityStore(cfg);
        var hello = new HelloExtMsg
        {
            ProtocolVersion = Protocol.Version,
            WorldId = "w1",
            PlayerName = "Cap",
            IdentityPubKey = id1.PublicKey,
            AuthSignature = sig,
            SteamTicketOpt = Encoding.UTF8.GetBytes("secret42"),
        };
        Assert(store.AuthorizeJoin(hello, "w1", Protocol.Version, challenge, out Guid authedId, out _, out string reason) && authedId == id1.PlayerId,
            "AuthorizeJoin failed: " + reason);

        store.Ban(id1.PlayerId.ToString("N"));
        Assert(!store.AuthorizeJoin(hello, "w1", Protocol.Version, challenge, out _, out RejectReason rBan, out _) && rBan == RejectReason.SessionLocked,
            "Banned identity must be rejected");
    }

    private static void TestWalRecovery(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "wal-world");
        var cfg = new ServerConfig { WorldId = "wal-test", Port = 0 };
        var db = WorldDatabase.CreateDefault(cfg.WorldId);
        Guid p1 = Guid.NewGuid();
        Guid p2 = Guid.NewGuid();
        PlayerRecord r1 = db.GetOrCreatePlayer(p1, "Alice", "");
        PlayerRecord r2 = db.GetOrCreatePlayer(p2, "Bob", "");
        r1.Currencies[0] = 50000;
        r2.Currencies[0] = 0;
        r2.IsOnline = true;

        var receipts = new ReceiptCache(16384, 24);
        var lastReq = Guid.Empty;
        using (var wal = new WalJournal(worldDir, 64 * 1024))
        {
            wal.OpenAndScan(0UL, out _);
            var econ = new EconomyEngine(db, wal, receipts);
            for (int i = 0; i < 1000; i++)
            {
                Guid req = Guid.NewGuid();
                if (i == 500) lastReq = req;
                OperationReceiptMsg rec = econ.TransferWallet(p1, p2, req, 0, 10, 1000L + i);
                Assert(rec.Status == (byte)OperationReceiptStatus.Applied, "WAL op " + i + " failed");
            }
            Assert(db.LastOperationId == 1000UL && db.Players[p1].Currencies[0] == 40000 && db.Players[p2].Currencies[0] == 10000,
                "Unexpected balances after 1000 WAL writes");

            // Idempotent receipt lookup before simulated crash
            OperationReceiptMsg cached = econ.TransferWallet(p1, p2, lastReq, 0, 10, 2000L);
            Assert(cached.Status == (byte)OperationReceiptStatus.DuplicateCached && cached.OperationId == 501UL && db.Players[p1].Currencies[0] == 40000,
                "Duplicate request must return cached receipt without double-spend");
        }

        // Corrupt tail: append truncated/garbled bytes onto latest journal segment
        string lastSeg = Directory.GetFiles(Path.Combine(worldDir, "operations"), "*.journal").OrderBy(f => f).Last();
        long originalLength = new FileInfo(lastSeg).Length;
        using (var fs = new FileStream(lastSeg, FileMode.Append, FileAccess.Write))
        {
            byte[] garbage = { 0x50, 0x4F, 0x57, 0x53, 99, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7 };
            fs.Write(garbage, 0, garbage.Length);
            fs.Flush(true);
        }

        // Recover into a fresh WorldDatabase with zero checkpoint (replays all 1000 operations)
        var recoveredDb = WorldDatabase.CreateDefault(cfg.WorldId);
        recoveredDb.GetOrCreatePlayer(p1, "Alice", "").Currencies[0] = 50000;
        var recR2 = recoveredDb.GetOrCreatePlayer(p2, "Bob", "");
        recR2.Currencies[0] = 0;
        recR2.IsOnline = true;
        var recReceipts = new ReceiptCache(16384, 24);

        using (var wal2 = new WalJournal(worldDir, 64 * 1024))
        {
            List<WalRecord> allValid = wal2.OpenAndScan(0UL, out List<WalRecord> replay);
            Assert(wal2.TruncatedTailBytes == 15, "Expected 15 truncated tail bytes, got " + wal2.TruncatedTailBytes);
            Assert(new FileInfo(lastSeg).Length == originalLength, "Journal tail not restored to clean boundary");
            Assert(allValid.Count == 1000 && replay.Count == 1000, "Expected 1000 valid records, got " + allValid.Count);

            var econ2 = new EconomyEngine(recoveredDb, wal2, recReceipts);
            for (int i = 0; i < replay.Count; i++) econ2.ApplyWalReplay(replay[i]);
            Assert(recoveredDb.LastOperationId == 1000UL &&
                   recoveredDb.Players[p1].Currencies[0] == 40000 &&
                   recoveredDb.Players[p2].Currencies[0] == 10000,
                   "Replayed balances mismatch after WAL recovery");
        }
    }

    private static void TestCheckpointFallback(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "cp-fallback");
        Guid p1 = Guid.NewGuid();
        Guid p2 = Guid.NewGuid();

        // Phase 1: create world, Gen 2 checkpoint at OpId=2, commit OpId=3..5, write Gen 3 checkpoint at OpId=5, then simulate crash!
        var crashHost = new WorldServerHost(worldDir, new NullTransport(), new ServerConfig { WorldId = "cp-test", Port = 0 });
        try
        {
            var r1 = crashHost.Database.GetOrCreatePlayer(p1, "A", "");
            var r2 = crashHost.Database.GetOrCreatePlayer(p2, "B", "");
            r1.Currencies[0] = 1000;
            r2.Currencies[0] = 0;
            r2.IsOnline = true;

            for (int i = 0; i < 2; i++)
                Assert(crashHost.Economy.TransferWallet(p1, p2, Guid.NewGuid(), 0, 100, 100 + i).Status == (byte)OperationReceiptStatus.Applied, "pre-cp1");
            GenerationManifest m1 = crashHost.Checkpoints.WriteCheckpoint(crashHost.Database.CloneSnapshot(), crashHost.Receipts.Snapshot());
            Assert(m1.Generation == 2 && m1.LastOperationId == 2, "Expected gen 2 at OpId 2, got gen " + m1.Generation + " op " + m1.LastOperationId);

            for (int i = 0; i < 3; i++)
                Assert(crashHost.Economy.TransferWallet(p1, p2, Guid.NewGuid(), 0, 50, 200 + i).Status == (byte)OperationReceiptStatus.Applied, "post-cp1");
            GenerationManifest m2 = crashHost.Checkpoints.WriteCheckpoint(crashHost.Database.CloneSnapshot(), crashHost.Receipts.Snapshot());
            Assert(m2.Generation == 3 && m2.LastOperationId == 5, "Expected gen 3 at OpId 5");
        }
        finally
        {
            crashHost.SimulateCrashDispose();
        }

        // Corrupt Gen 3 world-state.bin
        string gen3File = Path.Combine(worldDir, "generations", "000003", "world-state.bin");
        byte[] bytes = File.ReadAllBytes(gen3File);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(gen3File, bytes);

        using (var recovered = new WorldServerHost(worldDir, new NullTransport(), new ServerConfig { WorldId = "cp-test", Port = 0 }))
        {
            Assert(recovered.Checkpoints.LoadedFromPreviousFallback, "Expected automatic fallback to previous.manifest");
            Assert(recovered.ReplayedWalRecords == 3, "Expected 3 WAL records (OpId 3..5) replayed, got " + recovered.ReplayedWalRecords);
            Assert(recovered.Database.LastOperationId == 5UL, "Expected restored OpId=5, got " + recovered.Database.LastOperationId);
            Assert(recovered.Database.Players[p1].Currencies[0] == 650 && recovered.Database.Players[p2].Currencies[0] == 350,
                "Restored balances mismatch: A=" + recovered.Database.Players[p1].Currencies[0] + " B=" + recovered.Database.Players[p2].Currencies[0]);
        }
    }

    private static void TestClusterer()
    {
        var clusterer = new BubbleClusterer();
        Guid p1 = Guid.NewGuid();
        Guid p2 = Guid.NewGuid();
        Guid p3 = Guid.NewGuid();

        var players = new List<ClusterPlayerInput>
        {
            new ClusterPlayerInput { NetId = 2, PlayerId = p1, RealPos = new Vector3(0f, 0f, 0f), AboardBoatIndex = 1 },
            new ClusterPlayerInput { NetId = 3, PlayerId = p2, RealPos = new Vector3(1050f, 0f, 0f), AboardBoatIndex = 2 },
        };
        var vessels = new List<ClusterVesselInput>
        {
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 1, RealPos = new Vector3(0f, 0f, 0f) },
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 2, RealPos = new Vector3(1050f, 0f, 0f) },
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 3, RealPos = new Vector3(5000f, 0f, 0f) }, // parked empty
        };

        ClusterStepResult step0 = clusterer.Step(0, players, vessels);
        Assert(step0.Bubbles.Count == 2, "At 1050m slow speed, expected 2 separate bubbles");
        Assert(step0.ParkedBoatIndices.Contains(3), "Boat 3 at 5000m must stay Parked");

        // Move boat 2 within 880m -> Merge!
        players[1] = new ClusterPlayerInput { NetId = 3, PlayerId = p2, RealPos = new Vector3(880f, 0f, 0f), AboardBoatIndex = 2 };
        vessels[1] = new ClusterVesselInput { VesselId = vessels[1].VesselId, BoatIndex = 2, RealPos = new Vector3(880f, 0f, 0f) };
        ClusterStepResult stepMerge = clusterer.Step(250, players, vessels);
        Assert(stepMerge.Bubbles.Count == 1 && stepMerge.Bubbles[0].SimulatedBoatIndices.Count == 2, "Expected merge at <= 900m");

        // Separate past 1350m to 1450m: held for < 10s, splits at >= 10s
        players[1] = new ClusterPlayerInput { NetId = 3, PlayerId = p2, RealPos = new Vector3(1450f, 0f, 0f), AboardBoatIndex = 2 };
        vessels[1] = new ClusterVesselInput { VesselId = vessels[1].VesselId, BoatIndex = 2, RealPos = new Vector3(1450f, 0f, 0f) };
        ClusterStepResult hold1 = clusterer.Step(5000, players, vessels);
        Assert(hold1.Bubbles.Count == 1, "Must remain merged at t=5s past 1350m");

        // Tow hard dependency edge must keep merged even past 10s
        var tow = new List<HardDependencyEdge> { new HardDependencyEdge { Kind = HardDependencyKind.TowOrMooring, BoatIndexA = 1, BoatIndexB = 2 } };
        ClusterStepResult towHold = clusterer.Step(20000, players, vessels, tow);
        Assert(towHold.Bubbles.Count == 1, "Hard edge (TowOrMooring) must prevent split");

        // Remove hard edge and hold 10s+ -> clean split
        clusterer.Step(21000, players, vessels);
        ClusterStepResult afterSplit = clusterer.Step(31500, players, vessels);
        Assert(afterSplit.Bubbles.Count == 2, "Expected split after 10s > 1350m without hard edges");

        // Prewarm (2400/2800) + Horizon (6500/7500) + Transitive chain A(0)-B(700)-C(1400)
        var chainPlayers = new List<ClusterPlayerInput>
        {
            new ClusterPlayerInput { NetId = 2, PlayerId = p1, RealPos = new Vector3(0f, 0f, 0f), AboardBoatIndex = 1 },
            new ClusterPlayerInput { NetId = 3, PlayerId = p2, RealPos = new Vector3(700f, 0f, 0f), AboardBoatIndex = 2 },
            new ClusterPlayerInput { NetId = 4, PlayerId = p3, RealPos = new Vector3(1400f, 0f, 0f), AboardBoatIndex = 3 },
        };
        var chainVessels = new List<ClusterVesselInput>
        {
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 1, RealPos = new Vector3(0f, 0f, 0f) },
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 2, RealPos = new Vector3(700f, 0f, 0f) },
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 3, RealPos = new Vector3(1400f, 0f, 0f) },
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 4, RealPos = new Vector3(2600f, 0f, 0f) }, // inside Prewarm without merging (1200m from Boat 3, 1900m from centroid)
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 5, RealPos = new Vector3(6400f, 0f, 0f) }, // inside Horizon
        };
        var chainCluster = new BubbleClusterer();
        ClusterStepResult chainRes = chainCluster.Step(0, chainPlayers, chainVessels);
        Assert(chainRes.Bubbles.Count == 1 && chainRes.Bubbles[0].MemberNetIds.Count == 3, "Transitive chain A-B-C must unite");
        Assert(!chainRes.ParkedBoatIndices.Contains(4), "Boat 4 at 2300m must wake (not Parked)");
        Assert(chainRes.ParkedBoatIndices.Contains(5), "Empty boat 5 at 6400m stays Parked");
        Assert(chainRes.Bubbles[0].PrewarmBoatIndices.Contains(4) && chainRes.Bubbles[0].HorizonBoatIndices.Contains(5),
            "Rings mismatch: Prewarm must contain 4 and Horizon must contain 5");
    }

    private static void TestLeaderAndFailover()
    {
        var cands = new List<LeaderCandidate>
        {
            new LeaderCandidate { NetId = 2, RttP95Ms = 45, JitterMs = 2, LossRate = 0f, IsCurrentLeader = true },
            new LeaderCandidate { NetId = 3, RttP95Ms = 20, JitterMs = 2, LossRate = 0f, IsCurrentLeader = false },
        };
        Assert(LeaderElection.SelectLeader(cands) == 2u, "+50 sticky bonus should retain NetId 2 despite 25ms higher RTT");

        var db = WorldDatabase.CreateDefault("failover");
        VesselRecord v = db.Vessels.Values.First();
        v.RealPos = new Vector3(1234f, 0f, -567f);
        v.RudderInput = 0.42f;
        v.AnchorSet = true;
        v.AnchorLength = 15f;

        var ho = new HandoverCoordinator();
        VesselHandoverFreezeMsg freeze = ho.BeginHandover(v.BoatIndex, v.VesselId, 1, 2, oldLeaderNetId: 2, newLeaderNetId: 3, nowMs: 1000);
        Assert(freeze.NewLeaderNetId == 3 && ho.ActiveCount == 1, "Handover freeze mismatch");

        // Before 1500ms -> no timeout failover
        Assert(ho.PollTimeouts(2000, 1500, db).Count == 0, "Should not failover before 1500ms");
        // At 1500ms -> automatic synthesis from DB / BubbleCheckpoint
        var failovers = ho.PollTimeouts(2500, 1500, db);
        Assert(failovers.Count == 1 && failovers[0].Key == 3u, "Expected failover snapshot for NewLeader 3");
        Assert(failovers[0].Value.Anchor.Set && Math.Abs(failovers[0].Value.RealPos.x - 1234f) < 0.01f, "Failover snapshot lost boat state");

        Assert(ho.OnCommitReceived(3u, new VesselHandoverCommitMsg
        {
            HandoverId = freeze.HandoverId,
            NewEpoch = 2,
            BoatIndex = v.BoatIndex,
            EngagedAtTick = 999,
        }, out _), "Handover commit failed");
        Assert(ho.ActiveCount == 0, "Handover should clear after commit");
    }

    private static void TestEconomyAndDice(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "econ-dice");
        using (var host = new WorldServerHost(worldDir, new NullTransport(), new ServerConfig { WorldId = "race", Port = 0 }))
        {
            var players = new Guid[50];
            for (int i = 0; i < 50; i++)
            {
                players[i] = Guid.NewGuid();
                host.Database.GetOrCreatePlayer(players[i], "P" + i, "").Currencies[0] = 5000;
            }

            // 50 concurrent threads buying the exact same shop shelf (Port 1, chandlery, slot 0)
            int wins = 0;
            Parallel.For(0, 50, i =>
            {
                OperationReceiptMsg rec = host.Economy.BuyShopItem(players[i], Guid.NewGuid(), 1, "chandlery", 0, 1000, out _);
                if (rec.Status == (byte)OperationReceiptStatus.Applied)
                    Interlocked.Increment(ref wins);
            });
            Assert(wins == 1, "ShopBuy race must produce strictly 1 winner, got " + wins);

            // 50 concurrent threads buying the exact same boat berth
            int boatWins = 0;
            Parallel.For(0, 50, i =>
            {
                OperationReceiptMsg rec = host.Economy.PurchaseBoat(players[i], Guid.NewGuid(), 1, 0, 1001, out _, out _);
                if (rec.Status == (byte)OperationReceiptStatus.Applied)
                    Interlocked.Increment(ref boatWins);
            });
            Assert(boatWins == 1, "BoatPurchase race must produce strictly 1 winner, got " + boatWins);

            foreach (var p in host.Database.Players.Values)
                Assert(p.Currencies[0] >= 0, "Negative balance detected!");

            // Disconnect PlayerHand rollback
            VesselRecord vessel = host.Database.Vessels.Values.First();
            uint heldItemId = host.Database.AllocateItemId();
            host.Database.Items[heldItemId] = new ItemRecord
            {
                ItemId = heldItemId,
                PrefabIndex = 55,
                Placement = ItemPlacementKind.PlayerHand,
                HolderPlayerId = players[0],
                LastConfirmedKind = SupportAnchorKind.Vessel,
                LastConfirmedVesselId = vessel.VesselId,
                LastConfirmedPos = new Vector3(1f, 2f, 3f),
                ItemRevision = 4,
            };
            var returned = host.Database.ReleaseDisconnectedPlayerHands(players[0]);
            Assert(returned.Count == 1 &&
                   returned[0].Placement == ItemPlacementKind.VesselDeck &&
                   returned[0].VesselId == vessel.VesselId &&
                   returned[0].ItemRevision == 5,
                   "PlayerHand disconnect rollback failed");

            // Liar's Dice server-authoritative hidden hands
            Assert(host.Dice.HandleRequest(players[0], 2, "P0", 1, new DiceRequestMsg { Action = DiceAction.Place, TableId = 7 }, 100), "dice place");
            Assert(host.Dice.HandleRequest(players[0], 2, "P0", 1, new DiceRequestMsg { Action = DiceAction.SetMode, TableId = 7, Mask = 1 }, 100), "dice mode");
            Assert(host.Dice.HandleRequest(players[0], 2, "P0", 1, new DiceRequestMsg { Action = DiceAction.Join, TableId = 7 }, 100), "dice j1");
            Assert(host.Dice.HandleRequest(players[1], 3, "P1", 1, new DiceRequestMsg { Action = DiceAction.Join, TableId = 7 }, 100), "dice j2");
            Assert(host.Dice.HandleRequest(players[0], 2, "P0", 1, new DiceRequestMsg { Action = DiceAction.Start, TableId = 7 }, 100), "dice start");

            DiceStateMsg view0 = host.Dice.BuildStateForViewer(7, players[0]);
            DiceStateMsg view1 = host.Dice.BuildStateForViewer(7, players[1]);
            DiceStateMsg viewSpec = host.Dice.BuildStateForViewer(7, players[2]);
            Assert(view0.LiarHands[0] > 0 && view0.LiarHands[5] == 0, "P0 must see only seat 0 hands");
            Assert(view1.LiarHands[0] == 0 && view1.LiarHands[5] > 0, "P1 must see only seat 1 hands");
            Assert(viewSpec.LiarHands.All(b => b == 0), "Spectator must see 0 hidden hands before reveal");
        }
    }

    private sealed class TestUdpClient : INetEventListener, IDisposable
    {
        public readonly ClientIdentity Identity;
        public readonly NetManager Net;
        public NetPeer Peer;
        public uint AssignedNetId;
        public uint SubscriptionId;
        public uint BubbleId;
        public uint BubbleEpoch;
        public uint LeaderNetId;
        public long BaselineTick;
        public int SpawnGrants;
        public int CatchUpBarriers;
        public int BootstrapEnds;
        public int TemplateChunks;
        public int TemplateEnds;
        public bool LastTemplateOk;
        public string LastTemplateSha = "";
        public readonly List<byte[]> ReceivedTemplateChunks = new List<byte[]>();
        public readonly List<RelayStampedEnvelopeMsg> StampedEnvelopes = new List<RelayStampedEnvelopeMsg>();
        public readonly List<MsgType> ReceivedTypes = new List<MsgType>();
        public readonly List<VoiceDataMsg> ReceivedVoices = new List<VoiceDataMsg>();
        public readonly List<MarketSnapshotMsg> ReceivedMarkets = new List<MarketSnapshotMsg>();
        public readonly List<OperationReceiptMsg> ReceivedReceipts = new List<OperationReceiptMsg>();

        public TestUdpClient()
        {
            Identity = IdentityCrypto.GenerateIdentity();
            Net = new NetManager(this)
            {
                ChannelsCount = PeerExt.ChannelCount,
                UpdateTime = 10,
                AutoRecycle = false,
            };
        }

        public void Connect(int port, string worldId, string name)
        {
            Assert(Net.Start(), "client net start failed");
            Peer = Net.Connect("127.0.0.1", port, LiteNetLibWorldTransport.ConnectionKey);
        }

        public void SendHello(string worldId, string name, string cachedSha)
        {
            byte[] payloadHash = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, worldId, Identity.PublicKey, Array.Empty<byte>());
            byte[] sig = IdentityCrypto.Sign(Identity.PrivateKey, payloadHash);
            Send(new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 1,
                WorldId = worldId,
                PlayerName = name,
                IdentityPubKey = Identity.PublicKey,
                AuthSignature = sig,
                CachedTemplateSha256 = cachedSha ?? "",
                GameBuild = "1.0-beta",
            });
        }

        public void Send(INetMessage msg, DeliveryMethod method = DeliveryMethod.ReliableOrdered)
        {
            var w = Protocol.Write(msg);
            Peer.Send(w, PeerExt.ChannelFor(msg.Type), method);
        }

        void INetEventListener.OnPeerConnected(NetPeer peer) => Peer = peer;
        void INetEventListener.OnPeerDisconnected(NetPeer peer, DisconnectInfo info) { }
        void INetEventListener.OnNetworkError(IPEndPoint endPoint, SocketError socketError) { }
        void INetEventListener.OnNetworkLatencyUpdate(NetPeer peer, int latency) { }
        void INetEventListener.OnConnectionRequest(ConnectionRequest request) => request.Reject();
        void INetEventListener.OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType) => reader.Recycle();

        void INetEventListener.OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            try
            {
                MsgType type = Protocol.PeekType(reader);
                ReceivedTypes.Add(type);
                INetMessage msg = Protocol.ReadBody(type, reader);
                if (msg is HelloExtAckMsg ack) AssignedNetId = ack.AssignedNetId;
                else if (msg is TemplateChunkMsg tc) { TemplateChunks++; ReceivedTemplateChunks.Add(tc.Data ?? Array.Empty<byte>()); }
                else if (msg is TemplateEndMsg te) { TemplateEnds++; LastTemplateOk = te.Ok; LastTemplateSha = te.TemplateSha256 ?? ""; }
                else if (msg is JoinBootstrapEndMsg jb) { BootstrapEnds++; BaselineTick = jb.BaselineTick; }
                else if (msg is CatchUpBarrierMsg cb) { CatchUpBarriers++; SubscriptionId = cb.SubscriptionId; }
                else if (msg is SpawnGrantMsg sg) { SpawnGrants++; BubbleId = sg.BubbleId; BubbleEpoch = sg.BubbleEpoch; LeaderNetId = sg.LeaderNetId; }
                else if (msg is BubbleAssignMsg ba) { BubbleId = ba.BubbleId; BubbleEpoch = ba.BubbleEpoch; LeaderNetId = ba.LeaderNetId; }
                else if (msg is RelayStampedEnvelopeMsg env) StampedEnvelopes.Add(env);
                else if (msg is VoiceDataMsg vm) ReceivedVoices.Add(vm);
                else if (msg is MarketSnapshotMsg ms) ReceivedMarkets.Add(ms);
                else if (msg is OperationReceiptMsg or) ReceivedReceipts.Add(or);
            }
            finally { reader.Recycle(); }
        }

        public void Dispose()
        {
            if (Net.IsRunning) Net.Stop();
        }
    }

    private static void TestLiveUdpSession(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "live-udp");
        var cfg = new ServerConfig { WorldId = "live-world", Port = 0, CheckpointIntervalSeconds = 120 };
        int boundPort;
        uint purchasedItemId = 0u;

        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 16), "UDP server bind failed");
            boundPort = transport.BoundPort;
            Assert(boundPort > 0, "Expected ephemeral UDP port > 0");

            using (var host = new WorldServerHost(worldDir, transport, cfg))
            using (var c1 = new TestUdpClient())
            using (var c2 = new TestUdpClient())
            using (var c3 = new TestUdpClient())
            {
                // Place C1 & C2 at Al'Ankh (20m apart), C3 at Emerald Lagoon (140km away)
                PlayerRecord p1 = host.Database.GetOrCreatePlayer(c1.Identity.PlayerId, "Leader1", "");
                p1.SupportKind = SupportAnchorKind.Shore;
                p1.SupportPos = new Vector3(10f, 0f, 10f);
                p1.Currencies[0] = 1000;

                PlayerRecord p2 = host.Database.GetOrCreatePlayer(c2.Identity.PlayerId, "Member2", "");
                p2.SupportKind = SupportAnchorKind.Shore;
                p2.SupportPos = new Vector3(30f, 0f, 10f);

                PlayerRecord p3 = host.Database.GetOrCreatePlayer(c3.Identity.PlayerId, "Remote3", "");
                p3.SupportKind = SupportAnchorKind.Shore;
                p3.SupportPos = new Vector3(120025f, 0f, 80015f);

                c1.Connect(boundPort, cfg.WorldId, "Leader1");
                c2.Connect(boundPort, cfg.WorldId, "Member2");
                c3.Connect(boundPort, cfg.WorldId, "Remote3");

                PumpUntil(() => c1.Peer != null && c1.Peer.ConnectionState == ConnectionState.Connected &&
                                c2.Peer != null && c2.Peer.ConnectionState == ConnectionState.Connected &&
                                c3.Peer != null && c3.Peer.ConnectionState == ConnectionState.Connected,
                          5000, host, c1, c2, c3);

                c1.SendHello(cfg.WorldId, "Leader1", host.Checkpoints.TemplateSha256);
                c2.SendHello(cfg.WorldId, "Member2", host.Checkpoints.TemplateSha256);
                c3.SendHello(cfg.WorldId, "Remote3", host.Checkpoints.TemplateSha256);

                PumpUntil(() => c1.BootstrapEnds == 1 && c2.BootstrapEnds == 1 && c3.BootstrapEnds == 1,
                          5000, host, c1, c2, c3);

                c1.Send(new ClientBootstrapReadyMsg { SessionId = 1, AppliedBaselineTick = c1.BaselineTick, SceneLoadOk = true });
                c2.Send(new ClientBootstrapReadyMsg { SessionId = 2, AppliedBaselineTick = c2.BaselineTick, SceneLoadOk = true });
                c3.Send(new ClientBootstrapReadyMsg { SessionId = 3, AppliedBaselineTick = c3.BaselineTick, SceneLoadOk = true });

                PumpUntil(() => c1.SpawnGrants == 1 && c2.SpawnGrants == 1 && c3.SpawnGrants == 1 &&
                                c1.CatchUpBarriers == 3 && c2.CatchUpBarriers == 3 && c3.CatchUpBarriers == 3,
                          5000, host, c1, c2, c3);

                c1.Send(new CatchUpAckMsg { SubscriptionId = c1.SubscriptionId, LastSeq = 3 });
                c2.Send(new CatchUpAckMsg { SubscriptionId = c2.SubscriptionId, LastSeq = 3 });
                c3.Send(new CatchUpAckMsg { SubscriptionId = c3.SubscriptionId, LastSeq = 3 });

                PumpUntil(() => host.PlayingCount == 3 && host.ActiveBubbleCount == 2 &&
                                c1.BubbleId != 0 && c1.BubbleId == c2.BubbleId && c3.BubbleId != 0 && c3.BubbleId != c1.BubbleId,
                          5000, host, c1, c2, c3);

                uint b1LeaderNetId = c1.LeaderNetId;
                TestUdpClient leader = c1.AssignedNetId == b1LeaderNetId ? c1 : c2;
                TestUdpClient member = ReferenceEquals(leader, c1) ? c2 : c1;

                c1.ReceivedTypes.Clear();
                c2.ReceivedTypes.Clear();
                c3.ReceivedTypes.Clear();

                // 1. Member sends SteerRequest -> wrapped in RelayStampedEnvelope ONLY to Bubble 1 Leader!
                member.Send(new SteerRequestMsg { BoatIndex = 1, Generation = 1, Input = 0.3f });
                // 2. Leader sends BoatState & Normal Voice (<70m) -> relayed to Bubble 1 Member, ZERO packets to Remote3!
                leader.Send(new BoatStateMsg { NetId = leader.AssignedNetId, BoatIndex = 1, Tick = 100 });
                leader.Send(new VoiceDataMsg { SpeakerNetId = 999999u, Sequence = 1, Flags = (byte)VoiceFlags.None, Length = 8, Buffer = new byte[VoiceDataMsg.MaxPayloadBytes] }, DeliveryMethod.Unreliable);

                // 3. C3 queries Port 1 market remotely
                c3.Send(new MarketQueryMsg { RequestId = 77, PortId = 1, LastKnownPortRevision = 0 });

                // 4. C1 purchases shop shelf slot 0
                c1.Send(new ShopRequestMsg { Kind = ShopKind.Buy, KeeperIndex = 0, PrefabIndex = 88 });

                PumpUntil(() => leader.StampedEnvelopes.Count >= 1 &&
                                member.ReceivedTypes.Contains(MsgType.BoatState) &&
                                member.ReceivedVoices.Count >= 1 &&
                                c3.ReceivedMarkets.Count >= 1 &&
                                c1.ReceivedReceipts.Count >= 1,
                          5000, host, c1, c2, c3);

                Assert(leader.StampedEnvelopes[0].TrueSenderNetId == member.AssignedNetId &&
                       leader.StampedEnvelopes[0].InnerMsgType == MsgType.SteerRequest,
                       "RelayStampedEnvelope must stamp genuine TrueSenderNetId");
                Assert(member.ReceivedVoices[0].SpeakerNetId == leader.AssignedNetId,
                       "VoiceData SpeakerNetId must be stamped by server against spoofing");
                Assert(!c3.ReceivedTypes.Contains(MsgType.BoatState) &&
                       !c3.ReceivedTypes.Contains(MsgType.VoiceData) &&
                       !c3.ReceivedTypes.Contains(MsgType.RelayStampedEnvelope),
                       "Remote Bubble 2 client C3 received cross-bubble leaked packets!");
                Assert(c3.ReceivedMarkets[0].PortId == 1 && c3.ReceivedMarkets[0].Goods.Length > 0, "Remote MarketQuery failed");
                Assert(c1.ReceivedReceipts[0].Status == (byte)OperationReceiptStatus.Applied, "UDP ShopRequest receipt failed");
                purchasedItemId = BitConverter.ToUInt32(c1.ReceivedReceipts[0].ResultPayload, 0);

                // Voice 70m vs 135m Shout distance test inside same bubble
                leader.ReceivedVoices.Clear();
                member.ReceivedVoices.Clear();
                member.Send(new PlayerStateMsg { NetId = member.AssignedNetId, Frame = CoordFrame.World, Pos = new Vector3(110f, 0f, 10f) });
                PumpTicks(host, c1, c2, c3, 5);
                // Distance is 100m (> 70m normal, <= 135m shout)
                leader.Send(new VoiceDataMsg { Sequence = 2, Flags = (byte)VoiceFlags.None, Length = 4, Buffer = new byte[VoiceDataMsg.MaxPayloadBytes] }, DeliveryMethod.Unreliable);
                leader.Send(new VoiceDataMsg { Sequence = 3, Flags = (byte)VoiceFlags.Shout, Length = 4, Buffer = new byte[VoiceDataMsg.MaxPayloadBytes] }, DeliveryMethod.Unreliable);

                PumpUntil(() => member.ReceivedVoices.Count >= 1, 5000, host, c1, c2, c3);
                Assert(member.ReceivedVoices.Count == 1 && member.ReceivedVoices[0].Sequence == 3,
                    "Expected only Shout voice (seq 3) to cross 100m, got count=" + member.ReceivedVoices.Count);

                host.DrainAndSave();
            }
        }

        // Reload world cleanly and confirm shop sale & eternal ItemId survived
        using (var hostReloaded = new WorldServerHost(worldDir, new NullTransport(), new ServerConfig { WorldId = "live-world", Port = 0 }))
        {
            Assert(hostReloaded.Database.LastOperationId >= 1UL, "Expected persisted OperationId >= 1");
            Assert(hostReloaded.Database.Markets[1].Shelves.First(s => s.SlotKey == 0).Sold, "Expected sold shelf to persist after DrainAndSave");
            Assert(hostReloaded.Database.Items.ContainsKey(purchasedItemId), "Expected eternal ItemId to persist after DrainAndSave");
        }
    }

    private static void TestJoinBootstrapCodec()
    {
        Guid playerId = Guid.NewGuid();
        Guid vesselId = Guid.NewGuid();
        var input = new JoinBootstrapData
        {
            WorldId = "codec-world",
            SchemaVersion = WorldDatabase.CurrentSchemaVersion,
            BaselineTick = 123456L,
            GameDay = 19,
            TimeOfDay = 0.72f,
            DomainRevision = 88u,
            Player = new PlayerRecord
            {
                PlayerId = playerId,
                Name = "Navigator",
                Avatar = "cap.bundle",
                SupportKind = SupportAnchorKind.Vessel,
                SupportVesselId = vesselId,
                SupportBoatIndex = 1,
                SupportPos = new Vector3(1f, 2f, 3f),
                Currencies = new[] { 400, 12, 99, 5 },
                CurrentCurrency = 1,
                Reputation = new[] { 10, 20, 30, 40, 50, 60, 70, 80 },
                Food = 0.91f,
                Water = 0.82f,
                Sleep = 0.73f,
                Vitamins = 0.64f,
                Protein = 0.55f,
                Alcohol = 0.05f,
            },
            Vessels = new List<VesselRecord>
            {
                new VesselRecord
                {
                    VesselId = vesselId,
                    BoatIndex = 1,
                    Generation = 2,
                    PrefabIndex = 0,
                    RealPos = new Vector3(500f, 0f, -400f),
                    Rot = Quaternion.identity,
                    RudderInput = -0.25f,
                    WheelLocked = true,
                },
            },
            Items = new List<ItemRecord>
            {
                new ItemRecord
                {
                    ItemId = 9001u,
                    PrefabIndex = 42,
                    Placement = ItemPlacementKind.VesselDeck,
                    VesselId = vesselId,
                    LocalPos = new Vector3(0.4f, 1.1f, -0.8f),
                    LocalRot = Quaternion.identity,
                    Nailed = true,
                    ItemRevision = 7,
                    Health = 88f,
                    Amount = 2.5f,
                },
            },
        };

        byte[] raw = JoinBootstrapCodec.Encode(input);
        JoinBootstrapData decoded = JoinBootstrapCodec.Decode(raw);
        Assert(decoded.WorldId == "codec-world" && decoded.BaselineTick == 123456L && decoded.GameDay == 19, "header mismatch");
        Assert(decoded.Player.PlayerId == playerId && decoded.Player.Currencies[2] == 99 && Math.Abs(decoded.Player.Food - 0.91f) < 1e-4f, "player mismatch");
        Assert(decoded.Vessels.Count == 1 && decoded.Vessels[0].VesselId == vesselId && decoded.Vessels[0].WheelLocked, "vessel mismatch");
        Assert(decoded.Items.Count == 1 && decoded.Items[0].ItemId == 9001u && decoded.Items[0].Nailed, "item mismatch");

        byte[] corrupt = (byte[])raw.Clone();
        corrupt[0] ^= 0xFF;
        bool threw = false;
        try { JoinBootstrapCodec.Decode(corrupt); }
        catch (InvalidDataException) { threw = true; }
        Assert(threw, "Expected corrupt magic to throw InvalidDataException");
    }

    private static void TestEmbeddedWorldServer(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "embedded-world");
        var cfg = new ServerConfig { WorldId = "embedded-world", Port = 0 };
        ClientIdentity id1 = IdentityCrypto.GenerateIdentity();
        ClientIdentity id2 = IdentityCrypto.GenerateIdentity();

        using (var server = new EmbeddedWorldServer(worldDir, cfg))
        {
            PlayerRecord r1 = server.Host.Database.GetOrCreatePlayer(id1.PlayerId, "InProc1", "");
            r1.SupportKind = SupportAnchorKind.Shore;
            r1.SupportPos = new Vector3(0f, 0f, 0f);
            PlayerRecord r2 = server.Host.Database.GetOrCreatePlayer(id2.PlayerId, "InProc2", "");
            r2.SupportKind = SupportAnchorKind.Shore;
            r2.SupportPos = new Vector3(25f, 0f, 5f);

            uint s1 = server.ConnectLocalPeer("inproc:1");
            uint s2 = server.ConnectLocalPeer("inproc:2");

            void SendHello(uint sid, ClientIdentity cid, string name)
            {
                byte[] hash = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, cfg.WorldId, cid.PublicKey, Array.Empty<byte>());
                server.DeliverFromPeer(sid, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 1,
                    WorldId = cfg.WorldId,
                    PlayerName = name,
                    IdentityPubKey = cid.PublicKey,
                    AuthSignature = IdentityCrypto.Sign(cid.PrivateKey, hash),
                    CachedTemplateSha256 = server.Host.Checkpoints.TemplateSha256,
                });
            }

            SendHello(s1, id1, "InProc1");
            SendHello(s2, id2, "InProc2");

            void DrainPeer(uint sid, out uint assignedNetId, out ulong bootstrapBaseline, out uint subId, out uint leaderNetId, List<RelayStampedEnvelopeMsg> envelopes)
            {
                assignedNetId = 0;
                bootstrapBaseline = 0;
                subId = 0;
                leaderNetId = 0;
                while (server.TryDequeueToPeer(sid, out EmbeddedServerPacket pkt))
                {
                    INetMessage msg = pkt.ReadMessage();
                    if (msg is HelloExtAckMsg ack) assignedNetId = ack.AssignedNetId;
                    else if (msg is JoinBootstrapEndMsg jb) bootstrapBaseline = (ulong)jb.BaselineTick;
                    else if (msg is CatchUpBarrierMsg cb) subId = cb.SubscriptionId;
                    else if (msg is SpawnGrantMsg sg) leaderNetId = sg.LeaderNetId;
                    else if (msg is RelayStampedEnvelopeMsg env) envelopes?.Add(env);
                }
            }

            var env1 = new List<RelayStampedEnvelopeMsg>();
            var env2 = new List<RelayStampedEnvelopeMsg>();
            DrainPeer(s1, out uint net1, out ulong base1, out _, out _, env1);
            DrainPeer(s2, out uint net2, out ulong base2, out _, out _, env2);
            Assert(net1 > 0 && net2 > 0, "Expected assigned NetIds from EmbeddedWorldServer");

            server.DeliverFromPeer(s1, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new ClientBootstrapReadyMsg { SessionId = s1, AppliedBaselineTick = (long)base1, SceneLoadOk = true });
            server.DeliverFromPeer(s2, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new ClientBootstrapReadyMsg { SessionId = s2, AppliedBaselineTick = (long)base2, SceneLoadOk = true });

            DrainPeer(s1, out _, out _, out uint sub1, out uint leader1, env1);
            DrainPeer(s2, out _, out _, out uint sub2, out _, env2);

            server.DeliverFromPeer(s1, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new CatchUpAckMsg { SubscriptionId = sub1, LastSeq = 3 });
            server.DeliverFromPeer(s2, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new CatchUpAckMsg { SubscriptionId = sub2, LastSeq = 3 });
            server.Tick(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

            uint memberSid = leader1 == net1 ? s2 : s1;
            uint memberNet = leader1 == net1 ? net2 : net1;
            uint leaderSid = leader1 == net1 ? s1 : s2;
            List<RelayStampedEnvelopeMsg> leaderEnvs = leaderSid == s1 ? env1 : env2;
            leaderEnvs.Clear();

            server.DeliverFromPeer(memberSid, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new SteerRequestMsg { BoatIndex = 1, Generation = 1, Input = 0.45f });
            DrainPeer(leaderSid, out _, out _, out _, out _, leaderEnvs);
            Assert(leaderEnvs.Count == 1 && leaderEnvs[0].TrueSenderNetId == memberNet && leaderEnvs[0].InnerMsgType == MsgType.SteerRequest,
                "Expected EmbeddedWorldServer to stamp RelayStampedEnvelope from member to leader");

            server.DrainAndSave();
            Assert(server.Host.IsDraining && File.Exists(Path.Combine(worldDir, "current.manifest")), "Expected EmbeddedWorldServer DrainAndSave checkpoint");
        }
    }

    private static void TestLiveTemplateTransferAndBypass(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "tpl-udp");
        var cfg = new ServerConfig { WorldId = "tpl-world", Port = 0, TemplateChunkBytes = 2048, TemplateChunksPerTickPerClient = 4 };
        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 8), "UDP bind failed");
            int port = transport.BoundPort;

            using (var host = new WorldServerHost(worldDir, transport, cfg))
            {
                // Populate template with multi-chunk payload (> 5 KB) so multiple TemplateChunkMsg arrive
                byte[] customTemplate = new byte[5120];
                new System.Random(42).NextBytes(customTemplate);
                File.WriteAllBytes(Path.Combine(worldDir, "template.save"), customTemplate);
                host.Checkpoints.EnsureTemplate();
                string expectedSha = host.Checkpoints.TemplateSha256;

                using (var missClient = new TestUdpClient())
                using (var bypassClient = new TestUdpClient())
                {
                    missClient.Connect(port, cfg.WorldId, "Miss");
                    bypassClient.Connect(port, cfg.WorldId, "Bypass");

                    PumpUntil(() => missClient.Peer != null && missClient.Peer.ConnectionState == ConnectionState.Connected &&
                                    bypassClient.Peer != null && bypassClient.Peer.ConnectionState == ConnectionState.Connected,
                              5000, host, missClient, bypassClient, bypassClient);

                    // Cache miss path: empty CachedTemplateSha256 -> TemplateRequest -> multi-chunk TemplateChunk -> TemplateEnd -> JoinBootstrap
                    missClient.SendHello(cfg.WorldId, "Miss", "");
                    PumpUntil(() => missClient.AssignedNetId > 0, 5000, host, missClient, bypassClient, bypassClient);
                    missClient.Send(new TemplateRequestMsg { TemplateSha256 = expectedSha, ResumeChunkIndex = 0 });
                    PumpUntil(() => missClient.TemplateEnds == 1 && missClient.BootstrapEnds == 1, 5000, host, missClient, bypassClient, bypassClient);
                    Assert(missClient.LastTemplateOk && missClient.TemplateChunks >= 3 && missClient.LastTemplateSha == expectedSha,
                        "Expected multi-chunk template stream on cache miss");

                    // Cache-hit bypass path: empty hello sha, then ResumeChunkIndex = -1 triggers JoinBootstrap with 0 template chunks
                    bypassClient.SendHello(cfg.WorldId, "Bypass", "");
                    PumpUntil(() => bypassClient.AssignedNetId > 0, 5000, host, missClient, bypassClient, bypassClient);
                    bypassClient.Send(new TemplateRequestMsg { TemplateSha256 = expectedSha, ResumeChunkIndex = -1 });
                    PumpUntil(() => bypassClient.BootstrapEnds == 1, 5000, host, missClient, bypassClient, bypassClient);
                    Assert(bypassClient.TemplateChunks == 0 && bypassClient.TemplateEnds == 0,
                        "Expected zero template chunks on ResumeChunkIndex=-1 cache-hit bypass");
                }
            }
        }
    }

    private static void PumpTicks(WorldServerHost host, TestUdpClient c1, TestUdpClient c2, TestUdpClient c3, int ticks)
    {
        for (int i = 0; i < ticks; i++)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            host.Tick(now);
            c1.Net.PollEvents();
            c2.Net.PollEvents();
            c3.Net.PollEvents();
            Thread.Sleep(15);
        }
    }

    private static void PumpUntil(Func<bool> condition, int timeoutMs, WorldServerHost host, TestUdpClient c1, TestUdpClient c2, TestUdpClient c3)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException("Timed out waiting for live UDP condition.");
            PumpTicks(host, c1, c2, c3, 1);
        }
    }

    private sealed class NullTransport : IWorldServerTransport
    {
        public void SendToPeer(uint peerSessionId, byte channel, DeliveryMethod method, INetMessage msg) { }
        public void SendRawEnvelope(uint peerSessionId, byte channel, DeliveryMethod method, uint bubbleId, uint bubbleEpoch, uint senderNetId, MsgType innerType, ArraySegment<byte> innerPayload) { }
        public void SendRawDirect(uint peerSessionId, byte channel, DeliveryMethod method, MsgType msgType, ArraySegment<byte> payload) { }
        public void DisconnectPeer(uint peerSessionId, RejectReason reason, string detail) { }
    }
}
