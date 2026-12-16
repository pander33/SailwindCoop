using System;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestEoTraderVisual()
    {
        const ModFeatures feature = EoTraderVisualMsg.Feature;
        var db = WorldDatabase.CreateDefault("eo-traders");
        var config = new ServerConfig { PinFirstClientMods = false };
        var compat = new ServerModCompatCoordinator(db, config);
        var wire = new ModApiSmokeTransport();
        ModCompatSenderContext Peer(uint id, uint bubble, bool leader, ModFeatures features = feature) =>
            new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = leader, NetId = id,
                SessionId = 50 + id, BubbleId = bubble, ModFeatures = features };
        var authority = Peer(2, 1, true);
        var observer = Peer(3, 1, false);
        var otherCrew = Peer(4, 2, true);
        var legacy = Peer(5, 1, false, ModFeatures.EconomyOverhaul);
        var peers = new[] { authority, observer, otherCrew, legacy };
        var row = new EoTraderVisualMsg.Entry
        {
            Id = 0, Rig = "Al'Ankh:sailing", RealPos = new Vector3(100, 1, 150),
            Rotation = Quaternion.identity, Lit = true, Good = 7
        };
        var view = new EoTraderVisualMsg { Sequence = 1, Actors = new[] { row } };

        Assert(!compat.HandleModMessage(view, authority, wire, peers), "unassigned authority may not originate EO traders");
        compat.SetPrimaryEconomyLeader(authority.NetId);
        Assert(!compat.HandleModMessage(view, observer, wire, peers) &&
            !compat.HandleModMessage(view, otherCrew, wire, peers), "only elected authority may originate EO traders");
        view.Source = otherCrew.NetId;
        Assert(!compat.HandleModMessage(view, authority, wire, peers), "not a client-chosen source");
        view.Source = 0;
        var old = view.Center;
        view.Center = new Vector3(10000, 0, 10000);
        Assert(!compat.HandleModMessage(view, authority, wire, peers), "authority cannot claim a different port");
        view.Center = old;
        Assert(MessageDirection.AcceptOnWorldServer(MsgType.EoTraderVisual, true, true) &&
            MessageDirection.Accept(MsgType.EoTraderVisual, receiverIsHost: false, senderHandshaked: true) &&
            !MessageDirection.Accept(MsgType.EoTraderVisual, receiverIsHost: true, senderHandshaked: true),
            "dedicated routing and Classic host-to-guest only direction");

        byte[] raw = Protocol.Write(view).CopyData().Skip(1).ToArray();
        Assert(compat.HandleModMessage(view.Type, raw, authority, wire, peers), "production wire accepted");
        var recipients = wire.Sent.Where(packet => packet.Msg is EoTraderVisualMsg).ToArray();
        Assert(recipients.Length == 2 && recipients.Select(packet => packet.SessionId).OrderBy(id => id).SequenceEqual(
                new[] { observer.SessionId, otherCrew.SessionId }.OrderBy(id => id)) &&
            recipients.All(packet => ((EoTraderVisualMsg)packet.Msg).Actors.Single().Id == 0 &&
                ((EoTraderVisualMsg)packet.Msg).Source == authority.NetId),
            "same native NPC identity reaches two co-located crews, not legacy peers or publisher");
        Assert(!compat.HandleModMessage(view, authority, wire, peers), "stale/repeated authority frame");
        var late = compat.BuildBaselineMessages(feature, bubbleId: 3).Select(item => item.Message).OfType<EoTraderVisualMsg>().Single();
        Assert(late.Source == authority.NetId && late.Covers(new Vector3(500, 100, -500)) &&
            !late.Covers(new Vector3(30000, 0, 1000)), "late join has scoped author view; another port stays native");
        Assert(!compat.BuildBaselineMessages(legacy.ModFeatures).Any(item => item.Message is EoTraderVisualMsg),
            "legacy client receives no new packet even at catch-up");
        var lease = new EoTraderVisualLease();
        Assert(lease.Receive(late, 10) && !lease.Receive(late, 12) && lease.Current(13) == late && lease.Current(14) == null,
            "stale/timed-out frames don't keep the old port projected");
        var empty = new EoTraderVisualMsg { Source = late.Source, Sequence = late.Sequence + 1 };
        Assert(lease.Receive(empty, 15) && !lease.Current(15).Covers(Vector3.zero), "explicit empty withdrawal does not suppress native actors");
        wire.Sent.Clear();
        compat.OnPeerDisconnected(authority.NetId, wire, peers);
        var withdrawals = wire.Sent.Select(packet => packet.Msg).OfType<EoTraderVisualMsg>().ToArray();
        Assert(withdrawals.Length == 2 && withdrawals.All(x => x.Source == authority.NetId && x.Actors.Length == 0) &&
            !compat.BuildBaselineMessages(feature).Any(item => item.Message is EoTraderVisualMsg),
            "immediate withdrawal and no stale late join baseline after publisher disconnect");
        compat.SetPrimaryEconomyLeader(otherCrew.NetId);
        Assert(!compat.BuildBaselineMessages(feature).Any(item => item.Message is EoTraderVisualMsg) &&
            !compat.HandleModMessage(view, authority, wire, peers) &&
            compat.HandleModMessage(view, otherCrew, wire, peers),
            "handoff clears old server visuals, accepts new generation and does not persist NPCs");
        wire.Sent.Clear();
        compat.SetPrimaryEconomyLeader(authority.NetId, wire, peers);
        var handoff = wire.Sent.Select(packet => packet.Msg).OfType<EoTraderVisualMsg>().ToArray();
        Assert(handoff.Length == 2 && handoff.All(x => x.Source == otherCrew.NetId && x.Actors.Length == 0) &&
            !compat.BuildBaselineMessages(feature).Any(item => item.Message is EoTraderVisualMsg),
            "normal authority replacement withdraws immediately and invalidates the late-join cache");
        compat.CargoPriceGridActive = true;
        Assert(!compat.HandleModMessage(view, otherCrew, wire, peers) &&
            !compat.BuildBaselineMessages(feature).Any(item => item.Message is EoTraderVisualMsg),
            "a fixed server price grid does not opt into native trader visuals");
    }
}
