using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private sealed class ShipRow
    {
        internal int Id;
        internal float X, Value, Length;
        internal bool Active = true, Rig, Texture;
    }

    private static VanillaSaveImporter.FleetLayout ReadShipRows(ShipRow[] rows, int[] cargo,
        IReadOnlyDictionary<int, VanillaSaveImporter.FleetSlot> live = null)
    {
        VanillaSaveImporter.ReadFleet(rows, r => new VanillaSaveImporter.FleetScene(r.Id, new Vector3(r.X, 0f, 0f),
            r.Active, r.Rig, r.Texture, r.Value, r.Length), cargo.Select(c => (object)c).ToArray(), c => (int)c, out var layout, live);
        return layout;
    }

    // A ship mod adds ships, launch boats, ropes and anchors that no catalogue lists. None of them may stop an import.
    private static void TestModdedFleetImports()
    {
        // The slots of the Swan mod: ship 300, ropes 301-304, anchor 305, launch 306 with rope 307.
        ShipRow[] Fleet() => new[]
        {
            new ShipRow { Id = 300, Rig = true },
            new ShipRow { Id = 301, X = 5f, Value = 12f, Length = 8f },
            new ShipRow { Id = 305, X = 3f, Value = 0.4f },
            new ShipRow { Id = 306, X = 20f },
            new ShipRow { Id = 307, X = 22f, Value = 1f, Length = 3f },
            new ShipRow { Id = 700 },
        };
        int[] Owned(VanillaSaveImporter.FleetLayout f, ShipRow[] rows) =>
            rows.Where((r, i) => f.Owned[i]).Select(r => r.Id).ToArray();
        string Links(VanillaSaveImporter.FleetLayout f) => string.Join(" ", f.Links.OrderBy(l => l.Row.Id)
            .Select(l => l.Row.Id + ">" + l.Parent + (l.Anchor ? "a" : "r" + l.Offset)));

        // Without the game (a dropped save on a server) only the save itself can tell.
        ShipRow[] rows = Fleet();
        var alone = ReadShipRows(rows, Array.Empty<int>());
        Assert(Owned(alone, rows).SequenceEqual(new[] { 300 }) && Links(alone) == "301>300r0 305>300a" &&
            alone.Skipped.SequenceEqual(new[] { 306, 307, 700 }),
            "A modded ship, its rope or its anchor was lost: " + Links(alone) + " / " + string.Join(",", alone.Skipped));

        // A fully lowered anchor is saved as exactly 1, which is also a dock slot.
        rows[2].Value = 1f;
        Assert(Links(ReadShipRows(rows, Array.Empty<int>())) == "301>300r0 305>300a", "A fully lowered anchor was lost");
        rows[2].Value = 0.4f;

        // Cargo or a hull texture proves an unlisted boat.
        alone = ReadShipRows(rows, new[] { 306 });
        Assert(Owned(alone, rows).SequenceEqual(new[] { 300, 306 }) && Links(alone) == "301>300r0 305>300a 307>306r0",
            "A loaded launch boat was not kept: " + Links(alone));

        rows[3].Texture = true;
        Assert(Owned(ReadShipRows(rows, Array.Empty<int>()), rows).SequenceEqual(new[] { 300, 306 }), "A boat with a hull texture was lost");
        rows[3].Texture = false;

        // In the game the loaded scene names every slot exactly.
        var live = new Dictionary<int, VanillaSaveImporter.FleetSlot>
        {
            [300] = VanillaSaveImporter.FleetSlot.Hull, [306] = VanillaSaveImporter.FleetSlot.Hull,
            [301] = VanillaSaveImporter.FleetSlot.Rope(300, 0), [305] = VanillaSaveImporter.FleetSlot.AnchorOf(300),
            [307] = VanillaSaveImporter.FleetSlot.Rope(306, 0), [700] = VanillaSaveImporter.FleetSlot.Other,
        };
        var exact = ReadShipRows(rows, new[] { 700 }, live);
        Assert(Owned(exact, rows).SequenceEqual(new[] { 300, 306 }) && Links(exact) == "301>300r0 305>300a 307>306r0" &&
            exact.Skipped.SequenceEqual(new[] { 700 }), "The live scene did not decide the modded slots: " + Links(exact));
    }

    private static void TestUnlistedShipSale()
    {
        var catalog = new VesselCatalogService();
        Assert(catalog.CanBuyShipSceneIndex(300) && catalog.CanBuyShipSceneIndex(1309) && !catalog.CanBuyShipSceneIndex(0) &&
            !catalog.CanBuyShipSceneIndex(201) && !catalog.CanBuyShipSceneIndex(252) &&
            !catalog.CanBuyShipSceneIndex(WorldDatabase.FirstClonedBoatIndex),
            "A ship that only a mod lists must be sellable; houses, the reserved Cutter and clones must not");
    }
}
