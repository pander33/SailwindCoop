using System;
using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    public sealed class ChartMark
    {
        public ulong Id;
        public uint Order;
        public bool Point;
        public float X, Y, EndX, EndY;
        public int Color;
        public void Serialize(NetDataWriter w) { w.Put(Id); w.Put(Order); w.Put(Point); w.Put(X); w.Put(Y); w.Put(EndX); w.Put(EndY); w.Put(Color); }
        public void Deserialize(NetDataReader r) { Id = r.GetULong(); Order = r.GetUInt(); Point = r.GetBool(); X = r.GetFloat(); Y = r.GetFloat(); EndX = r.GetFloat(); EndY = r.GetFloat(); Color = r.GetInt(); }
    }
    public enum ChartAction : byte { Baseline, Upsert, Remove }
    public sealed class ChartRequestMsg : INetMessage
    {
        public int InstanceId, PrefabIndex;
        public uint RequestId;
        public ChartAction Action;
        public ChartMark Mark = new ChartMark();
        public MsgType Type => MsgType.ChartRequest;
        public void Serialize(NetDataWriter w) { w.Put(InstanceId); w.Put(PrefabIndex); w.Put(RequestId); w.Put((byte)Action); Mark.Serialize(w); }
        public void Deserialize(NetDataReader r) { InstanceId = r.GetInt(); PrefabIndex = r.GetInt(); RequestId = r.GetUInt(); Action = (ChartAction)r.GetByte(); Mark.Deserialize(r); }
    }
    /// <summary>Only a complete revision replaces committed marks; local preview is separate.</summary>
    public sealed class ChartStateMsg : INetMessage
    {
        public const int MaxChunks = 512;
        public int InstanceId, PrefabIndex;
        public uint Revision, Requester, RequestId;
        public ushort Chunk, Chunks = 1;
        public bool Missing;
        public ChartMark[] Marks = Array.Empty<ChartMark>();
        public MsgType Type => MsgType.ChartState;
        public void Serialize(NetDataWriter w)
        {
            w.Put(InstanceId); w.Put(PrefabIndex); w.Put(Revision); w.Put(Requester); w.Put(RequestId); w.Put(Chunk); w.Put(Chunks); w.Put(Missing);
            if (Marks.Length > ushort.MaxValue) throw new InvalidDataException("chart chunk too large");
            w.Put((ushort)Marks.Length); foreach (var mark in Marks) mark.Serialize(w);
        }
        public void Deserialize(NetDataReader r)
        {
            InstanceId = r.GetInt(); PrefabIndex = r.GetInt(); Revision = r.GetUInt(); Requester = r.GetUInt(); RequestId = r.GetUInt();
            Chunk = r.GetUShort(); Chunks = r.GetUShort(); Missing = r.GetBool();
            if (Chunks == 0 || Chunks > MaxChunks || Chunk >= Chunks) throw new InvalidDataException("invalid chart chunk header");
            int count = r.GetUShort(); if (count > r.AvailableBytes / 33) throw new InvalidDataException("truncated chart marks");
            Marks = new ChartMark[count]; for (int i = 0; i < count; i++) { Marks[i] = new ChartMark(); Marks[i].Deserialize(r); }
        }
    }

    /// <summary>Live navigator pointer while inspecting a shared <c>MapChart</c> in <c>MapTableCamera</c>.</summary>
    public sealed class ChartCursorMsg : INetMessage
    {
        public const byte Active = 1;
        public const byte OnPaper = 2;
        public const byte DrawingPreview = 4;
        public const byte ToolQuill = 8;
        public const byte ToolProtractor = 16;

        internal DeckChartWire.Frame DeckScope;
        public uint ActorNetId;
        public int InstanceId;
        public int PrefabIndex;
        public byte Flags;
        public float X;
        public float Y;
        public float StartX;
        public float StartY;

        public MsgType Type => MsgType.ChartCursor;

        public void Serialize(NetDataWriter w)
        {
            w.Put(ActorNetId);
            w.Put(InstanceId);
            w.Put(PrefabIndex);
            w.Put(Flags);
            if ((Flags & OnPaper) != 0)
            {
                w.Put(X);
                w.Put(Y);
            }
            if ((Flags & DrawingPreview) != 0)
            {
                w.Put(StartX);
                w.Put(StartY);
            }
            if(DeckScope!=null) { w.Put(0x31434344u); w.Put(DeckScope.World); w.Put(DeckScope.Bubble); w.Put(DeckScope.Epoch); w.Put(DeckScope.Leader); BubbleWire.PutGuid(w,DeckScope.Vessel); w.Put(DeckScope.Generation); w.Put(DeckScope.Life); }
        }

        public void Deserialize(NetDataReader r)
        {
            ActorNetId = r.GetUInt();
            InstanceId = r.GetInt();
            PrefabIndex = r.GetInt();
            Flags = r.GetByte();
            if ((Flags & OnPaper) != 0)
            {
                X = ReadFinite(r);
                Y = ReadFinite(r);
            }
            else
            {
                X = 0f;
                Y = 0f;
            }
            if ((Flags & DrawingPreview) != 0)
            {
                StartX = ReadFinite(r);
                StartY = ReadFinite(r);
            }
            else
            {
                StartX = 0f;
                StartY = 0f;
            }
            DeckScope=null;
            if(r.AvailableBytes!=0) {
                if(r.AvailableBytes!=48 || r.GetUInt()!=0x31434344u || !DeckChartWire.Native(PrefabIndex)) throw new InvalidDataException("Invalid deck cursor scope.");
                DeckScope=new DeckChartWire.Frame {Item=(uint)InstanceId,Prefab=PrefabIndex,World=r.GetULong(),Bubble=r.GetUInt(),Epoch=r.GetUInt(),Leader=r.GetUInt(),Vessel=BubbleWire.ReadGuid(r),Generation=r.GetUInt(),Life=r.GetUInt()};
            }
        }

        private static float ReadFinite(NetDataReader r)
        {
            float v = r.GetFloat();
            if (float.IsNaN(v) || float.IsInfinity(v))
                throw new InvalidDataException("invalid chart cursor coordinate");
            return v;
        }
    }
}
