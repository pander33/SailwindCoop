using System;
using System.IO;
using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    // Render-only EO traffic in the authority's observed area; never a trade or a
    // vanilla NPCBoatState. A zero-entry packet withdraws a previous view.
    public sealed class EoTraderVisualMsg : INetMessage
    {
        internal const int Limit = 48, RigBytes = 96;
        internal const float CoverageMeters = 1200f, MaxObservedMeters = 16000f;
        internal const double LifetimeSeconds = 4;
        internal const ModFeatures Feature = ModFeatures.EconomyOverhaul | ModFeatures.EoTraderVisual124;

        public struct Entry
        {
            public int Id;
            public string Rig;
            public Vector3 RealPos;
            public Quaternion Rotation;
            public ushort Good;
            public bool Lit;
        }

        public ulong Sequence = 1;
        public uint Source;
        public Vector3 Center;
        public Entry[] Actors = Array.Empty<Entry>();
        public MsgType Type => MsgType.EoTraderVisual;

        internal bool Covers(Vector3 at) => Actors.Length > 0 && NearXZ(at, Center, CoverageMeters);

        internal static bool NearXZ(Vector3 a, Vector3 b, float radius)
        {
            float x = a.x - b.x, z = a.z - b.z;
            return x * x + z * z <= radius * radius;
        }

        internal static bool RegularId(int id) => id >= 0 && id < 100000; // EO 1.2.4 OfficeFleet.FirstId

        internal static bool ValidPoint(Vector3 v) =>
            Math.Abs(v.x) <= 4000000f && Math.Abs(v.y) <= 4000f && Math.Abs(v.z) <= 4000000f;

        internal static bool ValidEntry(Entry row, Vector3 center)
        {
            float n = row.Rotation.x * row.Rotation.x + row.Rotation.y * row.Rotation.y +
                      row.Rotation.z * row.Rotation.z + row.Rotation.w * row.Rotation.w;
            return RegularId(row.Id) && !string.IsNullOrEmpty(row.Rig) &&
                System.Text.Encoding.UTF8.GetByteCount(row.Rig) <= RigBytes && row.Rig.IndexOf('\0') < 0 &&
                ValidPoint(row.RealPos) && NearXZ(row.RealPos, center, MaxObservedMeters) &&
                n >= 0.98f && n <= 1.02f && row.Good < 4096;
        }

        internal bool Valid()
        {
            if (Sequence == 0 || !ValidPoint(Center) || Actors == null || Actors.Length > Limit) return false;
            for (int i = 0; i < Actors.Length; i++)
            {
                if (!ValidEntry(Actors[i], Center) || (i > 0 && Actors[i].Id <= Actors[i - 1].Id)) return false;
            }
            return true;
        }

        public void Serialize(NetDataWriter w)
        {
            if (!Valid()) throw new InvalidDataException("Invalid EO trader visual snapshot.");
            w.Put(Sequence); w.Put(Source); w.PutVector3(Center); w.Put((byte)Actors.Length);
            foreach (var row in Actors)
            {
                w.Put(row.Id); w.Put(row.Rig); w.PutVector3(row.RealPos); w.PutQuaternion(row.Rotation);
                w.Put(row.Good); w.Put(row.Lit);
            }
        }

        public void Deserialize(NetDataReader r)
        {
            Sequence = r.GetULong(); Source = r.GetUInt(); Center = r.GetVector3();
            int count = r.GetByte();
            if (count > Limit || count * 37 > r.AvailableBytes) throw new InvalidDataException("Invalid EO trader count.");
            Actors = count == 0 ? Array.Empty<Entry>() : new Entry[count];
            for (int i = 0; i < count; i++)
            {
                int id = r.GetInt();
                int stringLength = r.PeekUShort();
                if (stringLength <= 1 || stringLength - 1 > RigBytes || stringLength > r.AvailableBytes - 1)
                    throw new InvalidDataException("Invalid EO trader rig key.");
                Actors[i] = new Entry
                {
                    Id = id, Rig = r.GetString(), RealPos = r.GetVector3(), Rotation = r.GetQuaternion(),
                    Good = r.GetUShort(), Lit = r.GetBool()
                };
            }
            if (!Valid()) throw new InvalidDataException("Invalid EO trader visual snapshot.");
        }
    }

    // Receive-only stream cache. A late join can use an unexpired full snapshot;
    // a source change, explicit withdrawal or silence does not keep actors alive.
    internal sealed class EoTraderVisualLease
    {
        private EoTraderVisualMsg _current;
        private double _at;
        internal bool Receive(EoTraderVisualMsg value, double now)
        {
            if (value == null || value.Source == 0 || !value.Valid() ||
                (_current != null && value.Source == _current.Source && value.Sequence <= _current.Sequence))
                return false;
            _current = value; _at = now;
            return true;
        }
        internal EoTraderVisualMsg Current(double now) =>
            _current != null && now - _at >= 0 && now - _at < EoTraderVisualMsg.LifetimeSeconds ? _current : null;
        internal void Clear() => _current = null;
    }
}
