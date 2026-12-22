using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestWorldServerDiceRoute(string root)
    {
        const uint owner = 67, guest = 68, viewer = 69, far = 70, returned = 71;
        var cfg = new ServerConfig { WorldId = "dice-worldserver", Port = 0, RequireScopedAuthorityV1 = true, UseRealStarterWorld = false };
        var wire = new CapturingTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Tick(50);
        long step = 1000;
        uint request = 0;
        void Join(uint sid, Vector3 pos, ClientIdentity identity = null)
        {
            var key = ScopedBegin(host, cfg, wire, sid, pos, reuseIdentity: identity);
            ScopedSceneReady(host, key);
            ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
            Assert(host.Sessions.ById[sid].Stage == PeerJoinStage.Playing, "Ordinary current scoped Playing");
        }
        void Settle()
        {
            for (int i = 0; i < 16; i++, step += 250) host.StepClustering(step, forceRun: true);
        }
        DiceStateMsg View(uint sid)
        {
            var packet = wire.Sent.Last(p => p.SessionId == sid && p.Msg is DiceStateMsg);
            Assert(packet.Channel == PeerExt.InteractiveChannel && packet.Method == DeliveryMethod.ReliableOrdered,
                "The world table projection uses the same Interactive ordered stream as its baseline");
            return (DiceStateMsg)packet.Msg;
        }
        void Action(uint sid, DiceAction operation, DiceStateMsg table = null, byte mask = 0)
        {
            wire.Sent.Clear();
            ScopedSend(host, sid, new DiceRequestMsg
            {
                Action = operation, RequestId = ++request,
                TableId = table?.TableId ?? 0u, Epoch = table?.Epoch ?? 0u,
                Revision = table?.Revision ?? 0u, TurnId = table?.TurnId ?? 0u, MatchId = table?.MatchId ?? "",
                BoatIndex = ushort.MaxValue, X = 15, Mask = mask,
            });
        }
        var guestIdentity = IdentityCrypto.GenerateIdentity();
        Join(owner, new Vector3(15, 0, 0));
        Join(guest, new Vector3(17, 0, 0), guestIdentity);
        Join(viewer, new Vector3(18, 0, 0));
        Join(far, new Vector3(6500, 0, 0));
        Settle();
        uint bubble = host.Sessions.ById[owner].Routing.BubbleId;
        Assert(bubble != 0 && bubble == host.Sessions.ById[guest].Routing.BubbleId &&
            bubble == host.Sessions.ById[viewer].Routing.BubbleId && bubble != host.Sessions.ById[far].Routing.BubbleId,
            "Three nearby players share a bubble; the fourth is outside its audience");

        Action(owner, DiceAction.Place);
        var placed = View(owner);
        Assert(placed.TableId != 0u && placed.OwnerNetId == host.Sessions.ById[owner].NetId &&
            placed.BoatIndex == ushort.MaxValue && placed.X == 15 && View(guest).TableId == placed.TableId &&
            View(viewer).TableId == placed.TableId &&
            wire.Sent.Any(p => p.SessionId == guest && p.Msg is DiceBaselineMsg b && b.Tables.SequenceEqual(new[] { placed.TableId })) &&
            !wire.Sent.Any(p => p.SessionId == far && (p.Msg is DiceStateMsg || p.Msg is DiceBaselineMsg)),
            "A placement is canonical, visible to nearby players only, and part of their baseline");

        Action(owner, DiceAction.Join, placed);
        var table = View(guest);
        Action(guest, DiceAction.Join, table);
        table = View(owner);
        Action(owner, DiceAction.SetMode, table, mask: 1);
        table = View(owner);
        Action(owner, DiceAction.Start, table);
        foreach (uint sid in new[] { owner, guest, viewer })
        {
            var projection = View(sid);
            int seat = Array.FindIndex(projection.Players, p => p.NetId == host.Sessions.ById[sid].NetId);
            Assert(projection.Mode == 1 && (DicePhase)projection.Phase == DicePhase.LiarBidding && !projection.LiarRevealed &&
                Enumerable.Range(0, projection.LiarHands.Length).All(i => i / LiarDiceGame.StartingDice == seat
                    ? projection.LiarHands[i] > 0 && projection.LiarHands[i] <= 6
                    : projection.LiarHands[i] == 0),
                "Each seated player receives only their own dice; the onlooker receives no hidden faces");
        }
        Assert(!wire.Sent.Any(p => p.SessionId == far && p.Msg is DiceStateMsg), "The distant player is outside the live audience");

        wire.Sent.Clear();
        host.OnPeerDisconnected(guest, "dice fixture reconnect");
        var interrupted = View(owner);
        Assert((DicePhase)interrupted.Phase == DicePhase.Cancelled && interrupted.Players.Any(s => !s.Connected),
            "WorldServer resolves a seated disconnect without a Unity host");
        Join(returned, new Vector3(17, 0, 0), guestIdentity);
        Settle();
        Action(returned, DiceAction.RequestBaseline);
        var catchUp = View(returned);
        Assert(catchUp.TableId == placed.TableId && (DicePhase)catchUp.Phase == DicePhase.Cancelled &&
            wire.Sent.Any(p => p.SessionId == returned && p.Msg is DiceBaselineMsg b && b.Tables.Contains(placed.TableId)),
            "An ordinary new link receives its current bubble table and baseline");

        Action(owner, DiceAction.Rematch, catchUp);
        table = View(returned);
        Action(returned, DiceAction.Join, table);
        table = View(owner);
        Action(owner, DiceAction.SetMode, table, mask: 0);
        table = View(owner);
        Action(owner, DiceAction.Start, table);
        var ordinary = View(owner);
        Assert(ordinary.Mode == 0 && (DicePhase)ordinary.Phase == DicePhase.AwaitRoll &&
            ordinary.Players.Select(p => p.NetId).OrderBy(n => n).SequenceEqual(
                new[] { host.Sessions.ById[owner].NetId, host.Sessions.ById[returned].NetId }.OrderBy(n => n)),
            "A rematch uses the admitted peers and can play the ordinary mode");
        uint rolling = ordinary.Players[ordinary.Seat].NetId == host.Sessions.ById[owner].NetId ? owner : returned;
        Action(rolling, DiceAction.Roll, ordinary);
        var rolled = View(viewer);
        Assert((DicePhase)rolled.Phase == DicePhase.RollingInitial && rolled.RollId > ordinary.RollId &&
            rolled.Faces.All(face => face >= 1 && face <= 6) && rolled.Stake == 0,
            "WorldServer publishes the ordinary roll and animation to the onlooker");
    }
}
