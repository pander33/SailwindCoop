using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestDedicatedTradeEpochRouting(string tempRoot)
    {
        const string world = "harbour";
        var cfg = new ServerConfig { WorldId = world, Port = 0, UseRealStarterWorld = false };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, "trade-epoch-routing"), wire, cfg);
        host.Database.WorldEpoch = 5;
        var bubble = new ActiveBubble { BubbleId = 3, BubbleEpoch = 2, LeaderNetId = 2 };
        ((IDictionary<uint, ActiveBubble>)host.Clusterer.CurrentBubbles).Add(bubble.BubbleId, bubble);
        var routing = (Dictionary<uint, PeerEndpointInfo>)typeof(WorldServerHost).GetField("_routingByNetId",
            BindingFlags.Instance | BindingFlags.NonPublic).GetValue(host);

        WorldClientSession Player(uint id)
        {
            var p = host.Database.GetOrCreatePlayer(Guid.NewGuid(), "Fixture " + id, "");
            var session = new WorldClientSession { NetId = id, SessionId = id + 10, PlayerId = p.PlayerId, Stage = PeerJoinStage.Playing };
            session.Routing.NetId = id;
            session.Routing.PeerSessionId = session.SessionId;
            session.Routing.BubbleId = bubble.BubbleId;
            session.Routing.BubbleEpoch = bubble.BubbleEpoch;
            session.Routing.IsPlaying = true;
            session.Routing.IsBubbleLeader = id == bubble.LeaderNetId;
            host.Sessions.ById.Add(session.SessionId, session);
            host.Sessions.ByNetId.Add(id, session);
            routing.Add(id, session.Routing);
            bubble.MemberNetIds.Add(id);
            return session;
        }

        var leader = Player(2);
        var seller = Player(3);
        uint itemId = host.Database.AllocateItemId();
        var cargo = new ItemRecord { ItemId = itemId, PrefabIndex = 42, OwnerPlayerId = seller.PlayerId, AccessMode = ItemAccessMode.Public };
        host.Database.Items.Add(itemId, cargo);
        var sellerWallet = host.Database.Players[seller.PlayerId].Currencies;
        var balance = (int[])sellerWallet.Clone();
        ulong lastOp = host.Database.LastOperationId;
        Guid prior = TradeWorldIdentity.DeriveDedicated(world, 4);
        Guid current = TradeWorldIdentity.DeriveDedicated(world, 5);
        TradePurchaseMsg Batch(Guid scope) => new TradePurchaseMsg
        {
            World = scope, Trade = Guid.NewGuid(),
            Sales = new[] { new TradeSaleLine { Instance = (int)itemId, Prefab = cargo.PrefabIndex } },
        };
        TradeSaleMsg Sale(Guid scope) => new TradeSaleMsg
        {
            World = scope, Sale = Guid.NewGuid(), Instance = (int)itemId, Prefab = cargo.PrefabIndex,
        };
        wire.Sent.Clear();
        SendModWireMsg(host, seller.SessionId, Batch(prior));
        SendModWireMsg(host, seller.SessionId, Sale(prior));
        Assert(wire.Sent.Count == 0 && host.Database.LastOperationId == lastOp && sellerWallet.SequenceEqual(balance) &&
            cargo.Placement != ItemPlacementKind.Tombstone, "Old-world trades neither relay nor change server state");
        SendModWireMsg(host, seller.SessionId, Batch(current));
        SendModWireMsg(host, seller.SessionId, Sale(current));
        Assert(wire.Sent.Count == 2 && wire.Sent.All(p => p.SessionId == leader.SessionId) &&
            wire.Sent[0].Msg is RelayStampedEnvelopeMsg first && first.InnerMsgType == MsgType.TradePurchase &&
            wire.Sent[1].Msg is RelayStampedEnvelopeMsg second && second.InnerMsgType == MsgType.TradeSale,
            "Same-epoch legacy trade requests still reach the current leader");
        Assert(host.Database.LastOperationId == lastOp && sellerWallet.SequenceEqual(balance) &&
            cargo.Placement != ItemPlacementKind.Tombstone, "A relay alone is not a committed server transaction");
    }
}
