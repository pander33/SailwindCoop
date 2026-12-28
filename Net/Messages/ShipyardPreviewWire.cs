using System;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    internal readonly struct ShipyardPreviewFrame
    {
        internal readonly uint BubbleId;
        internal readonly uint BubbleEpoch;
        internal readonly ushort BoatIndex;

        internal ShipyardPreviewFrame(uint bubbleId, uint bubbleEpoch, ushort boatIndex)
        {
            BubbleId = bubbleId;
            BubbleEpoch = bubbleEpoch;
            BoatIndex = boatIndex;
        }
    }

    /// <summary>
    /// Optional client-to-WorldServer shipyard preview heartbeat carried inside
    /// <see cref="BubbleControlEnvelopeMsg"/> without bumping Protocol.Version.
    /// BoatIndex == 0 clears preview state immediately on shipyard exit.
    /// </summary>
    internal static class ShipyardPreviewWire
    {
        internal const ushort Subtype = 215;
        private const byte Version = 1;
        internal const int PayloadBytes = 1 + sizeof(uint) + sizeof(uint) + sizeof(ushort);
        internal const int MaxEnvelopeWireBytes = sizeof(ushort) + sizeof(int) + PayloadBytes;

        internal static bool IsEnvelope(ushort subType) => subType == Subtype;

        internal static bool IsEnvelope(ArraySegment<byte> payload) =>
            payload.Array != null && payload.Count >= 2 &&
            (ushort)(payload.Array[payload.Offset] | (payload.Array[payload.Offset + 1] << 8)) == Subtype;

        internal static BubbleControlEnvelopeMsg Encode(uint bubbleId, uint bubbleEpoch, ushort boatIndex)
        {
            var w = new NetDataWriter(true, PayloadBytes);
            w.Put(Version);
            w.Put(bubbleId);
            w.Put(bubbleEpoch);
            w.Put(boatIndex);
            return new BubbleControlEnvelopeMsg
            {
                SubType = Subtype,
                Payload = w.CopyData(),
            };
        }

        internal static bool TryRead(BubbleControlEnvelopeMsg env, out ShipyardPreviewFrame frame)
        {
            frame = default;
            if (env == null || env.SubType != Subtype || env.Payload == null || env.Payload.Length != PayloadBytes)
                return false;
            var r = new NetDataReader(env.Payload, 0, env.Payload.Length);
            if (r.GetByte() != Version)
                return false;
            uint bubbleId = r.GetUInt();
            uint bubbleEpoch = r.GetUInt();
            ushort boatIndex = r.GetUShort();
            if (!r.EndOfData || bubbleId == 0u || bubbleEpoch == 0u || boatIndex == ushort.MaxValue)
                return false;
            frame = new ShipyardPreviewFrame(bubbleId, bubbleEpoch, boatIndex);
            return true;
        }
    }
}
