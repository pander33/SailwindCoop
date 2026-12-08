using System;
using System.IO;
using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    internal static class BubbleWire
    {
        public const int MaxSmallStringChars = 256;
        public const int MaxAvatarChars = 2048;
        public const int MaxHashChars = 128;
        public const int MaxErrorChars = 512;
        public const int MaxChunkBytes = 65536;
        public const int MaxEnvelopeBytes = 131072;

        public static void PutBoundedString(NetDataWriter w, string value, int maxChars)
        {
            string s = value ?? "";
            if (s.Length > maxChars)
                throw new InvalidDataException("String exceeds limit " + maxChars);
            w.Put(s);
        }

        public static string ReadBoundedString(NetDataReader r, int maxChars)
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

        public static void PutBytesInt(NetDataWriter w, byte[] bytes, int maxBytes)
        {
            byte[] data = bytes ?? Array.Empty<byte>();
            if (data.Length > maxBytes)
                throw new InvalidDataException("Byte array exceeds limit " + maxBytes);
            w.Put(data.Length);
            if (data.Length > 0) w.Put(data);
        }

        public static byte[] ReadBytesInt(NetDataReader r, int maxBytes)
        {
            if (r.AvailableBytes < sizeof(int))
                throw new InvalidDataException("Truncated byte array length");
            int len = r.GetInt();
            if (len < 0 || len > maxBytes || len > r.AvailableBytes)
                throw new InvalidDataException("Invalid byte array length");
            if (len == 0) return Array.Empty<byte>();
            byte[] buf = new byte[len];
            r.GetBytes(buf, len);
            return buf;
        }

        public static void PutGuid(NetDataWriter w, Guid guid)
        {
            w.Put(guid.ToByteArray());
        }

        public static Guid ReadGuid(NetDataReader r)
        {
            if (r.AvailableBytes < 16)
                throw new InvalidDataException("Truncated Guid");
            byte[] b = new byte[16];
            r.GetBytes(b, 16);
            return new Guid(b);
        }

        public static int ReadCheckedCount(NetDataReader r, int maxCount, int minBytesPerEntry)
        {
            if (r.AvailableBytes < sizeof(ushort))
                throw new InvalidDataException("Truncated count");
            int count = r.GetUShort();
            if (count > maxCount || (minBytesPerEntry > 0 && count > r.AvailableBytes / minBytesPerEntry))
                throw new InvalidDataException("Count exceeds limit or remaining payload");
            return count;
        }
    }

    public sealed class ModCapabilityEntry
    {
        public string Guid = "";
        public string Version = "";
        public ulong FeatureFlags;

        internal void Write(NetDataWriter w)
        {
            BubbleWire.PutBoundedString(w, Guid, BubbleWire.MaxSmallStringChars);
            BubbleWire.PutBoundedString(w, Version, 64);
            w.Put(FeatureFlags);
        }

        internal static ModCapabilityEntry Read(NetDataReader r)
        {
            return new ModCapabilityEntry
            {
                Guid = BubbleWire.ReadBoundedString(r, BubbleWire.MaxSmallStringChars),
                Version = BubbleWire.ReadBoundedString(r, 64),
                FeatureFlags = r.GetULong(),
            };
        }
    }

    [Flags]
    public enum HelloExtServerFlags : uint
    {
        None = 0,
        AllowSteamFriendJoin = 1u << 0,
        AllowSleepFastForward = 1u << 1,
        ReadOnlyAccess = 1u << 2,
    }

    public sealed class HelloExtMsg : INetMessage
    {
        public const int MaxCapabilities = 128;
        public const int MaxClientModApis = 64;

        public int ProtocolVersion;
        public byte RequestedMode;
        public string WorldId = "";
        public string PlayerName = "";
        public string Avatar = "";
        public byte[] IdentityPubKey = Array.Empty<byte>();
        public byte[] AuthSignature = Array.Empty<byte>();
        public byte[] SteamTicketOpt = Array.Empty<byte>();
        public string CachedTemplateSha256 = "";
        public ModCapabilityEntry[] Capabilities = Array.Empty<ModCapabilityEntry>();
        public string GameBuild = "";
        public ModRegistrationRecord[] ClientModApis = Array.Empty<ModRegistrationRecord>();

        public MsgType Type => MsgType.HelloExt;

        public void Serialize(NetDataWriter w)
        {
            w.Put(ProtocolVersion);
            w.Put(RequestedMode);
            BubbleWire.PutBoundedString(w, WorldId, 128);
            BubbleWire.PutBoundedString(w, PlayerName, 128);
            BubbleWire.PutBoundedString(w, Avatar, BubbleWire.MaxAvatarChars);
            BubbleWire.PutBytesInt(w, IdentityPubKey, 64);
            BubbleWire.PutBytesInt(w, AuthSignature, 128);
            BubbleWire.PutBytesInt(w, SteamTicketOpt, 2048);
            BubbleWire.PutBoundedString(w, CachedTemplateSha256, BubbleWire.MaxHashChars);
            ModCapabilityEntry[] caps = Capabilities ?? Array.Empty<ModCapabilityEntry>();
            if (caps.Length > MaxCapabilities)
                throw new InvalidDataException("Capability count exceeds limit");
            w.Put((ushort)caps.Length);
            for (int i = 0; i < caps.Length; i++)
                (caps[i] ?? new ModCapabilityEntry()).Write(w);
            BubbleWire.PutBoundedString(w, GameBuild, 64);
            ModRegistrationRecord[] modApis = ClientModApis ?? Array.Empty<ModRegistrationRecord>();
            if (modApis.Length > MaxClientModApis)
                throw new InvalidDataException("Client mod API count exceeds limit");
            w.Put((ushort)modApis.Length);
            for (int i = 0; i < modApis.Length; i++)
                (modApis[i] ?? new ModRegistrationRecord()).Write(w);
        }

        public void Deserialize(NetDataReader r)
        {
            ProtocolVersion = r.GetInt();
            RequestedMode = r.GetByte();
            WorldId = BubbleWire.ReadBoundedString(r, 128);
            PlayerName = BubbleWire.ReadBoundedString(r, 128);
            Avatar = BubbleWire.ReadBoundedString(r, BubbleWire.MaxAvatarChars);
            IdentityPubKey = BubbleWire.ReadBytesInt(r, 64);
            AuthSignature = BubbleWire.ReadBytesInt(r, 128);
            SteamTicketOpt = BubbleWire.ReadBytesInt(r, 2048);
            CachedTemplateSha256 = BubbleWire.ReadBoundedString(r, BubbleWire.MaxHashChars);
            int count = BubbleWire.ReadCheckedCount(r, MaxCapabilities, 12);
            Capabilities = count == 0 ? Array.Empty<ModCapabilityEntry>() : new ModCapabilityEntry[count];
            for (int i = 0; i < count; i++)
                Capabilities[i] = ModCapabilityEntry.Read(r);
            GameBuild = BubbleWire.ReadBoundedString(r, 64);
            int modApiCount = BubbleWire.ReadCheckedCount(r, MaxClientModApis, 25);
            ClientModApis = modApiCount == 0 ? Array.Empty<ModRegistrationRecord>() : new ModRegistrationRecord[modApiCount];
            for (int i = 0; i < modApiCount; i++)
                ClientModApis[i] = ModRegistrationRecord.Read(r);
        }
    }

    public sealed class HelloExtAckMsg : INetMessage
    {
        public byte Mode;
        public string WorldId = "";
        public ulong SessionId;
        public uint AssignedNetId;
        public Guid PlayerId;
        public long ServerTick;
        public byte[] ChallengeOrAck = Array.Empty<byte>();
        public string TemplateSha256 = "";
        public int TemplateRawBytes;
        public uint ServerFlags;
        public ulong EffectiveModFeatures;
        public string PublicEndpoint = "";
        public NegotiatedModApiEntry[] EffectiveModApis = Array.Empty<NegotiatedModApiEntry>();

        public MsgType Type => MsgType.HelloExtAck;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Mode);
            BubbleWire.PutBoundedString(w, WorldId, 128);
            w.Put(SessionId);
            w.Put(AssignedNetId);
            BubbleWire.PutGuid(w, PlayerId);
            w.Put(ServerTick);
            BubbleWire.PutBytesInt(w, ChallengeOrAck, 64);
            BubbleWire.PutBoundedString(w, TemplateSha256, BubbleWire.MaxHashChars);
            w.Put(TemplateRawBytes);
            w.Put(ServerFlags);
            w.Put(EffectiveModFeatures);
            BubbleWire.PutBoundedString(w, PublicEndpoint, 256);
            NegotiatedModApiEntry[] modApis = EffectiveModApis ?? Array.Empty<NegotiatedModApiEntry>();
            if (modApis.Length > HelloExtMsg.MaxClientModApis)
                throw new InvalidDataException("Effective mod API count exceeds limit");
            w.Put((ushort)modApis.Length);
            for (int i = 0; i < modApis.Length; i++)
                (modApis[i] ?? new NegotiatedModApiEntry()).Write(w);
        }

        public void Deserialize(NetDataReader r)
        {
            Mode = r.GetByte();
            WorldId = BubbleWire.ReadBoundedString(r, 128);
            SessionId = r.GetULong();
            AssignedNetId = r.GetUInt();
            PlayerId = BubbleWire.ReadGuid(r);
            ServerTick = r.GetLong();
            ChallengeOrAck = BubbleWire.ReadBytesInt(r, 64);
            TemplateSha256 = BubbleWire.ReadBoundedString(r, BubbleWire.MaxHashChars);
            TemplateRawBytes = r.GetInt();
            ServerFlags = r.GetUInt();
            EffectiveModFeatures = r.GetULong();
            PublicEndpoint = BubbleWire.ReadBoundedString(r, 256);
            int modApiCount = BubbleWire.ReadCheckedCount(r, HelloExtMsg.MaxClientModApis, 11);
            EffectiveModApis = modApiCount == 0 ? Array.Empty<NegotiatedModApiEntry>() : new NegotiatedModApiEntry[modApiCount];
            for (int i = 0; i < modApiCount; i++)
                EffectiveModApis[i] = NegotiatedModApiEntry.Read(r);
        }
    }

    public sealed class TemplateRequestMsg : INetMessage
    {
        public string TemplateSha256 = "";
        public int ResumeChunkIndex;

        public MsgType Type => MsgType.TemplateRequest;

        public void Serialize(NetDataWriter w)
        {
            BubbleWire.PutBoundedString(w, TemplateSha256, BubbleWire.MaxHashChars);
            w.Put(ResumeChunkIndex);
        }

        public void Deserialize(NetDataReader r)
        {
            TemplateSha256 = BubbleWire.ReadBoundedString(r, BubbleWire.MaxHashChars);
            ResumeChunkIndex = r.GetInt();
        }
    }

    public sealed class TemplateChunkMsg : INetMessage
    {
        public int ChunkIndex;
        public byte[] Data = Array.Empty<byte>();

        public MsgType Type => MsgType.TemplateChunk;

        public void Serialize(NetDataWriter w)
        {
            w.Put(ChunkIndex);
            BubbleWire.PutBytesInt(w, Data, BubbleWire.MaxChunkBytes);
        }

        public void Deserialize(NetDataReader r)
        {
            ChunkIndex = r.GetInt();
            Data = BubbleWire.ReadBytesInt(r, BubbleWire.MaxChunkBytes);
        }
    }

    public sealed class TemplateEndMsg : INetMessage
    {
        public bool Ok;
        public string TemplateSha256 = "";
        public string Error = "";

        public MsgType Type => MsgType.TemplateEnd;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Ok);
            BubbleWire.PutBoundedString(w, TemplateSha256, BubbleWire.MaxHashChars);
            BubbleWire.PutBoundedString(w, Error, BubbleWire.MaxErrorChars);
        }

        public void Deserialize(NetDataReader r)
        {
            Ok = r.GetBool();
            TemplateSha256 = BubbleWire.ReadBoundedString(r, BubbleWire.MaxHashChars);
            Error = BubbleWire.ReadBoundedString(r, BubbleWire.MaxErrorChars);
        }
    }

    public sealed class JoinBootstrapBeginMsg : INetMessage
    {
        public ulong SessionId;
        public long BaselineTick;
        public int TotalBytes;
        public int ChunkCount;
        public int RawBytes;
        public uint PayloadCrc32;

        public MsgType Type => MsgType.JoinBootstrapBegin;

        public void Serialize(NetDataWriter w)
        {
            w.Put(SessionId);
            w.Put(BaselineTick);
            w.Put(TotalBytes);
            w.Put(ChunkCount);
            w.Put(RawBytes);
            w.Put(PayloadCrc32);
        }

        public void Deserialize(NetDataReader r)
        {
            SessionId = r.GetULong();
            BaselineTick = r.GetLong();
            TotalBytes = r.GetInt();
            ChunkCount = r.GetInt();
            RawBytes = r.GetInt();
            PayloadCrc32 = r.GetUInt();
        }
    }

    public sealed class JoinBootstrapChunkMsg : INetMessage
    {
        public ulong SessionId;
        public int ChunkIndex;
        public byte[] Data = Array.Empty<byte>();

        public MsgType Type => MsgType.JoinBootstrapChunk;

        public void Serialize(NetDataWriter w)
        {
            w.Put(SessionId);
            w.Put(ChunkIndex);
            BubbleWire.PutBytesInt(w, Data, BubbleWire.MaxChunkBytes);
        }

        public void Deserialize(NetDataReader r)
        {
            SessionId = r.GetULong();
            ChunkIndex = r.GetInt();
            Data = BubbleWire.ReadBytesInt(r, BubbleWire.MaxChunkBytes);
        }
    }

    public sealed class JoinBootstrapEndMsg : INetMessage
    {
        public ulong SessionId;
        public long BaselineTick;
        public bool Ok;
        public string Error = "";

        public MsgType Type => MsgType.JoinBootstrapEnd;

        public void Serialize(NetDataWriter w)
        {
            w.Put(SessionId);
            w.Put(BaselineTick);
            w.Put(Ok);
            BubbleWire.PutBoundedString(w, Error, BubbleWire.MaxErrorChars);
        }

        public void Deserialize(NetDataReader r)
        {
            SessionId = r.GetULong();
            BaselineTick = r.GetLong();
            Ok = r.GetBool();
            Error = BubbleWire.ReadBoundedString(r, BubbleWire.MaxErrorChars);
        }
    }

    public sealed class ClientBootstrapReadyMsg : INetMessage
    {
        public ulong SessionId;
        public long AppliedBaselineTick;
        public bool SceneLoadOk;
        public string Error = "";

        public MsgType Type => MsgType.ClientBootstrapReady;

        public void Serialize(NetDataWriter w)
        {
            w.Put(SessionId);
            w.Put(AppliedBaselineTick);
            w.Put(SceneLoadOk);
            BubbleWire.PutBoundedString(w, Error, BubbleWire.MaxErrorChars);
        }

        public void Deserialize(NetDataReader r)
        {
            SessionId = r.GetULong();
            AppliedBaselineTick = r.GetLong();
            SceneLoadOk = r.GetBool();
            Error = BubbleWire.ReadBoundedString(r, BubbleWire.MaxErrorChars);
        }
    }

    public sealed class SpawnGrantMsg : INetMessage
    {
        public const int MaxBarriers = 8;

        public uint BubbleId;
        public uint BubbleEpoch;
        public uint LeaderNetId;
        public byte SupportKind;
        public Guid VesselId;
        public ushort BoatIndex;
        public uint Generation;
        public Vector3 PosePos;
        public Quaternion PoseRot = Quaternion.identity;
        public uint[] CatchUpBarrierSeq = Array.Empty<uint>();

        public MsgType Type => MsgType.SpawnGrant;

        public void Serialize(NetDataWriter w)
        {
            w.Put(BubbleId);
            w.Put(BubbleEpoch);
            w.Put(LeaderNetId);
            w.Put(SupportKind);
            BubbleWire.PutGuid(w, VesselId);
            w.Put(BoatIndex);
            w.Put(Generation);
            w.PutVector3(PosePos);
            w.PutQuaternion(PoseRot);
            uint[] seqs = CatchUpBarrierSeq ?? Array.Empty<uint>();
            if (seqs.Length > MaxBarriers)
                throw new InvalidDataException("CatchUpBarrierSeq exceeds limit");
            w.Put((ushort)seqs.Length);
            for (int i = 0; i < seqs.Length; i++) w.Put(seqs[i]);
        }

        public void Deserialize(NetDataReader r)
        {
            BubbleId = r.GetUInt();
            BubbleEpoch = r.GetUInt();
            LeaderNetId = r.GetUInt();
            SupportKind = r.GetByte();
            VesselId = BubbleWire.ReadGuid(r);
            BoatIndex = r.GetUShort();
            Generation = r.GetUInt();
            PosePos = r.GetVector3();
            PoseRot = r.GetQuaternion();
            int count = BubbleWire.ReadCheckedCount(r, MaxBarriers, sizeof(uint));
            CatchUpBarrierSeq = count == 0 ? Array.Empty<uint>() : new uint[count];
            for (int i = 0; i < count; i++) CatchUpBarrierSeq[i] = r.GetUInt();
        }
    }

    public sealed class CatchUpBarrierMsg : INetMessage
    {
        public uint SubscriptionId;
        public byte ChannelIndex;
        public uint Seq;

        public MsgType Type => MsgType.CatchUpBarrier;

        public void Serialize(NetDataWriter w)
        {
            w.Put(SubscriptionId);
            w.Put(ChannelIndex);
            w.Put(Seq);
        }

        public void Deserialize(NetDataReader r)
        {
            SubscriptionId = r.GetUInt();
            ChannelIndex = r.GetByte();
            Seq = r.GetUInt();
        }
    }

    public sealed class CatchUpAckMsg : INetMessage
    {
        public uint SubscriptionId;
        public uint LastSeq;

        public MsgType Type => MsgType.CatchUpAck;

        public void Serialize(NetDataWriter w)
        {
            w.Put(SubscriptionId);
            w.Put(LastSeq);
        }

        public void Deserialize(NetDataReader r)
        {
            SubscriptionId = r.GetUInt();
            LastSeq = r.GetUInt();
        }
    }

    public enum BubbleAssignReason : byte
    {
        Spawn = 0,
        Merge = 1,
        Split = 2,
        Failover = 3,
        Park = 4,
        MemberChange = 5,
    }

    public sealed class BubbleAssignMsg : INetMessage
    {
        public const int MaxMembers = 128;
        public const int MaxBoats = 128;

        public uint BubbleId;
        public uint BubbleEpoch;
        public uint LeaderNetId;
        public BubbleAssignReason Reason;
        public uint[] MemberNetIds = Array.Empty<uint>();
        public ushort[] SimulatedBoatIndices = Array.Empty<ushort>();
        public ushort[] SlavedBoatIndices = Array.Empty<ushort>();

        public MsgType Type => MsgType.BubbleAssign;

        public void Serialize(NetDataWriter w)
        {
            w.Put(BubbleId);
            w.Put(BubbleEpoch);
            w.Put(LeaderNetId);
            w.Put((byte)Reason);

            uint[] members = MemberNetIds ?? Array.Empty<uint>();
            ushort[] sim = SimulatedBoatIndices ?? Array.Empty<ushort>();
            ushort[] slaved = SlavedBoatIndices ?? Array.Empty<ushort>();
            if (members.Length > MaxMembers || sim.Length > MaxBoats || slaved.Length > MaxBoats)
                throw new InvalidDataException("BubbleAssign array exceeds limit");

            w.Put((ushort)members.Length);
            for (int i = 0; i < members.Length; i++) w.Put(members[i]);
            w.Put((ushort)sim.Length);
            for (int i = 0; i < sim.Length; i++) w.Put(sim[i]);
            w.Put((ushort)slaved.Length);
            for (int i = 0; i < slaved.Length; i++) w.Put(slaved[i]);
        }

        public void Deserialize(NetDataReader r)
        {
            BubbleId = r.GetUInt();
            BubbleEpoch = r.GetUInt();
            LeaderNetId = r.GetUInt();
            Reason = (BubbleAssignReason)r.GetByte();

            int memberCount = BubbleWire.ReadCheckedCount(r, MaxMembers, sizeof(uint));
            MemberNetIds = memberCount == 0 ? Array.Empty<uint>() : new uint[memberCount];
            for (int i = 0; i < memberCount; i++) MemberNetIds[i] = r.GetUInt();

            int simCount = BubbleWire.ReadCheckedCount(r, MaxBoats, sizeof(ushort));
            SimulatedBoatIndices = simCount == 0 ? Array.Empty<ushort>() : new ushort[simCount];
            for (int i = 0; i < simCount; i++) SimulatedBoatIndices[i] = r.GetUShort();

            int slavedCount = BubbleWire.ReadCheckedCount(r, MaxBoats, sizeof(ushort));
            SlavedBoatIndices = slavedCount == 0 ? Array.Empty<ushort>() : new ushort[slavedCount];
            for (int i = 0; i < slavedCount; i++) SlavedBoatIndices[i] = r.GetUShort();
        }
    }

    public sealed class FarBoatStateMsg : INetMessage
    {
        public const int MaxSailBytes = 256;

        public ushort BoatIndex;
        public uint Generation;
        public long Tick;
        public Vector3 RealPos;
        public Quaternion Rot = Quaternion.identity;
        public Vector3 RealVel;
        public byte[] SailUnrollCompact = Array.Empty<byte>();

        public MsgType Type => MsgType.FarBoatState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(BoatIndex);
            w.Put(Generation);
            w.Put(Tick);
            w.PutVector3(RealPos);
            w.PutQuaternion(Rot);
            w.PutVector3(RealVel);
            BubbleWire.PutBytesInt(w, SailUnrollCompact, MaxSailBytes);
        }

        public void Deserialize(NetDataReader r)
        {
            BoatIndex = r.GetUShort();
            Generation = r.GetUInt();
            Tick = r.GetLong();
            RealPos = r.GetVector3();
            Rot = r.GetQuaternion();
            RealVel = r.GetVector3();
            SailUnrollCompact = BubbleWire.ReadBytesInt(r, MaxSailBytes);
        }
    }

    public sealed class ItemManifestDto
    {
        public uint ItemId;
        public int PrefabIndex;
        public Vector3 LocalPos;
        public Quaternion LocalRot = Quaternion.identity;
        public bool Nailed;
        public uint ItemRevision;
        public float Health;
        public float Amount;

        internal void Write(NetDataWriter w)
        {
            w.Put(ItemId);
            w.Put(PrefabIndex);
            w.PutVector3(LocalPos);
            w.PutQuaternion(LocalRot);
            w.Put(Nailed);
            w.Put(ItemRevision);
            w.Put(Health);
            w.Put(Amount);
        }

        internal static ItemManifestDto Read(NetDataReader r)
        {
            return new ItemManifestDto
            {
                ItemId = r.GetUInt(),
                PrefabIndex = r.GetInt(),
                LocalPos = r.GetVector3(),
                LocalRot = r.GetQuaternion(),
                Nailed = r.GetBool(),
                ItemRevision = r.GetUInt(),
                Health = r.GetFloat(),
                Amount = r.GetFloat(),
            };
        }
    }

    public sealed class VesselManifestDto
    {
        public const int MaxParts = 256;
        public const int MaxColors = 32;
        public const int MaxItems = 2048;

        public Guid VesselId;
        public ushort BoatIndex;
        public uint Generation;
        public int PrefabIndex;
        public Vector3 RealPos;
        public Quaternion Rot = Quaternion.identity;
        public int[] PartLayout = Array.Empty<int>();
        public int[] HullColors = Array.Empty<int>();
        public ItemManifestDto[] DeckItems = Array.Empty<ItemManifestDto>();

        internal void Write(NetDataWriter w)
        {
            BubbleWire.PutGuid(w, VesselId);
            w.Put(BoatIndex);
            w.Put(Generation);
            w.Put(PrefabIndex);
            w.PutVector3(RealPos);
            w.PutQuaternion(Rot);

            int[] parts = PartLayout ?? Array.Empty<int>();
            int[] colors = HullColors ?? Array.Empty<int>();
            ItemManifestDto[] items = DeckItems ?? Array.Empty<ItemManifestDto>();
            if (parts.Length > MaxParts || colors.Length > MaxColors || items.Length > MaxItems)
                throw new InvalidDataException("VesselManifest array exceeds limit");

            w.Put((ushort)parts.Length);
            for (int i = 0; i < parts.Length; i++) w.Put(parts[i]);
            w.Put((ushort)colors.Length);
            for (int i = 0; i < colors.Length; i++) w.Put(colors[i]);
            w.Put((ushort)items.Length);
            for (int i = 0; i < items.Length; i++) (items[i] ?? new ItemManifestDto()).Write(w);
        }

        internal static VesselManifestDto Read(NetDataReader r)
        {
            Guid vesselId = BubbleWire.ReadGuid(r);
            ushort boatIndex = r.GetUShort();
            uint generation = r.GetUInt();
            int prefabIndex = r.GetInt();
            Vector3 realPos = r.GetVector3();
            Quaternion rot = r.GetQuaternion();

            int partCount = BubbleWire.ReadCheckedCount(r, MaxParts, sizeof(int));
            int[] parts = partCount == 0 ? Array.Empty<int>() : new int[partCount];
            for (int i = 0; i < partCount; i++) parts[i] = r.GetInt();

            int colorCount = BubbleWire.ReadCheckedCount(r, MaxColors, sizeof(int));
            int[] colors = colorCount == 0 ? Array.Empty<int>() : new int[colorCount];
            for (int i = 0; i < colorCount; i++) colors[i] = r.GetInt();

            int itemCount = BubbleWire.ReadCheckedCount(r, MaxItems, 49);
            ItemManifestDto[] items = itemCount == 0 ? Array.Empty<ItemManifestDto>() : new ItemManifestDto[itemCount];
            for (int i = 0; i < itemCount; i++) items[i] = ItemManifestDto.Read(r);

            return new VesselManifestDto
            {
                VesselId = vesselId,
                BoatIndex = boatIndex,
                Generation = generation,
                PrefabIndex = prefabIndex,
                RealPos = realPos,
                Rot = rot,
                PartLayout = parts,
                HullColors = colors,
                DeckItems = items,
            };
        }
    }

    public sealed class WaveCycleDto
    {
        public long ServerTick;
        public float CurrentTime;
        public float DistanceToLand;
        public float WindWeight;
        public Vector3 WindDir;

        internal void Write(NetDataWriter w)
        {
            w.Put(ServerTick);
            w.Put(CurrentTime);
            w.Put(DistanceToLand);
            w.Put(WindWeight);
            w.PutVector3(WindDir);
        }

        internal static WaveCycleDto Read(NetDataReader r)
        {
            return new WaveCycleDto
            {
                ServerTick = r.GetLong(),
                CurrentTime = r.GetFloat(),
                DistanceToLand = r.GetFloat(),
                WindWeight = r.GetFloat(),
                WindDir = r.GetVector3(),
            };
        }
    }

    public sealed class BubblePrewarmMsg : INetMessage
    {
        public const int MaxIncomingVessels = 64;
        public const int MaxPhases = 512;

        public uint TargetLeaderNetId;
        public int LeaderOriginStepsX;
        public int LeaderOriginStepsZ;
        public VesselManifestDto[] IncomingVessels = Array.Empty<VesselManifestDto>();
        public WaveCycleDto Cycle = new WaveCycleDto();
        public float[] PhasesWindAndInertia = Array.Empty<float>();

        public MsgType Type => MsgType.BubblePrewarm;

        public void Serialize(NetDataWriter w)
        {
            w.Put(TargetLeaderNetId);
            w.Put(LeaderOriginStepsX);
            w.Put(LeaderOriginStepsZ);

            VesselManifestDto[] vessels = IncomingVessels ?? Array.Empty<VesselManifestDto>();
            float[] phases = PhasesWindAndInertia ?? Array.Empty<float>();
            if (vessels.Length > MaxIncomingVessels || phases.Length > MaxPhases)
                throw new InvalidDataException("BubblePrewarm array exceeds limit");

            w.Put((ushort)vessels.Length);
            for (int i = 0; i < vessels.Length; i++)
                (vessels[i] ?? new VesselManifestDto()).Write(w);
            (Cycle ?? new WaveCycleDto()).Write(w);
            w.Put((ushort)phases.Length);
            for (int i = 0; i < phases.Length; i++) w.Put(phases[i]);
        }

        public void Deserialize(NetDataReader r)
        {
            TargetLeaderNetId = r.GetUInt();
            LeaderOriginStepsX = r.GetInt();
            LeaderOriginStepsZ = r.GetInt();

            int vesselCount = BubbleWire.ReadCheckedCount(r, MaxIncomingVessels, 62);
            IncomingVessels = vesselCount == 0 ? Array.Empty<VesselManifestDto>() : new VesselManifestDto[vesselCount];
            for (int i = 0; i < vesselCount; i++) IncomingVessels[i] = VesselManifestDto.Read(r);

            Cycle = WaveCycleDto.Read(r);

            int phaseCount = BubbleWire.ReadCheckedCount(r, MaxPhases, sizeof(float));
            PhasesWindAndInertia = phaseCount == 0 ? Array.Empty<float>() : new float[phaseCount];
            for (int i = 0; i < phaseCount; i++) PhasesWindAndInertia[i] = r.GetFloat();
        }
    }

    public sealed class VesselHandoverFreezeMsg : INetMessage
    {
        public const int MaxBoats = 64;

        public uint HandoverId;
        public uint NewBubbleId;
        public uint NewEpoch;
        public uint NewLeaderNetId;
        public ushort[] BoatIndices = Array.Empty<ushort>();

        public MsgType Type => MsgType.VesselHandoverFreeze;

        public void Serialize(NetDataWriter w)
        {
            w.Put(HandoverId);
            w.Put(NewBubbleId);
            w.Put(NewEpoch);
            w.Put(NewLeaderNetId);
            ushort[] boats = BoatIndices ?? Array.Empty<ushort>();
            if (boats.Length > MaxBoats)
                throw new InvalidDataException("Handover boat count exceeds limit");
            w.Put((ushort)boats.Length);
            for (int i = 0; i < boats.Length; i++) w.Put(boats[i]);
        }

        public void Deserialize(NetDataReader r)
        {
            HandoverId = r.GetUInt();
            NewBubbleId = r.GetUInt();
            NewEpoch = r.GetUInt();
            NewLeaderNetId = r.GetUInt();
            int count = BubbleWire.ReadCheckedCount(r, MaxBoats, sizeof(ushort));
            BoatIndices = count == 0 ? Array.Empty<ushort>() : new ushort[count];
            for (int i = 0; i < count; i++) BoatIndices[i] = r.GetUShort();
        }
    }

    public sealed class AnchorSnapshotDto
    {
        public bool Set;
        public bool Held;
        public float CurrentLength;

        internal void Write(NetDataWriter w)
        {
            w.Put(Set);
            w.Put(Held);
            w.Put(CurrentLength);
        }

        internal static AnchorSnapshotDto Read(NetDataReader r)
        {
            return new AnchorSnapshotDto
            {
                Set = r.GetBool(),
                Held = r.GetBool(),
                CurrentLength = r.GetFloat(),
            };
        }
    }

    public sealed class MooringLinkDto
    {
        public byte MooringIndex;
        public bool IsVesselTarget;
        public int TargetDockId;
        public ushort TargetBoatIndex;
        public int TargetCleatIndex;
        public float SpringLength;
        public bool IsActive;

        internal void Write(NetDataWriter w)
        {
            w.Put(MooringIndex);
            w.Put(IsVesselTarget);
            w.Put(TargetDockId);
            w.Put(TargetBoatIndex);
            w.Put(TargetCleatIndex);
            w.Put(SpringLength);
            w.Put(IsActive);
        }

        internal static MooringLinkDto Read(NetDataReader r)
        {
            return new MooringLinkDto
            {
                MooringIndex = r.GetByte(),
                IsVesselTarget = r.GetBool(),
                TargetDockId = r.GetInt(),
                TargetBoatIndex = r.GetUShort(),
                TargetCleatIndex = r.GetInt(),
                SpringLength = r.GetFloat(),
                IsActive = r.GetBool(),
            };
        }
    }

    public sealed class BoatDamageDto
    {
        public float HullDamage;
        public float WaterLevel;
        public float Oakum;

        internal void Write(NetDataWriter w)
        {
            w.Put(HullDamage);
            w.Put(WaterLevel);
            w.Put(Oakum);
        }

        internal static BoatDamageDto Read(NetDataReader r)
        {
            return new BoatDamageDto
            {
                HullDamage = r.GetFloat(),
                WaterLevel = r.GetFloat(),
                Oakum = r.GetFloat(),
            };
        }
    }

    public sealed class DeckItemPoseDto
    {
        public uint ItemId;
        public int PrefabIndex;
        public Vector3 LocalPos;
        public Quaternion LocalRot = Quaternion.identity;
        public Vector3 LinearVel;
        public Vector3 AngularVel;
        public uint ItemRevision;

        internal void Write(NetDataWriter w)
        {
            w.Put(ItemId);
            w.Put(PrefabIndex);
            w.PutVector3(LocalPos);
            w.PutQuaternion(LocalRot);
            w.PutVector3(LinearVel);
            w.PutVector3(AngularVel);
            w.Put(ItemRevision);
        }

        internal static DeckItemPoseDto Read(NetDataReader r)
        {
            return new DeckItemPoseDto
            {
                ItemId = r.GetUInt(),
                PrefabIndex = r.GetInt(),
                LocalPos = r.GetVector3(),
                LocalRot = r.GetQuaternion(),
                LinearVel = r.GetVector3(),
                AngularVel = r.GetVector3(),
                ItemRevision = r.GetUInt(),
            };
        }
    }

    public sealed class VesselHandoverSnapshotMsg : INetMessage
    {
        public const int MaxRopes = 256;
        public const int MaxMoorings = 32;
        public const int MaxLiveItems = 2048;

        public uint HandoverId;
        public uint NewEpoch;
        public ushort BoatIndex;
        public uint Generation;
        public long Tick;
        public Vector3 RealPos;
        public Quaternion Rot = Quaternion.identity;
        public Vector3 LinearVel;
        public Vector3 AngularVel;
        public float[] RopeLengths = Array.Empty<float>();
        public float RudderInput;
        public bool WheelLocked;
        public AnchorSnapshotDto Anchor = new AnchorSnapshotDto();
        public MooringLinkDto[] Moorings = Array.Empty<MooringLinkDto>();
        public BoatDamageDto Damage = new BoatDamageDto();
        public DeckItemPoseDto[] LiveItems = Array.Empty<DeckItemPoseDto>();

        public MsgType Type => MsgType.VesselHandoverSnapshot;

        public void Serialize(NetDataWriter w)
        {
            w.Put(HandoverId);
            w.Put(NewEpoch);
            w.Put(BoatIndex);
            w.Put(Generation);
            w.Put(Tick);
            w.PutVector3(RealPos);
            w.PutQuaternion(Rot);
            w.PutVector3(LinearVel);
            w.PutVector3(AngularVel);

            float[] ropes = RopeLengths ?? Array.Empty<float>();
            MooringLinkDto[] moorings = Moorings ?? Array.Empty<MooringLinkDto>();
            DeckItemPoseDto[] items = LiveItems ?? Array.Empty<DeckItemPoseDto>();
            if (ropes.Length > MaxRopes || moorings.Length > MaxMoorings || items.Length > MaxLiveItems)
                throw new InvalidDataException("VesselHandoverSnapshot array exceeds limit");

            w.Put((ushort)ropes.Length);
            for (int i = 0; i < ropes.Length; i++) w.Put(ropes[i]);
            w.Put(RudderInput);
            w.Put(WheelLocked);
            (Anchor ?? new AnchorSnapshotDto()).Write(w);
            w.Put((ushort)moorings.Length);
            for (int i = 0; i < moorings.Length; i++) (moorings[i] ?? new MooringLinkDto()).Write(w);
            (Damage ?? new BoatDamageDto()).Write(w);
            w.Put((ushort)items.Length);
            for (int i = 0; i < items.Length; i++) (items[i] ?? new DeckItemPoseDto()).Write(w);
        }

        public void Deserialize(NetDataReader r)
        {
            HandoverId = r.GetUInt();
            NewEpoch = r.GetUInt();
            BoatIndex = r.GetUShort();
            Generation = r.GetUInt();
            Tick = r.GetLong();
            RealPos = r.GetVector3();
            Rot = r.GetQuaternion();
            LinearVel = r.GetVector3();
            AngularVel = r.GetVector3();

            int ropeCount = BubbleWire.ReadCheckedCount(r, MaxRopes, sizeof(float));
            RopeLengths = ropeCount == 0 ? Array.Empty<float>() : new float[ropeCount];
            for (int i = 0; i < ropeCount; i++) RopeLengths[i] = r.GetFloat();

            RudderInput = r.GetFloat();
            WheelLocked = r.GetBool();
            Anchor = AnchorSnapshotDto.Read(r);

            int mooringCount = BubbleWire.ReadCheckedCount(r, MaxMoorings, 17);
            Moorings = mooringCount == 0 ? Array.Empty<MooringLinkDto>() : new MooringLinkDto[mooringCount];
            for (int i = 0; i < mooringCount; i++) Moorings[i] = MooringLinkDto.Read(r);

            Damage = BoatDamageDto.Read(r);

            int itemCount = BubbleWire.ReadCheckedCount(r, MaxLiveItems, 64);
            LiveItems = itemCount == 0 ? Array.Empty<DeckItemPoseDto>() : new DeckItemPoseDto[itemCount];
            for (int i = 0; i < itemCount; i++) LiveItems[i] = DeckItemPoseDto.Read(r);
        }
    }

    public sealed class VesselHandoverCommitMsg : INetMessage
    {
        public uint HandoverId;
        public uint NewEpoch;
        public ushort BoatIndex;
        public long EngagedAtTick;

        public MsgType Type => MsgType.VesselHandoverCommit;

        public void Serialize(NetDataWriter w)
        {
            w.Put(HandoverId);
            w.Put(NewEpoch);
            w.Put(BoatIndex);
            w.Put(EngagedAtTick);
        }

        public void Deserialize(NetDataReader r)
        {
            HandoverId = r.GetUInt();
            NewEpoch = r.GetUInt();
            BoatIndex = r.GetUShort();
            EngagedAtTick = r.GetLong();
        }
    }

    public sealed class VesselCheckpointDto
    {
        public const int MaxRopes = 256;
        public const int MaxMoorings = 32;

        public Guid VesselId;
        public ushort BoatIndex;
        public uint Generation;
        public Vector3 RealPos;
        public Quaternion Rot = Quaternion.identity;
        public Vector3 LinearVel;
        public Vector3 AngularVel;
        public float[] RopeLengths = Array.Empty<float>();
        public float RudderInput;
        public bool WheelLocked;
        public AnchorSnapshotDto Anchor = new AnchorSnapshotDto();
        public MooringLinkDto[] Moorings = Array.Empty<MooringLinkDto>();
        public BoatDamageDto Damage = new BoatDamageDto();

        internal void Write(NetDataWriter w)
        {
            BubbleWire.PutGuid(w, VesselId);
            w.Put(BoatIndex);
            w.Put(Generation);
            w.PutVector3(RealPos);
            w.PutQuaternion(Rot);
            w.PutVector3(LinearVel);
            w.PutVector3(AngularVel);

            float[] ropes = RopeLengths ?? Array.Empty<float>();
            MooringLinkDto[] moorings = Moorings ?? Array.Empty<MooringLinkDto>();
            if (ropes.Length > MaxRopes || moorings.Length > MaxMoorings)
                throw new InvalidDataException("VesselCheckpoint array exceeds limit");

            w.Put((ushort)ropes.Length);
            for (int i = 0; i < ropes.Length; i++) w.Put(ropes[i]);
            w.Put(RudderInput);
            w.Put(WheelLocked);
            (Anchor ?? new AnchorSnapshotDto()).Write(w);
            w.Put((ushort)moorings.Length);
            for (int i = 0; i < moorings.Length; i++) (moorings[i] ?? new MooringLinkDto()).Write(w);
            (Damage ?? new BoatDamageDto()).Write(w);
        }

        internal static VesselCheckpointDto Read(NetDataReader r)
        {
            Guid vesselId = BubbleWire.ReadGuid(r);
            ushort boatIndex = r.GetUShort();
            uint generation = r.GetUInt();
            Vector3 realPos = r.GetVector3();
            Quaternion rot = r.GetQuaternion();
            Vector3 linVel = r.GetVector3();
            Vector3 angVel = r.GetVector3();

            int ropeCount = BubbleWire.ReadCheckedCount(r, MaxRopes, sizeof(float));
            float[] ropes = ropeCount == 0 ? Array.Empty<float>() : new float[ropeCount];
            for (int i = 0; i < ropeCount; i++) ropes[i] = r.GetFloat();

            float rudderInput = r.GetFloat();
            bool wheelLocked = r.GetBool();
            AnchorSnapshotDto anchor = AnchorSnapshotDto.Read(r);

            int mooringCount = BubbleWire.ReadCheckedCount(r, MaxMoorings, 17);
            MooringLinkDto[] moorings = mooringCount == 0 ? Array.Empty<MooringLinkDto>() : new MooringLinkDto[mooringCount];
            for (int i = 0; i < mooringCount; i++) moorings[i] = MooringLinkDto.Read(r);

            BoatDamageDto damage = BoatDamageDto.Read(r);

            return new VesselCheckpointDto
            {
                VesselId = vesselId,
                BoatIndex = boatIndex,
                Generation = generation,
                RealPos = realPos,
                Rot = rot,
                LinearVel = linVel,
                AngularVel = angVel,
                RopeLengths = ropes,
                RudderInput = rudderInput,
                WheelLocked = wheelLocked,
                Anchor = anchor,
                Moorings = moorings,
                Damage = damage,
            };
        }
    }

    public sealed class SettledItemPoseDto
    {
        public uint ItemId;
        public Guid VesselId;
        public Vector3 LocalPos;
        public Quaternion LocalRot = Quaternion.identity;
        public bool Nailed;
        public uint ItemRevision;
        public float Health;
        public float Amount;

        internal void Write(NetDataWriter w)
        {
            w.Put(ItemId);
            BubbleWire.PutGuid(w, VesselId);
            w.PutVector3(LocalPos);
            w.PutQuaternion(LocalRot);
            w.Put(Nailed);
            w.Put(ItemRevision);
            w.Put(Health);
            w.Put(Amount);
        }

        internal static SettledItemPoseDto Read(NetDataReader r)
        {
            return new SettledItemPoseDto
            {
                ItemId = r.GetUInt(),
                VesselId = BubbleWire.ReadGuid(r),
                LocalPos = r.GetVector3(),
                LocalRot = r.GetQuaternion(),
                Nailed = r.GetBool(),
                ItemRevision = r.GetUInt(),
                Health = r.GetFloat(),
                Amount = r.GetFloat(),
            };
        }
    }

    public sealed class BubbleCheckpointMsg : INetMessage
    {
        public const int MaxVessels = 64;
        public const int MaxItems = 4096;

        public uint BubbleId;
        public uint BubbleEpoch;
        public long Tick;
        public VesselCheckpointDto[] Vessels = Array.Empty<VesselCheckpointDto>();
        public SettledItemPoseDto[] SettledItems = Array.Empty<SettledItemPoseDto>();

        public MsgType Type => MsgType.BubbleCheckpoint;

        public void Serialize(NetDataWriter w)
        {
            w.Put(BubbleId);
            w.Put(BubbleEpoch);
            w.Put(Tick);

            VesselCheckpointDto[] vessels = Vessels ?? Array.Empty<VesselCheckpointDto>();
            SettledItemPoseDto[] items = SettledItems ?? Array.Empty<SettledItemPoseDto>();
            if (vessels.Length > MaxVessels || items.Length > MaxItems)
                throw new InvalidDataException("BubbleCheckpoint array exceeds limit");

            w.Put((ushort)vessels.Length);
            for (int i = 0; i < vessels.Length; i++) (vessels[i] ?? new VesselCheckpointDto()).Write(w);
            w.Put((ushort)items.Length);
            for (int i = 0; i < items.Length; i++) (items[i] ?? new SettledItemPoseDto()).Write(w);
        }

        public void Deserialize(NetDataReader r)
        {
            BubbleId = r.GetUInt();
            BubbleEpoch = r.GetUInt();
            Tick = r.GetLong();

            int vesselCount = BubbleWire.ReadCheckedCount(r, MaxVessels, 80);
            Vessels = vesselCount == 0 ? Array.Empty<VesselCheckpointDto>() : new VesselCheckpointDto[vesselCount];
            for (int i = 0; i < vesselCount; i++) Vessels[i] = VesselCheckpointDto.Read(r);

            int itemCount = BubbleWire.ReadCheckedCount(r, MaxItems, 61);
            SettledItems = itemCount == 0 ? Array.Empty<SettledItemPoseDto>() : new SettledItemPoseDto[itemCount];
            for (int i = 0; i < itemCount; i++) SettledItems[i] = SettledItemPoseDto.Read(r);
        }
    }

    public sealed class MarketQueryMsg : INetMessage
    {
        public uint RequestId;
        public int PortId;
        public uint LastKnownPortRevision;

        public MsgType Type => MsgType.MarketQuery;

        public void Serialize(NetDataWriter w)
        {
            w.Put(RequestId);
            w.Put(PortId);
            w.Put(LastKnownPortRevision);
        }

        public void Deserialize(NetDataReader r)
        {
            RequestId = r.GetUInt();
            PortId = r.GetInt();
            LastKnownPortRevision = r.GetUInt();
        }
    }

    public sealed class MarketGoodsDto
    {
        public int GoodId;
        public float Supply;
        public float BasePrice;
        public float CurrentPrice;

        internal void Write(NetDataWriter w)
        {
            w.Put(GoodId);
            w.Put(Supply);
            w.Put(BasePrice);
            w.Put(CurrentPrice);
        }

        internal static MarketGoodsDto Read(NetDataReader r)
        {
            return new MarketGoodsDto
            {
                GoodId = r.GetInt(),
                Supply = r.GetFloat(),
                BasePrice = r.GetFloat(),
                CurrentPrice = r.GetFloat(),
            };
        }
    }

    public sealed class CurrencyRatesDto
    {
        public const int MaxRates = 16;

        public double[] Rates = Array.Empty<double>();
        public int FxDay;

        internal void Write(NetDataWriter w)
        {
            double[] rates = Rates ?? Array.Empty<double>();
            if (rates.Length > MaxRates)
                throw new InvalidDataException("Currency rates exceed limit");
            w.Put((ushort)rates.Length);
            for (int i = 0; i < rates.Length; i++) w.Put(rates[i]);
            w.Put(FxDay);
        }

        internal static CurrencyRatesDto Read(NetDataReader r)
        {
            int count = BubbleWire.ReadCheckedCount(r, MaxRates, sizeof(double));
            double[] rates = count == 0 ? Array.Empty<double>() : new double[count];
            for (int i = 0; i < count; i++) rates[i] = r.GetDouble();
            int fxDay = r.GetInt();
            return new CurrencyRatesDto { Rates = rates, FxDay = fxDay };
        }
    }

    public sealed class ActiveEventsDto
    {
        public int EventId;
        public int PortId;
        public int GoodId;
        public int StartDay;
        public int EndDay;
        public float Amount;

        internal void Write(NetDataWriter w)
        {
            w.Put(EventId);
            w.Put(PortId);
            w.Put(GoodId);
            w.Put(StartDay);
            w.Put(EndDay);
            w.Put(Amount);
        }

        internal static ActiveEventsDto Read(NetDataReader r)
        {
            return new ActiveEventsDto
            {
                EventId = r.GetInt(),
                PortId = r.GetInt(),
                GoodId = r.GetInt(),
                StartDay = r.GetInt(),
                EndDay = r.GetInt(),
                Amount = r.GetFloat(),
            };
        }
    }

    public sealed class MarketSnapshotMsg : INetMessage
    {
        public const int MaxGoods = 256;
        public const int MaxEvents = 128;

        public uint RequestId;
        public int PortId;
        public uint PortRevision;
        public MarketGoodsDto[] Goods = Array.Empty<MarketGoodsDto>();
        public CurrencyRatesDto CurrencyRates = new CurrencyRatesDto();
        public ActiveEventsDto[] Events = Array.Empty<ActiveEventsDto>();

        public MsgType Type => MsgType.MarketSnapshot;

        public void Serialize(NetDataWriter w)
        {
            w.Put(RequestId);
            w.Put(PortId);
            w.Put(PortRevision);

            MarketGoodsDto[] goods = Goods ?? Array.Empty<MarketGoodsDto>();
            ActiveEventsDto[] events = Events ?? Array.Empty<ActiveEventsDto>();
            if (goods.Length > MaxGoods || events.Length > MaxEvents)
                throw new InvalidDataException("MarketSnapshot array exceeds limit");

            w.Put((ushort)goods.Length);
            for (int i = 0; i < goods.Length; i++) (goods[i] ?? new MarketGoodsDto()).Write(w);
            (CurrencyRates ?? new CurrencyRatesDto()).Write(w);
            w.Put((ushort)events.Length);
            for (int i = 0; i < events.Length; i++) (events[i] ?? new ActiveEventsDto()).Write(w);
        }

        public void Deserialize(NetDataReader r)
        {
            RequestId = r.GetUInt();
            PortId = r.GetInt();
            PortRevision = r.GetUInt();

            int goodCount = BubbleWire.ReadCheckedCount(r, MaxGoods, 16);
            Goods = goodCount == 0 ? Array.Empty<MarketGoodsDto>() : new MarketGoodsDto[goodCount];
            for (int i = 0; i < goodCount; i++) Goods[i] = MarketGoodsDto.Read(r);

            CurrencyRates = CurrencyRatesDto.Read(r);

            int eventCount = BubbleWire.ReadCheckedCount(r, MaxEvents, 24);
            Events = eventCount == 0 ? Array.Empty<ActiveEventsDto>() : new ActiveEventsDto[eventCount];
            for (int i = 0; i < eventCount; i++) Events[i] = ActiveEventsDto.Read(r);
        }
    }

    public enum OperationReceiptStatus : byte
    {
        Applied = 0,
        DuplicateCached = 1,
        Rejected = 2,
        Conflict = 3,
    }

    public sealed class OperationReceiptMsg : INetMessage
    {
        public ulong OperationId;
        public Guid ClientRequestGuid;
        public byte Status;
        public uint DomainRevision;
        public byte[] ResultPayload = Array.Empty<byte>();

        public MsgType Type => MsgType.OperationReceipt;

        public void Serialize(NetDataWriter w)
        {
            w.Put(OperationId);
            BubbleWire.PutGuid(w, ClientRequestGuid);
            w.Put(Status);
            w.Put(DomainRevision);
            BubbleWire.PutBytesInt(w, ResultPayload, BubbleWire.MaxChunkBytes);
        }

        public void Deserialize(NetDataReader r)
        {
            OperationId = r.GetULong();
            ClientRequestGuid = BubbleWire.ReadGuid(r);
            Status = r.GetByte();
            DomainRevision = r.GetUInt();
            ResultPayload = BubbleWire.ReadBytesInt(r, BubbleWire.MaxChunkBytes);
        }
    }

    public sealed class RelayStampedEnvelopeMsg : INetMessage
    {
        public uint BubbleId;
        public uint BubbleEpoch;
        public uint TrueSenderNetId;
        public MsgType InnerMsgType;
        public byte[] InnerPayload = Array.Empty<byte>();

        public MsgType Type => MsgType.RelayStampedEnvelope;

        public void Serialize(NetDataWriter w)
        {
            w.Put(BubbleId);
            w.Put(BubbleEpoch);
            w.Put(TrueSenderNetId);
            w.Put((byte)InnerMsgType);
            BubbleWire.PutBytesInt(w, InnerPayload, BubbleWire.MaxEnvelopeBytes);
        }

        public void Deserialize(NetDataReader r)
        {
            BubbleId = r.GetUInt();
            BubbleEpoch = r.GetUInt();
            TrueSenderNetId = r.GetUInt();
            InnerMsgType = (MsgType)r.GetByte();
            InnerPayload = BubbleWire.ReadBytesInt(r, BubbleWire.MaxEnvelopeBytes);
        }
    }

    public sealed class BubbleControlEnvelopeMsg : INetMessage
    {
        public ushort SubType;
        public byte[] Payload = Array.Empty<byte>();

        public MsgType Type => MsgType.BubbleControlEnvelope;

        public void Serialize(NetDataWriter w)
        {
            w.Put(SubType);
            BubbleWire.PutBytesInt(w, Payload, BubbleWire.MaxEnvelopeBytes);
        }

        public void Deserialize(NetDataReader r)
        {
            SubType = r.GetUShort();
            Payload = BubbleWire.ReadBytesInt(r, BubbleWire.MaxEnvelopeBytes);
        }
    }

    public enum WorldAdminSubType : ushort
    {
        None = 0,
        StatusQuery = 1,
        StatusReply = 2,
        SaveNow = 3,
        Drain = 4,
        Kick = 5,
        Ban = 6,
        ImportOwner = 7,
        PauseToggle = 8,
        EconomyAuthority = 9,
        CommandResult = 100,
    }

    public sealed class WorldAdminEnvelopeMsg : INetMessage
    {
        public ushort SubType;
        public byte[] Payload = Array.Empty<byte>();

        public MsgType Type => MsgType.WorldAdminEnvelope;

        public void Serialize(NetDataWriter w)
        {
            w.Put(SubType);
            BubbleWire.PutBytesInt(w, Payload, BubbleWire.MaxEnvelopeBytes);
        }

        public void Deserialize(NetDataReader r)
        {
            SubType = r.GetUShort();
            Payload = BubbleWire.ReadBytesInt(r, BubbleWire.MaxEnvelopeBytes);
        }
    }
}
