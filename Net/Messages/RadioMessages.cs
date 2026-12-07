using System;
using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    [Flags]
    public enum RadioDeviceFlags : byte
    {
        None = 0,
        Powered = 1 << 0,
        Paused = 1 << 1,
        SpeakerEnabled = 1 << 2,
        Shuffle = 1 << 3,
    }

    public struct RadioDeviceEntry
    {
        public int InstanceId;
        public RadioDeviceFlags Flags;
        public float Volume;
        public float LocalVolume;
        public float Bass;
        public byte[] StackedKinds;
    }

    public sealed class RadioStateMsg : INetMessage
    {
        public const int MaxDevices = 128;
        public const int MaxStackDepth = 8;
        public const int MaxTextChars = 256;

        public int ActiveRadioId;
        public string Title = "";
        public string Artist = "";
        public string Album = "";
        public RadioDeviceEntry[] Devices = Array.Empty<RadioDeviceEntry>();

        public MsgType Type => MsgType.RadioState;

        public void Serialize(NetDataWriter w)
        {
            if (Devices != null && Devices.Length > MaxDevices)
                throw new InvalidDataException("Too many radio devices");
            w.Put(ActiveRadioId);
            w.Put(Clip(Title, MaxTextChars));
            w.Put(Clip(Artist, MaxTextChars));
            w.Put(Clip(Album, MaxTextChars));
            int count = Devices != null ? Devices.Length : 0;
            w.Put((ushort)count);
            for (int i = 0; i < count; i++)
            {
                var d = Devices[i];
                w.Put(d.InstanceId);
                w.Put((byte)d.Flags);
                w.Put(ClampUnit(d.Volume));
                w.Put(ClampUnit(d.LocalVolume));
                w.Put(ClampUnit(d.Bass));
                byte[] stacked = d.StackedKinds ?? Array.Empty<byte>();
                if (stacked.Length > MaxStackDepth)
                    throw new InvalidDataException("Too many stacked radio devices");
                w.Put((byte)stacked.Length);
                if (stacked.Length > 0) w.Put(stacked, 0, stacked.Length);
            }
        }

        public void Deserialize(NetDataReader r)
        {
            ActiveRadioId = r.GetInt();
            Title = ReadStringBounded(r, MaxTextChars);
            Artist = ReadStringBounded(r, MaxTextChars);
            Album = ReadStringBounded(r, MaxTextChars);
            int count = r.GetUShort();
            if (count > MaxDevices || count * 18 > r.AvailableBytes)
                throw new InvalidDataException("Invalid radio device count");
            Devices = count == 0 ? Array.Empty<RadioDeviceEntry>() : new RadioDeviceEntry[count];
            for (int i = 0; i < count; i++)
            {
                int id = r.GetInt();
                var flags = (RadioDeviceFlags)r.GetByte();
                float volume = r.GetFloat();
                float localVolume = r.GetFloat();
                float bass = r.GetFloat();
                if (!IsUnitFinite(volume) || !IsUnitFinite(localVolume) || !IsUnitFinite(bass))
                    throw new InvalidDataException("Invalid radio device level");
                int stackCount = r.GetByte();
                if (stackCount > MaxStackDepth || stackCount > r.AvailableBytes)
                    throw new InvalidDataException("Invalid radio stack depth");
                byte[] stacked = stackCount == 0 ? Array.Empty<byte>() : new byte[stackCount];
                if (stackCount > 0) r.GetBytes(stacked, stackCount);
                Devices[i] = new RadioDeviceEntry
                {
                    InstanceId = id,
                    Flags = flags,
                    Volume = volume,
                    LocalVolume = localVolume,
                    Bass = bass,
                    StackedKinds = stacked,
                };
            }
        }

        private static string Clip(string value, int maxChars)
        {
            if (string.IsNullOrEmpty(value)) return "";
            return value.Length <= maxChars ? value : value.Substring(0, maxChars);
        }

        private static float ClampUnit(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) return 0f;
            if (value < 0f) return 0f;
            if (value > 1f) return 1f;
            return value;
        }

        private static bool IsUnitFinite(float value)
            => !float.IsNaN(value) && !float.IsInfinity(value) && value >= 0f && value <= 1f;

        internal static string ReadStringBounded(NetDataReader r, int maxChars)
        {
            if (r.AvailableBytes < sizeof(ushort))
                throw new InvalidDataException("Truncated string length");
            int encoded = r.PeekUShort();
            if (encoded > 0)
            {
                int byteCount = encoded - 1;
                if (byteCount > r.AvailableBytes - sizeof(ushort) || byteCount > maxChars * 4)
                    throw new InvalidDataException("String exceeds packet or character limit");
            }
            string value = r.GetString();
            if (value.Length > maxChars)
                throw new InvalidDataException("String exceeds character limit");
            return value;
        }
    }

    public enum RadioRequestKind : byte
    {
        Action = 0,
        Knob = 1,
        Stack = 2,
        Unstack = 3,
    }

    public sealed class RadioRequestMsg : INetMessage
    {
        public RadioRequestKind Kind;
        public int DeviceId;
        public int OtherDeviceId;
        public byte Code;
        public float Level;

        public MsgType Type => MsgType.RadioRequest;

        public void Serialize(NetDataWriter w)
        {
            if (Kind > RadioRequestKind.Unstack)
                throw new InvalidDataException("Unknown radio request kind");
            w.Put((byte)Kind);
            w.Put(DeviceId);
            switch (Kind)
            {
                case RadioRequestKind.Action:
                    if (Code > 4) throw new InvalidDataException("Unknown radio action code");
                    w.Put(Code);
                    break;
                case RadioRequestKind.Knob:
                    if (Code > 3) throw new InvalidDataException("Unknown radio knob code");
                    w.Put(Code);
                    w.Put(Level);
                    break;
                case RadioRequestKind.Stack:
                    w.Put(OtherDeviceId);
                    break;
            }
        }

        public void Deserialize(NetDataReader r)
        {
            Kind = (RadioRequestKind)r.GetByte();
            if (Kind > RadioRequestKind.Unstack)
                throw new InvalidDataException("Unknown radio request kind");
            DeviceId = r.GetInt();
            OtherDeviceId = 0;
            Code = 0;
            Level = 0f;
            switch (Kind)
            {
                case RadioRequestKind.Action:
                    Code = r.GetByte();
                    if (Code > 4) throw new InvalidDataException("Unknown radio action code");
                    break;
                case RadioRequestKind.Knob:
                    Code = r.GetByte();
                    if (Code > 3) throw new InvalidDataException("Unknown radio knob code");
                    Level = r.GetFloat();
                    if (float.IsNaN(Level) || float.IsInfinity(Level) || Level < 0f || Level > 1f)
                        throw new InvalidDataException("Invalid radio knob level");
                    break;
                case RadioRequestKind.Stack:
                    OtherDeviceId = r.GetInt();
                    break;
            }
        }
    }

    /// <summary>
    /// 48 kHz stereo Opus radio audio frame (always sent Unreliable on InteractiveChannel, never upgraded).
    /// </summary>
    public sealed class RadioAudioMsg : INetMessage
    {
        public const int MaxPayloadBytes = 400;

        public int RadioId;
        public ushort Sequence;
        public RadioAudioFlags Flags;
        public ushort Length;
        public byte[] Buffer = Array.Empty<byte>();

        public MsgType Type => MsgType.RadioAudio;

        public void Serialize(NetDataWriter w)
        {
            if (Length > MaxPayloadBytes || (Length > 0 && (Buffer == null || Buffer.Length < Length)))
                throw new InvalidDataException("Invalid radio audio payload length");
            w.Put(RadioId);
            w.Put(Sequence);
            w.Put((byte)Flags);
            w.Put(Length);
            if (Length > 0) w.Put(Buffer, 0, Length);
        }

        public void Deserialize(NetDataReader r)
        {
            ReadHeader(r, out int len);
            Buffer = len == 0 ? Array.Empty<byte>() : new byte[len];
            if (len > 0) r.GetBytes(Buffer, len);
            Length = (ushort)len;
        }

        internal void DeserializeInto(NetDataReader r)
        {
            ReadHeader(r, out int len);
            if (len > 0 && (Buffer == null || Buffer.Length < MaxPayloadBytes))
                Buffer = new byte[MaxPayloadBytes];
            if (len > 0) r.GetBytes(Buffer, len);
            Length = (ushort)len;
        }

        private void ReadHeader(NetDataReader r, out int len)
        {
            RadioId = r.GetInt();
            Sequence = r.GetUShort();
            Flags = (RadioAudioFlags)r.GetByte();
            len = r.GetUShort();
            if (len > MaxPayloadBytes || len > r.AvailableBytes)
                throw new InvalidDataException("radio audio payload length " + len);
        }
    }
}
