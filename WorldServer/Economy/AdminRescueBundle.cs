using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // One immutable, already validated rescue: a hull relocation, offline crew and loose cargo.
    // The existing item and player reducers take an empty operation ID for these embedded
    // effects (RecordAdminReceipt deliberately ignores it); the hull reducer records the one receipt.
    public sealed partial class EconomyEngine
    {
        internal sealed class RescuePlayerMove
        {
            internal Guid Player;
            internal bool ToDeck;
            internal Vector3 Pos;
            internal Quaternion Rot;
            internal short Port;
            internal string Scene;
        }

        internal sealed class RescueCargoMove
        {
            internal uint Root;
            internal ItemPlacementKind Placement;
            internal Guid Vessel;
            internal Vector3 Pos;
            internal Quaternion Rot;
            internal List<uint> Subtree;
        }

        private const byte RescueBundleVersion = 1;

        internal void CommitAdminRescueBundle(string operation, string fingerprint, long now, Guid vessel, ushort boat,
            string action, Vector3 pos, Quaternion rot, AdminVesselV2Flags flags,
            IReadOnlyList<RescuePlayerMove> players, IReadOnlyList<RescueCargoMove> cargo)
        {
            lock (_txLock)
            {
                if (FindAdminReceipt(_db, operation) != null) return;
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(RescueBundleVersion);
                    w.Write(operation); w.Write(fingerprint); w.Write(now);
                    w.Write(vessel.ToByteArray()); w.Write(boat);
                    w.Write(action);
                    WriteRescuePose(w, pos, rot);
                    w.Write((ushort)flags);
                    w.Write(players.Count);
                    foreach (var move in players)
                    {
                        w.Write(move.Player.ToByteArray());
                        w.Write(move.ToDeck);
                        WriteRescuePose(w, move.Pos, move.Rot);
                        w.Write(move.Port); w.Write(move.Scene ?? "");
                    }
                    w.Write(cargo.Count);
                    foreach (var move in cargo)
                    {
                        w.Write(move.Root); w.Write((byte)move.Placement); w.Write(move.Vessel.ToByteArray());
                        WriteRescuePose(w, move.Pos, move.Rot);
                        w.Write(move.Subtree.Count);
                        foreach (uint item in move.Subtree) w.Write(item);
                    }
                });
                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.AdminRescueBundle, now, w => w.Write(facts), () =>
                {
                    using (var reader = new BinaryReader(new MemoryStream(facts)))
                        ApplyAdminRescueBundle(reader);
                });
            }
        }

        private static void WriteRescuePose(BinaryWriter w, Vector3 p, Quaternion q)
        {
            w.Write(p.x); w.Write(p.y); w.Write(p.z);
            w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w);
        }

        private static void ReadRescuePose(BinaryReader r, out Vector3 p, out Quaternion q)
        {
            p = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            q = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        }

        private static int RescueCount(BinaryReader r, int max, int minRowBytes)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > max || (long)count * minRowBytes > r.BaseStream.Length - r.BaseStream.Position)
                throw new InvalidDataException("Invalid admin rescue count.");
            return count;
        }

        private void ApplyAdminRescueBundle(BinaryReader r)
        {
            if (r.ReadByte() != RescueBundleVersion) throw new InvalidDataException("Unknown admin rescue bundle.");
            string operation = r.ReadString(), fingerprint = r.ReadString();
            long now = r.ReadInt64();
            var vessel = new Guid(r.ReadBytes(16));
            ushort boat = r.ReadUInt16();
            string action = r.ReadString();
            ReadRescuePose(r, out var pos, out var rot);
            var flags = (AdminVesselV2Flags)r.ReadUInt16();
            var players = new RescuePlayerMove[RescueCount(r, 1000000, 48)];
            for (int i = 0; i < players.Length; i++)
            {
                var move = players[i] = new RescuePlayerMove { Player = new Guid(r.ReadBytes(16)), ToDeck = r.ReadBoolean() };
                ReadRescuePose(r, out move.Pos, out move.Rot);
                move.Port = r.ReadInt16(); move.Scene = r.ReadString();
            }
            var cargo = new RescueCargoMove[RescueCount(r, 50, 53)];
            for (int i = 0; i < cargo.Length; i++)
            {
                var move = cargo[i] = new RescueCargoMove
                {
                    Root = r.ReadUInt32(), Placement = (ItemPlacementKind)r.ReadByte(), Vessel = new Guid(r.ReadBytes(16))
                };
                ReadRescuePose(r, out move.Pos, out move.Rot);
                int count = RescueCount(r, 4096, sizeof(uint));
                move.Subtree = new List<uint>(count);
                for (int j = 0; j < count; j++) move.Subtree.Add(r.ReadUInt32());
            }
            if (r.BaseStream.Position != r.BaseStream.Length) throw new InvalidDataException("Invalid admin rescue length.");
            if (FindAdminReceipt(_db, operation) != null) return;
            // Decode the entire record before affecting the live world. Neither the old reader
            // nor any incomplete subrecord can be mistaken for a successful rescue.
            void Apply(Action<BinaryWriter> encode, Action<BinaryReader> reducer)
            {
                using (var body = new BinaryReader(new MemoryStream(EncodeFacts(encode))))
                    reducer(body);
            }
            foreach (var move in players)
            {
                if (move.ToDeck)
                    Apply(w =>
                    {
                        w.Write(""); w.Write(""); w.Write(now);
                        w.Write(move.Player.ToByteArray()); w.Write(vessel.ToByteArray()); w.Write(boat);
                        WriteRescuePose(w, move.Pos, move.Rot);
                    }, ApplyAdminPlayerEvacuateToVessel);
                else
                    Apply(w =>
                    {
                        w.Write(""); w.Write(""); w.Write(now);
                        w.Write(move.Player.ToByteArray()); w.Write(move.Port); w.Write(move.Scene);
                        w.Write(move.Pos.x); w.Write(move.Pos.y); w.Write(move.Pos.z);
                    }, ApplyAdminPlayerEvacuate);
            }
            foreach (var move in cargo)
                Apply(w =>
                {
                    w.Write(""); w.Write(""); w.Write(now);
                    w.Write((byte)1); // existing AdminItemMove: Move
                    w.Write(move.Root); w.Write((byte)move.Placement); w.Write(move.Vessel.ToByteArray());
                    w.Write(0u); w.Write("");
                    WriteRescuePose(w, move.Pos, move.Rot);
                    w.Write(true); w.Write(move.Subtree.Count);
                    foreach (uint item in move.Subtree) w.Write(item);
                }, ApplyAdminItemMove);
            // The final reducer installs the hull's operation ID and the only technical receipt.
            Apply(w =>
            {
                w.Write(vessel.ToByteArray()); w.Write(action); w.Write(operation); w.Write(fingerprint); w.Write(""); // unused legacy note
                w.Write(now); WriteRescuePose(w, pos, rot); w.Write((ushort)flags);
            }, ApplyAdminVesselV2);
        }
    }
}
