using System;
using SailwindCoop.Net;

internal static partial class Program
{
    private static void TestSailwindBuildProfiles()
    {
        var old = SailwindBuildProfile.FindCatalog("1.0.2", "27229928", SailwindBuildProfile.Assembly102.ToUpperInvariant());
        var next = SailwindBuildProfile.FindCatalog("1.0.3", "27456040", SailwindBuildProfile.Assembly103);
        var live = SailwindBuildProfile.FindCatalog("1.0.4", "27491577", SailwindBuildProfile.Assembly104);
        var current = SailwindBuildProfile.FindCatalog("1.0.5", "27539301", SailwindBuildProfile.Assembly105);
        Assert(live != null && live.ModuleId == new Guid("29728ed1-14bb-4b0b-b0e3-692350a8edfd") &&
            live.MissionSceneDigest.Length == 64 && live.MissionMetadataDigest.Length == 64,
            "1.0.4 has independent assembly, scene and metadata identities.");
        Assert(current != null && current.ModuleId == new Guid("2327da23-1c21-44fb-81e4-e9fab92b4c69") &&
            current.MissionSceneDigest != live.MissionSceneDigest && current.MissionMetadataDigest != live.MissionMetadataDigest,
            "1.0.5 has a separately surveyed assembly, scene and metadata.");

        var v106 = SailwindBuildProfile.FindCatalog("1.0.6", "27613042", SailwindBuildProfile.Assembly106);
        Assert(v106 != null && v106.ModuleId == new Guid("13f021ee-fed6-4005-b1a5-d0f7dbe59990") &&
            v106.MissionSceneDigest != current.MissionSceneDigest && v106.MissionMetadataDigest != current.MissionMetadataDigest &&
            SailwindBuildProfile.FindClient("1.0.6", SailwindBuildProfile.Assembly105) == null &&
            SailwindBuildProfile.FindCatalog("1.0.6", "27539301", SailwindBuildProfile.Assembly106) == null,
            "1.0.6 must match its own binary and survey.");

        var latest = SailwindBuildProfile.FindCatalog("1.0.7", "27660374", SailwindBuildProfile.Assembly107);
        Assert(latest != null && latest.ModuleId == new Guid("49688f5d-3fcb-4006-adf8-11d16422a6c2") &&
            latest.MissionSceneDigest != v106.MissionSceneDigest && latest.MissionMetadataDigest != v106.MissionMetadataDigest &&
            SailwindBuildProfile.FindClient("1.0.7", SailwindBuildProfile.Assembly106) == null &&
            SailwindBuildProfile.FindCatalog("1.0.7", "27613042", SailwindBuildProfile.Assembly107) == null,
            "1.0.7 must match its own binary and survey.");

        const SailwindBuildCapability qualifiedShared = SailwindBuildCapability.VanillaMissionScene |
            SailwindBuildCapability.NativeConsumptionV1 | SailwindBuildCapability.DeckCharts |
            SailwindBuildCapability.NativeWater | SailwindBuildCapability.NativeCaulk;
        foreach (var profile in new[] { live, current, v106 })
            foreach (SailwindBuildCapability feature in Enum.GetValues(typeof(SailwindBuildCapability)))
            {
                bool expected = feature != SailwindBuildCapability.None && (feature & qualifiedShared) == feature;
                Assert(profile.Supports(feature) == expected,
                    "the exact " + profile.GameVersion + " profile grants only independently verified capabilities: " + feature);
            }
        const SailwindBuildCapability qualified107 = qualifiedShared | SailwindBuildCapability.PaidCart;
        foreach (SailwindBuildCapability feature in Enum.GetValues(typeof(SailwindBuildCapability)))
        {
            bool expected = feature != SailwindBuildCapability.None && (feature & qualified107) == feature;
            Assert(latest.Supports(feature) == expected,
                "the exact 1.0.7 profile grants only independently verified capabilities (including PaidCart): " + feature);
        }
        var data = SailwindBuildCapability.VanillaWarehouse | SailwindBuildCapability.VanillaShelf |
            SailwindBuildCapability.VanillaMissionScene | SailwindBuildCapability.CarrierFees | SailwindBuildCapability.EconomyNativeQuotes |
            SailwindBuildCapability.EconomyMarketContinuation | SailwindBuildCapability.EconomyTraderFleet;
        Assert(old != null && next != null && old.ModuleId != next.ModuleId &&
            old.Supports(data | SailwindBuildCapability.PaidCart) &&
            next.Supports(SailwindBuildCapability.PaidCart | SailwindBuildCapability.VanillaWarehouse |
                SailwindBuildCapability.VanillaMissionScene),
            "old qualified routes and independently proved native cart, warehouse and mission paths remain available");
        const SailwindBuildCapability qualified103 = SailwindBuildCapability.PaidCart |
            SailwindBuildCapability.VanillaWarehouse | SailwindBuildCapability.VanillaMissionScene;
        foreach (SailwindBuildCapability feature in Enum.GetValues(typeof(SailwindBuildCapability)))
            if ((feature & qualified103) == 0)
                Assert(!next.Supports(feature), "a new assembly identity cannot itself grant " + feature);
        Assert(SailwindBuildProfile.FindClient("1.0.3", SailwindBuildProfile.Assembly102) == null &&
            SailwindBuildProfile.FindClient("1.0.2", SailwindBuildProfile.Assembly103) == null &&
            SailwindBuildProfile.FindClient("1.0.4", SailwindBuildProfile.Assembly103) == null &&
            SailwindBuildProfile.FindClient("1.0.3", SailwindBuildProfile.Assembly104) == null &&
            SailwindBuildProfile.FindCatalog("1.0.4", "27456040", SailwindBuildProfile.Assembly104) == null &&
            SailwindBuildProfile.FindClient("1.0.3", null) == null && SailwindBuildProfile.FindClient("1.0.3", "") == null &&
            SailwindBuildProfile.FindCatalog("1.0.3", "27229928", SailwindBuildProfile.Assembly103) == null &&
            SailwindBuildProfile.FindCatalog("27456040", "27456040", SailwindBuildProfile.Assembly103) == null &&
            SailwindBuildProfile.FindCatalog("1.0.3", "1.0.3", SailwindBuildProfile.Assembly103) == null,
            "a version family, misplaced Steam identifier, missing binary or mixed profile cannot qualify");
    }
}
