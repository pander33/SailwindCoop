using System;
using System.Linq;
using SailwindCoop.Sync;
using Row = SailwindCoop.Sync.PrefabInventoryBuilder.Row;

internal static partial class Program
{
    private static void VerifyPrefabInventory()
    {
        var components = new[] { "com.app24.sailwindmoddinghelper", "radio", "Radio" };
        var patches = new[] { "patch" };
        Assert(PrefabInventoryBuilder.Owner("registered", components, patches) == "registered", "registry wins");
        Assert(PrefabInventoryBuilder.Owner(null, components, patches) == "radio", "specific assembly wins over helper");
        Assert(PrefabInventoryBuilder.Owner("", Array.Empty<string>(), patches) == "patch", "unique patch owner");
        Assert(PrefabInventoryBuilder.Owner("", Array.Empty<string>(), new[] { "p", "q" }) == "", "ambiguous patch remains unknown");
        Assert(PrefabInventoryBuilder.Owner("", Array.Empty<string>(), new[] { "com.raddude.betterfishing", "com.kemy.kemyfurniture" }, "com.raddude.betterfishing") == "com.raddude.betterfishing",
            "observed patch writer resolves plain ShipItem slot under multiple patchers");
        Assert(PrefabInventoryBuilder.Owner("registered", components, new[] { "p", "q" }, "observed") == "registered", "registry still wins over observed");
        Assert(PrefabInventoryBuilder.Owner("", components, new[] { "p", "q" }, "observed") == "radio", "specific component assembly wins over observed");
        Assert(PrefabInventoryBuilder.Owner("", Array.Empty<string>(), patches, "com.app24.sailwindmoddinghelper") == "patch", "helper observed owner ignored");
        Assert(PrefabInventoryBuilder.Owner(null, null, new[] { null, " radio ", "Radio" }) == "radio" &&
            PrefabInventoryBuilder.Owner(null, null, null) == "", "missing metadata and padded plugin IDs");
        var rows = new[] {
            new Row { Slot = 53, SavedId = 901, Name = "vanilla tweak", Owner = "camera" },
            new Row { Slot = 43054, SavedId = 43054, Component = "Speaker", Name = "Speaker", Owner = "Radio" },
            new Row { Slot = 43052, SavedId = 43052, Component = "Radio", Name = "Radio", Owner = "radio", OwnerName = "Sailwind Radio" },
            new Row { Slot = 65535, SavedId = 65535, Name = "Clone" }
        };
        var groups = PrefabInventoryBuilder.Build(rows, id => id == 53);
        Assert(groups.Length == 2 && groups[0].PrefabIndices.SequenceEqual(new ushort[] { 43052, 43054 }) &&
            groups[1].OwnerGuid == "" && groups[1].SampleItemName == "Clone", "tweaked native skipped, unknown retained");
        ulong Digest() => PrefabInventoryBuilder.Build(rows.Reverse(), id => id == 53)[0].CatalogDigest;
        Assert(Digest() == groups[0].CatalogDigest, "digest depends on slot order only");
        Assert(PrefabInventoryBuilder.Matches(groups, PrefabInventoryBuilder.Build(rows.Reverse(), id => id == 53)) &&
            !PrefabInventoryBuilder.Matches(groups, groups.Take(1).ToArray()), "reconnect on changed title-scene inventory");
        rows[1].SavedId++;
        Assert(Digest() != groups[0].CatalogDigest, "different saved IDs");
        rows[1].SavedId--;
        rows[2].Name += " B";
        Assert(Digest() != groups[0].CatalogDigest, "different asset packs");
        rows[2].OwnerName = new string('a', 63) + "📻";
        var changed = PrefabInventoryBuilder.Build(rows, id => id == 53);
        Assert(changed[0].OwnerName.Length == 63 && !PrefabInventoryBuilder.Matches(groups, changed),
            "labels preserve surrogate pairs and a changed digest invalidates the offer");
    }
}
