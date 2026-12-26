using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // Bounded in-process baseline; no socket, external server, game, or Steam.
    // Append/checkpoint samples describe this fixture's storage only.
    private static int RunM9ScopedLoad(bool quick = false)
    {
        using var temp = new M9ScopedLoadDirectory();
        var rows = new List<(string Name, long At, double Value)>();
        long origin = Stopwatch.GetTimestamp();
        double Ms(long ticks) => ticks * (1000.0 / Stopwatch.Frequency);
        void Row(string name, double value) => rows.Add((name, Stopwatch.GetTimestamp() - origin, value));

        var config = NativeConsumeConfig("m9-scoped-load");
        config.RequireScopedAuthorityV1 = true;
        config.PauseWhenEmpty = false;
        var wire = new CapturingTransport();
        using var host = new WorldServerHost(Path.Combine(temp.Path, "world"), wire, config);
        var aIdentity = IdentityCrypto.GenerateIdentity();
        var bIdentity = IdentityCrypto.GenerateIdentity();
        const uint aSid = 31;
        uint bSid = 100;
        uint pose = 0, drinkSeq = 0;
        var spot = WorldServerHost.GoldRockHandInCenter;
        ScopedJoinKey Begin(uint sid, ClientIdentity identity)
        {
            host.OnPeerConnected(sid, "127.0.0.1:" + (25000 + sid));
            const string label = "M9 synthetic sailor";
            ScopedSend(host, sid, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version, RequestedMode = 0, WorldId = config.WorldId,
                PlayerName = label, IdentityPubKey = identity.PublicKey, Avatar = "npc:auto|scoped",
            });
            var challenge = wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg)
                .OfType<HelloExtAckMsg>().Single(p => p.Mode == 0);
            Assert(challenge.SessionId == sid, "M9: challenge session identity must match transport");
            ScopedSend(host, sid, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version, RequestedMode = 1, WorldId = config.WorldId,
                PlayerName = label, IdentityPubKey = identity.PublicKey, Avatar = "npc:auto|scoped",
                GameBuild = "1.0.6", NativeDomains = NativeDomainContract.All,
                CompleteNativeConsumption = true, SupportsInteractiveSpawn = true, DeckCharts = true,
                NativeWaterReceiptV3 = challenge.HasCurrentNativeWaterContract,
                CoreFeatures = ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
                    HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.ExactMoneyOffers |
                    HelloExtClientFeatures.ScopedItemStreamsV1 | HelloExtClientFeatures.AtomicNativeWaterV1,
                AuthSignature = IdentityCrypto.Sign(identity.PrivateKey,
                    IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, config.WorldId,
                        identity.PublicKey, challenge.ChallengeOrAck)),
                CachedTemplateSha256 = host.Checkpoints.TemplateSha256,
            });
            Assert(host.Sessions.ById.ContainsKey(sid), "M9: signed client declined before scoped bootstrap: " +
                JsonSerializer.Serialize(host.Storage.Performance.ToStatus()["joinRejectsByReason"]));
            ScopedSend(host, sid, new TemplateRequestMsg
                { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            var envelope = ScopedSent(wire, sid, ScopedAuthorityOp.JoinBegin).Single();
            Assert(ScopedAuthorityWire.TryKey(envelope, out var key), "M9: valid scoped join begin");
            return key;
        }

        void Prepare(ClientIdentity identity)
        {
            var p = host.Database.GetOrCreatePlayer(identity.PlayerId, "M9 synthetic sailor", "npc:auto|scoped");
            p.SupportKind = SupportAnchorKind.Shore;
            p.SupportPos = spot;
            p.HasCompletedInitialSpawn = true;
        }

        Prepare(aIdentity);
        Prepare(bIdentity);
        var aKey = Begin(aSid, aIdentity);
        ScopedSceneReady(host, aKey);
        ScopedSend(host, aSid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, aKey)));
        var a = host.Sessions.ById[aSid];
        Assert(a.Stage == PeerJoinStage.Playing && a.Routing.IsPlaying, "M9: A is playing initially");
        wire.Sent.Clear();

        // Distinct, private test bottles preseeded before B's first snapshot.
        // Each measured drink is sent through the normal admitted player ingress,
        // consumes a fresh bottle sample, advances the WAL, and receives its receipt.
        const int bottleCount = 256;
        var bottles = new uint[bottleCount];
        for (int i = 0; i < bottles.Length; i++)
        {
            uint id = bottles[i] = host.Database.AllocateItemId();
            host.Database.Items[id] = HeldConsume(id, 55, aIdentity.PlayerId, 1, 2);
        }

        var perf = host.Storage.Performance;
        if (quick)
        {
            const uint rejected = 32;
            host.OnPeerConnected(rejected, "127.0.0.1:25032");
            ScopedSend(host, rejected, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version, RequestedMode = 0, WorldId = "other-synthetic-world",
            });
            const uint legacy = 33;
            host.OnPeerConnected(legacy, "127.0.0.1:25033");
            host.OnPacketReceived(legacy, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                MsgType.Hello, new ArraySegment<byte>(Array.Empty<byte>()));
            var failedJoin = (Dictionary<string, long>)perf.ToStatus()["joinRejectsByReason"];
            Assert(!host.Sessions.ById.ContainsKey(legacy) && failedJoin[nameof(RejectReason.ProtocolMismatch)] == 1,
                "M9: rejecting a Classic Hello counts exactly once before the HelloExt handler");
            Assert(!host.Sessions.ById.ContainsKey(rejected) && failedJoin[nameof(RejectReason.WorldMismatch)] == 1 &&
                (long)perf.ToStatus()["connectToPlayingCount"] == 1,
                "M9: a stock world mismatch is measured as a rejection, not a successful join");
        }
        long duration = (quick ? 2L : 60L) * Stopwatch.Frequency;
        long start = Stopwatch.GetTimestamp();
        long nextWrite = start, nextCheckpoint = start + (quick ? Stopwatch.Frequency : 10 * Stopwatch.Frequency);
        int completed = 0;
        ScopedJoinFence previous = default;
        var cadence = new FixedTickCadence(Stopwatch.Frequency, config.TicksPerSecond, start, immediate: true);

        void Drink()
        {
            Assert(drinkSeq < bottles.Length, "M9: fixed fixture write budget");
            var item = host.Database.Items[bottles[drinkSeq]];
            ulong prior = host.Database.LastOperationId;
            var intent = EatDrink(NativeEatDrinkKind.Drink, host.Database.WorldEpoch, aSid, a.ConsumeOperation, ++drinkSeq, item);
            int packetCut = wire.Sent.Count;
            long dispatched = Stopwatch.GetTimestamp();
            ScopedSend(host, aSid, ConsumeIntent(intent));
            long replied = Stopwatch.GetTimestamp();
            Assert(host.Database.LastOperationId == prior + 1 && a.ConsumeOperation == prior + 1 &&
                wire.Sent.Skip(packetCut).Where(packet => packet.SessionId == aSid)
                    .Select(packet => packet.Msg).OfType<BubbleControlEnvelopeMsg>().Any(envelope =>
                        envelope.SubType == NativeConsumptionWire.Result &&
                        NativeConsumptionWire.TryResult(envelope.Payload, out var intentId, out var session,
                            out var outcome, out var fact, out _) &&
                        intentId == intent.Id && session == aSid && outcome == NativeConsumptionWire.Outcome.Applied &&
                        fact.Operation == prior + 1),
                "M9: A's ordinary action must complete one durable write and return its exact receipt");
            Row("a-action-to-receipt-ms", Ms(replied - dispatched));
            var wal = new Dictionary<string, object>();
            host.Storage.Wal.AppendPerformanceStatus(wal);
            Row("wal-append-ms", (double)wal["walLastAppendMs"]);
        }

        void Pump()
        {
            long now = Stopwatch.GetTimestamp();
            while (!cadence.IsDue(now))
            {
                Thread.Sleep(cadence.WaitMilliseconds(now));
                now = Stopwatch.GetTimestamp();
            }
            var state = LoadWirePayload(new PlayerStateMsg
            {
                NetId = a.NetId, Tick = ++pose, PoseSequence = (uint)pose, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
                Pos = spot, Rot = Quaternion.identity, HeadRot = Quaternion.identity, HasLocalAnim = true,
            });
            host.OnPacketReceived(aSid, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable,
                MsgType.PlayerState, new ArraySegment<byte>(state));
            long tickStart = Stopwatch.GetTimestamp();
            double delay = cadence.LatenessMs(tickStart);
            host.Tick(host.ClockMs);
            long tickEnd = Stopwatch.GetTimestamp();
            bool reset = cadence.CompleteDedicatedTick(tickEnd);
            perf.RecordTick(tickEnd - tickStart, cadence.PeriodMs, delay, reset);
            Row("tick-ms", Ms(tickEnd - tickStart));
            Row("tick-start-delay-ms", delay);
            Row("tick-deadline-reset", reset ? 1 : 0);

            if (tickEnd >= nextWrite)
            {
                Drink();
                nextWrite = tickEnd + Stopwatch.Frequency;
            }
            if (tickEnd >= nextCheckpoint)
            {
                Assert(host.WriteEmbeddedCheckpoint() != null, "M9: fixture checkpoint published");
                var checkpoint = perf.ToStatus();
                double total = (double)checkpoint["lastCheckpointMs"];
                double accounted = (double)checkpoint["lastSnapshotMs"] + (double)checkpoint["lastWriteMs"] +
                    (double)checkpoint["lastVerifyPreviousMs"] + (double)checkpoint["lastPruneMs"];
                Assert((double)checkpoint["lastWriteMs"] >= 0 && Math.Abs(total - accounted) <= 0.001,
                    "M9: previous verification is deducted only from its own phase");
                Row("checkpoint-ms", total);
                foreach (string phase in new[] { "lastSnapshotMs", "lastWriteMs", "lastVerifyPreviousMs", "lastPruneMs" })
                    Row("checkpoint-" + phase, (double)checkpoint[phase]);
                nextCheckpoint = tickEnd + 10 * Stopwatch.Frequency;
            }

            var queue = new Dictionary<string, object>();
            WorldServerHost.AppendCatchUpQueueStatus(queue, host.Sessions.ById.Values.ToArray(), Stopwatch.GetTimestamp());
            Row("catch-up-messages", (long)queue["catchUpQueuedMessages"]);
            Row("catch-up-max-peer-depth", (int)queue["catchUpMaxPeerDepth"]);
            Row("catch-up-scoped-bytes", (long)queue["catchUpScopedQueuedBytes"]);
            Row("catch-up-oldest-ms", (double)queue["catchUpOldestBacklogAgeMs"]);
            wire.Sent.RemoveAll(packet => packet.SessionId == aSid);
        }

        Pump();
        while (Stopwatch.GetTimestamp() - start < duration)
        {
            uint sid = bSid++;
            long connected = Stopwatch.GetTimestamp();
            var key = Begin(sid, bIdentity);
            Assert(key.Session == sid && key.DomainRevision == host.Database.DomainRevision &&
                key.OpId == host.Database.LastOperationId, "M9: B must use the exact advertised current cut");
            Row("join-begin-ms", Ms(Stopwatch.GetTimestamp() - connected));
            if (previous.IsValid)
                Assert(!previous.Key.Equals(key), "M9: the previous connection's key cannot identify this attempt");
            ulong atBootstrap = host.Database.LastOperationId;
            Drink();
            Pump();
            Pump();
            Assert(host.Database.LastOperationId > atBootstrap && host.PlayingCount == 1,
                "M9: A writes during B's bootstrap; a pending B is not playing");
            ScopedSceneReady(host, key);
            var fence = ScopedFence(wire, key);
            Row("join-fence-ms", Ms(Stopwatch.GetTimestamp() - connected));
            var barriers = wire.Sent.Where(packet => packet.SessionId == sid && packet.Msg is CatchUpBarrierMsg).ToArray();
            foreach (var expected in new[] { (PeerExt.InteractiveChannel, fence.Interactive),
                (PeerExt.MarketChannel, fence.Market), (PeerExt.BulkStateChannel, fence.Bulk) })
            {
                Assert(barriers.Count(packet => packet.Channel == expected.Item1 &&
                    packet.Method == DeliveryMethod.ReliableOrdered &&
                    ((CatchUpBarrierMsg)packet.Msg).Seq == expected.Item2 &&
                    ((CatchUpBarrierMsg)packet.Msg).SubscriptionId == key.Subscription) == 1,
                    "M9: every lane must carry its exact subscription/sequence");
            }
            ulong atFence = host.Database.LastOperationId;
            Drink();
            Pump();
            Pump();
            var joining = host.Sessions.ById[sid];
            Assert(host.Database.LastOperationId > atFence && joining.Stage == PeerJoinStage.WaitingCatchUpAck &&
                !joining.Routing.IsPlaying && ScopedSent(wire, sid, ScopedAuthorityOp.LiveGranted).Length == 0,
                "M9: ready plus the lane prefixes still cannot count as Playing without the applied cut");
            ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            Assert(joining.Stage == PeerJoinStage.Playing && joining.Routing.IsPlaying && host.PlayingCount == 2 &&
                ScopedAuthorityWire.TryFence(ScopedSent(wire, sid, ScopedAuthorityOp.LiveGranted).Single(), out var live) &&
                live.Equals(fence), "M9: exact verified live grant and server state are required");
            Row("join-playing-ms", Ms(Stopwatch.GetTimestamp() - connected));
            previous = fence;
            completed++;
            host.OnPeerDisconnected(sid, "m9 synthetic reconnect");
            wire.Sent.Clear();
            for (int i = 0; i < (quick ? 4 : 20) && Stopwatch.GetTimestamp() - start < duration; i++) Pump();
        }

        Assert(completed > 0 && pose > 0 && drinkSeq >= 2 && !host.RequiresStorageRecovery, "M9: nonempty healthy workload");
        var status = perf.ToStatus();
        Assert((long)status["connectToPlayingCount"] == completed + 1, "M9: count only B's verified admissions plus A");
        double measuredMs = Ms(Stopwatch.GetTimestamp() - start);
        // No console or report I/O occurs while measuring. Independent raw and summary sections.
        Console.WriteLine("M9-RAW metric,offsetMs,value");
        foreach (var row in rows)
            Console.WriteLine(FormattableString.Invariant($"{row.Name},{Ms(row.At):F6},{row.Value:F6}"));
        Console.WriteLine("M9-PERCENTILES metric,count,p50,p95,p99");
        foreach (var series in rows.GroupBy(row => row.Name))
        {
            double[] sorted = series.Select(row => row.Value).OrderBy(value => value).ToArray();
            double Rank(int p) => sorted[(sorted.Length * p + 99) / 100 - 1];
            Console.WriteLine(FormattableString.Invariant($"{series.Key},{sorted.Length},{Rank(50):F6},{Rank(95):F6},{Rank(99):F6}"));
        }
        Console.WriteLine("M9-SUMMARY " + JsonSerializer.Serialize(new
        {
            baseProfile = "same-thread in-process, scoped + durable consumption; no UDP/Unity/Steam",
            buildClaim = "1.0.6", targetTps = config.TicksPerSecond, seededItems = bottles.Length,
            fixturePeers = 2,
            targetSeconds = duration / Stopwatch.Frequency, elapsedMs = measuredMs,
            pose, drinkSeq, completed, serverPerformance = status,
        }));
        return 0;
    }

    private sealed class M9ScopedLoadDirectory : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sailwind-m9-scoped-");
        public string Path => _root.FullName;
        public void Dispose()
        {
            if (_root.Exists && (_root.Attributes & FileAttributes.ReparsePoint) == 0) _root.Delete(recursive: true);
        }
    }
}
