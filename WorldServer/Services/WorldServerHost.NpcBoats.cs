using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private const long NpcBaselineMaxAgeMs = 5000, NpcCaptureMaxLeadMs = 15000;
        private const int NpcSamplesPerBubble = 1024, NpcReplayLimit = 128;
        private static readonly byte NpcChannel = PeerExt.ChannelFor(MsgType.NpcBoatState);
        private readonly Dictionary<uint, NpcPoseCache> _npcPoseCaches = new Dictionary<uint, NpcPoseCache>();
        private readonly List<uint> _retiredNpcBubbles = new List<uint>();

        private struct NpcSample
        {
            internal long Tick, ArrivedAt;
            internal float MotionRate;
            internal NpcBoatStateMsg.Entry Pose;
        }

        private sealed class NpcPoseCache
        {
            internal uint Leader;
            internal bool StampedProducer;
            internal readonly Dictionary<ushort, NpcSample> Poses = new Dictionary<ushort, NpcSample>();
        }

        private void RouteNpcBoats(WorldClientSession session, DeliveryMethod method, MsgType type,
            ArraySegment<byte> payload, long now)
        {
            if (session.Stage != PeerJoinStage.Playing || !session.Routing.IsBubbleLeader ||
                method != DeliveryMethod.Unreliable && method != DeliveryMethod.ReliableOrdered ||
                !Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble bubble) ||
                bubble.LeaderNetId != session.NetId || session.Routing.BubbleEpoch != bubble.BubbleEpoch) return;

            var original = payload;
            if (session.SupportsStampedNpcBoats)
            {
                if (type != MsgType.RelayStampedEnvelope || payload.Array == null ||
                    payload.Count > NpcBoatRouting.EnvelopeHeaderBytes + NpcBoatRouting.MaxBodyBytes)
                    return;
                var wrap = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                var envelope = Protocol.ReadBody(type, wrap) as RelayStampedEnvelopeMsg;
                if (!NpcBoatRouting.MatchesRoute(envelope, bubble.BubbleId, bubble.BubbleEpoch, session.NetId)) return;
                payload = new ArraySegment<byte>(envelope.InnerPayload);
            }
            else if (type != MsgType.NpcBoatState)
                return;
            var state = NpcBoatRouting.ReadBody(payload);
            if (state == null ||
                !NpcBoatRouting.IsRecentCaptureTick(state.Tick, now, NpcBaselineMaxAgeMs, NpcCaptureMaxLeadMs)) return;

            if (!_npcPoseCaches.TryGetValue(bubble.BubbleId, out var cache) || cache.Leader != session.NetId ||
                cache.StampedProducer != session.SupportsStampedNpcBoats)
                _npcPoseCaches[bubble.BubbleId] = cache = new NpcPoseCache
                { Leader = session.NetId, StampedProducer = session.SupportsStampedNpcBoats };
            foreach (var e in state.Boats)
                if (cache.Poses.TryGetValue(e.Index, out var prev) ? prev.Tick < state.Tick : cache.Poses.Count < NpcSamplesPerBubble)
                    cache.Poses[e.Index] = new NpcSample { Tick = state.Tick, ArrivedAt = now, MotionRate = state.MotionRate, Pose = e };

            // Reuse a frame only after validating the exact outer route,
            // payload boundaries, every native slot and the source clock above.
            // Direct and stamped clients still have distinct wire formats.
            var direct = new WorldFanout(_transport, MsgType.NpcBoatState, payload);
            var stamped = new WorldFanout(_transport, MsgType.RelayStampedEnvelope, original);
            foreach (uint netId in bubble.MemberNetIds)
            {
                if (netId == session.NetId || !_sessionsByNetId.TryGetValue(netId, out var target) ||
                    target.Stage != PeerJoinStage.Playing || target.Routing.BubbleId != bubble.BubbleId ||
                    target.Routing.BubbleEpoch != bubble.BubbleEpoch) continue;
                if (!target.SupportsStampedNpcBoats)
                    direct.Send(target.SessionId, NpcChannel, method);
                else if (cache.StampedProducer)
                    stamped.Send(target.SessionId, NpcChannel, method);
                // No authority proof from a legacy producer: leave modern AI native.
            }
        }

        private static bool IsFreshNpcPose(NpcSample sample, long now) =>
            now >= sample.ArrivedAt && now - sample.ArrivedAt <= NpcBaselineMaxAgeMs &&
            NpcBoatRouting.IsRecentCaptureTick(sample.Tick, now, NpcBaselineMaxAgeMs, NpcCaptureMaxLeadMs);

