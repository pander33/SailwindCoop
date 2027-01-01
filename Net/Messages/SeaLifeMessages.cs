using System;
using System.IO;
using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    public enum SeaLifeAction : byte { Spawn, Poses, Despawn }

    public struct SeaLifePose
    {
        public uint Id;
        public Vector3 Position, Velocity;
        public Quaternion Rotation;
        public int Animation;
        public float Phase, Swim, Bend;

        internal void Write(NetDataWriter writer)
        {
            writer.Put(Id);
            writer.PutVector3(Position);
            writer.PutVector3(Velocity);
            writer.PutQuaternion(Rotation);
            writer.Put(Animation);
            writer.Put(Phase);
            writer.Put(Swim);
            writer.Put(Bend);
        }

        internal static SeaLifePose Read(NetDataReader reader) => new SeaLifePose
        {
            Id = reader.GetUInt(),
            Position = reader.GetVector3(),
            Velocity = reader.GetVector3(),
            Rotation = reader.GetQuaternion(),
            Animation = reader.GetInt(),
            Phase = reader.GetFloat(),
            Swim = reader.GetFloat(),
            Bend = reader.GetFloat(),
        };
    }

    public sealed class SeaLifeMsg : INetMessage
    {
        internal const int PosesPerPacket = 16;
        internal const int MaxAnimalsPerBubble = 256;
        private const int PrefabNameLimit = 64;

        public SeaLifeAction Action;
        public long Tick;
        public uint DespawnId;
        public string Prefab = "";
        public Vector3 Scale;
        public bool Male;
        public SeaLifePose Spawn;
        public SeaLifePose[] Poses = Array.Empty<SeaLifePose>();
        public MsgType Type => MsgType.SeaLife;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put((byte)Action);
            switch (Action)
            {
                case SeaLifeAction.Spawn:
                    writer.Put(Tick);
                    writer.Put(Prefab ?? "", PrefabNameLimit);
                    writer.PutVector3(Scale);
                    writer.Put(Male);
                    Spawn.Write(writer);
                    break;
                case SeaLifeAction.Poses:
                    writer.Put(Tick);
                    if (Poses.Length > PosesPerPacket) throw new InvalidDataException("Too many Sea Life poses");
                    writer.Put((byte)Poses.Length);
                    foreach (var pose in Poses) pose.Write(writer);
                    break;
                case SeaLifeAction.Despawn:
                    writer.Put(DespawnId);
                    break;
            }
        }

        public void Deserialize(NetDataReader reader)
        {
            Action = (SeaLifeAction)reader.GetByte();
            switch (Action)
            {
                case SeaLifeAction.Spawn:
                    Tick = reader.GetLong();
                    Prefab = reader.GetString(PrefabNameLimit);
                    Scale = reader.GetVector3();
                    Male = reader.GetBool();
                    Spawn = SeaLifePose.Read(reader);
                    break;
                case SeaLifeAction.Poses:
                    Tick = reader.GetLong();
                    int count = reader.GetByte();
                    if (count > PosesPerPacket || count * 60 > reader.AvailableBytes)
                        throw new InvalidDataException("Too many or truncated Sea Life poses");
                    Poses = new SeaLifePose[count];
                    for (int i = 0; i < count; i++) Poses[i] = SeaLifePose.Read(reader);
                    break;
                case SeaLifeAction.Despawn:
                    DespawnId = reader.GetUInt();
                    break;
                default:
                    throw new InvalidDataException("Unknown Sea Life action " + Action);
            }
        }
    }
}
