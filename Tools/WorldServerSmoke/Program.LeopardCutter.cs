using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestLeopardCutterPromotionProjection()
    {
        var projection = new LeopardCutterProjection();
        var cut = new LeopardStateMsg { Kind = LeopardEventKind.CutterState, Flag = true,
            ReadyMask = 900, X = 100, Y = 4, Z = 200, Rw = 1 };
        projection.Confirm(cut);
        Assert(projection.Pending && !projection.Complete(false), "active baseline received while native body absent");
        Assert(!projection.TryClear() && ReferenceEquals(projection.Confirmed, cut), "authority change cannot discard unprojected reliable cut");
        projection.BeginRetry();
        Assert(!projection.Complete(false) && !projection.TryClear() && projection.Confirmed.X == 100,
            "new simulator must retain exact confirmed position while body still absent");
        projection.BeginRetry();
        Assert(projection.Complete(true) && !projection.Pending && ReferenceEquals(projection.Confirmed, cut),
            "once the body is available, project the original reliable cut before publishing");
        Assert(projection.TryClear() && projection.Confirmed == null, "completed projection may be retired after own snapshot");
        projection.Confirm(cut);
        projection.Complete(false);
        var hoist = new LeopardStateMsg { Kind = LeopardEventKind.CutterState, Flag = false, ReadyMask = 901 };
        projection.Confirm(hoist);
        Assert(projection.Complete(true) && !projection.Confirmed.Flag && projection.TryClear(),
            "new hoist supersedes pending active cut and is safe without an active body");
    }

    private static void TestLeopardCutterLifecycle()
    {
        ulong wireTick = 0;
        ulong earlier = LeopardCutterOrder.NextWireTick(100, ref wireTick);
        ulong sameFrame = LeopardCutterOrder.NextWireTick(100, ref wireTick);
        ulong corrected = LeopardCutterOrder.NextWireTick(50, ref wireTick);
        Assert(earlier == 100 && sameFrame == 101 && corrected == 102,
            "source transition and pose ticks remain strictly ordered through same-frame sends and clock correction");
        var cfg = new ServerConfig { WorldId = "leopard-cutter-reorder" };
        var db = WorldDatabase.CreateStarterWorld(cfg.WorldId, 0);
        var compat = new ServerModCompatCoordinator(db, cfg);
        var tx = new ModApiSmokeTransport();
        var producer = new ModCompatSenderContext { SessionId = 1, NetId = 1, BubbleId = 1, BubbleEpoch = 1,
            IsPlaying = true, IsBubbleLeader = true, ModFeatures = ModFeatures.Leopard };
        var observer = new ModCompatSenderContext { SessionId = 2, NetId = 2, BubbleId = 1, BubbleEpoch = 1,
            IsPlaying = true, ModFeatures = ModFeatures.Leopard };
        var peers = new[] { producer, observer };
        LeopardStateMsg Cutter(byte index, bool active, ulong tick, float x, ushort boat = 0) => new LeopardStateMsg
        {
            Kind = LeopardEventKind.CutterState, Index = index, Flag = active, ReadyMask = tick, X = x, BoatIndex = boat
        };
        bool Deliver(LeopardStateMsg msg)
        {
            var w = new NetDataWriter(); msg.Serialize(w);
            return compat.HandleDeliveredModMessage(msg.Type, new ArraySegment<byte>(w.CopyData()), producer, tx, peers,
                PeerExt.ChannelFor(msg.Type), msg.Index == 1 && msg.Flag ? DeliveryMethod.Unreliable : DeliveryMethod.ReliableOrdered);
        }
        LeopardStateMsg Baseline(ServerModCompatCoordinator source, ushort boat = 0) => source.BuildBaselineMessages(ModFeatures.Leopard, Guid.Empty, 1)
            .Select(b => b.Message).OfType<LeopardStateMsg>().Single(m => m.BoatIndex == boat && m.Kind == LeopardEventKind.Snapshot);
        Assert(Deliver(Cutter(0, true, 100, 10)), "reliable launch");
        Assert(Deliver(Cutter(1, true, 110, 11)), "active pose");
        Assert(Deliver(Cutter(0, false, 120, 12)), "reliable hoist");
        tx.Sent.Clear();
        Assert(!Deliver(Cutter(1, true, 115, 11)) && tx.Sent.Count == 0 && !Baseline(compat).Flag,
            "transient pose must never reactivate a hoisted cutter or enter late-join baseline");
        Assert(Deliver(Cutter(0, true, 130, 13)), "new reliable launch");
        tx.Sent.Clear();
        Assert(!Deliver(Cutter(1, true, 118, 99)) && tx.Sent.Count == 0 && Baseline(compat).X == 13,
            "previous launch pose cannot overwrite the new launch");
        Assert(Deliver(Cutter(1, true, 140, 14)) && Baseline(compat).X == 14, "fresh pose moves the newly active cutter");
        ulong latestOutput = tx.Sent.Select(p => p.Msg).OfType<LeopardStateMsg>().Last().ReadyMask;
        Assert(!Deliver(Cutter(1, true, 135, 98)) && Baseline(compat).X == 14, "out of order live pose cannot rewind baseline");
        var liveCut = compat.BuildBaselineMessages(ModFeatures.Leopard).Select(b => b.Message).OfType<LeopardStateMsg>().ToArray();
        Assert(liveCut.Length == 2 && liveCut[0].Kind == LeopardEventKind.CutterState && liveCut[0].Flag &&
            liveCut[0].ReadyMask == latestOutput && liveCut[1].Kind == LeopardEventKind.Snapshot && liveCut[1].Flag,
            "late join receives stamped reliable cut before ordinary snapshot");
        producer.LeopardLeaseTransfer = 17;
        Assert(!Deliver(Cutter(1, true, 145, 95)), "new scoped lease cannot inherit previous phase before a reliable cut");
        Assert(Deliver(Cutter(0, true, 150, 15)) && Deliver(Cutter(1, true, 151, 16)), "new scope reliable cut opens the pose lane");
        Assert(Deliver(Cutter(0, false, 149, 15)) && !Baseline(compat).Flag,
            "reliable hoist wins even if clock synchronization moves its tick backwards");
        Assert(Deliver(Cutter(0, true, 200, 21, 10000)), "sibling clone launch");
        Assert(!Deliver(Cutter(1, true, 145, 95)), "old canonical pose rejected after unrelated clone persist");
        var cold = new ServerModCompatCoordinator(db, cfg);
        Assert(!Baseline(cold).Flag && Baseline(cold, 10000).Flag, "cold restore keeps hoisted canonical and active clone separate");
        compat = cold;
        Assert(!Deliver(Cutter(1, true, 500, 94)) && !Baseline(compat).Flag, "cold restore cannot launch from a pose before current reliable state");
        Assert(Deliver(Cutter(0, true, 0, 20)), "legacy zero-stamp reliable launch still works");
        producer.LeopardLeaseTransfer++;
        Assert(Deliver(Cutter(1, true, 510, 22)) && Baseline(compat).X == 22,
            "legacy active cutter survives same-connection renewed scoped grant");
        Assert(Deliver(Cutter(0, false, 0, 23)), "legacy hoist");
        producer.LeopardLeaseTransfer++;
        Assert(!Deliver(Cutter(1, true, 520, 24)) && !Baseline(compat).Flag,
            "legacy pose cannot launch even after a renewed scope");
    }

    private static void TestLeopardCutterOutputOrder()
    {
        var cfg = new ServerConfig { WorldId = "leopard-cutter-output-order" };
        var db = WorldDatabase.CreateStarterWorld(cfg.WorldId, 0);
        var compat = new ServerModCompatCoordinator(db, cfg);
        var tx = new ModApiSmokeTransport();
        var original = new ModCompatSenderContext { SessionId = 11, NetId = 10, BubbleId = 1, BubbleEpoch = 1,
            IsPlaying = true, IsBubbleLeader = true, ModFeatures = ModFeatures.Leopard };
        var successor = new ModCompatSenderContext { SessionId = 12, NetId = 20, BubbleId = 1, BubbleEpoch = 2,
            IsPlaying = true, IsBubbleLeader = true, ModFeatures = ModFeatures.Leopard };
        var follower = new ModCompatSenderContext { SessionId = 13, NetId = 30, BubbleId = 1, BubbleEpoch = 1,
            IsPlaying = true, ModFeatures = ModFeatures.Leopard };
        LeopardStateMsg Publish(ModCompatSenderContext sender, byte index, ulong tick)
        {
            tx.Sent.Clear();
            sender.LeopardServerTick = 500; // same server tick, different producer clocks
            Assert(compat.HandleModMessage(new LeopardStateMsg { Kind = LeopardEventKind.CutterState, Index = index,
                Flag = true, ReadyMask = tick, X = (float)tick }, sender, tx, new[] { sender, follower }),
                "current producer's input accepted");
            return tx.Sent.Where(p => p.SessionId == follower.SessionId).Select(p => p.Msg).OfType<LeopardStateMsg>().Single();
        }
        var firstCut = Publish(original, 0, 1000);
        var firstPose = Publish(original, 1, 1001);
        var oldInFlight = Publish(original, 1, 1099);
        var order = new LeopardCutterOrder();
        Assert(order.ApplyTransition(true, firstCut.ReadyMask) && order.AcceptPose(firstPose.ReadyMask), "initial follower follows old producer");
        follower.BubbleEpoch++;
        var nextCut = Publish(successor, 0, 900);
        var nextPose = Publish(successor, 1, 901);
        Assert(order.ApplyTransition(true, nextCut.ReadyMask), "reliable successor cut accepted by same follower");
        Assert(!order.AcceptPose(oldInFlight.ReadyMask) && order.AcceptPose(nextPose.ReadyMask),
            "follower must reject old in-flight producer sample and accept the successor's lower input clock sample");
        Assert(firstCut.ReadyMask == 500 && nextCut.ReadyMask > oldInFlight.ReadyMask && nextPose.ReadyMask > nextCut.ReadyMask,
            "server stamps outgoing cut and pose monotonically across producer clocks");
        Assert(compat.BuildBaselineMessages(ModFeatures.Leopard).Select(b => b.Message).OfType<LeopardStateMsg>()
            .Single(m => m.Kind == LeopardEventKind.CutterState).ReadyMask == nextPose.ReadyMask,
            "late-join reliable cutter cut uses the server output floor");
        // A legacy producer may only publish its ordinary snapshot when taking over.
        follower.BubbleEpoch++;
        original.BubbleEpoch = follower.BubbleEpoch;
        original.LeopardServerTick = 499; // Even a backwards server clock correction cannot regress output.
        tx.Sent.Clear();
        Assert(compat.HandleModMessage(new LeopardStateMsg { Kind = LeopardEventKind.Snapshot, Flag = true },
            original, tx, new[] { original, follower }), "legacy snapshot-only successor accepted");
        var snapshotCut = tx.Sent.Where(p => p.SessionId == follower.SessionId).Select(p => p.Msg).OfType<LeopardStateMsg>().ToArray();
        Assert(snapshotCut.Length == 2 && snapshotCut[0].Kind == LeopardEventKind.CutterState &&
            snapshotCut[0].ReadyMask > nextPose.ReadyMask && snapshotCut[1].Kind == LeopardEventKind.Snapshot,
            "legacy snapshot-only phase change publishes a server-stamped reliable cut first");
        Assert(order.ApplyTransition(true, snapshotCut[0].ReadyMask) && !order.AcceptPose(nextPose.ReadyMask),
            "late pose from replaced producer cannot rewind a legacy snapshot phase");
    }

    private static void TestLeopardCutterAuthority(string root)
    {
        var cfg = new ServerConfig { WorldId = "leopard-cutter-authority", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), tx, cfg);
        var center = new Vector3(15, 0, 15);
        var far = new Vector3(9000, 0, 9000);
        var target = host.Database.AddStarterVessel(207, center);
        // AllocateBoatIndex gives a clone slot; model the canonical #207 explicitly.
        host.Database.VesselByBoatIndex.Remove(target.BoatIndex);
        target.BoatIndex = 207;
        host.Database.VesselByBoatIndex.Add(target.BoatIndex, target.VesselId);
        var other = host.Database.AddStarterVessel(207, far);
        WorldClientSession Join(uint sid, Vector3 pos)
        {
            var identity = IdentityCrypto.GenerateIdentity();
            var player = host.Database.GetOrCreatePlayer(identity.PlayerId, "Leopard fixture", "");
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = pos;
            uint id = AuthenticateModClient(host, tx, sid, identity, "Leopard fixture", null, out bool rejected);
            Assert(!rejected && id != 0, "fixture joins");
            var session = host.SessionsByIdInternal[sid];
            session.ModFeatures |= ModFeatures.Leopard;
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = id, Frame = CoordFrame.World, Pos = pos, Rot = Quaternion.identity });
            return session;
        }
        var own = Join(71, center);
        var distant = Join(72, far);
        var guest = Join(73, center);
        host.Tick(host.ClockMs + 2000L);
        ActiveBubble Near() => host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(own.NetId));
        ActiveBubble Far() => host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(distant.NetId));
        Assert(Near().LeaderNetId == own.NetId && Near().SimulatedBoatIndices.Contains(target.BoatIndex) &&
            Far().LeaderNetId == distant.NetId && !Far().SimulatedBoatIndices.Contains(target.BoatIndex), "fixture has two independent simulator groups");
        var launch = new LeopardStateMsg { Kind = LeopardEventKind.CutterState, Flag = true, ReadyMask = 100, X = 1 };
        SendModWireMsg(host, own.SessionId, launch);
        var launched = host.ModCompat.BuildBaselineMessages(ModFeatures.Leopard).Select(b => b.Message).OfType<LeopardStateMsg>().Single(m => m.BoatIndex == 0 && m.Kind == LeopardEventKind.Snapshot);
        Assert(launched.Flag, "canonical hull simulator can publish launch");
        Assert(host.ModCompat.BuildBaselineMessages(ModFeatures.Leopard).Select(b => b.Message).OfType<LeopardStateMsg>()
            .Single(m => m.BoatIndex == 0 && m.Kind == LeopardEventKind.CutterState).ReadyMask > launch.ReadyMask,
            "actual authenticated route stamps with server time, not the producer's input tick");
        SendModWireMsg(host, distant.SessionId, new LeopardStateMsg { Kind = LeopardEventKind.CutterState, Flag = true,
            ReadyMask = 101, BoatIndex = other.BoatIndex, X = 5 });
        Assert(host.ModCompat.BuildBaselineMessages(ModFeatures.Leopard).Select(b => b.Message).OfType<LeopardStateMsg>()
            .Single(m => m.BoatIndex == other.BoatIndex && m.Kind == LeopardEventKind.Snapshot).Flag,
            "independent clone simulator can still publish its own cutter");
        tx.Sent.Clear();
        SendModWireMsg(host, guest.SessionId, new LeopardStateMsg { Kind = LeopardEventKind.CutterHoistReq });
        Assert(tx.Sent.Any(p => p.SessionId == own.SessionId && p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.LeopardState),
            "ordinary member request reaches the exact current simulator");
        SendModWireMsg(host, distant.SessionId, new LeopardStateMsg { Kind = LeopardEventKind.CutterState, Flag = false, ReadyMask = 110 });
        var observed = host.ModCompat.BuildBaselineMessages(ModFeatures.Leopard).Select(b => b.Message).OfType<LeopardStateMsg>().Single(m => m.BoatIndex == 0 && m.Kind == LeopardEventKind.Snapshot);
        Assert(observed.Flag, "unrelated group cannot alter the cutter of a vessel it does not simulate");
        host.Handovers.BeginHandover(target.BoatIndex, target.VesselId, Near().BubbleId, Near().BubbleEpoch,
            own.NetId, distant.NetId, host.ClockMs);
        Assert(host.Handovers.HasActiveHandover(target.BoatIndex), "fixture freezes the hull during authority transfer");
        tx.Sent.Clear();
        SendModWireMsg(host, guest.SessionId, new LeopardStateMsg { Kind = LeopardEventKind.CutterHoistReq });
        Assert(!tx.Sent.Any(p => p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.LeopardState),
            "member requests wait for the frozen hull instead of reaching a former writer");
        SendModWireMsg(host, own.SessionId, new LeopardStateMsg { Kind = LeopardEventKind.CutterState, Flag = false, ReadyMask = 120 });
        Assert(host.ModCompat.BuildBaselineMessages(ModFeatures.Leopard).Select(b => b.Message).OfType<LeopardStateMsg>()
            .Single(m => m.BoatIndex == 0 && m.Kind == LeopardEventKind.Snapshot).Flag,
            "while the hull is frozen even the group leader cannot alter its cutter");
        Assert(host.Handovers.CancelBoat(target.BoatIndex), "fixture unfreezes the hull");
        SendModWireMsg(host, own.SessionId, new LeopardStateMsg { Kind = LeopardEventKind.CutterState, Flag = false, ReadyMask = 130 });
        Assert(!host.ModCompat.BuildBaselineMessages(ModFeatures.Leopard).Select(b => b.Message).OfType<LeopardStateMsg>()
            .Single(m => m.BoatIndex == 0 && m.Kind == LeopardEventKind.Snapshot).Flag,
            "stable current hull simulator resumes lifecycle publication");
    }
}