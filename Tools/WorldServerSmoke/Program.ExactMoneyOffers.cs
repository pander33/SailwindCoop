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
    private static void TestExactHandOfferRelay(string root)
    {
        var config = new ServerConfig { WorldId = "money-offer-terms", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, config.WorldId), tx, config);
        var shore = WorldServerHost.GoldRockHandInCenter;
        uint Join(uint sid, bool exact)
        {
            var identity = IdentityCrypto.GenerateIdentity();
            var player = host.Database.GetOrCreatePlayer(identity.PlayerId, "Sailor " + sid, "");
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = shore;
            var net = AuthenticateModClient(host, tx, sid, identity, player.Name, null, out bool rejected,
                coreFeatures: exact ? HelloExtClientFeatures.ExactMoneyOffers : HelloExtClientFeatures.None);
            var ack = tx.Sent.Where(s => s.SessionId == sid).Select(s => s.Msg).OfType<HelloExtAckMsg>().Last(x => x.Mode != 0);
            Assert(!rejected && net != 0 && ((ack.ServerFlags & (uint)HelloExtServerFlags.ExactMoneyOffers) != 0) == exact,
                "hand offers negotiate per peer without a protocol bump or mandatory upgrade");
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World,
                Pos = shore, Rot = Quaternion.identity });
            return net;
        }
        uint giver = Join(61, true), taker = Join(62, true), old = Join(63, false);
        host.Tick(host.ClockMs + 2000L);
        Assert(host.Clusterer.CurrentBubbles.Values.Single().MemberNetIds.Count == 3, "the route has three peers in range");
        ulong before = host.Database.LastOperationId;
        Guid generation = Guid.NewGuid();
        MoneyOfferMsg Create(uint to, MoneyOfferKind kind) => new MoneyOfferMsg
        {
            ToNetId = to, Kind = kind, Currency = 2, Amount = 75,
            Generation = kind >= MoneyOfferKind.OfferExact ? generation : Guid.Empty,
        };
        bool Relays(uint sid, uint targetSid, uint actor, MoneyOfferMsg offer)
        {
            tx.Sent.Clear();
            SendModWireMsg(host, sid, offer);
            var sent = tx.Sent.Where(s => s.Msg is MoneyOfferMsg).ToArray();
            if (sent.Length == 0) return false;
            var relayed = (MoneyOfferMsg)sent.Single().Msg;
            Assert(sent[0].SessionId == targetSid && sent[0].Channel == PeerExt.MarketChannel &&
                sent[0].Method == DeliveryMethod.ReliableOrdered && relayed.Kind == offer.Kind &&
                relayed.FromNetId == actor && relayed.Terms.Same(offer.Terms), "recipient sees the exact authenticated terms");
            return true;
        }
        Assert(Relays(61, 62, giver, Create(taker, MoneyOfferKind.OfferExact)) &&
            Relays(62, 61, taker, Create(giver, MoneyOfferKind.ReceivedExact)) &&
            Relays(62, 61, taker, Create(giver, MoneyOfferKind.TakeExact)), "two capable endpoints agree on the exact offer");
        bool RefusedOnlyToGiver(uint target, MoneyOfferKind reason)
        {
            tx.Sent.Clear();
            var sentOffer = Create(target, MoneyOfferKind.OfferExact);
            sentOffer.FromNetId = taker; // the relay overwrites the wire actor
            SendModWireMsg(host, 61, sentOffer);
            var packet = tx.Sent.Single(s => s.Msg is MoneyOfferMsg);
            var refusal = (MoneyOfferMsg)packet.Msg;
            return packet.SessionId == 61 && packet.Channel == PeerExt.MarketChannel &&
                packet.Method == DeliveryMethod.ReliableOrdered && refusal.Kind == reason &&
                refusal.ToNetId == giver && refusal.FromNetId == target && refusal.Terms.Same(sentOffer.Terms) &&
                !tx.Sent.Any(s => s.Msg is MoneyTransferMsg);
        }
        Assert(RefusedOnlyToGiver(old, MoneyOfferKind.UpgradeRequiredExact) &&
            RefusedOnlyToGiver(0xFFFFu, MoneyOfferKind.UnavailableExact),
            "unsupported or absent recipients receive no offer; the giver is told why and no money moves");
        Assert(!Relays(62, 61, taker, Create(giver, MoneyOfferKind.UpgradeRequiredExact)) &&
            !Relays(63, 61, old, Create(giver, MoneyOfferKind.OfferExact)) &&
            !Relays(61, 62, giver, Create(taker, MoneyOfferKind.Offer)) &&
            Relays(63, 61, old, Create(giver, MoneyOfferKind.Offer)) &&
            Relays(61, 63, giver, Create(old, MoneyOfferKind.Take)),
            "older initiators can be accepted by new receivers but not impersonate a relay or downgrade a capable pair");
        tx.Sent.Clear();
        var request = Create(taker, MoneyOfferKind.OfferExact);
        var wire = new NetDataWriter();
        request.Serialize(wire);
        host.OnPacketReceived(61, PeerExt.ChannelFor(request.Type), DeliveryMethod.Unreliable, request.Type,
            new ArraySegment<byte>(wire.CopyData()));
        Assert(!tx.Sent.Any(s => s.Msg is MoneyOfferMsg || s.Msg is MoneyTransferMsg) &&
            host.Database.LastOperationId == before, "offer frames never settle money and ignore unreliable exact terms");
    }
}
