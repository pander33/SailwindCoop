using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestCharacterDepartureSnapshot(string tempRoot)
    {
        var config = new ServerConfig
        {
            WorldId = "character-departure", Port = 0, UseRealStarterWorld = false, ShareMods = false,
        };
        string worldDir = Path.Combine(tempRoot, "character-departure");
        var identity = IdentityCrypto.GenerateIdentity();
        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 4), "bind final-state loopback transport");
            using (var host = new WorldServerHost(worldDir, transport, config))
            {
                var player = host.Database.GetOrCreatePlayer(identity.PlayerId, "Sailor", "");
                player.SupportKind = SupportAnchorKind.Shore;
                player.SupportPos = new Vector3(10f, 0f, 10f);
                for (int pass = 1; pass <= 2; pass++)
                    using (var client = new TestUdpClient(identity))
                    {
                        client.Connect(transport.BoundPort, config.WorldId, "Sailor");
                        PumpUntilAll(() => client.Peer?.ConnectionState == ConnectionState.Connected, 5000, host, client);
                        client.SendHello(config.WorldId, "Sailor", host.Checkpoints.TemplateSha256);
                        PumpUntilAll(() => client.BootstrapEnds == 1, 5000, host, client);
                        var flag = (uint)HelloExtServerFlags.CharacterOnDisconnect;
                        Assert(client.ReceivedAll.OfType<HelloExtAckMsg>().Any(ack => ack.Mode != 0 && (ack.ServerFlags & flag) != 0),
                            "the server must advertise this only for its actual UDP transport");
                        client.Send(new ClientBootstrapReadyMsg
                        {
                            SessionId = (ulong)pass, AppliedBaselineTick = client.BaselineTick, SceneLoadOk = true,
                        });
                        PumpUntilAll(() => client.SpawnGrants == 1 && client.CatchUpBarriers == 3, 5000, host, client);
                        client.Send(new CatchUpAckMsg { SubscriptionId = client.SubscriptionId, LastSeq = client.MaxBarrierSeq });
                        PumpUntilAll(() => host.PlayingCount == 1, 5000, host, client);

                        host.Tick(host.ClockMs + 1500L);
                        client.Send(new PlayerCharacterStateMsg { Food = 45f, Water = 55f });
                        PumpUntilAll(() => Math.Abs(player.Food - 45f) < 0.001f, 1500, host, client);
                        // This second periodic state normally falls inside the one-second rate limit.
                        client.Send(new PlayerCharacterStateMsg { Food = 60f, Water = 62f });
                        long until = Environment.TickCount64 + 40;
                        while (Environment.TickCount64 < until)
                        {
                            host.Tick(host.ClockMs);
                            client.Net.PollEvents();
                            System.Threading.Thread.Sleep(5);
                        }
                        Assert(Math.Abs(player.Food - 45f) < 0.001f, "periodic throttle must remain in effect");
                        if (pass == 1)
                        {
                            // Existing peers send no final snapshot and still disconnect normally.
                            client.Peer.Disconnect();
                            client.Net.Stop(sendDisconnectMessages: false);
                        }
                        else
                        {
                            client.Peer.Disconnect(CharacterDepartureWire.Write(new PlayerCharacterStateMsg
                            {
                                Food = 71f, Water = 81f,
                                Reputation = Enumerable.Repeat(700, PlayerCharacterStateMsg.ReputationSlotCount).ToArray(),
                            }));
                            client.Net.Stop(sendDisconnectMessages: false);
                        }
                        PumpUntilAll(() => host.PlayingCount == 0, 5000, host, client);
                        Assert(!player.IsOnline && Math.Abs(player.Food - (pass == 1 ? 45f : 71f)) < 0.001f &&
                            Math.Abs(player.Water - (pass == 1 ? 55f : 81f)) < 0.001f,
                            "final needs must be applied before marking the player offline");
                        Assert(!player.Reputation.Any(value => value == 700), "departure must not bypass normal reputation updates");
                    }
                host.DrainAndSave();
            }
        }
        using (var reloaded = new WorldServerHost(worldDir, new NullTransport(), config))
        {
            Assert(reloaded.Database.Players.TryGetValue(identity.PlayerId, out var saved) &&
                Math.Abs(saved.Food - 71f) < 0.001f && Math.Abs(saved.Water - 81f) < 0.001f,
                "received departure needs must survive normal checkpoint restart");
        }
    }
}
