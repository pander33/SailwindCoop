using System;
using System.Collections.Generic;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestStructuralItemAncestry()
    {
        Guid oldHull = Guid.NewGuid(), newHull = Guid.NewGuid(), actor = Guid.NewGuid();
        var crate = new ItemRecord { ItemId = 1, Placement = ItemPlacementKind.VesselDeck, VesselId = newHull };
        var inner = new ItemRecord { ItemId = 2, Placement = ItemPlacementKind.Container, ParentItemId = 1, VesselId = oldHull };
        var child = new ItemRecord { ItemId = 3, Placement = ItemPlacementKind.Container, ParentItemId = 2,
            VesselId = oldHull, SceneKey = "parent:201;inv:100" };
        var records = new Dictionary<uint, ItemRecord> { [1] = crate, [2] = inner, [3] = child };
        var scratch = new HashSet<uint>();
        var trace = ItemGraphAnalyzer.TraceRoot(child, records, scratch);
        Assert(trace.Resolved && trace.Root == crate && trace.Root.VesselId == newHull && trace.Depth == 2,
            "stale vessel and scene data from nested rows must not override their root");
        crate.Placement = ItemPlacementKind.PlayerBelt;
        crate.HolderPlayerId = actor;
        trace = ItemGraphAnalyzer.TraceRoot(child, records, scratch);
        Assert(trace.Resolved && trace.Root.HolderPlayerId == actor && trace.Root.Placement == ItemPlacementKind.PlayerBelt,
            "same children now belong to the exact private custody root");
        crate.Placement = ItemPlacementKind.Tombstone;
        Assert(ItemGraphAnalyzer.TraceRoot(child, records, scratch).Issue == ItemAncestorIssue.Retired,
            "children of a retired parent may not be projected");
        records.Remove(1);
        Assert(ItemGraphAnalyzer.TraceRoot(child, records, scratch).Issue == ItemAncestorIssue.MissingParent,
            "missing parent cannot be replaced by an old vessel or scene key");
        inner.ParentItemId = child.ItemId;
        Assert(ItemGraphAnalyzer.TraceRoot(child, records, scratch).Issue == ItemAncestorIssue.Cycle,
            "cyclic child membership cannot authorize placement");
        inner.Placement = ItemPlacementKind.WorldShore;
        Assert(ItemGraphAnalyzer.TraceRoot(child, records, scratch).Issue == ItemAncestorIssue.InvalidPlacement,
            "a shore root with a stale parent edge is not a real container link");
        for (uint id = 4; id < 11; id++)
            records[id] = new ItemRecord { ItemId = id, ParentItemId = id + 1, Placement = ItemPlacementKind.Container };
        records[11] = new ItemRecord { ItemId = 11, Placement = ItemPlacementKind.WorldShore };
        Assert(ItemGraphAnalyzer.TraceRoot(records[4], records, scratch).Resolved, "seven parent edges are valid");
        records[11].ParentItemId = 12;
        records[11].Placement = ItemPlacementKind.Container;
        records[12] = new ItemRecord { ItemId = 12, Placement = ItemPlacementKind.VesselDeck, VesselId = newHull };
        Assert(ItemGraphAnalyzer.TraceRoot(records[4], records, scratch).Issue == ItemAncestorIssue.DepthOverflow,
            "links beyond the native bootstrap limit must not silently become world poses");
    }
}
