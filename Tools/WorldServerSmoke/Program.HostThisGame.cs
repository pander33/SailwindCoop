using System;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void RunHostThisGameTests(string root)
    {
        RunHostCrewTests(root);
        Test("HostThisGame: triple Player Home, Better Fishing and Vittles native genesis survives cold read", () => TestCombinedLegacyItemGenesis(root,true));
        Test("Storage: signed portable JSON control and pre-checkpoint Rad bit 31 refusal", () => TestLegacyRadPortableBoundary(root));
        Test("HostThisGame: combined Player Home and Better Fishing native genesis keeps both proof domains", () => TestCombinedLegacyItemGenesis(root));
        Test("RadRefinements 1.10.0 native knife: exact authoritative cut and cold replay", () => TestRadKnifeCut(root));
        Test("native hatchet receipt preserves personal and crew ownership", () => TestNativeChopOwnershipReceipt(root));
        RunVirtualCrew043Tests(root);
        Test("Nearby shore cargo recovery is limited to live current support", TestNearbyShoreHydration);

        Test("HostThisGame: private resume restores exact support and consumes once", () => TestHostExactResume(root));
        Test("HostThisGame: only the bound owner bypasses location choice on authentic join", () => TestHostExactResumeGate(root));
        RunOwnerExportViewTests(root);
        RunHostedGuestCarryoverTests(root);
        RunGuestCarryoverStartTests(root);
        RunLegacyCharacterImportTests(root);
        RunDirectGuestScope(root);
        Test("HostThisGame T17: bound freight over repeated leadership and beyond grace", () => TestLongBoundFreightHandoff(root));
        Test("HostThisGame T16: late former-leader item operations", () => TestFormerLeaderItems(System.IO.Path.Combine(root, "host-t16")));
        Test("HostThisGame T16: exact old deck scope and disconnect", () => TestFormerLeaderMergedScope(root));
        Test("HostThisGame T16: repeated leadership without a queue barrier", () => TestFormerLeaderRepeatedLease(root, false));
        Test("HostThisGame T16: repeated leadership with exact queue barrier", () => TestFormerLeaderRepeatedLease(root, true));
        Test("HostThisGame T16: exact former Final versus pending mutations", () => TestFormerLeaderRepeatedLease(root, false, finalTestOnly: true));
        Test("HostThisGame T01: snapshot mutations leave the source world unchanged", TestHostSnapshotIsolation);
        Test("HostThisGame T19: qualified native fitted lure import, refund and cold retry", () => TestQualifiedNativeRodImport(root));
        Test("HostThisGame T19: dormant stock hook allows a modless leader and promotes only on agreed swap", () => TestDormantStockHookRoute(root));
        Test("HostThisGame T19: dormant stock hook old-writer WAL replay preserves genuine active revision", () => TestDormantStockHookOldWriterReplay(root));
        Test("HostThisGame T19: atomic lure slot, refusal, retry and WAL replay", () => TestSwapLureWal(root));
        Test("HostThisGame T19: negotiated ModPacket route and baseline", () => TestSwapLureWireRoute(root));
        Test("HostThisGame T19: custody, unknown slot and late projection fences", () => TestSwapLurePolicy(root));
        Test("HostThisGame T19: full WorldPack retains slot/receipt in both directions and portable JSON refuses loss", () => TestSwapLureWorldPack(root));
        Test("HostThisGame BetterFishing: both atomic layouts coexist after WAL replay", () => TestBetterFishingCombined(root));
        RunJoinRefreshTests(root);
    }

    private static void TestNearbyShoreHydration()
    {
        var marker = typeof(SailwindCoop.Net.SpawnObjectMsg).Assembly.GetType("SailwindCoop.Net.NearbyShoreHydrationSnapshot")
            ?.GetMethod("IsSnapshot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        var ingress = typeof(WorldServerHost).GetMethod("HandleBubbleLeaderSpawnObject",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var snapshot = new SailwindCoop.Net.SpawnObjectMsg {
            Kind = (byte)SailwindCoop.Net.NetObjKind.Item, Frame = SailwindCoop.Net.CoordFrame.World,
            InstanceId = 42, PrefabIndex = 213, Revision = 3, IsSnapshot = true, Sold = true };
        Assert(marker != null && (bool)marker.Invoke(null, new object[] { snapshot }), "server marker is not recognized");
        // A reserved peer packet must fail before touching session/bubble/DB state.
        var uninitialized = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WorldServerHost));
        Assert(!(bool)ingress.Invoke(uninitialized, new object[] { null, null, snapshot, 0L, false }),
            "leader could forge raw server-only hydration");
        snapshot.BoatIndex = ushort.MaxValue;
        Assert(!(bool)marker.Invoke(null, new object[] { snapshot }), "ordinary world manifest was accidentally reserved");
        var select = typeof(WorldServerHost).GetMethod("IsNearbyShoreHydrationItem",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Assert(select != null, "server must select nearby live shore rows independent of movement updates");
        var row = new ItemRecord { ItemId = 42, ItemRevision = 3, PrefabIndex = 213,
            LocalPos = new UnityEngine.Vector3(10, 2, 10) };
        bool Eligible() => (bool)select.Invoke(null, new object[] { row, UnityEngine.Vector3.zero });
        Assert(Eligible(), "unchanged nearby cargo must be replayed");
        row.LocalPos = new UnityEngine.Vector3(10000, 0, 0);
        Assert(!Eligible(), "distant item leaked");
        row.LocalPos = UnityEngine.Vector3.zero;
        row.Placement = ItemPlacementKind.Tombstone;
        Assert(!Eligible(), "tombstone leaked");
        row.Placement = ItemPlacementKind.WorldShore;
        row.HolderPlayerId = Guid.NewGuid();
        Assert(!Eligible(), "held item leaked");
        row.HolderPlayerId = Guid.Empty;
        row.VesselId = Guid.NewGuid();
        Assert(!Eligible(), "vessel item leaked");
        row.VesselId = Guid.Empty;
        row.ParentItemId = 17;
        Assert(!Eligible(), "container child needs its own support route");
    }

    private static void TestHostSnapshotIsolation()
    {
        var source = new WorldDatabase();
        var playerId = Guid.NewGuid();
        var vesselId = Guid.NewGuid();
        const uint itemId = 42;
        var player = new PlayerRecord { PlayerId = playerId, Name = "Owner", Currencies = new[] { 75, 0, 0, 0 } };
        player.BeltItemIds[0] = itemId;
        var vessel = new VesselRecord { VesselId = vesselId, BoatIndex = 7, OriginalOwnerPlayerId = playerId,
            CustomName = "Boat", RopeLengths = new[] { 6.25f } };
        var item = new ItemRecord { ItemId = itemId, OwnerPlayerId = playerId, VesselId = vesselId, Amount = 2f,
            ExtraValues = new[] { 1f, 2f, 3f, 4f, 5f } };

        source.Players.Add(playerId, player);
        source.Vessels.Add(vesselId, vessel);
        source.VesselByBoatIndex.Add(vessel.BoatIndex, vesselId);
        source.Items.Add(itemId, item);

        var snapshot = source.CloneSnapshot();
        Assert(snapshot.Players.Count == 1 && snapshot.Vessels.Count == 1 && snapshot.Items.Count == 1 &&
            snapshot.VesselByBoatIndex[7] == vesselId, "snapshot must keep all records and the vessel index");
        var copiedPlayer = snapshot.Players[playerId];
        var copiedVessel = snapshot.Vessels[vesselId];
        var copiedItem = snapshot.Items[itemId];
        Assert(copiedPlayer.Name == "Owner" && copiedPlayer.Currencies[0] == 75 &&
            copiedPlayer.BeltItemIds[0] == itemId && copiedVessel.CustomName == "Boat" &&
            copiedVessel.RopeLengths[0] == 6.25f && copiedItem.Amount == 2f && copiedItem.ExtraValues[0] == 1f,
            "snapshot must contain the initial values");
        copiedPlayer.Name = "Guest";
        copiedPlayer.Currencies[0] = 9;
        copiedPlayer.BeltItemIds[0] = 0;
        copiedVessel.CustomName = "Changed";
        copiedVessel.RopeLengths[0] = 13f;
        copiedItem.Amount = 3f;
        copiedItem.ExtraValues[0] = 99f;
        snapshot.Items.Remove(itemId);
        snapshot.VesselByBoatIndex.Clear();

        Assert(source.Players.Count == 1 && source.Vessels.Count == 1 && source.Items.Count == 1 &&
            source.VesselByBoatIndex[7] == vesselId, "snapshot collections must not alias the source");
        Assert(player.Name == "Owner" && player.Currencies[0] == 75 && player.BeltItemIds[0] == itemId,
            "snapshot player changes must not affect the source");
        Assert(vessel.CustomName == "Boat" && vessel.RopeLengths[0] == 6.25f,
            "snapshot vessel changes must not affect the source");
        Assert(item.Amount == 2f && item.ExtraValues[0] == 1f,
            "snapshot item changes must not affect the source");
    }
}
