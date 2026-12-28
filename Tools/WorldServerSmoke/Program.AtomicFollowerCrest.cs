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

        void Sample(uint sid, ActiveBubble group, uint epoch, long? captured = null)
        {
            var frame = new CrestPrewarmVisualMsg
            {
                SourceBubble = group.BubbleId, SourceEpoch = epoch, SourceLeader = group.LeaderNetId,
                ServerTick = captured ?? host.CurrentLogicMsExternal(), OceanTime = 5000f, Rate = 1f,
                Sets = Enumerable.Range(1, CrestPrewarmVisualMsg.SetCount)
                    .Select(n => new CrestPrewarmVisualMsg.Set { Layout = (uint)n, Active = true,
                        Phases = new[] { 0.1f, 0.2f }, Weight = 0.5f }).ToArray(),
            };
            SendModWireMsg(host, sid, frame);
        }

        tx.Sent.Clear();
        Sample(host.Sessions.ByNetId[bubble.LeaderNetId].SessionId, bubble, bubble.BubbleEpoch);
        Assert(!tx.Sent.Any(p => p.Msg is CrestPrewarmVisualMsg), "mixed groups keep their ordinary phase stream");

        uint leaderSession = host.Sessions.ByNetId[bubble.LeaderNetId].SessionId;
        uint scopedFollower = leaderSession == 80u ? 81u : 80u;
        foreach (var fallback in new INetMessage[]
        {
            new WavePhasesMsg { Sets = new[] { new[] { .1f, .2f } } },
            new EnvStateMsg { Tick = host.CurrentLogicMsExternal(), HasCrest = true, CrestOceanTime = 5000f, HostTimeScale = 1f },
        })
        {
            tx.Sent.Clear();
            SendModWireMsg(host, scopedFollower, fallback);
            Assert(!tx.Sent.Any(p => p.Msg is RelayStampedEnvelopeMsg || p.Msg.Type == fallback.Type),
                "followers cannot impersonate the current legacy phase or time producer");

            SendModWireMsg(host, leaderSession, fallback);
            var stamped = tx.Sent.Single(p => p.Msg is RelayStampedEnvelopeMsg);
            var scoped = (RelayStampedEnvelopeMsg)stamped.Msg;
            Assert(stamped.SessionId == scopedFollower && stamped.Channel == PeerExt.ChannelFor(fallback.Type) &&
                scoped.InnerMsgType == fallback.Type &&
                CrestWaveRouting.MatchesFollowerRoute(scoped, bubble.BubbleId, bubble.BubbleEpoch, bubble.LeaderNetId) &&
                !CrestWaveRouting.MatchesFollowerRoute(scoped, bubble.BubbleId, bubble.BubbleEpoch + 1u, bubble.LeaderNetId) &&
                !CrestWaveRouting.MatchesFollowerRoute(scoped, bubble.BubbleId, bubble.BubbleEpoch, host.Sessions.ById[scopedFollower].NetId),
                "mixed groups stamp only for the opted-in client, with exact epoch and leader");
            Assert(tx.Sent.Where(p => p.Msg.Type == fallback.Type).Select(p => p.SessionId).OrderBy(n => n).SequenceEqual(new[] { 82u, 83u }),
                "old and opted-out clients still receive the original fallback type with no envelope");
        }

        uint oldEpoch = bubble.BubbleEpoch;
        host.OnPeerDisconnected(82u, "fixture legacy departure");
        host.OnPeerDisconnected(83u, "fixture opt-out departure");
        host.Tick(step + 1500L);
        bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(a) && x.MemberNetIds.Contains(b));
        Assert(oldEpoch == bubble.BubbleEpoch, "departing followers keep the authority epoch");
        uint prevPublisher = host.Sessions.ByNetId[bubble.LeaderNetId].SessionId;
        host.Sessions.ById[prevPublisher].AwaitingPanelLanding = true;
        host.StepClustering(host.CurrentLogicMsExternal() + 250L, forceRun: true);
        host.Sessions.ById[prevPublisher].AwaitingPanelLanding = false;
        bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(a) && x.MemberNetIds.Contains(b));
        uint publisher = host.Sessions.ByNetId[bubble.LeaderNetId].SessionId;
        uint watcher = publisher == 80u ? 81u : 80u;
        uint watcherNetId = host.Sessions.ById[watcher].NetId;
        tx.Sent.Clear();
        Sample(publisher, bubble, oldEpoch);
        Sample(watcher, bubble, bubble.BubbleEpoch);
        Assert(oldEpoch != bubble.BubbleEpoch && !tx.Sent.Any(p => p.Msg is CrestPrewarmVisualMsg),
            "old epoch and follower samples cannot change the active time basis");

        // A bad frame must not advance the producer's ordering watermark or
        // consume its relay budget: a valid sample can arrive immediately after it.
        Sample(publisher, bubble, bubble.BubbleEpoch, long.MaxValue);
        Sample(publisher, bubble, bubble.BubbleEpoch, host.CurrentLogicMsExternal() - 4000L);
        Assert(!tx.Sent.Any(p => p.Msg is CrestPrewarmVisualMsg), "future and expired visual frames are not relayed");
        Sample(publisher, bubble, bubble.BubbleEpoch);
        Assert(tx.Sent.Count(p => p.Msg is CrestPrewarmVisualMsg) == 1,
            "a stale or future Crest capture cannot block the next valid current producer sample");
        var received = tx.Sent.Single(p => p.Msg is CrestPrewarmVisualMsg);
        var atomic = (CrestPrewarmVisualMsg)received.Msg;
        Assert(received.SessionId == watcher && received.Method == LiteNetLib.DeliveryMethod.ReliableUnordered &&
            atomic.MatchesFollowerSource(bubble.BubbleId, bubble.BubbleEpoch, bubble.LeaderNetId) &&
            !atomic.MatchesFollowerSource(bubble.BubbleId, oldEpoch, bubble.LeaderNetId) &&
            !atomic.MatchesFollowerSource(bubble.BubbleId, bubble.BubbleEpoch, watcherNetId) &&
            atomic.OceanTime == 5000f && atomic.Sets[0].Phases[0] == 0.1f,
            "only the eligible follower sees a fully stamped, atomic phase and time sample");

        tx.Sent.Clear();
        long current = host.CurrentLogicMsExternal();
        void Environment(long tick) => SendModWireMsg(host, publisher, new EnvStateMsg
        {
            Tick = tick, HasCrest = true, CrestOceanTime = 5000f, HostTimeScale = 1f,
            WindRot = Quaternion.identity, WavesRot = Quaternion.identity,
        });
        Environment(long.MaxValue);
        Environment(current - 6000L);
        Environment(current);
        Environment(current - 1L);
        Environment(current);
        Environment(current + 1L);
        var forwarded = tx.Sent.Where(p => p.SessionId == watcher).Select(p => p.Msg)
            .OfType<RelayStampedEnvelopeMsg>().Where(e => e.InnerMsgType == MsgType.EnvState)
            .Select(e => ((EnvStateMsg)Protocol.ReadBody(MsgType.EnvState,
                new LiteNetLib.Utils.NetDataReader(e.InnerPayload))).Tick);
        Assert(forwarded.SequenceEqual(new[] { current, current + 1L }),
            "delayed, duplicate, expired or future fallback frames cannot retarget the follower clock");
    }
}
