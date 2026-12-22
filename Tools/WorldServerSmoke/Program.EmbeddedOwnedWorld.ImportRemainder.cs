using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void M5OwnedTransferRemainder(string root)
    {
        const int slot = 1;
        var conflicting = new MissionEntry { MissionIndex = 3, GoodCount = 99 };
        var incoming = new MissionEntry { MissionIndex = 3, GoodCount = 12 };
        uint priorId = 0, pendingId = 0;
        var world = new M5OwnedPackFixture(root, beforeStop: host =>
        {
            var db = host.Database;
            var owner = db.Players.Values.Single(p => p.HasCompletedInitialSpawn);
            var held = new PlayerRecord { PlayerId = owner.PlayerId, Food = 74f };
            // The fixture's first 7 currency units are already in the owner's wallet;
            // exercise belt/mission conflicts independently of that previous grant.
            priorId = db.AllocateItemId(); pendingId = db.AllocateItemId();
            owner.BeltItemIds[slot] = priorId; held.BeltItemIds[slot] = pendingId;
            db.Items[priorId] = new ItemRecord { ItemId = priorId, PrefabIndex = 5, SlotKey = slot,
                Placement = ItemPlacementKind.PlayerBelt, HolderPlayerId = owner.PlayerId, ItemRevision = 1 };
            db.Items[pendingId] = new ItemRecord { ItemId = pendingId, PrefabIndex = 5, SlotKey = slot,
                Placement = ItemPlacementKind.PlayerBelt, ItemRevision = 1 };
            db.Crews[owner.CrewId].SavedMissions.Add(conflicting);
            VanillaOwnerImport.Capture(db, held, new[] { incoming }, privateWallet: true);
            Assert(host.Economy.TryCompletePendingVanillaOwnerImport(owner.PlayerId, 1010) &&
                !host.Economy.TryCompletePendingVanillaOwnerImport(owner.PlayerId, 1011) &&
                owner.BeltItemIds[slot] == priorId && db.Crews[owner.CrewId].SavedMissions.Single().Equals(conflicting) &&
                owner.Currencies[0] == int.MaxValue && VanillaOwnerImport.HasPending(db),
                "A blocked belt and journal do not overwrite existing progress or grant the wallet again.");
        });
        var move = new M5RetirementFixture(root, world);
        M5RetireForActivation(move);
        using (var prepared = M5PrepareActivation(move)) prepared.Activate(prepared.Preview);
        var retired = M4FileSnapshot(world.Source);

        using (var destination = M5OrdinaryStartup(move.Destination).Open(new NullTransport()))
        {
            var db = destination.Database; var owner = db.Players[world.Recipient];
            ulong before = db.LastOperationId;
            Assert(VanillaOwnerImport.ReadPendingPrivateRecipientForTransfer(db) == world.Recipient &&
                !destination.Economy.TryCompletePendingVanillaOwnerImport(world.Owner, 2000) &&
                !destination.Economy.TryCompletePendingVanillaOwnerImport(world.Recipient, 2001) && db.LastOperationId == before,
                "The world owner is not its import recipient; a blocked retry writes no WAL operation.");
            destination.Economy.SyncCrewMissions(world.Recipient, owner.CrewId, Array.Empty<MissionEntry>(), 2002);
            Assert(destination.Economy.TryCompletePendingVanillaOwnerImport(world.Recipient, 2003) &&
                db.Crews[owner.CrewId].SavedMissions.Single().Equals(incoming) && owner.BeltItemIds[slot] == priorId &&
                db.Items[pendingId].HolderPlayerId == Guid.Empty && VanillaOwnerImport.HasPending(db),
                "Freeing only the mission slot must settle only that remaining obligation.");
            Assert(destination.TryFinalizeShutdown(out _), "Checkpoint with belt still unpaid.");
        }
        using (var resumed = M5OrdinaryStartup(move.Destination).Open(new NullTransport()))
        {
            var db = resumed.Database; var owner = db.Players[world.Recipient];
            Assert(!resumed.Economy.TryCompletePendingVanillaOwnerImport(world.Recipient, 2010) &&
                owner.BeltItemIds[slot] == priorId && db.Crews[owner.CrewId].SavedMissions.Single().Equals(incoming),
                "Cold reopen keeps the original item and does not enqueue a paid mission twice.");
            resumed.Economy.CommitAdminItemMove("free-import-belt-slot", "fixture", 2011, priorId,
                ItemPlacementKind.WorldShore, Guid.Empty, 0, "test-port", default, Quaternion.identity, false, Array.Empty<uint>());
            Assert(resumed.Economy.TryCompletePendingVanillaOwnerImport(world.Recipient, 2012) &&
                !resumed.Economy.TryCompletePendingVanillaOwnerImport(world.Recipient, 2013) &&
                owner.BeltItemIds[slot] == pendingId && db.Items[pendingId].HolderPlayerId == world.Recipient &&
                db.Items[priorId].Placement == ItemPlacementKind.WorldShore && !VanillaOwnerImport.HasPending(db) &&
                owner.Currencies[0] == int.MaxValue && db.Crews[owner.CrewId].SavedMissions.Single().Equals(incoming),
                "Freeing the belt gives exactly its original item once, retaining the displaced world item.");
            Assert(resumed.TryFinalizeShutdown(out _), "Checkpoint the settled import.");
        }
        using var last = M5OrdinaryStartup(move.Destination).Open(new NullTransport());
        var final = last.Database;
        Assert(!VanillaOwnerImport.HasPending(final) && final.Players[world.Recipient].BeltItemIds[slot] == pendingId &&
            !last.Economy.TryCompletePendingVanillaOwnerImport(world.Recipient, 2020) &&
            M4SameFiles(world.Source, retired), "The terminal destination remains paid once; the retired source is byte-identical.");
    }
}
