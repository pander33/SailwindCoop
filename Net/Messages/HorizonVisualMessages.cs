using System;
using System.IO;
using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    // Optional rendered deck points only; not item IDs, fuel, derived light intensity or gameplay.
    public sealed class FarBoatVisualMsg : INetMessage
    {
        public const int MaxPoints = 8;
        public ushort BoatIndex;
        public uint Generation;
        public uint ReceiverBubble, ReceiverEpoch;
        public long Tick;
        public Vector3[] LitPoints = Array.Empty<Vector3>();
        public MsgType Type => MsgType.FarBoatVisual;

        public void Serialize(NetDataWriter w)
        {
            Vector3[] points = LitPoints ?? Array.Empty<Vector3>();
            if (points.Length > MaxPoints) throw new InvalidDataException("Too many horizon lamp points");
            w.Put(BoatIndex);
            w.Put(Generation);
            w.Put(ReceiverBubble);
            w.Put(ReceiverEpoch);
            w.Put(Tick);
            w.Put((byte)points.Length);
            for (int i = 0; i < points.Length; i++)
            {
                if (!ValidPoint(points[i])) throw new InvalidDataException("Invalid horizon lamp point");
                w.PutVector3(points[i]);
            }
        }

        public void Deserialize(NetDataReader r)
        {
            BoatIndex = r.GetUShort();
            Generation = r.GetUInt();
            ReceiverBubble = r.GetUInt();
            ReceiverEpoch = r.GetUInt();
            Tick = r.GetLong();
            int count = r.GetByte();
            if (count > MaxPoints || r.AvailableBytes != count * 12)
                throw new InvalidDataException("Invalid horizon lamp points length");
            LitPoints = count == 0 ? Array.Empty<Vector3>() : new Vector3[count];
            for (int i = 0; i < count; i++)
            {
                Vector3 v = r.GetVector3();
                if (!ValidPoint(v)) throw new InvalidDataException("Invalid horizon lamp point");
                LitPoints[i] = v;
            }
        }

        internal static bool ValidPoint(Vector3 v) =>
            Math.Abs(v.x) <= 64f && Math.Abs(v.y) <= 32f && Math.Abs(v.z) <= 64f;
    }
}
