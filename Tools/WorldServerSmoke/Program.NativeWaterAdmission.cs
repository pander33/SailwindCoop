using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestCanonicalNativeWaterAdmission(string root)
    {
        var config = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), Port = 0, ShareMods = false };
        using var udp = new LiteNetLibWorldTransport(10, 10000);
        Assert(udp.Start("127.0.0.1", 0, 4), "bind Dedicated loopback UDP");
        using var host = new WorldServerHost(Path.Combine(root, config.WorldId), udp, config,
            prelockedCheckpoints: null, standardStandaloneWorlds: true);
        Assert(host.Database.RequiresNativeWater, "native water comes from the canonical world profile; no test config opt-in");

        TestUdpClient MakeClient(bool v2) => new TestUdpClient
        {
            SupportsInteractiveSpawn = true,
            PendingCompleteNativeConsumption = true,
            PendingDeckCharts = true,
            PendingGameBuild = "1.0.4",
            PendingCoreFeatures = ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
                HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.ExactMoneyOffers |
                HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.ScopedItemStreamsV1,
            SupportsNativeWaterReceiptV2 = v2,
        };
        using var old = MakeClient(v2: false);
        using var current = MakeClient(v2: true);
        var clients = new[] { old, current };
        void Wait(Func<bool> done) => PumpUntilAll(done, 5000, host, clients);
        foreach (var client in clients)
            client.Connect(udp.BoundPort, config.WorldId, "Water skipper");
        Wait(() => clients.All(client => client.Peer.ConnectionState == ConnectionState.Connected));
        foreach (var client in clients)
            client.SendHello(config.WorldId, "Water skipper", host.Checkpoints.TemplateSha256);

        Wait(() => old.WasDisconnected && current.ReceivedSpawnOptions.Count == 1);
        Assert(old.LastRejectReason == RejectReason.ModVersionMismatch &&
            old.ReceivedAll.OfType<RejectMsg>().Any(r => r.Detail.Contains("water transfer adapter")) &&
            old.ReceivedAll.OfType<HelloExtAckMsg>().All(ack => ack.Mode == 0) &&
            old.SpawnGrants == 0 && old.BootstrapBegins == 0 &&
            !host.Database.Players.ContainsKey(old.Identity.PlayerId),
            "old client with all previous capabilities is refused specifically for water before creating a profile or loading a save");
        var acks = current.ReceivedAll.OfType<HelloExtAckMsg>().ToArray();
        Assert(acks.Length == 2 && acks[0].Mode == 0 && acks[1].Mode == 1 &&
            acks.All(ack => ack.HasCurrentNativeWaterContract),
            "current client receives the same water receipt contract at challenge and grant, then reaches normal spawn selection");
    }
}
