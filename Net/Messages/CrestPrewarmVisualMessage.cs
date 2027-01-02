using System;
using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    internal static class CrestWaveRouting
    {
        internal static bool IsLegacyStream(MsgType type) => type == MsgType.EnvState || type == MsgType.WavePhases;

        internal static bool MatchesFollowerRoute(RelayStampedEnvelopeMsg env, uint bubble, uint epoch, uint leader) =>
            env != null && IsLegacyStream(env.InnerMsgType) &&
            bubble != 0u && epoch != 0u && leader != 0u &&
            env.BubbleId == bubble && env.BubbleEpoch == epoch && env.TrueSenderNetId == leader;
    }

    // One compatible leader sample, captured atomically from a single local Crest frame.
    // Upload receiver fields are zero; server stamps them before sending to an eligible
    // observer. A same-bubble sample is used only by negotiated follower playback.
    public sealed class CrestPrewarmVisualMsg : INetMessage
    {
        public const int SetCount = 3;
        public const int MaxPhasesPerSet = 192;
        public sealed class Set
        {
            public uint Layout;
            public float Direction, Weight;
            public bool Active;
            public float[] Phases;
        }

        public uint SourceBubble, SourceEpoch, SourceLeader, ReceiverBubble, ReceiverEpoch;
        public long ServerTick;
        public float OriginX, OriginZ, OceanTime, Rate;
        public Set[] Sets;
        public MsgType Type => MsgType.CrestPrewarmVisual;

        public void Serialize(NetDataWriter w)
        {
            if (!ValidHeader() || Sets == null || Sets.Length != SetCount) throw new InvalidDataException("Invalid Crest sample");
            w.Put(SourceBubble); w.Put(SourceEpoch); w.Put(SourceLeader);
            w.Put(ReceiverBubble); w.Put(ReceiverEpoch); w.Put(ServerTick);
            w.Put(OriginX); w.Put(OriginZ); w.Put(OceanTime); w.Put(Rate);
            foreach (Set set in Sets)
            {
                if (!ValidSet(set)) throw new InvalidDataException("Invalid Crest set");
                w.Put(set.Layout); w.Put(set.Direction); w.Put(set.Weight); w.Put(set.Active);
                w.Put((ushort)set.Phases.Length);
                foreach (float phase in set.Phases) w.Put(phase);
            }
        }

        public void Deserialize(NetDataReader r)
        {
            SourceBubble = r.GetUInt(); SourceEpoch = r.GetUInt(); SourceLeader = r.GetUInt();
            ReceiverBubble = r.GetUInt(); ReceiverEpoch = r.GetUInt(); ServerTick = r.GetLong();
            OriginX = r.GetFloat(); OriginZ = r.GetFloat(); OceanTime = r.GetFloat(); Rate = r.GetFloat();
            if (!ValidHeader()) throw new InvalidDataException("Invalid Crest header");
            Sets = new Set[SetCount];
            for (int i = 0; i < SetCount; i++)
            {
                var set = new Set { Layout = r.GetUInt(), Direction = r.GetFloat(), Weight = r.GetFloat(), Active = r.GetBool() };
                int n = r.GetUShort();
                if (n <= 0 || n > MaxPhasesPerSet || r.AvailableBytes < n * 4)
                    throw new InvalidDataException("Invalid Crest phase count");
                set.Phases = new float[n];
                for (int j = 0; j < n; j++) set.Phases[j] = r.GetFloat();
                if (!ValidSet(set)) throw new InvalidDataException("Invalid Crest set");
                Sets[i] = set;
            }
        }

        private bool ValidHeader() => SourceBubble != 0u && SourceEpoch != 0u && SourceLeader != 0u &&
            (ReceiverBubble == 0u) == (ReceiverEpoch == 0u) && ServerTick > 0 &&
            Math.Abs(OriginX) < 10000000f && Math.Abs(OriginZ) < 10000000f &&
            OceanTime >= 0f && OceanTime <= 100000000f && Rate >= 0f && Rate <= 2000f;

        internal static bool ValidSet(Set set)
        {
            if (set == null || set.Layout == 0u || Math.Abs(set.Direction) > 720f ||
                float.IsNaN(set.Direction) || !(set.Weight >= 0f && set.Weight <= WavePhasesMsg.MaxWaveWeight) ||
                set.Phases == null || set.Phases.Length == 0 || set.Phases.Length > MaxPhasesPerSet) return false;
            foreach (float v in set.Phases)
                if (!(Math.Abs(v) <= 100000000f)) return false;
            return true;
        }

        internal bool MatchesFollowerSource(uint bubble, uint epoch, uint leader) =>
            bubble != 0u && epoch != 0u && leader != 0u && SourceBubble == bubble && ReceiverBubble == bubble &&
            SourceEpoch == epoch && ReceiverEpoch == epoch && SourceLeader == leader;

        public CrestPrewarmVisualMsg ForReceiver(uint bubble, uint epoch) => new CrestPrewarmVisualMsg
        {
            SourceBubble = SourceBubble, SourceEpoch = SourceEpoch, SourceLeader = SourceLeader,
            ReceiverBubble = bubble, ReceiverEpoch = epoch, ServerTick = ServerTick, OriginX = OriginX,
            OriginZ = OriginZ, OceanTime = OceanTime, Rate = Rate, Sets = Sets,
        };
    }
}
