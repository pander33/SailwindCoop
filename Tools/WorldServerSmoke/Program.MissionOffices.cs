using System;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static MissionOffice OfficeRow(short port, int slot, params int[] goods) =>
        new MissionOffice { Port = port, Slot = slot, Goods = goods };

    private static void TestMissionOfficeStock()
    {
        var goods = new[] { 64, 0, 64, 3, 64 };
        Assert(MissionOffice.Take(goods, 64, 2) == 2 && goods.SequenceEqual(new[] { 0, 0, 0, 3, 64 }),
            "a taken contract empties the first matching places only");
        Assert(MissionOffice.Take(goods, 64, 5) == 1 && MissionOffice.Take(goods, 9, 1) == 0, "an office gives no more than it holds");

        var office = new[] { 0, 7, 0, 0, 0, 0 };
        Assert(MissionOffice.FillEmpty(office, new[] { 1 }, new[] { 1, 2 }, n => n - 1) &&
            office.SequenceEqual(new[] { 1, 7, 1, 2, 2, 2 }),
            "the first half takes only goods that need no reputation, and goods already there stay");
        Assert(!MissionOffice.FillEmpty(office, new[] { 1 }, new[] { 1 }, n => 0), "a full office is not touched");
        Assert(!MissionOffice.FillEmpty(new int[4], new int[0], new int[0], n => 0), "an island without goods stays empty");

        EconomyStateMsg Wire(EconomyStateMsg sent)
        {
            var w = new NetDataWriter();
            sent.Serialize(w);
            var got = new EconomyStateMsg();
            var r = new NetDataReader(w.CopyData());
            got.Deserialize(r);
            Assert(r.AvailableBytes == 0, "the market packet must be read to its end");
            return got;
        }
        var full = Wire(new EconomyStateMsg { VanillaStock = true, MarketRevision = 4, AckSeq = 2, Offices = new[] { OfficeRow(33, 2, 64, 0, 64) } });
        Assert(full.MarketRevision == 4 && full.Offices.Single().Port == 33 && full.Offices[0].Slot == 2 &&
            full.Offices[0].Goods.SequenceEqual(new[] { 64, 0, 64 }), "office goods must survive the wire");
        Assert(Wire(new EconomyStateMsg { VanillaStock = true, Offices = new MissionOffice[0] }).Offices.Length == 0 &&
            Wire(new EconomyStateMsg { VanillaStock = true }).Offices == null,
            "no recorded office and no news about offices are different answers");

        var wd = new NetDataWriter();
        new EconomyDeltaMsg { Seq = 3, Takes = new[] { new MissionOfficeTake { Port = 33, Good = 64, Count = 4 } } }.Serialize(wd);
        var delta = new EconomyDeltaMsg();
        delta.Deserialize(new NetDataReader(wd.CopyData()));
        Assert(delta.Seq == 3 && delta.Takes.Single().Port == 33 && delta.Takes[0].Good == 64 && delta.Takes[0].Count == 4,
            "a taken contract must survive the wire");
    }

    private static WorldDatabase SeededMarketWithoutOffices()
    {
        var db = new WorldDatabase();
        ServerModCompatCoordinator.SeedVanillaMarket(db, new[] { new float[65] });
        return db;
    }

    private static void TestSharedMissionOffices(string root)
    {
        var config = new ServerConfig { WorldId = "shared-mission-offices", Port = 0, UseRealStarterWorld = false };
        var db = new WorldDatabase();
        var transport = new ModApiSmokeTransport();
        var market = new ServerModCompatCoordinator(db, config);
        ModCompatSenderContext Peer(uint id) => new ModCompatSenderContext
        {
            SessionId = id, NetId = id, PlayerId = Guid.NewGuid(), BubbleId = id, IsBubbleLeader = true, IsPlaying = true, ModFeatures = ModFeatures.None,
        };
        ModCompatSenderContext first = Peer(101), second = Peer(102);
        var peers = new[] { first, second };
        bool Send(ModCompatSenderContext from, INetMessage msg) => market.HandleModMessage(msg, from, transport, peers);
        EconomyStateMsg Last(ModCompatSenderContext to) => transport.Sent.Where(p => p.SessionId == to.SessionId)
            .Select(p => p.Msg).OfType<EconomyStateMsg>().Last();
        EconomyStateMsg Baseline(ServerModCompatCoordinator from) => from.BuildBaselineMessages(ModFeatures.None)
            .Select(i => i.Message).OfType<EconomyStateMsg>().Single();
        float[] Stock(float saffron) { var s = new float[65]; s[64] = saffron; return s; }

        market.SetPrimaryEconomyLeader(first.NetId);
        Assert(Send(first, new EconomyStateMsg
        {
            VanillaStock = true,
            Ports = new[]
            {
                new MarketPort { Port = 33, Bonus = float.NaN, Supply = Stock(0.59f) },
                new MarketPort { Port = 0, Bonus = float.NaN, Supply = Stock(-3f) },
            },
        }), "the market leader seeds the stock");
        Assert(Last(first).Offices != null && Last(first).Offices.Length == 0 && Baseline(market).Offices.Length == 0,
            "the server must say that it has no office goods yet, so that the leader can fill them");

        ulong revision = Last(first).MarketRevision;
        Assert(!Send(second, new EconomyStateMsg { VanillaStock = true, MarketRevision = revision, Offices = new[] { OfficeRow(33, 0, 64) } }),
            "only the market leader writes the offices");
        Assert(Send(first, new EconomyStateMsg
        {
            VanillaStock = true, MarketRevision = revision,
            Offices = new[] { OfficeRow(33, 1, 64, 64, 64), OfficeRow(0, 0, 3, 4) },
        }), "the market leader records the offices");
        var seeded = Last(second);
        Assert(seeded.Offices.Length == 2 && seeded.Ports.Single(p => p.Port == 33).Supply[64] == 15f,
            "the first record of the Saffron Island office also restores the stock for sale, for everybody");
        Assert(Baseline(market).Ports.Single(p => p.Port == 0).Supply[64] == -3f, "other islands keep their stock");

        // Bought out later: a further office record must not refill the shelf.
        Assert(Send(second, new EconomyDeltaMsg { Seq = 1, Changes = new[] { new MarketChange { Port = 33, Good = 64, Delta = -15f } } }),
            "another player buys the stock");
        Assert(Last(first).Offices == null, "a trade does not resend the offices");
        Assert(Send(first, new EconomyStateMsg { VanillaStock = true, MarketRevision = Last(first).MarketRevision,
            Offices = new[] { OfficeRow(33, 2, 64, 64, 64) } }) &&
            Baseline(market).Ports.Single(p => p.Port == 33).Supply[64] == 0f, "the stock is restored only once");

        // A contract taken by a player who does not lead the market.
        ulong old = Last(first).MarketRevision;
        Assert(Send(second, new EconomyDeltaMsg { Seq = 2, Takes = new[] { new MissionOfficeTake { Port = 33, Good = 64, Count = 2 } } }),
            "any player can take a contract");
        Assert(Last(second).AckSeq == 2 && Last(second).Offices.Single().Goods.SequenceEqual(new[] { 0, 0, 64 }) &&
            Last(first).Offices.Single().Goods.SequenceEqual(new[] { 0, 0, 64 }), "the taken goods leave the office for everybody");
        Assert(!Send(first, new EconomyStateMsg { VanillaStock = true, MarketRevision = old, Offices = new[] { OfficeRow(33, 2, 64, 64, 64) } }) &&
            Last(first).Offices.Single(o => o.Port == 33).Goods.SequenceEqual(new[] { 0, 0, 64 }),
            "a late record of the leader must not put the taken goods back");
        Assert(Send(second, new EconomyDeltaMsg { Seq = 3, Takes = new[] { new MissionOfficeTake { Port = 77, Good = 64, Count = 2 } } }) &&
            Last(second).AckSeq == 3, "an unknown office is acknowledged without a change");

        // The next leader and a restarted server continue with the same goods.
        market.SetPrimaryEconomyLeader(second.NetId);
        Assert(Baseline(market).Offices.Single(o => o.Port == 33).Goods.SequenceEqual(new[] { 0, 0, 64 }), "the next leader inherits the offices");
        var restarted = Baseline(new ServerModCompatCoordinator(db, config));
        Assert(restarted.Offices.Length == 2 && restarted.Offices.Single(o => o.Port == 33).Slot == 2 &&
            restarted.Offices.Single(o => o.Port == 33).Goods.SequenceEqual(new[] { 0, 0, 64 }), "the offices survive a restart");

        var rebound = new ServerModCompatCoordinator(db, config);
        rebound.BindDatabase(new WorldDatabase(), config);
        rebound.BindDatabase(SeededMarketWithoutOffices(), config);
        Assert(Baseline(rebound).Offices.Length == 0, "another world does not inherit the offices");

        ulong now = Baseline(market).MarketRevision;
        foreach (var bad in new[] { OfficeRow(33, 4, 64, 64, 64), OfficeRow(-1, 0, 1), OfficeRow(33, 0, -2), OfficeRow(33, 0, EconomyStateMsg.MaxGoods) })
            Assert(!Send(second, new EconomyStateMsg { VanillaStock = true, MarketRevision = now, Offices = new[] { bad } }), "a broken office row is refused");
        Assert(!Send(second, new EconomyStateMsg { VanillaStock = true, MarketRevision = now, Offices = new[] { OfficeRow(5, 0, 1), OfficeRow(5, 0, 1) } }),
            "one office cannot be written twice in one message");
    }
}
