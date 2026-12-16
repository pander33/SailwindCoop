using System;
using System.IO;
using System.Linq;
using System.Text;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestDedicatedTreasuryAndRetiredRoutes(string tempRoot)
    {
        var db = WorldDatabase.CreateStarterWorld("dedicated-treasury", 0);
        Guid owner = Guid.NewGuid();
        PlayerRecord player = db.GetOrCreatePlayer(owner, "Owner", "", sharedTreasuryDefault: true);
        CrewRecord crew = db.Crews[player.CrewId];
        Assert(crew.IsGlobalSingleCrew && crew.UseSharedTreasury, "Expected a shared single_crew fixture");
        int[] personal = { 11, 12, 13, 14 };
        int[] treasury = { 100, 200, 300, 400 };
        player.Currencies = (int[])personal.Clone();
        crew.Treasury = (int[])treasury.Clone();
        int[] ReadWallet(bool fullWorldExport) =>
            JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(owner, db.ServerTick, fullWorldExport)).Player.Currencies;

        Assert(ReadWallet(false).SequenceEqual(treasury) && ReadWallet(true).SequenceEqual(treasury),
            "Join and full export must serialize the same active shared treasury");
        crew.IsGlobalSingleCrew = false;
        Assert(ReadWallet(true).SequenceEqual(treasury), "A one-member explicit team still shares its treasury");
        crew.IsExplicitTeam = false;
        Assert(ReadWallet(true).SequenceEqual(personal), "An implicit solo crew keeps its personal wallet");
        crew.MemberPlayerIds.Add(Guid.NewGuid());
        Assert(ReadWallet(true).SequenceEqual(treasury), "Multi-member crews export the active treasury");
        crew.UseSharedTreasury = false;
        Assert(ReadWallet(true).SequenceEqual(personal) && player.Currencies.SequenceEqual(personal) &&
               crew.Treasury.SequenceEqual(treasury), "Export must not overwrite either source wallet");

        Assert((byte)MsgType.RodState == 80 && !MessageDirection.IsBubbleBroadcastState(MsgType.RodState) &&
               !MessageDirection.AcceptOnWorldServer(MsgType.RodState, true, true) &&
               !MessageDirection.AcceptOnWorldServer(MsgType.RodState, true, false),
            "Retired rod frames must stay reserved and closed to both leaders and members");

        var transport = new CapturingTransport();
        var config = new ServerConfig { WorldId = "legacy-shop", Port = 0, UseRealStarterWorld = false };
        using var host = new WorldServerHost(Path.Combine(tempRoot, config.WorldId), transport, config);
        var session = new WorldClientSession { SessionId = 7, PlayerId = owner, Stage = PeerJoinStage.LoadingBootstrap };
        var shopper = host.Database.GetOrCreatePlayer(owner, "Shopper", "");
        shopper.Currencies[0] = 1000;
        var wallet = (int[])shopper.Currencies.Clone();
        uint revision = host.Database.DomainRevision;
        ulong operation = host.Wal.LastOperationId;
        int items = host.Database.Items.Count;
        transport.Sent.Clear();
        void Submit(ShopKind kind)
        {
            var request = new ShopRequestMsg { Kind = kind, PrefabIndex = 88, InstanceId = kind == ShopKind.Buy ? 0 : 1 };
            var ctx = new PacketDispatchContext(session, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                request.Type, request, default, 0, 0);
            Assert(host.Dispatcher.TryDispatchDecoded(in ctx), "Legacy shop compatibility handler must remain registered");
        }

        Submit(ShopKind.Buy);
        Assert(transport.Sent.Count == 0, "Loading peers must not receive shop responses");
        session.Stage = PeerJoinStage.Playing;
        Submit(ShopKind.Buy);
        Submit(ShopKind.Sell);
        Assert(transport.Sent.Count == 2 && transport.Sent.All(p =>
               p.SessionId == session.SessionId && p.Channel == PeerExt.MarketChannel &&
               p.Msg is OperationReceiptMsg r && r.Status == (byte)OperationReceiptStatus.Rejected &&
               r.OperationId == 0 && r.ClientRequestGuid == Guid.Empty && r.DomainRevision == revision &&
               Encoding.UTF8.GetString(r.ResultPayload) == "Legacy ShopRequest is disabled."),
            "Legacy buys and sales must return explicit rejections only to the requester");
        Assert(host.Wal.LastOperationId == operation && host.Database.DomainRevision == revision &&
               host.Database.Items.Count == items && shopper.Currencies.SequenceEqual(wallet) &&
               !host.Database.Markets[1].Shelves.First(s => s.SlotKey == 0).Sold,
            "Legacy shop requests must not change the WAL, wallet, stock or items");
        Assert(host.Dispatcher.IsDecodedRegistered(MsgType.ShopTaken), "Vanilla ShopTaken must remain available");
    }
}
