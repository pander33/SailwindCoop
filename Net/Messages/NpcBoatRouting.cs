using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    internal static class NpcBoatRouting
    {
        private const int BodyHeader = sizeof(long) + sizeof(byte) + sizeof(float);
        private const int EntryBytes = 50;
        internal const int MaxBodyBytes = BodyHeader + NpcBoatStateMsg.MaxPerPacket * EntryBytes;
        internal const int EnvelopeHeaderBytes = 3 * sizeof(uint) + sizeof(byte) + sizeof(int);
        internal const int MaxLivePackets = 3;
        internal const int LiveKeepaliveLimit = 8;
        internal const int LiveUrgentLimit = NpcBoatStateMsg.MaxPerPacket * MaxLivePackets - LiveKeepaliveLimit;

        // Reserve room in the whole tick, not in the last urgent datagram.
        // An exactly full urgent packet must not consume the dormant budget.
        internal static int FillLivePacket(IReadOnlyList<NpcBoatStateMsg.Entry> urgent,
            IReadOnlyList<NpcBoatStateMsg.Entry> dormant, int offset, List<NpcBoatStateMsg.Entry> packet)
        {
            packet.Clear();
            int urgentCount = Math.Min(urgent.Count, LiveUrgentLimit);
            int total = urgentCount + Math.Min(dormant.Count, LiveKeepaliveLimit);
            if (offset < 0 || offset >= total) return 0;
            int end = Math.Min(total, offset + NpcBoatStateMsg.MaxPerPacket);
            for (int i = offset; i < end; i++)
                packet.Add(i < urgentCount ? urgent[i] : dormant[i - urgentCount]);
            return packet.Count;
        }

        internal static bool ProducerChanged(uint previousBubble, uint previousLeader, uint bubble, uint leader) =>
            previousBubble != bubble || previousLeader != leader;

        internal static bool MatchesRoute(RelayStampedEnvelopeMsg env, uint bubble, uint epoch, uint leader) =>
            env != null && env.InnerMsgType == MsgType.NpcBoatState &&
            bubble != 0 && epoch != 0 && leader != 0 &&
            env.BubbleId == bubble && env.BubbleEpoch == epoch && env.TrueSenderNetId == leader;

        internal static NpcBoatStateMsg ReadBody(ArraySegment<byte> payload)
        {
            if (payload.Array == null || payload.Count < BodyHeader || payload.Count > MaxBodyBytes)
                return null;
            int count = payload.Array[payload.Offset + sizeof(long)];
            if (count < 1 || count > NpcBoatStateMsg.MaxPerPacket || payload.Count != BodyHeader + count * EntryBytes)
                return null;
            if (!(Protocol.ReadBody(MsgType.NpcBoatState,
                new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count)) is NpcBoatStateMsg state))
                return null;
            for (int i = 0; i < state.Boats.Length; i++)
            {
                var e = state.Boats[i];
                float n = e.Rot.x * e.Rot.x + e.Rot.y * e.Rot.y + e.Rot.z * e.Rot.z + e.Rot.w * e.Rot.w;
                if (!Within(e.RealPos, 4000000f) || !Within(e.RealVel, 5000f) || !(n >= .98f && n <= 1.02f) ||
                    float.IsNaN(e.ParkedTimer) || float.IsInfinity(e.ParkedTimer)) return null;
                for (int j = 0; j < i; j++)
                    if (state.Boats[j].Index == e.Index) return null;
            }
            return state;
        }

        internal static bool IsRecentCaptureTick(long tick, long now, long maxAgeMs, long maxLeadMs)
        {
            if (tick < 0 || now < 0) return false;
            // Both parties sample WorldServer's logic clock. A short skew or
            // reordered sample isn't corruption, and tick zero is valid near
            // startup, not timeless. Compare deltas without overflow.
            return tick <= now ? now - tick <= maxAgeMs : tick - now <= maxLeadMs;
        }

        private static bool Within(Vector3 value, float limit) =>
            Math.Abs(value.x) <= limit && Math.Abs(value.y) <= limit && Math.Abs(value.z) <= limit;

        // A missing producer slot has no final pose. Bound the mirror's lease using
        // four full dormant sweeps, with a floor above Dedicated's 5s baseline age.
        internal static float SlotLeaseSeconds(int slots, int perTick, float hz) =>
            Math.Max(12f, 4f * (1f + (float)Math.Ceiling(slots / (double)Math.Max(1, perTick)) / Math.Max(1f, hz)));

        internal static bool AdvanceLease(ref float silence, float dt, bool paused, float limit)
        {
            if (paused) return false;
            if (dt > 0) silence += Math.Min(0.25f, dt);
            return silence >= limit;
        }

        internal static int NextSlot(ref int cursor, int slots)
        {
            if (slots <= 0) { cursor = 0; return -1; }
            if (cursor < 0 || cursor >= slots) cursor = 0;
            int next = cursor++;
            if (cursor == slots) cursor = 0;
            return next;
        }
    }
}