#if HEADLESS_SERVER
        // Cold path: summarize the existing bounded caches only at status time.
        // Old slots may have left native interest; this is not a fleet census.
        private void AppendNpcCacheStatus(Dictionary<string, object> status, long now)
        {
            int slots = 0, fresh = 0;
            long oldestArrival = 0L, oldestCapture = 0L;
            foreach (var pair in _npcPoseCaches)
            {
                if (!Clusterer.CurrentBubbles.TryGetValue(pair.Key, out var current) ||
                    current.LeaderNetId != pair.Value.Leader) continue;
                foreach (var sample in pair.Value.Poses.Values)
                {
                    slots++;
                    if (IsFreshNpcPose(sample, now)) fresh++;
                    oldestArrival = Math.Max(oldestArrival, now - sample.ArrivedAt);
                    oldestCapture = Math.Max(oldestCapture, now - sample.Tick);
                }
            }
            status["npcCachedSlots"] = slots;
            status["npcFreshSlots"] = fresh;
            status["npcOldestReceiveAgeMs"] = oldestArrival;
            status["npcOldestCaptureAgeMs"] = oldestCapture;
        }
#endif

        private void SendNpcReadyBaseline(WorldClientSession target, long now)
        {
            if (target.Stage != PeerJoinStage.Playing || target.Routing.IsBubbleLeader ||
                !Clusterer.CurrentBubbles.TryGetValue(target.Routing.BubbleId, out var bubble) ||
                !_npcPoseCaches.TryGetValue(bubble.BubbleId, out var cache) || cache.Leader != bubble.LeaderNetId ||
                target.Routing.BubbleEpoch != bubble.BubbleEpoch ||
                (target.SupportsStampedNpcBoats && !cache.StampedProducer)) return;

            // Prefer nearby known boats if a modified world exceeds the bounded
            // replay; keep original producer ticks so this never overrides a
            // newer live pose. A membership-only epoch change may reuse the
            // current leader's still-live cache, never a departed leader's.
            var entries = new List<NpcSample>(cache.Poses.Count);
            foreach (var sample in cache.Poses.Values)
                if (IsFreshNpcPose(sample, now)) entries.Add(sample);
            if (entries.Count > NpcReplayLimit)
            {
                Vector3 center = target.Routing.RealPos;
                entries.Sort((a, b) => (a.Pose.RealPos - center).sqrMagnitude.CompareTo((b.Pose.RealPos - center).sqrMagnitude));
                entries.RemoveRange(NpcReplayLimit, entries.Count - NpcReplayLimit);
            }
            entries.Sort((a, b) => a.Tick != b.Tick ? a.Tick.CompareTo(b.Tick) :
                a.MotionRate != b.MotionRate ? a.MotionRate.CompareTo(b.MotionRate) : a.Pose.Index.CompareTo(b.Pose.Index));
            var writer = new NetDataWriter();
            for (int i = 0; i < entries.Count;)
            {
                long tick = entries[i].Tick;
                float rate = entries[i].MotionRate;
                int count = 1;
                while (count < NpcBoatStateMsg.MaxPerPacket && i + count < entries.Count && entries[i + count].Tick == tick && entries[i + count].MotionRate == rate) count++;
                var poses = new NpcBoatStateMsg.Entry[count];
                for (int j = 0; j < count; j++) poses[j] = entries[i + j].Pose;
                i += count;
                writer.Reset();
                new NpcBoatStateMsg { Tick = tick, MotionRate = rate, Boats = poses }.Serialize(writer);
                // The ready baseline is rebuilt for one receiver's current
                // epoch, not forwarded using an earlier membership envelope.
                var body = new ArraySegment<byte>(writer.Data, 0, writer.Length);
                if (target.SupportsStampedNpcBoats)
                    _transport.SendRawEnvelope(target.SessionId, NpcChannel, DeliveryMethod.ReliableOrdered,
                        bubble.BubbleId, bubble.BubbleEpoch, bubble.LeaderNetId, MsgType.NpcBoatState, body);
                else
                    _transport.SendRawDirect(target.SessionId, NpcChannel, DeliveryMethod.ReliableOrdered,
                        MsgType.NpcBoatState, body);
            }
        }

        private void PruneNpcPoseCaches()
        {
            _retiredNpcBubbles.Clear();
            foreach (var pair in _npcPoseCaches)
                if (!Clusterer.CurrentBubbles.TryGetValue(pair.Key, out var current) ||
                    current.LeaderNetId != pair.Value.Leader) _retiredNpcBubbles.Add(pair.Key);
            foreach (uint id in _retiredNpcBubbles) _npcPoseCaches.Remove(id);
        }
    }
}
