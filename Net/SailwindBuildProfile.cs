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
    }

    /// <summary>Exact local game and data identities. Does not read the file system
    /// or use Unity. A known version is not a grant for every feature.</summary>
    internal sealed class SailwindBuildProfile
    {
        internal const string Assembly102 = "218c096056c1838ac54bd9fa1a059b8bdd83549fa5ed3d5060739bcb134c6ec4";
        internal const string Assembly103 = "812a5ce320d8acec4e000467c263b8cc1c72d66895dd82a4180290ec8ba1883d";
        internal const string Assembly104 = "60ba92ab8ef83293a3b77a8f859f24c60bce1a3d9c2fcec29068c61f21e85706";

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
                SailwindBuildCapability.VanillaMissionScene | SailwindBuildCapability.NativeConsumptionV1 | SailwindBuildCapability.DeckCharts,
                "e33ed83881a4b80dd655e02f15930fbb6b1a9df382a37971d2c23e46a8543b55",
                "3fe300a6466e58c3f89aed7ec2c83501df81356364490d511c8321cf03355b8a"),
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
