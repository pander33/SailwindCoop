using System;
using System.IO;
using System.Text;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    public sealed class ChatSendMsg : INetMessage
    {
        public byte Channel;
        public byte MediumKind;
        public uint ClientNonce;
        public string Text = "";

        public MsgType Type => MsgType.ChatSend;

        public void Serialize(NetDataWriter w)
        {
            string text = Text ?? "";
            if (Encoding.UTF8.GetByteCount(text) > ChatEntryDto.MaxTextUtf8Bytes)
                throw new InvalidDataException("ChatSend text exceeds UTF-8 byte limit.");
            w.Put(Channel);
            w.Put(MediumKind);
            w.Put(ClientNonce);
            ChatEntryDto.PutBoundedString(w, text, ChatEntryDto.MaxTextChars);
        }

        public void Deserialize(NetDataReader r)
        {
            if (r.AvailableBytes < 8)
                throw new InvalidDataException("Truncated ChatSendMsg.");
            Channel = r.GetByte();
            MediumKind = r.GetByte();
            ClientNonce = r.GetUInt();
            Text = ChatEntryDto.ReadBoundedString(r, ChatEntryDto.MaxTextChars);
            if (!ChatEntryDto.IsValidChannel(Channel) || !ChatEntryDto.IsValidMediumKind(MediumKind))
                throw new InvalidDataException("Invalid ChatSend channel or medium.");
            if (Encoding.UTF8.GetByteCount(Text) > ChatEntryDto.MaxTextUtf8Bytes)
                throw new InvalidDataException("ChatSend text exceeds UTF-8 byte limit.");
        }
    }

    public sealed class ChatDeliverMsg : INetMessage
    {
        public bool IsNotice;
        public ChatEntryDto Entry;

        public MsgType Type => MsgType.ChatDeliver;

        public void Serialize(NetDataWriter w)
        {
            w.Put(IsNotice);
            Entry.Serialize(w);
        }

        public void Deserialize(NetDataReader r)
        {
            if (r.AvailableBytes < 1 + ChatEntryDto.MinSerializedBytes)
                throw new InvalidDataException("Truncated ChatDeliverMsg.");
            IsNotice = r.GetBool();
            Entry = ChatEntryDto.Read(r);
        }
    }

    public sealed class ChatHistoryMsg : INetMessage
    {
        public const int MaxEntries = 64;

        public bool ChatEnabled;
        public byte PolicyFlags;
        public ulong LatestMessageId;
        public ushort MaxMessageChars = ChatEntryDto.DefaultMaxTextChars;
        public ChatEntryDto[] Entries = Array.Empty<ChatEntryDto>();

        public MsgType Type => MsgType.ChatHistory;

        public void Serialize(NetDataWriter w)
        {
            ChatEntryDto[] list = Entries ?? Array.Empty<ChatEntryDto>();
            if (list.Length > MaxEntries)
                throw new InvalidDataException("ChatHistory entry count exceeds limit.");
            w.Put(ChatEnabled);
            w.Put(PolicyFlags);
            w.Put(LatestMessageId);
            w.Put(MaxMessageChars);
            w.Put((ushort)list.Length);
            for (int i = 0; i < list.Length; i++)
                list[i].Serialize(w);
        }

        public void Deserialize(NetDataReader r)
        {
            if (r.AvailableBytes < 14)
                throw new InvalidDataException("Truncated ChatHistoryMsg.");
            ChatEnabled = r.GetBool();
            PolicyFlags = r.GetByte();
            LatestMessageId = r.GetULong();
            MaxMessageChars = r.GetUShort();
            if (MaxMessageChars > ChatEntryDto.MaxTextChars)
                throw new InvalidDataException("ChatHistory MaxMessageChars exceeds limit.");
            int count = ChatEntryDto.ReadCheckedCount(r, MaxEntries, ChatEntryDto.MinSerializedBytes);
            var entries = count == 0 ? Array.Empty<ChatEntryDto>() : new ChatEntryDto[count];
            for (int i = 0; i < count; i++)
                entries[i] = ChatEntryDto.Read(r);
            Entries = entries;
        }
    }
}
