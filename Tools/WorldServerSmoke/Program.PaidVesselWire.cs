using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;
using W = SailwindCoop.Net.PaidVesselProofWire;

internal static partial class Program
{
    private static void TestPaidBodyProofFlow()
    {
        var join = new ScopedJoinKey(Guid.NewGuid(), 2, 3, 5, 930, 21, 6);
        var lease = new ScopedLease(join, Guid.NewGuid(), 10, 4, 7, 9, 18, 917);
        var cut = new W.Cut(lease, Guid.NewGuid(), 23, 24);
        var canonical = new W.Body(new[] { -1, 4, -1, 2, -1 }, .21f, .43f);
        var offer = new W.Offer(cut, 1, canonical);
        var serialized = W.PackOffer(offer);
        Assert(W.TryOffer(serialized, out var decoded) && decoded.Same(offer), "exact versioned offer");
        serialized.Payload = serialized.Payload.Concat(new byte[] { 0 }).ToArray();
        Assert(!W.TryOffer(serialized, out _), "refuse trailing bytes on the bounded offer");

        var flow = new PaidVesselClientProof(offer);
        var hull = new object(); var body = new object();
        var later = new ScopedLease(join, lease.Vessel, lease.Boat, 5, 7, 9, 19, 918);
        var different = new W.Body(canonical.CopyColors(), .21f, .4f);
        var sample = new VesselCheckpointDto
        {
            VesselId = lease.Vessel, BoatIndex = lease.Boat, Generation = lease.Generation,
            Damage = new BoatDamageDto { HullDamage = .21f, WaterLevel = .43f },
        };
        Assert(!flow.TryCheckpoint(lease, hull, body, 20, 50, canonical, sample, out _) &&
            !flow.TryBodyApplied(later, hull, body, 20, 50, canonical, out _) &&
            !flow.TryBodyApplied(lease, hull, body, 20, 50, different, out _),
            "no proof from receipt/observation alone, a different generation, or different water");
        Assert(flow.TryBodyApplied(lease, hull, body, 20, 50, canonical, out var installed) &&
            W.TryBodyApplied(installed, out var installedCut, out long installTick, out var actual) &&
            installedCut.Same(cut) && installTick == 50 && actual.Same(canonical) &&
            !flow.TryBodyApplied(lease, hull, new object(), 21, 51, canonical, out _),
            "readback names this exact physical instance and only publishes once");
        Assert(!flow.TryCheckpoint(lease, hull, body, 20, 51, canonical, sample, out _) &&
            !flow.TryCheckpoint(lease, hull, body, 21, 50, canonical, sample, out _) &&
            !flow.TryCheckpoint(lease, hull, new object(), 21, 51, canonical, sample, out _) &&
            !flow.TryCheckpoint(lease, hull, body, 21, 51, different, sample, out _),
            "same frame, repeated tick, body replacement and changed readback cannot produce a checkpoint");
        Assert(flow.TryCheckpoint(lease, hull, body, 21, 51, canonical, sample, out var checkpoint) &&
            W.TryCheckpoint(checkpoint, out var checkpointCut, out long checkpointTick, out var state) &&
            checkpointCut.Same(cut) && checkpointTick == 51 && state.Damage.HullDamage == .21f &&
            !flow.TryCheckpoint(lease, hull, body, 22, 51, canonical, sample, out _),
            "only a separately advancing same-body sample names the staged cut");
    }

    private const DurableWorldFeatures LivePaidFixtureFeatures = DedicatedWorldProfile.RequiredFeatures |
        DurableWorldFeatures.AtomicIntentV1 | DurableWorldFeatures.PaidVesselServiceV1;

