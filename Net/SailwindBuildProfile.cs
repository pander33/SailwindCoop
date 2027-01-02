using System;

namespace SailwindCoop.Net
{
    [Flags]
    internal enum SailwindBuildCapability : ushort
    {
        None = 0,
        PaidCart = 1 << 0,
        VanillaWarehouse = 1 << 1,
        VanillaShelf = 1 << 2,
        VanillaMissionScene = 1 << 3,
        CarrierFees = 1 << 4,
        EconomyNativeQuotes = 1 << 5,
        EconomyMarketContinuation = 1 << 6,
        EconomyTraderFleet = 1 << 7,
        NativeConsumptionV1 = 1 << 8,
        DeckCharts = 1 << 9,
        NativeWater = 1 << 10,
        NativeCaulk = 1 << 11,
    }

    /// <summary>Exact local game and data identities. Does not read the file system
    /// or use Unity. A known version is not a grant for every feature.</summary>
    internal sealed class SailwindBuildProfile
    {
        internal const string Assembly102 = "218c096056c1838ac54bd9fa1a059b8bdd83549fa5ed3d5060739bcb134c6ec4";
        internal const string Assembly103 = "812a5ce320d8acec4e000467c263b8cc1c72d66895dd82a4180290ec8ba1883d";
        internal const string Assembly104 = "60ba92ab8ef83293a3b77a8f859f24c60bce1a3d9c2fcec29068c61f21e85706";

        internal const string Assembly105 = "3721a35947d2ea75803a34d3e8f02a723e85bbd7ee191a3f7c19af2fccffeb71";
        internal const string Assembly106 = "27a7107c8c840ec02740e78dfb1e6f42f96ae5dc6f4493e3606a970733f5d08f";
        internal const string Metadata106 = "22f4276b9a7c8442426c8cc77bf60756c129aab4bd0f34b504c4fbf4f3816462";
        internal const string Assembly107 = "87d95676a47e1f31361f7ef46d9e319f38a00dfef46e77ca9768260d2c96cde8";
        internal const string Metadata107 = "5e590e36e826366c436f0c3e15e97928c89a2686fd4ba99500318958be74b16b";
        internal const SailwindBuildCapability SharedNative =
            SailwindBuildCapability.VanillaMissionScene | SailwindBuildCapability.NativeConsumptionV1 |
            SailwindBuildCapability.DeckCharts | SailwindBuildCapability.NativeWater | SailwindBuildCapability.NativeCaulk;
        private static readonly SailwindBuildProfile[] Profiles =
        {
            new SailwindBuildProfile("1.0.2", "27229928", Assembly102, "e49a7ee7-0714-42bd-9087-d7f424d2c13b",
                SailwindBuildCapability.PaidCart | SailwindBuildCapability.VanillaWarehouse | SailwindBuildCapability.VanillaShelf |
                SailwindBuildCapability.VanillaMissionScene | SailwindBuildCapability.CarrierFees | SailwindBuildCapability.EconomyNativeQuotes |
                SailwindBuildCapability.EconomyMarketContinuation | SailwindBuildCapability.EconomyTraderFleet,
                "d99ee3a127a404d7e455806a1ebdbac9806ea47af3f497fff3e8c30185094508",
                "b47b489be66e056e1e9ac2f53cebd46cf5f6bc247b8119c83c89c80266652bb4"),
            // Independent evidence: cart debit and input IL; warehouse UI/FX
            // and static catalog facts; native mission Port.region and trigger.
            // None of these qualifies shelves, managed tariffs or EO.
            new SailwindBuildProfile("1.0.3", "27456040", Assembly103, "4faf6eb3-f8f7-4713-af9c-79463d20a494",
                SailwindBuildCapability.PaidCart | SailwindBuildCapability.VanillaWarehouse |
                SailwindBuildCapability.VanillaMissionScene,
                "14b86e89a53e431dba255e63be6a9650f9f32f70e788678fd9f74cbfee39d0ad",
                "6e3db89d5266eee7ee6808ad2a9995df5706abfd762cb1294cfdabff85e4e6df"),
            // Steam 27491577: verified for native consumption and native mission methods and positions/regions
            // of the 32 catalog ports (Laguna 22..25 still use region 1).
            new SailwindBuildProfile("1.0.4", "27491577", Assembly104, "29728ed1-14bb-4b0b-b0e3-692350a8edfd",
                SharedNative,
                "e33ed83881a4b80dd655e02f15930fbb6b1a9df382a37971d2c23e46a8543b55",
                "3fe300a6466e58c3f89aed7ec2c83501df81356364490d511c8321cf03355b8a"),
            // 27539301: meals, water, chart and freight contracts re-surveyed separately.
            // No optional checkout or special save authoring is qualified by this row.
            new SailwindBuildProfile("1.0.5", "27539301", Assembly105, "2327da23-1c21-44fb-81e4-e9fab92b4c69",
                SharedNative,
                "4c058181f8c1d522cb0fce52752f95d1cf779bbb8f633c8f06b402d7bf4f3871",
                "7d17e6e7f7a49c5d78c42a824769daf6f30e2bb1981a2c6c6a13a07a5acf674e"),
            // 27613042: same five native contracts and 32 freight ports. No optional checkout grants.
            new SailwindBuildProfile("1.0.6", "27613042", Assembly106, "13f021ee-fed6-4005-b1a5-d0f7dbe59990",
                SharedNative,
                "328d3e1ac7c47bb341e2c64507b83a454dab728e2de8a6edcabe52ded0ebed9e",
                Metadata106),
            // 27660374: same five native contracts, 32 freight ports, and verified CargoCarrier PaidCart IL.
            // No CarrierFees, VanillaWarehouse, VanillaShelf or EconomyOverhaul grants.
            new SailwindBuildProfile("1.0.7", "27660374", Assembly107, "49688f5d-3fcb-4006-adf8-11d16422a6c2",
                SharedNative | SailwindBuildCapability.PaidCart,
                "ed1cc123b304a87374b3c677d29687e5a628aabe59af7e700042fee3d2f28f45",
                Metadata107),
        };

