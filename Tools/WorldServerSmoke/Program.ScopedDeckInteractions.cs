using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestScopedDeckInteractions(string root)
    {
        var wire = new CapturingTransport();
        var cfg = new ServerConfig { WorldId = "scoped-deck-interactions", Port = 0, RequireScopedAuthorityV1 = true };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Tick(50);
        var ship = host.Database.AddStarterVessel(101, new Vector3(20, 0, 20));

        WorldClientSession Join(uint sid, Vector3 pos, VesselRecord vessel = null)
        {
            var key = ScopedBegin(host, cfg, wire, sid, pos, vessel);
            ScopedSceneReady(host, key);
            ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
            Assert(host.Sessions.TryGetBySessionId(sid, out var s) && s.Stage == PeerJoinStage.Playing &&
                s.ScopedGrantSent, "all participants use ordinary authenticated scope admission");
            return s;
        }

        var first = Join(81, ship.RealPos, ship);
        var second = Join(82, ship.RealPos, ship);
        var distant = Join(83, new Vector3(5000, 0, 5000));
        host.Tick(100);
        Assert(first.Routing.BubbleId != 0 && first.Routing.BubbleId == second.Routing.BubbleId &&
            distant.Routing.BubbleId != first.Routing.BubbleId, "two shipmates and one independent bubble");
        var holder = first.Routing.IsBubbleLeader ? first : second;
        var follower = holder == first ? second : first;
        var offer = ScopedSent(wire, holder.SessionId, ScopedAuthorityOp.LeasePrepare).LastOrDefault(e =>
            ScopedAuthorityWire.TryLease(e, out var pending) && pending.Boat == ship.BoatIndex &&
            pending.Epoch == holder.Routing.BubbleEpoch);
        Assert(ScopedAuthorityWire.TryLease(offer, out var lease) && lease.Vessel == ship.VesselId &&
            lease.Generation == ship.Generation, "the current hull was proposed for this crew");
        ScopedSend(host, holder.SessionId, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease));
        Assert(host.CanPublishScopedVessel(holder, ship.BoatIndex) && !host.CanPublishScopedVessel(follower, ship.BoatIndex),
            "only the activated simulator publishes current hull state");

        const ushort index = 12;
        const uint layout = 0x1234ABCu;
        ControlEventMsg Event(InteractKind kind, bool open = false) => new ControlEventMsg
        {
            BoatIndex = ship.BoatIndex, Generation = ship.Generation, LayoutHash = layout,
            Index = index, Kind = kind, HatchOpen = open,
        };
        bool IsInteractionLane(CapturingTransport.CapturedPacket p) =>
            p.Channel == PeerExt.ChannelFor(MsgType.ControlEvent) && p.Method == DeliveryMethod.ReliableOrdered;

        wire.Sent.Clear();
        ScopedSend(host, follower.SessionId, Event(InteractKind.ActivateNoArg));
        var request = wire.Sent.Single(p => p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.ControlEvent);
        var relay = (RelayStampedEnvelopeMsg)request.Msg;
        Assert(request.SessionId == holder.SessionId && IsInteractionLane(request) &&
            relay.TrueSenderNetId == follower.NetId && relay.BubbleId == lease.Bubble && relay.BubbleEpoch == lease.Epoch &&
            !wire.Sent.Any(p => p.Msg is ControlEventMsg),
            "request is stamped for only the current receiver, not a local replay or broadcast");

        wire.Sent.Clear();
        ScopedSend(host, holder.SessionId, Event(InteractKind.HatchState, open: true));
        var quick = wire.Sent.Single(p => p.Msg is ControlEventMsg);
        var target = (ControlEventMsg)quick.Msg;
        Assert(quick.SessionId == follower.SessionId && IsInteractionLane(quick) && target.Kind == InteractKind.HatchState &&
            target.HatchOpen && target.Index == index && target.LayoutHash == layout && target.BoatIndex == ship.BoatIndex &&
            target.Generation == ship.Generation, "authoritative event carries the actual open target only to the same crew");

        wire.Sent.Clear();
        ScopedSend(host, holder.SessionId, new HatchSnapshotMsg
        {
            BoatIndex = ship.BoatIndex, Generation = ship.Generation, LayoutHash = layout, Index = index, Open = false,
        });
        var quiet = wire.Sent.Single(p => p.Msg is HatchSnapshotMsg);
        var baseline = (HatchSnapshotMsg)quiet.Msg;
        Assert(quiet.SessionId == follower.SessionId && quiet.Channel == PeerExt.ChannelFor(MsgType.HatchSnapshot) &&
            quiet.Method == DeliveryMethod.ReliableOrdered && !baseline.Open && baseline.Index == index &&
            baseline.LayoutHash == layout && baseline.BoatIndex == ship.BoatIndex && baseline.Generation == ship.Generation,
            "quiet baseline is an absolute target, not a click, and stays in the same scope");
    }
}
