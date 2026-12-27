using System;
using System.IO;

namespace SailwindCoop.Net
{
    internal enum AdminTargetKind : byte { Item = 1, Vessel = 2, Player = 3, Bubble = 4 }

    // Shared selection/identity snapshot. This is not a permission or sufficient
    // mutation witness: each domain still resolves and validates live state, pose,
    // support, holder, lease and revisions in its own Prepare and Apply.
    internal readonly struct AdminTargetRef
    {
        internal readonly AdminTargetKind Kind;
        internal readonly Guid WorldId, Id, VesselId;
        internal readonly ulong WorldEpoch;
        internal readonly uint NumericId, Revision, LifecycleRevision, Generation,
            BubbleId, BubbleEpoch, LeaderNetId, PoseEpoch;
        internal readonly int PrefabIndex;
        internal readonly ushort BoatIndex;
        internal const int EncodedLength = 96;
        private const byte Version = 1;

        internal AdminTargetRef(AdminTargetKind kind, Guid worldId, ulong worldEpoch, Guid id = default,
            uint numericId = 0, int prefabIndex = -1, ushort boatIndex = 0, uint revision = 0,
            uint lifecycleRevision = 0, Guid vesselId = default, uint generation = 0,
            uint bubbleId = 0, uint bubbleEpoch = 0, uint leaderNetId = 0, uint poseEpoch = 0)
        {
            Kind=kind; WorldId=worldId; WorldEpoch=worldEpoch; Id=id; NumericId=numericId;
            PrefabIndex=prefabIndex; BoatIndex=boatIndex; Revision=revision; LifecycleRevision=lifecycleRevision;
            VesselId=vesselId; Generation=generation; BubbleId=bubbleId; BubbleEpoch=bubbleEpoch;
            LeaderNetId=leaderNetId; PoseEpoch=poseEpoch;
        }

        // Zero revision can mean "not locally known" in a read request.
        // Zero PoseEpoch is a valid initial pose epoch. Generation, when a deck
        // or vessel is named, is always required. Never interpret absence as shore.
        internal bool IsValid
        {
            get
            {
                if (WorldId == Guid.Empty || WorldEpoch == 0 || BoatIndex == ushort.MaxValue ||
                    (VesselId != Guid.Empty && Generation == 0) || PrefabIndex < -1 ||
                    (Kind != AdminTargetKind.Bubble && ((BubbleId == 0) != (BubbleEpoch == 0))) ||
                    (LeaderNetId != 0 && (LeaderNetId <= 1 || BubbleEpoch == 0))) return false;
                switch (Kind)
                {
                    case AdminTargetKind.Item:
                        return Id == Guid.Empty && NumericId != 0 && NumericId <= int.MaxValue && PrefabIndex >= 0 &&
                            (VesselId != Guid.Empty || Generation == 0);
                    case AdminTargetKind.Vessel:
                        return Id != Guid.Empty && NumericId == 0 && BoatIndex != 0 && Generation != 0 &&
                            (VesselId == Guid.Empty || VesselId == Id);
                    case AdminTargetKind.Player:
                        return Id != Guid.Empty && NumericId > 1 && (VesselId != Guid.Empty || Generation == 0);
                    case AdminTargetKind.Bubble:
                        return Id == Guid.Empty && NumericId != 0 && BubbleEpoch != 0 &&
                            (BubbleId == 0 || BubbleId == NumericId) && VesselId == Guid.Empty &&
                            Generation == 0 && BoatIndex == 0;
                    default: return false;
                }
            }
        }

        internal bool MatchesWorld(string worldId, ulong worldEpoch) =>
            IsValid && WorldEpoch == worldEpoch && Guid.TryParse(worldId, out Guid world) && WorldId == world;

        internal byte[] Encode()
        {
            if (!IsValid) throw new InvalidDataException("Invalid admin target identity.");
            using var stream = new MemoryStream(EncodedLength);
            using var w = new BinaryWriter(stream);
            w.Write(Version); w.Write((byte)Kind); w.Write(WorldId.ToByteArray()); w.Write(WorldEpoch);
            w.Write(Id.ToByteArray()); w.Write(NumericId); w.Write(PrefabIndex); w.Write(BoatIndex);
            w.Write(Revision); w.Write(LifecycleRevision); w.Write(VesselId.ToByteArray()); w.Write(Generation);
            w.Write(BubbleId); w.Write(BubbleEpoch); w.Write(LeaderNetId); w.Write(PoseEpoch);
            return stream.ToArray();
        }

        internal static bool TryRead(byte[] bytes, out AdminTargetRef target)
        {
            target = default;
            if (bytes == null || bytes.Length != EncodedLength || bytes[0] != Version) return false;
            using var r = new BinaryReader(new MemoryStream(bytes, false));
            r.ReadByte();
            var value = new AdminTargetRef((AdminTargetKind)r.ReadByte(), new Guid(r.ReadBytes(16)), r.ReadUInt64(),
                new Guid(r.ReadBytes(16)), r.ReadUInt32(), r.ReadInt32(), r.ReadUInt16(), r.ReadUInt32(),
                r.ReadUInt32(), new Guid(r.ReadBytes(16)), r.ReadUInt32(), r.ReadUInt32(), r.ReadUInt32(),
                r.ReadUInt32(), r.ReadUInt32());
            if (!value.IsValid) return false;
            target = value;
            return true;
        }
    }
}
