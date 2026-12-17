using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestDedicatedWalletTransferOrder(string root)
    {
        var config = new ServerConfig { WorldId = "wallet-transfer-order", Port = 0, UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams, SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice, ShareMods = false };
        using var transport = new LiteNetLibWorldTransport(10, 10000);
        Assert(transport.Start("127.0.0.1", 0, 4), "bind isolated wallet transfer UDP transport");
        using var host = new WorldServerHost(Path.Combine(root, config.WorldId), transport, config);
        using var giver = new TestUdpClient();
        using var recipient = new TestUdpClient();
        SpawnSelectMsg Pick(SpawnOptionsMsg _) => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 };
        JoinInteractiveClient(host, transport.BoundPort, config, giver, "Giver", Pick);
        JoinInteractiveClient(host, transport.BoundPort, config, recipient, "Recipient", Pick, giver);
        PumpUntilAll(() => host.PlayingCount == 2, 5000, host, giver, recipient);
        Assert(giver.ReceivedAll.OfType<HelloExtAckMsg>().Any(m => m.Mode != 0 &&
            (m.ServerFlags & (uint)HelloExtServerFlags.ExactMoneyOffers) == 0),
            "this test uses the old unnegotiated WalletDelta and MoneyTransfer messages");
        var source = host.Database.Players[giver.Identity.PlayerId].Currencies;
        var target = host.Database.Players[recipient.Identity.PlayerId].Currencies;
        source[0] = 100;
        target[0] = 10;
        MoneyTransferMsg Payment(int amount) => new MoneyTransferMsg
        {
            FromNetId = giver.AssignedNetId, ToNetId = recipient.AssignedNetId, Currency = 0, Amount = amount,
        };

        // Queue both packets before pumping the host. A native expense must
        // settle first even with a transfer ready on the same frame.
        giver.Send(new WalletDeltaMsg { Seq = 1u, Delta = new[] { -60, 0, 0, 0 } });
        Assert(giver.Peer.SendDedicatedWalletTransfer(Payment(75)), "queue a transfer after the native expense");
        PumpUntilAll(() => giver.ReceivedAll.OfType<MoneyTransferMsg>().Any(m => m.Returned), 3000, host, giver, recipient);
        Assert(source[0] == 40 && target[0] == 10 && !recipient.ReceivedAll.OfType<MoneyTransferMsg>().Any(),
            "transfer cannot spend a balance already reduced by the previous wallet delta");

        // A legitimate deposit before the same request provides enough money;
        // new lane is accepted by the same, unnegotiated server handler.
        giver.Send(new WalletDeltaMsg { Seq = 2u, Delta = new[] { 60, 0, 0, 0 } });
        Assert(giver.Peer.SendDedicatedWalletTransfer(Payment(75)), "queue the recipient transfer after the deposit");
        PumpUntilAll(() => recipient.ReceivedAll.OfType<MoneyTransferMsg>().Any(m => !m.Returned && m.Amount == 75),
            3000, host, giver, recipient);
        Assert(source[0] == 25 && target[0] == 85, "the admitted payment follows the deposit in order");

        // The old default channel remains accepted without new flags.
        giver.Send(Payment(1));
        PumpUntilAll(() => recipient.ReceivedAll.OfType<MoneyTransferMsg>().Any(m => !m.Returned && m.Amount == 1),
            3000, host, giver, recipient);
        Assert(source[0] == 24 && target[0] == 86, "interactive-channel legacy transfer remains usable");
    }
}
