using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunNativeShipyardTests(string root)
    {
        Test("1.0.4 native shipyard prices, capability and bound wire", TestNativeShipyardWire);
        Test("1.0.4 shipyard ingress: two crew quotes, stale/debit/idempotency and observer projection",
            () => TestNativeShipyardIngress(root));
        Test("1.0.4 shipyard pending quote survives a shared-wallet recovery and server drain without charging",
            () => TestNativeShipyardIngress(root, shared: true));
        Test("Shipyard WAL-only replay and uncertain append keep wallet, paint and repair atomic",
            () => TestNativeShipyardWal(root));
        Test("A structural refit invalidates old rope lengths live and on WAL replay",
            () => TestNativeShipyardRopeReset(root));
    }

    private static void TestNativeShipyardWire()
    {
        var ack = new HelloExtAckMsg
        {
            Mode = 1, WorldEpoch = 5, NativeRescueV2 = true, PreparedMissionHistory = true, AtomicNativeShipyardV1 = true
        };
        var w = new NetDataWriter();
        ack.Serialize(w);
        var decoded = Protocol.ReadBody(ack.Type, new NetDataReader(w.CopyData())) as HelloExtAckMsg;
        Assert(decoded?.AtomicNativeShipyardV1 == true && decoded.NativeRescueV2 && decoded.PreparedMissionHistory &&
            decoded.WorldEpoch == 5, "shipyard capability preserves sorted neighboring CAP1 IDs");
        Assert(ShipyardOrderWire.ProjectionMode(GenerationOrder.Future, false) == ShipyardProjectionMode.AppearanceAndRepair &&
            ShipyardOrderWire.ProjectionMode(GenerationOrder.Current, false) == ShipyardProjectionMode.AppearanceOnly &&
            ShipyardOrderWire.ProjectionMode(GenerationOrder.Future, true) == ShipyardProjectionMode.Wait &&
            ShipyardOrderWire.ProjectionMode(GenerationOrder.Past, true) == ShipyardProjectionMode.Ignore,
            "a same-generation manifest or a handover cannot be overwritten by delayed repair effects");
        Assert(!new ServerConfig().AtomicNativeShipyard &&
            ServerConfig.FromJson("{\"AtomicNativeShipyard\":true}").AtomicNativeShipyard, "strict checkout remains explicit opt-in");

        var order = new ShipyardOrderWire.Order { Epoch = 5, Id = Guid.NewGuid(), Step = ShipyardOrderStep.Quote,
            Boat = 20, Generation = 1, Repair = true, Colors = new[] { -1, 0, -1, -1, -1 } };
        var vessel = new VesselRecord { PrefabIndex = 20, HullDamage = 0.1f };
        Assert(NativeShipyard104.TryPrice(vessel, order, 1, out int cost) && cost == 1947,
            "Sanbuq at rate 1: even rounding fee 262, paint 375, repair 1310");
        vessel.PrefabIndex = 252;
        Assert(!NativeShipyard104.TryPrice(vessel, order, 1, out _), "unsurveyed/fake layout has no payable price");
        vessel.PrefabIndex = 20;
        order.Colors[2] = 0;
        Assert(!NativeShipyard104.TryPrice(vessel, order, 1, out _), "native empty paint slot is not sold");
        order.Colors[2] = -1;
        Assert(!NativeShipyard104.TryPrice(vessel, order, double.NaN, out _), "unusable currency state does not create a quote");

        var packed = ShipyardOrderWire.Pack(order);
        byte[] valid = packed.Payload;
        Assert(ShipyardOrderWire.TryOrder(packed, out var clone) && clone.Id == order.Id &&
            clone.Generation == order.Generation && ShipyardOrderWire.SameColors(order.Colors, clone.Colors), "exact native order wire");
        for (int len = 0; len < valid.Length; ++len)
        {
            packed.Payload = valid.Take(len).ToArray();
            Assert(!ShipyardOrderWire.TryOrder(packed, out _), "truncated order cannot pay");
        }
        packed.Payload = valid.Concat(new byte[] { 0 }).ToArray();
        Assert(!ShipyardOrderWire.TryOrder(packed, out _), "no trailing price or replacement layouts");
    }

    private static void TestNativeShipyardIngress(string root, bool shared = false)
    {
        string world = Path.Combine(root, shared ? "native-shipyard-shared" : "native-shipyard-ingress");
        var cfg = new ServerConfig { WorldId = "native-shipyard-ingress", UseRealStarterWorld = false, CrewMode = ServerConfig.CrewModeSoloTeams,
            AtomicNativeShipyard = true };
        var wire = new CapturingTransport();
        using var host = new WorldServerHost(world, wire, cfg);
        host.Tick(50);
        Assert(WorldPortCatalog.TryGetPort(0, out var port), "native port known");
        var atPier = new Vector3(port.X, 0, port.Z);
        var vessel = host.Database.AddStarterVessel(20, atPier);
        vessel.PrefabIndex = 20;
        var idA = IdentityCrypto.GenerateIdentity();
        var idB = IdentityCrypto.GenerateIdentity();
        var a = host.Database.GetOrCreatePlayer(idA.PlayerId, "A", "");
        var b = host.Database.GetOrCreatePlayer(idB.PlayerId, "B", "");
        var crew = host.Database.Crews[a.CrewId];
        b.CrewId = a.CrewId;
        if (!crew.MemberPlayerIds.Contains(b.PlayerId)) crew.MemberPlayerIds.Add(b.PlayerId);
        a.Currencies[0] = 600;
        b.Currencies[0] = 4000;
        crew.UseSharedTreasury = shared;
        if (shared) crew.Treasury[0] = 700;
        int[] activeWallet = shared ? crew.Treasury : a.Currencies;
        int quotedBalance = activeWallet[0];
        vessel.OwnerCrewId = a.CrewId;
        vessel.OriginalOwnerPlayerId = a.PlayerId;
        vessel.PrivateControls = false;
        if (!crew.OwnedVesselIds.Contains(vessel.VesselId)) crew.OwnedVesselIds.Add(vessel.VesselId);
        ScopedHello(host, cfg, wire, 69, IdentityCrypto.GenerateIdentity(), HelloExtClientFeatures.None, requiresScope: false, "1.0.4");
        Assert(!host.Sessions.TryGetBySessionId(69, out _), "opt-in world refuses a native debit-capable legacy client before bootstrap");

        WorldClientSession Join(uint sid, ClientIdentity identity, PlayerRecord record)
        {
            record.HasCompletedInitialSpawn = true;
            record.SupportKind = SupportAnchorKind.Shore;
            record.SupportPos = atPier;
            ScopedHello(host, cfg, wire, sid, identity, HelloExtClientFeatures.AtomicNativeShipyardV1, requiresScope: false, "1.0.4");
            Assert(host.Sessions.TryGetBySessionId(sid, out var s) &&
                wire.Sent.Any(p => p.SessionId == sid && p.Msg is HelloExtAckMsg h && h.Mode == 1 && h.AtomicNativeShipyardV1),
                "real signed Hello negotiates the 1.0.4 path");
            // Unity has no role in the test. Mark the completed bootstrap and submit all order
            // messages through the actual wire dispatcher, never through an economy shortcut.
            s.Stage = PeerJoinStage.Playing;
            s.Routing.RealPos = atPier;
            return s;
        }

        var first = Join(70, idA, a);
        var second = Join(71, idB, b);
        host.StepClustering(host.CurrentLogicMsExternal(), forceRun: true);
        Assert(first.Routing.BubbleId != 0 && first.Routing.BubbleId == second.Routing.BubbleId &&
            vessel.AssignedBubbleId == first.Routing.BubbleId, "both clients share scope with the same hull");
        uint gen = vessel.Generation;
        ShipyardOrderWire.Order OrderFor(int color) => new ShipyardOrderWire.Order
        {
            Epoch = host.Database.WorldEpoch, Id = Guid.NewGuid(), Step = ShipyardOrderStep.Quote, Boat = vessel.BoatIndex,
            Generation = gen, Colors = new[] { -1, color, -1, -1, -1 },
        };
        ShipyardOrderWire.Reply Last(uint sid, Guid id) => wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg)
            .OfType<WorldAdminEnvelopeMsg>().Select(m => ShipyardOrderWire.TryReply(m, out var reply) ? reply : null)
            .Last(x => x != null && x.Id == id);
        void Send(uint sid, ShipyardOrderWire.Order order) => ScopedSend(host, sid, ShipyardOrderWire.Pack(order), PeerExt.MarketChannel);
        var qa = OrderFor(0);
        var qb = OrderFor(1);
        Send(70, qa); Send(71, qb);
        var allowed = Last(70, qa.Id); var competing = Last(71, qb.Id);
        Assert(allowed.Result == ShipyardOrderResult.Quote && competing.Result == ShipyardOrderResult.Quote &&
            allowed.Cost == 637 && competing.Cost == 637, "both immutable prices use the actual native hull, not the client");
        Assert(activeWallet[0] == quotedBalance && b.Currencies[0] == 4000, "previews never charge");
        qa.Step = qb.Step = ShipyardOrderStep.Confirm;
        qa.Ticket = allowed.Ticket; qb.Ticket = competing.Ticket;
        int snapshots = wire.Sent.Count(p => p.SessionId == 70 && p.Msg is WalletStateMsg);
        first.NativeRescue = new NativeRescuePeer { HoldingWallet = true };
        Send(70, qa);
        Assert(Last(70, qa.Id).Result == ShipyardOrderResult.Refused && activeWallet[0] == quotedBalance && vessel.Generation == gen &&
            wire.Sent.Count(p => p.SessionId == 70 && p.Msg is WalletStateMsg) == snapshots,
            "a reserved quote neither debits nor emits a wallet snapshot during recovery");
        first.NativeRescue = null;
        Assert(PeerExt.ChannelFor(MsgType.WalletDelta) == PeerExt.MarketChannel, "wallet flushing and shipyard confirmation share the same ordered lane");
        if (shared)
        {
            ulong op = host.Database.LastOperationId;
            int sent = wire.Sent.Count(p => p.Msg is WalletStateMsg);
            void AssertQuoteHeld(string cause)
            {
                Send(70, qa);
                Assert(Last(70, qa.Id).Result == ShipyardOrderResult.Refused &&
                    activeWallet[0] == quotedBalance && vessel.Generation == gen &&
                    host.Database.LastOperationId == op && wire.Sent.Count(p => p.Msg is WalletStateMsg) == sent,
                    cause + " must not debit, mutate the hull, append a WAL operation or emit a wallet snapshot");
            }

            // This quote is fully funded, so insufficient balance cannot mask a missing guard.
            second.NativeRescue = new NativeRescuePeer { HoldingWallet = true };
            AssertQuoteHeld("Another crew member's wallet hold");
            second.NativeRescue = new NativeRescuePeer { WaitingForShore = true };
            AssertQuoteHeld("Another crew member's shore recovery");
            second.NativeRescue = null;

            Assert(host.ExecuteAdminCommand("drain on").Contains("Draining") && host.IsDraining,
                "operator drain keeps existing sessions but pauses new checkout");
            AssertQuoteHeld("Server drain");
            Assert(host.ExecuteAdminCommand("drain off").Contains("cancelled") && !host.IsDraining,
                "operator can resume checkout on the same connection");
        }
        else
            ScopedSend(host, 70, new WalletDeltaMsg { Seq = 1, Delta = new[] { 100, 0, 0, 0 } });
        Send(70, qa); Send(71, qb);
        var applied = Last(70, qa.Id);
        Assert(applied.Result == ShipyardOrderResult.Committed && vessel.Generation == gen + 1 &&
            activeWallet[0] == 63 && b.Currencies[0] == 4000 && vessel.HullColors[1] == 0,
            (shared ? "same funded shared quote settles once after the guards clear" : "only the accepted generation incurs one debit; the preceding market-lane wallet delta was visible"));
        Assert(Last(71, qb.Id).Result == ShipyardOrderResult.Refused &&
            wire.Sent.Any(p => p.SessionId == 71 && p.Msg is WorldAdminEnvelopeMsg m &&
                ShipyardOrderWire.TryReply(m, out var pr) && pr.Result == ShipyardOrderResult.Projection && pr.Op == applied.Op),
            "stale order loses without a debit and observer receives the winning projection");

        snapshots = wire.Sent.Count(p => p.SessionId == 70 && p.Msg is WalletStateMsg);
        first.NativeRescue = new NativeRescuePeer { WaitingForShore = true };
        Send(70, qa);
        Assert(Last(70, qa.Id).Result == ShipyardOrderResult.Refused && activeWallet[0] == 63 &&
            wire.Sent.Count(p => p.SessionId == 70 && p.Msg is WalletStateMsg) == snapshots,
            "a persisted receipt retry does not overwrite the recovery-owned wallet or reapply the payment");
        first.NativeRescue = null;
        Send(70, qa);
        Assert(Last(70, qa.Id).Op == applied.Op && activeWallet[0] == 63 &&
            vessel.Generation == gen + 1, "duplicate confirmation reads its receipt without applying twice");
        var leader = first.Routing.IsBubbleLeader ? first : second;
        ScopedSend(host, leader.SessionId, new RefitStateMsg
        {
            BoatIndex = vessel.BoatIndex, Generation = gen + 2, Outcome = RefitOutcome.Applied, CustomColors = qb.Colors,
        });
        Assert(vessel.Generation == gen + 1 && vessel.HullColors[1] == 0,
            "legacy leader refit cannot bypass authoritatively paid checkout in strict mode");
    }

    private static void TestNativeShipyardWal(string root)
    {
        string world = Path.Combine(root, "native-shipyard-wal");
        var cfg = new ServerConfig { WorldId = "native-shipyard-wal", UseRealStarterWorld = false };
        var who = Guid.NewGuid();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        EconomyEngine.NativeShipyardTerms terms;
        ushort boat;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var actor = host.Database.GetOrCreatePlayer(who, "Paid", "");
            var vessel = host.Database.AddStarterVessel(20, Vector3.zero);
            vessel.OwnerCrewId = actor.CrewId;
            boat = vessel.BoatIndex;
            var wallet = host.Economy.ResolveActiveWallet(actor, out var shared);
            wallet[0] = 2000;
            vessel.HullDamage = 0.1f; vessel.WaterLevel = 2f;
            vessel.RopeLengths = new[] { 0.25f, 0.75f };
            terms = new EconomyEngine.NativeShipyardTerms
            {
                Request = Guid.NewGuid(), Player = who, Crew = actor.CrewId, Treasury = shared?.CrewId ?? Guid.Empty,
                Vessel = vessel.VesselId, Boat = boat, Generation = vessel.Generation, Port = 0, Currency = 0, Cost = 1947,
                Repair = true, DamageAtQuote = 0.1f, Colors = new[] { -1, 0, -1, -1, -1 },
            };
            host.WriteEmbeddedCheckpoint();
            host.Wal.AfterFrameFlushForTest = () => throw new IOException("injected crash after durable frame");
            ExpectWalFence(() => host.Economy.CommitNativeShipyard(terms, now));
            Assert(wallet[0] == 2000 && vessel.HullColors.Length == 0 && vessel.HullDamage == 0.1f &&
                !host.Receipts.TryGet(who, terms.Request, now, out _), "an uncertain append does not expose a half result");
        }

        WalJournal.ScanReadOnly(world, 0, out var allRecords);
        var nativeFrame = allRecords.Single(x => x.ClientRequestGuid == terms.Request);
        Assert(nativeFrame.OpKind == (ushort)WalOpKind.ShipyardRefit && nativeFrame.Facts[0] == 21,
            "native shipyard uses facts tag 21, distinct from onsen and consumables in the shared dispatcher");
        VerifyLegacyShipyardReaderRefuses(world, cfg);

        using var replayed = new WorldServerHost(world, new NullTransport(), cfg);
        Assert(replayed.Database.TryGetVesselByBoatIndex(boat, out var applied) &&
            applied.Generation == terms.Generation + 1 && applied.HullColors[1] == 0 &&
            applied.HullDamage == 0f && applied.WaterLevel == 0f && applied.RopeLengths.SequenceEqual(new[] { 0.25f, 0.75f }),
            "exact paint and hull repair replay together without changing rope indices");
        var leftover = terms.Treasury == Guid.Empty ? replayed.Database.Players[who].Currencies[0] :
            replayed.Database.Crews[terms.Treasury].Treasury[0];
        Assert(leftover == 53 && replayed.Receipts.TryGet(who, terms.Request, now, out var r) &&
            r.OpKind == (ushort)WalOpKind.ShipyardRefit && r.OperationId != 0,
            "reload contains the exact single debit and its durable receipt");
    }

    // Optional compatibility probe: a known legacy standalone executable reads the actual
    // untouched WAL-only fixture. Normal CI needs only the new reader and the tag assertion.
    private static void VerifyLegacyShipyardReaderRefuses(string world, ServerConfig cfg)
    {
        string executable = Environment.GetEnvironmentVariable("SAILWIND_LEGACY_SHIPYARD_EXE");
        if (string.IsNullOrEmpty(executable)) return;
        Assert(Path.IsPathFullyQualified(executable) && File.Exists(executable), "legacy executable path must be explicit");
        string config = Path.Combine(world, "legacy-test.config.json");
        File.WriteAllText(config, cfg.ToJson());
        string manifest = Path.Combine(world, "current.manifest");
        byte[] before = File.ReadAllBytes(manifest);
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = world, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (string argument in new[] { "--world", world, "--config", config, "--bind", "127.0.0.1", "--port", "0", "--smoke-boot", "--no-pause" })
            start.ArgumentList.Add(argument);
        using var legacy = Process.Start(start);
        var stdout = legacy.StandardOutput.ReadToEndAsync();
        var stderr = legacy.StandardError.ReadToEndAsync();
        if (!legacy.WaitForExit(20000))
        {
            legacy.Kill(entireProcessTree: true);
            throw new Exception("Legacy shipyard reader did not exit promptly.");
        }
        string report = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
        Assert(legacy.ExitCode == 4 && report.Contains("unsupported facts format", StringComparison.OrdinalIgnoreCase),
            "old server must fail specifically on the new facts tag, not open a world missing the transaction: " + report);
        Assert(File.ReadAllBytes(manifest).SequenceEqual(before), "rejected old binary never checkpoints over the fixture");
        Console.WriteLine("Legacy server refused shipyard tag 21 before checkpointing (exit 4).");
    }

    private static void TestNativeShipyardRopeReset(string root)
    {
        string world = Path.Combine(root, "refit-rope-generation");
        var cfg = new ServerConfig { WorldId = "refit-rope-generation", UseRealStarterWorld = false };
        var actorId = Guid.NewGuid();
        ushort boat;
        uint generation;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var actor = host.Database.GetOrCreatePlayer(actorId, "Sailor", "");
            var vessel = host.Database.AddStarterVessel(20, Vector3.zero);
            boat = vessel.BoatIndex;
            vessel.OwnerCrewId = actor.CrewId;
            vessel.RopeLengths = new[] { 0.2f, 0.6f };
            vessel.AnchorSet = true;
            vessel.AnchorLength = 12f;
            vessel.HullDamage = 0.2f;
            Assert(host.WriteEmbeddedCheckpoint() != null, "save the old rig before writing the refit WAL row");
            Assert(host.Economy.ApplyVesselRefit(actorId, new RefitStateMsg
            {
                BoatIndex = vessel.BoatIndex, Outcome = RefitOutcome.Applied,
                Sails = new[] { new NetSailConfiguration { Prefab = 3, Mast = 0, ScaleY = 1f, ScaleZ = 1f, Health = 1f } },
            }, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), "legacy structural transition still readable and applied");
            Assert(vessel.RopeLengths.Length == 0 && vessel.AnchorSet && vessel.AnchorLength == 12f &&
                vessel.HullDamage == 0.2f, "a cold manifest cannot inherit index-matched lengths from the old layout");
            generation = vessel.Generation;
            host.SimulateCrashDispose();
        }
        using var replayed = new WorldServerHost(world, new NullTransport(), cfg);
        Assert(replayed.ReplayedWalRecords > 0 && replayed.Database.TryGetVesselByBoatIndex(boat, out var applied) &&
            applied.Generation == generation && applied.RopeLengths.Length == 0 &&
            applied.Sails.Length == 1 && applied.AnchorSet && applied.HullDamage == 0.2f,
            "legacy structural WAL replay clears only the incompatible control projection");
    }
}
