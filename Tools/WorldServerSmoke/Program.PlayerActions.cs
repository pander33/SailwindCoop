using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

internal static partial class Program
{
    // One player request of the web panel, through the same JSON text as the real file exchange.
    private static Row PanelCall(WorldServerHost host, string mode, string action, Guid player, Row target,
        string op = null, string fingerprint = null, params (string Key, object Value)[] extra)
        => host.RunPanelRpc(PanelRequest(mode, action, player, target, op, fingerprint, extra));

    private static Row PanelRequest(string mode, string action, Guid player, Row target,
        string op = null, string fingerprint = null, params (string Key, object Value)[] extra)
    {
        var req = new Row
        {
            ["version"] = 1, ["entity"] = "player", ["mode"] = mode, ["action"] = action,
            ["id"] = player.ToString("N"), ["port"] = -1,
        };
        if (target != null) req["target"] = target;
        if (op != null) req["operationId"] = op;
        if (fingerprint != null) req["fingerprint"] = fingerprint;
        foreach (var pair in extra) req[pair.Key] = pair.Value;
        return SimpleJson.ParseObject(SimpleJson.SerializeObject(req));
    }

    private static bool Blocked(Row reply, string code)
        => reply.TryGetValue("blocked", out object raw) && raw is System.Collections.IEnumerable codes &&
           codes.Cast<object>().Any(c => (string)c == code);

    private static bool IsClear(Row reply)
        => reply.TryGetValue("blocked", out object raw) && !((System.Collections.IEnumerable)raw).Cast<object>().Any();

    private static string ErrorOf(Row reply) => SimpleJson.GetString(reply, "error", "");
    private static bool Applied(Row reply) => SimpleJson.GetBool(reply, "applied", false);
    private static string NewOp() => Guid.NewGuid().ToString("N");

    private static PlayerRecord AddShorePlayer(WorldServerHost host, string name, Vector3 pos)
    {
        var player = host.Database.GetOrCreatePlayer(Guid.NewGuid(), name, "");
        player.HasCompletedInitialSpawn = true;
        Array.Clear(player.Currencies, 0, player.Currencies.Length); // no starting money
        player.SupportKind = SupportAnchorKind.Shore;
        player.SupportPos = pos;
        return player;
    }

