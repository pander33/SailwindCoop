using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private sealed class CrestSample
        {
            public long Arrived;
            internal long LastFollowerRelay;
            public CrestPrewarmVisualMsg Frame;
        }

        private readonly Dictionary<uint, CrestSample> _crestVisualSamples = new Dictionary<uint, CrestSample>();
        private readonly List<uint> _staleCrestSampleKeys = new List<uint>();
        private const long CrestSampleAgeMs = 3500, CrestCaptureMaxLeadMs = 500;

        private static bool FreshCrestSample(CrestSample sample, long nowMs) =>
            nowMs >= sample.Arrived && nowMs - sample.Arrived <= CrestSampleAgeMs &&
            NpcBoatRouting.IsRecentCaptureTick(sample.Frame.ServerTick, nowMs, CrestSampleAgeMs, CrestCaptureMaxLeadMs);

        private void ObserveCrestVisual(WorldClientSession session, ArraySegment<byte> payload)
        {
            if (session.Stage != PeerJoinStage.Playing || !session.SupportsCrestVisual ||
                !session.Routing.IsBubbleLeader || payload.Array == null ||
                !Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble bubble) ||
                bubble.LeaderNetId != session.NetId || session.Routing.BubbleEpoch != bubble.BubbleEpoch) return;
            var reader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
            if (!(Protocol.ReadBody(MsgType.CrestPrewarmVisual, reader) is CrestPrewarmVisualMsg frame) ||
                frame.ReceiverBubble != 0u || frame.SourceBubble != bubble.BubbleId ||
                frame.SourceEpoch != bubble.BubbleEpoch || frame.SourceLeader != session.NetId) return;
            long nowMs = CurrentLogicMs();
            // The producer watermark and throttle are shared by prewarm and
            // follower playback. A rejected capture must not update either.
            if (!NpcBoatRouting.IsRecentCaptureTick(frame.ServerTick, nowMs, CrestSampleAgeMs, CrestCaptureMaxLeadMs)) return;
            bool sameProducer = _crestVisualSamples.TryGetValue(bubble.BubbleId, out CrestSample prior) &&
                prior.Frame.SourceEpoch == frame.SourceEpoch && prior.Frame.SourceLeader == frame.SourceLeader;
            if (sameProducer && (prior.Frame.ServerTick >= frame.ServerTick || nowMs - prior.Arrived < 500)) return;
            var accepted = new CrestSample
            {
                Arrived = nowMs, Frame = frame, LastFollowerRelay = sameProducer ? prior.LastFollowerRelay : 0L,
            };
            _crestVisualSamples[bubble.BubbleId] = accepted;
            RelayCrestFollowerSample(bubble, accepted, nowMs);
        }

        private bool UsesScopedCrestFallback(PeerEndpointInfo member) =>
            _sessionsByNetId.TryGetValue(member.NetId, out WorldClientSession peer) && peer.SupportsCrestAtomicFollowerClock;

        private void RelayCrestFollowerSample(ActiveBubble bubble, CrestSample sample, long nowMs)
        {
            if (bubble.MemberNetIds.Count < 2 || !AllMembersSupportCrest(bubble, atomicClock: true) ||
                (sample.LastFollowerRelay != 0L && nowMs - sample.LastFollowerRelay < 1000L)) return;
            sample.LastFollowerRelay = nowMs;
            var broadcast = new WorldFanout(_transport, sample.Frame.ForReceiver(bubble.BubbleId, bubble.BubbleEpoch));
            foreach (uint netId in bubble.MemberNetIds)
            {
                if (netId == bubble.LeaderNetId || !_sessionsByNetId.TryGetValue(netId, out WorldClientSession peer) ||
                    peer.Routing.BubbleId != bubble.BubbleId || peer.Routing.BubbleEpoch != bubble.BubbleEpoch) continue;
                broadcast.Send(peer.SessionId, PeerExt.ChannelFor(MsgType.CrestPrewarmVisual), DeliveryMethod.ReliableUnordered);
            }
        }

        private void PruneCrestVisual(long nowMs)
        {
            _staleCrestSampleKeys.Clear();
            foreach (var kv in _crestVisualSamples)
                if (!FreshCrestSample(kv.Value, nowMs) ||
                    !Clusterer.CurrentBubbles.TryGetValue(kv.Key, out ActiveBubble bubble) ||
                    kv.Value.Frame.SourceEpoch != bubble.BubbleEpoch || kv.Value.Frame.SourceLeader != bubble.LeaderNetId)
                    _staleCrestSampleKeys.Add(kv.Key);
            for (int i = 0; i < _staleCrestSampleKeys.Count; i++) _crestVisualSamples.Remove(_staleCrestSampleKeys[i]);
            _staleCrestSampleKeys.Clear();
        }

        private bool AllMembersSupportCrest(ActiveBubble bubble, bool atomicClock = false)
        {
            if (bubble == null || bubble.MemberNetIds.Count == 0) return false;
            foreach (uint netId in bubble.MemberNetIds)
                if (!_sessionsByNetId.TryGetValue(netId, out WorldClientSession peer) ||
                    peer.Stage != PeerJoinStage.Playing || !peer.SupportsCrestVisual ||
                    (atomicClock && !peer.SupportsCrestAtomicFollowerClock))
                    return false;
            return true;
        }

        private void SendCrestVisualIfCompatible(WorldClientSession receiver, ActiveBubble dst, uint srcId, long nowMs,
            PeerPrewarmState state, bool forceReemit = false)
        {
            // A BubbleAssign clears the leader's client WaveSlewer. Forget the last delivered visual tick
            // even if a joining member is still in WaitingCatchUpAck so the next Playing tick re-emits it.
            if (forceReemit && receiver.NetId == dst.LeaderNetId)
            {
                state.VisualSource = 0u;
                state.VisualTick = 0L;
            }
            if (!receiver.SupportsCrestVisual || receiver.NetId != dst.LeaderNetId ||
                !_crestVisualSamples.TryGetValue(srcId, out CrestSample sample) ||
                !FreshCrestSample(sample, nowMs) ||
                !Clusterer.CurrentBubbles.TryGetValue(srcId, out ActiveBubble src) ||
                sample.Frame.SourceEpoch != src.BubbleEpoch || sample.Frame.SourceLeader != src.LeaderNetId ||
                !AllMembersSupportCrest(src, receiver.SupportsCrestAtomicFollowerClock) ||
                !AllMembersSupportCrest(dst, receiver.SupportsCrestAtomicFollowerClock)) return;

            if (state.VisualSource == srcId && state.VisualSourceEpoch == src.BubbleEpoch &&
                state.VisualDestinationEpoch == dst.BubbleEpoch && state.VisualTick == sample.Frame.ServerTick) return;
            state.VisualSource = srcId;
            state.VisualSourceEpoch = src.BubbleEpoch;
            state.VisualDestinationEpoch = dst.BubbleEpoch;
            state.VisualTick = sample.Frame.ServerTick;
            _transport.SendToPeer(receiver.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                sample.Frame.ForReceiver(dst.BubbleId, dst.BubbleEpoch));
        }
    }
}
