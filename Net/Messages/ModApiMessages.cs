using System;
using System.IO;
using System.Text;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    public enum ModRequirementPolicy : byte
    {
        ClientOptional = 0,
        SessionSymmetric = 1,
        WorldCritical = 2,
    }

    public enum ModRoutingTarget : byte
    {
        ToWorldServer = 0,
        ToBubbleLeader = 1,
        ToBubbleMembers = 2,
        ToAllSessionPeers = 3,
        ToSpecificPlayer = 4,
        ToBoatSimulators = 5,
        ToNearbyPeers = 6,
    }

    public enum ModStateScope : byte
    {
        Global = 0,
        Vessel = 1,
        Item = 2,
        Player = 3,
        Scene = 4,
    }

    public enum ModVisibility : byte
    {
        Public = 0,
        OwnerOnly = 1,
        BubbleOnly = 2,
    }

    public enum ModWritePolicy : byte
    {
        BubbleLeaderOnly = 0,
        EntityOwnerOnly = 1,
        AnyAuthenticatedPeer = 2,
        TransactionalCasOnly = 3,
        ServerPluginOnly = 4,
        /// <summary>One player at a time: whoever the server made responsible for this world, place, vessel, item or player.</summary>
        ScopeAuthorityOnly = 5,
    }

    public enum ModStateWriteMode : byte
    {
        UpsertImmediate = 0,
        DurableWalTransaction = 1,
    }

    [Flags]
    public enum ModStateOpFlags : byte
    {
        None = 0,
        Delete = 1 << 0,
        CheckExpectedRevision = 1 << 1,
        Persistent = 1 << 2,
    }

    [Flags]
    public enum ModStateDeltaFlags : byte
    {
        None = 0,
        Deleted = 1 << 0,
        FromServerPlugin = 1 << 1,
        Persistent = 1 << 2,
    }

    public enum ModBaselineReason : byte
    {
        WorldJoin = 0,
        BubblePrewarm = 1,
        VesselHandover = 2,
        Failover = 3,
        ManualResync = 4,
    }

    public enum ModStreamStage : byte
    {
        Begin = 1,
        Data = 2,
        End = 3,
        Abort = 4,
        CreditAck = 5,
    }

    public enum ModMediaKind : byte
    {
        Png = 1,
        Jpeg = 2,
        Webp = 3,
        OggVorbis = 4,
        Utf8Json = 5,
        RawNonExec = 6,
    }

    public enum ModBubbleControlSubType : ushort
    {
        VesselLinkLease = 100,
        VesselLinkRelease = 101,
        ModWorldStatusList = 102,
        SceneAuthorityRequest = 103,
        WorldExecutorReady = 104,
        ScopeAuthorityChanged = 105,
    }

    public static class ModIdHasher
    {
        public const int MinGuidChars = 3;
        public const int MaxGuidChars = 96;
        public const int MaxDisplayNameChars = 64;
        public const int MaxModVersionChars = 32;
        public const int MaxSceneKeyChars = 64;
        public const string ReservedCoopGuid = "com.sailwind.coop";
        public const string ReservedCoopPrefix = "com.sailwind.coop.";
        public const string SystemPeerDirectoryModGuid = "com.sailwind.coop.modapi.peers";
        public static readonly uint SystemPeerDirectoryModId = ComputeModId(SystemPeerDirectoryModGuid);

        public static bool IsValidModGuid(string rawGuid, bool allowReservedCoopPrefix = false)
        {
            if (string.IsNullOrWhiteSpace(rawGuid))
                return false;

            string guid = rawGuid.Trim();
            if (guid.Length < MinGuidChars || guid.Length > MaxGuidChars)
                return false;

            if (guid[0] == '.' || guid[guid.Length - 1] == '.')
                return false;

            for (int i = 0; i < guid.Length; i++)
            {
                char c = guid[i];
                bool ok = (c >= 'a' && c <= 'z') ||
                          (c >= 'A' && c <= 'Z') ||
                          (c >= '0' && c <= '9') ||
                          c == '.' || c == '_' || c == '-';
                if (!ok) return false;
            }

            if (!allowReservedCoopPrefix &&
                (string.Equals(guid, ReservedCoopGuid, StringComparison.OrdinalIgnoreCase) ||
                 guid.StartsWith(ReservedCoopPrefix, StringComparison.OrdinalIgnoreCase)))
                return false;

            return true;
        }

        public static string NormalizeGuid(string rawGuid) => (rawGuid ?? "").Trim();

        public static string SanitizeToken(string raw, int maxChars)
        {
            if (string.IsNullOrWhiteSpace(raw) || maxChars <= 0)
                return "";

            var sb = new StringBuilder(Math.Min(raw.Length, maxChars));
            bool lastSpace = false;
            for (int i = 0; i < raw.Length && sb.Length < maxChars; i++)
            {
                char c = raw[i];
                if (c == '\r' || c == '\n' || c == '\t' || c == ' ' || c == '\u2028' || c == '\u2029')
                {
                    if (sb.Length > 0 && !lastSpace)
                    {
                        sb.Append(' ');
                        lastSpace = true;
                    }
                    continue;
                }

                if (char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)
                    continue;

                sb.Append(c);
                lastSpace = false;
            }
            return sb.ToString().Trim();
        }

        public static string SanitizeSceneKey(string rawKey)
        {
            return SanitizeToken(rawKey, MaxSceneKeyChars);
        }

        public static uint ComputeModId(string modGuid)
        {
            string normalized = (modGuid ?? "").Trim().ToLowerInvariant();
            if (normalized.Length == 0)
                throw new ArgumentException("ModGuid must not be empty.", nameof(modGuid));
            uint crc = Crc32.Compute(Encoding.UTF8.GetBytes(normalized));
            return crc == 0u ? 1u : crc;
        }
    }

    public static class ModStreamInspector
    {
        public const int MaxStreamTotalBytes = 1024 * 1024;
        public const int MaxStreamChunkBytes = 8192;
        public const int MaxStreamChunks = 128;
        public const int HeaderInspectBytes = 512;

        public static bool ValidateBeginPayload(
            ModMediaKind kind,
            byte[] firstChunkData,
            uint totalBytes,
            byte[] sha256,
            out string error)
        {
            if (!Enum.IsDefined(typeof(ModMediaKind), kind))
            {
                error = "Unsupported media stream kind.";
                return false;
            }
            if (totalBytes == 0u || totalBytes > MaxStreamTotalBytes)
            {
                error = "Media stream byte total is out of allowed range (1..1048576).";
                return false;
            }
            if (sha256 == null || sha256.Length != 32)
            {
                error = "Media stream Begin frame requires a 32-byte SHA-256 digest.";
                return false;
            }

            int kindMin = GetMinimumBeginSliceBytes(kind);
            int minInitialSlice = totalBytes < (uint)kindMin ? (int)totalBytes : kindMin;
            if (firstChunkData == null || firstChunkData.Length < minInitialSlice ||
                firstChunkData.Length > MaxStreamChunkBytes ||
                firstChunkData.Length > totalBytes)
            {
                error = "Media stream Begin frame has invalid initial slice length.";
                return false;
            }

            return ValidatePrefixAndContent(kind, firstChunkData, isComplete: (uint)firstChunkData.Length == totalBytes, out error);
        }

        private static int GetMinimumBeginSliceBytes(ModMediaKind kind)
        {
            switch (kind)
            {
                case ModMediaKind.Webp: return 12;
                case ModMediaKind.Png: return 8;
                case ModMediaKind.OggVorbis: return 4;
                case ModMediaKind.Jpeg: return 3;
                default: return 8;
            }
        }

        public static bool ValidatePrefixAndContent(
            ModMediaKind kind,
            byte[] data,
            bool isComplete,
            out string error)
        {
            if (LooksLikeExecutableOrArchive(data, out string bannedReason))
            {
                error = "Rejected unsafe payload signature: " + bannedReason;
                return false;
            }

            if (!MatchesDeclaredMediaKind(kind, data, isComplete, out string kindError))
            {
                error = kindError;
                return false;
            }

            error = "";
            return true;
        }

        public static bool ValidateUtf8JsonChunk(Decoder utf8Decoder, byte[] data, bool flush, out string error)
        {
            if (utf8Decoder == null)
            {
                error = "Missing UTF-8 decoder.";
                return false;
            }

            byte[] bytes = data ?? Array.Empty<byte>();
            for (int i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] == 0)
                {
                    error = "UTF-8 JSON payload contains NUL byte.";
                    return false;
                }
            }

            try
            {
                char[] scratch = new char[256];
                int byteOffset = 0;
                while (byteOffset < bytes.Length || flush)
                {
                    int remaining = bytes.Length - byteOffset;
                    utf8Decoder.Convert(bytes, byteOffset, remaining, scratch, 0, scratch.Length, flush,
                        out int bytesUsed, out _, out bool completed);
                    byteOffset += bytesUsed;
                    if (completed && byteOffset >= bytes.Length)
                        break;
                    if (bytesUsed == 0 && byteOffset < bytes.Length)
                        throw new InvalidDataException("Failed advancing UTF-8 decoder.");
                }
                error = "";
                return true;
            }
            catch
            {
                error = "Payload contains invalid UTF-8 byte sequence.";
                return false;
            }
        }

        public static bool LooksLikeExecutableOrArchive(byte[] data, out string reason)
        {
            if (data == null || data.Length == 0)
            {
                reason = "";
                return false;
            }

            // PE executable / DLL ("MZ")
            if (data.Length >= 2 && data[0] == 0x4D && data[1] == 0x5A)
            {
                reason = "Windows PE binary (MZ)";
                return true;
            }

            // ELF shared object / executable
            if (data.Length >= 4 && data[0] == 0x7F && data[1] == 0x45 && data[2] == 0x4C && data[3] == 0x46)
            {
                reason = "ELF binary";
                return true;
            }

            // Mach-O / Universal binary
            if (data.Length >= 4 &&
                ((data[0] == 0xFE && data[1] == 0xED && data[2] == 0xFA && (data[3] == 0xCE || data[3] == 0xCF)) ||
                 (data[3] == 0xFE && data[2] == 0xED && data[1] == 0xFA && (data[0] == 0xCE || data[0] == 0xCF)) ||
                 (data[0] == 0xCA && data[1] == 0xFE && data[2] == 0xBA && data[3] == 0xBE)))
            {
                reason = "Mach-O binary";
                return true;
            }

            // ZIP / PK archive
            if (data.Length >= 4 && data[0] == 0x50 && data[1] == 0x4B &&
                ((data[2] == 0x03 && data[3] == 0x04) || (data[2] == 0x05 && data[3] == 0x06) || (data[2] == 0x07 && data[3] == 0x08)))
            {
                reason = "ZIP archive (PK)";
                return true;
            }

            // 7z
            if (data.Length >= 6 && data[0] == 0x37 && data[1] == 0x7A && data[2] == 0xBC && data[3] == 0xAF && data[4] == 0x27 && data[5] == 0x1C)
            {
                reason = "7z archive";
                return true;
            }

            // RAR
            if (data.Length >= 4 && data[0] == 0x52 && data[1] == 0x61 && data[2] == 0x72 && data[3] == 0x21)
            {
                reason = "RAR archive";
                return true;
            }

            // GZip
            if (data.Length >= 2 && data[0] == 0x1F && data[1] == 0x8B)
            {
                reason = "GZip archive";
                return true;
            }

            // XZ
            if (data.Length >= 6 && data[0] == 0xFD && data[1] == 0x37 && data[2] == 0x7A && data[3] == 0x58 && data[4] == 0x5A && data[5] == 0x00)
            {
                reason = "XZ archive";
                return true;
            }

            // BZip2 ("BZh")
            if (data.Length >= 3 && data[0] == 0x42 && data[1] == 0x5A && data[2] == 0x68)
            {
                reason = "BZip2 archive";
                return true;
            }

            // Zstd
            if (data.Length >= 4 && data[0] == 0x28 && data[1] == 0xB5 && data[2] == 0x2F && data[3] == 0xFD)
            {
                reason = "Zstd archive";
                return true;
            }

            // Unix ar / deb ("!<arch>")
            if (data.Length >= 7 && data[0] == 0x21 && data[1] == 0x3C && data[2] == 0x61 && data[3] == 0x72 && data[4] == 0x63 && data[5] == 0x68 && data[6] == 0x3E)
            {
                reason = "ar archive";
                return true;
            }

            // TAR ("ustar" at offset 257)
            if (data.Length >= 262 && data[257] == 0x75 && data[258] == 0x73 && data[259] == 0x74 && data[260] == 0x61 && data[261] == 0x72)
            {
                reason = "TAR archive";
                return true;
            }

            reason = "";
            return false;
        }

        private static bool MatchesDeclaredMediaKind(ModMediaKind kind, byte[] data, bool isComplete, out string error)
        {
            switch (kind)
            {
                case ModMediaKind.Png:
                    if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
                        data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
                    {
                        error = "";
                        return true;
                    }
                    error = "Payload does not start with PNG signature.";
                    return false;

                case ModMediaKind.Jpeg:
                    if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
                    {
                        error = "";
                        return true;
                    }
                    error = "Payload does not start with JPEG signature.";
                    return false;

                case ModMediaKind.Webp:
                    if (data.Length >= 12 &&
                        data[0] == 0x52 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x46 &&
                        data[8] == 0x57 && data[9] == 0x45 && data[10] == 0x42 && data[11] == 0x50)
                    {
                        error = "";
                        return true;
                    }
                    error = "Payload does not start with WebP RIFF signature.";
                    return false;

                case ModMediaKind.OggVorbis:
                    if (data.Length >= 4 && data[0] == 0x4F && data[1] == 0x67 && data[2] == 0x67 && data[3] == 0x53)
                    {
                        error = "";
                        return true;
                    }
                    error = "Payload does not start with OggS signature.";
                    return false;

                case ModMediaKind.Utf8Json:
                    for (int i = 0; i < data.Length; i++)
                    {
                        if (data[i] == 0)
                        {
                            error = "UTF-8 JSON payload contains NUL byte.";
                            return false;
                        }
                    }
                    try
                    {
                        Decoder dec = new UTF8Encoding(false, true).GetDecoder();
                        char[] scratch = new char[256];
                        char firstSignificant = '\0';
                        bool skippedBom = false;
                        int byteOffset = 0;
                        while (byteOffset < data.Length || isComplete)
                        {
                            dec.Convert(data, byteOffset, data.Length - byteOffset, scratch, 0, scratch.Length, isComplete,
                                out int bytesUsed, out int charsUsed, out bool completed);
                            if (firstSignificant == '\0')
                            {
                                for (int ci = 0; ci < charsUsed; ci++)
                                {
                                    char c = scratch[ci];
                                    if (!skippedBom && c == '\uFEFF')
                                    {
                                        skippedBom = true;
                                        continue;
                                    }
                                    skippedBom = true;
                                    if (!char.IsWhiteSpace(c))
                                    {
                                        firstSignificant = c;
                                        break;
                                    }
                                }
                            }
                            byteOffset += bytesUsed;
                            if (completed && byteOffset >= data.Length)
                                break;
                        }
                        if (firstSignificant == '{' || firstSignificant == '[')
                        {
                            error = "";
                            return true;
                        }
                    }
                    catch
                    {
                    }
                    error = "Payload is not valid UTF-8 JSON object/array text.";
                    return false;

                case ModMediaKind.RawNonExec:
                    error = "";
                    return true;

                default:
                    error = "Unsupported media stream kind.";
                    return false;
            }
        }
    }

    public sealed class ModRegistrationRecord
    {
        public string ModGuid = "";
        public string DisplayName = "";
        public string ModVersion = "";
        public uint ModId;
        public ushort SchemaVersion = 1;
        public ModRequirementPolicy Requirement = ModRequirementPolicy.SessionSymmetric;
        public uint ConfigFingerprint;
        public uint PrefabFingerprint;
        public uint Flags;

        public ModRegistrationRecord Clone() => (ModRegistrationRecord)MemberwiseClone();

        internal void Write(NetDataWriter w)
        {
            BubbleWire.PutBoundedString(w, ModIdHasher.SanitizeToken(ModGuid, ModIdHasher.MaxGuidChars), ModIdHasher.MaxGuidChars);
            BubbleWire.PutBoundedString(w, ModIdHasher.SanitizeToken(DisplayName, ModIdHasher.MaxDisplayNameChars), ModIdHasher.MaxDisplayNameChars);
            BubbleWire.PutBoundedString(w, ModIdHasher.SanitizeToken(ModVersion, ModIdHasher.MaxModVersionChars), ModIdHasher.MaxModVersionChars);
            w.Put(ModId);
            w.Put(SchemaVersion);
            w.Put((byte)Requirement);
            w.Put(ConfigFingerprint);
            w.Put(PrefabFingerprint);
            w.Put(Flags);
        }

        internal static ModRegistrationRecord Read(NetDataReader r)
        {
            string guid = BubbleWire.ReadBoundedString(r, ModIdHasher.MaxGuidChars);
            string displayName = BubbleWire.ReadBoundedString(r, ModIdHasher.MaxDisplayNameChars);
            string modVersion = BubbleWire.ReadBoundedString(r, ModIdHasher.MaxModVersionChars);
            if (r.AvailableBytes < 4 + 2 + 1 + 4 + 4 + 4)
                throw new InvalidDataException("Truncated ModRegistrationRecord");
            uint modId = r.GetUInt();
            ushort schema = r.GetUShort();
            byte reqRaw = r.GetByte();
            if (reqRaw > (byte)ModRequirementPolicy.WorldCritical)
                throw new InvalidDataException("Invalid ModRequirementPolicy");
            uint cfgFp = r.GetUInt();
            uint prefabFp = r.GetUInt();
            uint flags = r.GetUInt();

            return new ModRegistrationRecord
            {
                ModGuid = ModIdHasher.SanitizeToken(guid, ModIdHasher.MaxGuidChars),
                DisplayName = ModIdHasher.SanitizeToken(displayName, ModIdHasher.MaxDisplayNameChars),
                ModVersion = ModIdHasher.SanitizeToken(modVersion, ModIdHasher.MaxModVersionChars),
                ModId = modId,
                SchemaVersion = schema,
                Requirement = (ModRequirementPolicy)reqRaw,
                ConfigFingerprint = cfgFp,
                PrefabFingerprint = prefabFp,
                Flags = flags,
            };
        }
    }

    public sealed class NegotiatedModApiEntry
    {
        public uint ModId;
        public ushort SchemaVersion;
        public ModRequirementPolicy Requirement;
        public uint NegotiatedFlags;

        internal void Write(NetDataWriter w)
        {
            w.Put(ModId);
            w.Put(SchemaVersion);
            w.Put((byte)Requirement);
            w.Put(NegotiatedFlags);
        }

        internal static NegotiatedModApiEntry Read(NetDataReader r)
        {
            if (r.AvailableBytes < 4 + 2 + 1 + 4)
                throw new InvalidDataException("Truncated NegotiatedModApiEntry");
            uint modId = r.GetUInt();
            ushort schema = r.GetUShort();
            byte reqRaw = r.GetByte();
            if (reqRaw > (byte)ModRequirementPolicy.WorldCritical)
                throw new InvalidDataException("Invalid NegotiatedModApiEntry requirement");
            uint flags = r.GetUInt();
            return new NegotiatedModApiEntry
            {
                ModId = modId,
                SchemaVersion = schema,
                Requirement = (ModRequirementPolicy)reqRaw,
                NegotiatedFlags = flags,
            };
        }
    }

    public sealed class ModPacketReliableMsg : INetMessage
    {
        public const int MaxPayloadBytes = 16384;
        public const byte FlagIncludeSelf = 1 << 0;
        public const byte FlagRequireSchemaMatch = 1 << 1;

        public ModRoutingTarget RoutingTarget = ModRoutingTarget.ToBubbleMembers;
        public byte Flags = FlagRequireSchemaMatch;
        public uint ModId;
        public ushort MessageId;
        public uint PeerNetId;
        public ushort ScopeRef;
        public uint BubbleEpoch;
        public byte[] Payload = Array.Empty<byte>();

        public MsgType Type => MsgType.ModPacketReliable;

        public void Serialize(NetDataWriter w)
        {
            byte[] payload = Payload ?? Array.Empty<byte>();
            if (payload.Length > MaxPayloadBytes)
                throw new InvalidDataException("ModPacketReliable payload exceeds 16384 bytes");
            w.Put((byte)RoutingTarget);
            w.Put(Flags);
            w.Put(ModId);
            w.Put(MessageId);
            w.Put(PeerNetId);
            w.Put(ScopeRef);
            w.Put(BubbleEpoch);
            w.Put((ushort)payload.Length);
            if (payload.Length > 0) w.Put(payload);
        }

        public void Deserialize(NetDataReader r)
        {
            if (r.AvailableBytes < 1 + 1 + 4 + 2 + 4 + 2 + 4 + 2)
                throw new InvalidDataException("Truncated ModPacketReliable header");
            byte routingRaw = r.GetByte();
            if (routingRaw > (byte)ModRoutingTarget.ToBoatSimulators)
                throw new InvalidDataException("Invalid ModPacketReliable routing target");
            RoutingTarget = (ModRoutingTarget)routingRaw;
            Flags = r.GetByte();
            ModId = r.GetUInt();
            MessageId = r.GetUShort();
            PeerNetId = r.GetUInt();
            ScopeRef = r.GetUShort();
            BubbleEpoch = r.GetUInt();
            ushort len = r.GetUShort();
            if (len > MaxPayloadBytes || len > r.AvailableBytes)
                throw new InvalidDataException("Invalid ModPacketReliable payload length");
            Payload = len == 0 ? Array.Empty<byte>() : new byte[len];
            if (len > 0) r.GetBytes(Payload, len);
        }
    }

    public sealed class ModPacketUnreliableMsg : INetMessage
    {
        public const int MaxPayloadBytes = 900;
        public const int MaxProximityMeters = 4000;
        public const byte FlagHasProximityRange = 1 << 0;
        public const byte FlagIncludeSelf = 1 << 1;
        public const byte FlagRequireSchemaMatch = 1 << 2;

        public ModRoutingTarget RoutingTarget = ModRoutingTarget.ToBubbleMembers;
        public byte Flags = FlagRequireSchemaMatch;
        public uint ModId;
        public ushort MessageId;
        public uint PeerNetId;
        public uint ServerTick;
        public ushort BoatOrRangeRef;
        public ushort ProximityMeters;
        public byte[] Payload = Array.Empty<byte>();

        public MsgType Type => MsgType.ModPacketUnreliable;

        public void Serialize(NetDataWriter w)
        {
            byte[] payload = Payload ?? Array.Empty<byte>();
            if (payload.Length > MaxPayloadBytes)
                throw new InvalidDataException("ModPacketUnreliable payload exceeds 900 bytes");
            w.Put((byte)RoutingTarget);
            w.Put(Flags);
            w.Put(ModId);
            w.Put(MessageId);
            w.Put(PeerNetId);
            w.Put(ServerTick);
            w.Put(BoatOrRangeRef);
            if ((Flags & FlagHasProximityRange) != 0)
            {
                if (ProximityMeters == 0 || ProximityMeters > MaxProximityMeters)
                    throw new InvalidDataException("ModPacketUnreliable proximity range must be 1..4000 m");
                w.Put(ProximityMeters);
            }
            w.Put((ushort)payload.Length);
            if (payload.Length > 0) w.Put(payload);
        }

        public void Deserialize(NetDataReader r)
        {
            if (r.AvailableBytes < 1 + 1 + 4 + 2 + 4 + 4 + 2 + 2)
                throw new InvalidDataException("Truncated ModPacketUnreliable header");
            byte routingRaw = r.GetByte();
            if (routingRaw > (byte)ModRoutingTarget.ToNearbyPeers)
                throw new InvalidDataException("Invalid ModPacketUnreliable routing target");
            RoutingTarget = (ModRoutingTarget)routingRaw;
            Flags = r.GetByte();
            ModId = r.GetUInt();
            MessageId = r.GetUShort();
            PeerNetId = r.GetUInt();
            ServerTick = r.GetUInt();
            BoatOrRangeRef = r.GetUShort();
            if ((Flags & FlagHasProximityRange) != 0)
            {
                if (r.AvailableBytes < 4)
                    throw new InvalidDataException("Truncated ModPacketUnreliable proximity range");
                ProximityMeters = r.GetUShort();
                if (ProximityMeters == 0 || ProximityMeters > MaxProximityMeters)
                    throw new InvalidDataException("Invalid ModPacketUnreliable proximity range");
            }
            else
            {
                ProximityMeters = 0;
            }
            if (r.AvailableBytes < 2)
                throw new InvalidDataException("Truncated ModPacketUnreliable length");
            ushort len = r.GetUShort();
            if (len > MaxPayloadBytes || len > r.AvailableBytes)
                throw new InvalidDataException("Invalid ModPacketUnreliable payload length");
            Payload = len == 0 ? Array.Empty<byte>() : new byte[len];
            if (len > 0) r.GetBytes(Payload, len);
        }
    }

    public sealed class ModStateWriteOp
    {
        public const int MaxValueBytes = 8192;

        public ModStateScope Scope;
        public ModStateOpFlags OpFlags = ModStateOpFlags.Persistent;
        public ModVisibility Visibility = ModVisibility.Public;
        public ModWritePolicy WritePolicy = ModWritePolicy.BubbleLeaderOnly;
        public ushort KeyId;
        public Guid EntityGuid;
        public uint EntityUInt;
        public string EntitySceneKey = "";
        public uint ExpectedRevision;
        public byte[] Value = Array.Empty<byte>();

        internal void Write(NetDataWriter w)
        {
            byte[] val = Value ?? Array.Empty<byte>();
            if (val.Length > MaxValueBytes)
                throw new InvalidDataException("ModState value exceeds 8192 bytes");
            w.Put((byte)Scope);
            w.Put((byte)OpFlags);
            w.Put((byte)Visibility);
            w.Put((byte)WritePolicy);
            w.Put(KeyId);
            BubbleWire.PutGuid(w, EntityGuid);
            w.Put(EntityUInt);
            string sceneKey = Scope == ModStateScope.Scene ? ModIdHasher.SanitizeSceneKey(EntitySceneKey) : "";
            BubbleWire.PutBoundedString(w, sceneKey, ModIdHasher.MaxSceneKeyChars);
            w.Put(ExpectedRevision);
            w.Put(val.Length);
            if (val.Length > 0) w.Put(val);
        }

        internal static ModStateWriteOp Read(NetDataReader r)
        {
            if (r.AvailableBytes < 4 + 2 + 16 + 4 + 2 + 4 + 4)
                throw new InvalidDataException("Truncated ModStateWriteOp");
            byte scopeRaw = r.GetByte();
            if (scopeRaw > (byte)ModStateScope.Scene)
                throw new InvalidDataException("Invalid ModStateScope");
            byte flagsRaw = r.GetByte();
            byte visRaw = r.GetByte();
            if (visRaw > (byte)ModVisibility.BubbleOnly)
                throw new InvalidDataException("Invalid ModVisibility");
            byte polRaw = r.GetByte();
            if (polRaw > (byte)ModWritePolicy.ScopeAuthorityOnly)
                throw new InvalidDataException("Invalid ModWritePolicy");
            ushort keyId = r.GetUShort();
            Guid entityGuid = BubbleWire.ReadGuid(r);
            uint entityUInt = r.GetUInt();
            string sceneKey = BubbleWire.ReadBoundedString(r, ModIdHasher.MaxSceneKeyChars);
            if (r.AvailableBytes < 8)
                throw new InvalidDataException("Truncated ModStateWriteOp revision/value");
            uint expectedRev = r.GetUInt();
            byte[] value = BubbleWire.ReadBytesInt(r, MaxValueBytes);

            return new ModStateWriteOp
            {
                Scope = (ModStateScope)scopeRaw,
                OpFlags = (ModStateOpFlags)flagsRaw,
                Visibility = (ModVisibility)visRaw,
                WritePolicy = (ModWritePolicy)polRaw,
                KeyId = keyId,
                EntityGuid = entityGuid,
                EntityUInt = entityUInt,
                EntitySceneKey = (ModStateScope)scopeRaw == ModStateScope.Scene ? ModIdHasher.SanitizeSceneKey(sceneKey) : "",
                ExpectedRevision = expectedRev,
                Value = value,
            };
        }
    }

    public sealed class ModStateWriteMsg : INetMessage
    {
        public const int MaxOpsPerWrite = 16;

        public Guid ClientRequestGuid;
        public ModStateWriteMode WriteMode = ModStateWriteMode.UpsertImmediate;
        public uint ModId;
        public uint BubbleEpoch;
        public ModStateWriteOp[] Ops = Array.Empty<ModStateWriteOp>();

        public MsgType Type => MsgType.ModStateWrite;

        public void Serialize(NetDataWriter w)
        {
            ModStateWriteOp[] ops = Ops ?? Array.Empty<ModStateWriteOp>();
            if (ops.Length > MaxOpsPerWrite)
                throw new InvalidDataException("ModStateWrite exceeds 16 ops");
            BubbleWire.PutGuid(w, ClientRequestGuid);
            w.Put((byte)WriteMode);
            w.Put(ModId);
            w.Put(BubbleEpoch);
            w.Put((ushort)ops.Length);
            for (int i = 0; i < ops.Length; i++)
                (ops[i] ?? new ModStateWriteOp()).Write(w);
        }

        public void Deserialize(NetDataReader r)
        {
            if (r.AvailableBytes < 16 + 1 + 4 + 4 + 2)
                throw new InvalidDataException("Truncated ModStateWriteMsg");
            ClientRequestGuid = BubbleWire.ReadGuid(r);
            byte modeRaw = r.GetByte();
            if (modeRaw > (byte)ModStateWriteMode.DurableWalTransaction)
                throw new InvalidDataException("Invalid ModStateWriteMode");
            WriteMode = (ModStateWriteMode)modeRaw;
            ModId = r.GetUInt();
            BubbleEpoch = r.GetUInt();
            int count = BubbleWire.ReadCheckedCount(r, MaxOpsPerWrite, 34);
            Ops = count == 0 ? Array.Empty<ModStateWriteOp>() : new ModStateWriteOp[count];
            for (int i = 0; i < count; i++)
                Ops[i] = ModStateWriteOp.Read(r);
        }
    }

    public sealed class ModStateDeltaEntry
    {
        public uint ModId;
        public ModStateScope Scope;
        public ModStateDeltaFlags DeltaFlags = ModStateDeltaFlags.Persistent;
        public ModVisibility Visibility = ModVisibility.Public;
        public ModWritePolicy WritePolicy = ModWritePolicy.BubbleLeaderOnly;
        public ushort KeyId;
        public Guid EntityGuid;
        public uint EntityUInt;
        public string EntitySceneKey = "";
        public uint Revision;
        public byte[] Value = Array.Empty<byte>();

        // Sender-only metadata: select recipients before serializing, including for a deleted row.
        internal ushort SourceSchema;
        internal ModStateDeltaEntry Clone() => (ModStateDeltaEntry)MemberwiseClone();

        public int EstimateWireBytes()
        {
            string sceneKey = Scope == ModStateScope.Scene ? ModIdHasher.SanitizeSceneKey(EntitySceneKey) : "";
            int sceneUtf8Bytes = string.IsNullOrEmpty(sceneKey) ? 0 : Encoding.UTF8.GetByteCount(sceneKey);
            return 4 + 4 + 2 + 16 + 4 + 2 + sceneUtf8Bytes + 4 + 4 + (Value?.Length ?? 0);
        }

        internal void Write(NetDataWriter w, bool includeModId)
        {
            byte[] val = Value ?? Array.Empty<byte>();
            if (val.Length > ModStateWriteOp.MaxValueBytes)
                throw new InvalidDataException("ModStateDelta value exceeds 8192 bytes");
            if (includeModId) w.Put(ModId);
            w.Put((byte)Scope);
            w.Put((byte)DeltaFlags);
            w.Put((byte)Visibility);
            w.Put((byte)WritePolicy);
            w.Put(KeyId);
            BubbleWire.PutGuid(w, EntityGuid);
            w.Put(EntityUInt);
            string sceneKey = Scope == ModStateScope.Scene ? ModIdHasher.SanitizeSceneKey(EntitySceneKey) : "";
            BubbleWire.PutBoundedString(w, sceneKey, ModIdHasher.MaxSceneKeyChars);
            w.Put(Revision);
            w.Put(val.Length);
            if (val.Length > 0) w.Put(val);
        }

        internal static ModStateDeltaEntry Read(NetDataReader r, uint defaultModId, bool includeModId)
        {
            uint modId = defaultModId;
            if (includeModId)
            {
                if (r.AvailableBytes < 4)
                    throw new InvalidDataException("Truncated ModStateDeltaEntry ModId");
                modId = r.GetUInt();
            }
            if (r.AvailableBytes < 4 + 2 + 16 + 4 + 2 + 4 + 4)
                throw new InvalidDataException("Truncated ModStateDeltaEntry");
            byte scopeRaw = r.GetByte();
            if (scopeRaw > (byte)ModStateScope.Scene)
                throw new InvalidDataException("Invalid ModStateScope");
            byte deltaRaw = r.GetByte();
            byte visRaw = r.GetByte();
            if (visRaw > (byte)ModVisibility.BubbleOnly)
                throw new InvalidDataException("Invalid ModVisibility");
            byte polRaw = r.GetByte();
            if (polRaw > (byte)ModWritePolicy.ScopeAuthorityOnly)
                throw new InvalidDataException("Invalid ModWritePolicy");
            ushort keyId = r.GetUShort();
            Guid entityGuid = BubbleWire.ReadGuid(r);
            uint entityUInt = r.GetUInt();
            string sceneKey = BubbleWire.ReadBoundedString(r, ModIdHasher.MaxSceneKeyChars);
            if (r.AvailableBytes < 8)
                throw new InvalidDataException("Truncated ModStateDeltaEntry rev/value");
            uint revision = r.GetUInt();
            byte[] value = BubbleWire.ReadBytesInt(r, ModStateWriteOp.MaxValueBytes);

            return new ModStateDeltaEntry
            {
                ModId = modId,
                Scope = (ModStateScope)scopeRaw,
                DeltaFlags = (ModStateDeltaFlags)deltaRaw,
                Visibility = (ModVisibility)visRaw,
                WritePolicy = (ModWritePolicy)polRaw,
                KeyId = keyId,
                EntityGuid = entityGuid,
                EntityUInt = entityUInt,
                EntitySceneKey = (ModStateScope)scopeRaw == ModStateScope.Scene ? ModIdHasher.SanitizeSceneKey(sceneKey) : "",
                Revision = revision,
                Value = value,
            };
        }
    }

    public sealed class ModStateDeltaMsg : INetMessage
    {
        public const int MaxEntries = 32;
        public const int MaxTotalBytes = 32768;

        public uint ModId;
        public uint SourceNetId;
        public ModStateDeltaEntry[] Entries = Array.Empty<ModStateDeltaEntry>();

        public MsgType Type => MsgType.ModStateDelta;

        public void Serialize(NetDataWriter w)
        {
            ModStateDeltaEntry[] entries = Entries ?? Array.Empty<ModStateDeltaEntry>();
            if (entries.Length > MaxEntries)
                throw new InvalidDataException("ModStateDelta exceeds 32 entries");
            int startLen = w.Length;
            w.Put(ModId);
            w.Put(SourceNetId);
            w.Put((ushort)entries.Length);
            for (int i = 0; i < entries.Length; i++)
                (entries[i] ?? new ModStateDeltaEntry()).Write(w, includeModId: false);
            if (w.Length - startLen > MaxTotalBytes)
                throw new InvalidDataException("ModStateDelta packet exceeds 32768 bytes");
        }

        public void Deserialize(NetDataReader r)
        {
            if (r.AvailableBytes < 4 + 4 + 2)
                throw new InvalidDataException("Truncated ModStateDeltaMsg");
            ModId = r.GetUInt();
            SourceNetId = r.GetUInt();
            int count = BubbleWire.ReadCheckedCount(r, MaxEntries, 36);
            Entries = count == 0 ? Array.Empty<ModStateDeltaEntry>() : new ModStateDeltaEntry[count];
            for (int i = 0; i < count; i++)
                Entries[i] = ModStateDeltaEntry.Read(r, ModId, includeModId: false);
        }
    }

    public sealed class ModStateBaselineMsg : INetMessage
    {
        public const int MaxEntries = 256;
        public const int MaxTotalBytes = 32768;

        public ModBaselineReason Reason = ModBaselineReason.WorldJoin;
        public uint BaselineId;
        public uint BatchIndex;
        public uint BatchCount = 1;
        public double ElapsedGameHours;
        public double ElapsedRealSeconds;
        public ModStateDeltaEntry[] Entries = Array.Empty<ModStateDeltaEntry>();

        public MsgType Type => MsgType.ModStateBaseline;

        public void Serialize(NetDataWriter w)
        {
            ModStateDeltaEntry[] entries = Entries ?? Array.Empty<ModStateDeltaEntry>();
            if (BatchCount == 0 || BatchIndex >= BatchCount || entries.Length > MaxEntries)
                throw new InvalidDataException("Invalid ModStateBaseline batch header");
            int startLen = w.Length;
            w.Put((byte)Reason);
            w.Put(BaselineId);
            w.Put(BatchIndex);
            w.Put(BatchCount);
            w.Put(ElapsedGameHours);
            w.Put(ElapsedRealSeconds);
            w.Put((ushort)entries.Length);
            for (int i = 0; i < entries.Length; i++)
                (entries[i] ?? new ModStateDeltaEntry()).Write(w, includeModId: true);
            if (w.Length - startLen > MaxTotalBytes)
                throw new InvalidDataException("ModStateBaseline batch exceeds 32768 bytes");
        }

        public void Deserialize(NetDataReader r)
        {
            if (r.AvailableBytes < 1 + 4 + 4 + 4 + 8 + 8 + 2)
                throw new InvalidDataException("Truncated ModStateBaselineMsg");
            byte reasonRaw = r.GetByte();
            if (reasonRaw > (byte)ModBaselineReason.ManualResync)
                throw new InvalidDataException("Invalid ModBaselineReason");
            Reason = (ModBaselineReason)reasonRaw;
            BaselineId = r.GetUInt();
            BatchIndex = r.GetUInt();
            BatchCount = r.GetUInt();
            if (BatchCount == 0 || BatchIndex >= BatchCount)
                throw new InvalidDataException("Invalid ModStateBaseline batch indices");
            ElapsedGameHours = r.GetDouble();
            ElapsedRealSeconds = r.GetDouble();
            if (double.IsNaN(ElapsedGameHours) || double.IsInfinity(ElapsedGameHours) || ElapsedGameHours < 0.0 ||
                double.IsNaN(ElapsedRealSeconds) || double.IsInfinity(ElapsedRealSeconds) || ElapsedRealSeconds < 0.0)
                throw new InvalidDataException("Invalid ModStateBaseline elapsed times");
            int count = BubbleWire.ReadCheckedCount(r, MaxEntries, 40);
            Entries = count == 0 ? Array.Empty<ModStateDeltaEntry>() : new ModStateDeltaEntry[count];
            for (int i = 0; i < count; i++)
                Entries[i] = ModStateDeltaEntry.Read(r, 0u, includeModId: true);
        }
    }

    public sealed class ModStreamChunkMsg : INetMessage
    {
        public uint ModId;
        public uint StreamId;
        public uint PeerNetId;
        public ModStreamStage Stage = ModStreamStage.Abort;
        public ModMediaKind MediaKind = ModMediaKind.Png;
        public uint TotalBytes;
        public ushort ChunkIndex;
        public byte[] HeaderSha256 = Array.Empty<byte>();
        public byte[] Data = Array.Empty<byte>();

        public MsgType Type => MsgType.ModStreamChunk;

        public void Serialize(NetDataWriter w)
        {
            byte[] sha = HeaderSha256 ?? Array.Empty<byte>();
            byte[] data = Data ?? Array.Empty<byte>();
            if (Stage == ModStreamStage.Begin && sha.Length != 32)
                throw new InvalidDataException("ModStreamChunk Begin requires 32-byte SHA-256");
            if (Stage != ModStreamStage.Begin && sha.Length != 0 && sha.Length != 32)
                throw new InvalidDataException("ModStreamChunk SHA-256 length must be 0 or 32");
            if (data.Length > ModStreamInspector.MaxStreamChunkBytes)
                throw new InvalidDataException("ModStreamChunk Data exceeds 8192 bytes");

            w.Put(ModId);
            w.Put(StreamId);
            w.Put(PeerNetId);
            w.Put((byte)Stage);
            w.Put((byte)MediaKind);
            w.Put(TotalBytes);
            w.Put(ChunkIndex);
            byte[] wireSha = Stage == ModStreamStage.Begin ? sha : Array.Empty<byte>();
            BubbleWire.PutBytesInt(w, wireSha, 32);
            BubbleWire.PutBytesInt(w, data, ModStreamInspector.MaxStreamChunkBytes);
        }

        public void Deserialize(NetDataReader r)
        {
            if (r.AvailableBytes < 4 + 4 + 4 + 1 + 1 + 4 + 2 + 4 + 4)
                throw new InvalidDataException("Truncated ModStreamChunkMsg");
            ModId = r.GetUInt();
            StreamId = r.GetUInt();
            PeerNetId = r.GetUInt();
            byte stageRaw = r.GetByte();
            if (stageRaw < (byte)ModStreamStage.Begin || stageRaw > (byte)ModStreamStage.CreditAck)
                throw new InvalidDataException("Invalid ModStreamStage");
            Stage = (ModStreamStage)stageRaw;
            byte kindRaw = r.GetByte();
            if (kindRaw < (byte)ModMediaKind.Png || kindRaw > (byte)ModMediaKind.RawNonExec)
                throw new InvalidDataException("Invalid ModMediaKind");
            MediaKind = (ModMediaKind)kindRaw;
            TotalBytes = r.GetUInt();
            ChunkIndex = r.GetUShort();
            HeaderSha256 = BubbleWire.ReadBytesInt(r, 32);
            Data = BubbleWire.ReadBytesInt(r, ModStreamInspector.MaxStreamChunkBytes);

            if (Stage == ModStreamStage.Begin)
            {
                if (HeaderSha256.Length != 32 || ChunkIndex != 0)
                    throw new InvalidDataException("Invalid ModStreamChunk Begin frame");
                if (!ModStreamInspector.ValidateBeginPayload(MediaKind, Data, TotalBytes, HeaderSha256, out string err))
                    throw new InvalidDataException(err);
            }
            else
            {
                if (HeaderSha256.Length != 0)
                    throw new InvalidDataException("Non-Begin ModStreamChunk frame must not carry SHA-256 header");
                if (Stage == ModStreamStage.Data)
                {
                    if (ChunkIndex >= ModStreamInspector.MaxStreamChunks || TotalBytes == 0 || TotalBytes > ModStreamInspector.MaxStreamTotalBytes || Data.Length == 0)
                        throw new InvalidDataException("Invalid ModStreamChunk Data frame");
                }
                else if (Data.Length != 0)
                {
                    throw new InvalidDataException("ModStreamChunk control frame must not carry payload bytes");
                }
            }
        }
    }
}
