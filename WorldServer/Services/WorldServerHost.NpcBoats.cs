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
                    cache.Poses[e.Index] = new NpcSample { Tick = state.Tick, ArrivedAt = now, Pose = e };

            foreach (uint netId in bubble.MemberNetIds)
                if (netId != session.NetId && _sessionsByNetId.TryGetValue(netId, out var target) &&
                    target.Stage == PeerJoinStage.Playing && target.Routing.BubbleId == bubble.BubbleId &&
                    target.Routing.BubbleEpoch == bubble.BubbleEpoch)
                    SendNpcBody(target, bubble, method, payload, cache.StampedProducer);
        }

        private void SendNpcBody(WorldClientSession target, ActiveBubble bubble, DeliveryMethod method,
            ArraySegment<byte> payload, bool stampedProducer)
        {
            if (target.SupportsStampedNpcBoats)
            {
                // A legacy producer's packet cannot prove either its assignment
                // epoch or that an index came from the native slot list.
                // Keep the modern follower's local simulation in that case.
                if (stampedProducer)
                    _transport.SendRawEnvelope(target.SessionId, NpcChannel, method, bubble.BubbleId,
                        bubble.BubbleEpoch, bubble.LeaderNetId, MsgType.NpcBoatState, payload);
            }
            else
                _transport.SendRawDirect(target.SessionId, NpcChannel, method, MsgType.NpcBoatState, payload);
        }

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
                if (now >= sample.ArrivedAt && now - sample.ArrivedAt <= NpcBaselineMaxAgeMs &&
                    NpcBoatRouting.IsRecentCaptureTick(sample.Tick, now, NpcBaselineMaxAgeMs, NpcCaptureMaxLeadMs))
                    entries.Add(sample);
            if (entries.Count > NpcReplayLimit)
            {
                Vector3 center = target.Routing.RealPos;
                entries.Sort((a, b) => (a.Pose.RealPos - center).sqrMagnitude.CompareTo((b.Pose.RealPos - center).sqrMagnitude));
                entries.RemoveRange(NpcReplayLimit, entries.Count - NpcReplayLimit);
            }
            entries.Sort((a, b) => a.Tick == b.Tick ? a.Pose.Index.CompareTo(b.Pose.Index) : a.Tick.CompareTo(b.Tick));
            var writer = new NetDataWriter();
            for (int i = 0; i < entries.Count;)
            {
                long tick = entries[i].Tick;
                int count = 1;
                while (count < NpcBoatStateMsg.MaxPerPacket && i + count < entries.Count && entries[i + count].Tick == tick) count++;
                var poses = new NpcBoatStateMsg.Entry[count];
                for (int j = 0; j < count; j++) poses[j] = entries[i + j].Pose;
                i += count;
                writer.Reset();
                new NpcBoatStateMsg { Tick = tick, Boats = poses }.Serialize(writer);
                SendNpcBody(target, bubble, DeliveryMethod.ReliableOrdered,
                    new ArraySegment<byte>(writer.Data, 0, writer.Length), cache.StampedProducer);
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
