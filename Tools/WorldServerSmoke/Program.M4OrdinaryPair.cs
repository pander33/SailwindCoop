using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // This is the ordinary WorldServer control, not a Unity/transport/guest
    // lease fixture. Only A completes the real scoped server join. B goes
    // through the stock allowlist and never advances beyond mod comparison.
    private enum M4OrdinaryB { Allowed, OwnerOnly, WrongPasscode }
    private const uint M4SessionA = 41, M4SessionB = 42;

    private static int RunM4OrdinaryPairOnly(bool verifyTiming = false)
    {
        string parent = Path.GetFullPath(Path.GetTempPath());
        string leaf = "sailwind-m4-ordinary-pair-" + Guid.NewGuid().ToString("N");
        string root = Path.GetFullPath(Path.Combine(parent, leaf));
        if (Directory.Exists(root) || File.Exists(root))
            throw new IOException("Synthetic fixture directory already exists.");
        Directory.CreateDirectory(root);
        try
        {
            if (verifyTiming)
            {
                Test("M9 monotonic Playing latency: CheckingMods does not count; first join and reconnect do",
                    () => TestM4OrdinaryPair(root, M4OrdinaryB.Allowed, verifyTiming: true));
                Test("M9 ordinary allowlist refusal does not contribute a Playing duration",
                    () => TestM4OrdinaryPair(root, M4OrdinaryB.OwnerOnly, verifyTiming: true));
                Test("M9 ordinary passcode refusal does not contribute a Playing duration",
                    () => TestM4OrdinaryPair(root, M4OrdinaryB.WrongPasscode, verifyTiming: true));
                Test("M9 connect-to-Playing percentiles use a bounded, detached sample window", TestM9ConnectTimingWindow);
            }
            else
            {
                Test("M4 ordinary pair: real scoped A remains published while configured B reaches only mod comparison",
                    () => TestM4OrdinaryPair(root, M4OrdinaryB.Allowed));
                Test("M4 ordinary pair: A-only allowlist refuses a correctly signed B before mod comparison",
                    () => TestM4OrdinaryPair(root, M4OrdinaryB.OwnerOnly));
                Test("M4 ordinary pair: configuration approval cannot skip the ordinary passcode",
                    () => TestM4OrdinaryPair(root, M4OrdinaryB.WrongPasscode));
            }
            Console.WriteLine((verifyTiming ? "M9 connect-to-Playing" : "M4 ordinary pair") +
                ": " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        finally
        {
            if (Directory.Exists(root) &&
                string.Equals(Path.GetDirectoryName(Path.GetFullPath(root)), parent.TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase) && Path.GetFileName(root) == leaf &&
                (File.GetAttributes(root) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(root, true);
        }
    }

    private static void TestM4OrdinaryPair(string root, M4OrdinaryB scenario, bool verifyTiming = false)
    {
        string dir = Path.Combine(root, scenario.ToString());
        string worldId = Guid.NewGuid().ToString("N");
        string world = Path.Combine(dir, "world");
        string plugins = Path.Combine(dir, "plugins");
        Directory.CreateDirectory(plugins);
        string inert = Path.Combine(plugins, "FixtureM4.dll");
        const string fixtureMod = "com.test.sailwindcoop.m4-ordinary-pair";
        const string fixtureVersion = "1.0.0";
        const string passcode = "synthetic-m4-test";
        File.WriteAllText(inert, "Inert M4 mod comparison metadata; never loaded.");
        var first = IdentityCrypto.GenerateIdentity();
        var second = IdentityCrypto.GenerateIdentity();
        string aKey = IdentityCrypto.ToHex(first.PublicKey), bKey = IdentityCrypto.ToHex(second.PublicKey);
        try
        {
            Assert(first.PlayerId != second.PlayerId && aKey != bKey, "distinct A/B synthetic profiles");
            var seed = WorldDatabase.CreateDefault(worldId);
            seed.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
            var prior = seed.GetOrCreatePlayer(first.PlayerId, "QA A existing synthetic profile", "npc:auto|scoped");
            prior.SupportKind = SupportAnchorKind.Shore;
            prior.SupportPos = Vector3.zero;
            prior.HasCompletedInitialSpawn = true;
            using (var writer = new CheckpointWriter(world))
            {
                writer.AcquireWorldLock();
                writer.CreateFreshDurableCommandLayout(seed.RequiredDurableFeatures);
                writer.EnsureTemplate();
                writer.WriteAdminBaseline(seed.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
            }

            var config = new ServerConfig { WorldId = worldId, Port = 0, MaxClients = 2,
                Passcode = passcode, ShareMods = false, RequireScopedAuthorityV1 = true, PauseWhenEmpty = false };
            config.WhitelistIds.Add(aKey);
            if (scenario != M4OrdinaryB.OwnerOnly) config.WhitelistIds.Add(bKey);
            var transport = new M4PairCaptureTransport();
            var wire = transport.Wire;
            using var host = new WorldServerHost(world, transport, config,
                prelockedCheckpoints: null, standardStandaloneWorlds: true);
            long transportTicks = 0;
            if (verifyTiming) host.Storage.Performance.ConnectionTimestampForTest = () => transportTicks;

            void CheckTiming(long count, double p50Ms, double p95Ms)
            {
                if (!verifyTiming) return;
                var panel = host.BuildPanelStatusObject("running", 0, 0, "synthetic-fixture");
                var stats = (Dictionary<string, object>)panel["serverPerformance"];
                Assert((long)stats["connectToPlayingCount"] == count &&
                    (int)stats["connectToPlayingWindowCount"] == count &&
                    M9MetricMilliseconds(stats, "connectToPlayingP50Ms", p50Ms) &&
                    M9MetricMilliseconds(stats, "connectToPlayingP95Ms", p95Ms) &&
                    M9MetricMilliseconds(stats, "connectToPlayingP99Ms", p95Ms) &&
                    M9MetricMilliseconds(stats, "maxConnectToPlayingMs", p95Ms),
                    "actual serverPerformance includes only the expected completed transport durations");
            }

            host.ModSharing.ConfigureExplicitHostPlugins(plugins,
                () => new List<LoadedPlugin> { new LoadedPlugin
                    { Guid = fixtureMod, Version = fixtureVersion, Name = "M4 ordinary comparison", Location = inert } },
                () => Array.Empty<string>(), () => false, () => new List<ModSetting>());
            var expectedCatalog = host.ModSharing.GetSnapshot(host.ClockMs);
            var expectedPlugin = expectedCatalog.Entries.Single().Plugins.Single();
            var expectedFile = expectedCatalog.Entries.Single().Files.Single();
            Assert(expectedPlugin.Guid == fixtureMod && expectedPlugin.Version == fixtureVersion &&
                expectedFile.Size == new FileInfo(inert).Length && expectedFile.Hash != null &&
                expectedFile.Hash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(inert))),
                "the ordinary catalog contains the exact inert fixture asset");
            Assert(!host.Identity.IsAdmin(first.PlayerId, aKey) && !host.Identity.IsAdmin(second.PlayerId, bKey),
                "ordinary explicit membership confers no administrator role");

            void SignedHello(uint sid, ClientIdentity identity, string name, string supplied)
            {
                // In-memory transport event plus two serialized stock Hellos.
                host.OnPeerConnected(sid, "127.0.0.1:" + (24000 + sid));
                ScopedSend(host, sid, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version, RequestedMode = 0, WorldId = worldId,
                    PlayerName = name, IdentityPubKey = identity.PublicKey,
                });
                var challenge = wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg)
                    .OfType<HelloExtAckMsg>().Single(h => h.Mode == 0);
                Assert(challenge.WorldId == worldId && challenge.SessionId == sid &&
                    challenge.ChallengeOrAck?.Length == 32 && challenge.AssignedNetId == 0,
                    "real ordinary challenge and exact mapped fixture session");
                var transcript = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, challenge.WorldId,
                    identity.PublicKey, challenge.ChallengeOrAck);
                ScopedSend(host, sid, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version, RequestedMode = (byte)(1 | HelloExtMsg.ModeFlagModCheck),
                    WorldId = challenge.WorldId, PlayerName = name, Avatar = "npc:auto|scoped",
                    IdentityPubKey = identity.PublicKey, Passcode = supplied,
                    AuthSignature = IdentityCrypto.Sign(identity.PrivateKey, transcript),
                    CachedTemplateSha256 = host.Checkpoints.TemplateSha256,
                    GameBuild = "1.0.5", NativeDomains = NativeDomainContract.All, DeckCharts = true,
                    CompleteNativeConsumption = true, NativeWaterReceiptV3 = challenge.HasCurrentNativeWaterContract,
                    SupportsInteractiveSpawn = true,
                    CoreFeatures = ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
                        HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.ExactMoneyOffers |
                        HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.ScopedItemStreamsV1,
                });
            }

            WorldClientSession ExactPending(uint sid, ClientIdentity identity, string publicKey)
            {
                var peer = host.Sessions.ById[sid];
                var offerPacket = wire.Sent.Single(p => p.SessionId == sid && p.Msg is ModManifestMsg);
                var offer = (ModManifestMsg)offerPacket.Msg;
                var sentPlugin = offer.Mods.Single().Plugins.Single();
                var sentFile = offer.Mods.Single().Files.Single();
                Assert(peer.Stage == PeerJoinStage.CheckingMods && HasNoAssignedPlayer(peer) &&
                    peer.PendingAuthPlayerId == identity.PlayerId && peer.PendingAuthPubKeyHex == publicKey &&
                    peer.PendingAuthHello != null && !peer.ChallengeIssued &&
                    ReferenceEquals(peer.OfferedModCatalog, expectedCatalog) && !offer.FilesOffered &&
                    offerPacket.Channel == PeerExt.InteractiveChannel && offerPacket.Method == DeliveryMethod.ReliableOrdered &&
                    sentPlugin.Guid == fixtureMod && sentPlugin.Version == fixtureVersion &&
                    sentFile.Path == expectedFile.Path && sentFile.Size == expectedFile.Size &&
                    sentFile.Hash.SequenceEqual(expectedFile.Hash),
                    "ordinary signed session has exactly the expected pending mod offer, with no identity allocation");
                return peer;
            }

            ScopedJoinFence CompleteA(WorldClientSession a, long priorSamples, double priorDurationMs)
            {
                ScopedSend(host, M4SessionA, new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
                ScopedSend(host, M4SessionA, new TemplateRequestMsg
                    { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
                Assert(ScopedAuthorityWire.TryKey(ScopedSent(wire, M4SessionA, ScopedAuthorityOp.JoinBegin).Single(), out var join) &&
                    join.Session == M4SessionA && join.WorldEpoch == host.Database.WorldEpoch,
                    "A receives the actual server-scoped join cut");
                Assert(!a.Routing.IsPlaying && ScopedSent(wire, M4SessionA, ScopedAuthorityOp.LiveGranted).Length == 0,
                    "A's offer and template are not publication");
                ScopedSceneReady(host, join);
                var exactFence = ScopedFence(wire, join);
                Assert(a.Stage == PeerJoinStage.WaitingCatchUpAck && !a.Routing.IsPlaying &&
                    ScopedSent(wire, M4SessionA, ScopedAuthorityOp.LiveGranted).Length == 0,
                    "all three exact server-issued lane prefixes still require the ordinary applied cut");
                CheckTiming(priorSamples, priorDurationMs, priorDurationMs);
                ScopedSend(host, M4SessionA, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, exactFence));
                return exactFence;
            }

            CheckTiming(0, 0, 0);
            SignedHello(M4SessionA, first, "A", passcode);
            var aPeer = ExactPending(M4SessionA, first, aKey);
            CheckTiming(0, 0, 0);
            if (verifyTiming)
            {
                // Deliberately advance gameplay logic time independently of the
                // synthetic monotonic stopwatch this telemetry is measuring.
                host.Tick(host.ClockMs + 5000L);
                transportTicks = 2L * Stopwatch.Frequency;
            }
            var fence = CompleteA(aPeer, 0, 0);
            var key = fence.Key;
            CheckTiming(1, 2000, 2000);
            if (verifyTiming)
                Assert(aPeer.JoinedPlayingAtMs - aPeer.ConnectedAtMs >= 4000,
                    "gameplay offset differs from the verified 2000 ms telemetry");


            uint netA = aPeer.NetId;
            bool IsExactPublishedA() => host.Sessions.ById.TryGetValue(M4SessionA, out var current) &&
                ReferenceEquals(current, aPeer) && current.PlayerId == first.PlayerId && current.NetId == netA && netA != 0 &&
                current.Stage == PeerJoinStage.Playing && current.Routing.IsPlaying && current.ScopedGrantSent &&
                current.ScopedJoin.Equals(key) && host.Database.WorldId == worldId && host.Database.WorldEpoch == key.WorldEpoch &&
                ScopedSent(wire, M4SessionA, ScopedAuthorityOp.LiveGranted).Length == 1 && host.PlayingCount == 1;
            Assert(IsExactPublishedA() && host.ConnectedPeerCount == 1 && host.Database.Players.Count == 1,
                "A was actually published by ordinary server ingestion before any B event");
            ulong cut = host.Database.LastOperationId;
            long generation = host.Checkpoints.CurrentGeneration;

            SignedHello(M4SessionB, second, "B", scenario == M4OrdinaryB.WrongPasscode ? "wrong-fixture-code" : passcode);
            if (scenario == M4OrdinaryB.Allowed)
            {
                var bPeer = ExactPending(M4SessionB, second, bKey);
                Assert(!ReferenceEquals(bPeer, aPeer) && bPeer.SessionId != aPeer.SessionId &&
                    host.ConnectedPeerCount == 2 && transport.Disconnects.Count == 0,
                    "B has only the exact independently authenticated provisional slot, not a live/owner route");
            }
            else
            {
                string expectedDenial = scenario == M4OrdinaryB.OwnerOnly ? "allowlist" : "passcode";
                var deny = transport.Disconnects.Single();
                Assert(deny.Peer == M4SessionB && deny.Reason == RejectReason.SessionLocked &&
                    deny.Detail.IndexOf(expectedDenial, StringComparison.OrdinalIgnoreCase) >= 0 &&
                    !host.Sessions.ById.ContainsKey(M4SessionB) && host.ConnectedPeerCount == 1 &&
                    !wire.Sent.Any(p => p.SessionId == M4SessionB && p.Msg is ModManifestMsg),
                    "ordinary refusal stays before mod comparison and never removes A");
            }

            Assert(IsExactPublishedA() && host.Database.Players.Count == 1 && !host.Database.Players.ContainsKey(second.PlayerId) &&
                host.Identity.IsExplicitlyWhitelisted(first.PlayerId, aKey) &&
                host.Identity.IsExplicitlyWhitelisted(second.PlayerId, bKey) == (scenario != M4OrdinaryB.OwnerOnly) &&
                !host.Identity.IsAdmin(first.PlayerId, aKey) && !host.Identity.IsAdmin(second.PlayerId, bKey) &&
                QualifiedBMessages() == 0 && host.Database.LastOperationId == cut && host.Checkpoints.CurrentGeneration == generation,
                "B's ordinary pending/denied cut gives no profile, checkpoint, bootstrap, Ready or Playing and cannot replace A");

            CheckTiming(1, 2000, 2000);
            if (verifyTiming && scenario == M4OrdinaryB.Allowed)
            {
                transportTicks = 9L * Stopwatch.Frequency;
                ScopedSend(host, M4SessionA, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
                Assert(ScopedSent(wire, M4SessionA, ScopedAuthorityOp.LiveGranted).Length == 2,
                    "a genuine duplicate ACK repeats the receipt, not the admission");
                CheckTiming(1, 2000, 2000);

                host.OnPeerDisconnected(M4SessionA, "synthetic-reconnect");
                Assert(!host.Sessions.ById.ContainsKey(M4SessionA), "no old transport session");
                CheckTiming(1, 2000, 2000);
                wire.Sent.RemoveAll(p => p.SessionId == M4SessionA);
                transportTicks = 10L * Stopwatch.Frequency;
                // Reuse even the numeric transport slot, not the old session object.
                SignedHello(M4SessionA, first, "A", passcode);
                var fresh = ExactPending(M4SessionA, first, aKey);
                Assert(!ReferenceEquals(fresh, aPeer), "rejoin has a fresh transport connection");
                ScopedSend(host, M4SessionA, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
                CheckTiming(1, 2000, 2000);
                transportTicks = 17L * Stopwatch.Frequency;
                var currentFence = CompleteA(fresh, 1, 2000);
                Assert(fresh.Stage == PeerJoinStage.Playing && fresh.Routing.IsPlaying &&
                    fresh.PlayerId == first.PlayerId && !currentFence.Key.Equals(key) && fresh.NetId != netA,
                    "the same actor really reaches Playing on the new scoped connection");
                CheckTiming(2, 2000, 7000);
            }

            int QualifiedBMessages() => wire.Sent.Count(p => p.SessionId == M4SessionB &&
                (p.Msg is HelloExtAckMsg h && h.Mode != 0 || p.Msg is SpawnGrantMsg || p.Msg is JoinBootstrapBeginMsg ||
                p.Msg is BubbleControlEnvelopeMsg e && e.SubType == (ushort)ScopedAuthorityOp.LiveGranted));
            bool HasNoAssignedPlayer(WorldClientSession s) =>
                s.PlayerId == Guid.Empty && s.NetId == 0 && !s.Routing.IsPlaying && !s.ScopedGrantSent;
        }
        finally
        {
            Array.Clear(first.PrivateKey, 0, first.PrivateKey.Length);
            Array.Clear(second.PrivateKey, 0, second.PrivateKey.Length);
        }
    }

    private static bool M9MetricMilliseconds(Dictionary<string, object> status, string key, double ms) =>
        Math.Abs((double)status[key] - ms) < 0.0001;

    private static void TestM9ConnectTimingWindow()
    {
        var metrics = new ServerPerformance();
        var zero = metrics.ToStatus();
        int cap = (int)zero["connectToPlayingWindowCapacity"];
        Assert(cap > 0 && cap <= 1024 && (long)zero["connectToPlayingCount"] == 0 &&
            M9MetricMilliseconds(zero, "connectToPlayingP95Ms", 0), "bounded empty window");
        metrics.RecordConnectToPlaying(100, 99); // A negative observation is not a completed elapsed sample.
        metrics.RecordConnectToPlaying(0, 0); // A valid stopwatch origin and a zero elapsed duration.
        Assert((long)metrics.ToStatus()["connectToPlayingCount"] == 1, "zero, not negative, is a sample");
        for (int i = 1; i <= cap; i++)
            metrics.RecordConnectToPlaying(0, i * (long)Stopwatch.Frequency);
        var status = metrics.ToStatus();
        Assert((long)status["connectToPlayingCount"] == cap + 1L &&
            (int)status["connectToPlayingWindowCount"] == cap &&
            M9MetricMilliseconds(status, "connectToPlayingP50Ms", ((cap * 50 + 99) / 100) * 1000d) &&
            M9MetricMilliseconds(status, "connectToPlayingP95Ms", ((cap * 95 + 99) / 100) * 1000d) &&
            M9MetricMilliseconds(status, "connectToPlayingP99Ms", ((cap * 99 + 99) / 100) * 1000d) &&
            M9MetricMilliseconds(status, "maxConnectToPlayingMs", cap * 1000d) &&
            (long)status["tickCount"] == 0 && (long)status["checkpointCount"] == 0,
            "only recent completed latencies enter percentiles, not ticks or checkpoint samples");
        status["connectToPlayingCount"] = 0L;
        Assert((long)metrics.ToStatus()["connectToPlayingCount"] == cap + 1L, "status projection is detached");
        metrics.RecordTick(Stopwatch.Frequency, 1500d, 0, deadlineReset: false);
        var withTick = metrics.ToStatus();
        Assert((long)withTick["tickCount"] == 1L && M9MetricMilliseconds(withTick, "tickP95Ms", 1000d) &&
            (long)withTick["connectToPlayingCount"] == cap + 1L,
            "existing tick percentiles remain separate and unchanged");
    }

    // Only the two designated in-memory peers; no listener or background pump.
    private sealed class M4PairCaptureTransport : IWorldServerTransport
    {
        private const int MaxFrames = 2048;
        internal readonly CapturingTransport Wire = new CapturingTransport();
        internal readonly List<(uint Peer, RejectReason Reason, string Detail)> Disconnects =
            new List<(uint, RejectReason, string)>();

        private void Check(uint peer) =>
            Assert((peer == M4SessionA || peer == M4SessionB) && Wire.Sent.Count + Disconnects.Count < MaxFrames,
                "bounded synthetic two-peer transport");

        public void SendToPeer(uint peer, byte channel, DeliveryMethod method, INetMessage msg)
        { Check(peer); Wire.SendToPeer(peer, channel, method, msg); }

        public void SendRawEnvelope(uint peer, byte channel, DeliveryMethod method, uint bubble, uint epoch,
            uint sender, MsgType inner, ArraySegment<byte> payload)
        { Check(peer); Wire.SendRawEnvelope(peer, channel, method, bubble, epoch, sender, inner, payload); }

        public void SendRawDirect(uint peer, byte channel, DeliveryMethod method, MsgType type, ArraySegment<byte> payload)
        { Check(peer); Wire.SendRawDirect(peer, channel, method, type, payload); }

        public void DisconnectPeer(uint peer, RejectReason reason, string detail)
        { Check(peer); Disconnects.Add((peer, reason, detail)); }
    }
}
