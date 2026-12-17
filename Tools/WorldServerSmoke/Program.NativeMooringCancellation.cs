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
    private static void TestNativeMooringCancellationRoute(string root)
    {
        const uint leaderSession = 61, actorSession = 62, neighborSession = 63;
        var cfg = new ServerConfig { WorldId = "native-mooring-cancel", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), transport, cfg);
        var center = new Vector3(20f, 0f, 15f);
        var vessel = host.Database.AddStarterVessel(10, center);
        uint Join(uint sid, string name)
        {
            var identity = IdentityCrypto.GenerateIdentity();
            var player = host.Database.GetOrCreatePlayer(identity.PlayerId, name, "");
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = center;
            uint netId = AuthenticateModClient(host, transport, sid, identity, name, null,
                out bool rejected, gameVersion: "1.0.3");
            Assert(!rejected && netId != 0, "native cancellation fixture player joins");
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = netId, Frame = CoordFrame.World,
                Pos = center, Rot = Quaternion.identity });
            return netId;
        }
        uint lead = Join(leaderSession, "Mooring simulator");
        uint actor = Join(actorSession, "Mooring thrower");
        host.Tick(host.ClockMs + 2000L);
        var before = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(actor));
        Assert(before.LeaderNetId == lead && before.SimulatedBoatIndices.Contains(vessel.BoatIndex), "same actual simulator controls test hull");
        uint bubble = before.BubbleId, epoch = before.BubbleEpoch;
        uint neighbor = Join(neighborSession, "Nearby sailor");
        host.Tick(host.ClockMs + 2000L);
        var after = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(actor));
        Assert(after.BubbleId == bubble && after.BubbleEpoch > epoch && after.LeaderNetId == lead &&
            after.MemberNetIds.Contains(neighbor), "unrelated member advances only the current route epoch");
        var cancel = new MooringCarryCancelMsg
        {
            BoatIndex = vessel.BoatIndex, Generation = vessel.Generation, LayoutHash = 1289, Index = 1,
            PreviousLeader = lead, PickupRequestId = 105, Bubble = bubble, Epoch = epoch,
        };
        bool Relays() => transport.Sent.Any(p => p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == cancel.Type);
        void Silent(uint from)
        {
            transport.Sent.Clear();
            SendModWireMsg(host, from, cancel);
            Assert(!Relays(), "different authority, generation, or stale route cannot reconcile an old hold");
        }
        Silent(actorSession);
        cancel.Epoch = after.BubbleEpoch;
        cancel.PreviousLeader = neighbor;
        Silent(actorSession);
        cancel.PreviousLeader = lead;
        cancel.Generation++;
        Silent(actorSession);
        cancel.Generation--;
        Silent(leaderSession);
        transport.Sent.Clear();
        var body = new NetDataWriter();
        cancel.Serialize(body);
        host.OnPacketReceived(actorSession, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable,
            cancel.Type, new ArraySegment<byte>(body.CopyData()));
        Assert(!Relays(), "no cancellation on an unordered lane");

        SendModWireMsg(host, actorSession, cancel);
        var packet = transport.Sent.Single(p => p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == cancel.Type);
        var routed = (RelayStampedEnvelopeMsg)packet.Msg;
        var decoded = (MooringCarryCancelMsg)Protocol.ReadBody(routed.InnerMsgType,
            new NetDataReader(routed.InnerPayload, 0, routed.InnerPayload.Length));
        Assert(packet.SessionId == leaderSession && packet.Channel == PeerExt.InteractiveChannel &&
            packet.Method == DeliveryMethod.ReliableOrdered && routed.TrueSenderNetId == actor &&
            routed.BubbleEpoch == after.BubbleEpoch && decoded.PickupRequestId == cancel.PickupRequestId,
            "the real server entry point relays only to the same current simulator with the authenticated actor and old pickup ID");
    }
}