    private static void TestPaidFixtureIsolation(string root)
    {
        string run = Guid.NewGuid().ToString("N");
        string profile = Path.Combine(root, "profile");
        string temp = Path.Combine(root, "temp");
        string home = Path.Combine(temp, "SailwindCoop.UnityQA", run, "clientA");
        string data = Path.Combine(home, "Sailwind_Data");
        string config = Path.Combine(home, "BepInEx", "config");
        string savesBase = Path.Combine(profile, "AppData", "LocalLow", IsolatedUnityQa.NativeCompany);
        string title = "SailwindCoopUnityQA_" + run + "_A";
        string saves = Path.Combine(savesBase, title);
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(config);

        bool TryLayout(string candidateRun, string candidateGame, string candidateConfig, string candidateSaves,
            string candidateTitle, out string locks) => IsolatedUnityQa.TryResolveLayout(temp, profile,
                candidateRun, candidateGame, data, candidateConfig, candidateSaves, IsolatedUnityQa.NativeCompany,
                candidateTitle, out locks);
        Assert(TryLayout(run, home, config, saves, title, out var granted) &&
            granted == Path.Combine(home, "qa-instances"), "isolated Unity process selects only its private locks");
        Assert(!Directory.Exists(granted) && !Directory.Exists(saves), "QA setup validation itself does not mutate any path");
        Assert(!TryLayout(run, Path.Combine(profile, "Game"), config, saves, title, out _) &&
            !TryLayout(run, home, Path.Combine(profile, "Config"), saves, title, out _) &&
            !TryLayout(run, home, config, Path.Combine(savesBase, "Sailwind"), title, out _) &&
            !TryLayout(run, home, config, saves, "Sailwind", out _) &&
            !TryLayout(run + "-alias", home, config, saves, title, out _) &&
            !TryLayout(run, home, config, saves, title.Substring(0, title.Length - 1) + "B", out _),
            "installed exe/config/saves, user title, runs and copies cannot borrow the QA isolation");
        Directory.CreateDirectory(savesBase);
        File.WriteAllText(saves, "not a directory");
        Assert(!TryLayout(run, home, config, saves, title, out _), "file cannot replace isolated save directory");
        Assert(IsolatedUnityQa.IsNumericFixtureEndpoint("127.0.0.1") &&
            !IsolatedUnityQa.IsNumericFixtureEndpoint("localhost") &&
            !IsolatedUnityQa.IsNumericFixtureEndpoint("0.0.0.0") &&
            !IsolatedUnityQa.IsNumericFixtureEndpoint("127.0.0.2"), "only the numeric private listener address is legal");

        var cfg = PaidWireFixtureConfig();
        string forbiddenWorld = Path.Combine(root, "fixture-without-private-socket");
        using var unbound = new LiteNetLibWorldTransport();
        void RefuseServer(IWorldServerTransport transport)
        {
            bool refused = false;
            try
            {
                using var shouldRefuse = new WorldServerHost(forbiddenWorld, transport, cfg, prelockedCheckpoints: null,
                    qualifyStagedPaidVesselLayoutForTests: true, qualifyPaidVesselWireForTests: true);
            }
            catch (InvalidDataException e) { refused = e.Message.Contains("bound loopback test transport"); }
            Assert(refused && !Directory.Exists(forbiddenWorld), "wrong transport/config is refused before world access");
        }
        RefuseServer(unbound);
        RefuseServer(new CapturingTransport());
        var qualifiedCapture = new CapturingTransport { AllowsPaidVesselFixture = true };
        cfg.BindAddress = "0.0.0.0";
        RefuseServer(qualifiedCapture);
        Assert(unbound.StartPaidFixtureLoopback(0) && unbound.IsBoundToPaidFixtureLoopback &&
            unbound.BoundPort > 0 && !unbound.Start("0.0.0.0", 0, 9), "actual selected QA UDP socket cannot switch to a general bind");
    }

