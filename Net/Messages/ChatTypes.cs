using System;
using System.IO;
using System.Text;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    public enum ChatChannel : byte
    {
        Global = 0,
        Region = 1,
        Crew = 2,
        System = 3,
    }

    public enum ChatMediumKind : byte
    {
        Scroll = 0,
        ScrollWithInk = 1,
        ScrollWithTotem = 2,
        ServerConsole = 3,
        ScrollWithInkAndTotem = 4,
    }

    public enum ChatRegionKind : byte
    {
        OpenSea = 0,
        AlAnkh = 1,
        Emerald = 2,
        Aestrin = 3,
        Unknown = 255,
    }

    [Flags]
    public enum ChatPolicyFlags : byte
    {
        None = 0,
        RequireInkSet = 1 << 0,
        RegionRangeWithoutTotem = 1 << 1,
        ShowSenderRegion = 1 << 2,
        AllowCrewChannel = 1 << 3,
    }

    public struct ChatEntryDto
    {
        public const int MaxSenderNameChars = 64;
        public const int DefaultMaxTextChars = 240;
        public const int MaxTextChars = 400;
        public const int MaxTextUtf8Bytes = 1600;
        public const int MinSerializedBytes = 35;

        public ulong MessageId;
        public long ServerUtcMs;
        public int GameDay;
        public float GameTimeOfDay;
        public uint SenderNetId;
        public string SenderName;
        public byte SenderRegion;
        public byte Channel;
        public byte MediumKind;
        public string Text;

        public void Serialize(NetDataWriter w)
        {
            string sender = SenderName ?? "";
            string text = Text ?? "";
            if (Encoding.UTF8.GetByteCount(text) > MaxTextUtf8Bytes)
                throw new InvalidDataException("Chat text exceeds UTF-8 byte limit.");
            w.Put(MessageId);
            w.Put(ServerUtcMs);
            w.Put(GameDay);
            w.Put(GameTimeOfDay);
            w.Put(SenderNetId);
            PutBoundedString(w, sender, MaxSenderNameChars);
            w.Put(SenderRegion);
            w.Put(Channel);
            w.Put(MediumKind);
            PutBoundedString(w, text, MaxTextChars);
        }

        internal static void PutBoundedString(NetDataWriter w, string value, int maxChars)
        {
            string s = value ?? "";
            if (s.Length > maxChars)
                throw new InvalidDataException("String exceeds limit " + maxChars);
            w.Put(s);
        }

        internal static string ReadBoundedString(NetDataReader r, int maxChars)
        {
            if (r.AvailableBytes < sizeof(ushort))
                throw new InvalidDataException("Truncated string length");
            int encoded = r.PeekUShort();
            if (encoded > 0)
            {
                int byteCount = encoded - 1;
                if (byteCount > r.AvailableBytes - sizeof(ushort) || byteCount > maxChars * 4)
                    throw new InvalidDataException("String exceeds packet or char limit");
            }
            string value = r.GetString();
            if (value.Length > maxChars)
                throw new InvalidDataException("String exceeds char limit");
            return value;
        }

        internal static int ReadCheckedCount(NetDataReader r, int maxCount, int minBytesPerEntry)
        {
            if (r.AvailableBytes < sizeof(ushort))
                throw new InvalidDataException("Truncated count");
            int count = r.GetUShort();
            if (count > maxCount || (minBytesPerEntry > 0 && count > r.AvailableBytes / minBytesPerEntry))
                throw new InvalidDataException("Count exceeds limit or remaining payload");
            return count;
        }

        public static bool IsValidChannel(byte v) => v <= (byte)ChatChannel.System;

        public static bool IsValidMediumKind(byte v) => v <= (byte)ChatMediumKind.ScrollWithInkAndTotem;

        public static bool IsValidRegionKind(byte v) => v <= (byte)ChatRegionKind.Aestrin || v == (byte)ChatRegionKind.Unknown;

        public static bool IsValidTimeOfDay(float tod) => !float.IsNaN(tod) && !float.IsInfinity(tod) && tod >= 0f && tod < 24f;

        public static ChatEntryDto Read(NetDataReader r)
        {
            if (r.AvailableBytes < MinSerializedBytes)
                throw new InvalidDataException("Truncated ChatEntryDto.");
            ulong messageId = r.GetULong();
            long serverUtcMs = r.GetLong();
            int gameDay = r.GetInt();
            float gameTimeOfDay = r.GetFloat();
            uint senderNetId = r.GetUInt();
            string senderName = ReadBoundedString(r, MaxSenderNameChars);
            if (r.AvailableBytes < 5)
                throw new InvalidDataException("Truncated ChatEntryDto flags.");
            byte senderRegion = r.GetByte();
            byte channel = r.GetByte();
            byte mediumKind = r.GetByte();
            string text = ReadBoundedString(r, MaxTextChars);
            if (gameDay < 0 || !IsValidTimeOfDay(gameTimeOfDay) ||
                !IsValidRegionKind(senderRegion) || !IsValidChannel(channel) || !IsValidMediumKind(mediumKind))
                throw new InvalidDataException("Invalid ChatEntryDto header field.");
            if (Encoding.UTF8.GetByteCount(text) > MaxTextUtf8Bytes)
                throw new InvalidDataException("Chat text exceeds UTF-8 byte limit.");

            return new ChatEntryDto
            {
                MessageId = messageId,
                ServerUtcMs = serverUtcMs,
                GameDay = gameDay,
                GameTimeOfDay = gameTimeOfDay,
                SenderNetId = senderNetId,
                SenderName = senderName,
                SenderRegion = senderRegion,
                Channel = channel,
                MediumKind = mediumKind,
                Text = text,
            };
        }
    }
}
