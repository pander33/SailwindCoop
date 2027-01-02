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
            public CrestPrewarmVisualMsg Frame;
        }

        private readonly Dictionary<uint, CrestSample> _crestVisualSamples = new Dictionary<uint, CrestSample>();
        private readonly List<uint> _staleCrestSampleKeys = new List<uint>();
        private const long CrestSampleAgeMs = 3500, CrestCaptureMaxLeadMs = 500;

        // Logic-thread lifetime totals. No per-packet logging or player data.
        internal struct CrestRelayCounters
        {
            public long BadSource, BadFrame, Expired, OutOfOrder, Throttled, Accepted;
        }
        internal CrestRelayCounters CrestRelays;

        private static bool FreshCrestSample(CrestSample sample, long nowMs) =>
            nowMs >= sample.Arrived && nowMs - sample.Arrived <= CrestSampleAgeMs &&
            NpcBoatRouting.IsRecentCaptureTick(sample.Frame.ServerTick, nowMs, CrestSampleAgeMs, CrestCaptureMaxLeadMs);

        private void ObserveCrestVisual(WorldClientSession session, ArraySegment<byte> payload)
        {
            if (session.Stage != PeerJoinStage.Playing || !session.SupportsCrestVisual ||
                !session.Routing.IsBubbleLeader || payload.Array == null ||
                !Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble bubble) ||
                bubble.LeaderNetId != session.NetId || session.Routing.BubbleEpoch != bubble.BubbleEpoch)
            { CrestRelays.BadSource++; return; }
            var reader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
            if (!(Protocol.ReadBody(MsgType.CrestPrewarmVisual, reader) is CrestPrewarmVisualMsg frame) ||
                !reader.EndOfData ||
                frame.ReceiverBubble != 0u || frame.SourceBubble != bubble.BubbleId ||
                frame.SourceEpoch != bubble.BubbleEpoch || frame.SourceLeader != session.NetId)
            { CrestRelays.BadFrame++; return; }
            long nowMs = CurrentLogicMs();
            // The producer watermark and throttle are shared by prewarm and
            // follower playback. A rejected capture must not update either.
            if (!NpcBoatRouting.IsRecentCaptureTick(frame.ServerTick, nowMs, CrestSampleAgeMs, CrestCaptureMaxLeadMs))
            { CrestRelays.Expired++; return; }
            bool sameProducer = _crestVisualSamples.TryGetValue(bubble.BubbleId, out CrestSample prior) &&
                prior.Frame.SourceEpoch == frame.SourceEpoch && prior.Frame.SourceLeader == frame.SourceLeader;
            if (sameProducer && prior.Frame.ServerTick >= frame.ServerTick) { CrestRelays.OutOfOrder++; return; }
            if (sameProducer && nowMs - prior.Arrived < 500) { CrestRelays.Throttled++; return; }
            CrestRelays.Accepted++;
            var accepted = new CrestSample
            {
                Arrived = nowMs, Frame = frame,
            };
            _crestVisualSamples[bubble.BubbleId] = accepted;
            // Same-bubble follower wave sync uses stamped WavePhases + EnvState (Protocol 161).
            // CrestPrewarmVisual (253) stays strictly for inter-bubble neighbor horizon prewarm.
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
