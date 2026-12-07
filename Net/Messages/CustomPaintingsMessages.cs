using System;
using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    public enum PaintingImageFormat : byte
    {
        Jpg = 0,
        Png = 1,
    }

    public sealed class PaintingStateMsg : INetMessage
    {
        public const int HashBytes = 32;
        public const int MaxBackgroundChars = 16;

        public int InstanceId;
        public int PrefabIndex;
        public bool HasPicture;
        public byte[] ImageHash = Array.Empty<byte>();
        public PaintingImageFormat Format;
        public byte FitMode;
        public string Background = "#000000";
        public short Rotation;
        public byte Filter;

        public MsgType Type => MsgType.PaintingState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(InstanceId);
            w.Put(PrefabIndex);
            w.Put(HasPicture);
            if (!HasPicture) return;
            if (ImageHash == null || ImageHash.Length != HashBytes)
                throw new InvalidDataException("Painting image hash must be " + HashBytes + " bytes");
            if ((byte)Format > (byte)PaintingImageFormat.Png || FitMode > 2 || !ValidRotation(Rotation) || Filter > 2)
                throw new InvalidDataException("Invalid painting display setting");
            string bg = Background ?? "#000000";
            if (bg.Length > MaxBackgroundChars) bg = bg.Substring(0, MaxBackgroundChars);
            w.Put(ImageHash, 0, HashBytes);
            w.Put((byte)Format);
            w.Put(FitMode);
            w.Put(bg);
            w.Put(Rotation);
            w.Put(Filter);
        }

        public void Deserialize(NetDataReader r)
        {
            InstanceId = r.GetInt();
            PrefabIndex = r.GetInt();
            HasPicture = r.GetBool();
            if (!HasPicture)
            {
                ImageHash = Array.Empty<byte>();
                Format = PaintingImageFormat.Jpg;
                FitMode = 0;
                Background = "#000000";
                Rotation = 0;
                Filter = 0;
                return;
            }
            if (r.AvailableBytes < HashBytes + 5)
                throw new InvalidDataException("Truncated painting state");
            ImageHash = new byte[HashBytes];
            r.GetBytes(ImageHash, HashBytes);
            Format = (PaintingImageFormat)r.GetByte();
            FitMode = r.GetByte();
            Background = RadioStateMsg.ReadStringBounded(r, MaxBackgroundChars);
            Rotation = r.GetShort();
            Filter = r.GetByte();
            if ((byte)Format > (byte)PaintingImageFormat.Png || FitMode > 2 || !ValidRotation(Rotation) || Filter > 2)
                throw new InvalidDataException("Invalid painting display setting");
        }

        private static bool ValidRotation(short deg)
            => deg == 0 || deg == 90 || deg == 180 || deg == 270;
    }

    public sealed class PaintingImageRequestMsg : INetMessage
    {
        public byte[] ImageHash = new byte[PaintingStateMsg.HashBytes];

        public MsgType Type => MsgType.PaintingImageRequest;

        public void Serialize(NetDataWriter w)
        {
            if (ImageHash == null || ImageHash.Length != PaintingStateMsg.HashBytes)
                throw new InvalidDataException("Painting image hash must be " + PaintingStateMsg.HashBytes + " bytes");
            w.Put(ImageHash, 0, PaintingStateMsg.HashBytes);
        }

        public void Deserialize(NetDataReader r)
        {
            if (r.AvailableBytes < PaintingStateMsg.HashBytes)
                throw new InvalidDataException("Truncated painting image request");
            ImageHash = new byte[PaintingStateMsg.HashBytes];
            r.GetBytes(ImageHash, PaintingStateMsg.HashBytes);
        }
    }

    public sealed class PaintingImageChunkMsg : INetMessage
    {
        public const int HashBytes = PaintingStateMsg.HashBytes;
        public const int ChunkSize = 8192;
        public const int MaxImageBytes = 512 * 1024;
        public const int MaxChunks = (MaxImageBytes + ChunkSize - 1) / ChunkSize;

        public byte[] ImageHash = new byte[HashBytes];
        public PaintingImageFormat Format;
        public int TotalBytes = 1;
        public ushort ChunkIndex;
        public ushort ChunkCount = 1;
        public byte[] Data = new byte[1];

        public MsgType Type => MsgType.PaintingImageChunk;

        public void Serialize(NetDataWriter w)
        {
            if (ImageHash == null || ImageHash.Length != HashBytes)
                throw new InvalidDataException("Painting image hash must be " + HashBytes + " bytes");
            if ((byte)Format > (byte)PaintingImageFormat.Png ||
                TotalBytes < 1 || TotalBytes > MaxImageBytes ||
                ChunkCount < 1 || ChunkCount > MaxChunks ||
                ChunkIndex >= ChunkCount ||
                Data == null || Data.Length < 1 || Data.Length > ChunkSize)
                throw new InvalidDataException("Invalid painting image chunk");
            w.Put(ImageHash, 0, HashBytes);
            w.Put((byte)Format);
            w.Put(TotalBytes);
            w.Put(ChunkIndex);
            w.Put(ChunkCount);
            w.Put((ushort)Data.Length);
            w.Put(Data, 0, Data.Length);
        }

        public void Deserialize(NetDataReader r)
        {
            if (r.AvailableBytes < HashBytes + 11)
                throw new InvalidDataException("Truncated painting image chunk header");
            ImageHash = new byte[HashBytes];
            r.GetBytes(ImageHash, HashBytes);
            Format = (PaintingImageFormat)r.GetByte();
            TotalBytes = r.GetInt();
            ChunkIndex = r.GetUShort();
            ChunkCount = r.GetUShort();
            int len = r.GetUShort();
            if ((byte)Format > (byte)PaintingImageFormat.Png ||
                TotalBytes < 1 || TotalBytes > MaxImageBytes ||
                ChunkCount < 1 || ChunkCount > MaxChunks ||
                ChunkIndex >= ChunkCount ||
                len < 1 || len > ChunkSize || len > r.AvailableBytes)
                throw new InvalidDataException("Invalid painting image chunk");
            Data = new byte[len];
            r.GetBytes(Data, len);
        }
    }
}
