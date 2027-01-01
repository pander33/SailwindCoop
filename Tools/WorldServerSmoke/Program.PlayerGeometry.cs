using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunPlayerGeometryTests(string root)
    {
        Test("Player geometry: pure hull-to-world table across vanilla hulls, clones, unknown prefabs, rotations and far coords",
            TestPlayerGeometryPureMathTable);
        foreach (bool scoped in new[] { true, false })
        {
            Test($"Player geometry: R2 deck world pose and R4 body rotation preservation (scoped={scoped})",
                () => TestPlayerGeometryR2AndR4(root, scoped));
            Test($"Player geometry: vessel motion (Far/Checkpoint/Final), reused BoatIndex, AbortVesselJoin, disembark and unknown hull (scoped={scoped})",
                () => TestPlayerGeometryVesselMotionAndAbort(root, scoped));
            Test($"Player geometry: S4 rotation persistence across checkpoint, offline 90 deg vessel turn, restart and forced recovery (scoped={scoped})",
                () => TestPlayerRotationPersistenceAndRecovery(root, scoped));
        }
        Test("Player geometry: ScrollMirror deck, hand and observer conversions across same-vessel, shore-vessel and vessel-vessel pairs",
            () => TestScrollMirrorGeometryPairings(root));
    }

    private static Quaternion GeomAxisAngle(Vector3 axis, float degrees)
    {
        Vector3 n = axis.normalized;
        float half = degrees * 0.5f * Mathf.Deg2Rad;
        float s = Mathf.Sin(half);
        float c = Mathf.Cos(half);
        return new Quaternion(n.x * s, n.y * s, n.z * s, c);
    }

    private static float GeomAngleDeg(Quaternion a, Quaternion b)
    {
        Quaternion na = WorldPortCatalog.NormalizeOrIdentity(a);
        Quaternion nb = WorldPortCatalog.NormalizeOrIdentity(b);
        float dot = Math.Min(1f, Math.Abs(Quaternion.Dot(na, nb)));
        return (float)(2.0 * Math.Acos(dot) * (180.0 / Math.PI));
    }

    private static void TestPlayerGeometryPureMathTable()
    {
        // Independent analytical reference for dhow small #10 (R2):
        // hullOffset=(0, 1.55, 0), hullRot=270 deg Y => (-z, y, x).
        // body=(25, 0, 0), bodyRot=identity, playerInHull=(0, 1, 5) => bodyLocal=(-5, 2.55, 0) => world=(20, 2.55, 0).
        Assert(WorldPortCatalog.ConvertHullLocalToWorldPose(
            10, new Vector3(25f, 0f, 0f), Quaternion.identity,
            new Vector3(0f, 1f, 5f), Quaternion.identity,
            out Vector3 r2World, out Quaternion r2Rot), "dhow #10 must be recognized");
        Assert((r2World - new Vector3(20f, 2.55f, 0f)).magnitude < 0.001f,
            "R2 independent reference mismatch: got " + r2World);
        Assert(GeomAngleDeg(r2Rot, GeomAxisAngle(Vector3.up, 270f)) <= 0.05f,
            "R2 identity hull rotation maps to 270 deg world Y");

        // Independent analytical reference for junk small #90 (Z=-1 offset):
        // hullOffset=(0, 1.55, -1), hullRot=270 deg Y => (-z, y, x).
        // playerInHull=(2, 0.5, 4) => hullRot*(2,0.5,4)=(-4,0.5,2) => bodyLocal=(-4, 2.05, 1).
        // body=(100, 0, 200), bodyRot=identity => world=(96, 2.05, 201).
        Assert(WorldPortCatalog.ConvertHullLocalToWorldPose(
            90, new Vector3(100f, 0f, 200f), Quaternion.identity,
            new Vector3(2f, 0.5f, 4f), Quaternion.identity,
            out Vector3 j90IdWorld, out _), "junk #90 must be recognized");
        Assert((j90IdWorld - new Vector3(96f, 2.05f, 201f)).magnitude < 0.001f,
            "junk #90 identity reference mismatch: got " + j90IdWorld);

        // With bodyRot=+90 deg Y, bodyRot*hullRot=identity and bodyRot*(0,1.55,-1)=(-1,1.55,0):
        // world = (100,0,200) + (-1,1.55,0) + (2,0.5,4) = (101, 2.05, 204).
        Quaternion bodyRot90 = GeomAxisAngle(Vector3.up, 90f);
        Quaternion playerRot30 = GeomAxisAngle(Vector3.up, 30f);
        Assert(WorldPortCatalog.ConvertHullLocalToWorldPose(
            90, new Vector3(100f, 0f, 200f), bodyRot90,
            new Vector3(2f, 0.5f, 4f), playerRot30,
            out Vector3 j90Rot90World, out Quaternion j90Rot90Rot), "junk #90 rotated 90 deg");
        Assert((j90Rot90World - new Vector3(101f, 2.05f, 204f)).magnitude < 0.001f,
            "junk #90 90 deg reference mismatch: got " + j90Rot90World);
        Assert(GeomAngleDeg(j90Rot90Rot, playerRot30) <= 0.05f,
            "junk #90 +90 deg body cancels -90 deg hull so worldRot equals playerRot30");

        // All 8 vanilla hulls with expected offsets verified independently across 0/90/180/heel+trim,
        // negative coordinates, and far region coordinates (Chronos ~201 km).
        var expectedOffsets = new (int Prefab, Vector3 Offset)[]
        {
            (10, new Vector3(0f, 1.55f, 0f)),
            (20, new Vector3(0f, 0.80f, 0f)),
            (30, new Vector3(0f, 0.70f, 0f)),
            (40, new Vector3(0f, 1.00f, 0f)),
            (50, new Vector3(0f, 0.25f, 0f)),
            (70, new Vector3(0f, 0.00f, 0f)),
            (80, new Vector3(0f, 1.00f, 0f)),
            (90, new Vector3(0f, 1.55f, -1.00f)),
        };
        Quaternion refHullRot = new Quaternion(0f, -0.70710678f, 0f, 0.70710678f);
        var bodyRotations = new[]
        {
            Quaternion.identity,
            GeomAxisAngle(Vector3.up, 90f),
            GeomAxisAngle(Vector3.up, 180f),
            // Heel (roll around Z) + trim (pitch around X) + heading (yaw around Y).
            WorldPortCatalog.NormalizeOrIdentity(GeomAxisAngle(Vector3.up, 42f) * GeomAxisAngle(Vector3.right, 11f) * GeomAxisAngle(Vector3.forward, -16f)),
        };
        var bodyPositions = new (Vector3 Pos, float Tol)[]
        {
            (new Vector3(25f, 0f, 0f), 0.001f),
            (new Vector3(-49032.2f, -1.25f, -42919.4f), 0.02f),
            (new Vector3(201823.3f, 2.5f, 21549.6f), 0.05f),
        };
        var hullPoints = new[] { new Vector3(0f, 1f, 5f), new Vector3(-2.5f, 0.75f, -3.25f) };
        Quaternion playerRot = GeomAxisAngle(Vector3.up, 115f);

        foreach (var entry in expectedOffsets)
        {
            foreach (var bRot in bodyRotations)
            {
                foreach (var bPos in bodyPositions)
                {
                    foreach (var hp in hullPoints)
                    {
                        Assert(WorldPortCatalog.ConvertHullLocalToWorldPose(
                            entry.Prefab, bPos.Pos, bRot, hp, playerRot,
                            out Vector3 wPos, out Quaternion wRot),
                            "known vanilla prefab " + entry.Prefab);
                        Vector3 refBody = entry.Offset + (refHullRot * hp);
                        Vector3 refWorld = bPos.Pos + (bRot * refBody);
                        Quaternion refWorldRot = WorldPortCatalog.NormalizeOrIdentity(bRot * refHullRot * playerRot);
                        Assert((wPos - refWorld).magnitude <= bPos.Tol,
                            $"prefab {entry.Prefab} pos mismatch: got {wPos}, expected {refWorld}");
                        Assert(GeomAngleDeg(wRot, refWorldRot) <= 0.1f,
                            $"prefab {entry.Prefab} rot mismatch");

                        // Sign-flipped quaternion (-q) must produce identical world rotation.
                        Quaternion negPlayerRot = new Quaternion(-playerRot.x, -playerRot.y, -playerRot.z, -playerRot.w);
                        WorldPortCatalog.ConvertHullLocalToWorldPose(
                            entry.Prefab, bPos.Pos, bRot, hp, negPlayerRot,
                            out Vector3 wPosNeg, out Quaternion wRotNeg);
                        Assert((wPosNeg - wPos).magnitude < 0.0001f && GeomAngleDeg(wRotNeg, wRot) <= 0.05f,
                            "quaternion sign flip -q must be equivalent");
                    }
                }
            }
        }

        // Cloned vessel uses its underlying PrefabIndex (e.g. BoatIndex=1005, PrefabIndex=90).
        var clone = new VesselRecord { BoatIndex = 1005, PrefabIndex = 90, RealPos = new Vector3(100f, 0f, 200f), Rot = bodyRot90 };
        Assert(WorldPortCatalog.ConvertHullLocalToWorldPose(
            clone.PrefabIndex, clone.RealPos, clone.Rot, new Vector3(2f, 0.5f, 4f), playerRot30,
            out Vector3 cloneWorld, out Quaternion cloneRot), "clone uses known PrefabIndex");
        Assert((cloneWorld - j90Rot90World).magnitude < 0.001f && GeomAngleDeg(cloneRot, playerRot30) <= 0.05f,
            "clone conversion matches prefab #90");

        // Shattered Seas hulls use the stock rotation: a player at the bow is ahead of the ship, not beside it.
        foreach (var hull in new[] { (Id: 153, Offset: new Vector3(0f, 2.97f, 0f)), (Id: 160, Offset: Vector3.zero),
            (Id: 163, Offset: new Vector3(0f, .2f, -1.11f)) })
            Assert(WorldPortCatalog.ConvertHullLocalToWorldPose(hull.Id, new Vector3(100f, 0f, 200f), Quaternion.identity,
                    new Vector3(15f, 2f, 1f), Quaternion.identity, out Vector3 bow, out _) &&
                (bow - (new Vector3(99f, 2f, 215f) + hull.Offset)).magnitude < 0.001f, "Shattered Seas hull frame #" + hull.Id);

        // Unknown prefabs (999 and 0) must return false and use identity hull-in-body, never dhow geometry.
        foreach (int unknown in new[] { 999, 0 })
        {
            Vector3 lp = new Vector3(0f, 1f, 5f);
            bool known = WorldPortCatalog.ConvertHullLocalToWorldPose(
                unknown, new Vector3(25f, 0f, 0f), Quaternion.identity, lp, playerRot30,
                out Vector3 unkPos, out Quaternion unkRot);
            Assert(!known, "unknown prefab " + unknown + " must return false");
            Assert((unkPos - new Vector3(25f, 1f, 5f)).magnitude < 0.001f,
                "unknown prefab must use identity hull-in-body, not dhow offset");
            Assert((unkPos - r2World).magnitude > 5f, "unknown prefab must not inherit dhow geometry");
            Assert(GeomAngleDeg(unkRot, playerRot30) <= 0.05f, "unknown prefab preserves player rot in body frame");
        }

        // Degenerate / unnormalized quaternions sanitize cleanly to unit-length in the active frame.
        WorldPortCatalog.ConvertHullLocalToWorldPose(
            10, new Vector3(25f, 0f, 0f), new Quaternion(0f, 0f, 0f, 0f),
            new Vector3(0f, 1f, 5f), new Quaternion(0f, 0f, 0f, 0f),
            out Vector3 degPos, out Quaternion degRot);
        Assert((degPos - new Vector3(20f, 2.55f, 0f)).magnitude < 0.001f, "degenerate vessel rot falls back to identity");
        Assert(GeomAngleDeg(degRot, refHullRot) <= 0.05f, "degenerate player rot falls back to hull identity");

        // Repeated recomputation from preserved hull-local pose must never accumulate drift.
        Vector3 savedHull = new Vector3(1.25f, 1.1f, 4.75f);
        Quaternion savedRot = GeomAxisAngle(Vector3.up, 73f);
        WorldPortCatalog.ConvertHullLocalToWorldPose(90, new Vector3(10f, 0f, 20f), bodyRot90, savedHull, savedRot,
            out Vector3 firstPos, out Quaternion firstRot);
        for (int i = 0; i < 10; i++)
        {
            WorldPortCatalog.ConvertHullLocalToWorldPose(90, new Vector3(10f, 0f, 20f), bodyRot90, savedHull, savedRot,
                out Vector3 nextPos, out Quaternion nextRot);
            Assert(nextPos.Equals(firstPos) && nextRot.Equals(firstRot), "repeated conversion is pure and drift-free");
        }
    }

    private static void TestPlayerGeometryR2AndR4(string root, bool scoped)
    {
        const uint actor = 201, near = 202, far = 203;
        var cfg = new ServerConfig
        {
            WorldId = scoped ? "geom-r2r4-scoped" : "geom-r2r4-direct",
            Port = 0, RequireScopedAuthorityV1 = scoped, UseRealStarterWorld = false,
        };
        var modern = new CapturingTransport();
        var compatible = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId),
            scoped ? (IWorldServerTransport)modern : compatible, cfg);
        host.Tick(50);

        var shore = new Vector3(25f, 0f, 0f);
        long step = 1000;
        void Begin(uint sid, Vector3 pos, ClientIdentity id)
        {
            if (scoped)
            {
                var key = ScopedBegin(host, cfg, modern, sid, pos, reuseIdentity: id);
                ScopedSceneReady(host, key);
                ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(modern, key)));
            }
            else
            {
                var row = host.Database.GetOrCreatePlayer(id.PlayerId, "Sailor" + sid, "npc:auto");
                row.SupportKind = SupportAnchorKind.Shore;
                row.SupportPos = pos;
                row.HasCompletedInitialSpawn = true;
                AuthenticateModClient(host, compatible, sid, id, "Sailor" + sid, null, out bool rejected);
                Assert(!rejected, "direct admission");
            }
            Assert(host.Sessions.ById[sid].Stage == PeerJoinStage.Playing, "session reached Playing");
        }
        void Settle() { for (int i = 0; i < 16; i++, step += 250) host.StepClustering(step, forceRun: true); }

        Begin(actor, shore, IdentityCrypto.GenerateIdentity());
        Begin(near, shore + new Vector3(3f, 0f, 0f), IdentityCrypto.GenerateIdentity());
        Begin(far, new Vector3(6500f, 0f, 0f), IdentityCrypto.GenerateIdentity());
        Settle();

        var sess = host.Sessions.ById[actor];
        var pr = host.Database.Players[sess.PlayerId];
        var dhow = host.Database.AddStarterVessel(101, new Vector3(25f, 0f, 0f));
        dhow.PrefabIndex = 10;
        dhow.Rot = Quaternion.identity;
        dhow.OwnerCrewId = pr.CrewId;
        Settle();

        uint nextSeq = 1;
        void SendPose(CoordFrame frame, ushort boat, Vector3 pos, Quaternion rot, Quaternion headRot, long tick, byte emote = 0)
        {
            modern.Sent.Clear();
            compatible.Sent.Clear();
            var msg = new PlayerStateMsg
            {
                NetId = sess.NetId, PoseSequence = nextSeq++, PoseEpoch = sess.PlayerPoseEpoch, Tick = tick,
                Frame = frame, BoatIndex = boat, Pos = pos, Rot = rot, HeadRot = headRot,
                Emote = emote, EmoteTick = emote != 0 ? tick - 10 : 0L,
            };
            byte[] wire = Protocol.Write(msg).CopyData();
            host.OnPacketReceived(actor, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable,
                MsgType.PlayerState, new ArraySegment<byte>(wire, 1, wire.Length - 1));

            var sent = scoped
                ? modern.Sent.Select(p => (p.SessionId, p.Channel, p.Method, p.Msg)).ToArray()
                : compatible.Sent.Select(p => (p.SessionId, p.Channel, p.Method, p.Msg)).ToArray();
            var relayed = sent.Where(p => p.Msg is PlayerStateMsg).ToArray();
            Assert(relayed.Length == 1 && relayed[0].SessionId == near &&
                relayed[0].Channel == PeerExt.InteractiveChannel &&
                relayed[0].Method == DeliveryMethod.Unreliable,
                "exactly near observer gets relayed pose on interactive unreliable");
            var outMsg = (PlayerStateMsg)relayed[0].Msg;
            Assert(outMsg.NetId == sess.NetId && outMsg.Frame == frame && outMsg.BoatIndex == boat &&
                outMsg.Pos.Equals(pos),
                "observer receives intact hull-local/world pose without server rewriting wire frame");
            Assert(!sent.Any(p => (p.SessionId == actor || p.SessionId == far) && p.Msg is PlayerStateMsg),
                "no echo to sender or leak to far observer");
        }

        // R2 + R4: dhow #10 at (25,0,0), identity rot, player at hull-local (0,1,5), body rot 90 deg Y,
        // distinct HeadRot (45 deg X/Y) and active emote (must not dictate SupportRot).
        Vector3 deckLocal = new Vector3(0f, 1f, 5f);
        Quaternion rot90 = new Quaternion(0f, 0.70710678f, 0f, 0.70710678f);
        Quaternion unnormRot90 = new Quaternion(0f, 1.41421356f, 0f, 1.41421356f);
        Quaternion headLook = GeomAxisAngle(Vector3.right, 35f) * GeomAxisAngle(Vector3.up, 200f);
        SendPose(CoordFrame.Boat, dhow.BoatIndex, deckLocal, unnormRot90, headLook, 1300, emote: 2);

        Vector3 expectedWorld = new Vector3(20f, 2.55f, 0f);
        Assert((sess.Routing.RealPos - expectedWorld).magnitude < 0.001f,
            "R2 world pos error: got " + sess.Routing.RealPos + ", expected " + expectedWorld);
        Assert(sess.AboardBoatIndex == dhow.BoatIndex && pr.SupportKind == SupportAnchorKind.Vessel &&
            pr.SupportVesselId == dhow.VesselId && pr.SupportBoatIndex == dhow.BoatIndex &&
            pr.SupportPos.Equals(deckLocal),
            "hull-local SupportPos preserved intact");
        Assert(Math.Abs(Math.Abs(pr.SupportRot.y) - 0.70710678f) < 0.001f &&
            GeomAngleDeg(pr.SupportRot, rot90) <= 0.1f &&
            GeomAngleDeg(pr.SupportRot, headLook) > 20f,
            "R4 SupportRot stores normalized body rotation, ignoring head/camera/emote");

        // Negated quaternion (-q) represents the same orientation.
        Quaternion negRot90 = new Quaternion(-rot90.x, -rot90.y, -rot90.z, -rot90.w);
        SendPose(CoordFrame.Boat, dhow.BoatIndex, deckLocal, negRot90, headLook, 1320);
        Assert(GeomAngleDeg(pr.SupportRot, rot90) <= 0.1f, "sign-flipped -q preserves orientation");

        // Positive control: a fresh distinct rotation actually changes SupportRot.
        Quaternion rot180 = GeomAxisAngle(Vector3.up, 180f);
        SendPose(CoordFrame.Boat, dhow.BoatIndex, deckLocal, rot180, Quaternion.identity, 1340);
        Assert(GeomAngleDeg(pr.SupportRot, rot180) <= 0.1f && GeomAngleDeg(pr.SupportRot, rot90) > 80f,
            "positive control: fresh rotation updates SupportRot");

        // Degenerate zero quaternion falls back cleanly to identity in hull-local frame.
        SendPose(CoordFrame.Boat, dhow.BoatIndex, deckLocal, new Quaternion(0f, 0f, 0f, 0f), headLook, 1360);
        Assert(GeomAngleDeg(pr.SupportRot, Quaternion.identity) <= 0.05f,
            "degenerate quaternion falls back to identity in active frame");

        // Shore disembark stores world orientation and clears vessel support fields.
        Quaternion shoreRot = GeomAxisAngle(Vector3.up, 225f);
        Vector3 shorePos = new Vector3(24f, 1.2f, 2f);
        SendPose(CoordFrame.World, ushort.MaxValue, shorePos, shoreRot, headLook, 1380);
        Assert(sess.AboardBoatIndex == 0 && pr.SupportKind == SupportAnchorKind.Shore &&
            pr.SupportVesselId == Guid.Empty && pr.SupportBoatIndex == 0 &&
            pr.SupportPos.Equals(shorePos) && sess.Routing.RealPos.Equals(shorePos) &&
            GeomAngleDeg(pr.SupportRot, shoreRot) <= 0.1f,
            "shore landing clears vessel anchor and saves world rotation");
    }

    private static void TestPlayerGeometryVesselMotionAndAbort(string root, bool scoped)
    {
        const uint actor = 211, leader = 212;
        var cfg = new ServerConfig
        {
            WorldId = scoped ? "geom-motion-scoped" : "geom-motion-direct",
            AllowCrewVesselTeleport = true,
            Port = 0, RequireScopedAuthorityV1 = scoped, UseRealStarterWorld = false,
        };
        var modern = new CapturingTransport();
        var compatible = new ModApiSmokeTransport();
        var logs = new List<string>();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId),
            scoped ? (IWorldServerTransport)modern : compatible, cfg);
        host.LogSink = msg => logs.Add(msg);
        host.Tick(50);

        var origin = new Vector3(40f, 0f, 40f);
        long step = 1000;
        void Begin(uint sid, Vector3 pos, ClientIdentity id)
        {
            if (scoped)
            {
                var key = ScopedBegin(host, cfg, modern, sid, pos, reuseIdentity: id);
                ScopedSceneReady(host, key);
                ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(modern, key)));
            }
            else
            {
                var row = host.Database.GetOrCreatePlayer(id.PlayerId, "Sailor" + sid, "npc:auto");
                row.SupportKind = SupportAnchorKind.Shore;
                row.SupportPos = pos;
                row.HasCompletedInitialSpawn = true;
                AuthenticateModClient(host, compatible, sid, id, "Sailor" + sid, null, out bool rejected);
                Assert(!rejected, "direct admission");
            }
        }
        void Settle() { for (int i = 0; i < 16; i++, step += 250) host.StepClustering(step, forceRun: true); }

        Begin(leader, origin, IdentityCrypto.GenerateIdentity());
        Begin(actor, origin + new Vector3(2f, 0f, 0f), IdentityCrypto.GenerateIdentity());
        Settle();

        var actorSess = host.Sessions.ById[actor];
        var actorPr = host.Database.Players[actorSess.PlayerId];

        // Vessel A (#90 with Z=-1 offset) and Vessel B (#10, join target for AbortVesselJoin).
        var vesselA = host.Database.AddStarterVessel(101, origin);
        vesselA.PrefabIndex = 90;
        vesselA.Rot = Quaternion.identity;
        vesselA.OwnerCrewId = actorPr.CrewId;

        var vesselB = host.Database.AddStarterVessel(102, origin + new Vector3(80f, 0f, 0f));
        vesselB.PrefabIndex = 10;
        vesselB.Rot = Quaternion.identity;
        vesselB.OwnerCrewId = actorPr.CrewId;
        Settle();

        // Startup distinction: uninitialized zero SupportPos reports temporary vessel center vs computed deck pos.
        var tempPr = new PlayerRecord
        {
            PlayerId = Guid.NewGuid(),
            SupportKind = SupportAnchorKind.Vessel,
            SupportVesselId = vesselA.VesselId,
            SupportBoatIndex = vesselA.BoatIndex,
            SupportPos = Vector3.zero,
            SupportRot = Quaternion.identity,
        };
        Assert(host.TryResolveAboardPlayerWorldPose(null, tempPr, vesselA, out Vector3 tempCenter, out _, out bool isTemp) &&
            isTemp && tempCenter.Equals(vesselA.RealPos),
            "before first snapshot zero SupportPos is flagged as temporary vessel center");
        tempPr.SupportPos = new Vector3(2f, 0.5f, 4f);
        Assert(host.TryResolveAboardPlayerWorldPose(null, tempPr, vesselA, out Vector3 computedStart, out _, out bool isTempComputed) &&
            !isTempComputed && (computedStart - vesselA.RealPos).magnitude > 1f,
            "saved non-zero deck SupportPos computes exact passenger world pos before first snapshot");

        var bubble = host.Clusterer.CurrentBubbles[actorSess.Routing.BubbleId];
        var bubbleLeaderSess = host.Sessions.ById.Values.Single(s => s.NetId == bubble.LeaderNetId);
        // Ensure scoped lease is active so leader can publish Far/Checkpoint updates.
        if (scoped)
        {
            var leasesField = typeof(WorldServerHost).GetField("_scopedLeases",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert(leasesField != null, "scoped leases accessible");
            // Complete any pending handover by letting Settle finish or publishing via current leader.
            for (int i = 0; i < 8; i++)
            {
                step += 500;
                host.Tick(step);
            }
        }

        uint seq = 1;
        Vector3 deckLocal = new Vector3(2f, 0.5f, 4f);
        Quaternion deckRot = GeomAxisAngle(Vector3.up, 60f);
        void SendActorPose(CoordFrame frame, ushort boat, Vector3 pos, Quaternion rot, long tick)
        {
            var msg = new PlayerStateMsg
            {
                NetId = actorSess.NetId, PoseSequence = seq++, PoseEpoch = actorSess.PlayerPoseEpoch, Tick = tick,
                Frame = frame, BoatIndex = boat, Pos = pos, Rot = rot, HeadRot = Quaternion.identity,
            };
            byte[] wire = Protocol.Write(msg).CopyData();
            host.OnPacketReceived(actor, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable,
                MsgType.PlayerState, new ArraySegment<byte>(wire, 1, wire.Length - 1));
        }

        SendActorPose(CoordFrame.Boat, vesselA.BoatIndex, deckLocal, deckRot, 100);
        WorldPortCatalog.ConvertHullLocalToWorldPose(90, vesselA.RealPos, vesselA.Rot, deckLocal, deckRot, out Vector3 expectedInitial, out _);
        Assert((actorSess.Routing.RealPos - expectedInitial).magnitude < 0.001f, "initial deck world pose");

        // Move and rotate vessel A via ApplyVesselPoseSample (Far, Checkpoint, Final) with NO new player packets.
        var applyMethod = typeof(WorldServerHost).GetMethod("ApplyVesselPoseSample",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var sourceEnum = typeof(WorldServerHost).GetNestedType("VesselPoseSource",
            System.Reflection.BindingFlags.NonPublic);
        Assert(applyMethod != null && sourceEnum != null, "vessel pose sample entry point available");

        var motionSteps = new (string SourceName, long Tick, Vector3 Pos, Quaternion Rot)[]
        {
            ("Far", 200L, origin + new Vector3(12f, 0f, -5f), GeomAxisAngle(Vector3.up, 90f)),
            ("Checkpoint", 300L, origin + new Vector3(24f, 0f, 8f), GeomAxisAngle(Vector3.up, 180f)),
            ("Final", 400L, origin + new Vector3(36f, 0f, -14f), GeomAxisAngle(Vector3.up, 270f)),
        };
        foreach (var mv in motionSteps)
        {
            object src = Enum.Parse(sourceEnum, mv.SourceName);
            applyMethod.Invoke(host, new object[]
            {
                vesselA, bubbleLeaderSess.NetId, mv.Tick, src, mv.Pos, mv.Rot, Vector3.zero, (Vector3?)null
            });
            WorldPortCatalog.ConvertHullLocalToWorldPose(90, mv.Pos, mv.Rot, deckLocal, deckRot, out Vector3 expAfterMove, out _);
            Assert(actorPr.SupportPos.Equals(deckLocal) && GeomAngleDeg(actorPr.SupportRot, deckRot) <= 0.1f,
                mv.SourceName + " preserves passenger local SupportPos/SupportRot");
            Assert((actorSess.Routing.RealPos - expAfterMove).magnitude < 0.001f,
                mv.SourceName + " updates aboard Routing.RealPos via hull->body->world: got " +
                actorSess.Routing.RealPos + ", expected " + expAfterMove);
        }

        // Direct player snapshot at the same hull-local pose must match the vessel-updated world position identically.
        Vector3 posAfterVesselMove = actorSess.Routing.RealPos;
        SendActorPose(CoordFrame.Boat, vesselA.BoatIndex, deckLocal, deckRot, 450);
        Assert((actorSess.Routing.RealPos - posAfterVesselMove).magnitude < 0.001f,
            "vessel-updated Routing.RealPos matches direct player snapshot identically");

        // Reused BoatIndex guard: a different VesselRecord reusing vesselA.BoatIndex must NOT move actor.
        var imposter = new VesselRecord
        {
            VesselId = Guid.NewGuid(),
            BoatIndex = vesselA.BoatIndex,
            PrefabIndex = 10,
            RealPos = origin + new Vector3(500f, 0f, 500f),
            Rot = Quaternion.identity,
            Generation = 1,
        };
        var updateAboardMethod = typeof(WorldServerHost).GetMethod("UpdateAboardRoutingForVessel",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert(updateAboardMethod != null, "UpdateAboardRoutingForVessel accessible");
        updateAboardMethod.Invoke(host, new object[] { imposter });
        Assert((actorSess.Routing.RealPos - posAfterVesselMove).magnitude < 0.001f,
            "reused BoatIndex with different VesselId must not move passenger");

        // AbortVesselJoin must restore exact hull->body->world position on vessel A (not unshifted vesselA.RealPos + vesselA.Rot * deckLocal).
        SendModWireMsg(host, actor, new CrewActionRequestMsg
        {
            Action = CrewActionKind.TeleportToCrewVessel,
            TargetVesselId = vesselB.VesselId,
        });
        Assert(actorSess.PendingTeleportVesselId == vesselB.VesselId, "pending crew vessel join started");
        SendModWireMsg(host, actor, new CrewActionRequestMsg
        {
            Action = CrewActionKind.CancelVesselTeleport,
            TargetVesselId = vesselB.VesselId,
        });
        Assert(actorSess.PendingTeleportVesselId == Guid.Empty && actorSess.AboardBoatIndex == vesselA.BoatIndex,
            "AbortVesselJoin restored aboard BoatIndex");
        Assert((actorSess.Routing.RealPos - posAfterVesselMove).magnitude < 0.001f,
            "AbortVesselJoin restored exact hull->body->world position: got " +
            actorSess.Routing.RealPos + ", expected " + posAfterVesselMove);

        // Disembark to shore: further vessel A updates must NOT move the disembarked player.
        Vector3 landedShore = posAfterVesselMove + new Vector3(10f, 0f, 0f);
        SendActorPose(CoordFrame.World, ushort.MaxValue, landedShore, Quaternion.identity, 500);
        Assert(actorSess.AboardBoatIndex == 0 && actorPr.SupportKind == SupportAnchorKind.Shore, "disembarked to shore");
        applyMethod.Invoke(host, new object[]
        {
            vesselA, bubbleLeaderSess.NetId, 600L, Enum.Parse(sourceEnum, "Far"),
            origin + new Vector3(300f, 0f, 300f), Quaternion.identity, Vector3.zero, (Vector3?)null
        });
        Assert((actorSess.Routing.RealPos - landedShore).magnitude < 0.001f,
            "vessel movement after disembark must not move player");

        // Unknown PrefabIndex: compatible identity fallback + one-shot diagnostic log.
        var unknownShip = host.Database.AddStarterVessel(103, landedShore + new Vector3(5f, 0f, 0f));
        unknownShip.PrefabIndex = 999;
        unknownShip.Rot = GeomAxisAngle(Vector3.up, 90f);
        unknownShip.OwnerCrewId = actorPr.CrewId;
        Settle();
        logs.Clear();
        int fallbackBefore = host.UnknownHullFallbackCount;
        Vector3 unkLocal = new Vector3(0f, 1f, 5f);
        SendActorPose(CoordFrame.Boat, unknownShip.BoatIndex, unkLocal, Quaternion.identity, 700);
        SendActorPose(CoordFrame.Boat, unknownShip.BoatIndex, unkLocal + new Vector3(0.5f, 0f, 0f), Quaternion.identity, 720);
        Vector3 expUnk = unknownShip.RealPos + (unknownShip.Rot * (unkLocal + new Vector3(0.5f, 0f, 0f)));
        Assert((actorSess.Routing.RealPos - expUnk).magnitude < 0.001f,
            "unknown prefab uses identity hull-in-body fallback");
        Assert(host.UnknownHullFallbackCount >= fallbackBefore + 2, "unknown hull fallback counter increments");
        int unknownLogs = logs.Count(l => l.Contains("Unknown vessel PrefabIndex=999"));
        Assert(unknownLogs == 1, "unknown hull diagnostic logged exactly once, got " + unknownLogs);
    }

    private static void TestScrollMirrorGeometryPairings(string root)
    {
        const string guid = "com.pander33.sailwind.heraldchat.page-view";
        string dir = Path.Combine(root, "geom-scroll-mirror");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, WorldContentCatalog.FileName),
            @"{""schema"":3,""mods"":[{""guid"":""com.pander33.sailwind.heraldchat.content"",
            ""version"":""1.0.0"",""schema"":1,""configFingerprint"":""418e40f0"",""prefabFingerprint"":""418c2b69"",
            ""products"":[{""kind"":""item"",""key"":""herald-scroll"",""boxPrefab"":24640,""capacity"":1,
            ""category"":""tools"",""starterBelt"":true}],""offers"":[]}]}");
        var catalog = WorldContentCatalog.Read(Path.Combine(dir, WorldContentCatalog.FileName), ItemCatalogService.Default);
        var content = catalog.Mods.Values.Single().Registration;
        var view = new ModRegistrationRecord
        {
            ModId = ModIdHasher.ComputeModId(guid), ModGuid = guid, DisplayName = "Page view",
            ModVersion = "1", SchemaVersion = 1, Requirement = ModRequirementPolicy.ClientOptional,
        };
        var cfg = new ServerConfig { WorldId = "geom-scroll-mirror", Port = 0, ShareMods = false, UseRealStarterWorld = true };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(dir, tx, cfg);
        var shore = host.Database.DefaultSpawnPos;
        var seqBySession = new Dictionary<uint, uint>();

        void SendPose(WorldClientSession s, CoordFrame frame, ushort boat, Vector3 pos, long tick)
        {
            seqBySession.TryGetValue(s.SessionId, out uint last);
            uint seq = last + 1;
            seqBySession[s.SessionId] = seq;
            SendModWireMsg(host, s.SessionId, new PlayerStateMsg
            {
                NetId = s.NetId, PoseSequence = seq, PoseEpoch = s.PlayerPoseEpoch, Tick = tick,
                Frame = frame, BoatIndex = boat, Pos = pos, Rot = Quaternion.identity, HeadRot = Quaternion.identity,
            });
        }

        WorldClientSession Join(uint sid, Vector3 pos)
        {
            uint net = AuthenticateModClient(host, tx, sid, IdentityCrypto.GenerateIdentity(), "MirrorGeom" + sid,
                new[] { content, view }, out bool denied,
                extraMode: HelloExtMsg.ModeFlagWorldContent, coreFeatures: HelloExtClientFeatures.BubbleModProducers,
                configureSignedHello: (signed, challenge) => signed.WorldContentScrollPresentation = challenge.OffersWorldContentScrollPresentation);
            Assert(!denied && host.Sessions.TryGetByNetId(net, out var s) && s != null, "scroll mirror peer admitted");
            host.Sessions.TryGetByNetId(net, out var joined);
            SendPose(joined, CoordFrame.World, ushort.MaxValue, pos, 1);
            return joined;
        }

        var reader = Join(231, shore);
        var shoreObs = Join(232, shore + new Vector3(1f, 0f, 0f));
        var sameBoatObs = Join(233, shore + new Vector3(2f, 0f, 0f));
        var otherBoatObs = Join(234, shore + new Vector3(3f, 0f, 0f));
        host.StepClustering(host.ClockMs + 6000, true);

        var bubble = host.Clusterer.CurrentBubbles[reader.Routing.BubbleId];
        host.Sessions.TryGetByNetId(bubble.LeaderNetId, out var leader);

        // Boat A: junk small #90 (offset Z=-1, Y=1.55, 270 deg hull) rotated +90 deg Y.
        var boatA = new VesselRecord
        {
            VesselId = Guid.NewGuid(), BoatIndex = 1601, PrefabIndex = 90, AssignedBubbleId = bubble.BubbleId,
            SimState = VesselSimState.Simulated, RealPos = shore + new Vector3(10f, 0f, -6f),
            Rot = GeomAxisAngle(Vector3.up, 90f), Generation = 1,
        };
        // Boat B: dhow small #10 rotated 180 deg Y nearby.
        var boatB = new VesselRecord
        {
            VesselId = Guid.NewGuid(), BoatIndex = 1602, PrefabIndex = 10, AssignedBubbleId = bubble.BubbleId,
            SimState = VesselSimState.Simulated, RealPos = shore + new Vector3(20f, 0f, -6f),
            Rot = GeomAxisAngle(Vector3.up, 180f), Generation = 1,
        };
        foreach (var v in new[] { boatA, boatB })
        {
            host.Database.Vessels[v.VesselId] = v;
            host.Database.VesselByBoatIndex[v.BoatIndex] = v.VesselId;
            bubble.SimulatedBoatIndices.Add(v.BoatIndex);
        }

        byte[] MirrorFrame(byte op, ulong challenge, WorldClientSession peer = null, uint id = 0, int prefab = 0,
            uint revision = 0, uint life = 0, ulong token = 0, uint seq = 0, byte[] body = null)
        {
            body ??= Array.Empty<byte>();
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write((byte)1); w.Write(op); w.Write((ushort)body.Length);
            w.Write(peer == null ? 0UL : host.Database.WorldEpoch); w.Write(challenge);
            w.Write(peer == null ? 0u : peer.Routing.BubbleId); w.Write(peer == null ? 0u : peer.Routing.BubbleEpoch);
            w.Write(id); w.Write(prefab); w.Write(revision); w.Write(life); w.Write(token); w.Write(seq); w.Write(0u);
            w.Write(body);
            return ms.ToArray();
        }
        void SendMirror(WorldClientSession s, byte[] bytes)
        {
            tx.Sent.Clear();
            SendModWireMsg(host, s.SessionId, new ModPacketReliableMsg
            {
                ModId = view.ModId, MessageId = 1, RoutingTarget = ModRoutingTarget.ToWorldServer,
                PeerNetId = s.NetId, BubbleEpoch = s.Routing.BubbleEpoch, Payload = bytes,
            });
        }
        byte[][] Replies(WorldClientSession s, byte op) => tx.Sent
            .Where(x => x.SessionId == s.SessionId && x.Msg is ModPacketReliableMsg r &&
                        r.ModId == view.ModId && r.MessageId == 2 && r.Payload.Length >= 60 && r.Payload[1] == op)
            .Select(x => ((ModPacketReliableMsg)x.Msg).Payload).ToArray();
        ulong Probe(WorldClientSession s, ulong nonce)
        {
            SendMirror(s, MirrorFrame(0, nonce));
            var r = Replies(s, 1);
            Assert(r.Length == 1, "mirror probe ready");
            return BitConverter.ToUInt64(r[0], 44);
        }

        ulong cReader = Probe(reader, 100);
        ulong cShore = Probe(shoreObs, 101);
        ulong cSame = Probe(sameBoatObs, 102);
        ulong cOther = Probe(otherBoatObs, 103);

        // 1. Open deck scroll on boat A (ItemRecord.LocalPos is body-local!).
        Vector3 scrollHull = new Vector3(4f, 0.5f, 2f);
        Assert(WorldPortCatalog.ConvertHullLocalToBodyLocal(boatA.PrefabIndex, scrollHull, Quaternion.identity,
            out Vector3 scrollBody, out Quaternion scrollBodyRot), "scroll body-local");
        WorldPortCatalog.ConvertHullLocalToWorldPose(boatA.PrefabIndex, boatA.RealPos, boatA.Rot, scrollHull, Quaternion.identity,
            out Vector3 scrollWorld, out _);
        Vector3 wrongUnshifted = boatA.RealPos + (boatA.Rot * scrollHull);
        Vector3 dirWrong = (wrongUnshifted - scrollWorld).normalized;

        var deckScroll = new ItemRecord
        {
            ItemId = host.Database.AllocateItemId(), PrefabIndex = 24640, ItemRevision = 5, LifecycleRevision = 1,
            IsSold = true, Health = 1f, Amount = 1f,
            Placement = ItemPlacementKind.VesselDeck, VesselId = boatA.VesselId,
            LocalPos = scrollBody, LocalRot = scrollBodyRot,
        };
        host.Database.Items[deckScroll.ItemId] = deckScroll;

        // Place reader on boat A right at scrollHull; sameBoatObs on boat A 2m away; shoreObs 11.5m away; otherBoatObs on boat B within 12m in world space.
        SendPose(reader, CoordFrame.Boat, boatA.BoatIndex, scrollHull, 10);
        SendPose(sameBoatObs, CoordFrame.Boat, boatA.BoatIndex, scrollHull + new Vector3(2f, 0f, 0f), 10);
        SendPose(shoreObs, CoordFrame.World, ushort.MaxValue, scrollWorld - dirWrong * 11.5f, 10);
        // Compute a hull-local point on boat B whose world position is within ~5m of scrollWorld.
        Vector3 targetOnBWorld = scrollWorld + new Vector3(4f, 0f, 0f);
        Vector3 targetOnBBody = WorldPortCatalog.InverseOrIdentity(boatB.Rot) * (targetOnBWorld - boatB.RealPos);
        WorldPortCatalog.ConvertBodyLocalToHullLocal(boatB.PrefabIndex, targetOnBBody, Quaternion.identity, out Vector3 targetOnBHull, out _);
        SendPose(otherBoatObs, CoordFrame.Boat, boatB.BoatIndex, targetOnBHull, 10);

        SendModWireMsg(host, reader.SessionId, new ItemRequestMsg
        {
            Action = ItemAction.ScrollPresentation, IsInteraction = true,
            InstanceId = (int)deckScroll.ItemId, PrefabIndex = deckScroll.PrefabIndex, Sold = true,
            KnownRevision = deckScroll.ItemRevision, RequestId = 1, Tick = reader.Routing.BubbleEpoch,
            CrateId = unchecked((int)reader.Routing.BubbleId),
            Details = new ItemDetails { HasScroll = true, ScrollOpen = true },
        });
        SendMirror(reader, MirrorFrame(2, cReader, reader, deckScroll.ItemId, deckScroll.PrefabIndex, deckScroll.ItemRevision, seq: 1));
        Assert(Replies(reader, 3).Length == 1, "deck scroll reader on boat A granted");

        // Same-vessel watcher, shore-to-vessel watcher, and vessel-to-vessel watcher all succeed within 12m of true world pos.
        SendMirror(sameBoatObs, MirrorFrame(4, cSame, sameBoatObs, deckScroll.ItemId, deckScroll.PrefabIndex, deckScroll.ItemRevision, seq: 1));
        Assert(Replies(sameBoatObs, 5).Length == 1, "same-vessel deck scroll watcher granted");
        SendMirror(shoreObs, MirrorFrame(4, cShore, shoreObs, deckScroll.ItemId, deckScroll.PrefabIndex, deckScroll.ItemRevision, seq: 1));
        Assert(Replies(shoreObs, 5).Length == 1, "shore-to-vessel deck scroll watcher granted at 11.5m");
        SendMirror(otherBoatObs, MirrorFrame(4, cOther, otherBoatObs, deckScroll.ItemId, deckScroll.PrefabIndex, deckScroll.ItemRevision, seq: 1));
        Assert(Replies(otherBoatObs, 5).Length == 1, "vessel-to-vessel deck scroll watcher granted at 4m");

        // Move shore observer 12.2m toward the erroneous unshifted point (would falsely pass if unshifted!) -> must reject.
        SendPose(shoreObs, CoordFrame.World, ushort.MaxValue, scrollWorld + dirWrong * 12.2f, 20);
        SendMirror(shoreObs, MirrorFrame(4, cShore, shoreObs, deckScroll.ItemId, deckScroll.PrefabIndex, deckScroll.ItemRevision, seq: 2));
        Assert(Replies(shoreObs, 5).Length == 0, "shore observer at 12.2m from true deck scroll pos rejected");

        // Move boat B far away without any new otherBoatObs pose -> vessel-to-vessel watcher rejected!
        boatB.RealPos += new Vector3(20f, 0f, 0f);
        SendMirror(otherBoatObs, MirrorFrame(4, cOther, otherBoatObs, deckScroll.ItemId, deckScroll.PrefabIndex, deckScroll.ItemRevision, seq: 2));
        Assert(Replies(otherBoatObs, 5).Length == 0, "vessel-to-vessel watcher rejected after boat B sails out of 12m range");
        boatB.RealPos -= new Vector3(20f, 0f, 0f);

        // Close deck scroll so reader can hold and open a hand scroll next.
        SendModWireMsg(host, reader.SessionId, new ItemRequestMsg
        {
            Action = ItemAction.ScrollPresentation, IsInteraction = true,
            InstanceId = (int)deckScroll.ItemId, PrefabIndex = deckScroll.PrefabIndex, Sold = true,
            KnownRevision = deckScroll.ItemRevision, RequestId = 2, Tick = reader.Routing.BubbleEpoch,
            CrateId = unchecked((int)reader.Routing.BubbleId),
            Details = new ItemDetails { HasScroll = true, ScrollOpen = false },
        });

        // 2. Open held scroll in hand on boat A (ItemStateMsg.Pos is hull-local!).
        var held = host.Database.Items.Values.First(x => x.PrefabIndex == 24640 && x.HolderPlayerId == reader.PlayerId);
        held.Placement = ItemPlacementKind.PlayerHand;
        held.VesselId = boatA.VesselId;
        held.SlotKey = 0;
        SendModWireMsg(host, leader.SessionId, new ItemStateMsg
        {
            InstanceId = (int)held.ItemId, PrefabIndex = held.PrefabIndex,
            Revision = held.ItemRevision + 1, Tick = 200, HolderNetId = reader.NetId,
            Frame = CoordFrame.Boat, BoatIndex = boatA.BoatIndex, Pos = scrollHull,
            Rot = Quaternion.identity, Sold = true, Amount = 1f, Health = 1f,
            Details = new ItemDetails { HasScroll = true, ScrollOpen = true },
        });

        SendPose(reader, CoordFrame.Boat, boatA.BoatIndex, scrollHull, 30);
        SendPose(shoreObs, CoordFrame.World, ushort.MaxValue, scrollWorld - dirWrong * 11.5f, 30);
        SendPose(otherBoatObs, CoordFrame.Boat, boatB.BoatIndex, targetOnBHull, 30);

        SendMirror(reader, MirrorFrame(2, cReader, reader, held.ItemId, held.PrefabIndex, held.ItemRevision, seq: 3));
        Assert(Replies(reader, 3).Length == 1, "held scroll on rotated boat A granted to holder at matching hull pose");
        SendMirror(shoreObs, MirrorFrame(4, cShore, shoreObs, held.ItemId, held.PrefabIndex, held.ItemRevision, seq: 3));
        Assert(Replies(shoreObs, 5).Length == 1, "shore-to-vessel held scroll watcher granted");
        SendMirror(otherBoatObs, MirrorFrame(4, cOther, otherBoatObs, held.ItemId, held.PrefabIndex, held.ItemRevision, seq: 3));
        Assert(Replies(otherBoatObs, 5).Length == 1, "vessel-to-vessel held scroll watcher granted");

        // Shore observer at 12.2m toward wrong unshifted point must fail for held scroll too.
        SendPose(shoreObs, CoordFrame.World, ushort.MaxValue, scrollWorld + dirWrong * 12.2f, 40);
        SendMirror(shoreObs, MirrorFrame(4, cShore, shoreObs, held.ItemId, held.PrefabIndex, held.ItemRevision, seq: 4));
        Assert(Replies(shoreObs, 5).Length == 0, "shore observer >12m from true held scroll world pos rejected");
    }

    private static void TestPlayerRotationPersistenceAndRecovery(string root, bool scoped)
    {
        string worldDir = Path.Combine(root, scoped ? "geom-s4-scoped" : "geom-s4-direct");
        var cfg = new ServerConfig
        {
            WorldId = scoped ? "geom-s4-scoped" : "geom-s4-direct",
            Port = 0, RequireScopedAuthorityV1 = scoped, UseRealStarterWorld = false,
        };
        var shoreId = IdentityCrypto.GenerateIdentity();
        var deckId = IdentityCrypto.GenerateIdentity();
        var legacyId = IdentityCrypto.GenerateIdentity();

        Quaternion shoreTargetRot = GeomAxisAngle(Vector3.up, 135f);
        Vector3 shoreTargetPos = new Vector3(32f, 1.5f, -18f);
        Quaternion deckTargetRot = GeomAxisAngle(Vector3.up, 60f);
        Vector3 deckTargetPos = new Vector3(1.2f, 1.1f, 3.4f);
        Vector3 rotatedVesselPos = new Vector3(140f, 0f, -80f);
        Quaternion rotatedVesselRot = GeomAxisAngle(Vector3.up, 90f);
        Guid vesselId;

        SpawnGrantMsg JoinAndGetGrant(WorldServerHost h, CapturingTransport modTx, ModApiSmokeTransport dirTx,
            uint sid, ClientIdentity id, Vector3 initialPos, bool seedRecord)
        {
            modTx.Sent.Clear();
            dirTx.Sent.Clear();
            if (scoped)
            {
                ScopedJoinKey key;
                if (seedRecord)
                {
                    key = ScopedBegin(h, cfg, modTx, sid, initialPos, reuseIdentity: id);
                }
                else
                {
                    ScopedHello(h, cfg, modTx, sid, id, ScopedTestFeatures, requiresScope: true);
                    ScopedSend(h, sid, new TemplateRequestMsg
                    {
                        TemplateSha256 = h.Checkpoints.TemplateSha256,
                        ResumeChunkIndex = -1,
                    });
                    var begin = modTx.Sent.Single(x => x.SessionId == sid && x.Msg is BubbleControlEnvelopeMsg e &&
                        e.SubType == (ushort)ScopedAuthorityOp.JoinBegin);
                    Assert(ScopedAuthorityWire.TryKey((BubbleControlEnvelopeMsg)begin.Msg, out key), "scoped rejoin key");
                }
                ScopedSceneReady(h, key);
                var grant = modTx.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<SpawnGrantMsg>().Single();
                ScopedSend(h, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(modTx, key)));
                return grant;
            }
            else
            {
                if (seedRecord)
                {
                    var row = h.Database.GetOrCreatePlayer(id.PlayerId, "Sailor" + sid, "npc:auto");
                    row.SupportKind = SupportAnchorKind.Shore;
                    row.SupportPos = initialPos;
                    row.HasCompletedInitialSpawn = true;
                }
                AuthenticateModClient(h, dirTx, sid, id, "Sailor" + sid, null, out bool rejected);
                Assert(!rejected, "direct join admitted");
                return dirTx.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<SpawnGrantMsg>().Last();
            }
        }

        // Phase 1: record shore rotation, deck rotation, and degenerate legacy profile, then rotate vessel 90 deg while offline & checkpoint.
        {
            var modTx = new CapturingTransport();
            var dirTx = new ModApiSmokeTransport();
            using var host = new WorldServerHost(worldDir, scoped ? (IWorldServerTransport)modTx : dirTx, cfg);
            host.Tick(50);
            long step = 1000;
            void Settle() { for (int i = 0; i < 16; i++, step += 250) host.StepClustering(step, forceRun: true); }

            JoinAndGetGrant(host, modTx, dirTx, 301, shoreId, shoreTargetPos, seedRecord: true);
            JoinAndGetGrant(host, modTx, dirTx, 302, deckId, new Vector3(45f, 0f, 0f), seedRecord: true);
            Settle();

            var shoreSess = host.Sessions.ById[301];
            var deckSess = host.Sessions.ById[302];
            var deckPr = host.Database.Players[deckId.PlayerId];

            var junk = host.Database.AddStarterVessel(101, new Vector3(45f, 0f, 0f));
            junk.PrefabIndex = 90;
            junk.Rot = Quaternion.identity;
            junk.OwnerCrewId = deckPr.CrewId;
            junk.OriginalOwnerPlayerId = deckId.PlayerId;
            vesselId = junk.VesselId;
            Settle();

            // Shore player rotates to 135 deg Y.
            SendModWireMsg(host, 301, new PlayerStateMsg
            {
                NetId = shoreSess.NetId, PoseSequence = 1, PoseEpoch = shoreSess.PlayerPoseEpoch, Tick = 100,
                Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Pos = shoreTargetPos,
                Rot = shoreTargetRot, HeadRot = GeomAxisAngle(Vector3.up, 15f),
            });
            // Deck player boards junk #90 at hull-local (1.2, 1.1, 3.4) with 60 deg hull-local rotation.
            SendModWireMsg(host, 302, new PlayerStateMsg
            {
                NetId = deckSess.NetId, PoseSequence = 1, PoseEpoch = deckSess.PlayerPoseEpoch, Tick = 100,
                Frame = CoordFrame.Boat, BoatIndex = junk.BoatIndex, Pos = deckTargetPos,
                Rot = deckTargetRot, HeadRot = GeomAxisAngle(Vector3.up, 300f),
            });

            // Legacy profile with degenerate zero SupportRot (must load without migration and sanitize cleanly).
            var legacyPr = host.Database.GetOrCreatePlayer(legacyId.PlayerId, "LegacySailor", "npc:auto");
            legacyPr.HasCompletedInitialSpawn = true;
            legacyPr.SupportKind = SupportAnchorKind.Vessel;
            legacyPr.SupportVesselId = junk.VesselId;
            legacyPr.SupportBoatIndex = junk.BoatIndex;
            legacyPr.SupportPos = new Vector3(0.5f, 1.0f, 1.5f);
            legacyPr.SupportRot = new Quaternion(0f, 0f, 0f, 0f);

            // Disconnect both players, then rotate & move vessel #90 by 90 deg while they are offline!
            host.OnPeerDisconnected(301, "checkpoint-restart");
            host.OnPeerDisconnected(302, "checkpoint-restart");
            junk.RealPos = rotatedVesselPos;
            junk.Rot = rotatedVesselRot;

            // Verify OwnerExportView preserves owner's deck rotation on kept vessel and resets safely when vessel is left behind.
            var keptExport = OwnerExportView.Create(host.Database, deckId.PlayerId);
            var expOwner = keptExport.Database.Players[deckId.PlayerId];
            Assert(expOwner.SupportKind == SupportAnchorKind.Vessel &&
                expOwner.SupportPos.Equals(deckTargetPos) &&
                GeomAngleDeg(expOwner.SupportRot, deckTargetRot) <= 0.1f,
                "OwnerExportView preserves owner hull-local SupportPos and SupportRot on kept vessel");

            var foreignBoat = host.Database.AddStarterVessel(102, new Vector3(500f, 0f, 500f));
            foreignBoat.OwnerCrewId = Guid.NewGuid();
            var tempExportSource = host.Database.CloneSnapshot();
            var strayOwner = tempExportSource.Players[deckId.PlayerId];
            strayOwner.SupportVesselId = foreignBoat.VesselId;
            strayOwner.SupportBoatIndex = foreignBoat.BoatIndex;
            var fallbackExport = OwnerExportView.Create(tempExportSource, deckId.PlayerId);
            var fbOwner = fallbackExport.Database.Players[deckId.PlayerId];
            Assert(fbOwner.SupportKind == SupportAnchorKind.Shore && fbOwner.SupportVesselId == Guid.Empty &&
                fbOwner.SupportBoatIndex == 0 && WorldServerHost.IsFinite(fbOwner.SupportRot),
                "OwnerExportView falls back to safe shore pose when support vessel is excluded");

            Assert(host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot()) != null,
                "checkpoint persisted");
        }

        // Phase 2: restart server from checkpoint and verify shore, deck (after 90 deg vessel turn), legacy profile, and forced rescue.
        {
            var modTx = new CapturingTransport();
            var dirTx = new ModApiSmokeTransport();
            using var restarted = new WorldServerHost(worldDir, scoped ? (IWorldServerTransport)modTx : dirTx, cfg);
            restarted.Tick(50);

            var reloadedVessel = restarted.Database.Vessels[vesselId];
            Assert((reloadedVessel.RealPos - rotatedVesselPos).magnitude < 0.001f &&
                GeomAngleDeg(reloadedVessel.Rot, rotatedVesselRot) <= 0.1f,
                "restarted server loaded rotated vessel");

            // 1. Shore rejoin: SpawnGrant.PoseRot and profile preserve 135 deg Y within <= 0.1 deg.
            SpawnGrantMsg shoreGrant = JoinAndGetGrant(restarted, modTx, dirTx, 401, shoreId, shoreTargetPos, seedRecord: false);
            var reloadedShorePr = restarted.Database.Players[shoreId.PlayerId];
            Assert(reloadedShorePr.SupportKind == SupportAnchorKind.Shore &&
                (reloadedShorePr.SupportPos - shoreTargetPos).magnitude < 0.001f &&
                GeomAngleDeg(reloadedShorePr.SupportRot, shoreTargetRot) <= 0.1f,
                "shore SupportRot survived checkpoint restart");
            Assert(shoreGrant.SupportKind == (byte)SupportAnchorKind.Shore &&
                (shoreGrant.PosePos - shoreTargetPos).magnitude < 0.001f &&
                GeomAngleDeg(shoreGrant.PoseRot, shoreTargetRot) <= 0.1f,
                "shore SpawnGrant carries exact restored world rotation");

            // 2. Deck rejoin after 90 deg vessel turn: profile stays hull-local; SpawnGrant & routing carry exact world pose without double rotation.
            SpawnGrantMsg deckGrant = JoinAndGetGrant(restarted, modTx, dirTx, 402, deckId, Vector3.zero, seedRecord: false);
            var reloadedDeckPr = restarted.Database.Players[deckId.PlayerId];
            WorldPortCatalog.ConvertHullLocalToWorldPose(
                90, rotatedVesselPos, rotatedVesselRot, deckTargetPos, deckTargetRot,
                out Vector3 expectedWorldPos, out Quaternion expectedWorldRot);
            Assert(reloadedDeckPr.SupportKind == SupportAnchorKind.Vessel &&
                reloadedDeckPr.SupportPos.Equals(deckTargetPos) &&
                GeomAngleDeg(reloadedDeckPr.SupportRot, deckTargetRot) <= 0.1f,
                "deck SupportPos/SupportRot remained hull-local across vessel turn and restart");
            Assert(deckGrant.SupportKind == (byte)SupportAnchorKind.Vessel &&
                deckGrant.BoatIndex == reloadedVessel.BoatIndex &&
                (deckGrant.PosePos - expectedWorldPos).magnitude < 0.001f &&
                GeomAngleDeg(deckGrant.PoseRot, expectedWorldRot) <= 0.1f,
                "deck SpawnGrant converts hull-local pose to rotated vessel world pose with <= 0.1 deg error");
            Assert((restarted.Sessions.ById[402].Routing.RealPos - expectedWorldPos).magnitude < 0.001f,
                "initial session Routing.RealPos on deck rejoin uses exact hull->body->world pose");

            // 3. Legacy profile with degenerate SupportRot=(0,0,0,0) loads cleanly and grants normalized world rotation.
            SpawnGrantMsg legacyGrant = JoinAndGetGrant(restarted, modTx, dirTx, 403, legacyId, Vector3.zero, seedRecord: false);
            WorldPortCatalog.ConvertHullLocalToWorldPose(
                90, rotatedVesselPos, rotatedVesselRot, new Vector3(0.5f, 1.0f, 1.5f), Quaternion.identity,
                out Vector3 expLegacyPos, out Quaternion expLegacyRot);
            Assert((legacyGrant.PosePos - expLegacyPos).magnitude < 0.001f &&
                GeomAngleDeg(legacyGrant.PoseRot, expLegacyRot) <= 0.1f,
                "legacy profile with zero SupportRot loads without migration and yields valid unit world rotation");

            // 4. Forced shore recovery from deck clears vessel fields and resets SupportRot to safe shore identity (not stale hull-local 60 deg).
            var recoverPort = WorldPortCatalog.Ports[0];
            SendModWireMsg(restarted, 402, new RecoverVesselRequestMsg
            {
                Mode = RecoverVesselRequestMsg.ModePlayerOnly,
                DestinationPortIndex = (ushort)recoverPort.PortIndex,
                ClientRequestId = 77,
            });
            Assert(reloadedDeckPr.SupportKind == SupportAnchorKind.Shore &&
                reloadedDeckPr.SupportVesselId == Guid.Empty &&
                reloadedDeckPr.SupportBoatIndex == 0 &&
                GeomAngleDeg(reloadedDeckPr.SupportRot, Quaternion.identity) <= 0.05f,
                "forced shore recovery resets SupportRot to upright shore orientation instead of keeping stale hull-local rot");
        }
    }
}
