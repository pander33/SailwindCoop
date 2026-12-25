using System;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void RunHostThisGameTests(string root)
    {
        RunHostCrewTests(root);
        Test("HostThisGame: private resume restores exact support and consumes once", () => TestHostExactResume(root));
        Test("HostThisGame: only the bound owner bypasses location choice on authentic join", () => TestHostExactResumeGate(root));
        RunOwnerExportViewTests(root);
        RunLegacyCharacterImportTests(root);
        RunDirectGuestScope(root);
        Test("HostThisGame T17: bound freight over repeated leadership and beyond grace", () => TestLongBoundFreightHandoff(root));
        Test("HostThisGame T16: late former-leader item operations", () => TestFormerLeaderItems(System.IO.Path.Combine(root, "host-t16")));
        Test("HostThisGame T16: exact old deck scope and disconnect", () => TestFormerLeaderMergedScope(root));
        Test("HostThisGame T16: repeated leadership without a queue barrier", () => TestFormerLeaderRepeatedLease(root, false));
        Test("HostThisGame T16: repeated leadership with exact queue barrier", () => TestFormerLeaderRepeatedLease(root, true));
        Test("HostThisGame T16: exact former Final versus pending mutations", () => TestFormerLeaderRepeatedLease(root, false, finalTestOnly: true));
        Test("HostThisGame T01: snapshot mutations leave the source world unchanged", TestHostSnapshotIsolation);
        Test("HostThisGame T19: atomic lure slot, refusal, retry and WAL replay", () => TestSwapLureWal(root));
        Test("HostThisGame T19: negotiated ModPacket route and baseline", () => TestSwapLureWireRoute(root));
        Test("HostThisGame T19: custody, unknown slot and late projection fences", () => TestSwapLurePolicy(root));
        Test("HostThisGame T19: full WorldPack retains slot/receipt in both directions and portable JSON refuses loss", () => TestSwapLureWorldPack(root));
        Test("HostThisGame BetterFishing: both atomic layouts coexist after WAL replay", () => TestBetterFishingCombined(root));
        RunJoinRefreshTests(root);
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
