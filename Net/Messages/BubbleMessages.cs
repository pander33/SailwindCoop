using System;
using System.Collections.Generic;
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
        TradeBookQuotes = 1u << 3,
        HorizonVisual = 1u << 5,
        CrestVisualPrewarm = 1u << 6,
        CrestAtomicFollowerClock = 1u << 13,
        AuthoritativeCargoTrade = 1u << 4,
        WorldContent = 1u << 7,
        CargoPriceGrid = 1u << 8,
        VerifiedCargoCondition = 1u << 9,
        NoMissionDeadline = 1u << 10,
        ExactMoneyOffers = 1u << 11,
        EconomyNativeQuotes124 = 1u << 12,
        AtomicCargoCredit = 1u << 14,
        StampedNpcBoats = 1u << 15,
        CargoStorageAge = 1u << 16,
        AuthoritativeCargoCarrierFees = 1u << 17,
        VanillaShelfReservations = 1u << 30,
        EoMarketSettings = 1u << 18,
        VanillaExchange = 1u << 21,
        DeckHandoverFence = 1u << 19,
        CharacterOnDisconnect = 1u << 20,
        BubbleModProducers = 1u << 22,
        PreparedMissionDelivery = 1u << 23,
        CrewPreparedMissionDelivery = 1u << 24,
        PreparedMissionReputationFence = 1u << 25,
        VanillaWarehouseStockFence = 1u << 26,
        ReleasedMissionDelivery = 1u << 27,
        BoundMissionCargo = 1u << 28,
        VanillaWarehouseCheckout = 1u << 29,
        ScopedAuthorityV1 = 1u << 31,
    }

    [Flags]
    public enum HelloExtClientFeatures : uint
    {
        None = 0,
        CargoStorageAge = 1u << 0,
        AuthoritativeCargoCarrierFees = 1u << 1,
        VanillaShelfReservations = 1u << 13,
        CrestAtomicFollowerClock = 1u << 17,
        NativeLampSocketsV1 = 1u << 18,
        NativeWallsV1 = 1u << 21,
        HandTransfersV1 = 1u << 22,
        EoMarketSettings = 1u << 2,
        DeckHandoverFence = 1u << 3,
        VanillaExchange = 1u << 6,
        CreditNativeMissionFence = 1u << 4,
        BubbleModProducers = 1u << 5,
        PreparedMissionDelivery = 1u << 7,
        CrewPreparedMissionDelivery = 1u << 8,
        PreparedMissionReputationFence = 1u << 9,
        ReleasedMissionDelivery = 1u << 10,
        BoundMissionCargo = 1u << 11,
        VanillaWarehouseCheckout = 1u << 12,
        ExactMoneyOffers = 1u << 16,
        ScopedAuthorityV1 = 1u << 14,
        MissionPortPolicy = 1u << 19,
        NativeShelfCheckoutV1 = 1u << 20,
        NativeRescueV2 = 1u << 15,
        CanonicalMissionAcceptV1 = 1u << 23,
        AtomicNativeShipyardV1 = 1u << 24,
        AtomicStarterSetV1 = 1u << 25,
        NativeOnsenPurchaseV1 = 1u << 26,
        PreparedMissionHistory = 1u << 27,
        ScopedItemStreamsV1 = 1u << 30,
        DedicatedCaulkV1 = 1u << 28,
        NativeConsumptionV1 = 1u << 29,
        AtomicNativeWaterV1 = 1u << 31,
    }

    public sealed class HelloExtMsg : INetMessage
    {
        // Two string lengths and a feature mask are the minimum possible row.
        public const int MaxCapabilities = BubbleWire.MaxEnvelopeBytes / (2 * sizeof(ushort) + sizeof(ulong));
        public const int MaxPasscodeBytes = 2048;
        public const int MaxSteamTicketBytes = 2048;
        internal bool DeckCharts, CompleteNativeConsumption, NativeWaterReceiptV3;
        internal bool WorldContentScrollPresentation;
        internal bool StampedBoatState;
        private const uint BoatRouteTag = 0x31525342u; // BSR1, only after challenge capability 26.
        internal bool AdminWorkbenchV1, AdminQuarantineV1;
        private const uint AdminQuarantineProofTag=0x31515741u; // AWQ1 includes AWB1; one tail word per profile.
        private const uint AdminWorkbenchProofTag = 0x31425741u; // AWB1; echo only after a CAP1/27 challenge.
        // A transport capability, not a mod: a challenge with this otherwise unused bit
        // permits the final login to echo LJB1. Unmodified peers keep their original bytes.
        internal const ulong LargeWorldOffer = 1UL << 58;
        // Transport offer only in Mode 0. No mod requirement or CAP1 count expansion.
        internal const ulong AtomicMissionOfficeOffer = 1UL << 61;
        // Transport-only offer in the existing acknowledgement mask, not a mod bit or
        // a CAP1 entry (the legacy count is already saturated). Older peers ignore it.
        internal const ulong LegacyRefitReceiptOffer = 1UL << 62;
        internal static bool HasLegacyRefitReceipts(ulong features) => (features & LegacyRefitReceiptOffer)!=0;
        private const uint LargeWorldTag = 0x31424a4cu; // LJB1, negotiated JBOT item count.
        internal bool LargeWorldBootstrap;
        private const uint ScrollPresentationTag = 0x31505357u; // WSP1; echo only after a CAP1/25 challenge.
        private bool IsWorldContentProof => (RequestedMode & (1 | ModeFlagWorldContent)) == (1 | ModeFlagWorldContent) &&
            CoreFeatures != HelloExtClientFeatures.None;
        internal bool RequestsWorldContentScrollPresentation => IsWorldContentProof && WorldContentScrollPresentation;
        internal NativeDomainContract NativeDomains;
        private const uint NativeDomainsTag = 0x3150434e; // NCP1, negotiated after CAP1/24.
        private const uint DeckChartsTag = 0x31544344;
        private const uint CompleteNativeConsumptionTag = 0x33434e43; // CNC3: private durable mushroom progress
        private const uint NativeWaterReceiptV3Tag = 0x3352574e; // NWR3: ordered pour, custody and acknowledgement
        public const int MaxClientModApis = 64;
        public const byte ModeFlagModCheck = 0x02;
        public const byte ModeFlagHorizonVisual = 0x08;
        public const byte ModeFlagCrestVisual = 0x10;
        public const byte ModeFlagCargoTrade = 0x04;
        public const byte ModeFlagWorldContent = 0x20;
        public const byte ModeFlagCargoPriceGrid = 0x40;
        public const byte ModeFlagStampedNpcBoats = 0x80;

        public int ProtocolVersion;
        public byte RequestedMode;
        public string WorldId = "";
        public string PlayerName = "";
        public string Avatar = "";
        public byte[] IdentityPubKey = Array.Empty<byte>();
        public byte[] AuthSignature = Array.Empty<byte>();
        // Reserved for challenge-bound evidence delivered by a vetted provider.
        // The stock UDP client sends no Steam credential here.
        public byte[] SteamTicketOpt = Array.Empty<byte>();
        public string Passcode = "";
        public string CachedTemplateSha256 = "";
        public ModCapabilityEntry[] Capabilities = Array.Empty<ModCapabilityEntry>();
        public string GameBuild = "";
        public ModRegistrationRecord[] ClientModApis = Array.Empty<ModRegistrationRecord>();
        public bool SupportsInteractiveSpawn;
        public string CargoProviderAssembly = "", CargoProviderSettings = "";
        private const uint ClientFeaturesTag = 0x31464353u; // SCF1
        public HelloExtClientFeatures CoreFeatures;
        public string EoMarketSettings = "";
        public string CarrierGameAssembly = "", CarrierEoAssembly = "", CarrierEoSettings = "";
        public string NativeRescueGameAssembly = "", NativeRescueSceneDigest = "";
        public string NativeOnsenGameAssembly = "", NativeOnsenSceneDigest = "";
        public string NativeCaulkCatalogDigest = "";
        public ClientPrefabGroup[] ClientPrefabGroups = Array.Empty<ClientPrefabGroup>();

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
            BubbleWire.PutBytesInt(w, SteamTicketOpt, MaxSteamTicketBytes);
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
            w.Put(SupportsInteractiveSpawn);
            if (ProtocolVersion >= 162 && RequestedMode != 0) PrefabInventoryWire.Write(w, ClientPrefabGroups);
            // Keep the mode-zero probe readable by older Dedicated servers so
            // both directions can report a version mismatch before authentication.
            if (ProtocolVersion >= Protocol.DedicatedFieldsVersion && RequestedMode != 0)
                BubbleWire.PutBytesInt(w, System.Text.Encoding.UTF8.GetBytes(Passcode ?? ""), MaxPasscodeBytes);
            if ((RequestedMode & ModeFlagCargoPriceGrid) != 0)
            {
                BubbleWire.PutBoundedString(w, CargoProviderAssembly, 64);
                BubbleWire.PutBoundedString(w, CargoProviderSettings, 64);
            }
            // Only negotiated after the server's mode-zero challenge. Old
            // servers still get the exact pre-extension message shape.
            if (RequestedMode != 0 && CoreFeatures != HelloExtClientFeatures.None)
            {
                w.Put(ClientFeaturesTag); w.Put((uint)CoreFeatures);
                if ((CoreFeatures & HelloExtClientFeatures.AuthoritativeCargoCarrierFees) != 0)
                {
                    BubbleWire.PutBoundedString(w, CarrierGameAssembly, 64);
                    BubbleWire.PutBoundedString(w, CarrierEoAssembly, 64);
                    BubbleWire.PutBoundedString(w, CarrierEoSettings, 64);
                }
                if ((CoreFeatures & HelloExtClientFeatures.EoMarketSettings) != 0)
                    BubbleWire.PutBoundedString(w, EoMarketSettings, 64);
                if ((CoreFeatures & HelloExtClientFeatures.NativeRescueV2) != 0)
                {
                    BubbleWire.PutBoundedString(w, NativeRescueGameAssembly, 64);
                    BubbleWire.PutBoundedString(w, NativeRescueSceneDigest, 64);
                }
                if ((CoreFeatures & HelloExtClientFeatures.NativeOnsenPurchaseV1) != 0)
                {
                    BubbleWire.PutBoundedString(w, NativeOnsenGameAssembly, 64);
                    BubbleWire.PutBoundedString(w, NativeOnsenSceneDigest, 64);
                }
                if ((CoreFeatures & HelloExtClientFeatures.DedicatedCaulkV1) != 0)
                    BubbleWire.PutBoundedString(w, NativeCaulkCatalogDigest, 64);
                if (DeckCharts) w.Put(DeckChartsTag);
                if (CompleteNativeConsumption) w.Put(CompleteNativeConsumptionTag);
                // Offer this only after a matching mode-zero acknowledgement;
                // legacy clients and unqualified profiles keep their original bytes.
                if (NativeWaterReceiptV3 && (CoreFeatures & HelloExtClientFeatures.AtomicNativeWaterV1) != 0)
                    w.Put(NativeWaterReceiptV3Tag);
                if (NativeDomains != NativeDomainContract.None)
                {
                    if ((NativeDomains & ~NativeDomainContract.All) != 0) throw new InvalidDataException("Unknown native contract.");
                    w.Put(NativeDomainsTag); w.Put((byte)NativeDomains);
                }
                if (StampedBoatState) w.Put(BoatRouteTag);
                if (RequestsWorldContentScrollPresentation) w.Put(ScrollPresentationTag);
                if ((RequestedMode & 1) != 0 && LargeWorldBootstrap) w.Put(LargeWorldTag);
                if (AdminWorkbenchV1) w.Put(AdminQuarantineV1 ? AdminQuarantineProofTag : AdminWorkbenchProofTag);
            }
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
            SteamTicketOpt = BubbleWire.ReadBytesInt(r, MaxSteamTicketBytes);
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
            SupportsInteractiveSpawn = r.GetBool();
            ClientPrefabGroups = ProtocolVersion >= 162 && RequestedMode != 0
                ? PrefabInventoryWire.Read(r) : Array.Empty<ClientPrefabGroup>();
            Passcode = ProtocolVersion >= Protocol.DedicatedFieldsVersion && RequestedMode != 0
                ? System.Text.Encoding.UTF8.GetString(BubbleWire.ReadBytesInt(r, MaxPasscodeBytes))
                : "";
            if ((RequestedMode & ModeFlagCargoPriceGrid) != 0)
            {
                CargoProviderAssembly = BubbleWire.ReadBoundedString(r, 64);
                CargoProviderSettings = BubbleWire.ReadBoundedString(r, 64);
            }
            EoMarketSettings = "";
            NativeRescueGameAssembly = NativeRescueSceneDigest = NativeOnsenGameAssembly = NativeOnsenSceneDigest = "";
            LargeWorldBootstrap = AdminQuarantineV1 = AdminWorkbenchV1 = StampedBoatState = WorldContentScrollPresentation = DeckCharts = CompleteNativeConsumption = NativeWaterReceiptV3 = false;
            NativeDomains = NativeDomainContract.None;
            NativeCaulkCatalogDigest = "";
            CoreFeatures = HelloExtClientFeatures.None;
            if (r.AvailableBytes != 0)
            {
                if (RequestedMode == 0 || r.AvailableBytes < 8 || r.GetUInt() != ClientFeaturesTag)
                    throw new InvalidDataException("Invalid core client capability extension.");
                CoreFeatures = (HelloExtClientFeatures)r.GetUInt();
                if ((CoreFeatures & HelloExtClientFeatures.AuthoritativeCargoCarrierFees) != 0)
                {
                    CarrierGameAssembly = BubbleWire.ReadBoundedString(r, 64);
                    CarrierEoAssembly = BubbleWire.ReadBoundedString(r, 64);
                    CarrierEoSettings = BubbleWire.ReadBoundedString(r, 64);
                }
                if ((CoreFeatures & HelloExtClientFeatures.EoMarketSettings) != 0)
                    EoMarketSettings = BubbleWire.ReadBoundedString(r, 64);
                if ((CoreFeatures & HelloExtClientFeatures.NativeRescueV2) != 0)
                {
                    NativeRescueGameAssembly = BubbleWire.ReadBoundedString(r, 64);
                    NativeRescueSceneDigest = BubbleWire.ReadBoundedString(r, 64);
                }
                if ((CoreFeatures & HelloExtClientFeatures.NativeOnsenPurchaseV1) != 0)
                {
                    NativeOnsenGameAssembly = BubbleWire.ReadBoundedString(r, 64);
                    NativeOnsenSceneDigest = BubbleWire.ReadBoundedString(r, 64);
                }
                if ((CoreFeatures & HelloExtClientFeatures.DedicatedCaulkV1) != 0 && r.AvailableBytes != 0)
                    NativeCaulkCatalogDigest = BubbleWire.ReadBoundedString(r, 64);
                if (r.AvailableBytes >= sizeof(uint) && r.PeekUInt() == DeckChartsTag)
                    DeckCharts = r.GetUInt() == DeckChartsTag;
                if (r.AvailableBytes >= sizeof(uint) && (r.PeekUInt() == CompleteNativeConsumptionTag || r.PeekUInt() == 0x31434e43 || r.PeekUInt() == 0x32434e43))
                    // Consume retired CNC1/CNC2 only to return an explicit version rejection, never as support.
                    CompleteNativeConsumption = r.GetUInt() == CompleteNativeConsumptionTag;
                if ((CoreFeatures & HelloExtClientFeatures.AtomicNativeWaterV1) != 0 &&
                    r.AvailableBytes >= sizeof(uint) && r.PeekUInt() == NativeWaterReceiptV3Tag)
                    NativeWaterReceiptV3 = r.GetUInt() == NativeWaterReceiptV3Tag;
                if (r.AvailableBytes >= sizeof(uint) && r.PeekUInt() == NativeDomainsTag)
                {
                    r.GetUInt();
                    if (r.AvailableBytes < 1) throw new InvalidDataException("Invalid native contract length.");
                    NativeDomains = (NativeDomainContract)r.GetByte();
                    if (NativeDomains == NativeDomainContract.None || (NativeDomains & ~NativeDomainContract.All) != 0)
                        throw new InvalidDataException("Unknown native contract.");
                }
                if (r.AvailableBytes >= sizeof(uint) && r.PeekUInt() == BoatRouteTag)
                    StampedBoatState = r.GetUInt() == BoatRouteTag;
                if (IsWorldContentProof && r.AvailableBytes >= sizeof(uint) && r.PeekUInt() == ScrollPresentationTag)
                    WorldContentScrollPresentation = r.GetUInt() == ScrollPresentationTag;
                if ((RequestedMode & 1) != 0 && r.AvailableBytes >= sizeof(uint) && r.PeekUInt() == LargeWorldTag)
                    LargeWorldBootstrap = r.GetUInt() == LargeWorldTag;
                if (r.AvailableBytes == sizeof(uint) && r.PeekUInt() == AdminQuarantineProofTag)
                    AdminQuarantineV1 = AdminWorkbenchV1 = r.GetUInt() == AdminQuarantineProofTag;
                else if (r.AvailableBytes == sizeof(uint) && r.PeekUInt() == AdminWorkbenchProofTag)
                    AdminWorkbenchV1 = r.GetUInt() == AdminWorkbenchProofTag;
                if (r.AvailableBytes != 0)
                    throw new InvalidDataException("Invalid trailing core client capability.");
            }
        }
    }

    // Authenticated acknowledgement and refresh carry the same complete,
    // permission-free set of port IDs eligible for stock prepared freight.
    internal static class MissionPortPolicy
    {
        internal const uint AckTag = 0x3150464du; // MFP1
        internal const ushort SystemKey = 3;
        internal const string BetterPortsGuid = "com.winter.betterports";

        internal static ulong PortBit(int port) => port >= 0 && port < 64 ? 1UL << port : 0UL;
        internal static bool Allows(ulong mask, int origin, int destination) =>
            (mask & PortBit(origin)) != 0 && (mask & PortBit(destination)) != 0;

        internal static byte[] Encode(ulong mask)
        {
            var w = new NetDataWriter();
            w.Put(mask);
            return w.CopyData();
        }

        internal static bool TryDecode(byte[] bytes, out ulong mask)
        {
            mask = 0;
            if (bytes == null || bytes.Length != sizeof(ulong)) return false;
            mask = new NetDataReader(bytes).GetULong();
            return true;
        }

        internal static bool HasBetterPorts(ModCapabilityEntry[] capabilities) =>
            Array.Exists(capabilities ?? Array.Empty<ModCapabilityEntry>(), e => e != null &&
                string.Equals(e.Guid, BetterPortsGuid, StringComparison.OrdinalIgnoreCase));
    }

    public sealed class HelloExtAckMsg : INetMessage
    {
        public byte Mode;
        public string WorldId = "";
        public ulong SessionId;
        public ulong WorldEpoch;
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
        internal ulong? PreparedMissionPortMask;

        // ServerFlags is saturated. Optional, sorted capability IDs extend this
        // acknowledgement without consuming or reinterpreting a legacy flag.
        private const uint ServerCapabilitiesTag = 0x31504143u; // CAP1
        private const ushort MaxLegacyServerCapabilities = 16;
        private const ushort NativeRescueCapability = 1;
        private const ushort HandTransfersCapability = 2;
        private const ushort CanonicalMissionAcceptCapability = 3;
        private const ushort PreparedMissionHistoryCapability = 7;
        private const ushort AtomicNativeShipyardCapability = 8;
        private const ushort NativeShipyardLeaseContinuityCapability = 21;
        internal bool NativeShipyardLeaseContinuity;
        internal bool NativeRescueV2, HandTransfersV1, CanonicalMissionAcceptV1, PreparedMissionHistory, AtomicNativeShipyardV1;
        private const ushort NativeOnsenPurchaseCapability = 10;
        private const ushort ScopedItemStreamsCapability = 13;
        internal bool NativeOnsenPurchaseV1, ScopedItemStreamsV1;
        private const ushort DedicatedCaulkCapability = 11;
        internal bool DedicatedCaulkV1;
        private const ushort NativeConsumptionCapability = 12;
        internal bool NativeConsumptionV1;
        private const ushort AtomicNativeWaterCapability = 14;
        private const ushort NativeWaterReceiptV3Capability = 23;
        private const ushort NativeDomainContractsCapability = 24;
        internal bool StampedBoatState;
        private const ushort BoatRouteCapability = 26;
        private const ushort WorldContentScrollPresentationCapability = 25;
        private const ushort AdminWorkbenchCapability = 27;
        private const ushort AdminQuarantineCapability=28; // substitute for AWB; never increase CAP1 count
        internal bool AdminWorkbenchV1, AdminQuarantineV1;
        internal bool WorldContentScrollPresentation;
        private bool HasWorldContent => (ServerFlags & (uint)HelloExtServerFlags.WorldContent) != 0;
        internal bool OffersWorldContentScrollPresentation => Mode == 0 && HasWorldContent && WorldContentScrollPresentation;
        internal bool MatchesScrollPresentationGrant(bool offered) => Mode == 1 && WorldContentScrollPresentation == offered &&
            (!offered || HasWorldContent);
        internal bool NativeDomainContracts;
        internal bool AtomicNativeWaterV1, NativeWaterReceiptV3;
        internal bool HasCurrentNativeWaterContract => AtomicNativeWaterV1 && NativeWaterReceiptV3;
        internal bool DeckCharts, CompleteNativeConsumption;
        private const ushort NativeShelfCheckoutCapability = 19;
        private const ushort CompleteNativeConsumptionCapability = 20;
        internal bool NativeShelfCheckoutV1;
        private const ushort AtomicStarterSetCapability = 15;
        internal bool AtomicStarterSetV1;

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
            if (Mode == 1)
            {
                w.Put(WorldEpoch);
                if (PreparedMissionPortMask.HasValue)
                {
                    w.Put(MissionPortPolicy.AckTag);
                    w.Put(PreparedMissionPortMask.Value);
                }
            }
            bool boatRoute = Mode == 0 && StampedBoatState;
            bool scrollPresentation = Mode <= 1 && WorldContentScrollPresentation;
            bool adminWorkbench = Mode <= 1 && AdminWorkbenchV1;
            bool nativeDomains = Mode <= 1 && NativeDomainContracts;
            bool history = Mode == 1 && PreparedMissionHistory;
            bool caulk = Mode <= 1 && DedicatedCaulkV1;
            bool onsen = Mode <= 1 && NativeOnsenPurchaseV1;
            bool water = Mode <= 1 && AtomicNativeWaterV1;
            bool waterReceipt = water && NativeWaterReceiptV3;
            bool charts = Mode <= 1 && DeckCharts;
            bool starter = Mode <= 1 && AtomicStarterSetV1;
            bool completeConsumption = Mode <= 1 && CompleteNativeConsumption;
            bool shelfCheckout = Mode <= 1 && NativeShelfCheckoutV1;
            if (NativeRescueV2 || HandTransfersV1 || CanonicalMissionAcceptV1 || history || AtomicNativeShipyardV1 || onsen || caulk || ScopedItemStreamsV1 || NativeConsumptionV1 || water || starter || charts || completeConsumption || shelfCheckout || nativeDomains || scrollPresentation || boatRoute || adminWorkbench)
            {
                w.Put(ServerCapabilitiesTag);
                w.Put((ushort)((NativeRescueV2 ? 1 : 0) + (HandTransfersV1 ? 1 : 0) +
                    (CanonicalMissionAcceptV1 ? 1 : 0) + (history ? 1 : 0) + (AtomicNativeShipyardV1 ? 1 : 0) + (onsen ? 1 : 0) + (caulk ? 1 : 0) + (ScopedItemStreamsV1 ? 1 : 0) + (NativeConsumptionV1 ? 1 : 0) + (water ? 1 : 0) + (waterReceipt ? 1 : 0) + (starter ? 1 : 0) + (charts ? 1 : 0) + (completeConsumption ? 1 : 0) + (shelfCheckout ? 1 : 0) + (nativeDomains ? 1 : 0) + (scrollPresentation ? 1 : 0) + (boatRoute ? 1 : 0) + (adminWorkbench ? 1 : 0)));
                if (NativeRescueV2) w.Put(NativeRescueCapability);
                if (HandTransfersV1) w.Put(HandTransfersCapability);
                if (CanonicalMissionAcceptV1) w.Put(CanonicalMissionAcceptCapability);
                if (history) w.Put(PreparedMissionHistoryCapability);
                // New scoped hosts advertise 21 instead of 8. A V1-only client then
                // cannot offer checkout support and is rejected before bootstrap.
                if (AtomicNativeShipyardV1 && !NativeShipyardLeaseContinuity) w.Put(AtomicNativeShipyardCapability);
                if (onsen) w.Put(NativeOnsenPurchaseCapability);
                if (caulk) w.Put(DedicatedCaulkCapability);
                if (NativeConsumptionV1) w.Put(NativeConsumptionCapability);
                if (ScopedItemStreamsV1) w.Put(ScopedItemStreamsCapability);
                if (water) w.Put(AtomicNativeWaterCapability);
                if (starter) w.Put(AtomicStarterSetCapability);
                if (charts) w.Put((ushort)16);
                if (shelfCheckout) w.Put(NativeShelfCheckoutCapability);
                if (completeConsumption) w.Put(CompleteNativeConsumptionCapability);
                if (AtomicNativeShipyardV1 && NativeShipyardLeaseContinuity) w.Put(NativeShipyardLeaseContinuityCapability);
                if (waterReceipt) w.Put(NativeWaterReceiptV3Capability);
                if (nativeDomains) w.Put(NativeDomainContractsCapability);
                if (scrollPresentation) w.Put(WorldContentScrollPresentationCapability);
                if (boatRoute) w.Put(BoatRouteCapability);
                if (adminWorkbench) w.Put(AdminQuarantineV1 ? AdminQuarantineCapability : AdminWorkbenchCapability);
            }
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
            if (Mode == 1 && r.AvailableBytes < sizeof(ulong))
                throw new InvalidDataException("Missing authenticated world epoch");
            WorldEpoch = Mode == 1 ? r.GetULong() : 0UL;
            PreparedMissionPortMask = null;
            if (Mode == 1 && r.AvailableBytes >= sizeof(uint) && r.PeekUInt() == MissionPortPolicy.AckTag)
            {
                r.GetUInt();
                if (r.AvailableBytes < sizeof(ulong)) throw new InvalidDataException("Incomplete mission port policy.");
                PreparedMissionPortMask = r.GetULong();
            }
            AdminQuarantineV1 = AdminWorkbenchV1 = StampedBoatState = WorldContentScrollPresentation = NativeDomainContracts = false;
            DeckCharts = CompleteNativeConsumption = AtomicStarterSetV1 = NativeShelfCheckoutV1 = NativeWaterReceiptV3 = false;
            NativeRescueV2 = HandTransfersV1 = CanonicalMissionAcceptV1 = PreparedMissionHistory = AtomicNativeShipyardV1 = NativeOnsenPurchaseV1 = ScopedItemStreamsV1 = DedicatedCaulkV1 = NativeConsumptionV1 = AtomicNativeWaterV1 = NativeShipyardLeaseContinuity = false;
            if (r.AvailableBytes >= sizeof(uint) && r.PeekUInt() == ServerCapabilitiesTag)
            {
                r.GetUInt();
                if (Mode > 1 || r.AvailableBytes < sizeof(ushort))
                    throw new InvalidDataException("Invalid server capability trailer.");
                ushort count = r.GetUShort();
                // The mode-zero challenge stays within the legacy limit. A larger
                // mode-one grant is sent only after the peer echoes WSP1/AWB1.
                int limit = MaxLegacyServerCapabilities + (Mode == 1 ? 2 : 0);
                if (count == 0 || count > limit || r.AvailableBytes != count * sizeof(ushort))
                    throw new InvalidDataException("Invalid server capability count.");
                ushort prior = 0;
                for (int i = 0; i < count; i++)
                {
                    ushort id = r.GetUShort();
                    if (id <= prior) throw new InvalidDataException("Server capabilities must be unique and ordered.");
                    prior = id;
                    if (id == NativeRescueCapability) NativeRescueV2 = true;
                    if (id == HandTransfersCapability) HandTransfersV1 = true;
                    if (id == CanonicalMissionAcceptCapability && Mode == 1) CanonicalMissionAcceptV1 = true;
                    if (id == PreparedMissionHistoryCapability && Mode == 1) PreparedMissionHistory = true;
                    if (id == AtomicNativeShipyardCapability) AtomicNativeShipyardV1 = true;
                    if (id == NativeShipyardLeaseContinuityCapability)
                        AtomicNativeShipyardV1 = NativeShipyardLeaseContinuity = true;
                    if (id == NativeOnsenPurchaseCapability) NativeOnsenPurchaseV1 = true;
                    if (id == ScopedItemStreamsCapability) ScopedItemStreamsV1 = true;
                    if (id == 16) DeckCharts = true;
                    if (id == CompleteNativeConsumptionCapability) CompleteNativeConsumption = true;
                    if (id == NativeShelfCheckoutCapability) NativeShelfCheckoutV1 = true;
                    if (id == AtomicStarterSetCapability) AtomicStarterSetV1 = true;
                    if (id == DedicatedCaulkCapability) DedicatedCaulkV1 = true;
                    if (id == NativeConsumptionCapability) NativeConsumptionV1 = true;
                    if (id == AtomicNativeWaterCapability) AtomicNativeWaterV1 = true;
                    if (id == NativeWaterReceiptV3Capability) NativeWaterReceiptV3 = true;
                    if (id == NativeDomainContractsCapability) NativeDomainContracts = true;
                    if (id == BoatRouteCapability && Mode == 0) StampedBoatState = true;
                    if (id == WorldContentScrollPresentationCapability) WorldContentScrollPresentation = true;
                    if (id == AdminWorkbenchCapability) AdminWorkbenchV1 = true;
                    if (id == AdminQuarantineCapability) {
                        if (AdminWorkbenchV1) throw new InvalidDataException("Duplicate workbench profile.");
                        AdminQuarantineV1=AdminWorkbenchV1=true;
                    }
                }
                if (count > MaxLegacyServerCapabilities + (Mode == 1 && WorldContentScrollPresentation ? 1 : 0) +
                    (Mode == 1 && AdminWorkbenchV1 ? 1 : 0))
                    throw new InvalidDataException("Unexpected extended grant capability count.");
            }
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
            => WriteBody(w, SessionId, ChunkIndex, new ArraySegment<byte>(Data ?? Array.Empty<byte>()));

        internal static void WriteBody(NetDataWriter w, ulong sessionId, int index, ArraySegment<byte> slice)
        {
            if (slice.Count > BubbleWire.MaxChunkBytes)
                throw new InvalidDataException("Byte array exceeds limit " + BubbleWire.MaxChunkBytes);
            w.Put(sessionId);
            w.Put(index);
            w.Put(slice.Count);
            if (slice.Count != 0) w.Put(slice.Array, slice.Offset, slice.Count);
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
        public uint PoseEpoch;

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
            w.Put(PoseEpoch);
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
            PoseEpoch = r.GetUInt();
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
        public const int MaxMembers = CrewRosterStateMsg.MaxOnlinePlayers; // a whole full server may stand in one port
        public const int MaxBoats = ushort.MaxValue;

        public uint BubbleId;
        public uint BubbleEpoch;
        public uint LeaderNetId;
        public BubbleAssignReason Reason;
        public uint[] MemberNetIds = Array.Empty<uint>();
        public ushort[] SimulatedBoatIndices = Array.Empty<ushort>();
        public ushort[] SlavedBoatIndices = Array.Empty<ushort>();

        // Null means a legacy assignment; empty explicitly permits cold wake.
        public ushort[] PendingHandoverBoatIndices;
        private const byte DeckFenceTag = 0xD6;

        // Null preserves the legacy handshake. An explicit zero means the leader
        // cannot produce any of these streams, regardless of the follower's mods.
        public const ModFeatures ProducerMask = ModFeatures.SeaLife | ModFeatures.RandomEncounters | ModFeatures.BetterNpcBoats;
        public ModFeatures? ProducerFeatures;
        private const byte ProducerTag = 0xD7;

        // Independent member-visible handover deck fence (validated against Simulated U Slaved).
        public ushort[] FencedBoatIndices;
        private const byte MemberFenceTag = 0xD8;

        // Same order as SimulatedBoatIndices followed by SlavedBoatIndices. Zero is ungranted.
        internal uint[] AnchorTransfers;
        private const byte AnchorGrantTag = 0xD9;

        public static ModFeatures FilterRemoteFeatures(ModFeatures effective, bool negotiated, ModFeatures? producers)
        {
            // While waiting for the first assignment there is no remote producer yet.
            if (!negotiated) return effective;
            return effective & (~ProducerMask | producers.GetValueOrDefault());
        }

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
            if (AnchorTransfers != null)
            {
                if (AnchorTransfers.Length != sim.Length + slaved.Length || AnchorTransfers.Length > MaxBoats)
                    throw new InvalidDataException("Invalid anchor grant count.");
                w.Put(AnchorGrantTag);
                foreach (uint grant in AnchorTransfers) w.Put(grant);
            }
            if (PendingHandoverBoatIndices != null)
            {
                ValidateDeckFences(sim, PendingHandoverBoatIndices);
                w.Put(DeckFenceTag);
                w.Put((ushort)PendingHandoverBoatIndices.Length);
                foreach (ushort boat in PendingHandoverBoatIndices) w.Put(boat);
            }
            if (ProducerFeatures.HasValue)
            {
                if ((ProducerFeatures.Value & ~ProducerMask) != 0)
                    throw new InvalidDataException("Invalid bubble mod producers.");
                w.Put(ProducerTag);
                w.Put((ulong)ProducerFeatures.Value);
            }
            if (FencedBoatIndices != null)
            {
                ValidateMemberFences(sim, slaved, FencedBoatIndices);
                w.Put(MemberFenceTag);
                w.Put((ushort)FencedBoatIndices.Length);
                foreach (ushort boat in FencedBoatIndices) w.Put(boat);
            }
        }

        private static void ValidateDeckFences(ushort[] simulated, ushort[] pending)
        {
            if (pending.Length > MaxBoats) throw new InvalidDataException("Deck handover count exceeds limit.");
            var open = new System.Collections.Generic.HashSet<ushort>(simulated);
            foreach (ushort boat in pending)
                if (!open.Remove(boat))
                    throw new InvalidDataException("Invalid deck handover vessel.");
        }

        private static void ValidateMemberFences(ushort[] simulated, ushort[] slaved, ushort[] fenced)
        {
            if (fenced.Length > MaxBoats) throw new InvalidDataException("Member deck fence count exceeds limit.");
            var open = new System.Collections.Generic.HashSet<ushort>(simulated);
            open.UnionWith(slaved);
            foreach (ushort boat in fenced)
                if (!open.Remove(boat))
                    throw new InvalidDataException("Invalid member deck fence vessel.");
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
            AnchorTransfers = null;
            PendingHandoverBoatIndices = null;
            ProducerFeatures = null;
            FencedBoatIndices = null;
            if (r.AvailableBytes == 0) return;
            byte tag = r.GetByte();
            if (tag == AnchorGrantTag)
            {
                int n = simCount + slavedCount;
                if (n > MaxBoats || n > r.AvailableBytes / sizeof(uint))
                    throw new InvalidDataException("Incomplete anchor grants.");
                AnchorTransfers = n == 0 ? Array.Empty<uint>() : new uint[n];
                for (int i = 0; i < n; i++) AnchorTransfers[i] = r.GetUInt();
                if (r.AvailableBytes == 0) return;
                tag = r.GetByte();
            }
            if (tag == DeckFenceTag)
            {
                int pending = BubbleWire.ReadCheckedCount(r, MaxBoats, sizeof(ushort));
                PendingHandoverBoatIndices = new ushort[pending];
                for (int i = 0; i < pending; i++) PendingHandoverBoatIndices[i] = r.GetUShort();
                ValidateDeckFences(SimulatedBoatIndices, PendingHandoverBoatIndices);
                if (r.AvailableBytes == 0) return;
                tag = r.GetByte();
            }
            if (tag == ProducerTag)
            {
                if (r.AvailableBytes < sizeof(ulong))
                    throw new InvalidDataException("Invalid BubbleAssign extension.");
                ModFeatures producers = (ModFeatures)r.GetULong();
                if ((producers & ~ProducerMask) != 0) throw new InvalidDataException("Invalid bubble mod producers.");
                ProducerFeatures = producers;
                if (r.AvailableBytes == 0) return;
                tag = r.GetByte();
            }
            if (tag != MemberFenceTag)
                throw new InvalidDataException("Invalid BubbleAssign extension.");
            int fencedCount = BubbleWire.ReadCheckedCount(r, MaxBoats, sizeof(ushort));
            FencedBoatIndices = new ushort[fencedCount];
            for (int i = 0; i < fencedCount; i++) FencedBoatIndices[i] = r.GetUShort();
            ValidateMemberFences(SimulatedBoatIndices, SlavedBoatIndices, FencedBoatIndices);
            if (r.AvailableBytes != 0)
                throw new InvalidDataException("Trailing bytes in BubbleAssign extension.");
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
        public Vector3 RealVel; // native velocity, also used in durable server vessel records
        public float MotionRate = 1f;
        public byte[] SailUnrollCompact = Array.Empty<byte>();
        public short SimWaveYmm;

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
            w.Put(SimWaveYmm);
            w.Put(MotionRate);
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
            SimWaveYmm = r.GetShort();
            MotionRate = r.GetFloat();
            if (!WorldClockRates.ValidMotionRate(MotionRate)) throw new InvalidDataException("Invalid far boat motion rate");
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
        internal bool IsDynamicClone => BoatSlots.IsClone(BoatIndex, PrefabIndex);
        public const int MaxParts = 256;
        public const int MaxColors = 32;
        public const int MaxItems = 2048;
        public const int MaxRopes = 256;
        public const int MaxMoorings = 32;
        public const int MaxCustomNameChars = 48;
        public const int MaxSails = 64;

        public Guid VesselId;
        public ushort BoatIndex;
        public uint Generation;
        public int PrefabIndex;
        public Vector3 RealPos;
        public Quaternion Rot = Quaternion.identity;
        public int[] PartLayout = Array.Empty<int>();
        public int[] HullColors = Array.Empty<int>();
        public ItemManifestDto[] DeckItems = Array.Empty<ItemManifestDto>();
        public float[] RopeLengths = Array.Empty<float>();
        public float RudderInput;
        public bool WheelLocked;
        public AnchorSnapshotDto Anchor = new AnchorSnapshotDto();
        public BoatDamageDto Damage = new BoatDamageDto();
        public MooringLinkDto[] Moorings = Array.Empty<MooringLinkDto>();
        public bool NeedsInitialDockMooring;
        public Guid OwnerCrewId;
        public string CustomName = "";
        public int PurchasePriceGold;
        public bool StarterSetPending;
        public bool HasCustomRig;
        public NetSailConfiguration[] Sails = Array.Empty<NetSailConfiguration>();
        public string ModRig = "";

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
            float[] ropes = RopeLengths ?? Array.Empty<float>();
            MooringLinkDto[] moorings = Moorings ?? Array.Empty<MooringLinkDto>();
            if (parts.Length > MaxParts || colors.Length > MaxColors || items.Length > MaxItems ||
                ropes.Length > MaxRopes || moorings.Length > MaxMoorings)
                throw new InvalidDataException("VesselManifest array exceeds limit");

            w.Put((ushort)parts.Length);
            for (int i = 0; i < parts.Length; i++) w.Put(parts[i]);
            w.Put((ushort)colors.Length);
            for (int i = 0; i < colors.Length; i++) w.Put(colors[i]);
            w.Put((ushort)items.Length);
            for (int i = 0; i < items.Length; i++) (items[i] ?? new ItemManifestDto()).Write(w);
            w.Put((ushort)ropes.Length);
            for (int i = 0; i < ropes.Length; i++) w.Put(ropes[i]);
            w.Put(RudderInput);
            w.Put(WheelLocked);
            (Anchor ?? new AnchorSnapshotDto()).Write(w);
            (Damage ?? new BoatDamageDto()).Write(w);
            w.Put((ushort)moorings.Length);
            for (int i = 0; i < moorings.Length; i++) (moorings[i] ?? new MooringLinkDto()).Write(w);
            w.Put(NeedsInitialDockMooring);
            BubbleWire.PutGuid(w, OwnerCrewId);
            BubbleWire.PutBoundedString(w, CustomName, MaxCustomNameChars);
            w.Put(PurchasePriceGold);
            w.Put(StarterSetPending);
            w.Put(HasCustomRig);
            NetSailConfiguration[] sails = Sails ?? Array.Empty<NetSailConfiguration>();
            if (sails.Length > MaxSails)
                throw new InvalidDataException("VesselManifest sails exceeds limit");
            w.Put((ushort)sails.Length);
            for (int i = 0; i < sails.Length; i++) (sails[i] ?? new NetSailConfiguration()).Write(w);
            BubbleWire.PutBoundedString(w, ModRig, RefitBody.MaxModRigChars);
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

            int ropeCount = BubbleWire.ReadCheckedCount(r, MaxRopes, sizeof(float));
            float[] ropes = ropeCount == 0 ? Array.Empty<float>() : new float[ropeCount];
            for (int i = 0; i < ropeCount; i++) ropes[i] = r.GetFloat();

            float rudderInput = r.GetFloat();
            bool wheelLocked = r.GetBool();
            AnchorSnapshotDto anchor = AnchorSnapshotDto.Read(r);
            BoatDamageDto damage = BoatDamageDto.Read(r);

            int mooringCount = BubbleWire.ReadCheckedCount(r, MaxMoorings, 29);
            MooringLinkDto[] moorings = mooringCount == 0 ? Array.Empty<MooringLinkDto>() : new MooringLinkDto[mooringCount];
            for (int i = 0; i < mooringCount; i++) moorings[i] = MooringLinkDto.Read(r);

            bool needsInitialDock = r.GetBool();
            Guid ownerCrewId = BubbleWire.ReadGuid(r);
            string customName = BubbleWire.ReadBoundedString(r, MaxCustomNameChars);
            if (r.AvailableBytes < sizeof(int) + 2)
                throw new InvalidDataException("Truncated VesselManifestDto trailing fields");
            int purchasePriceGold = r.GetInt();
            bool starterSetPending = r.GetBool();
            bool hasCustomRig = r.GetBool();
            int sailCount = BubbleWire.ReadCheckedCount(r, MaxSails, 36);
            NetSailConfiguration[] sails = sailCount == 0 ? Array.Empty<NetSailConfiguration>() : new NetSailConfiguration[sailCount];
            for (int i = 0; i < sailCount; i++)
            {
                var sc = new NetSailConfiguration();
                sc.Read(r);
                sails[i] = sc;
            }
            string modRig = BubbleWire.ReadBoundedString(r, RefitBody.MaxModRigChars);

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
                RopeLengths = ropes,
                RudderInput = rudderInput,
                WheelLocked = wheelLocked,
                Anchor = anchor,
                Damage = damage,
                Moorings = moorings,
                NeedsInitialDockMooring = needsInitialDock,
                OwnerCrewId = ownerCrewId,
                CustomName = customName,
                PurchasePriceGold = purchasePriceGold,
                StarterSetPending = starterSetPending,
                HasCustomRig = hasCustomRig,
                Sails = sails,
                ModRig = modRig,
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
        public bool HasPose;
        public CoordFrame Frame;
        public Vector3 Pos;
        public Quaternion Rot = Quaternion.identity;

        internal void Write(NetDataWriter w)
        {
            w.Put(Set);
            w.Put(Held);
            w.Put(CurrentLength);
            w.Put(HasPose);
            if (HasPose)
            {
                w.Put((byte)Frame);
                w.PutVector3(Pos);
                w.PutQuaternion(Rot);
            }
        }

        internal static AnchorSnapshotDto Read(NetDataReader r)
        {
            var dto = new AnchorSnapshotDto
            {
                Set = r.GetBool(),
                Held = r.GetBool(),
                CurrentLength = r.GetFloat(),
                HasPose = r.GetBool(),
            };
            if (dto.HasPose)
            {
                byte frameRaw = r.GetByte();
                if (frameRaw > (byte)CoordFrame.Boat)
                    throw new InvalidDataException("Invalid AnchorSnapshotDto CoordFrame.");
                dto.Frame = (CoordFrame)frameRaw;
                dto.Pos = r.GetVector3();
                dto.Rot = r.GetQuaternion();
            }
            return dto;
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
        public Vector3 TargetRealPos;

        internal void Write(NetDataWriter w)
        {
            w.Put(MooringIndex);
            w.Put(IsVesselTarget);
            w.Put(TargetDockId);
            w.Put(TargetBoatIndex);
            w.Put(TargetCleatIndex);
            w.Put(SpringLength);
            w.Put(IsActive);
            w.PutVector3(TargetRealPos);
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
                TargetRealPos = r.GetVector3(),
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

        // A database fallback can repeat a deck row as a zero-velocity overlay.
        // Only this exact duplicate has nothing new for a bound static replica.
        // Never classify by prefab (a second hook of the same kind can be loose).
        internal bool RepeatsStationaryDeckRow(ItemManifestDto row)
            => row != null && !row.Nailed && ItemId != 0 && ItemId == row.ItemId &&
               PrefabIndex > 0 && PrefabIndex == row.PrefabIndex &&
               ItemRevision != 0 && ItemRevision == row.ItemRevision &&
               LocalPos.Equals(row.LocalPos) && LocalRot.Equals(row.LocalRot) &&
               LinearVel.Equals(Vector3.zero) && AngularVel.Equals(Vector3.zero);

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
        // Live physics only. Checkpoints retain their durable BoatDamageDto layout.
        public float WaterIntakeChunk;
        public bool Sunk;
        public float SunkTime;
        public Quaternion SinkRotation = Quaternion.identity;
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
            w.Put(WaterIntakeChunk);
            w.Put(Sunk);
            w.Put(SunkTime);
            w.PutQuaternion(SinkRotation);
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

            int mooringCount = BubbleWire.ReadCheckedCount(r, MaxMoorings, 29);
            Moorings = mooringCount == 0 ? Array.Empty<MooringLinkDto>() : new MooringLinkDto[mooringCount];
            for (int i = 0; i < mooringCount; i++) Moorings[i] = MooringLinkDto.Read(r);

            Damage = BoatDamageDto.Read(r);
            WaterIntakeChunk = r.GetFloat();
            Sunk = r.GetBool();
            SunkTime = r.GetFloat();
            SinkRotation = r.GetQuaternion();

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

            int mooringCount = BubbleWire.ReadCheckedCount(r, MaxMoorings, 29);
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
        // Populated only by a negotiated sender for the trusted Embedded direct fallback.
        // Legacy Serialize/Deserialize deliberately do not touch this transient field.
        internal ScopedPoseStamp[] ScopedStamps;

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
        public const int UnavailablePrice = -1;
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
        UnknownOrArchived = 4,
        Pending = 5,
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
        DebugForceStorm = 10,
        CommandResult = 100,
        EconomyOfficePayWages = 150,
        ClassicCarrierTransactions = 151, // no longer sent; still the tag of fee rows kept in profiles
        EconomyOfficeWagesOrder = 152,
        EconomyOfficeWagesProposal = 153,
        EconomyOfficeWagesResult = 154,
        ClassicNativeRental = 157, // retired, do not reuse
        ClassicLanCarrier = 161, // retired, do not reuse
        VanillaExchange = 162,
        VanillaExchangeResult = 163,
        CanonicalMissionAcceptV1 = 164,
        CanonicalMissionAcceptResultV1 = 165,
        PreparedMissionHistory = 168,
        NativeOnsenPurchaseV1 = 174,
        NativeOnsenPurchaseResultV1 = 175,
        NativeShelfCheckoutIntentV1 = 182,
        NativeShelfCheckoutResultV1 = 183,
        NativeShelfCheckoutStockV1 = 184,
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

    public sealed class SpawnOptionDto
    {
        // Same option record/wire shape. This one server-defined option means join
        // the currently published Embedded owner's support, not a client-selected vessel.
        public const byte KindEmbeddedHost = 2;
        public byte OptionId;
        public byte Kind; // 0 = RegionStarter, 1 = CrewVessel, 2 = server-directed Embedded host
        public byte Region;
        public Guid VesselId;
        public ushort BoatIndex;
        public string Title = "";
        public string Subtitle = "";
        public string HullName = "";
        public int StarterAmount;
        public byte CurrencyRegion;

        internal void Write(NetDataWriter w)
        {
            w.Put(OptionId);
            w.Put(Kind);
            w.Put(Region);
            BubbleWire.PutGuid(w, VesselId);
            w.Put(BoatIndex);
            BubbleWire.PutBoundedString(w, Title, 64);
            BubbleWire.PutBoundedString(w, Subtitle, 96);
            BubbleWire.PutBoundedString(w, HullName, 48);
            w.Put(StarterAmount);
            w.Put(CurrencyRegion);
        }

        internal static SpawnOptionDto Read(NetDataReader r)
        {
            return new SpawnOptionDto
            {
                OptionId = r.GetByte(),
                Kind = r.GetByte(),
                Region = r.GetByte(),
                VesselId = BubbleWire.ReadGuid(r),
                BoatIndex = r.GetUShort(),
                Title = BubbleWire.ReadBoundedString(r, 64),
                Subtitle = BubbleWire.ReadBoundedString(r, 96),
                HullName = BubbleWire.ReadBoundedString(r, 48),
                StarterAmount = r.GetInt(),
                CurrencyRegion = r.GetByte(),
            };
        }
    }

    public sealed class LegacyBeltItemDto
    {
        public const int ExtraCount = 5;

        public byte Slot; // 0..4
        public int PrefabIndex;
        public float Health;
        public float Amount;
        public bool IsSold;
        public bool IsNailed;
        public int DaysInStorage;
        public float[] ExtraValues = new float[ExtraCount];

        public LegacyBeltItemDto Clone()
        {
            var extras = new float[ExtraCount];
            if (ExtraValues != null)
                Array.Copy(ExtraValues, extras, Math.Min(ExtraCount, ExtraValues.Length));
            return new LegacyBeltItemDto
            {
                Slot = Slot,
                PrefabIndex = PrefabIndex,
                Health = Health,
                Amount = Amount,
                IsSold = IsSold,
                IsNailed = IsNailed,
                DaysInStorage = DaysInStorage,
                ExtraValues = extras,
            };
        }

        private static void RequireFinite(float v, string name)
        {
            if (float.IsNaN(v) || float.IsInfinity(v))
                throw new InvalidDataException("LegacyBeltItemDto." + name + " must be finite");
        }

        internal void Write(NetDataWriter w)
        {
            if (Slot >= LegacyCharacterImportDto.MaxBeltItems)
                throw new InvalidDataException("LegacyBeltItemDto.Slot out of range");
            if (PrefabIndex <= 0)
                throw new InvalidDataException("LegacyBeltItemDto.PrefabIndex must be positive");
            if (DaysInStorage < 0)
                throw new InvalidDataException("LegacyBeltItemDto.DaysInStorage must be non-negative");
            RequireFinite(Health, nameof(Health));
            RequireFinite(Amount, nameof(Amount));
            float[] extras = ExtraValues ?? new float[ExtraCount];
            if (extras.Length != ExtraCount)
                throw new InvalidDataException("LegacyBeltItemDto.ExtraValues must have length 5");
            for (int i = 0; i < ExtraCount; i++)
                RequireFinite(extras[i], "ExtraValues");

            w.Put(Slot);
            w.Put(PrefabIndex);
            w.Put(Health);
            w.Put(Amount);
            byte flags = (byte)((IsSold ? 1 : 0) | (IsNailed ? 2 : 0));
            w.Put(flags);
            w.Put(DaysInStorage);
            for (int i = 0; i < ExtraCount; i++)
                w.Put(extras[i]);
        }

        internal static LegacyBeltItemDto Read(NetDataReader r)
        {
            if (r.AvailableBytes < 1 + 4 + 4 + 4 + 1 + 4 + ExtraCount * 4)
                throw new InvalidDataException("Truncated LegacyBeltItemDto");
            byte slot = r.GetByte();
            int prefab = r.GetInt();
            float health = r.GetFloat();
            float amount = r.GetFloat();
            byte flags = r.GetByte();
            int days = r.GetInt();
            if (slot >= LegacyCharacterImportDto.MaxBeltItems || prefab <= 0 || (flags & ~3) != 0 || days < 0)
                throw new InvalidDataException("Invalid LegacyBeltItemDto values");
            RequireFinite(health, nameof(Health));
            RequireFinite(amount, nameof(Amount));
            var extras = new float[ExtraCount];
            for (int i = 0; i < ExtraCount; i++)
            {
                extras[i] = r.GetFloat();
                RequireFinite(extras[i], "ExtraValues");
            }
            return new LegacyBeltItemDto
            {
                Slot = slot,
                PrefabIndex = prefab,
                Health = health,
                Amount = amount,
                IsSold = (flags & 1) != 0,
                IsNailed = (flags & 2) != 0,
                DaysInStorage = days,
                ExtraValues = extras,
            };
        }
    }

    public sealed class LegacyCharacterImportDto
    {
        public const int CurrencyCount = 4;
        public const int MaxReputationCount = 8;
        public const int MaxBeltItems = 5;
        public const int DigestBytes = 32;

        public byte[] ProfileDigest = Array.Empty<byte>();
        public int[] Currencies = new int[CurrencyCount];
        public byte CurrentCurrency;
        public int[] Reputation = Array.Empty<int>();
        public float Food;
        public float FoodDebt;
        public float Water;
        public float Sleep;
        public float SleepDebt;
        public float Vitamins;
        public float Protein;
        public float Alcohol;
        public float TobaccoWhite;
        public float TobaccoGreen;
        public float TobaccoBlack;
        public float TobaccoBrown;
        public LegacyBeltItemDto[] BeltItems = Array.Empty<LegacyBeltItemDto>();

        public LegacyCharacterImportDto Clone()
        {
            var cur = new int[CurrencyCount];
            if (Currencies != null)
                Array.Copy(Currencies, cur, Math.Min(CurrencyCount, Currencies.Length));
            var rep = Reputation != null && Reputation.Length > 0 ? (int[])Reputation.Clone() : Array.Empty<int>();
            var digest = ProfileDigest != null && ProfileDigest.Length > 0 ? (byte[])ProfileDigest.Clone() : Array.Empty<byte>();
            LegacyBeltItemDto[] belt;
            if (BeltItems == null || BeltItems.Length == 0)
            {
                belt = Array.Empty<LegacyBeltItemDto>();
            }
            else
            {
                belt = new LegacyBeltItemDto[BeltItems.Length];
                for (int i = 0; i < BeltItems.Length; i++)
                    belt[i] = BeltItems[i]?.Clone();
            }
            return new LegacyCharacterImportDto
            {
                ProfileDigest = digest,
                Currencies = cur,
                CurrentCurrency = CurrentCurrency,
                Reputation = rep,
                Food = Food,
                FoodDebt = FoodDebt,
                Water = Water,
                Sleep = Sleep,
                SleepDebt = SleepDebt,
                Vitamins = Vitamins,
                Protein = Protein,
                Alcohol = Alcohol,
                TobaccoWhite = TobaccoWhite,
                TobaccoGreen = TobaccoGreen,
                TobaccoBlack = TobaccoBlack,
                TobaccoBrown = TobaccoBrown,
                BeltItems = belt,
            };
        }

        private static void RequireFinite(float v, string name)
        {
            if (float.IsNaN(v) || float.IsInfinity(v))
                throw new InvalidDataException("LegacyCharacterImportDto." + name + " must be finite");
        }

        internal void Write(NetDataWriter w)
        {
            if (ProfileDigest == null || ProfileDigest.Length != DigestBytes)
                throw new InvalidDataException("LegacyCharacterImportDto.ProfileDigest must be 32 bytes");
            if (Currencies == null || Currencies.Length != CurrencyCount)
                throw new InvalidDataException("LegacyCharacterImportDto.Currencies must have length 4");
            if (CurrentCurrency >= CurrencyCount)
                throw new InvalidDataException("LegacyCharacterImportDto.CurrentCurrency out of range");
            int[] rep = Reputation ?? Array.Empty<int>();
            if (rep.Length > MaxReputationCount)
                throw new InvalidDataException("LegacyCharacterImportDto.Reputation exceeds limit");
            RequireFinite(Food, nameof(Food));
            RequireFinite(FoodDebt, nameof(FoodDebt));
            RequireFinite(Water, nameof(Water));
            RequireFinite(Sleep, nameof(Sleep));
            RequireFinite(SleepDebt, nameof(SleepDebt));
            RequireFinite(Vitamins, nameof(Vitamins));
            RequireFinite(Protein, nameof(Protein));
            RequireFinite(Alcohol, nameof(Alcohol));
            RequireFinite(TobaccoWhite, nameof(TobaccoWhite));
            RequireFinite(TobaccoGreen, nameof(TobaccoGreen));
            RequireFinite(TobaccoBlack, nameof(TobaccoBlack));
            RequireFinite(TobaccoBrown, nameof(TobaccoBrown));
            LegacyBeltItemDto[] items = BeltItems ?? Array.Empty<LegacyBeltItemDto>();
            if (items.Length > MaxBeltItems)
                throw new InvalidDataException("LegacyCharacterImportDto.BeltItems exceeds limit");

            int seenSlots = 0;
            for (int i = 0; i < items.Length; i++)
            {
                LegacyBeltItemDto item = items[i];
                if (item == null || item.Slot >= MaxBeltItems)
                    throw new InvalidDataException("Invalid LegacyBeltItemDto slot");
                int mask = 1 << item.Slot;
                if ((seenSlots & mask) != 0)
                    throw new InvalidDataException("Duplicate LegacyBeltItemDto slot");
                seenSlots |= mask;
            }

            w.Put(ProfileDigest, 0, DigestBytes);
            for (int i = 0; i < CurrencyCount; i++) w.Put(Currencies[i]);
            w.Put(CurrentCurrency);
            w.Put((byte)rep.Length);
            for (int i = 0; i < rep.Length; i++) w.Put(rep[i]);
            w.Put(Food);
            w.Put(FoodDebt);
            w.Put(Water);
            w.Put(Sleep);
            w.Put(SleepDebt);
            w.Put(Vitamins);
            w.Put(Protein);
            w.Put(Alcohol);
            w.Put(TobaccoWhite);
            w.Put(TobaccoGreen);
            w.Put(TobaccoBlack);
            w.Put(TobaccoBrown);
            w.Put((byte)items.Length);
            for (int i = 0; i < items.Length; i++)
                items[i].Write(w);
        }

        internal static LegacyCharacterImportDto Read(NetDataReader r)
        {
            if (r.AvailableBytes < DigestBytes + CurrencyCount * 4 + 1 + 1 + 12 * 4 + 1)
                throw new InvalidDataException("Truncated LegacyCharacterImportDto");
            var digest = new byte[DigestBytes];
            r.GetBytes(digest, DigestBytes);
            var currencies = new int[CurrencyCount];
            for (int i = 0; i < CurrencyCount; i++) currencies[i] = r.GetInt();
            byte currentCurrency = r.GetByte();
            if (currentCurrency >= CurrencyCount)
                throw new InvalidDataException("LegacyCharacterImportDto.CurrentCurrency out of range");
            byte repLen = r.GetByte();
            if (repLen > MaxReputationCount || r.AvailableBytes < repLen * 4 + 12 * 4 + 1)
                throw new InvalidDataException("Invalid LegacyCharacterImportDto.Reputation count");
            var rep = repLen == 0 ? Array.Empty<int>() : new int[repLen];
            for (int i = 0; i < repLen; i++) rep[i] = r.GetInt();

            float food = r.GetFloat(); RequireFinite(food, nameof(Food));
            float foodDebt = r.GetFloat(); RequireFinite(foodDebt, nameof(FoodDebt));
            float water = r.GetFloat(); RequireFinite(water, nameof(Water));
            float sleep = r.GetFloat(); RequireFinite(sleep, nameof(Sleep));
            float sleepDebt = r.GetFloat(); RequireFinite(sleepDebt, nameof(SleepDebt));
            float vitamins = r.GetFloat(); RequireFinite(vitamins, nameof(Vitamins));
            float protein = r.GetFloat(); RequireFinite(protein, nameof(Protein));
            float alcohol = r.GetFloat(); RequireFinite(alcohol, nameof(Alcohol));
            float tobWhite = r.GetFloat(); RequireFinite(tobWhite, nameof(TobaccoWhite));
            float tobGreen = r.GetFloat(); RequireFinite(tobGreen, nameof(TobaccoGreen));
            float tobBlack = r.GetFloat(); RequireFinite(tobBlack, nameof(TobaccoBlack));
            float tobBrown = r.GetFloat(); RequireFinite(tobBrown, nameof(TobaccoBrown));

            byte beltCount = r.GetByte();
            if (beltCount > MaxBeltItems)
                throw new InvalidDataException("LegacyCharacterImportDto.BeltItems exceeds limit");
            var items = beltCount == 0 ? Array.Empty<LegacyBeltItemDto>() : new LegacyBeltItemDto[beltCount];
            int seenSlots = 0;
            for (int i = 0; i < beltCount; i++)
            {
                items[i] = LegacyBeltItemDto.Read(r);
                int mask = 1 << items[i].Slot;
                if ((seenSlots & mask) != 0)
                    throw new InvalidDataException("Duplicate LegacyBeltItemDto slot");
                seenSlots |= mask;
            }
            return new LegacyCharacterImportDto
            {
                ProfileDigest = digest,
                Currencies = currencies,
                CurrentCurrency = currentCurrency,
                Reputation = rep,
                Food = food,
                FoodDebt = foodDebt,
                Water = water,
                Sleep = sleep,
                SleepDebt = sleepDebt,
                Vitamins = vitamins,
                Protein = protein,
                Alcohol = alcohol,
                TobaccoWhite = tobWhite,
                TobaccoGreen = tobGreen,
                TobaccoBlack = tobBlack,
                TobaccoBrown = tobBrown,
                BeltItems = items,
            };
        }
    }

    public sealed class SpawnOptionsMsg : INetMessage
    {
        public const int MaxOptions = 16;
        public const int MaxExtraKnownPrefabs = 256;

        public byte CrewMode; // 0 = SoloTeams, 1 = SingleCrew
        public byte DefaultRegion;
        public SpawnOptionDto[] Options = Array.Empty<SpawnOptionDto>();
        public bool AllowOldCharacters;
        public int[] ExtraKnownPrefabs = Array.Empty<int>();

        public MsgType Type => MsgType.SpawnOptions;

        public void Serialize(NetDataWriter w)
        {
            w.Put(CrewMode);
            w.Put(DefaultRegion);
            SpawnOptionDto[] options = Options ?? Array.Empty<SpawnOptionDto>();
            if (options.Length > MaxOptions)
                throw new InvalidDataException("SpawnOptions count exceeds limit");
            w.Put((ushort)options.Length);
            for (int i = 0; i < options.Length; i++)
                (options[i] ?? new SpawnOptionDto()).Write(w);

            int[] extra = ExtraKnownPrefabs ?? Array.Empty<int>();
            if (extra.Length > MaxExtraKnownPrefabs)
                throw new InvalidDataException("SpawnOptions ExtraKnownPrefabs exceeds limit");
            byte flags = (byte)((AllowOldCharacters ? 1 : 0) | (extra.Length > 0 ? 2 : 0));
            if (flags != 0)
            {
                w.Put(flags);
                if (extra.Length > 0)
                {
                    w.Put((ushort)extra.Length);
                    for (int i = 0; i < extra.Length; i++)
                    {
                        if (extra[i] <= 0)
                            throw new InvalidDataException("SpawnOptions ExtraKnownPrefabs must be positive");
                        w.Put(extra[i]);
                    }
                }
            }
        }

        public void Deserialize(NetDataReader r)
        {
            AllowOldCharacters = false;
            ExtraKnownPrefabs = Array.Empty<int>();
            CrewMode = r.GetByte();
            DefaultRegion = r.GetByte();
            int count = BubbleWire.ReadCheckedCount(r, MaxOptions, 32);
            Options = count == 0 ? Array.Empty<SpawnOptionDto>() : new SpawnOptionDto[count];
            for (int i = 0; i < count; i++)
                Options[i] = SpawnOptionDto.Read(r);

            if (r.AvailableBytes > 0)
            {
                byte flags = r.GetByte();
                if (flags == 0 || (flags & ~3) != 0)
                    throw new InvalidDataException("Invalid SpawnOptions trailer flags");
                AllowOldCharacters = (flags & 1) != 0;
                if ((flags & 2) != 0)
                {
                    int extraCount = BubbleWire.ReadCheckedCount(r, MaxExtraKnownPrefabs, sizeof(int));
                    if (extraCount <= 0)
                        throw new InvalidDataException("Empty SpawnOptions ExtraKnownPrefabs");
                    var extra = new int[extraCount];
                    for (int i = 0; i < extraCount; i++)
                    {
                        extra[i] = r.GetInt();
                        if (extra[i] <= 0)
                            throw new InvalidDataException("Invalid SpawnOptions ExtraKnownPrefabs entry");
                    }
                    ExtraKnownPrefabs = extra;
                }
                if (r.AvailableBytes != 0)
                    throw new InvalidDataException("Unexpected trailing bytes in SpawnOptions");
            }
        }
    }

    public sealed class SpawnSelectMsg : INetMessage
    {
        public byte OptionId;
        public byte Kind;
        public byte Region;
        public Guid VesselId;
        public LegacyCharacterImportDto LegacyCharacter;

        public MsgType Type => MsgType.SpawnSelect;

        public void Serialize(NetDataWriter w)
        {
            w.Put(OptionId);
            w.Put(Kind);
            w.Put(Region);
            BubbleWire.PutGuid(w, VesselId);
            if (LegacyCharacter != null)
            {
                w.Put((byte)1);
                LegacyCharacter.Write(w);
            }
        }

        public void Deserialize(NetDataReader r)
        {
            LegacyCharacter = null;
            OptionId = r.GetByte();
            Kind = r.GetByte();
            Region = r.GetByte();
            VesselId = BubbleWire.ReadGuid(r);
            if (r.AvailableBytes > 0)
            {
                byte tag = r.GetByte();
                if (tag != 1)
                    throw new InvalidDataException("Unsupported SpawnSelect trailer tag");
                LegacyCharacter = LegacyCharacterImportDto.Read(r);
                if (r.AvailableBytes != 0)
                    throw new InvalidDataException("Unexpected trailing bytes in SpawnSelect");
            }
        }
    }

    public sealed class CrewMemberDto
    {
        public Guid PlayerId;
        public string Name = "";
        public uint OnlineNetId;
        public bool Online;
        public bool IsLeader;
        public ushort AboardBoatIndex;
        public string LocationHint = "";

        internal void Write(NetDataWriter w)
        {
            BubbleWire.PutGuid(w, PlayerId);
            BubbleWire.PutBoundedString(w, Name, 64);
            w.Put(OnlineNetId);
            w.Put(Online);
            w.Put(IsLeader);
            w.Put(AboardBoatIndex);
            BubbleWire.PutBoundedString(w, LocationHint, 64);
        }

        internal static CrewMemberDto Read(NetDataReader r)
        {
            return new CrewMemberDto
            {
                PlayerId = BubbleWire.ReadGuid(r),
                Name = BubbleWire.ReadBoundedString(r, 64),
                OnlineNetId = r.GetUInt(),
                Online = r.GetBool(),
                IsLeader = r.GetBool(),
                AboardBoatIndex = r.GetUShort(),
                LocationHint = BubbleWire.ReadBoundedString(r, 64),
            };
        }
    }

    public sealed class BoatCrewOwnerDto
    {
        public ushort BoatIndex;
        public Guid VesselId;
        public int PrefabIndex;
        public Guid OwnerCrewId;
        public string OwnerName = "";
        public string VesselName = "";
        public int SellRefundGold;
        public bool IsPersonalOwner, PrivateControls;
        public string LocationHint = "";

        internal void Write(NetDataWriter w)
        {
            w.Put(BoatIndex);
            BubbleWire.PutGuid(w, VesselId);
            w.Put(PrefabIndex);
            BubbleWire.PutGuid(w, OwnerCrewId);
            BubbleWire.PutBoundedString(w, OwnerName, 48);
            BubbleWire.PutBoundedString(w, VesselName, 48);
            w.Put(SellRefundGold);
            BubbleWire.PutBoundedString(w, LocationHint, 64);
            w.Put(IsPersonalOwner);
            w.Put(PrivateControls);
        }

        internal static BoatCrewOwnerDto Read(NetDataReader r)
        {
            ushort boatIndex = r.GetUShort();
            Guid vesselId = BubbleWire.ReadGuid(r);
            int prefabIndex = r.GetInt();
            Guid ownerCrewId = BubbleWire.ReadGuid(r);
            string ownerName = BubbleWire.ReadBoundedString(r, 48);
            string vesselName = BubbleWire.ReadBoundedString(r, 48);
            if (r.AvailableBytes < sizeof(int))
                throw new InvalidDataException("Truncated BoatCrewOwnerDto SellRefundGold");
            int sellRefundGold = r.GetInt();
            string locationHint = BubbleWire.ReadBoundedString(r, 64);

            return new BoatCrewOwnerDto
            {
                BoatIndex = boatIndex,
                VesselId = vesselId,
                PrefabIndex = prefabIndex,
                OwnerCrewId = ownerCrewId,
                OwnerName = ownerName,
                VesselName = vesselName,
                SellRefundGold = sellRefundGold,
                LocationHint = locationHint,
                IsPersonalOwner = r.GetBool(),
                PrivateControls = r.GetBool(),
            };
        }
    }

    public sealed class OnlinePlayerEntryDto
    {
        public Guid PlayerId;
        public uint NetId;
        public string Name = "";
        public Guid CrewId;
        public string CrewName = "";
        public bool IsSolo;
        public const ushort UnknownPing = ushort.MaxValue;
        public ushort PingMs = UnknownPing;

        internal void Write(NetDataWriter w)
        {
            BubbleWire.PutGuid(w, PlayerId);
            w.Put(NetId);
            BubbleWire.PutBoundedString(w, Name, 64);
            BubbleWire.PutGuid(w, CrewId);
            BubbleWire.PutBoundedString(w, CrewName, 48);
            w.Put(IsSolo);
            w.Put(PingMs);
        }

        internal static OnlinePlayerEntryDto Read(NetDataReader r)
        {
            return new OnlinePlayerEntryDto
            {
                PlayerId = BubbleWire.ReadGuid(r),
                NetId = r.GetUInt(),
                Name = BubbleWire.ReadBoundedString(r, 64),
                CrewId = BubbleWire.ReadGuid(r),
                CrewName = BubbleWire.ReadBoundedString(r, 48),
                IsSolo = r.GetBool(),
                PingMs = r.GetUShort(),
            };
        }
    }

    public sealed class CrewInviteDto
    {
        public uint InviteId;
        public Guid FromPlayerId;
        public string FromPlayerName = "";
        public Guid CrewId;
        public string CrewName = "";
        public bool UseSharedTreasury;

        internal void Write(NetDataWriter w)
        {
            w.Put(InviteId);
            BubbleWire.PutGuid(w, FromPlayerId);
            BubbleWire.PutBoundedString(w, FromPlayerName, 64);
            BubbleWire.PutGuid(w, CrewId);
            BubbleWire.PutBoundedString(w, CrewName, 48);
            w.Put(UseSharedTreasury);
        }

        internal static CrewInviteDto Read(NetDataReader r)
        {
            return new CrewInviteDto
            {
                InviteId = r.GetUInt(),
                FromPlayerId = BubbleWire.ReadGuid(r),
                FromPlayerName = BubbleWire.ReadBoundedString(r, 64),
                CrewId = BubbleWire.ReadGuid(r),
                CrewName = BubbleWire.ReadBoundedString(r, 48),
                UseSharedTreasury = r.GetBool(),
            };
        }
    }

    public sealed class ItemOwnershipMsg : INetMessage
    {
        public uint ItemId;
        public Guid Owner;
        public byte Mode;
        public int MissionIndex = -1;
        public MsgType Type => MsgType.ItemOwnership;

        public void Serialize(NetDataWriter w)
        {
            w.Put(ItemId);
            BubbleWire.PutGuid(w, Owner);
            w.Put(Mode);
            w.Put(MissionIndex);
        }

        public void Deserialize(NetDataReader r)
        {
            ItemId = r.GetUInt();
            Owner = BubbleWire.ReadGuid(r);
            Mode = r.GetByte();
            MissionIndex = r.GetInt();
            if (Mode > 2) throw new InvalidDataException("Invalid item access");
        }
    }

    public sealed class PublicTeamDto
    {
        public Guid CrewId;
        public string Name = "";
        public string LeaderName = "";
        public byte MemberCount;
        public byte JoinPolicy;
        public bool Shared;
        public bool Applied;
    }

    public sealed class CrewRosterStateMsg : INetMessage
    {
        public const int MaxMembers = MaxOnlinePlayers; // a team may hold the whole server
        public const int MaxTeams = MaxOnlinePlayers;
        // Room for other crews' distant boats. The viewer's own fleet is always complete.
        public const int MaxBoats = 512;
        internal const int MaxBoatRows = ushort.MaxValue;
        private const int MaxBoatRowBytes = 600;
        public const int MaxOnlinePlayers = 250;
        // A full fleet plus 250 online players and multibyte names can exceed 128 KiB.
        internal const int MaxWireBytes = 512 * 1024 + MaxBoatRows * MaxBoatRowBytes;
        public const int MaxInvites = 16;
        public byte JoinPolicy;
        public byte OwnershipPolicy;
        public byte SoloMissions;
        public PublicTeamDto[] Teams = Array.Empty<PublicTeamDto>();
        public CrewMemberDto[] Applications = Array.Empty<CrewMemberDto>();

        public byte CrewMode;
        public bool AllowCrewVesselTeleport;
        public bool LockVesselsToCrew;
        public bool PassOutRecoverToPort;
        public bool ShopsOpenAtNight;
        public bool ViewerIsAdmin;
        public Guid LocalPlayerId;
        public Guid CrewId;
        public string CrewName = "";
        public Guid LeaderPlayerId;
        public bool IsSoloCrew;
        public bool UseSharedTreasury;
        public bool CanClaimStarterBoat;
        public int[] Treasury = new int[4];
        public int[] PersonalCurrencies = new int[4];
        public int[] PersonalReserve = new int[4];
        public CrewMemberDto[] Members = Array.Empty<CrewMemberDto>();
        public ushort[] CrewBoatIndices = Array.Empty<ushort>();
        public BoatCrewOwnerDto[] BoatOwners = Array.Empty<BoatCrewOwnerDto>();
        public OnlinePlayerEntryDto[] OnlinePlayers = Array.Empty<OnlinePlayerEntryDto>();
        public CrewInviteDto[] PendingInvites = Array.Empty<CrewInviteDto>();

        public MsgType Type => MsgType.CrewRosterState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(CrewMode);
            w.Put(AllowCrewVesselTeleport);
            w.Put(LockVesselsToCrew);
            w.Put(ViewerIsAdmin);
            BubbleWire.PutGuid(w, LocalPlayerId);
            BubbleWire.PutGuid(w, CrewId);
            BubbleWire.PutBoundedString(w, CrewName, 48);
            BubbleWire.PutGuid(w, LeaderPlayerId);
            w.Put(IsSoloCrew);
            w.Put(UseSharedTreasury);
            w.Put(CanClaimStarterBoat);
            WriteCurrencyArray(w, Treasury);
            WriteCurrencyArray(w, PersonalCurrencies);
            WriteCurrencyArray(w, PersonalReserve);

            CrewMemberDto[] members = Members ?? Array.Empty<CrewMemberDto>();
            ushort[] crewBoats = CrewBoatIndices ?? Array.Empty<ushort>();
            BoatCrewOwnerDto[] boatOwners = BoatOwners ?? Array.Empty<BoatCrewOwnerDto>();
            OnlinePlayerEntryDto[] onlinePlayers = OnlinePlayers ?? Array.Empty<OnlinePlayerEntryDto>();
            CrewInviteDto[] invites = PendingInvites ?? Array.Empty<CrewInviteDto>();

            if (members.Length > MaxMembers || crewBoats.Length > MaxBoatRows || boatOwners.Length > MaxBoatRows ||
                onlinePlayers.Length > MaxOnlinePlayers || invites.Length > MaxInvites)
                throw new InvalidDataException("CrewRosterState array exceeds limit");

            w.Put((ushort)members.Length);
            for (int i = 0; i < members.Length; i++) (members[i] ?? new CrewMemberDto()).Write(w);

            w.Put((ushort)crewBoats.Length);
            for (int i = 0; i < crewBoats.Length; i++) w.Put(crewBoats[i]);

            w.Put((ushort)boatOwners.Length);
            for (int i = 0; i < boatOwners.Length; i++) (boatOwners[i] ?? new BoatCrewOwnerDto()).Write(w);

            w.Put((ushort)onlinePlayers.Length);
            for (int i = 0; i < onlinePlayers.Length; i++) (onlinePlayers[i] ?? new OnlinePlayerEntryDto()).Write(w);

            w.Put((ushort)invites.Length);
            for (int i = 0; i < invites.Length; i++) (invites[i] ?? new CrewInviteDto()).Write(w);
            w.Put(JoinPolicy);
            w.Put(OwnershipPolicy);
            w.Put(SoloMissions);
            PublicTeamDto[] teams = Teams ?? Array.Empty<PublicTeamDto>();
            CrewMemberDto[] applications = Applications ?? Array.Empty<CrewMemberDto>();
            if (teams.Length > MaxTeams || applications.Length > 16) throw new InvalidDataException("Team list too large");
            w.Put((ushort)teams.Length);
            foreach (var rawTeam in teams)
            {
                var team = rawTeam ?? new PublicTeamDto();
                BubbleWire.PutGuid(w, team.CrewId);
                BubbleWire.PutBoundedString(w, team.Name, 48);
                BubbleWire.PutBoundedString(w, team.LeaderName, 32);
                w.Put(team.MemberCount);
                w.Put(team.JoinPolicy);
                w.Put(team.Shared);
                w.Put(team.Applied);
            }
            w.Put((ushort)applications.Length);
            foreach (var applicant in applications) (applicant ?? new CrewMemberDto()).Write(w);
            byte rules = (byte)((PassOutRecoverToPort ? 1 : 0) | (ShopsOpenAtNight ? 2 : 0));
            if (rules != 0) w.Put(rules);
        }

        public void Deserialize(NetDataReader r)
        {
            CrewMode = r.GetByte();
            AllowCrewVesselTeleport = r.GetBool();
            LockVesselsToCrew = r.GetBool();
            ViewerIsAdmin = r.GetBool();
            LocalPlayerId = BubbleWire.ReadGuid(r);
            CrewId = BubbleWire.ReadGuid(r);
            CrewName = BubbleWire.ReadBoundedString(r, 48);
            LeaderPlayerId = BubbleWire.ReadGuid(r);
            IsSoloCrew = r.GetBool();
            UseSharedTreasury = r.GetBool();
            CanClaimStarterBoat = r.GetBool();
            Treasury = ReadCurrencyArray(r);
            PersonalCurrencies = ReadCurrencyArray(r);
            PersonalReserve = ReadCurrencyArray(r);

            int memberCount = BubbleWire.ReadCheckedCount(r, MaxMembers, 28);
            Members = memberCount == 0 ? Array.Empty<CrewMemberDto>() : new CrewMemberDto[memberCount];
            for (int i = 0; i < memberCount; i++) Members[i] = CrewMemberDto.Read(r);

            int crewBoatCount = BubbleWire.ReadCheckedCount(r, MaxBoatRows, sizeof(ushort));
            CrewBoatIndices = crewBoatCount == 0 ? Array.Empty<ushort>() : new ushort[crewBoatCount];
            for (int i = 0; i < crewBoatCount; i++) CrewBoatIndices[i] = r.GetUShort();

            int ownerCount = BubbleWire.ReadCheckedCount(r, MaxBoatRows, 48);
            BoatOwners = ownerCount == 0 ? Array.Empty<BoatCrewOwnerDto>() : new BoatCrewOwnerDto[ownerCount];
            for (int i = 0; i < ownerCount; i++) BoatOwners[i] = BoatCrewOwnerDto.Read(r);

            int onlineCount = BubbleWire.ReadCheckedCount(r, MaxOnlinePlayers, 43);
            OnlinePlayers = onlineCount == 0 ? Array.Empty<OnlinePlayerEntryDto>() : new OnlinePlayerEntryDto[onlineCount];
            for (int i = 0; i < onlineCount; i++) OnlinePlayers[i] = OnlinePlayerEntryDto.Read(r);

            int inviteCount = BubbleWire.ReadCheckedCount(r, MaxInvites, 41);
            PendingInvites = inviteCount == 0 ? Array.Empty<CrewInviteDto>() : new CrewInviteDto[inviteCount];
            for (int i = 0; i < inviteCount; i++) PendingInvites[i] = CrewInviteDto.Read(r);
            JoinPolicy = r.GetByte();
            OwnershipPolicy = r.GetByte();
            if (JoinPolicy > 2 || OwnershipPolicy > 2)
                throw new InvalidDataException("Invalid team or ownership policy");
            SoloMissions = r.GetByte();
            Teams = new PublicTeamDto[BubbleWire.ReadCheckedCount(r, MaxTeams, 24)];
            for (int i = 0; i < Teams.Length; i++)
            {
                var team = new PublicTeamDto
                {
                    CrewId = BubbleWire.ReadGuid(r),
                    Name = BubbleWire.ReadBoundedString(r, 48),
                    LeaderName = BubbleWire.ReadBoundedString(r, 32),
                    MemberCount = r.GetByte(),
                    JoinPolicy = r.GetByte(),
                    Shared = r.GetBool(),
                    Applied = r.GetBool(),
                };
                if (team.JoinPolicy > 2) throw new InvalidDataException("Invalid public team join policy");
                Teams[i] = team;
            }
            Applications = new CrewMemberDto[BubbleWire.ReadCheckedCount(r, 16, 28)];
            for (int i = 0; i < Applications.Length; i++) Applications[i] = CrewMemberDto.Read(r);
            PassOutRecoverToPort = false;
            ShopsOpenAtNight = false;
            if (r.AvailableBytes > 0)
            {
                byte flags = r.GetByte();
                if (flags > 3 || r.AvailableBytes != 0)
                    throw new InvalidDataException("Invalid CrewRosterState trailing world rules");
                PassOutRecoverToPort = (flags & 1) != 0;
                ShopsOpenAtNight = (flags & 2) != 0;
            }
        }

        private static void WriteCurrencyArray(NetDataWriter w, int[] values)
        {
            for (int i = 0; i < 4; i++)
                w.Put(values != null && i < values.Length ? values[i] : 0);
        }

        private static int[] ReadCurrencyArray(NetDataReader r)
        {
            return new[] { r.GetInt(), r.GetInt(), r.GetInt(), r.GetInt() };
        }
    }

    public enum CrewActionKind : byte
    {
        CreateOrRename = 0,
        InvitePlayer = 1,
        AcceptInvite = 2,
        DeclineInvite = 3,
        LeaveToSolo = 4,
        KickMember = 5,
        PromoteLeader = 6,
        SetSharedTreasury = 7,
        DepositToTreasury = 8,
        TeleportToCrewVessel = 9,
        RenameVessel = 10,
        SellVessel = 11,
        TransferVesselToCrew = 12,
        WithdrawFromTreasury = 13,
        ClaimStarterSet = 14,
        ClaimStarterBoat = 15,
        JoinOpenTeam = 16,
        RequestJoinTeam = 17,
        ApproveJoinRequest = 18,
        DeclineJoinRequest = 19,
        SetJoinPolicy = 20,
        SetItemAccess = 21,
        SetVesselAccess = 22,
        RequestVesselRoster = 23,
        RefreshOnlineRoster = 24,
        CancelVesselTeleport = 25,
    }

    // Body-local, as captured from the native StarterSet. The server assigns identity and ownership.
    internal struct StarterItemTemplate
    {
        internal const int MaxCount = 32;
        internal int PrefabIndex;
        internal Vector3 BoatLocalPos;
        internal Quaternion BoatLocalRot;
        internal float Amount, Health;
    }

    public sealed class CrewActionRequestMsg : INetMessage
    {
        public CrewActionKind Action;
        public Guid TargetCrewId;
        public uint TargetItemId;
        public Guid TargetPlayerId;
        public Guid TargetVesselId;
        public uint InviteId;
        public string TextArg = "";
        public bool BoolArg;
        public byte CurrencyRegion;
        public int Amount;
        public ushort TargetBoatIndex;

        public MsgType Type => MsgType.CrewActionRequest;
        internal StarterItemTemplate[] StarterItems;

        public void Serialize(NetDataWriter w)
        {
            w.Put((byte)Action);
            BubbleWire.PutGuid(w, TargetCrewId);
            w.Put(TargetItemId);
            BubbleWire.PutGuid(w, TargetPlayerId);
            BubbleWire.PutGuid(w, TargetVesselId);
            w.Put(InviteId);
            BubbleWire.PutBoundedString(w, TextArg, 48);
            w.Put(BoolArg);
            w.Put(CurrencyRegion);
            w.Put(Amount);
            w.Put(TargetBoatIndex);
            if (StarterItems == null) return; // Legacy 143 claim.
            if (Action != CrewActionKind.ClaimStarterSet || StarterItems.Length == 0 ||
                StarterItems.Length > StarterItemTemplate.MaxCount)
                throw new InvalidDataException("Invalid starter set.");
            w.Put((byte)StarterItems.Length);
            foreach (var item in StarterItems)
            {
                w.Put(item.PrefabIndex);
                w.PutVector3(item.BoatLocalPos);
                w.PutQuaternion(item.BoatLocalRot);
                w.Put(item.Amount);
                w.Put(item.Health);
            }
        }

        public void Deserialize(NetDataReader r)
        {
            Action = (CrewActionKind)r.GetByte();
            TargetCrewId = BubbleWire.ReadGuid(r);
            TargetItemId = r.GetUInt();
            TargetPlayerId = BubbleWire.ReadGuid(r);
            TargetVesselId = BubbleWire.ReadGuid(r);
            InviteId = r.GetUInt();
            TextArg = BubbleWire.ReadBoundedString(r, 48);
            BoolArg = r.GetBool();
            CurrencyRegion = r.GetByte();
            Amount = r.GetInt();
            if (r.AvailableBytes < sizeof(ushort))
                throw new InvalidDataException("Truncated CrewActionRequestMsg TargetBoatIndex");
            TargetBoatIndex = r.GetUShort();
            StarterItems = null;
            if (Action != CrewActionKind.ClaimStarterSet || r.AvailableBytes == 0) return;
            int count = r.GetByte();
            const int itemBytes = sizeof(int) + 9 * sizeof(float);
            if (count == 0 || count > StarterItemTemplate.MaxCount || r.AvailableBytes != count * itemBytes)
                throw new InvalidDataException("Invalid starter set length.");
            StarterItems = new StarterItemTemplate[count];
            for (int i = 0; i < count; i++)
                StarterItems[i] = new StarterItemTemplate
                {
                    PrefabIndex = r.GetInt(), BoatLocalPos = r.GetVector3(),
                    BoatLocalRot = r.GetQuaternion(), Amount = r.GetFloat(), Health = r.GetFloat()
                };
        }
    }

    public enum CrewMissionOp : byte
    {
        SyncSnapshot = 0,
        AcceptOrUpdateSlot = 1,
        AbandonSlot = 2,
        DeliverCargo = 3,
        RequestFullState = 4,
    }

    public sealed class CrewMissionRequestMsg : INetMessage
    {
        public const int MaxMissions = 5;

        public Guid SourceCrewId;
        public MissionEntry[] BaseMissions = Array.Empty<MissionEntry>();
        public CrewMissionOp Op;
        public MissionEntry[] Missions = Array.Empty<MissionEntry>();
        public byte Slot;
        public int DeliveredIncrement;
        public int RewardAmount;
        public byte CurrencyRegion;
        public byte RepRegion;
        public int RepAmount;
        public bool MissionCompleted;

        public Guid FreightId;

        public MsgType Type => MsgType.CrewMissionRequest;

        public void Serialize(NetDataWriter w)
        {
            BubbleWire.PutGuid(w, SourceCrewId);
            MissionEntry[] baseList = BaseMissions ?? Array.Empty<MissionEntry>();
            if (baseList.Length > MaxMissions) throw new InvalidDataException("Too many baseline missions");
            w.Put((byte)baseList.Length);
            foreach (var mission in baseList) WriteMissionEntry(w, mission);
            w.Put((byte)Op);
            MissionEntry[] list = Missions ?? Array.Empty<MissionEntry>();
            if (list.Length > MaxMissions)
                throw new InvalidDataException("CrewMissionRequest count exceeds limit");
            w.Put((byte)list.Length);
            for (int i = 0; i < list.Length; i++)
                WriteMissionEntry(w, list[i]);
            w.Put(Slot);
            w.Put(DeliveredIncrement);
            w.Put(RewardAmount);
            w.Put(CurrencyRegion);
            w.Put(RepRegion);
            w.Put(RepAmount);
            w.Put(MissionCompleted);
            if (FreightId != Guid.Empty) BubbleWire.PutGuid(w, FreightId);
        }

        public void Deserialize(NetDataReader r)
        {
            SourceCrewId = BubbleWire.ReadGuid(r);
            int baselineCount = r.GetByte();
            if (baselineCount > MaxMissions || baselineCount * 48 > r.AvailableBytes)
                throw new InvalidDataException("Too many baseline missions");
            BaseMissions = baselineCount == 0 ? Array.Empty<MissionEntry>() : new MissionEntry[baselineCount];
            for (int i = 0; i < baselineCount; i++) BaseMissions[i] = ReadMissionEntry(r);
            Op = (CrewMissionOp)r.GetByte();
            int count = r.GetByte();
            if (count > MaxMissions || count * 48 > r.AvailableBytes)
                throw new InvalidDataException("CrewMissionRequest count exceeds limit or remaining payload");
            Missions = count == 0 ? Array.Empty<MissionEntry>() : new MissionEntry[count];
            for (int i = 0; i < count; i++)
                Missions[i] = ReadMissionEntry(r);
            Slot = r.GetByte();
            DeliveredIncrement = r.GetInt();
            RewardAmount = r.GetInt();
            CurrencyRegion = r.GetByte();
            RepRegion = r.GetByte();
            RepAmount = r.GetInt();
            MissionCompleted = r.GetBool();
            FreightId = Guid.Empty;
            if (r.AvailableBytes != 0 && (r.AvailableBytes != 16 || (FreightId = BubbleWire.ReadGuid(r)) == Guid.Empty))
                throw new InvalidDataException("Invalid freight identity.");
        }

        internal static void WriteMissionEntry(NetDataWriter w, MissionEntry m)
        {
            w.Put(m.MissionIndex);
            w.Put(m.OriginPort);
            w.Put(m.DestinationPort);
            w.Put(m.GoodPrefabIndex);
            w.Put(m.GoodCount);
            w.Put(m.TotalPrice);
            w.Put(m.InsuranceLevel);
            w.Put(m.Distance);
            w.Put(m.DeliveredGoods);
            w.Put(m.DueDay);
            w.Put(m.ModModifiers);
            w.Put(m.ModFlags);
            w.Put(m.ModOffered);
            w.Put(m.PostalKind);
            w.Put(m.PostalTab);
            BubbleWire.PutBoundedString(w, m.PostalLetterId, 512);
        }

        internal static MissionEntry ReadMissionEntry(NetDataReader r)
        {
            var entry = new MissionEntry
            {
                MissionIndex = r.GetByte(),
                OriginPort = r.GetInt(),
                DestinationPort = r.GetInt(),
                GoodPrefabIndex = r.GetInt(),
                GoodCount = r.GetInt(),
                TotalPrice = r.GetInt(),
                InsuranceLevel = r.GetFloat(),
                Distance = r.GetFloat(),
                DeliveredGoods = r.GetInt(),
                DueDay = r.GetInt(),
                ModModifiers = r.GetInt(),
                ModFlags = r.GetByte(),
                ModOffered = r.GetInt(),
                PostalKind = r.GetByte(),
                PostalTab = r.GetByte(),
            };
            string postalId = BubbleWire.ReadBoundedString(r, 512);
            entry.PostalLetterId = string.IsNullOrEmpty(postalId) ? null : postalId;
            return entry;
        }
    }

    public sealed class CrewMissionStateMsg : INetMessage
    {
        public const int MaxMissions = 5;

        public Guid CrewId;
        public uint Revision;
        public MissionEntry[] Missions = Array.Empty<MissionEntry>();
        public bool HasRewardNotice;
        public int RewardAmount;
        public byte CurrencyRegion;
        public byte RepRegion;
        public int RepAmount;
        public bool MissionCompleted;

        public const int NativeReputationRegions = 4;
        public ulong ReputationGeneration;
        public int[] AbsoluteReputation;

        public Guid[] FreightIds;

        // Versioned, negotiated tail. Empty arrays are exact negatives for a
        // bound slot; a null table means an older server gave no exact identity.
        private const uint FreightCargoTag = 0x31494346u; // FCI1
        private const int MaxFreightItems = 256;
        public uint[][] FreightCargoItemIds;

        public MsgType Type => MsgType.CrewMissionState;

        public void Serialize(NetDataWriter w)
        {
            BubbleWire.PutGuid(w, CrewId);
            w.Put(Revision);
            MissionEntry[] list = Missions ?? Array.Empty<MissionEntry>();
            if (list.Length > MaxMissions)
                throw new InvalidDataException("CrewMissionState count exceeds limit");
            w.Put((byte)list.Length);
            for (int i = 0; i < list.Length; i++)
                CrewMissionRequestMsg.WriteMissionEntry(w, list[i]);
            w.Put(HasRewardNotice);
            w.Put(RewardAmount);
            w.Put(CurrencyRegion);
            w.Put(RepRegion);
            w.Put(RepAmount);
            w.Put(MissionCompleted);
            if (FreightIds != null)
            {
                if (FreightIds.Length != MaxMissions) throw new InvalidDataException("Invalid freight identities.");
                foreach (var id in FreightIds) BubbleWire.PutGuid(w, id);
            }
            if (FreightCargoItemIds != null)
            {
                if (FreightIds == null || FreightCargoItemIds.Length != MaxMissions)
                    throw new InvalidDataException("Exact freight cargo requires the journal's freight identities.");
                w.Put(FreightCargoTag);
                var seen = new HashSet<uint>();
                for (int i = 0; i < MaxMissions; i++)
                {
                    uint[] ids = FreightCargoItemIds[i] ?? Array.Empty<uint>();
                    ValidateFreightCargoCount(FreightIds[i], ids.Length);
                    w.Put((ushort)ids.Length);
                    foreach (uint id in ids)
                    {
                        if (id == 0 || !seen.Add(id)) throw new InvalidDataException("Invalid freight cargo identity.");
                        w.Put(id);
                    }
                }
            }
            if (ReputationGeneration != 0)
            {
                if (AbsoluteReputation == null || AbsoluteReputation.Length != NativeReputationRegions)
                    throw new InvalidDataException("Invalid prepared mission reputation profile.");
                w.Put(ReputationGeneration);
                for (int i = 0; i < NativeReputationRegions; i++) w.Put(AbsoluteReputation[i]);
            }
        }

        public void Deserialize(NetDataReader r)
        {
            CrewId = BubbleWire.ReadGuid(r);
            Revision = r.GetUInt();
            int count = r.GetByte();
            if (count > MaxMissions || count * 48 > r.AvailableBytes)
                throw new InvalidDataException("CrewMissionState count exceeds limit or remaining payload");
            Missions = count == 0 ? Array.Empty<MissionEntry>() : new MissionEntry[count];
            for (int i = 0; i < count; i++)
                Missions[i] = CrewMissionRequestMsg.ReadMissionEntry(r);
            HasRewardNotice = r.GetBool();
            RewardAmount = r.GetInt();
            CurrencyRegion = r.GetByte();
            RepRegion = r.GetByte();
            RepAmount = r.GetInt();
            MissionCompleted = r.GetBool();
            ReputationGeneration = 0;
            AbsoluteReputation = null;
            FreightIds = null;
            FreightCargoItemIds = null;
            if (r.AvailableBytes >= MaxMissions * 16)
            {
                FreightIds = new Guid[MaxMissions];
                for (int i = 0; i < MaxMissions; i++) FreightIds[i] = BubbleWire.ReadGuid(r);
            }
            const int repBytes = sizeof(ulong) + NativeReputationRegions * sizeof(int);
            // The tagged membership length is 4 + 5 * 2 + N * 4, so it
            // cannot be mistaken for the old 24-byte reputation-only tail.
            if (r.AvailableBytes > 0 && r.AvailableBytes != repBytes)
            {
                if (FreightIds == null || r.AvailableBytes < sizeof(uint) + MaxMissions * sizeof(ushort) ||
                    r.GetUInt() != FreightCargoTag)
                    throw new InvalidDataException("Invalid freight cargo projection.");
                FreightCargoItemIds = new uint[MaxMissions][];
                var seen = new HashSet<uint>();
                for (int i = 0; i < MaxMissions; i++)
                {
                    int n = r.GetUShort();
                    ValidateFreightCargoCount(FreightIds[i], n);
                    if (n * sizeof(uint) + (MaxMissions - i - 1) * sizeof(ushort) > r.AvailableBytes)
                        throw new InvalidDataException("Truncated freight cargo projection.");
                    uint[] ids = n == 0 ? Array.Empty<uint>() : new uint[n];
                    for (int j = 0; j < n; j++)
                    {
                        ids[j] = r.GetUInt();
                        if (ids[j] == 0 || !seen.Add(ids[j])) throw new InvalidDataException("Invalid freight cargo identity.");
                    }
                    FreightCargoItemIds[i] = ids;
                }
            }
            if (r.AvailableBytes == 0) return;
            if (r.AvailableBytes != repBytes)
                throw new InvalidDataException("Invalid prepared mission reputation profile size.");
            ReputationGeneration = r.GetULong();
            if (ReputationGeneration == 0) throw new InvalidDataException("Missing reputation generation.");
            AbsoluteReputation = new int[NativeReputationRegions];
            for (int i = 0; i < NativeReputationRegions; i++)
            {
                int rep = r.GetInt();
                if (rep < 0 || rep > 999999) throw new InvalidDataException("Invalid native reputation value.");
                AbsoluteReputation[i] = rep;
            }
        }

        private static void ValidateFreightCargoCount(Guid freight, int count)
        {
            if (count > MaxFreightItems || (freight == Guid.Empty && count != 0))
                throw new InvalidDataException("Invalid freight cargo count.");
        }
    }
}
