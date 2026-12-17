using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    internal enum NativeFittingKind : byte { Wall = 1, DeckHook, Occupant, Hand }

    // Only the endpoints of actual typed bonds are seeded. A dormant fitting
    // may be outside the initial radius, so a link alone is not sufficient.
    internal readonly struct NativeFittingSeed
    {
        internal readonly NativeFittingKind Kind;
        internal readonly Guid Vessel;
        internal readonly ushort Boat;
        internal readonly uint Generation, Item, Revision, Life, Parent, Holder;
        internal readonly int Prefab, Hull;
        internal readonly bool Nailed;
        internal readonly float Amount, Health;
        internal readonly float[] Extras;
        internal readonly NativeWallHullPose Pose;
        internal const int Bytes = 1 + 16 + 2 + 8 * 4 + 1 + 14 * 4;
        internal NativeFittingSeed(NativeFittingKind kind, Guid vessel, ushort boat, uint generation, int hull,
            uint item, int prefab, uint revision, uint life, uint parent, uint holder, bool nailed,
            float amount, float health, float[] extras, NativeWallHullPose pose)
        {
            Kind = kind; Vessel = vessel; Boat = boat; Generation = generation; Hull = hull;
            Item = item; Prefab = prefab; Revision = revision; Life = life; Parent = parent; Holder = holder;
            Nailed = nailed; Amount = amount; Health = health; Extras = extras; Pose = pose;
        }

        internal static NativeFittingSeed From(ItemRecord item, VesselRecord vessel, NativeFittingKind kind, uint holder = 0)
        {
            if (!WorldPortCatalog.ConvertBodyLocalToHullLocal(vessel.PrefabIndex, item.LocalPos, item.LocalRot,
                out var pos, out var rot)) throw new ArgumentException("Unknown native fitting hull layout.");
            return new NativeFittingSeed(kind, vessel.VesselId, vessel.BoatIndex, vessel.Generation, vessel.PrefabIndex,
                item.ItemId, item.PrefabIndex, item.ItemRevision, item.LifecycleRevision, item.ParentItemId, holder,
                item.Nailed, item.Amount, item.Health, item.ExtraValues, new NativeWallHullPose(pos, rot));
        }

        internal bool IsValid
        {
            get
            {
                if (Vessel == Guid.Empty || Boat == 0 || Boat == ushort.MaxValue || Generation == 0 ||
                    Item == 0 || Item > int.MaxValue || Revision == 0 || Life == 0 ||
                    !WorldPortCatalog.TryGetVesselHullInBody(Hull, out _, out _) || !Pose.IsValid ||
                    !Finite(Amount) || !Finite(Health) || Extras == null || Extras.Length != 5) return false;
                foreach (float f in Extras) if (!Finite(f)) return false;
                switch (Kind)
                {
                    case NativeFittingKind.Wall:
                        return Parent == 0 && Holder == 0 && Life >= 2 && Revision >= 2 && NativeWallPrefabs.Supports(Prefab);
                    case NativeFittingKind.DeckHook:
                        return Parent == 0 && Holder == 0 && Prefab == NativeLampSocketCatalog.LampHook && Nailed;
                    case NativeFittingKind.Occupant:
                        return Parent > 0 && Parent <= int.MaxValue && Parent != Item && Holder == 0 && !Nailed &&
                            NativeLampSocketCatalog.IsHangable(Prefab) && Life >= 2 && Revision >= 2;
                    case NativeFittingKind.Hand:
                        return Parent == 0 && Holder != 0 && !Nailed && NativeWallPrefabs.Supports(Prefab) &&
                            Life >= 3 && Revision >= 3;
                    default: return false;
                }
            }
        }

        private static bool Finite(float value) => !float.IsInfinity(value) && !float.IsNaN(value);

        internal bool SameEndpoint(NativeFittingSeed other) =>
            Vessel == other.Vessel && Boat == other.Boat && Generation == other.Generation &&
            Hull == other.Hull && Item == other.Item && Prefab == other.Prefab;

        internal bool SameFact(NativeFittingSeed other)
        {
            if (!SameEndpoint(other) || Revision != other.Revision || Life != other.Life ||
                Kind != other.Kind || Parent != other.Parent || Holder != other.Holder || Nailed != other.Nailed ||
                Amount != other.Amount || Health != other.Health || !Pose.Position.Equals(other.Pose.Position) ||
                !Pose.Rotation.Equals(other.Pose.Rotation)) return false;
            for (int i = 0; i < 5; i++) if (Extras[i] != other.Extras[i]) return false;
            return true;
        }

        internal void Write(NetDataWriter w)
        {
            if (!IsValid) throw new ArgumentException("Invalid fitting seed.");
            w.Put((byte)Kind); BubbleWire.PutGuid(w, Vessel); w.Put(Boat); w.Put(Generation); w.Put(Hull);
            w.Put(Item); w.Put(Prefab); w.Put(Revision); w.Put(Life); w.Put(Parent); w.Put(Holder);
            w.Put(Nailed); w.Put(Amount); w.Put(Health);
            foreach (float f in Extras) w.Put(f);
            w.Put(Pose.Position.x); w.Put(Pose.Position.y); w.Put(Pose.Position.z);
            w.Put(Pose.Rotation.x); w.Put(Pose.Rotation.y); w.Put(Pose.Rotation.z); w.Put(Pose.Rotation.w);
        }

        internal static bool Read(NetDataReader r, out NativeFittingSeed seed)
        {
            var kind = (NativeFittingKind)r.GetByte();
            var vessel = BubbleWire.ReadGuid(r);
            ushort boat = r.GetUShort();
            uint gen = r.GetUInt();
            int hull = r.GetInt();
            uint item = r.GetUInt();
            int prefab = r.GetInt();
            uint revision = r.GetUInt(), life = r.GetUInt(), parent = r.GetUInt(), holder = r.GetUInt();
            byte nail = r.GetByte();
            float amount = r.GetFloat(), health = r.GetFloat();
            var extras = new float[5];
            for (int i = 0; i < 5; ++i) extras[i] = r.GetFloat();
            var p = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
            var q = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat());
            seed = new NativeFittingSeed(kind, vessel, boat, gen, hull, item, prefab, revision, life, parent, holder,
                nail == 1, amount, health, extras, new NativeWallHullPose(p, q));
            return nail <= 1 && seed.IsValid;
        }
    }

    internal static class NativeFixtureWire
    {
        internal const int MaxRows = 32, MaxParts = 384;
        private const int Header = 2 + ScopedAuthorityWire.KeyBytes + 4 + 4 + 8 + 2 + 2 + 2;

        internal static BubbleControlEnvelopeMsg Deliver(bool baseline, ScopedJoinKey key, uint bubble, uint epoch,
            ulong cut, ushort part, ushort parts, NativeFittingSeed[] seeds)
        {
            if (!Valid(key, bubble, epoch, cut, part, parts, seeds?.Length ?? -1, baseline))
                throw new ArgumentException("Invalid fitting seed batch.");
            var w = NativeLampSocketWire.Start(baseline ? NativeSocketPacketKind.FixtureSnapshot : NativeSocketPacketKind.FixtureDelta);
            key.Write(w); w.Put(bubble); w.Put(epoch); w.Put(cut);
            w.Put(part); w.Put(parts); w.Put((ushort)seeds.Length);
            foreach (var seed in seeds) seed.Write(w);
            return NativeLampSocketWire.Finish(w);
        }

        internal static bool TryRead(BubbleControlEnvelopeMsg env, bool baseline, ScopedJoinKey key, uint bubble,
            uint epoch, out ulong cut, out ushort part, out ushort parts, out NativeFittingSeed[] seeds)
        {
            cut = 0; part = parts = 0; seeds = null;
            if (!NativeLampSocketWire.TryRead(env, baseline ? NativeSocketPacketKind.FixtureSnapshot : NativeSocketPacketKind.FixtureDelta,
                Header, Header + MaxRows * NativeFittingSeed.Bytes, out var r) || !ScopedJoinKey.Read(r).Equals(key) ||
                r.GetUInt() != bubble || r.GetUInt() != epoch) return false;
            cut = r.GetULong(); part = r.GetUShort(); parts = r.GetUShort();
            int count = r.GetUShort();
            if (!Valid(key, bubble, epoch, cut, part, parts, count, baseline) ||
                r.AvailableBytes != count * NativeFittingSeed.Bytes) return false;
            var rows = new NativeFittingSeed[count];
            for (int i = 0; i < count; ++i)
                if (!NativeFittingSeed.Read(r, out rows[i]) || baseline && rows[i].Kind == NativeFittingKind.Hand)
                    return false;
            seeds = rows;
            return r.EndOfData;
        }

        private static bool Valid(ScopedJoinKey key, uint bubble, uint epoch, ulong cut, ushort part, ushort parts,
            int count, bool baseline) =>
            key.IsValid && bubble > 0 && epoch > 0 && cut >= key.OpId && parts <= MaxParts && part < parts &&
            count >= 0 && count <= MaxRows && (baseline ? parts == 1 || count > 0 : parts == 1 && count == 1);
    }
}
