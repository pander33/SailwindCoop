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
    }

    /// <summary>Exact local game and data identities. Does not read the file system
    /// or use Unity. A known version is not a grant for every feature.</summary>
    internal sealed class SailwindBuildProfile
    {
        internal const string Assembly102 = "218c096056c1838ac54bd9fa1a059b8bdd83549fa5ed3d5060739bcb134c6ec4";
        internal const string Assembly103 = "812a5ce320d8acec4e000467c263b8cc1c72d66895dd82a4180290ec8ba1883d";

        private static readonly SailwindBuildProfile[] Profiles =
        {
            new SailwindBuildProfile("1.0.2", "27229928", Assembly102, "e49a7ee7-0714-42bd-9087-d7f424d2c13b",
                SailwindBuildCapability.PaidCart | SailwindBuildCapability.VanillaWarehouse | SailwindBuildCapability.VanillaShelf |
                SailwindBuildCapability.VanillaMissionScene | SailwindBuildCapability.CarrierFees | SailwindBuildCapability.EconomyNativeQuotes |
                SailwindBuildCapability.EconomyMarketContinuation | SailwindBuildCapability.EconomyTraderFleet),
            // Independent evidence: cart debit and input IL; warehouse UI/FX
            // and static catalog facts; native mission Port.region and trigger.
            // None of these qualifies shelves, managed tariffs or EO.
            new SailwindBuildProfile("1.0.3", "27456040", Assembly103, "4faf6eb3-f8f7-4713-af9c-79463d20a494",
                SailwindBuildCapability.PaidCart | SailwindBuildCapability.VanillaWarehouse |
                SailwindBuildCapability.VanillaMissionScene),
        };

        internal readonly string GameVersion, SteamBuild, AssemblySha256;
        internal readonly Guid ModuleId;
        private readonly SailwindBuildCapability _capabilities;

        private SailwindBuildProfile(string gameVersion, string steamBuild, string assembly, string moduleId,
            SailwindBuildCapability capabilities)
        {
            GameVersion = gameVersion;
            SteamBuild = steamBuild;
            AssemblySha256 = assembly;
            ModuleId = new Guid(moduleId);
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

        // HelloExt.GameBuild is the reported game version, not binary
        // attestation. Intersect this policy with the negotiated feature bits.
        internal static bool SupportsClaimedVersion(string gameVersion, SailwindBuildCapability required)
        {
            foreach (var profile in Profiles)
                if (string.Equals(profile.GameVersion, gameVersion, StringComparison.Ordinal))
                    return profile.Supports(required);
            return false;
        }

        internal static SailwindBuildProfile FindCatalog(string gameVersion, string steamBuild, string assemblySha256)
        {
            var profile = FindClient(gameVersion, assemblySha256);
            return profile != null && string.Equals(profile.SteamBuild, steamBuild, StringComparison.Ordinal) ? profile : null;
        }
    }
}
