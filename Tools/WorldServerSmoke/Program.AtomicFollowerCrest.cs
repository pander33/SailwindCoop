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
        uint b = Join(81u, false, false);
        uint c = Join(82u, false, true);
        long step = host.ClockMs + 30000L;
        host.Tick(step);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(a));
        Assert(bubble.MemberNetIds.Contains(b) && bubble.MemberNetIds.Contains(c),
            "all three clients share one bubble regardless of CrestExtendedPrewarm setting");

        WavePhasesMsg MakeBase(ActiveBubble group, uint epoch, uint baseId, long? tick = null) => new WavePhasesMsg
        {
            SourceBubble = group.BubbleId, SourceEpoch = epoch, SourceLeader = group.LeaderNetId,
            BaseId = baseId, ServerTick = tick ?? host.CurrentLogicMsExternal(), OceanTime = 5000f, Rate = 1f,
            OriginX = 48640f, OriginZ = 45568f, WavesUp = 1, ActiveMask = 7, CurrentMult = 0.25f,
            TargetInertiaAngle = 128f, WavesInertia = 24f, DistanceToLand = 900f,
            Layouts = new uint[] { 10u, 11u, 12u }, Directions = new float[] { 0f, -124.2f, -128.8f },
            Weights = new float[] { 0.98f, 1.8f, 3.200464f },
            Sets = new[] { new[] { 0.1f, 0.2f }, new[] { 0.3f, 0.4f }, new[] { 0.5f, 0.6f } },
        };

        EnvStateMsg MakeEnv(ActiveBubble group, uint epoch, uint baseId, long tick) => new EnvStateMsg
        {
            Tick = tick, HasCrest = true, CrestOceanTime = 5000f, HostTimeScale = 1f,
            WindRot = Quaternion.identity, WavesRot = Quaternion.identity,
            CrestSourceBubble = group.BubbleId, CrestSourceEpoch = epoch,
            CrestSourceLeader = group.LeaderNetId, CrestBaseId = baseId, CrestActiveMask = 7,
            CrestWindWavesWeight = 0.98f, CrestInertia0Weight = 1.8f, CrestInertia1Weight = 3.200464f,
            CrestInertia0Direction = -124.2f, CrestInertia1Direction = -128.8f,
        };

        uint leaderSession = host.Sessions.ByNetId[bubble.LeaderNetId].SessionId;
        uint[] followerSessions = new[] { 80u, 81u, 82u }.Where(s => s != leaderSession).OrderBy(s => s).ToArray();

        // Protocol 161: CrestPrewarmVisual (253) stays strictly for inter-bubble neighbor prewarm
        // and is never relayed to same-bubble followers.
        tx.Sent.Clear();
        SendModWireMsg(host, leaderSession, new CrestPrewarmVisualMsg
        {
            SourceBubble = bubble.BubbleId, SourceEpoch = bubble.BubbleEpoch, SourceLeader = bubble.LeaderNetId,
            ServerTick = host.CurrentLogicMsExternal(), OceanTime = 5000f, Rate = 1f,
            Sets = Enumerable.Range(1, CrestPrewarmVisualMsg.SetCount)
                .Select(n => new CrestPrewarmVisualMsg.Set { Layout = (uint)n, Active = true,
                    Phases = new[] { 0.1f, 0.2f }, Weight = 1.5f }).ToArray(),
        });
        Assert(!tx.Sent.Any(p => p.Msg is CrestPrewarmVisualMsg),
            "same-bubble CrestPrewarmVisual must not relay to active followers");

        // Every follower (with or without CrestExtendedPrewarm) receives stamped WavePhases and EnvState.
        foreach (var msg in new INetMessage[] { MakeBase(bubble, bubble.BubbleEpoch, 1u), MakeEnv(bubble, bubble.BubbleEpoch, 1u, host.CurrentLogicMsExternal()) })
        {
            tx.Sent.Clear();
            SendModWireMsg(host, followerSessions[0], msg);
            Assert(!tx.Sent.Any(p => p.Msg is RelayStampedEnvelopeMsg || p.Msg.Type == msg.Type),
                "followers cannot impersonate the current wave producer");

            SendModWireMsg(host, leaderSession, msg);
            var envelopes = tx.Sent.Where(p => p.Msg is RelayStampedEnvelopeMsg).ToArray();
            Assert(envelopes.Select(p => p.SessionId).OrderBy(s => s).SequenceEqual(followerSessions),
                "all followers receive stamped " + msg.Type + " regardless of prewarm opt-in");
            Assert(!tx.Sent.Any(p => p.Msg.Type == msg.Type),
                "no follower receives an unstamped " + msg.Type);
            foreach (var env in envelopes)
            {
                var stamped = (RelayStampedEnvelopeMsg)env.Msg;
                Assert(env.Channel == PeerExt.ChannelFor(msg.Type) && stamped.InnerMsgType == msg.Type &&
                    CrestWaveRouting.MatchesFollowerRoute(stamped, bubble.BubbleId, bubble.BubbleEpoch, bubble.LeaderNetId),
                    "stamped wave stream carries exact route, epoch and channel");
            }
        }

        // Joining fourth follower immediately receives the cached fresh WavePhases base stamped for the bubble.
        tx.Sent.Clear();
        uint d = Join(83u, false, false);
        host.Tick(step + 500L);
        var cachedToJoiner = tx.Sent.Where(p => p.SessionId == 83u && p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.WavePhases).ToArray();
        Assert(cachedToJoiner.Length >= 1, "joining follower immediately receives cached WavePhases base");

        // Rotate leadership so epoch increments; old epoch and out-of-order base/tick frames are rejected.
        uint oldEpoch = bubble.BubbleEpoch;
        host.Sessions.ById[leaderSession].AwaitingPanelLanding = true;
        host.StepClustering(host.CurrentLogicMsExternal() + 250L, forceRun: true);
        host.Sessions.ById[leaderSession].AwaitingPanelLanding = false;
        bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(a));
        Assert(bubble.BubbleEpoch != oldEpoch, "leadership handover advances epoch");
        uint publisher = host.Sessions.ByNetId[bubble.LeaderNetId].SessionId;
        uint watcher = bubble.MemberNetIds.Where(n => n != bubble.LeaderNetId).Select(n => host.Sessions.ByNetId[n].SessionId).First();

        tx.Sent.Clear();
        long current = host.CurrentLogicMsExternal();
        SendModWireMsg(host, publisher, MakeBase(bubble, oldEpoch, 1u, current));
        SendModWireMsg(host, publisher, MakeEnv(bubble, oldEpoch, 1u, current));
        SendModWireMsg(host, publisher, MakeBase(bubble, bubble.BubbleEpoch, 2u, current - 20000L));
        Assert(!tx.Sent.Any(p => p.Msg is RelayStampedEnvelopeMsg),
            "stale-epoch and expired wave bases/params are rejected");

        SendModWireMsg(host, publisher, MakeBase(bubble, bubble.BubbleEpoch, 2u, current));
        SendModWireMsg(host, publisher, MakeBase(bubble, bubble.BubbleEpoch, 1u, current + 10L)); // older BaseId rejected
        var relayedBases = tx.Sent.Where(p => p.SessionId == watcher && p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.WavePhases).ToArray();
        Assert(relayedBases.Length == 1, "out-of-order BaseId cannot overwrite newer wave base");

        // Follower World resync request immediately re-emits the server's cached fresh WavePhases base.
        tx.Sent.Clear();
        SendModWireMsg(host, watcher, new ResyncRequestMsg { Domain = ResyncDomain.World });
        var resyncBases = tx.Sent.Where(p => p.SessionId == watcher && p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.WavePhases).ToArray();
        Assert(resyncBases.Length == 1, "follower ResyncDomain.World immediately re-emits cached WavePhases base");

        tx.Sent.Clear();
        SendModWireMsg(host, publisher, MakeEnv(bubble, bubble.BubbleEpoch, 2u, long.MaxValue));
        SendModWireMsg(host, publisher, MakeEnv(bubble, bubble.BubbleEpoch, 2u, current - 6000L));
        SendModWireMsg(host, publisher, MakeEnv(bubble, bubble.BubbleEpoch, 2u, current));
        SendModWireMsg(host, publisher, MakeEnv(bubble, bubble.BubbleEpoch, 2u, current - 1L));
        SendModWireMsg(host, publisher, MakeEnv(bubble, bubble.BubbleEpoch, 2u, current));
        SendModWireMsg(host, publisher, MakeEnv(bubble, bubble.BubbleEpoch, 2u, current + 1L));
        var forwarded = tx.Sent.Where(p => p.SessionId == watcher).Select(p => p.Msg)
            .OfType<RelayStampedEnvelopeMsg>().Where(e => e.InnerMsgType == MsgType.EnvState)
            .Select(e => ((EnvStateMsg)Protocol.ReadBody(MsgType.EnvState,
                new LiteNetLib.Utils.NetDataReader(e.InnerPayload))).Tick);
        Assert(forwarded.SequenceEqual(new[] { current, current + 1L }),
            "delayed, duplicate, expired or future EnvState frames cannot retarget the follower clock");

        // Advance logic clock past WavePhasesMaxAgeMs (11s): cached RawWaveBasePayload must expire
        // so neither ResyncDomain.World nor a newly joining follower receives a stale wave base.
        long expiredNow = current + 12000L;
        host.Tick(expiredNow);
        tx.Sent.Clear();
        SendModWireMsg(host, watcher, new ResyncRequestMsg { Domain = ResyncDomain.World });
        Assert(!tx.Sent.Any(p => p.SessionId == watcher && p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.WavePhases),
            "ResyncDomain.World must not re-emit an expired cached WavePhases base");

        tx.Sent.Clear();
        uint eJoin = Join(84u, false, false);
        host.Tick(expiredNow + 500L);
        Assert(eJoin != 0u && !tx.Sent.Any(p => p.SessionId == 84u && p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.WavePhases),
            "newly joining follower must not receive an expired cached WavePhases base");
    }
}
