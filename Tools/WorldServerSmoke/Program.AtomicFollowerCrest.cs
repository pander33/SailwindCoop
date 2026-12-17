using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAtomicFollowerCrestRouting(string temp)
    {
        var config = new ServerConfig { WorldId = "atomic-follower-crest", Port = 0, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(temp, "atomic-follower-crest"), tx, config);
        uint Join(uint sid, bool wantsClock, bool wantsVisual)
        {
            uint netId = AuthenticateModClient(host, tx, sid, IdentityCrypto.GenerateIdentity(), "Crest " + sid, null,
                out bool denied, extraMode: wantsVisual ? HelloExtMsg.ModeFlagCrestVisual : (byte)0,
                coreFeatures: wantsClock ? HelloExtClientFeatures.CrestAtomicFollowerClock : HelloExtClientFeatures.None);
            Assert(!denied && netId != 0u, "Crest fixture joined");
            var challenge = tx.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<HelloExtAckMsg>().Single(a => a.Mode == 0);
            var final = tx.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<HelloExtAckMsg>().Single(a => a.Mode == 1);
            Assert((challenge.ServerFlags & (uint)HelloExtServerFlags.CrestAtomicFollowerClock) != 0 &&
                ((final.ServerFlags & (uint)HelloExtServerFlags.CrestAtomicFollowerClock) != 0) == (wantsClock && wantsVisual),
                "challenge advertises capability; final ack requires both explicit opt-in and clock support");
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = netId, Frame = CoordFrame.World,
                Pos = host.Database.DefaultSpawnPos, Rot = Quaternion.identity });
            return netId;
        }

        uint a = Join(80u, true, true);
        uint b = Join(81u, true, true);
        uint old = Join(82u, false, true);
        uint disabled = Join(83u, true, false);
        long step = host.ClockMs + 10000L;
        host.Tick(step);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(a));
        Assert(bubble.MemberNetIds.Contains(b) && bubble.MemberNetIds.Contains(old) &&
            bubble.MemberNetIds.Contains(disabled) && (bubble.LeaderNetId == a || bubble.LeaderNetId == b),
            "modern producer with both kinds of legacy members");

        void Sample(uint sid, ActiveBubble group, uint epoch)
        {
            var frame = new CrestPrewarmVisualMsg
            {
                SourceBubble = group.BubbleId, SourceEpoch = epoch, SourceLeader = group.LeaderNetId,
                ServerTick = host.CurrentLogicMsExternal(), OceanTime = 5000f, Rate = 1f,
                Sets = Enumerable.Range(1, CrestPrewarmVisualMsg.SetCount)
                    .Select(n => new CrestPrewarmVisualMsg.Set { Layout = (uint)n, Active = true,
                        Phases = new[] { 0.1f, 0.2f }, Weight = 0.5f }).ToArray(),
            };
            SendModWireMsg(host, sid, frame);
        }

        tx.Sent.Clear();
        Sample(host.Sessions.ByNetId[bubble.LeaderNetId].SessionId, bubble, bubble.BubbleEpoch);
        Assert(!tx.Sent.Any(p => p.Msg is CrestPrewarmVisualMsg), "mixed groups keep their old phase streams");

        uint oldEpoch = bubble.BubbleEpoch;
        host.OnPeerDisconnected(82u, "fixture legacy departure");
        host.OnPeerDisconnected(83u, "fixture opt-out departure");
        host.Tick(step + 1500L);
        bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(a) && x.MemberNetIds.Contains(b));
        uint publisher = host.Sessions.ByNetId[bubble.LeaderNetId].SessionId;
        uint watcher = publisher == 80u ? 81u : 80u;
        uint watcherNetId = host.Sessions.ById[watcher].NetId;
        tx.Sent.Clear();
        Sample(publisher, bubble, oldEpoch);
        Sample(watcher, bubble, bubble.BubbleEpoch);
        Assert(oldEpoch != bubble.BubbleEpoch && !tx.Sent.Any(p => p.Msg is CrestPrewarmVisualMsg),
            "old epoch and follower samples cannot change the active time basis");

        Sample(publisher, bubble, bubble.BubbleEpoch);
        var received = tx.Sent.Single(p => p.Msg is CrestPrewarmVisualMsg);
        var atomic = (CrestPrewarmVisualMsg)received.Msg;
        Assert(received.SessionId == watcher && received.Method == LiteNetLib.DeliveryMethod.ReliableUnordered &&
            atomic.MatchesFollowerSource(bubble.BubbleId, bubble.BubbleEpoch, bubble.LeaderNetId) &&
            !atomic.MatchesFollowerSource(bubble.BubbleId, oldEpoch, bubble.LeaderNetId) &&
            !atomic.MatchesFollowerSource(bubble.BubbleId, bubble.BubbleEpoch, watcherNetId) &&
            atomic.OceanTime == 5000f && atomic.Sets[0].Phases[0] == 0.1f,
            "only the eligible follower sees a fully stamped, atomic phase and time sample");
    }
}
