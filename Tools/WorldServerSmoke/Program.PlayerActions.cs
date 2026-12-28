using System;
using System.IO;
using System.Linq;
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
}