    private static void TestPaidNonzeroWaterProjection()
    {
        var key = new ScopedJoinKey(Guid.NewGuid(), 2, 3, 5, 930, 21, 6);
        var lease = new ScopedLease(key, Guid.NewGuid(), 10, 4, 7, 9, 18, 917);
        var cut = new W.Cut(lease, Guid.NewGuid(), 17, 18);
        var installed = new W.Body(new[] { -1, 4, -1, 2, -1 }, .18f, .12f);
        var proof = new PaidVesselClientProof(new W.Offer(cut, 1, installed));
        var hull = new object(); var body = new object();
        Assert(proof.TryBodyApplied(lease, hull, body, 50, 100, installed, out _), "native readback with nonzero water");

        RemoteBoatWaterInterpolation.Seed(0f, 20f, out float target, out float client, out float previous, out float hold);
        float drainedByBadCache = RemoteBoatWaterInterpolation.Advance(installed.Water, 20.25f, .25f,
            ref target, ref client, ref previous, ref hold);
        Assert(drainedByBadCache == 0f, "a dry cache on the provisional follower would overwrite the native water");
        RemoteBoatWaterInterpolation.Seed(installed.Water, 21f, out target, out client, out previous, out hold);
        float actual = installed.Water;
        for (int i = 1; i <= 20; ++i)
            actual = RemoteBoatWaterInterpolation.Advance(actual, 21f + .02f * i, .02f,
                ref target, ref client, ref previous, ref hold);
        Assert(actual == .12f && previous == .12f, "real remote interpolation advances without clearing canonical nonzero water");
        var sample = new VesselCheckpointDto
        {
            VesselId = lease.Vessel, BoatIndex = lease.Boat, Generation = lease.Generation, Rot = Quaternion.identity,
            Damage = new BoatDamageDto { HullDamage = installed.Damage, WaterLevel = actual },
        };
        Assert(proof.TryCheckpoint(lease, hull, body, 51, 101, new W.Body(installed.CopyColors(), .18f, actual),
            sample, out var packet) && W.TryCheckpoint(packet, out _, out _, out var decoded) &&
            decoded.Damage.WaterLevel == .12f, "later authoritative proof publishes the same nonzero water");
    }

    private static ServerConfig PaidWireFixtureConfig()
    {
        var config = new ServerConfig
        {
            WorldId = Guid.NewGuid().ToString("N"), BindAddress = "127.0.0.1",
            WorldName = "Paid vessel proof fixture", ShareMods = false, PinFirstClientMods = false,
            UseRealStarterWorld = true, MaxClients = 2,
        };
        DedicatedGameplayPolicy.Apply(config);
        config.AllowSteamFriendJoin = false;
        return config;
    }

