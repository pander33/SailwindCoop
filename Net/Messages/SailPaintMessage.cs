using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    public sealed class SailPaintMsg : INetMessage
    {
        internal const int MaxKeyLength = 512;
        internal const int MaxPaintLength = 2048;
        public bool BaselineEnd;
        public string Key = "";
        public string Paint = "";
        public MsgType Type => MsgType.SailPaint;

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(BaselineEnd);
            if (BaselineEnd) return;
            if (Key.Length > MaxKeyLength || Paint.Length > MaxPaintLength)
                throw new InvalidDataException("Sail paint exceeds the size limit.");
            writer.Put(Key);
            writer.Put(Paint);
        }

        public void Deserialize(NetDataReader reader)
        {
            BaselineEnd = reader.GetBool();
            if (BaselineEnd) return;
            Key = ReadBoundedString(reader, MaxKeyLength);
            Paint = ReadBoundedString(reader, MaxPaintLength);
        }

        private static string ReadBoundedString(NetDataReader reader, int maxChars)
        {
            if (reader.AvailableBytes < sizeof(ushort))
                throw new InvalidDataException("Truncated sail paint string length.");
            int encoded = reader.PeekUShort();
            if (encoded > 0)
            {
                int byteCount = encoded - 1;
                if (byteCount > reader.AvailableBytes - sizeof(ushort) || byteCount > maxChars * 4)
                    throw new InvalidDataException("Sail paint exceeds the packet or size limit.");
            }
            string value = reader.GetString();
            if (value.Length > maxChars)
                throw new InvalidDataException("Sail paint exceeds the size limit.");
            return value;
        }
    }
}
