using System;
using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    public sealed class NetSailConfiguration
    {
        public int Prefab, Mast, Color;
        public float Height, MinAngle, MaxAngle, Health, ScaleY, ScaleZ;
        internal void Write(NetDataWriter w)
        { w.Put(Prefab); w.Put(Mast); w.Put(Color); w.Put(Height); w.Put(MinAngle); w.Put(MaxAngle); w.Put(Health); w.Put(ScaleY); w.Put(ScaleZ); }
        internal void Read(NetDataReader r)
        { Prefab = r.GetInt(); Mast = r.GetInt(); Color = r.GetInt(); Height = r.GetFloat(); MinAngle = r.GetFloat(); MaxAngle = r.GetFloat(); Health = r.GetFloat(); ScaleY = r.GetFloat(); ScaleZ = r.GetFloat(); }
    }
    public enum RefitOutcome : byte { Applied, MissingObject, PartialFault }
    public abstract class RefitBody : INetMessage
    {
        public ushort BoatIndex = ushort.MaxValue;
        public uint Generation, Requester, RequestId;
        public bool Baseline, Repair, Clean;
        public RefitOutcome Outcome;
        public float HullDamage, WaterLevel;
        public int[] Parts = Array.Empty<int>();
        public const int HullColorSlots = 5;
        /// <summary>Most colors a hull can carry: the game's five, then the ones Shipyard Expansion adds.</summary>
        public const int MaxHullColors = VesselManifestDto.MaxColors;
        private static bool ColorCount(int count) => count == 0 || count >= HullColorSlots && count <= MaxHullColors;
        public int[] CustomColors = Array.Empty<int>();
        public NetSailConfiguration[] Sails = Array.Empty<NetSailConfiguration>();
        // The surfaces reached by the paid cleaning operation. -1 denotes the primary surface.
        public int[] CleanedSurfaces = Array.Empty<int>();
        /// <summary>Shipyard Expansion's per-sail entry for the hull (angle, jib flip, texture), empty
        /// without that mod (protocol 101). See <c>Sync/ShipyardExpansionRig.cs</c>.</summary>
        public string ModRig = "";
        public const int MaxModRigChars = 16 * 1024;
        public abstract MsgType Type { get; }
        public void Serialize(NetDataWriter w)
        {
            w.Put(BoatIndex); w.Put(Generation); w.Put(Requester); w.Put(RequestId);
            w.Put(Baseline); w.Put(Repair); w.Put(Clean); w.Put((byte)Outcome); w.Put(HullDamage); w.Put(WaterLevel);
            if (Parts.Length > ushort.MaxValue || Sails.Length > ushort.MaxValue) throw new InvalidDataException("refit array exceeds wire count");
            w.Put((ushort)Parts.Length); foreach (int part in Parts) w.Put(part);
            if (!ColorCount(CustomColors.Length))
                throw new InvalidDataException("invalid refit color count");
            w.Put((byte)CustomColors.Length); foreach (int color in CustomColors) w.Put(color);
            w.Put((ushort)Sails.Length); foreach (var sail in Sails) sail.Write(w);
            if (CleanedSurfaces.Length > ushort.MaxValue) throw new InvalidDataException("refit dirt exceeds wire count");
            w.Put((ushort)CleanedSurfaces.Length);
            foreach (int surface in CleanedSurfaces) w.Put(surface);
            string rig = ModRig ?? "";
            if (rig.Length > MaxModRigChars) rig = ""; // never send a cut entry: the receiver would parse it
            w.Put(rig, MaxModRigChars);
        }
        public void Deserialize(NetDataReader r)
        {
            BoatIndex = r.GetUShort(); Generation = r.GetUInt(); Requester = r.GetUInt(); RequestId = r.GetUInt();
            Baseline = r.GetBool(); Repair = r.GetBool(); Clean = r.GetBool(); Outcome = (RefitOutcome)r.GetByte(); HullDamage = r.GetFloat(); WaterLevel = r.GetFloat();
            int count = r.GetUShort(); if (count > r.AvailableBytes / 4) throw new InvalidDataException("truncated refit parts");
            Parts = new int[count]; for (int i = 0; i < count; i++) Parts[i] = r.GetInt();
            count = r.GetByte();
            if (!ColorCount(count) || count > r.AvailableBytes / 4)
                throw new InvalidDataException("invalid refit colors");
            CustomColors = new int[count]; for (int i = 0; i < count; i++) CustomColors[i] = r.GetInt();
            count = r.GetUShort(); if (count > r.AvailableBytes / 36) throw new InvalidDataException("truncated refit sails");
            Sails = new NetSailConfiguration[count]; for (int i = 0; i < count; i++) { Sails[i] = new NetSailConfiguration(); Sails[i].Read(r); }
            count = r.GetUShort(); if (count > r.AvailableBytes / 4) throw new InvalidDataException("truncated refit dirt surfaces");
            CleanedSurfaces = new int[count];
            for (int i = 0; i < count; i++) CleanedSurfaces[i] = r.GetInt();
            ModRig = r.GetString(MaxModRigChars);
        }
    }
    public sealed class RefitRequestMsg : RefitBody { public override MsgType Type => MsgType.RefitRequest; }
    public sealed class RefitStateMsg : RefitBody { public override MsgType Type => MsgType.RefitState; }
}
