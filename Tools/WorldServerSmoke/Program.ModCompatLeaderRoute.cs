using System.Collections.Generic;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestOptionalModLeaderDelivery()
    {
        const ModFeatures both = ModFeatures.SailorsKeepsakes | ModFeatures.Leopard;
        var compat = new ServerModCompatCoordinator(new WorldDatabase(), new ServerConfig());
        var tx = new CapturingTransport { CaptureEnvelopePayload = true };
        var logs = new List<string>();
        compat.OptionalRouteLog = logs.Add;
        ModCompatSenderContext Peer(uint session, uint id, bool leads, ModFeatures features) => new ModCompatSenderContext
        {
            SessionId = session, NetId = id, BubbleId = 3, BubbleEpoch = 5,
            IsBubbleLeader = leads, IsPlaying = true, ModFeatures = features,
        };
        var first = Peer(11, 2, false, both);
        var second = Peer(12, 3, false, both);
        var leader = Peer(13, 4, true, ModFeatures.None);
        var spare = Peer(14, 5, false, both);
        ModCompatSenderContext[] peers = { first, second, leader, spare };
        var request = new KeepsakeStateMsg { Kind = KeepsakeKind.MjolnirStorm, X = 1, Y = 2, Z = 3 };
        var reply = new KeepsakeStateMsg { Kind = request.Kind, HolderInstanceId = 1, X = 1, Y = 2, Z = 3 };
        var oar = new LeopardStateMsg { Kind = LeopardEventKind.OarInput };
        bool Deliver(INetMessage msg, ModCompatSenderContext sender, byte channel, DeliveryMethod method)
        {
            var bytes = new NetDataWriter();
            msg.Serialize(bytes);
            return compat.HandleDeliveredModMessage(msg.Type, new System.ArraySegment<byte>(bytes.Data, 0, bytes.Length),
                sender, tx, peers, channel, method);
        }
        bool Apply(INetMessage msg, ModCompatSenderContext sender) => Deliver(msg, sender, PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered);
        void Forward(INetMessage msg, ModCompatSenderContext sender, ModCompatSenderContext target)
        {
            tx.Sent.Clear();
            Assert(Apply(msg, sender), "a supported route must handle " + msg.Type);
            var wire = tx.Sent.Single();
            var env = wire.Msg as RelayStampedEnvelopeMsg;
            var encoded = new NetDataWriter(); msg.Serialize(encoded);
            Assert(wire.SessionId == target.SessionId && wire.Channel == PeerExt.ChannelFor(msg.Type) && wire.Method == DeliveryMethod.ReliableOrdered &&
                env != null && env.InnerMsgType == msg.Type && env.InnerPayload.SequenceEqual(encoded.CopyData()) && env.TrueSenderNetId == sender.NetId &&
                env.BubbleId == sender.BubbleId && env.BubbleEpoch == sender.BubbleEpoch, "wrong target or envelope");
            tx.Sent.Clear();
        }
        void NoForward(INetMessage msg, ModCompatSenderContext sender)
        {
            tx.Sent.Clear();
            Assert(!Apply(msg, sender) && tx.Sent.Count == 0, "an ineligible recipient or sender must not forward " + msg.Type);
        }
        void NoReceipt(ModCompatSenderContext sender)
        {
            tx.Sent.Clear(); Apply(reply, sender);
            Assert(tx.Sent.Count == 0, "an unmatched request produced a receipt");
        }
        void Receipt(ModCompatSenderContext sender, ModCompatSenderContext target)
        {
            tx.Sent.Clear();
            Assert(Apply(reply, sender) && tx.Sent.Count == 1 && tx.Sent[0].SessionId == target.SessionId &&
                tx.Sent[0].Msg is KeepsakeStateMsg result && result.Kind == request.Kind && result.HolderInstanceId == 1,
                "the receipt belongs only to its original requester on its current connection");
        }

        // All players share one bubble. A compatible non-leader cannot stand in for its elected simulator.
        NoForward(request, first); NoForward(oar, first);
        leader.ModFeatures = ModFeatures.Leopard;
        NoForward(request, first); Forward(oar, first, leader);
        leader.ModFeatures = ModFeatures.SailorsKeepsakes;
        NoForward(oar, first); NoReceipt(leader);
        first.ModFeatures = ModFeatures.None;
        NoForward(request, first); NoForward(oar, first);
        first.ModFeatures = leader.ModFeatures = both;
        leader.IsPlaying = false;
        NoForward(request, first); NoForward(oar, first);
        leader.IsPlaying = true; leader.BubbleId++;
        NoForward(request, first); NoForward(oar, first);
        leader.BubbleId--; leader.BubbleEpoch++;
        NoForward(request, first); NoForward(oar, first);
        leader.BubbleEpoch--; NoReceipt(leader);
        tx.Sent.Clear();
        Assert(!Deliver(request, first, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered) &&
            !Deliver(request, first, PeerExt.InteractiveChannel, DeliveryMethod.Sequenced) && tx.Sent.Count == 0, "wrong request lane was accepted");
        Forward(request, first, leader);
        Assert(!Deliver(reply, leader, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered) &&
            !Deliver(reply, leader, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable) && tx.Sent.Count == 0, "wrong ACK lane consumed a request");
        Receipt(leader, first);

        // A request forwarded before the change is not an entitlement to a response from the successor.
        Forward(request, first, leader);
        var successor = Peer(21, 6, true, both);
        peers = new[] { first, second, successor, spare };
        compat.OnActiveBubblesChanged(new[] { 3u }, new Dictionary<uint, uint> { [3] = successor.NetId }, tx, peers);
        NoReceipt(successor);
        Forward(request, second, successor);
        NoReceipt(leader); // late old authority cannot consume the successor's queued request
        Receipt(successor, second);
        Forward(oar, second, successor);

        // Same actor, different connection: the old ordered reply must not go to the new client,
        // nor consume the second guest's next reply when the two requests share a location.
        Forward(request, first, successor);
        var rejoined = Peer(31, first.NetId, false, both);
        peers = new[] { rejoined, second, successor };
        compat.OnMjolnirSessionClosed(first.SessionId);
        compat.OnPeerDisconnected(first.NetId, tx, peers);
        Forward(request, second, successor);
        NoReceipt(successor); Receipt(successor, second);
        Forward(request, rejoined, successor); Receipt(successor, rejoined);

        // A successful requester receives the result and local FX once. The raw FX goes to the
        // other compatible players, never the simulator or a missing/different-bubble receiver.
        var effect = new KeepsakeStateMsg { Kind = request.Kind, Flag = true, X = request.X, Y = request.Y, Z = request.Z };
        var withoutMod = Peer(46, 9, false, ModFeatures.Leopard);
        var elsewhere = Peer(47, 10, false, both); elsewhere.BubbleId = 4;
        var oldEpoch = Peer(48, 11, false, both); oldEpoch.BubbleEpoch--;
        peers = new[] { rejoined, second, successor, withoutMod, elsewhere, oldEpoch };
        Forward(request, rejoined, successor);
        reply.Flag = true; Receipt(successor, rejoined);
        tx.Sent.Clear(); Assert(Apply(effect, successor) && tx.Sent.Count == 1 && tx.Sent[0].SessionId == second.SessionId,
            "a successful summon should notify its requester exactly once; only other compatible viewers get FX");

        // A late completion issued by the same live leader socket cannot be distinguished by
        // wire fields after an epoch turnover. Do not assign it to the next click at this spot.
        Forward(request, rejoined, successor);
        foreach (var member in peers) if (member.BubbleId == 3) member.BubbleEpoch++;
        compat.OnActiveBubblesChanged(new[] { 3u, 4u }, new Dictionary<uint, uint> { [3] = successor.NetId }, tx, peers);
        NoForward(request, second); NoForward(request, second);
        Assert(logs.Count == 1 && logs[0].Contains("Move slightly"), "waiting at an ambiguous position should explain a safe retry once");
        var elsewhereRequest = new KeepsakeStateMsg { Kind = request.Kind, X = request.X + 1, Y = request.Y, Z = request.Z };
        Forward(elsewhereRequest, second, successor);
        NoReceipt(successor);
        Forward(request, second, successor); // the optional old FX need not arrive before accepting work
        tx.Sent.Clear(); Assert(Apply(effect, successor) && tx.Sent.Count == 0, "old successful FX leaked into the next assignment");
        reply.Flag = false; Receipt(successor, second);

        // A private positive receipt can precede roster turnover while its raw FX is in flight.
        // The replacement requester cannot receive its old connection's result or exclusion.
        Forward(request, rejoined, successor); reply.Flag = true; Receipt(successor, rejoined);
        var again = Peer(49, rejoined.NetId, false, both); again.BubbleEpoch = successor.BubbleEpoch;
        peers = new[] { again, second, successor };
        compat.OnMjolnirSessionClosed(rejoined.SessionId);
        compat.OnPeerDisconnected(rejoined.NetId, tx, peers);
        tx.Sent.Clear(); Assert(Apply(effect, successor) && tx.Sent.Select(s => s.SessionId).OrderBy(n => n)
            .SequenceEqual(new[] { second.SessionId, again.SessionId }.OrderBy(n => n)), "new connection inherited old FX exclusion");

        // Reconnecting the leader releases its old coordinate immediately; no future envelope
        // from the previous authenticated socket can consume a newly accepted request.
        Forward(request, second, successor);
        var newLeader = Peer(60, successor.NetId, true, both); newLeader.BubbleEpoch = successor.BubbleEpoch + 1;
        second.BubbleEpoch = again.BubbleEpoch = newLeader.BubbleEpoch;
        peers = new[] { again, second, newLeader };
        compat.OnMjolnirSessionClosed(successor.SessionId);
        compat.OnPeerDisconnected(successor.NetId, tx, peers);
        Forward(request, again, newLeader); NoReceipt(successor);
        reply.Flag = false; Receipt(newLeader, again);

        // A position-only old success need not emit its cosmetic message (the client checks
        // StormHost again). A fresh ordered receipt fences the absent old FX, not a timer.
        Forward(request, again, newLeader);
        foreach (var member in peers) member.BubbleEpoch++;
        compat.OnActiveBubblesChanged(new[] { 3u }, new Dictionary<uint, uint> { [3] = newLeader.NetId }, tx, peers);
        reply.Flag = true; NoReceipt(newLeader);
        Forward(request, second, newLeader); Receipt(newLeader, second);
        tx.Sent.Clear(); Assert(Apply(effect, newLeader) && tx.Sent.Count == 1 && tx.Sent[0].SessionId == again.SessionId,
            "an absent old effect must not suppress the new result's subsequent effect");

        // At the per-socket cap a new position is refused, not substituted for an ambiguous
        // old one. A new leader is independent even if the former socket has 64 missing ACKs.
        for (int i = 0; i < 64; i++)
            Forward(new KeepsakeStateMsg { Kind = request.Kind, X = 100 + i }, again, newLeader);
        second.BubbleEpoch++; again.BubbleEpoch++; newLeader.BubbleEpoch++;
        compat.OnActiveBubblesChanged(new[] { 3u }, new Dictionary<uint, uint> { [3] = newLeader.NetId }, tx, peers);
        var capped = new KeepsakeStateMsg { Kind = request.Kind, X = 100 };
        var newSpot = new KeepsakeStateMsg { Kind = request.Kind, X = 999 };
        NoForward(newSpot, second); NoForward(capped, second);
        newLeader.IsBubbleLeader = false; second.IsBubbleLeader = true;
        foreach (var member in peers) member.BubbleEpoch++;
        compat.OnActiveBubblesChanged(new[] { 3u }, new Dictionary<uint, uint> { [3] = second.NetId }, tx, peers);
        Forward(capped, again, second);
        var absentAck = new KeepsakeStateMsg { Kind = request.Kind, HolderInstanceId = 1, X = 100 };
        tx.Sent.Clear(); Assert(Apply(absentAck, newLeader) && tx.Sent.Count == 0, "old socket paid a successor's requester");
        tx.Sent.Clear(); Assert(Apply(absentAck, second) && tx.Sent.Count == 1 && tx.Sent[0].SessionId == again.SessionId,
            "new simulator was blocked by the old socket's full quota");

        KeepsakeStateMsg At(float x, int holder = 0, bool flag = false) =>
            new KeepsakeStateMsg { Kind = request.Kind, X = x, HolderInstanceId = holder, Flag = flag };
        void Decide(float x, bool success, ModCompatSenderContext simulator, ModCompatSenderContext target)
        {
            tx.Sent.Clear();
            Assert(Apply(At(x, 1, success), simulator) && tx.Sent.Count == 1 && tx.Sent[0].SessionId == target.SessionId,
                "position " + x + ": wrong decision");
        }
        void Viewers(float x, ModCompatSenderContext simulator, params uint[] viewers)
        {
            tx.Sent.Clear();
            Assert(Apply(At(x, 0, true), simulator) && tx.Sent.Select(s => s.SessionId).OrderBy(n => n).SequenceEqual(viewers.OrderBy(n => n)),
                "position " + x + ": wrong FX recipients");
        }

        // A simulator can omit optional FX for every genuine success. This must not spend any
        // of the 64 unresolved positions, even if it happens more than 64 times without reconnect.
        for (int i = 0; i < 80; i++)
        {
            Forward(At(1000 + i), again, second);
            Decide(1000 + i, true, second, again);
        }
        // A matched negative on another spot also separates earlier FX from a new local effect;
        // even at the exact same spot, a negative never inherits the preceding summoner exclusion.
        Forward(At(1080), newLeader, second); Decide(1080, false, second, newLeader);
        Viewers(1079, second, again.SessionId, newLeader.SessionId);
        Forward(At(1080), again, second); Decide(1080, true, second, again);
        Forward(At(1080), newLeader, second); Decide(1080, false, second, newLeader);
        Viewers(1080, second, again.SessionId, newLeader.SessionId);

        // A different connection's genuine receipt or an unmatched ACK on this one is not
        // a separator. This success still excludes the original summoner exactly once.
        Forward(At(1081), again, second); Decide(1081, true, second, again);
        tx.Sent.Clear(); Assert(Apply(At(101, 1), newLeader) && Apply(At(9191, 1), second) && tx.Sent.Count == 0,
            "a stale or unmatched receipt was routed");
        Viewers(1081, second, newLeader.SessionId);

        // Separating cosmetic traffic never retires a real decision at some other position.
        Forward(At(1082), again, second);
        foreach (var member in peers) member.BubbleEpoch++;
        compat.OnActiveBubblesChanged(new[] { 3u }, new Dictionary<uint, uint> { [3] = second.NetId }, tx, peers);
        Forward(At(1083), again, second); Decide(1083, false, second, again);
        NoForward(At(1082), again);
        tx.Sent.Clear(); Assert(Apply(At(1082, 1, true), second) && tx.Sent.Count == 0, "a revoked decision was delivered");
        Forward(At(1082), newLeader, second);
        Viewers(1082, second); // its optional old FX was sent before a newer decision existed
        Decide(1082, false, second, newLeader);
    }
}