    private static void TestPlayerMoveNearPlayer(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "player-card-move", Port = 0, DurableCommandWorld = true };
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), new NullTransport(), cfg);
        var a = AddShorePlayer(host, "Ivan", EconomyEngine.MerchantAnchor(0));
        var b = AddShorePlayer(host, "Maria", EconomyEngine.MerchantAnchor(0) + new Vector3(5000, 0, 0));
        var near = new Row { ["nearPlayerId"] = b.PlayerId.ToString("N") };

        void NearestTo(Vector3 where, string what)
        {
            var reply = PanelCall(host, "preview", "evacuate", a.PlayerId, near);
            Assert(WorldPortCatalog.FindNearestPort(where, out var port, out float distance), "fixture port");
            Assert(Convert.ToInt32(reply["portId"]) == port.PortIndex, what + ": nearest port of the target");
            Assert(Math.Abs(Convert.ToDouble(reply["distanceMeters"]) - distance) < 1000 &&
                (string)reply["distanceFrom"] == "target" && (string)reply["nearPlayer"] == b.Name, what + ": distance is shown");
            Assert(IsClear(reply), what + ": not blocked");
        }

        NearestTo(b.SupportPos, "shore");
        var preview = PanelCall(host, "preview", "evacuate", a.PlayerId, near);
        Assert((string)((Row)preview["player"])["id"] == a.PlayerId.ToString("N") && (string)preview["world"] == host.Database.WorldId,
            "preview names the moved player and the world");
        Assert(Blocked(PanelCall(host, "preview", "evacuate", a.PlayerId, new Row { ["nearPlayerId"] = a.PlayerId.ToString("N") }), "self"),
            "a player cannot be moved to themselves");
        Assert(ErrorOf(PanelCall(host, "preview", "evacuate", a.PlayerId, new Row { ["nearPlayerId"] = NewOp() })) == "invalid" &&
            ErrorOf(PanelCall(host, "preview", "evacuate", a.PlayerId, new Row { ["nearPlayerId"] = "Maria" })) == "invalid",
            "unknown target player");

        // On a boat SupportPos is a point inside the hull, never a place in the world.
        var boat = host.Database.Vessels.Values.First(v => !v.IsStored);
        boat.RealPos = EconomyEngine.MerchantAnchor(1) + new Vector3(3000, 0, 0);
        b.SupportKind = SupportAnchorKind.Vessel; b.SupportVesselId = boat.VesselId;
        b.SupportBoatIndex = boat.BoatIndex; b.SupportPos = new Vector3(1, 2, 3);
        NearestTo(boat.RealPos, "boat");
        boat.IsStored = true;
        Assert(Blocked(PanelCall(host, "preview", "evacuate", a.PlayerId, near), "targetPosition"), "a stored boat gives no position");
        boat.IsStored = false;

        var plain = PanelCall(host, "preview", "evacuate", a.PlayerId, new Row { ["portId"] = 0 });
        Assert(Convert.ToInt32(plain["portId"]) == 0 && (string)plain["distanceFrom"] == "player" &&
            Convert.ToDouble(plain["distanceMeters"]) >= 0 && (string)plain["nearPlayer"] == "", "a named port shows the player's own distance");

        preview = PanelCall(host, "preview", "evacuate", a.PlayerId, near);
        string op = NewOp();
        Assert(ErrorOf(PanelCall(host, "apply", "evacuate", a.PlayerId, new Row { ["portId"] = Convert.ToInt32(preview["portId"]) },
            op, (string)preview["fingerprint"])) == "conflict", "the confirmed target is part of the fingerprint");
        Assert(Applied(PanelCall(host, "apply", "evacuate", a.PlayerId, near, op, (string)preview["fingerprint"])) &&
            a.SupportKind == SupportAnchorKind.Shore && a.LastVisitedPort == Convert.ToInt32(preview["portId"]), "moved");
    }

    private static Row Money(int currency, int delta) => new Row { ["currency"] = currency, ["delta"] = delta };

    private static void TestPlayerWallet(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "player-card-wallet", Port = 0, DurableCommandWorld = true };
        string world = Path.Combine(tempRoot, cfg.WorldId);
        Guid id;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var p = AddShorePlayer(host, "Ivan", EconomyEngine.MerchantAnchor(0));
            id = p.PlayerId;
            p.Currencies[1] = 100;
            Row Preview(Row target) => PanelCall(host, "preview", "wallet", id, target);

            var preview = Preview(Money(1, 50));
            Assert(Convert.ToInt32(preview["before"]) == 100 && Convert.ToInt32(preview["after"]) == 150 && IsClear(preview) &&
                !SimpleJson.GetBool(preview, "shared", true) && (string)((Row)preview["player"])["id"] == id.ToString("N") &&
                (string)preview["world"] == cfg.WorldId, "preview shows the balance before and after");
            Assert(p.Currencies[1] == 100, "a preview changes nothing");

            string op = NewOp(), print = (string)preview["fingerprint"];
            Assert(ErrorOf(PanelCall(host, "apply", "wallet", id, Money(1, 500), op, print)) == "conflict" && p.Currencies[1] == 100,
                "another amount than the confirmed one is refused");
            var applied = PanelCall(host, "apply", "wallet", id, Money(1, 50), op, print);
            Assert(Applied(applied) && Convert.ToInt32(applied["after"]) == 150 && p.Currencies[1] == 150, "money given");
            var again = PanelCall(host, "apply", "wallet", id, Money(1, 50), op, print);
            Assert(Applied(again) && (string)again["world"] == cfg.WorldId && p.Currencies[1] == 150, "a repeated request does not pay twice");
            Assert(ErrorOf(PanelCall(host, "apply", "wallet", id, Money(1, 50), op, new string('a', 64))) == "conflict", "a used operation id cannot carry another change");
            Assert(Applied(PanelCall(host, "operation", "wallet", id, null, op)), "receipt is found");

            preview = Preview(Money(1, -30));
            Assert(Applied(PanelCall(host, "apply", "wallet", id, Money(1, -30), NewOp(), (string)preview["fingerprint"])) && p.Currencies[1] == 120, "money taken");
            Assert(p.Currencies[0] == 0 && p.Currencies[2] == 0 && p.Currencies[3] == 0, "other currencies are untouched");

            var poor = Preview(Money(1, -500));
            Assert(Blocked(poor, "insufficient") &&
                ErrorOf(PanelCall(host, "apply", "wallet", id, Money(1, -500), NewOp(), (string)poor["fingerprint"])) == "conflict" && p.Currencies[1] == 120,
                "a balance never goes below zero");
            Assert(Blocked(Preview(Money(1, int.MaxValue)), "overflow"), "a balance never overflows");
            foreach (var bad in new[] { Money(1, 0), Money(4, 5), Money(-1, 5), new Row { ["delta"] = 5 }, new Row { ["currency"] = 1 }, null })
                Assert(ErrorOf(Preview(bad)) == "invalid", "incomplete or impossible request");
            Assert(ErrorOf(PanelCall(host, "preview", "wallet", Guid.NewGuid(), Money(1, 5))) == "invalid", "unknown player");
            Assert(host.WriteEmbeddedCheckpoint() != null, "checkpoint");
        }
        Assert(ErrorOf(WorldServerHost.OfflineVesselAdmin(world, cfg, PanelRequest("preview", "wallet", id, Money(1, 5)))) == "onlineOnly" &&
            ErrorOf(WorldServerHost.OfflineVesselAdmin(world, cfg, PanelRequest("apply", "wallet", id, Money(1, 5), NewOp(), "x"))) == "onlineOnly",
            "a stopped server changes no money");
    }

    private static void TestPlayerWalletStale(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "player-card-wallet-stale", Port = 0, DurableCommandWorld = true };
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), new NullTransport(), cfg);
        var p = AddShorePlayer(host, "Ivan", EconomyEngine.MerchantAnchor(0));
        p.Currencies[0] = 100;
        var preview = PanelCall(host, "preview", "wallet", p.PlayerId, Money(0, 50));
        p.Currencies[0]++;
        string op = NewOp();
        Assert(ErrorOf(PanelCall(host, "apply", "wallet", p.PlayerId, Money(0, 50), op, (string)preview["fingerprint"])) == "conflict" && p.Currencies[0] == 101,
            "a balance changed after the preview is not overwritten");
        Assert(ErrorOf(PanelCall(host, "operation", "wallet", p.PlayerId, null, op)) == "unknown", "a refused change leaves no receipt");
    }

    private static void TestPlayerWalletShared(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "player-card-wallet-shared", Port = 0, DurableCommandWorld = true, UseRealStarterWorld = false };
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), transport, cfg);
        var mate = IdentityCrypto.GenerateIdentity();
        uint net = AuthenticateModClient(host, transport, 92, mate, "Maria", Array.Empty<ModRegistrationRecord>(), out bool rejected);
        Assert(!rejected && net != 0, "fixture joins");
        var online = host.Database.Players[mate.PlayerId];
        var offline = AddShorePlayer(host, "Ivan", EconomyEngine.MerchantAnchor(0));
        var crew = host.Database.Crews[online.CrewId];
        crew.Name = "Seagull"; crew.IsExplicitTeam = true; crew.UseSharedTreasury = true; crew.Treasury[2] = 10;
        crew.MemberPlayerIds.Add(offline.PlayerId); offline.CrewId = crew.CrewId;
        offline.Currencies[2] = 7;

        var preview = PanelCall(host, "preview", "wallet", offline.PlayerId, Money(2, 40));
        Assert(SimpleJson.GetBool(preview, "shared", false) && (string)preview["crew"] == "Seagull" &&
            Convert.ToInt32(preview["before"]) == 10 && Convert.ToInt32(preview["after"]) == 50, "the shared treasury is named");
        transport.Sent.Clear();
        Assert(Applied(PanelCall(host, "apply", "wallet", offline.PlayerId, Money(2, 40), NewOp(), (string)preview["fingerprint"])), "applied");
        Assert(crew.Treasury[2] == 50 && offline.Currencies[2] == 7, "only the treasury changes");
        Assert(transport.Sent.Any(s => s.SessionId == 92 && s.Msg is WalletStateMsg w && w.Shared && w.Currency[2] == 50), "the online crewmate sees the new balance");

        // Leaving the shared treasury between preview and confirmation is another wallet.
        preview = PanelCall(host, "preview", "wallet", offline.PlayerId, Money(2, 1));
        crew.UseSharedTreasury = false; offline.Currencies[2] = 50;
        Assert(ErrorOf(PanelCall(host, "apply", "wallet", offline.PlayerId, Money(2, 1), NewOp(), (string)preview["fingerprint"])) == "conflict" &&
            offline.Currencies[2] == 50, "the wallet kind is part of the confirmation");
    }

    private static void TestPlayerWalletRestart(string tempRoot)
    {
        foreach (string mode in new[] { ServerConfig.CrewModeSoloTeams, ServerConfig.CrewModeSingleCrew })
        {
            var cfg = new ServerConfig { WorldId = "player-card-wallet-" + mode, Port = 0, DurableCommandWorld = true, CrewMode = mode };
            string world = Path.Combine(tempRoot, cfg.WorldId), op = NewOp();
            bool single = mode == ServerConfig.CrewModeSingleCrew;
            Guid id;
            int Balance(WorldServerHost host)
            {
                var player = host.Database.Players[id];
                return (single ? host.Database.Crews[player.CrewId].Treasury : player.Currencies)[0];
            }
            using (var host = new WorldServerHost(world, new NullTransport(), cfg))
            {
                var p = AddShorePlayer(host, "Ivan", EconomyEngine.MerchantAnchor(0));
                id = p.PlayerId;
                if (single)
                {
                    var crew = new CrewRecord { CrewId = Guid.NewGuid(), Name = "All", IsGlobalSingleCrew = true, LeaderPlayerId = id };
                    crew.MemberPlayerIds.Add(id); host.Database.Crews[crew.CrewId] = crew; p.CrewId = crew.CrewId;
                }
                Assert(host.WriteEmbeddedCheckpoint() != null, "checkpoint before the change");
                var preview = PanelCall(host, "preview", "wallet", id, Money(0, 150));
                Assert(SimpleJson.GetBool(preview, "shared", !single) == single, mode + ": wallet kind");
                Assert(Applied(PanelCall(host, "apply", "wallet", id, Money(0, 150), op, (string)preview["fingerprint"])) && Balance(host) == 150, mode + ": applied");
                host.SimulateCrashDispose();
            }
            using (var host = new WorldServerHost(world, new NullTransport(), cfg))
            {
                Assert(Balance(host) == 150, mode + ": the journal restores the balance once, got " + Balance(host));
                Assert(Applied(PanelCall(host, "operation", "wallet", id, null, op)), mode + ": the receipt survives");
            }
        }
    }
}
