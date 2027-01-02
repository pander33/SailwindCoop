using System;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    internal enum ItemRejectReason : byte
    {
        None = 0,
        HandoverFence = 1,
    }

    internal readonly struct DeckFenceStateFrame
    {
        internal readonly uint BubbleId;
        internal readonly uint BubbleEpoch;
        internal readonly ushort BoatIndex;
        internal readonly uint Generation;
        internal readonly bool Fenced;
        internal readonly uint AuthorityTransfer;

        internal DeckFenceStateFrame(uint bubbleId, uint bubbleEpoch, ushort boatIndex, uint generation, bool fenced, uint authorityTransfer = 0)
        {
            BubbleId = bubbleId;
            BubbleEpoch = bubbleEpoch;
            BoatIndex = boatIndex;
            Generation = generation;
            Fenced = fenced;
            AuthorityTransfer = authorityTransfer;
        }
    }

    internal readonly struct ItemRequestRejectedFrame
    {
        internal readonly uint RequestId;
        internal readonly int InstanceId;
        internal readonly ItemAction Action;
        internal readonly ushort BoatIndex;
        internal readonly uint BubbleId;
        internal readonly uint BubbleEpoch;
        internal readonly ItemRejectReason Reason;

        internal ItemRequestRejectedFrame(
            uint requestId,
            int instanceId,
            ItemAction action,
            ushort boatIndex,
            uint bubbleId,
            uint bubbleEpoch,
            ItemRejectReason reason)
        {
            RequestId = requestId;
            InstanceId = instanceId;
            Action = action;
            BoatIndex = boatIndex;
            BubbleId = bubbleId;
            BubbleEpoch = bubbleEpoch;
            Reason = reason;
        }
    }

    /// <summary>
    /// Server-to-client deck fence lifecycle and correlated item request rejection frames
    /// carried inside <see cref="BubbleControlEnvelopeMsg"/>.
    /// </summary>
    internal static class DeckFenceWire
    {
        internal const ushort FenceStateSubtype = 213;
        internal const ushort ItemRequestRejectedSubtype = 214;

        private const int FenceStateBytes = 19; // route, boat, generation, fence, current transfer
        private const int ItemRejectedBytes = 20; // uint + int + byte + ushort + uint + uint + byte

        internal static bool IsEnvelope(ushort subType) =>
            subType == FenceStateSubtype || subType == ItemRequestRejectedSubtype;

        internal static BubbleControlEnvelopeMsg EncodeFenceState(in DeckFenceStateFrame frame)
        {
            var w = new NetDataWriter(true, FenceStateBytes);
            w.Put(frame.BubbleId);
            w.Put(frame.BubbleEpoch);
            w.Put(frame.BoatIndex);
            w.Put(frame.Generation);
            w.Put(frame.Fenced);
            w.Put(frame.AuthorityTransfer);
            return new BubbleControlEnvelopeMsg
            {
                SubType = FenceStateSubtype,
                Payload = w.CopyData(),
            };
        }

        internal static bool TryReadFenceState(BubbleControlEnvelopeMsg env, out DeckFenceStateFrame frame)
        {
            frame = default;
            if (env == null || env.SubType != FenceStateSubtype || env.Payload == null || env.Payload.Length != FenceStateBytes)
                return false;
            var r = new NetDataReader(env.Payload, 0, env.Payload.Length);
            uint bubbleId = r.GetUInt();
            uint bubbleEpoch = r.GetUInt();
            ushort boatIndex = r.GetUShort();
            uint generation = r.GetUInt();
            bool fenced = r.GetBool();
            uint transfer = r.GetUInt();
            if (!r.EndOfData || boatIndex == 0 || boatIndex == ushort.MaxValue) return false;
            frame = new DeckFenceStateFrame(bubbleId, bubbleEpoch, boatIndex, generation, fenced, transfer);
            return true;
        }

        internal static BubbleControlEnvelopeMsg EncodeItemRequestRejected(in ItemRequestRejectedFrame frame)
        {
            var w = new NetDataWriter(true, ItemRejectedBytes);
            w.Put(frame.RequestId);
            w.Put(frame.InstanceId);
            w.Put((byte)frame.Action);
            w.Put(frame.BoatIndex);
            w.Put(frame.BubbleId);
            w.Put(frame.BubbleEpoch);
            w.Put((byte)frame.Reason);
            return new BubbleControlEnvelopeMsg
            {
                SubType = ItemRequestRejectedSubtype,
                Payload = w.CopyData(),
            };
        }

        internal static bool TryReadItemRequestRejected(BubbleControlEnvelopeMsg env, out ItemRequestRejectedFrame frame)
        {
            frame = default;
            if (env == null || env.SubType != ItemRequestRejectedSubtype || env.Payload == null || env.Payload.Length != ItemRejectedBytes)
                return false;
            var r = new NetDataReader(env.Payload, 0, env.Payload.Length);
            uint requestId = r.GetUInt();
            int instanceId = r.GetInt();
            ItemAction action = (ItemAction)r.GetByte();
            ushort boatIndex = r.GetUShort();
            uint bubbleId = r.GetUInt();
            uint bubbleEpoch = r.GetUInt();
            ItemRejectReason reason = (ItemRejectReason)r.GetByte();
            if (!r.EndOfData) return false;
            frame = new ItemRequestRejectedFrame(requestId, instanceId, action, boatIndex, bubbleId, bubbleEpoch, reason);
            return true;
        }
    }
}
