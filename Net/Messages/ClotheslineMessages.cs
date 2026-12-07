using System;
using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    internal enum ClotheslineAction : byte { Tie = 1, Untie = 2, Hang = 3, Unhang = 4, Spread = 6 }

    internal sealed class ClotheslineRequestMsg : INetMessage
    {
        internal ClotheslineAction Action = ClotheslineAction.Tie;
        internal int HookA, HookB, Item;
        internal float Along;
        internal int Side;
        public MsgType Type => MsgType.ClotheslineRequest;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put((byte)Action);
            writer.Put(HookA); writer.Put(HookB); writer.Put(Item);
            writer.Put(Along); writer.Put((sbyte)Side);
        }

        public void Deserialize(NetDataReader reader)
        {
            Action = (ClotheslineAction)reader.GetByte();
            if (Action != ClotheslineAction.Tie && Action != ClotheslineAction.Untie &&
                Action != ClotheslineAction.Hang && Action != ClotheslineAction.Unhang &&
                Action != ClotheslineAction.Spread) throw new InvalidDataException("Unknown clothesline action.");
            HookA = reader.GetInt(); HookB = reader.GetInt(); Item = reader.GetInt();
            Along = reader.GetFloat(); Side = reader.GetSByte();
            if (float.IsNaN(Along) || float.IsInfinity(Along)) throw new InvalidDataException("Invalid clothesline position.");
        }
    }

    internal sealed class ClotheslineStateMsg : INetMessage
    {
        private const int MaxLines = 2048;
        private const int MaxItems = 4096;
        internal Line[] Lines = Array.Empty<Line>();
        internal sealed class Line
        {
            internal int HookA, HookB;
            internal Hung[] Items;
        }
        internal struct Hung
        {
            internal int Item, Side;
            internal float Along;
        }

        public MsgType Type => MsgType.ClotheslineState;

        public void Serialize(NetDataWriter writer)
        {
            if (Lines.Length > MaxLines) throw new InvalidDataException("Too many clotheslines.");
            writer.Put((ushort)Lines.Length);
            int items = 0;
            foreach (var line in Lines)
            {
                items += line.Items.Length;
                if (items > MaxItems) throw new InvalidDataException("Too many clothesline items.");
                writer.Put(line.HookA); writer.Put(line.HookB);
                writer.Put((ushort)line.Items.Length);
                foreach (var item in line.Items)
                {
                    writer.Put(item.Item); writer.Put(item.Along); writer.Put((sbyte)item.Side);
                }
            }
        }

        public void Deserialize(NetDataReader reader)
        {
            int length = reader.GetUShort();
            if (length > MaxLines || length * 10 > reader.AvailableBytes)
                throw new InvalidDataException("Invalid clothesline count.");
            Lines = new Line[length];
            int items = 0;
            for (int i = 0; i < length; i++)
            {
                var line = new Line { HookA = reader.GetInt(), HookB = reader.GetInt() };
                int hung = reader.GetUShort();
                items += hung;
                if (items > MaxItems || hung * 9 > reader.AvailableBytes)
                    throw new InvalidDataException("Invalid clothesline item count.");
                line.Items = new Hung[hung];
                for (int j = 0; j < hung; j++)
                {
                    var item = new Hung { Item = reader.GetInt(), Along = reader.GetFloat(), Side = reader.GetSByte() };
                    if (float.IsNaN(item.Along) || float.IsInfinity(item.Along))
                        throw new InvalidDataException("Invalid clothesline item position.");
                    line.Items[j] = item;
                }
                Lines[i] = line;
            }
        }
    }
}