        internal readonly string GameVersion, SteamBuild, AssemblySha256;
        internal readonly string MissionSceneDigest, MissionMetadataDigest;
        internal readonly Guid ModuleId;
        private readonly SailwindBuildCapability _capabilities;

        private SailwindBuildProfile(string gameVersion, string steamBuild, string assembly, string moduleId,
            SailwindBuildCapability capabilities, string missionScene, string missionMetadata)
        {
            GameVersion = gameVersion;
            SteamBuild = steamBuild;
            AssemblySha256 = assembly;
            ModuleId = new Guid(moduleId);
            MissionSceneDigest = missionScene;
            MissionMetadataDigest = missionMetadata;
            _capabilities = capabilities;
        }

        internal bool Supports(SailwindBuildCapability required) =>
            required != SailwindBuildCapability.None && (_capabilities & required) == required;

        // A regular Hello does not attest a DLL. Use this only alongside
        // the independently negotiated feature bit, never as hash validation.
        internal static bool SupportsClaimedVersion(string gameVersion, SailwindBuildCapability required)
        {
            foreach (var profile in Profiles)
                if (string.Equals(profile.GameVersion, gameVersion, StringComparison.Ordinal) && profile.Supports(required))
                    return true;
            return false;
        }

        internal static bool IsNativePatchFamily(string label) =>
            !string.IsNullOrEmpty(label) && label.Length <= ModVersions.MaxLength &&
            ModVersions.TryParseGameFamily(label, out int major, out int minor) && major == 1 && minor == 0;

        // A negotiated adapter contract is the client's compatibility declaration,
        // not an attestation, identity or permission to write authoritative state.
        // Peers predating NCP1 retain only their existing qualified combinations.
        internal static bool AcceptsNative(string label, NativeDomainContract contract, SailwindBuildCapability feature)
        {
            if (contract == NativeDomainContract.None)
                return (label == "1.0.2" || label == "1.0.3" || label == "1.0.4") && SupportsClaimedVersion(label, feature);
            if (!IsNativePatchFamily(label) || (contract & ~NativeDomainContract.All) != 0) return false;
            var expected = feature == SailwindBuildCapability.NativeConsumptionV1 ? NativeDomainContract.Meals :
                feature == SailwindBuildCapability.NativeWater ? NativeDomainContract.Water :
                feature == SailwindBuildCapability.DeckCharts ? NativeDomainContract.Charts :
                feature == SailwindBuildCapability.VanillaMissionScene ? NativeDomainContract.Freight : NativeDomainContract.None;
            return expected != NativeDomainContract.None && (contract & expected) == expected;
        }

        internal static SailwindBuildProfile FindClient(string gameVersion, string assemblySha256)
        {
            if (string.IsNullOrEmpty(assemblySha256)) return null;
            foreach (var profile in Profiles)
                if (string.Equals(profile.GameVersion, gameVersion, StringComparison.Ordinal) &&
                    string.Equals(profile.AssemblySha256, assemblySha256, StringComparison.OrdinalIgnoreCase))
                    return profile;
            return null;
        }

        internal static SailwindBuildProfile FindCatalog(string gameVersion, string steamBuild, string assemblySha256)
        {
            var profile = FindClient(gameVersion, assemblySha256);
            return profile != null && string.Equals(profile.SteamBuild, steamBuild, StringComparison.Ordinal) ? profile : null;
        }
    }
}
