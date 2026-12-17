using System;
using SailwindCoop.Net;

internal static partial class Program
{
    private static void TestSailwindBuildProfiles()
    {
        var old = SailwindBuildProfile.FindCatalog("1.0.2", "27229928", SailwindBuildProfile.Assembly102.ToUpperInvariant());
        var next = SailwindBuildProfile.FindCatalog("1.0.3", "27456040", SailwindBuildProfile.Assembly103);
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
            SailwindBuildProfile.FindClient("1.0.3", null) == null && SailwindBuildProfile.FindClient("1.0.3", "") == null &&
            SailwindBuildProfile.FindCatalog("1.0.3", "27229928", SailwindBuildProfile.Assembly103) == null &&
            SailwindBuildProfile.FindCatalog("27456040", "27456040", SailwindBuildProfile.Assembly103) == null &&
            SailwindBuildProfile.FindCatalog("1.0.3", "1.0.3", SailwindBuildProfile.Assembly103) == null,
            "a version family, misplaced Steam identifier, missing binary or mixed profile cannot qualify");
    }
}
