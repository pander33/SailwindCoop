using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestShipyardPreviewPreventsDegradedHostHandover(string root)
    {
        var wire = new CapturingTransport();
        var cfg = new ServerConfig
        {
            WorldId = "shipyard-preview-degraded",
            Port = 0,
            RequireScopedAuthorityV1 = true,
            CheckpointIntervalSeconds = 3600,
        };
        string dir = Path.Combine(root, cfg.WorldId);
        using var host = new WorldServerHost(dir, wire, cfg);

        host.Database.Vessels.Clear();
        var ship = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
        var leaderKey = ScopedBegin(host, cfg, wire, 80, ship.RealPos, ship);
        ScopedSceneReady(host, leaderKey);
        ScopedSend(host, 80, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, leaderKey)));

        var mateKey = ScopedBegin(host, cfg, wire, 81, ship.RealPos + new Vector3(5, 0, 0), ship);
        ScopedSceneReady(host, mateKey);
        ScopedSend(host, 81, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, mateKey)));

        long now = host.ClockMs + 500L;
        host.Tick(now);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single();
        Assert(bubble.SimulatedBoatIndices.Count == 1 && bubble.SimulatedBoatIndices[0] == ship.BoatIndex,
            "expected exactly one simulated boat in bubble");
        uint leaderSid = host.Sessions.ById[80].NetId == bubble.LeaderNetId ? 80u : 81u;
        uint mateSid = leaderSid == 80u ? 81u : 80u;
        var leaderSess = host.Sessions.ById[leaderSid];
        var mateSess = host.Sessions.ById[mateSid];

        // Complete initial scoped lease so checkpoints are accepted under ScopedAuthorityV1.
        for (int i = 0; i < 10; i++)
        {
            now += 250L;
            host.Tick(now);
            if (ScopedSent(wire, leaderSid, ScopedAuthorityOp.LeasePrepare).Length > 0) break;
        }
        var prepareEnv = ScopedSent(wire, leaderSid, ScopedAuthorityOp.LeasePrepare).Last();
        Assert(ScopedAuthorityWire.TryLease(prepareEnv, out var lease), "expected initial scoped lease offer");
        ScopedSend(host, leaderSid, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease));
        Assert(host.CanPublishScopedVessel(leaderSess, ship.BoatIndex), "leader owns initial scoped lease");

        void SendTimeSync(uint sid, long t) =>
            ScopedSend(host, sid, new TimeSyncMsg { IsReply = false, ClientSendTick = t }, PeerExt.InteractiveChannel);

        void SendCheckpoint(long tick)
        {
            var cp = new BubbleCheckpointMsg
            {
                BubbleId = lease.Bubble,
                BubbleEpoch = lease.Epoch,
                Tick = tick,
                Vessels = new[]
                {
                    new VesselCheckpointDto
                    {
                        VesselId = ship.VesselId,
                        BoatIndex = ship.BoatIndex,
                        Generation = ship.Generation,
                        RealPos = ship.RealPos,
                        Rot = Quaternion.identity,
                    }
                }
            };
            ScopedSend(host, leaderSid, cp, PeerExt.BulkStateChannel, new[] { new ScopedPoseStamp(lease) });
        }

        // Establish both heartbeat and checkpoint cadences.
        now += 1000L;
        host.Tick(now);
        SendTimeSync(leaderSid, now);
        SendTimeSync(mateSid, now);
        SendCheckpoint(now);

        now += 1500L;
        host.Tick(now);
        SendTimeSync(leaderSid, now);
        SendTimeSync(mateSid, now);
        SendCheckpoint(now);
        Assert(leaderSess.BubbleCheckpointsApplied >= 2, "leader checkpoint cadence must be established");

        int freezesBefore = wire.Sent.Count(p => p.SessionId == leaderSid && p.Msg is VesselHandoverFreezeMsg);

        // Leader enters shipyard preview: stops sending BubbleCheckpointMsg (preview must not be persisted),
        // but keeps sending TimeSync (1s) and ShipyardPreviewWire keepalives (every 2s < 5s TTL) for 16s (> 6s CheckpointSilenceMs).
        for (int step = 0; step < 16; step++)
        {
            now += 1000L;
            host.Tick(now);
            SendTimeSync(leaderSid, now);
            SendTimeSync(mateSid, now);
            if (step % 2 == 0)
                ScopedSend(host, leaderSid, ShipyardPreviewWire.Encode(lease.Bubble, lease.Epoch, ship.BoatIndex), PeerExt.InteractiveChannel);
            host.Tick(now + 250L);
            Assert(!leaderSess.DegradedHost, "leader in shipyard preview must not be marked DegradedHost at step " + step);
            Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == leaderSess.NetId,
                "leader in shipyard preview must not lose leadership at step " + step);
        }

        int freezesAfter = wire.Sent.Count(p => p.SessionId == leaderSid && p.Msg is VesselHandoverFreezeMsg);
        Assert(freezesAfter == freezesBefore, "leader in shipyard preview must receive zero handover freezes");

        // Leader exits shipyard preview (BoatIndex = 0) and then stalls checkpoints while TimeSync continues:
        // must still be detected as DegradedHost after CheckpointSilenceMs (6000 ms) and replaced.
        now += 500L;
        host.Tick(now);
        ScopedSend(host, leaderSid, ShipyardPreviewWire.Encode(lease.Bubble, lease.Epoch, 0), PeerExt.InteractiveChannel);
        bool demotedAfterExit = false;
        for (int step = 0; step < 10; step++)
        {
            now += 1000L;
            host.Tick(now);
            SendTimeSync(leaderSid, now);
            SendTimeSync(mateSid, now);
            host.Tick(now + 250L);
            if (leaderSess.DegradedHost && host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == mateSess.NetId)
            {
                demotedAfterExit = true;
                break;
            }
        }
        Assert(demotedAfterExit, "leader who stalls checkpoints after exiting shipyard must still be marked DegradedHost and replaced");
    }

    private static void TestShipyardPreviewLivenessGuards(string root)
    {
        // 1. Complete silence (heartbeat loss) while in shipyard still demotes immediately after HeartbeatSilenceMs (5s).
        {
            var wire = new CapturingTransport();
            var cfg = new ServerConfig { WorldId = "shipyard-preview-hang", Port = 0, CheckpointIntervalSeconds = 3600 };
            using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
            host.Database.Vessels.Clear();
            var ship = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
            void JoinLegacy(uint sid, Vector3 pos)
            {
                var id = IdentityCrypto.GenerateIdentity();
                var p = host.Database.GetOrCreatePlayer(id.PlayerId, "Sailor " + sid, "npc:auto|s");
                p.HasCompletedInitialSpawn = true;
                p.SupportKind = SupportAnchorKind.Vessel;
                p.SupportVesselId = ship.VesselId;
                p.SupportBoatIndex = ship.BoatIndex;
                p.SupportPos = pos;
                ScopedHello(host, cfg, wire, sid, id, HelloExtClientFeatures.DeckHandoverFence, requiresScope: false);
                ScopedSend(host, sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
                var end = wire.Sent.Where(x => x.SessionId == sid).Select(x => x.Msg).OfType<JoinBootstrapEndMsg>().Single();
                ScopedSend(host, sid, new ClientBootstrapReadyMsg { SessionId = sid, AppliedBaselineTick = end.BaselineTick, SceneLoadOk = true });
                var last = wire.Sent.Where(x => x.SessionId == sid).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                ScopedSend(host, sid, new CatchUpAckMsg { SubscriptionId = last.SubscriptionId, LastSeq = last.Seq });
            }
            JoinLegacy(90, ship.RealPos);
            JoinLegacy(91, ship.RealPos + new Vector3(4, 0, 0));

            long now = host.ClockMs + 500L;
            host.Tick(now);
            var bubble = host.Clusterer.CurrentBubbles.Values.Single();
            Assert(bubble.SimulatedBoatIndices.Count == 1, "expected 1 boat in hang guard test");
            uint leaderSid = host.Sessions.ById[90].NetId == bubble.LeaderNetId ? 90u : 91u;
            uint mateSid = leaderSid == 90u ? 91u : 90u;
            var leaderSess = host.Sessions.ById[leaderSid];
            var mateSess = host.Sessions.ById[mateSid];

            // Establish heartbeat + checkpoint cadence.
            now += 1000L;
            host.Tick(now);
            ScopedSend(host, leaderSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
            ScopedSend(host, mateSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
            ScopedSend(host, leaderSid, new BubbleCheckpointMsg
            {
                BubbleId = bubble.BubbleId, BubbleEpoch = bubble.BubbleEpoch, Tick = now,
                Vessels = new[] { new VesselCheckpointDto { VesselId = ship.VesselId, BoatIndex = ship.BoatIndex, Generation = ship.Generation, RealPos = ship.RealPos, Rot = Quaternion.identity } }
            });
            now += 1500L;
            host.Tick(now);
            ScopedSend(host, leaderSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
            ScopedSend(host, mateSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
            ScopedSend(host, leaderSid, new BubbleCheckpointMsg
            {
                BubbleId = bubble.BubbleId, BubbleEpoch = bubble.BubbleEpoch, Tick = now,
                Vessels = new[] { new VesselCheckpointDto { VesselId = ship.VesselId, BoatIndex = ship.BoatIndex, Generation = ship.Generation, RealPos = ship.RealPos, Rot = Quaternion.identity } }
            });

            // Enter shipyard preview, then hang completely (no TimeSync, no preview refresh).
            ScopedSend(host, leaderSid, ShipyardPreviewWire.Encode(bubble.BubbleId, bubble.BubbleEpoch, ship.BoatIndex), PeerExt.InteractiveChannel);
            bool replacedOnHang = false;
            for (int step = 0; step < 8; step++)
            {
                now += 1000L;
                host.Tick(now);
                ScopedSend(host, mateSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
                host.Tick(now + 250L);
                if (leaderSess.DegradedHost && host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == mateSess.NetId)
                {
                    replacedOnHang = true;
                    break;
                }
            }
            Assert(replacedOnHang, "a leader who hangs in shipyard (loses TimeSync heartbeat) must still be replaced");
        }

        // 2. Two-boat bubble: shipyard preview on boat 1 does NOT excuse missing checkpoints for boat 2.
        {
            var wire = new CapturingTransport();
            var cfg = new ServerConfig { WorldId = "shipyard-preview-multiboat", Port = 0, CheckpointIntervalSeconds = 3600 };
            using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
            host.Database.Vessels.Clear();
            var ship1 = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
            var ship2 = host.Database.AddStarterVessel(102, new Vector3(30, 0, 10));
            void JoinLegacy(uint sid, Vector3 pos)
            {
                var id = IdentityCrypto.GenerateIdentity();
                var p = host.Database.GetOrCreatePlayer(id.PlayerId, "Sailor " + sid, "npc:auto|s");
                p.HasCompletedInitialSpawn = true;
                p.SupportKind = SupportAnchorKind.Vessel;
                p.SupportVesselId = ship1.VesselId;
                p.SupportBoatIndex = ship1.BoatIndex;
                p.SupportPos = pos;
                ScopedHello(host, cfg, wire, sid, id, HelloExtClientFeatures.DeckHandoverFence, requiresScope: false);
                ScopedSend(host, sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
                var end = wire.Sent.Where(x => x.SessionId == sid).Select(x => x.Msg).OfType<JoinBootstrapEndMsg>().Single();
                ScopedSend(host, sid, new ClientBootstrapReadyMsg { SessionId = sid, AppliedBaselineTick = end.BaselineTick, SceneLoadOk = true });
                var last = wire.Sent.Where(x => x.SessionId == sid).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                ScopedSend(host, sid, new CatchUpAckMsg { SubscriptionId = last.SubscriptionId, LastSeq = last.Seq });
            }
            JoinLegacy(92, ship1.RealPos);
            JoinLegacy(93, ship1.RealPos + new Vector3(4, 0, 0));

            long now = host.ClockMs + 500L;
            host.Tick(now);
            var bubble = host.Clusterer.CurrentBubbles.Values.Single();
            Assert(bubble.SimulatedBoatIndices.Count == 2, "both boats must be simulated in the same bubble");
            uint leaderSid = host.Sessions.ById[92].NetId == bubble.LeaderNetId ? 92u : 93u;
            uint mateSid = leaderSid == 92u ? 93u : 92u;
            var leaderSess = host.Sessions.ById[leaderSid];
            var mateSess = host.Sessions.ById[mateSid];

            for (int k = 0; k < 2; k++)
            {
                now += 1500L;
                host.Tick(now);
                ScopedSend(host, leaderSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
                ScopedSend(host, mateSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
                ScopedSend(host, leaderSid, new BubbleCheckpointMsg
                {
                    BubbleId = bubble.BubbleId, BubbleEpoch = bubble.BubbleEpoch, Tick = now,
                    Vessels = new[]
                    {
                        new VesselCheckpointDto { VesselId = ship1.VesselId, BoatIndex = ship1.BoatIndex, Generation = ship1.Generation, RealPos = ship1.RealPos, Rot = Quaternion.identity },
                        new VesselCheckpointDto { VesselId = ship2.VesselId, BoatIndex = ship2.BoatIndex, Generation = ship2.Generation, RealPos = ship2.RealPos, Rot = Quaternion.identity },
                    }
                });
            }

            // Refresh preview on ship1 only, send NO checkpoints at all (ship2 is missing): must still demote.
            bool replacedOnMissingOtherBoat = false;
            for (int step = 0; step < 9; step++)
            {
                now += 1000L;
                host.Tick(now);
                ScopedSend(host, leaderSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
                ScopedSend(host, mateSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
                ScopedSend(host, leaderSid, ShipyardPreviewWire.Encode(bubble.BubbleId, bubble.BubbleEpoch, ship1.BoatIndex), PeerExt.InteractiveChannel);
                host.Tick(now + 250L);
                if (leaderSess.DegradedHost && host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == mateSess.NetId)
                {
                    replacedOnMissingOtherBoat = true;
                    break;
                }
            }
            Assert(replacedOnMissingOtherBoat, "shipyard preview on boat 1 must not excuse missing checkpoints for boat 2");
        }

        // 3. Preview TTL expiry without checkpoints (while TimeSync continues) still demotes leader after TTL + CheckpointSilenceMs.
        {
            var wire = new CapturingTransport();
            var cfg = new ServerConfig { WorldId = "shipyard-preview-ttl", Port = 0, CheckpointIntervalSeconds = 3600 };
            using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
            host.Database.Vessels.Clear();
            var ship = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
            void JoinLegacy(uint sid, Vector3 pos)
            {
                var id = IdentityCrypto.GenerateIdentity();
                var p = host.Database.GetOrCreatePlayer(id.PlayerId, "Sailor " + sid, "npc:auto|s");
                p.HasCompletedInitialSpawn = true;
                p.SupportKind = SupportAnchorKind.Vessel;
                p.SupportVesselId = ship.VesselId;
                p.SupportBoatIndex = ship.BoatIndex;
                p.SupportPos = pos;
                ScopedHello(host, cfg, wire, sid, id, HelloExtClientFeatures.DeckHandoverFence, requiresScope: false);
                ScopedSend(host, sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
                var end = wire.Sent.Where(x => x.SessionId == sid).Select(x => x.Msg).OfType<JoinBootstrapEndMsg>().Single();
                ScopedSend(host, sid, new ClientBootstrapReadyMsg { SessionId = sid, AppliedBaselineTick = end.BaselineTick, SceneLoadOk = true });
                var last = wire.Sent.Where(x => x.SessionId == sid).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                ScopedSend(host, sid, new CatchUpAckMsg { SubscriptionId = last.SubscriptionId, LastSeq = last.Seq });
            }
            JoinLegacy(94, ship.RealPos);
            JoinLegacy(95, ship.RealPos + new Vector3(4, 0, 0));

            long now = host.ClockMs + 500L;
            host.Tick(now);
            var bubble = host.Clusterer.CurrentBubbles.Values.Single();
            uint leaderSid = host.Sessions.ById[94].NetId == bubble.LeaderNetId ? 94u : 95u;
            uint mateSid = leaderSid == 94u ? 95u : 94u;
            var leaderSess = host.Sessions.ById[leaderSid];
            var mateSess = host.Sessions.ById[mateSid];

            for (int k = 0; k < 2; k++)
            {
                now += 1500L;
                host.Tick(now);
                ScopedSend(host, leaderSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
                ScopedSend(host, mateSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
                ScopedSend(host, leaderSid, new BubbleCheckpointMsg
                {
                    BubbleId = bubble.BubbleId, BubbleEpoch = bubble.BubbleEpoch, Tick = now,
                    Vessels = new[] { new VesselCheckpointDto { VesselId = ship.VesselId, BoatIndex = ship.BoatIndex, Generation = ship.Generation, RealPos = ship.RealPos, Rot = Quaternion.identity } }
                });
            }

            // Send one preview frame and never refresh it; keep TimeSync alive, send no checkpoints.
            ScopedSend(host, leaderSid, ShipyardPreviewWire.Encode(bubble.BubbleId, bubble.BubbleEpoch, ship.BoatIndex), PeerExt.InteractiveChannel);
            bool replacedAfterTtl = false;
            for (int step = 0; step < 15; step++)
            {
                now += 1000L;
                host.Tick(now);
                ScopedSend(host, leaderSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
                ScopedSend(host, mateSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
                host.Tick(now + 250L);
                if (leaderSess.DegradedHost && host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == mateSess.NetId)
                {
                    replacedAfterTtl = true;
                    break;
                }
            }
            Assert(replacedAfterTtl, "unrenewed shipyard preview lease must expire and allow DegradedHost replacement");
        }
    }

    private static void TestShipyardPreviewDefersScoreOnlyLeaderSwitch()
    {
        var clusterer = new BubbleClusterer();
        var vessels = new[] { new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 101 } };
        ClusterPlayerInput Player(uint id, float rtt, bool inYard = false) =>
            new ClusterPlayerInput { NetId = id, PlayerId = Guid.NewGuid(), RttP95Ms = rtt, InShipyardPreview = inYard };
        uint Lead(long now, params ClusterPlayerInput[] players) =>
            clusterer.Step(now, players, vessels).Bubbles.Single().LeaderNetId;

        var a = Player(2, 20);
        var b = Player(3, 30);
        Assert(Lead(0, a, b) == 2, "A leads initially");

        // 1. Leader A enters shipyard preview and has worse RTT: score-only switch is deferred past LeaderChallengeHoldMs.
        a.RttP95Ms = 400;
        a.InShipyardPreview = true;
        long hold = BubbleClusterer.LeaderChallengeHoldMs;
        Assert(Lead(1000, a, b) == 2 && Lead(1000 + hold + 10000, a, b) == 2,
            "score-only challenge must not demote a healthy leader while in shipyard preview");

        // 2. Genuine degradation while in shipyard preview still fails over immediately.
        a.DegradedHost = true;
        Assert(Lead(1000 + hold + 11000, a, b) == 3,
            "a genuinely degraded leader must still be replaced immediately even in shipyard preview");

        // 3. Follower A is in shipyard preview with better RTT: score-only challenge must not pull leadership onto A.
        a.DegradedHost = false;
        a.RttP95Ms = 20;
        b.RttP95Ms = 400;
        long t2 = 1000 + hold + 12000;
        Assert(Lead(t2, a, b) == 3 && Lead(t2 + hold + 10000, a, b) == 3,
            "score-only challenge must not promote a follower while they are in shipyard preview");

        // 4. Once A exits shipyard preview, normal LeaderChallengeHoldMs applies and switches to A.
        a.InShipyardPreview = false;
        long t3 = t2 + hold + 11000;
        Assert(Lead(t3, a, b) == 3 && Lead(t3 + hold, a, b) == 2,
            "after exiting shipyard preview, normal score-only leader challenge resumes");

        // 5. 3-player non-starvation: laggy leader A (not in preview), best-RTT follower B (in preview),
        //    and healthy follower C (not in preview). C must win after LeaderChallengeHoldMs instead of starving.
        var c = Player(4, 30, inYard: false);
        a.RttP95Ms = 400;
        a.InShipyardPreview = false;
        b.RttP95Ms = 20;
        b.InShipyardPreview = true;
        long t4 = t3 + hold + 1000;
        Assert(Lead(t4, a, b, c) == 2 && Lead(t4 + hold - 250, a, b, c) == 2,
            "before LeaderChallengeHoldMs, laggy leader A holds while C challenges");
        Assert(Lead(t4 + hold, a, b, c) == 4,
            "healthy non-preview 3rd player C must win after LeaderChallengeHoldMs even when best-RTT B is in shipyard preview");

        // 6. While leader C IS in shipyard preview, neither A nor B steals leadership on score-only,
        //    but DegradedHost on C still fails over immediately.
        c.RttP95Ms = 400;
        c.InShipyardPreview = true;
        a.RttP95Ms = 20;
        a.InShipyardPreview = false;
        b.InShipyardPreview = false;
        long t5 = t4 + hold + 1000;
        Assert(Lead(t5, a, b, c) == 4 && Lead(t5 + hold + 10000, a, b, c) == 4,
            "score-only challenge must not steal leadership from a 3-player leader who is in shipyard preview");
        c.DegradedHost = true;
        Assert(Lead(t5 + hold + 11000, a, b, c) != 4,
            "degraded leader in shipyard preview must still fail over immediately in a 3-player bubble");
    }

    private static void TestShipyardPreviewSurvivesScopedEpochTurnover(string root)
    {
        var wire = new CapturingTransport();
        var cfg = new ServerConfig
        {
            WorldId = "shipyard-preview-scoped-epoch",
            Port = 0,
            RequireScopedAuthorityV1 = true,
            CheckpointIntervalSeconds = 3600,
        };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Database.Vessels.Clear();
        var ship = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));

        // 1. Leader joins solo and acquires initial scoped lease.
        var leaderKey = ScopedBegin(host, cfg, wire, 85, ship.RealPos, ship);
        ScopedSceneReady(host, leaderKey);
        ScopedSend(host, 85, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, leaderKey)));

        long now = host.ClockMs + 500L;
        for (int i = 0; i < 10; i++)
        {
            now += 250L;
            host.Tick(now);
            if (ScopedSent(wire, 85, ScopedAuthorityOp.LeasePrepare).Length > 0) break;
        }
        var leaderSess = host.Sessions.ById[85];
        Assert(ScopedAuthorityWire.TryLease(ScopedSent(wire, 85, ScopedAuthorityOp.LeasePrepare).Last(), out var lease1),
            "initial lease prepare");
        ScopedSend(host, 85, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease1));
        Assert(host.CanPublishScopedVessel(leaderSess, ship.BoatIndex), "leader owns initial lease");

        // Establish heartbeat + checkpoint cadence, then enter shipyard preview.
        for (int k = 0; k < 2; k++)
        {
            now += 1500L;
            host.Tick(now);
            ScopedSend(host, 85, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
            ScopedSend(host, 85, new BubbleCheckpointMsg
            {
                BubbleId = lease1.Bubble, BubbleEpoch = lease1.Epoch, Tick = now,
                Vessels = new[] { new VesselCheckpointDto { VesselId = ship.VesselId, BoatIndex = ship.BoatIndex, Generation = ship.Generation, RealPos = ship.RealPos, Rot = Quaternion.identity } }
            }, PeerExt.BulkStateChannel, new[] { new ScopedPoseStamp(lease1) });
        }
        ScopedSend(host, 85, ShipyardPreviewWire.Encode(lease1.Bubble, lease1.Epoch, ship.BoatIndex), PeerExt.InteractiveChannel);

        // 2. Crewmate joins the same bubble -> BubbleEpoch and vessel lease stay intact without freezing.
        var mateKey = ScopedBegin(host, cfg, wire, 86, ship.RealPos + new Vector3(6, 0, 0), ship);
        ScopedSceneReady(host, mateKey);
        ScopedSend(host, 86, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, mateKey)));
        now += 500L;
        host.Tick(now);

        var bubble = host.Clusterer.CurrentBubbles.Values.Single();
        Assert(bubble.LeaderNetId == leaderSess.NetId && bubble.BubbleEpoch == lease1.Epoch &&
            host.CanPublishScopedVessel(leaderSess, ship.BoatIndex) &&
            !wire.Sent.Any(p => p.SessionId == 85 && p.Msg is VesselHandoverFreezeMsg),
            "crewmate join keeps BubbleEpoch and the leader's shipyard lease without freezing");

        // 3. A real same-leader route turnover still self-freezes and preserves shipyard preview across re-lease.
        ForceSameLeaderNewRoute(host, leaderSess);
        bubble = host.Clusterer.CurrentBubbles.Values.Single();
        Assert(bubble.LeaderNetId == leaderSess.NetId && bubble.BubbleEpoch > lease1.Epoch,
            "route turnover advances BubbleEpoch without replacing the leader");
        var selfFreeze = wire.Sent.Where(p => p.SessionId == 85).Select(p => p.Msg).OfType<VesselHandoverFreezeMsg>().Last();
        Assert(selfFreeze.NewLeaderNetId == leaderSess.NetId && selfFreeze.NewEpoch == bubble.BubbleEpoch,
            "scoped epoch turnover sends same-leader self-freeze");

        // Leader preserves preview, replies with committed Final + LeaseReady + refreshed ShipyardPreviewWire.
        ScopedSend(host, 85, new VesselHandoverSnapshotMsg
        {
            HandoverId = selfFreeze.HandoverId, NewEpoch = selfFreeze.NewEpoch,
            BoatIndex = ship.BoatIndex, Generation = ship.Generation, Tick = now + 100L,
            RealPos = ship.RealPos, Rot = Quaternion.identity,
        });
        Assert(ScopedAuthorityWire.TryLease(ScopedSent(wire, 85, ScopedAuthorityOp.LeasePrepare).Last(), out var lease2) &&
            lease2.Epoch == bubble.BubbleEpoch, "new epoch lease prepare");
        ScopedSend(host, 85, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease2));
        ScopedSend(host, 85, ShipyardPreviewWire.Encode(lease2.Bubble, lease2.Epoch, ship.BoatIndex), PeerExt.InteractiveChannel);
        Assert(host.CanPublishScopedVessel(leaderSess, ship.BoatIndex), "leader reacquires scoped lease in new epoch");

        // Stay in shipyard preview for 10s with crewmate present: zero DegradedHost, zero extra freezes.
        int freezesAfterReacquire = wire.Sent.Count(p => p.SessionId == 85 && p.Msg is VesselHandoverFreezeMsg);
        for (int step = 0; step < 10; step++)
        {
            now += 1000L;
            host.Tick(now);
            ScopedSend(host, 85, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
            ScopedSend(host, 86, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
            if (step % 2 == 0)
                ScopedSend(host, 85, ShipyardPreviewWire.Encode(lease2.Bubble, lease2.Epoch, ship.BoatIndex), PeerExt.InteractiveChannel);
            host.Tick(now + 250L);
            Assert(!leaderSess.DegradedHost && host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == leaderSess.NetId,
                "leader must remain healthy in shipyard after scoped epoch re-lease at step " + step);
        }
        Assert(wire.Sent.Count(p => p.SessionId == 85 && p.Msg is VesselHandoverFreezeMsg) == freezesAfterReacquire,
            "no further freezes during shipyard preview after scoped re-lease");
    }

    private static void TestShipyardPreviewAntiSpoofAndCleanup(string root)
    {
        var wire = new CapturingTransport();
        var cfg = new ServerConfig
        {
            WorldId = "shipyard-preview-antispoof",
            Port = 0,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SharedCrewWalletDefault = false,
            RequireScopedAuthorityV1 = true,
            CheckpointIntervalSeconds = 3600,
        };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        Assert(!host.Config.IsSingleCrewMode, "anti-spoof test requires multi-crew mode");
        host.Database.Vessels.Clear();

        var crewA = Guid.NewGuid();
        var crewB = Guid.NewGuid();
        var ship1 = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
        ship1.OwnerCrewId = crewA;
        var storedShip = host.Database.AddStarterVessel(102, new Vector3(15, 0, 10));
        storedShip.OwnerCrewId = crewA;
        storedShip.IsStored = true;
        var ship2 = host.Database.AddStarterVessel(103, new Vector3(5000, 0, 10));
        ship2.OwnerCrewId = crewB;

        var ownerKey = ScopedBegin(host, cfg, wire, 120, ship1.RealPos, ship1, prepare: pr =>
        {
            pr.CrewId = crewA;
            ship1.OriginalOwnerPlayerId = pr.PlayerId;
            ship1.PrivateControls = true;
        });
        ScopedSceneReady(host, ownerKey);
        ScopedSend(host, 120, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, ownerKey)));

        var mateKey = ScopedBegin(host, cfg, wire, 121, ship1.RealPos + new Vector3(4, 0, 0), ship1, prepare: pr =>
        {
            pr.CrewId = crewA;
        });
        ScopedSceneReady(host, mateKey);
        ScopedSend(host, 121, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, mateKey)));

        var outsiderNearKey = ScopedBegin(host, cfg, wire, 122, ship1.RealPos + new Vector3(8, 0, 0), ship1, prepare: pr =>
        {
            pr.CrewId = crewB;
        });
        ScopedSceneReady(host, outsiderNearKey);
        ScopedSend(host, 122, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, outsiderNearKey)));

        var outsiderFarKey = ScopedBegin(host, cfg, wire, 123, ship2.RealPos, ship2, prepare: pr =>
        {
            pr.CrewId = crewB;
        });
        ScopedSceneReady(host, outsiderFarKey);
        ScopedSend(host, 123, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, outsiderFarKey)));

        long now = host.ClockMs + 500L;
        host.Tick(now);
        Assert(host.Clusterer.CurrentBubbles.Count == 2, "expected 2 distinct bubbles for anti-spoof test");

        var ownerSess = host.Sessions.ById[120];
        var mateSess = host.Sessions.ById[121];
        var outsiderNearSess = host.Sessions.ById[122];
        var outsiderFarSess = host.Sessions.ById[123];
        var bubble1 = host.Clusterer.CurrentBubbles[ownerSess.Routing.BubbleId];
        Assert(bubble1.BubbleId != outsiderFarSess.Routing.BubbleId, "far player must be in a separate bubble");

        // 1. Cross-bubble / non-member spoof against bubble1/ship1 must be ignored.
        ScopedSend(host, 123, ShipyardPreviewWire.Encode(bubble1.BubbleId, bubble1.BubbleEpoch, ship1.BoatIndex), PeerExt.InteractiveChannel);
        Assert(outsiderFarSess.ShipyardPreviewBoatIndex == 0, "non-member from another bubble cannot claim preview on bubble1");

        // 2. Boat belonging to another bubble must be ignored.
        ScopedSend(host, 120, ShipyardPreviewWire.Encode(bubble1.BubbleId, bubble1.BubbleEpoch, ship2.BoatIndex), PeerExt.InteractiveChannel);
        Assert(ownerSess.ShipyardPreviewBoatIndex == 0, "cannot claim preview on a boat outside the bubble");

        // 3. Stored boat must be ignored.
        ScopedSend(host, 120, ShipyardPreviewWire.Encode(bubble1.BubbleId, bubble1.BubbleEpoch, storedShip.BoatIndex), PeerExt.InteractiveChannel);
        Assert(ownerSess.ShipyardPreviewBoatIndex == 0, "cannot claim preview on a stored boat");

        // 4. Unauthorized crew in the same bubble must be ignored.
        ScopedSend(host, 122, ShipyardPreviewWire.Encode(bubble1.BubbleId, bubble1.BubbleEpoch, ship1.BoatIndex), PeerExt.InteractiveChannel);
        Assert(outsiderNearSess.ShipyardPreviewBoatIndex == 0, "other crew member in same bubble cannot claim preview on Crew A boat");

        // 5. Same crew but PrivateControls disallowed must be ignored.
        ScopedSend(host, 121, ShipyardPreviewWire.Encode(bubble1.BubbleId, bubble1.BubbleEpoch, ship1.BoatIndex), PeerExt.InteractiveChannel);
        Assert(mateSess.ShipyardPreviewBoatIndex == 0, "crewmate disallowed by PrivateControls cannot claim preview");

        // 6. Authorized owner succeeds.
        ScopedSend(host, 120, ShipyardPreviewWire.Encode(bubble1.BubbleId, bubble1.BubbleEpoch, ship1.BoatIndex), PeerExt.InteractiveChannel);
        Assert(ownerSess.ShipyardPreviewBoatIndex == ship1.BoatIndex, "authorized owner must be allowed to set shipyard preview");

        // 7. Dropping out of Playing stage actively clears preview state on next clustering step.
        ownerSess.Stage = PeerJoinStage.WaitingCatchUpAck;
        now += 500L;
        host.Tick(now);
        Assert(ownerSess.ShipyardPreviewBoatIndex == 0, "leaving Playing stage must actively clear shipyard preview");

        // 8. Re-entering preview then disconnecting actively clears preview state.
        ownerSess.Stage = PeerJoinStage.Playing;
        now += 500L;
        host.Tick(now);
        var updatedBubble1 = host.Clusterer.CurrentBubbles[ownerSess.Routing.BubbleId];
        ScopedSend(host, 120, ShipyardPreviewWire.Encode(updatedBubble1.BubbleId, updatedBubble1.BubbleEpoch, ship1.BoatIndex), PeerExt.InteractiveChannel);
        Assert(ownerSess.ShipyardPreviewBoatIndex == ship1.BoatIndex, "preview should be active before disconnect");
        host.OnPeerDisconnected(120, "test-disconnect");
        Assert(ownerSess.ShipyardPreviewBoatIndex == 0, "disconnect must actively clear shipyard preview");
    }

    private static void TestShipyardPreviewConfirmOrderGenBump(string root)
    {
        var wire = new CapturingTransport();
        var cfg = new ServerConfig
        {
            WorldId = "shipyard-preview-confirm-order",
            Port = 0,
            RequireScopedAuthorityV1 = true,
            AtomicNativeShipyard = false,
            CheckpointIntervalSeconds = 3600,
        };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Database.Vessels.Clear();
        var ship = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));

        var leaderKey = ScopedBegin(host, cfg, wire, 130, ship.RealPos, ship);
        ScopedSceneReady(host, leaderKey);
        ScopedSend(host, 130, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, leaderKey)));

        var mateKey = ScopedBegin(host, cfg, wire, 131, ship.RealPos + new Vector3(5, 0, 0), ship);
        ScopedSceneReady(host, mateKey);
        ScopedSend(host, 131, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, mateKey)));

        long now = host.ClockMs + 500L;
        host.Tick(now);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single();
        uint leaderSid = host.Sessions.ById[130].NetId == bubble.LeaderNetId ? 130u : 131u;
        uint mateSid = leaderSid == 130u ? 131u : 130u;
        var leaderSess = host.Sessions.ById[leaderSid];

        for (int i = 0; i < 10; i++)
        {
            now += 250L;
            host.Tick(now);
            if (ScopedSent(wire, leaderSid, ScopedAuthorityOp.LeasePrepare).Length > 0) break;
        }
        Assert(ScopedAuthorityWire.TryLease(ScopedSent(wire, leaderSid, ScopedAuthorityOp.LeasePrepare).Last(), out var lease1),
            "initial lease prepare");
        ScopedSend(host, leaderSid, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease1));
        Assert(host.CanPublishScopedVessel(leaderSess, ship.BoatIndex), "leader owns initial scoped lease");

        // Establish heartbeat + checkpoint cadence, then enter shipyard preview.
        for (int k = 0; k < 2; k++)
        {
            now += 1500L;
            host.Tick(now);
            ScopedSend(host, leaderSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
            ScopedSend(host, mateSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
            ScopedSend(host, leaderSid, new BubbleCheckpointMsg
            {
                BubbleId = lease1.Bubble, BubbleEpoch = lease1.Epoch, Tick = now,
                Vessels = new[] { new VesselCheckpointDto { VesselId = ship.VesselId, BoatIndex = ship.BoatIndex, Generation = ship.Generation, RealPos = ship.RealPos, Rot = Quaternion.identity } }
            }, PeerExt.BulkStateChannel, new[] { new ScopedPoseStamp(lease1) });
        }
        ScopedSend(host, leaderSid, ShipyardPreviewWire.Encode(lease1.Bubble, lease1.Epoch, ship.BoatIndex), PeerExt.InteractiveChannel);

        // Leader clicks Confirm Order while staying in shipyard preview -> sends RefitStateMsg bumping Generation.
        uint nextGen = ship.Generation + 1u;
        ScopedSend(host, leaderSid, new RefitStateMsg
        {
            BoatIndex = ship.BoatIndex,
            Generation = nextGen,
            Outcome = RefitOutcome.Applied,
            Parts = new[] { 1 },
            CustomColors = new[] { 1, 2, 3, 4, 5 },
            Sails = Array.Empty<NetSailConfiguration>(),
        }, PeerExt.InteractiveChannel);
        Assert(ship.Generation == nextGen, "RefitStateMsg must advance vessel generation on server");

        // Under ScopedAuthorityV1, bumping generation retires the old generation-1 lease and opens a
        // same-leader scoped handover that issues a fresh LeasePrepare for generation 2 (without requiring
        // an old-generation Freeze because no source owns generation 2 yet).
        ScopedLease? lease2Opt = null;
        for (int i = 0; i < 12 && !lease2Opt.HasValue; i++)
        {
            now += 250L;
            host.Tick(now);
            foreach (var env in ScopedSent(wire, leaderSid, ScopedAuthorityOp.LeasePrepare))
            {
                if (ScopedAuthorityWire.TryLease(env, out var offer) &&
                    offer.Boat == ship.BoatIndex && offer.Generation == nextGen)
                {
                    lease2Opt = offer;
                    break;
                }
            }
        }
        Assert(lease2Opt.HasValue, "generation bump under ScopedAuthorityV1 must issue same-leader LeasePrepare for gen+1");
        var lease2 = lease2Opt.Value;
        Assert(host.Handovers.HasActiveHandover(ship.BoatIndex), "boat must be in active handover awaiting LeaseReady for gen+1");

        // Leader preserves preview, replies with LeaseReady + refreshed preview keepalive.
        ScopedSend(host, leaderSid, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease2));
        ScopedSend(host, leaderSid, ShipyardPreviewWire.Encode(lease2.Bubble, lease2.Epoch, ship.BoatIndex), PeerExt.InteractiveChannel);
        Assert(host.CanPublishScopedVessel(leaderSess, ship.BoatIndex), "leader must reacquire scoped lease at new generation");

        // Remain in shipyard preview for 10s after confirm: zero DegradedHost, zero extra freezes.
        int freezesAfterReacquire = wire.Sent.Count(p => p.SessionId == leaderSid && p.Msg is VesselHandoverFreezeMsg);
        for (int step = 0; step < 10; step++)
        {
            now += 1000L;
            host.Tick(now);
            ScopedSend(host, leaderSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
            ScopedSend(host, mateSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
            if (step % 2 == 0)
                ScopedSend(host, leaderSid, ShipyardPreviewWire.Encode(lease2.Bubble, lease2.Epoch, ship.BoatIndex), PeerExt.InteractiveChannel);
            host.Tick(now + 250L);
            Assert(!leaderSess.DegradedHost && host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == leaderSess.NetId,
                "leader staying in shipyard after Confirm Order must remain healthy at step " + step);
        }
        Assert(wire.Sent.Count(p => p.SessionId == leaderSid && p.Msg is VesselHandoverFreezeMsg) == freezesAfterReacquire,
            "no extra freezes after Confirm Order re-lease while staying in shipyard preview");
    }

    private static void TestShipyardPreviewTwoBoatHandoverThenStall(string root)
    {
        var wire = new CapturingTransport();
        var cfg = new ServerConfig
        {
            WorldId = "shipyard-preview-2boat-handover-stall",
            Port = 0,
            RequireScopedAuthorityV1 = true,
            AtomicNativeShipyard = false,
            HandoverTimeoutMs = 10000,
            CheckpointIntervalSeconds = 3600,
        };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Database.Vessels.Clear();
        var ship1 = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
        var ship2 = host.Database.AddStarterVessel(102, new Vector3(30, 0, 10));

        var leaderKey = ScopedBegin(host, cfg, wire, 140, ship1.RealPos, ship1);
        ScopedSceneReady(host, leaderKey);
        ScopedSend(host, 140, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, leaderKey)));

        var mateKey = ScopedBegin(host, cfg, wire, 141, ship1.RealPos + new Vector3(5, 0, 0), ship1);
        ScopedSceneReady(host, mateKey);
        ScopedSend(host, 141, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, mateKey)));

        long now = host.ClockMs + 500L;
        host.Tick(now);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single();
        Assert(bubble.SimulatedBoatIndices.Count == 2, "expected 2 simulated boats in bubble");
        uint leaderSid = host.Sessions.ById[140].NetId == bubble.LeaderNetId ? 140u : 141u;
        uint mateSid = leaderSid == 140u ? 141u : 140u;
        var leaderSess = host.Sessions.ById[leaderSid];
        var mateSess = host.Sessions.ById[mateSid];

        // Complete initial scoped leases for both ship1 and ship2.
        ScopedLease lease1 = default, lease2 = default;
        bool has1 = false, has2 = false;
        for (int i = 0; i < 12 && (!has1 || !has2); i++)
        {
            now += 250L;
            host.Tick(now);
            foreach (var env in ScopedSent(wire, leaderSid, ScopedAuthorityOp.LeasePrepare))
            {
                if (!ScopedAuthorityWire.TryLease(env, out var offer)) continue;
                if (offer.Boat == ship1.BoatIndex && !has1) { lease1 = offer; has1 = true; }
                if (offer.Boat == ship2.BoatIndex && !has2) { lease2 = offer; has2 = true; }
            }
        }
        Assert(has1 && has2, "expected initial scoped lease offers for both boats");
        ScopedSend(host, leaderSid, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease1));
        ScopedSend(host, leaderSid, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease2));
        Assert(host.CanPublishScopedVessel(leaderSess, ship1.BoatIndex) &&
               host.CanPublishScopedVessel(leaderSess, ship2.BoatIndex),
            "leader must own initial scoped leases for both boats");

        // Establish heartbeat + checkpoint cadence for both boats.
        for (int k = 0; k < 2; k++)
        {
            now += 1500L;
            host.Tick(now);
            ScopedSend(host, leaderSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
            ScopedSend(host, mateSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
            ScopedSend(host, leaderSid, new BubbleCheckpointMsg
            {
                BubbleId = lease1.Bubble, BubbleEpoch = lease1.Epoch, Tick = now,
                Vessels = new[]
                {
                    new VesselCheckpointDto { VesselId = ship1.VesselId, BoatIndex = ship1.BoatIndex, Generation = ship1.Generation, RealPos = ship1.RealPos, Rot = Quaternion.identity },
                    new VesselCheckpointDto { VesselId = ship2.VesselId, BoatIndex = ship2.BoatIndex, Generation = ship2.Generation, RealPos = ship2.RealPos, Rot = Quaternion.identity },
                }
            }, PeerExt.BulkStateChannel, new[] { new ScopedPoseStamp(lease1), new ScopedPoseStamp(lease2) });
        }

        // Boat 1 enters shipyard preview; boat 2 enters an active scoped handover (via generation bump).
        ScopedSend(host, leaderSid, ShipyardPreviewWire.Encode(lease1.Bubble, lease1.Epoch, ship1.BoatIndex), PeerExt.InteractiveChannel);
        uint ship2NextGen = ship2.Generation + 1u;
        ScopedSend(host, leaderSid, new RefitStateMsg
        {
            BoatIndex = ship2.BoatIndex,
            Generation = ship2NextGen,
            Outcome = RefitOutcome.Applied,
            Parts = new[] { 1 },
            Sails = Array.Empty<NetSailConfiguration>(),
        }, PeerExt.InteractiveChannel);
        ScopedLease? lease2New = null;
        for (int i = 0; i < 12 && !lease2New.HasValue; i++)
        {
            now += 250L;
            host.Tick(now);
            foreach (var env in ScopedSent(wire, leaderSid, ScopedAuthorityOp.LeasePrepare))
            {
                if (ScopedAuthorityWire.TryLease(env, out var offer) &&
                    offer.Boat == ship2.BoatIndex && offer.Generation == ship2NextGen)
                {
                    lease2New = offer;
                    break;
                }
            }
        }
        Assert(lease2New.HasValue && host.Handovers.HasActiveHandover(ship2.BoatIndex) && !host.Handovers.HasActiveHandover(ship1.BoatIndex),
            "boat 2 must be in active handover with LeasePrepare while boat 1 stays in shipyard preview");

        // While boat 1 is in preview and boat 2 is in active handover, leader is NOT marked DegradedHost
        // for 7s (> 6s CheckpointSilenceMs), because NoteCheckpointSuspended keeps cadence armed without debt.
        for (int step = 0; step < 7; step++)
        {
            now += 1000L;
            host.Tick(now);
            ScopedSend(host, leaderSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
            ScopedSend(host, mateSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
            if (step % 2 == 0)
                ScopedSend(host, leaderSid, ShipyardPreviewWire.Encode(lease1.Bubble, lease1.Epoch, ship1.BoatIndex), PeerExt.InteractiveChannel);
            host.Tick(now + 250L);
            Assert(!leaderSess.DegradedHost,
                "leader must not be marked DegradedHost while boat 1 is in preview and boat 2 is in active handover (step " + step + ")");
        }

        // Complete boat 2's handover so boat 2 once again expects checkpoints.
        ScopedSend(host, leaderSid, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease2New.Value));
        Assert(!host.Handovers.HasActiveHandover(ship2.BoatIndex) && host.CanPublishScopedVessel(leaderSess, ship2.BoatIndex),
            "boat 2 handover must be complete");

        // Now stall checkpoints for boat 2 while keeping TimeSync + boat 1 shipyard preview alive:
        // LeaderLinkMeasurements must resume stall detection and replace the leader after CheckpointSilenceMs.
        bool demotedAfterBoat2Stall = false;
        for (int step = 0; step < 9; step++)
        {
            now += 1000L;
            host.Tick(now);
            ScopedSend(host, leaderSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
            ScopedSend(host, mateSid, new TimeSyncMsg { ClientSendTick = now }, PeerExt.InteractiveChannel);
            if (step % 2 == 0)
                ScopedSend(host, leaderSid, ShipyardPreviewWire.Encode(lease1.Bubble, lease1.Epoch, ship1.BoatIndex), PeerExt.InteractiveChannel);
            host.Tick(now + 250L);
            if (leaderSess.DegradedHost && host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == mateSess.NetId)
            {
                demotedAfterBoat2Stall = true;
                break;
            }
        }
        Assert(demotedAfterBoat2Stall,
            "after boat 2 completes handover, stalling boat 2 checkpoints while boat 1 stays in preview must trigger DegradedHost replacement");
    }
}