    private static Guid PreparePaidWireFixture(string path, ServerConfig config, bool realStarter)
    {
        if (Directory.Exists(path) || File.Exists(path)) throw new InvalidOperationException("The private fixture needs a new world.");
        var db = realStarter ? WorldDatabase.CreateStarterWorld(config.WorldId, 0) : WorldDatabase.CreateDefault(config.WorldId);
        db.InitializeDurableCommandWorld(LivePaidFixtureFeatures);
        using (var seed = new CheckpointWriter(path))
        {
            seed.AcquireWorldLock();
            seed.CreateFreshDurableCommandLayout(LivePaidFixtureFeatures);
            seed.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        }
        using var host = new WorldServerHost(path, new CapturingTransport { AllowsPaidVesselFixture = true }, config,
            prelockedCheckpoints: null, qualifyStagedPaidVesselLayoutForTests: true, qualifyPaidVesselWireForTests: true);
        Assert(WorldPortCatalog.TryGetPort(0, out var port), "fixture knows Gold Rock");
        var ship = realStarter ? host.Database.Vessels.Values.Single(v => v.PrefabIndex == 10) :
            host.Database.AddStarterVessel(20, new Vector3(port.X, 0, port.Z));
        var order = PaidVesselOrder(host, ship);
        var paid = host.Economy.CommitNativeShipyard(order, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Assert(paid.Status == (byte)OperationReceiptStatus.Applied && ship.LastPaidServiceOp == paid.OperationId,
            "fixture seeds one real durable payment, not a fabricated BodyApplied");
        if (!realStarter)
        {
            ship.LinearVel = new Vector3(.3f, 0, .8f);
            ship.AngularVel = new Vector3(0, .02f, .01f);
            ship.AnchorSet = true;
            ship.AnchorLength = 12f;
            ship.RopeLengths = new[] { .12f, .34f };
            ship.Moorings.Add(new MooringLinkDto { MooringIndex = 0, TargetDockId = 2, IsActive = true, SpringLength = 2.5f });
        }
        // Both packet smoke and real isolated Unity acceptance exercise a
        // subsequent canonical state, not the paid receipt's old zeroes.
        ship.HullDamage = .18f;
        ship.WaterLevel = .12f;
        Assert(host.WriteEmbeddedCheckpoint() != null, "exact paid fixture checkpoint");
        host.SimulateCrashDispose();
        return ship.VesselId;
    }

    private static int RunPaidBodyLocalFixture(string portText)
    {
        if (!int.TryParse(portText, out int port) || port < 0 || port > 65535) return 2;
        // The helper cannot target an existing directory, remote bind, or deployment.
        string world = Path.Combine(Path.GetTempPath(), "sailwind-paid-body-qa-" + Guid.NewGuid().ToString("N"));
        var cfg = PaidWireFixtureConfig();
        cfg.Port = port;
        Guid vessel = PreparePaidWireFixture(world, cfg, realStarter: true);
        using var transport = new LiteNetLibWorldTransport();
        if (!transport.StartPaidFixtureLoopback(port)) return 3;
        using var host = new WorldServerHost(world, transport, cfg, prelockedCheckpoints: null,
            qualifyStagedPaidVesselLayoutForTests: true, qualifyPaidVesselWireForTests: true)
        { LogSink = Console.WriteLine };
        var ship = host.Database.Vessels[vessel];
        Console.WriteLine("[PaidVesselFixture] Join 127.0.0.1:" + transport.BoundPort + " world=" + world +
            " boat=" + ship.BoatIndex + " generation=" + ship.Generation + " op=" + ship.LastPaidServiceOp +
            " pos=" + ship.RealPos + ". Ctrl+C to stop; isolated temporary world.");
        using var completed = new ManualResetEventSlim();
        ConsoleCancelEventHandler stop = (_, evt) => { evt.Cancel = true; completed.Set(); };
        Console.CancelKeyPress += stop;
        try
        {
            var clock = Stopwatch.StartNew();
            long begin = host.ClockMs;
            while (!completed.Wait(50) && !host.RequiresStorageRecovery && clock.Elapsed < TimeSpan.FromMinutes(30))
                host.Tick(begin + clock.ElapsedMilliseconds);
            return host.RequiresStorageRecovery ? 1 : 0;
        }
        finally { Console.CancelKeyPress -= stop; }
    }

    private static void TestPaidBodyWireIngress(string root)
    {
        var cfg = PaidWireFixtureConfig();
        string path = Path.Combine(root, "paid-wire");
        Guid vesselId = PreparePaidWireFixture(path, cfg, realStarter: false);
        var wire = new CapturingTransport { AllowsPaidVesselFixture = true };
        using var host = new WorldServerHost(path, wire, cfg, prelockedCheckpoints: null,
            qualifyStagedPaidVesselLayoutForTests: true, qualifyPaidVesselWireForTests: true);
        const uint sid = 142;
        var id = IdentityCrypto.GenerateIdentity();
        var vessel = host.Database.Vessels[vesselId];
        var player = host.Database.GetOrCreatePlayer(id.PlayerId, "Paid body candidate", "npc:auto|scoped");
        player.HasCompletedInitialSpawn = true;
        player.SupportPos = vessel.RealPos;
        player.SupportKind = SupportAnchorKind.Vessel;
        player.SupportVesselId = vesselId;
        player.SupportBoatIndex = vessel.BoatIndex;
        host.OnPeerConnected(sid, "127.0.0.1:8123");
        ScopedSend(host, sid, new HelloExtMsg
        {
            ProtocolVersion = Protocol.Version, RequestedMode = 0, WorldId = cfg.WorldId,
            PlayerName = "Paid body candidate", IdentityPubKey = id.PublicKey, Avatar = "npc:auto|scoped",
        });
        var challenge = wire.Sent.Select(p => p.Msg).OfType<HelloExtAckMsg>().Single(a => a.Mode == 0);
        Assert(!challenge.AtomicNativeShipyardV1 && challenge.DeckCharts && challenge.CompleteNativeConsumption &&
            challenge.NativeWaterReceiptV3, "the loopback fixture keeps the real Dedicated admission contract");
        ScopedSend(host, sid, new HelloExtMsg
        {
            ProtocolVersion = Protocol.Version, RequestedMode = 1, WorldId = cfg.WorldId,
            PlayerName = "Paid body candidate", IdentityPubKey = id.PublicKey, Avatar = "npc:auto|scoped",
            GameBuild = "1.0.5", NativeDomains = NativeDomainContract.All, DeckCharts = true, CompleteNativeConsumption = true,
            NativeWaterReceiptV3 = true, SupportsInteractiveSpawn = true,
            CoreFeatures = ScopedTestFeatures | HelloExtClientFeatures.AtomicNativeWaterV1 |
                HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.NativeConsumptionV1 |
                HelloExtClientFeatures.AtomicStarterSetV1 | HelloExtClientFeatures.ScopedItemStreamsV1 |
                HelloExtClientFeatures.ExactMoneyOffers,
            AuthSignature = IdentityCrypto.Sign(id.PrivateKey,
                IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, cfg.WorldId, id.PublicKey, challenge.ChallengeOrAck)),
            CachedTemplateSha256 = host.Checkpoints.TemplateSha256,
        });
        ScopedSend(host, sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
        var join = ScopedSent(wire, sid, ScopedAuthorityOp.JoinBegin);
        Assert(join.Length == 1, "one private fixture JoinBegin; observed " + string.Join(", ",
            wire.Sent.Select(packet => packet.Msg.GetType().Name)));
        Assert(ScopedAuthorityWire.TryKey(join.Single(), out var key), "scoped join");
        ScopedSceneReady(host, key);
        ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
        long now = host.ClockMs;
        for (int i = 1; i <= 6; i++) host.Tick(now + i * 50L);
        var candidate = host.Sessions.ById[sid];
        var offers = wire.Sent.Where(p => p.SessionId == sid && p.Channel == PeerExt.InteractiveChannel)
            .Select(p => p.Msg).OfType<BubbleControlEnvelopeMsg>().Where(e => e.SubType == W.OfferSubtype).ToArray();
        Assert(offers.Length == 1, "one paid offer after scoped reattach; stage=" + candidate.Stage +
            " paid=" + vessel.LastPaidServiceOp + " sent=" + string.Join(", ", wire.Sent.Select(packet => packet.Msg.GetType().Name)));
        var paidEnvelope = offers[0];
        Assert(W.TryOffer(paidEnvelope, out var offer) && offer.Cut.PaidOp == vessel.LastPaidServiceOp &&
            offer.Canonical.Damage == .18f && offer.Canonical.Water == .12f &&
            !host.CanPublishScopedVessel(candidate, vessel.BoatIndex), "reopened marker offered the current body, not the repair receipt");
        var lease = offer.Cut.Lease;
        var snap = wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<VesselHandoverSnapshotMsg>()
            .Single(s => s.BoatIndex == vessel.BoatIndex && s.HandoverId == lease.Transfer);
        Assert(lease.MatchesSnapshot(snap) && wire.Sent.FindIndex(p => ReferenceEquals(p.Msg, paidEnvelope)) <
            wire.Sent.FindIndex(p => ReferenceEquals(p.Msg, snap)), "ordered Offer precedes the snapshot");
        var dto = new VesselCheckpointDto
        {
            VesselId = vesselId, BoatIndex = vessel.BoatIndex, Generation = lease.Generation,
            RealPos = snap.RealPos, Rot = snap.Rot, LinearVel = snap.LinearVel, AngularVel = snap.AngularVel,
            Damage = new BoatDamageDto { HullDamage = .18f, WaterLevel = .12f, Oakum = 0f },
            Moorings = snap.Moorings,
        };
        const long sampleTime = 5000;
        ScopedSend(host, sid, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease));
        ScopedSend(host, sid, W.PackCheckpoint(offer.Cut, sampleTime + 1, dto));
        var old = new W.Cut(lease, Guid.NewGuid(), offer.Cut.PaidOp, offer.Cut.Revision);
        ScopedSend(host, sid, W.PackBodyApplied(old, sampleTime, offer.Canonical));
        ScopedSend(host, sid, W.PackBodyApplied(offer.Cut, sampleTime, offer.Canonical), PeerExt.MarketChannel);
        ScopedSend(host, sid, W.PackBodyApplied(offer.Cut, sampleTime - 1,
            new W.Body(offer.Canonical.CopyColors(), 0f, 0f)));
        Assert(ScopedSent(wire, sid, ScopedAuthorityOp.LeaseGranted).Length == 0 &&
            !host.CanPublishScopedVessel(candidate, lease.Boat), "legacy Ready, early checkpoint, changed token/body or lane cannot grant");

        var proof = new PaidVesselClientProof(offer);
        var hull = new object(); var rb = new object();
        Assert(proof.TryBodyApplied(lease, hull, rb, 20, sampleTime, offer.Canonical, out var body),
            "test native readback publishes a BodyApplied");
        ScopedSend(host, sid, body);
        Assert(ScopedSent(wire, sid, ScopedAuthorityOp.LeaseGranted).Length == 0, "BodyApplied alone is not granted");
        ScopedSend(host, sid, W.PackCheckpoint(offer.Cut, sampleTime, dto));
        var moving = dto.LinearVel;
        dto.LinearVel = Vector3.zero;
        ScopedSend(host, sid, W.PackCheckpoint(offer.Cut, sampleTime + 1, dto));
        dto.LinearVel = moving;
        var moored = dto.Moorings;
        dto.Moorings = Array.Empty<MooringLinkDto>();
        ScopedSend(host, sid, W.PackCheckpoint(offer.Cut, sampleTime + 1, dto));
        dto.Moorings = moored;
        Assert(ScopedSent(wire, sid, ScopedAuthorityOp.LeaseGranted).Length == 0 &&
            vessel.Moorings.Count == 1 && vessel.LinearVel.Equals(moving), "non-advancing or corrupted continuation cannot grant");
        Assert(proof.TryCheckpoint(lease, hull, rb, 21, sampleTime + 1, offer.Canonical, dto, out var sample),
            "same installed body, independently advancing frame and tick");
        ulong paidCut = host.Database.LastOperationId;
        ScopedSend(host, sid, sample);
        Assert(ScopedSent(wire, sid, ScopedAuthorityOp.LeaseGranted).Length == 1 &&
            host.CanPublishScopedVessel(candidate, lease.Boat) && vessel.LastCheckpointTick == sampleTime + 1 &&
            vessel.HullDamage == .18f && vessel.WaterLevel == .12f && vessel.LinearVel.Equals(moving) &&
            vessel.AngularVel.Equals(snap.AngularVel) && vessel.Moorings.Count == 1 && vessel.AnchorSet &&
            vessel.RopeLengths.SequenceEqual(snap.RopeLengths), "only actual accepted Motion+Details grants; no scalar or mooring rollback");
        ScopedSend(host, sid, sample);
        Assert(host.Database.LastOperationId == paidCut && vessel.LastCheckpointTick == sampleTime + 1 &&
            ScopedSent(wire, sid, ScopedAuthorityOp.LeaseGranted).Length == 2, "duplicate repeats only the grant, never the checkpoint");
    }
}
