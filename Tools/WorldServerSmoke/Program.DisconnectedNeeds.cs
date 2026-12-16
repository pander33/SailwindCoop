using System;
using System.IO;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestDisconnectedPlayerNeedsFrozen(string tempRoot)
    {
        var config = new ServerConfig
        {
            WorldId = "disconnected-needs", Port = 0, UseRealStarterWorld = false, ShareMods = false,
        };
        var a = IdentityCrypto.GenerateIdentity();
        var b = IdentityCrypto.GenerateIdentity();
        var position = EconomyEngine.MerchantAnchor(0);
        var transport = new ModApiSmokeTransport();
        string worldDir = Path.Combine(tempRoot, "disconnected-needs");

        using (var host = new WorldServerHost(worldDir, transport, config))
        {
            host.Database.AddStarterVessel(10, position);
            var pa = host.Database.GetOrCreatePlayer(a.PlayerId, "Away", "");
            var pb = host.Database.GetOrCreatePlayer(b.PlayerId, "Awake", "");
            pa.SupportKind = pb.SupportKind = SupportAnchorKind.Shore;
            pa.SupportPos = pb.SupportPos = position;

            uint netA = AuthenticateModClient(host, transport, 80, a, "Away",
                Array.Empty<ModRegistrationRecord>(), out bool rejected);
            Assert(!rejected, "offline-needs player A admitted");
            uint netB = AuthenticateModClient(host, transport, 81, b, "Awake",
                Array.Empty<ModRegistrationRecord>(), out rejected);
            Assert(!rejected, "offline-needs player B admitted");
            SendModWireMsg(host, 80, new PlayerStateMsg
            {
                NetId = netA, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity,
            });
            SendModWireMsg(host, 81, new PlayerStateMsg
            {
                NetId = netB, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity,
            });
            host.Tick(host.ClockMs + 2000L);

            SendModWireMsg(host, 80, new PlayerCharacterStateMsg
            {
                Food = 71.5f, FoodDebt = 84f, Water = 63.25f, Sleep = 58f, SleepDebt = 77f,
                Vitamins = 42f, Protein = 51f, Alcohol = 2.5f,
                TobaccoWhite = 1.25f, TobaccoGreen = 0.5f, TobaccoBlack = 0.75f, TobaccoBrown = 0.25f,
                LastVisitedPort = 4,
            });
            AssertNeedsFrozen(pa, "after PlayerCharacterState");

            host.OnPeerDisconnected(80u, "test-disconnect");
            Assert(!pa.IsOnline && pa.CurrentNetId == 0, "player A disconnected");

            // Player B stays online and sleeps; the server fast-forwards the world while A is away.
            double startHours = host.Database.GameDay * 24.0 + host.Database.TimeOfDay;
            byte sleepingFlags = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants | SleepPresenceMsg.Timeskip;
            for (int i = 0; i < 700; i++)
            {
                if (i % 100 == 0)
                    SendModWireMsg(host, 81, new SleepPresenceMsg { Flags = sleepingFlags });
                host.Tick(host.ClockMs);
            }
            double elapsedHours = host.Database.GameDay * 24.0 + host.Database.TimeOfDay - startHours;
            Assert(elapsedHours > 4.0, "expected offline window to include a sleep fast-forward, got " +
                elapsedHours.ToString("F2") + "h");
            AssertNeedsFrozen(pa, "after sleep fast-forward while offline");

            JoinBootstrapData reconnect = JoinBootstrapCodec.Decode(
                host.Database.BuildJoinBootstrapRaw(a.PlayerId, host.Database.ServerTick));
            AssertNeedsFrozen(reconnect.Player, "reconnect bootstrap");

            host.DrainAndSave();
        }

        using (var reloaded = new WorldServerHost(worldDir, new NullTransport(), config))
        {
            Assert(reloaded.Database.Players.TryGetValue(a.PlayerId, out PlayerRecord restored) && restored != null,
                "player A record restored after checkpoint restart");
            AssertNeedsFrozen(restored, "after checkpoint restart");
        }
    }

    private static void AssertNeedsFrozen(PlayerRecord p, string site)
    {
        Assert(p != null, site + ": missing player record");
        Assert(Math.Abs(p.Food - 71.5f) < 0.001f && Math.Abs(p.FoodDebt - 84f) < 0.001f &&
            Math.Abs(p.Water - 63.25f) < 0.001f && Math.Abs(p.Sleep - 58f) < 0.001f &&
            Math.Abs(p.SleepDebt - 77f) < 0.001f && Math.Abs(p.Vitamins - 42f) < 0.001f &&
            Math.Abs(p.Protein - 51f) < 0.001f && Math.Abs(p.Alcohol - 2.5f) < 0.001f &&
            Math.Abs(p.Tobacco - 1.25f) < 0.001f && Math.Abs(p.TobaccoGreen - 0.5f) < 0.001f &&
            Math.Abs(p.TobaccoBlack - 0.75f) < 0.001f && Math.Abs(p.TobaccoBrown - 0.25f) < 0.001f,
            site + ": needs changed for disconnected player (food=" + p.Food + " water=" + p.Water +
            " sleep=" + p.Sleep + " sleepDebt=" + p.SleepDebt + " foodDebt=" + p.FoodDebt +
            " vitamins=" + p.Vitamins + " protein=" + p.Protein + " alcohol=" + p.Alcohol + ")");
    }
}
