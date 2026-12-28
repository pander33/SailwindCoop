using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunOwnerExportViewTests(string root)
    {
        Test("HostThisGame T03: Rule 1 money settlement and wallet without host_crew", TestOwnerExportViewRule1Money);
        Test("HostThisGame T03: Rule 2 owner boats and houses by original owner", TestOwnerExportViewRule2BoatsAndHouses);
        Test("HostThisGame T03: Rule 3 clones, duplicate hulls and stored boats left with contents", TestOwnerExportViewRule3ClonesAndStoredBoats);
        Test("HostThisGame T03: Rules 4-5 kept vs left items and host crew mission cargo", TestOwnerExportViewRules4And5Items);
        Test("HostThisGame T03: Rule 6 containers keep contents, strip guest items, leave whole left crates", TestOwnerExportViewRule6Containers);
        Test("HostThisGame T03: Rule 7 host crew missions kept, other crew missions omitted", TestOwnerExportViewRule7Missions);
        Test("HostThisGame T03: Rule 8 referential integrity and owner on left boat moved to last port dock", TestOwnerExportViewRule8IntegrityAndDock);
        Test("HostThisGame T03: Rule 9 owner Co-op Guide omitted, guest Co-op Guide in LeftItems", TestOwnerExportViewRule9CoopGuideScroll);
        Test("HostThisGame T03: HostLeftBehind round trip and damaged bytes", TestHostLeftBehindCodec);
        Test("HostThisGame T03: source database serializes identically before and after", TestOwnerExportViewSourceUntouched);
        Test("HostThisGame T03: owner-only world keeps everything vanilla can hold", TestOwnerExportViewOwnerOnlyWorld);
        Test("HostThisGame T03: round-1 regressions (Crew items, stale SceneKey/Parent, mission mismatch, WST8 walls/lamps, sidecars)", TestOwnerExportViewRound1Regressions);
        Test("HostThisGame T03: round-2 regressions (crewless house, WST8 deck hook overlap, closed/fenced host_crew cargo, stale guide holder)", TestOwnerExportViewRound2Regressions);
    }

    private static (WorldDatabase db, PlayerRecord owner, PlayerRecord guest, CrewRecord hostCrew) CreateHostCrewFixture()
    {
        var ownerId = IdentityCrypto.GenerateIdentity();
        var db = WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
        db.Vessels.Clear();
        db.VesselByBoatIndex.Clear();
        db.Items.Clear();
        EmbeddedWorldOrigin.RecordNew(db, ownerId.PlayerId, IdentityCrypto.ToHex(ownerId.PublicKey));

        var owner = db.GetOrCreatePlayerWithOptions(ownerId.PlayerId, "Owner", "", false, true);
        owner.HasCompletedInitialSpawn = true;
        owner.LastVisitedPort = 2; // Neverdin
        var hostCrew = db.Crews[owner.CrewId];
        hostCrew.IsExplicitTeam = true;
        hostCrew.LeaderPlayerId = owner.PlayerId;
        hostCrew.UseSharedTreasury = false;
        HostCrewRecord.Record(db, owner.PlayerId, hostCrew.CrewId);

        var guest = db.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "Guest", "", false, true);
        guest.HasCompletedInitialSpawn = true;
        guest.LastVisitedPort = 11;
        db.Crews.Remove(guest.CrewId);
        guest.CrewId = hostCrew.CrewId;
        hostCrew.MemberPlayerIds.Add(guest.PlayerId);

        return (db, owner, guest, hostCrew);
    }

    private static VesselRecord AddTestVessel(WorldDatabase db, ushort boatIndex, int prefabIndex, Guid crewId, Guid origOwner, bool stored = false)
    {
        var v = new VesselRecord
        {
            VesselId = Guid.NewGuid(),
            BoatIndex = boatIndex,
            PrefabIndex = prefabIndex,
            OwnerCrewId = crewId,
            OriginalOwnerPlayerId = origOwner,
            RealPos = new Vector3(-48880f + boatIndex, 0f, -45960f),
            Rot = Quaternion.identity,
            IsStored = stored,
        };
        db.Vessels[v.VesselId] = v;
        db.VesselByBoatIndex[v.BoatIndex] = v.VesselId;
        if (crewId != Guid.Empty && db.Crews.TryGetValue(crewId, out var crew) && !crew.OwnedVesselIds.Contains(v.VesselId))
            crew.OwnedVesselIds.Add(v.VesselId);
        return v;
    }

    private static ItemRecord AddTestItem(
        WorldDatabase db,
        uint id,
        int prefabIndex,
        ItemPlacementKind placement,
        ItemAccessMode access = ItemAccessMode.Public,
        Guid ownerPlayer = default,
        Guid ownerCrew = default,
        Guid vesselId = default,
        uint parentItemId = 0,
        Guid holderPlayer = default,
        byte slotKey = 0,
        int missionIndex = -1,
        float amount = 1f,
        string sceneKey = "")
    {
        var item = new ItemRecord
        {
            ItemId = id,
            PrefabIndex = prefabIndex,
            AccessMode = access,
            OwnerPlayerId = ownerPlayer,
            OwnerCrewId = ownerCrew,
            Placement = placement,
            VesselId = vesselId,
            ParentItemId = parentItemId,
            HolderPlayerId = holderPlayer,
            SlotKey = slotKey,
            MissionIndex = missionIndex,
            Amount = amount,
            SceneKey = sceneKey,
            LocalPos = new Vector3(1f, 2f, 3f),
            LocalRot = Quaternion.identity,
            LastConfirmedKind = vesselId != Guid.Empty ? SupportAnchorKind.Vessel : SupportAnchorKind.Shore,
            LastConfirmedVesselId = vesselId,
            LastConfirmedPos = new Vector3(1f, 2f, 3f),
            LastConfirmedRot = Quaternion.identity,
        };
        db.Items[id] = item;
        if (db.NextItemId <= id) db.NextItemId = id + 1;
        if (placement == ItemPlacementKind.PlayerBelt && holderPlayer != Guid.Empty &&
            db.Players.TryGetValue(holderPlayer, out var p) && slotKey < p.BeltItemIds.Length)
            p.BeltItemIds[slotKey] = id;
        return item;
    }

    private static void AssertIdSet<T>(IEnumerable<T> actual, IEnumerable<T> expected, string label)
    {
        var a = new HashSet<T>(actual);
        var e = new HashSet<T>(expected);
        Assert(a.SetEquals(e),
            label + ": actual=[" + string.Join(",", a.OrderBy(x => x.ToString())) +
            "] expected=[" + string.Join(",", e.OrderBy(x => x.ToString())) + "]");
    }

    private static void TestOwnerExportViewRule1Money()
    {
        // Case A: host_crew with shared treasury on -> settled owner wallet goes into view; source untouched.
        var (db, owner, guest, hostCrew) = CreateHostCrewFixture();
        hostCrew.UseSharedTreasury = true;
        hostCrew.Treasury = new[] { 1200, 450, 80, 15 };
        owner.Currencies = new[] { 0, 0, 0, 0 };
        owner.PersonalReserve = new[] { 25, 0, 0, 0 };
        guest.Currencies = new[] { 0, 0, 0, 0 };
        guest.PersonalReserve = new[] { 300, 200, 100, 50 };

        var view = OwnerExportView.Create(db, owner.PlayerId);
        var settledOwner = view.Database.Players[owner.PlayerId];
        Assert(settledOwner.Currencies.SequenceEqual(new[] { 1225, 450, 80, 15 }),
            "shared host_crew must settle treasury + reserve into owner's wallet");
        Assert(settledOwner.PersonalReserve.SequenceEqual(new[] { 0, 0, 0, 0 }),
            "owner PersonalReserve must be cleared after settlement");
        Assert(!view.Database.Crews[hostCrew.CrewId].UseSharedTreasury &&
            view.Database.Crews[hostCrew.CrewId].Treasury.SequenceEqual(new[] { 0, 0, 0, 0 }),
            "detached crew must have shared treasury off and zeroed");
        var boot = JoinBootstrapCodec.Decode(view.Database.BuildJoinBootstrapRaw(owner.PlayerId, 1, fullWorldExport: true));
        Assert(boot.Player.Currencies.SequenceEqual(new[] { 1225, 450, 80, 15 }),
            "bootstrap player wallet must reflect settled owner balance");
        // Source untouched
        Assert(hostCrew.UseSharedTreasury && hostCrew.Treasury.SequenceEqual(new[] { 1200, 450, 80, 15 }) &&
            guest.PersonalReserve.SequenceEqual(new[] { 300, 200, 100, 50 }),
            "source money state must not be mutated");

        // Case B: WITHOUT host_crew -> owner's own Currencies + PersonalReserve, NEVER crew.Treasury or guest's money.
        var noHostDb = WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
        noHostDb.Vessels.Clear();
        noHostDb.VesselByBoatIndex.Clear();
        var o2 = noHostDb.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "Owner2", "", false, true);
        var g2 = noHostDb.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "Guest2", "", false, true);
        var sharedCrew = noHostDb.Crews[o2.CrewId];
        sharedCrew.IsExplicitTeam = true;
        sharedCrew.UseSharedTreasury = true;
        sharedCrew.Treasury = new[] { 9999, 8888, 7777, 6666 };
        noHostDb.Crews.Remove(g2.CrewId);
        g2.CrewId = sharedCrew.CrewId;
        sharedCrew.MemberPlayerIds.Add(g2.PlayerId);
        o2.Currencies = new[] { 10, 20, 30, 40 };
        o2.PersonalReserve = new[] { 100, 200, 300, 400 };
        g2.Currencies = new[] { 500, 600, 700, 800 };
        g2.PersonalReserve = new[] { 1000, 2000, 3000, 4000 };

        var view2 = OwnerExportView.Create(noHostDb, o2.PlayerId);
        Assert(view2.Database.Players[o2.PlayerId].Currencies.SequenceEqual(new[] { 110, 220, 330, 440 }),
            "without host_crew wallet must be owner's Currencies + PersonalReserve");
        Assert(view2.Database.Players[o2.PlayerId].PersonalReserve.SequenceEqual(new[] { 0, 0, 0, 0 }),
            "without host_crew reserve must be folded into Currencies");
        var boot2 = JoinBootstrapCodec.Decode(view2.Database.BuildJoinBootstrapRaw(o2.PlayerId, 1, fullWorldExport: true));
        Assert(boot2.Player.Currencies.SequenceEqual(new[] { 110, 220, 330, 440 }),
            "without host_crew bootstrap must never leak crew treasury or guest money");

        // Case C: debt (negative balance in hostCrew.Treasury) returns to owner as debt.
        var (debtDb, debtOwner, debtGuest, debtCrew) = CreateHostCrewFixture();
        debtCrew.UseSharedTreasury = true;
        debtCrew.Treasury = new[] { -250, 40, -15, 0 };
        debtOwner.Currencies = new[] { 0, 0, 0, 0 };
        debtOwner.PersonalReserve = new[] { 0, 0, 0, 0 };
        debtGuest.PersonalReserve = new[] { 100, 0, 0, 0 };
        var debtView = OwnerExportView.Create(debtDb, debtOwner.PlayerId);
        Assert(debtView.Database.Players[debtOwner.PlayerId].Currencies.SequenceEqual(new[] { -250, 40, -15, 0 }),
            "negative host crew treasury must return to owner as debt");

        // Case D: host_crew exists, owner is in another crew with UseSharedTreasury = true -> must NOT take other crew's treasury.
        var (otherDb, otherOwner, _, otherHostCrew) = CreateHostCrewFixture();
        var foreignCrew = new CrewRecord
        {
            CrewId = Guid.NewGuid(), Name = "Foreign", IsExplicitTeam = true,
            UseSharedTreasury = true, Treasury = new[] { 7777, 6666, 5555, 4444 },
        };
        otherDb.Crews[foreignCrew.CrewId] = foreignCrew;
        otherHostCrew.MemberPlayerIds.Remove(otherOwner.PlayerId);
        otherOwner.CrewId = foreignCrew.CrewId;
        foreignCrew.MemberPlayerIds.Add(otherOwner.PlayerId);
        otherOwner.Currencies = new[] { 15, 25, 35, 45 };
        otherOwner.PersonalReserve = new[] { 5, 5, 5, 5 };
        var otherView = OwnerExportView.Create(otherDb, otherOwner.PlayerId);
        Assert(otherView.Database.Players[otherOwner.PlayerId].Currencies.SequenceEqual(new[] { 20, 30, 40, 50 }),
            "owner in another shared-treasury crew must not take that crew's treasury");
    }

    private static void TestOwnerExportViewRule2BoatsAndHouses()
    {
        var (db, owner, guest, hostCrew) = CreateHostCrewFixture();
        var ownerBoat = AddTestVessel(db, 10, 10, hostCrew.CrewId, owner.PlayerId);
        var guestBoatSameCrew = AddTestVessel(db, 40, 40, hostCrew.CrewId, guest.PlayerId);
        var unownedCrewBoat = AddTestVessel(db, 90, 90, hostCrew.CrewId, Guid.Empty);

        db.OwnedHouses[201] = hostCrew.CrewId;
        db.OwnedHouseOriginalBuyers[201] = owner.PlayerId;
        db.OwnedHouses[202] = hostCrew.CrewId;
        db.OwnedHouseOriginalBuyers[202] = guest.PlayerId;
        db.OwnedHouses[203] = hostCrew.CrewId; // no original buyer recorded
        db.PersistHousesSidecar();

        // Item inside owner's house vs item inside guest's house
        var ownerHouseItem = AddTestItem(db, 2001, 50, ItemPlacementKind.WorldShore, sceneKey: "parent:201");
        var guestHouseItem = AddTestItem(db, 2002, 50, ItemPlacementKind.WorldShore, sceneKey: "parent:202");

        var view = OwnerExportView.Create(db, owner.PlayerId);
        AssertIdSet(view.Database.Vessels.Keys, new[] { ownerBoat.VesselId }, "Rule 2 kept vessels");
        AssertIdSet(view.LeftVessels, new[] { guestBoatSameCrew.VesselId, unownedCrewBoat.VesselId }, "Rule 2 left vessels");
        AssertIdSet(view.Database.OwnedHouses.Keys, new ushort[] { 201 }, "Rule 2 kept houses");
        AssertIdSet(view.Database.OwnedHouseOriginalBuyers.Keys, new ushort[] { 201 }, "Rule 2 kept house buyers");

        var reloaded = new WorldDatabase();
        reloaded.LoadWorldState(view.Database.SerializeWorldState());
        AssertIdSet(reloaded.OwnedHouses.Keys, new ushort[] { 201 }, "Rule 2 persisted houses sidecar");
        AssertIdSet(view.Database.Items.Keys, new[] { ownerHouseItem.ItemId }, "Rule 2 kept house item");
        AssertIdSet(view.LeftItems, new[] { guestHouseItem.ItemId }, "Rule 2 guest house item left");
    }

    private static void TestOwnerExportViewRule3ClonesAndStoredBoats()
    {
        var (db, owner, _, hostCrew) = CreateHostCrewFixture();
        var vanillaDhow = AddTestVessel(db, 10, 10, hostCrew.CrewId, owner.PlayerId);
        var cloneDhow = AddTestVessel(db, 1000, 10, hostCrew.CrewId, owner.PlayerId);
        var modHull = AddTestVessel(db, 9999, 9999, hostCrew.CrewId, owner.PlayerId);
        var storedSanbuq = AddTestVessel(db, 20, 20, hostCrew.CrewId, owner.PlayerId, stored: true);
        var duplicateHull = AddTestVessel(db, 11, 10, hostCrew.CrewId, owner.PlayerId);

        var onVanilla = AddTestItem(db, 3001, 50, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, owner.PlayerId, vesselId: vanillaDhow.VesselId);
        var onClone = AddTestItem(db, 3002, 50, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, owner.PlayerId, vesselId: cloneDhow.VesselId);
        var inCloneCrate = AddTestItem(db, 3003, 51, ItemPlacementKind.Container, ItemAccessMode.Public, parentItemId: onClone.ItemId);
        var onStored = AddTestItem(db, 3004, 50, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, owner.PlayerId, vesselId: storedSanbuq.VesselId);
        var onDup = AddTestItem(db, 3005, 50, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, owner.PlayerId, vesselId: duplicateHull.VesselId);

        var view = OwnerExportView.Create(db, owner.PlayerId);
        AssertIdSet(view.Database.Vessels.Keys, new[] { vanillaDhow.VesselId, modHull.VesselId }, "Rule 3 kept vessels");
        AssertIdSet(view.LeftVessels, new[] { cloneDhow.VesselId, storedSanbuq.VesselId, duplicateHull.VesselId }, "Rule 3 left vessels");
        AssertIdSet(view.Database.Items.Keys, new[] { onVanilla.ItemId }, "Rule 3 kept items");
        AssertIdSet(view.LeftItems, new[] { onClone.ItemId, inCloneCrate.ItemId, onStored.ItemId, onDup.ItemId }, "Rule 3 left items");

        // Minor 4a: stored canonical hull (BoatIndex 10) + active second non-clone of same model (BoatIndex 11) -> keep 11, leave 10.
        var (db2, owner2, _, crew2) = CreateHostCrewFixture();
        var storedCanon = AddTestVessel(db2, 10, 10, crew2.CrewId, owner2.PlayerId, stored: true);
        var activeSecond = AddTestVessel(db2, 11, 10, crew2.CrewId, owner2.PlayerId, stored: false);
        var view2 = OwnerExportView.Create(db2, owner2.PlayerId);
        AssertIdSet(view2.Database.Vessels.Keys, new[] { activeSecond.VesselId }, "Rule 3 active non-clone kept when canonical is stored");
        AssertIdSet(view2.LeftVessels, new[] { storedCanon.VesselId }, "Rule 3 stored canonical hull left");

        // Minor 4b: owner has ONLY a legacy clone -> 0 kept vessels, clone left.
        var (db3, owner3, _, crew3) = CreateHostCrewFixture();
        var onlyClone = AddTestVessel(db3, 1000, 10, crew3.CrewId, owner3.PlayerId);
        var view3 = OwnerExportView.Create(db3, owner3.PlayerId);
        Assert(view3.Database.Vessels.Count == 0, "Rule 3 clone-only owner has no kept vessels");
        AssertIdSet(view3.LeftVessels, new[] { onlyClone.VesselId }, "Rule 3 clone-only listed in LeftVessels");
    }

    private static void TestOwnerExportViewRules4And5Items()
    {
        var (db, owner, guest, hostCrew) = CreateHostCrewFixture();
        var otherCrew = new CrewRecord { CrewId = Guid.NewGuid(), Name = "Other", IsExplicitTeam = true };
        db.Crews[otherCrew.CrewId] = otherCrew;
        var outsider = db.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "Outsider", "", false, true);
        db.Crews.Remove(outsider.CrewId);
        outsider.CrewId = otherCrew.CrewId;
        otherCrew.MemberPlayerIds.Add(outsider.PlayerId);

        hostCrew.SavedMissions.Add(new MissionEntry { MissionIndex = 0, GoodPrefabIndex = 60, GoodCount = 2 });
        hostCrew.SavedMissions.Add(new MissionEntry { MissionIndex = 1, GoodPrefabIndex = 61, GoodCount = 1 });

        var ownerBoat = AddTestVessel(db, 10, 10, hostCrew.CrewId, owner.PlayerId);
        var guestBoat = AddTestVessel(db, 40, 40, hostCrew.CrewId, guest.PlayerId);

        // Kept items (Rule 4 & 5)
        var unownedOnOwnerBoat = AddTestItem(db, 4001, 50, ItemPlacementKind.VesselDeck, ItemAccessMode.Public, vesselId: ownerBoat.VesselId);
        var ownerPersonalOnBoat = AddTestItem(db, 4002, 50, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, owner.PlayerId, vesselId: ownerBoat.VesselId);
        var hostCrewOnBoat = AddTestItem(db, 4003, 50, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, ownerCrew: hostCrew.CrewId, vesselId: ownerBoat.VesselId);
        var ownerBelt = AddTestItem(db, 4004, 50, ItemPlacementKind.PlayerBelt, ItemAccessMode.Personal, owner.PlayerId, holderPlayer: owner.PlayerId, slotKey: 0);
        var ownerHand = AddTestItem(db, 4005, 50, ItemPlacementKind.PlayerHand, ItemAccessMode.Public, holderPlayer: owner.PlayerId);
        var looseUnowned = AddTestItem(db, 4006, 50, ItemPlacementKind.WorldShore, ItemAccessMode.Public);
        var looseOwner = AddTestItem(db, 4007, 50, ItemPlacementKind.WorldShore, ItemAccessMode.Personal, owner.PlayerId);
        var hostMissionCrewCargo = AddTestItem(db, 4008, 60, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, ownerCrew: hostCrew.CrewId, vesselId: ownerBoat.VesselId, missionIndex: 0);
        var hostMissionGuestAccepted = AddTestItem(db, 4009, 61, ItemPlacementKind.WorldShore, ItemAccessMode.Personal, ownerPlayer: guest.PlayerId, missionIndex: 1);

        // Left items (Rule 5)
        var guestPersonalOnOwnerBoat = AddTestItem(db, 4101, 50, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, guest.PlayerId, vesselId: ownerBoat.VesselId);
        var guestOwnerFieldDefaultMode = AddTestItem(db, 4102, 50, ItemPlacementKind.VesselDeck, ItemAccessMode.Public, guest.PlayerId, vesselId: ownerBoat.VesselId);
        var guestBelt = AddTestItem(db, 4103, 50, ItemPlacementKind.PlayerBelt, ItemAccessMode.Public, holderPlayer: guest.PlayerId, slotKey: 0);
        var guestHand = AddTestItem(db, 4104, 50, ItemPlacementKind.PlayerHand, ItemAccessMode.Crew, ownerCrew: hostCrew.CrewId, holderPlayer: guest.PlayerId);
        var guestLoose = AddTestItem(db, 4105, 50, ItemPlacementKind.WorldShore, ItemAccessMode.Personal, guest.PlayerId);
        var otherCrewOnOwnerBoat = AddTestItem(db, 4106, 50, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, ownerCrew: otherCrew.CrewId, vesselId: ownerBoat.VesselId);
        var otherCrewMissionOnShore = AddTestItem(db, 4107, 60, ItemPlacementKind.WorldShore, ItemAccessMode.Crew, ownerCrew: otherCrew.CrewId, missionIndex: 0);
        var unownedOnGuestBoat = AddTestItem(db, 4108, 50, ItemPlacementKind.VesselDeck, ItemAccessMode.Public, vesselId: guestBoat.VesselId);
        var tombstone = AddTestItem(db, 4199, 50, ItemPlacementKind.Tombstone, ItemAccessMode.Personal, guest.PlayerId);

        var view = OwnerExportView.Create(db, owner.PlayerId);
        AssertIdSet(view.Database.Items.Keys, new[]
        {
            unownedOnOwnerBoat.ItemId, ownerPersonalOnBoat.ItemId, hostCrewOnBoat.ItemId,
            ownerBelt.ItemId, ownerHand.ItemId, looseUnowned.ItemId, looseOwner.ItemId,
            hostMissionCrewCargo.ItemId, hostMissionGuestAccepted.ItemId,
        }, "Rules 4-5 kept items");
        AssertIdSet(view.LeftItems, new[]
        {
            guestPersonalOnOwnerBoat.ItemId, guestOwnerFieldDefaultMode.ItemId, guestBelt.ItemId,
            guestHand.ItemId, guestLoose.ItemId, otherCrewOnOwnerBoat.ItemId,
            otherCrewMissionOnShore.ItemId, unownedOnGuestBoat.ItemId,
        }, "Rules 4-5 left items (tombstone excluded)");
        Assert(!view.LeftItems.Contains(tombstone.ItemId) && !view.Database.Items.ContainsKey(tombstone.ItemId),
            "tombstones must be neither kept nor listed in LeftItems");
        Assert(view.Database.Items[hostMissionGuestAccepted.ItemId].OwnerPlayerId == owner.PlayerId,
            "kept host-crew mission cargo must not reference the removed guest player");
    }

    private static void TestOwnerExportViewRule6Containers()
    {
        var (db, owner, guest, hostCrew) = CreateHostCrewFixture();
        var ownerBoat = AddTestVessel(db, 10, 10, hostCrew.CrewId, owner.PlayerId);
        var guestBoat = AddTestVessel(db, 40, 40, hostCrew.CrewId, guest.PlayerId);

        // Kept container on owner's boat
        var ownerCrate = AddTestItem(db, 6001, 70, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, owner.PlayerId, vesselId: ownerBoat.VesselId);
        var unownedInOwnerCrate = AddTestItem(db, 6002, 71, ItemPlacementKind.Container, ItemAccessMode.Public, parentItemId: ownerCrate.ItemId);
        // Simulate stale VesselId pointing to guestBoat inside kept ownerCrate
        unownedInOwnerCrate.VesselId = guestBoat.VesselId;
        var ownerSubCrate = AddTestItem(db, 6003, 70, ItemPlacementKind.Container, ItemAccessMode.Personal, owner.PlayerId, parentItemId: ownerCrate.ItemId);
        var deepKeptItem = AddTestItem(db, 6004, 71, ItemPlacementKind.Container, ItemAccessMode.Public, parentItemId: ownerSubCrate.ItemId);
        // Guest item inside owner's crate -> LEFT
        var guestInOwnerCrate = AddTestItem(db, 6101, 71, ItemPlacementKind.Container, ItemAccessMode.Personal, guest.PlayerId, parentItemId: ownerCrate.ItemId);
        // Guest sub-crate inside owner's crate with owner item inside -> BOTH LEFT
        var guestSubCrate = AddTestItem(db, 6102, 70, ItemPlacementKind.Container, ItemAccessMode.Personal, guest.PlayerId, parentItemId: ownerCrate.ItemId);
        var ownerInGuestSubCrate = AddTestItem(db, 6103, 71, ItemPlacementKind.Container, ItemAccessMode.Personal, owner.PlayerId, parentItemId: guestSubCrate.ItemId);

        // Left container (guest's crate on owner's boat) with unowned + nested owner items -> ALL LEFT
        var guestCrateOnOwnerBoat = AddTestItem(db, 6201, 70, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, guest.PlayerId, vesselId: ownerBoat.VesselId);
        var unownedInGuestCrate = AddTestItem(db, 6202, 71, ItemPlacementKind.Container, ItemAccessMode.Public, parentItemId: guestCrateOnOwnerBoat.ItemId);
        var ownerNestedInGuestCrate = AddTestItem(db, 6203, 70, ItemPlacementKind.Container, ItemAccessMode.Personal, owner.PlayerId, parentItemId: guestCrateOnOwnerBoat.ItemId);
        var deepOwnerInGuestCrate = AddTestItem(db, 6204, 71, ItemPlacementKind.Container, ItemAccessMode.Personal, owner.PlayerId, parentItemId: ownerNestedInGuestCrate.ItemId);

        var view = OwnerExportView.Create(db, owner.PlayerId);
        AssertIdSet(view.Database.Items.Keys, new[]
        {
            ownerCrate.ItemId, unownedInOwnerCrate.ItemId, ownerSubCrate.ItemId, deepKeptItem.ItemId,
        }, "Rule 6 kept container items");
        AssertIdSet(view.LeftItems, new[]
        {
            guestInOwnerCrate.ItemId, guestSubCrate.ItemId, ownerInGuestSubCrate.ItemId,
            guestCrateOnOwnerBoat.ItemId, unownedInGuestCrate.ItemId, ownerNestedInGuestCrate.ItemId, deepOwnerInGuestCrate.ItemId,
        }, "Rule 6 left container items");
        Assert(view.Database.Items[unownedInOwnerCrate.ItemId].VesselId == ownerBoat.VesselId,
            "stale VesselId on kept child must be normalized to its kept root vessel");
    }

    private static void TestOwnerExportViewRule7Missions()
    {
        // Case A: owner in host_crew keeps host crew missions, drops other crew missions.
        var (db, owner, guest, hostCrew) = CreateHostCrewFixture();
        hostCrew.SavedMissions.Add(new MissionEntry { MissionIndex = 0, OriginPort = 2, DestinationPort = 0, GoodPrefabIndex = 60, GoodCount = 3 });
        var otherCrew = new CrewRecord { CrewId = Guid.NewGuid(), Name = "Other", IsExplicitTeam = true };
        otherCrew.SavedMissions.Add(new MissionEntry { MissionIndex = 1, OriginPort = 11, DestinationPort = 9, GoodPrefabIndex = 61, GoodCount = 4 });
        db.Crews[otherCrew.CrewId] = otherCrew;

        var hostContract = new ContractRecord { ContractId = Guid.NewGuid(), CrewId = hostCrew.CrewId, OwnerPlayerId = guest.PlayerId, IsCrewContract = true };
        var otherContract = new ContractRecord { ContractId = Guid.NewGuid(), CrewId = otherCrew.CrewId, OwnerPlayerId = guest.PlayerId, IsCrewContract = true };
        db.Contracts[hostContract.ContractId] = hostContract;
        db.Contracts[otherContract.ContractId] = otherContract;
        hostCrew.ActiveContracts.Add(hostContract.ContractId);
        otherCrew.ActiveContracts.Add(otherContract.ContractId);

        var viewA = OwnerExportView.Create(db, owner.PlayerId);
        Assert(viewA.Database.Crews[hostCrew.CrewId].SavedMissions.Count == 1 &&
            viewA.Database.Crews[hostCrew.CrewId].SavedMissions[0].MissionIndex == 0,
            "host crew missions must be kept");
        AssertIdSet(viewA.Database.Contracts.Keys, new[] { hostContract.ContractId }, "host crew contract kept");
        Assert(viewA.Database.Contracts[hostContract.ContractId].OwnerPlayerId == owner.PlayerId,
            "kept host contract must not reference removed guest");

        // Case B: owner is in another crew (not host_crew) -> its missions are NOT written.
        owner.CrewId = otherCrew.CrewId;
        otherCrew.MemberPlayerIds.Add(owner.PlayerId);
        hostCrew.MemberPlayerIds.Remove(owner.PlayerId);
        var viewB = OwnerExportView.Create(db, owner.PlayerId);
        Assert(viewB.Database.Crews[otherCrew.CrewId].SavedMissions.Count == 0,
            "when owner is in another crew, its missions must not be written");
        Assert(viewB.Database.Contracts.Count == 0, "other crew contracts must not be written");

        // Case C: no host_crew, owner is in a multi-member team crew -> its missions are NOT written.
        var dbC = WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
        var oC = dbC.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "OwnerC", "", false, true);
        var gC = dbC.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "GuestC", "", false, true);
        var teamC = dbC.Crews[oC.CrewId];
        teamC.IsExplicitTeam = true;
        dbC.Crews.Remove(gC.CrewId);
        gC.CrewId = teamC.CrewId;
        teamC.MemberPlayerIds.Add(gC.PlayerId);
        teamC.SavedMissions.Add(new MissionEntry { MissionIndex = 2, GoodPrefabIndex = 60, GoodCount = 5 });
        var viewC = OwnerExportView.Create(dbC, oC.PlayerId);
        Assert(viewC.Database.Crews[teamC.CrewId].SavedMissions.Count == 0,
            "non-host multi-member crew missions must not be written");
    }

    private static void TestOwnerExportViewRule8IntegrityAndDock()
    {
        var (db, owner, guest, hostCrew) = CreateHostCrewFixture();
        var ownerBoat = AddTestVessel(db, 10, 10, hostCrew.CrewId, owner.PlayerId);
        var guestBoat = AddTestVessel(db, 40, 40, hostCrew.CrewId, guest.PlayerId);

        // Boat-to-boat mooring from ownerBoat to guestBoat + valid dock mooring
        ownerBoat.Moorings.Add(new MooringLinkDto { MooringIndex = 0, IsVesselTarget = true, TargetBoatIndex = guestBoat.BoatIndex, IsActive = true });
        ownerBoat.Moorings.Add(new MooringLinkDto { MooringIndex = 1, IsVesselTarget = false, TargetDockId = 7, IsActive = true });

        // Owner standing on left boat, last visited Fort Aestrin (port 15)
        owner.SupportKind = SupportAnchorKind.Vessel;
        owner.SupportVesselId = guestBoat.VesselId;
        owner.SupportBoatIndex = guestBoat.BoatIndex;
        owner.SupportPos = new Vector3(1f, 2f, 3f);
        owner.LastVisitedPort = 15;

        // Owner holding an item whose LastConfirmedVesselId was guestBoat
        var handItem = AddTestItem(db, 8001, 50, ItemPlacementKind.PlayerHand, ItemAccessMode.Personal, owner.PlayerId, holderPlayer: owner.PlayerId);
        handItem.LastConfirmedKind = SupportAnchorKind.Vessel;
        handItem.LastConfirmedVesselId = guestBoat.VesselId;

        // Guest item sitting in owner's belt slot 2 -> must be left and belt slot cleared
        var guestBeltConflict = AddTestItem(db, 8002, 50, ItemPlacementKind.PlayerBelt, ItemAccessMode.Personal, guest.PlayerId, holderPlayer: owner.PlayerId, slotKey: 2);

        // Pending join request, market listing referencing guestBoat, mushroom dose for guest, guest guide sidecar
        hostCrew.PendingJoinRequests.Add(Guid.NewGuid());
        db.Markets[1].BoatListings[0].VesselId = guestBoat.VesselId;
        db.Markets[1].BoatListings[0].Purchased = true;
        db.Sidecars[CoopGuideScrollPolicy.SidecarKey(guest.PlayerId)] = new byte[] { 1 };
        db.Sidecars["freight:v1:" + Guid.NewGuid().ToString("N") + ":0"] = new byte[] { 1, 2, 3 };

        var view = OwnerExportView.Create(db, owner.PlayerId);
        var outOwner = view.Database.Players[owner.PlayerId];

        Assert(NativeRecoveryCatalog.TryKnown(15, out var fortAestrin), "Fort Aestrin must exist in recovery catalog");
        Assert(outOwner.SupportKind == SupportAnchorKind.Shore &&
            outOwner.SupportVesselId == Guid.Empty &&
            outOwner.SupportBoatIndex == 0 &&
            (outOwner.SupportPos - fortAestrin.RealPos).sqrMagnitude < 0.001f,
            "owner standing on left boat must be placed at last visited port dock");
        Assert(outOwner.BeltItemIds[2] == 0u && view.LeftItems.Contains(guestBeltConflict.ItemId),
            "left item in owner's belt must clear BeltItemIds slot");
        Assert(view.Database.Vessels[ownerBoat.VesselId].Moorings.Count == 1 &&
            !view.Database.Vessels[ownerBoat.VesselId].Moorings[0].IsVesselTarget,
            "mooring to left vessel must be dropped while dock mooring remains");
        Assert(view.Database.Items[handItem.ItemId].LastConfirmedVesselId == Guid.Empty &&
            view.Database.Items[handItem.ItemId].LastConfirmedKind == SupportAnchorKind.Shore,
            "kept hand item must not reference left vessel in LastConfirmedVesselId");
        Assert(view.Database.Players.Count == 1 && view.Database.Players.ContainsKey(owner.PlayerId),
            "only owner player remains");
        var outCrew = view.Database.Crews[hostCrew.CrewId];
        Assert(outCrew.MemberPlayerIds.SequenceEqual(new[] { owner.PlayerId }) &&
            outCrew.PendingJoinRequests.Count == 0 &&
            outCrew.OwnedVesselIds.SequenceEqual(new[] { ownerBoat.VesselId }),
            "kept crew must contain only kept members and vessels");
        Assert(view.Database.Markets[1].BoatListings[0].VesselId == Guid.Empty,
            "market listing must not reference left vessel");
        Assert(!view.Database.Sidecars.ContainsKey(CoopGuideScrollPolicy.SidecarKey(guest.PlayerId)),
            "guest guide sidecar must be removed from export view");

        // Must serialize/deserialize and build join bootstrap cleanly
        var rt = new WorldDatabase();
        rt.LoadWorldState(view.Database.SerializeWorldState());
        rt.LoadProfiles(view.Database.SerializeProfiles(Array.Empty<OperationReceiptRecord>()));
        rt.LoadMarkets(view.Database.SerializeMarkets());
        var boot = JoinBootstrapCodec.Decode(rt.BuildJoinBootstrapRaw(owner.PlayerId, 1, fullWorldExport: true));
        Assert(boot.Player.SupportKind == SupportAnchorKind.Shore && boot.Vessels.Count == 1 && boot.Items.Count == 1,
            "reloaded export view must produce valid join bootstrap");

        // Fallback when LastVisitedPort == -1
        owner.LastVisitedPort = -1;
        var viewNoPort = OwnerExportView.Create(db, owner.PlayerId);
        WorldDatabase.GetRegionStarterSpec(db.StartRegion, out _, out _, out _, out Vector3 starterDock, out _, out _, out _, out _, out _, out _);
        Assert(viewNoPort.Database.Players[owner.PlayerId].SupportKind == SupportAnchorKind.Shore &&
            (viewNoPort.Database.Players[owner.PlayerId].SupportPos - starterDock).sqrMagnitude < 0.001f,
            "unknown LastVisitedPort must fall back to starter region dock");
    }

    private static void TestOwnerExportViewRule9CoopGuideScroll()
    {
        var (db, owner, guest, hostCrew) = CreateHostCrewFixture();
        var ownerBoat = AddTestVessel(db, 10, 10, hostCrew.CrewId, owner.PlayerId);

        var ownerGuideBelt = AddTestItem(db, 9001, CoopGuideScrollPolicy.PrefabIndex, ItemPlacementKind.PlayerBelt,
            ItemAccessMode.Personal, owner.PlayerId, holderPlayer: owner.PlayerId, slotKey: 0, amount: CoopGuideScrollPolicy.ReservedAmount);
        var ownerGuideDeck = AddTestItem(db, 9002, CoopGuideScrollPolicy.PrefabIndex, ItemPlacementKind.VesselDeck,
            ItemAccessMode.Personal, owner.PlayerId, vesselId: ownerBoat.VesselId, amount: CoopGuideScrollPolicy.ReservedAmount);
        var ownerNormalScroll = AddTestItem(db, 9003, CoopGuideScrollPolicy.PrefabIndex, ItemPlacementKind.PlayerBelt,
            ItemAccessMode.Personal, owner.PlayerId, holderPlayer: owner.PlayerId, slotKey: 1, amount: 2f);
        var guestGuideBelt = AddTestItem(db, 9004, CoopGuideScrollPolicy.PrefabIndex, ItemPlacementKind.PlayerBelt,
            ItemAccessMode.Personal, guest.PlayerId, holderPlayer: guest.PlayerId, slotKey: 0, amount: CoopGuideScrollPolicy.ReservedAmount);
        var guestGuideOnOwnerBoat = AddTestItem(db, 9005, CoopGuideScrollPolicy.PrefabIndex, ItemPlacementKind.VesselDeck,
            ItemAccessMode.Personal, guest.PlayerId, vesselId: ownerBoat.VesselId, amount: CoopGuideScrollPolicy.ReservedAmount);
        // Owner's own Co-op Guide inside a left crate -> still neither written nor in LeftItems
        var guestCrate = AddTestItem(db, 9006, 70, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, guest.PlayerId, vesselId: ownerBoat.VesselId);
        var ownerGuideInLeftCrate = AddTestItem(db, 9007, CoopGuideScrollPolicy.PrefabIndex, ItemPlacementKind.Container,
            ItemAccessMode.Personal, owner.PlayerId, parentItemId: guestCrate.ItemId, amount: CoopGuideScrollPolicy.ReservedAmount);

        var view = OwnerExportView.Create(db, owner.PlayerId);
        AssertIdSet(view.Database.Items.Keys, new[] { ownerNormalScroll.ItemId }, "Rule 9 only non-guide scroll kept");
        AssertIdSet(view.LeftItems, new[] { guestGuideBelt.ItemId, guestGuideOnOwnerBoat.ItemId, guestCrate.ItemId },
            "Rule 9 guest guides left, owner guides excluded from LeftItems");
        Assert(!view.LeftItems.Contains(ownerGuideBelt.ItemId) &&
            !view.LeftItems.Contains(ownerGuideDeck.ItemId) &&
            !view.LeftItems.Contains(ownerGuideInLeftCrate.ItemId),
            "owner Co-op Guide scrolls must never appear in LeftItems");
        Assert(view.Database.Players[owner.PlayerId].BeltItemIds[0] == 0u &&
            view.Database.Players[owner.PlayerId].BeltItemIds[1] == ownerNormalScroll.ItemId,
            "owner belt slot for omitted Co-op Guide must be cleared while normal scroll remains");

        // Owner's Co-op Guide sidecar must also be removed from view.Database.Sidecars.
        db.Sidecars[CoopGuideScrollPolicy.SidecarKey(owner.PlayerId)] = new byte[] { 1 };
        db.Sidecars[CoopGuideScrollPolicy.SidecarKey(guest.PlayerId)] = new byte[] { 1 };
        // Minor 1: unowned Co-op Guide inside a left container goes to LeftItems.
        var unownedGuideInLeftCrate = AddTestItem(db, 9008, CoopGuideScrollPolicy.PrefabIndex, ItemPlacementKind.Container,
            ItemAccessMode.Public, parentItemId: guestCrate.ItemId, amount: CoopGuideScrollPolicy.ReservedAmount);
        var viewWithSidecar = OwnerExportView.Create(db, owner.PlayerId);
        Assert(!viewWithSidecar.Database.Sidecars.ContainsKey(CoopGuideScrollPolicy.SidecarKey(owner.PlayerId)) &&
            !viewWithSidecar.Database.Sidecars.ContainsKey(CoopGuideScrollPolicy.SidecarKey(guest.PlayerId)),
            "Rule 9 both owner and guest Co-op Guide sidecars must be removed from export view");
        Assert(viewWithSidecar.LeftItems.Contains(unownedGuideInLeftCrate.ItemId) &&
            !viewWithSidecar.Database.Items.ContainsKey(unownedGuideInLeftCrate.ItemId),
            "unowned Co-op Guide inside left container must be listed in LeftItems per Rule 6");
    }

    private static void TestHostLeftBehindCodec()
    {
        var (db, owner, guest, hostCrew) = CreateHostCrewFixture();
        var guestBoat = AddTestVessel(db, 40, 40, hostCrew.CrewId, guest.PlayerId);
        var cloneBoat = AddTestVessel(db, 1000, 10, hostCrew.CrewId, owner.PlayerId);
        var guestItem = AddTestItem(db, 5001, 50, ItemPlacementKind.WorldShore, ItemAccessMode.Personal, guest.PlayerId);
        var cloneItem = AddTestItem(db, 5002, 50, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, owner.PlayerId, vesselId: cloneBoat.VesselId);

        // Absent before Store
        Assert(!HostLeftBehind.TryRead(db, out _, out _), "absent host_left_behind must return false");

        var view = OwnerExportView.Create(db, owner.PlayerId);
        HostLeftBehind.Store(db, view);
        Assert(db.Sidecars.ContainsKey("host_left_behind"), "sidecar key must be host_left_behind");

        Assert(HostLeftBehind.TryRead(db, out Guid[] vessels, out uint[] items), "round trip must succeed");
        AssertIdSet(vessels, new[] { guestBoat.VesselId, cloneBoat.VesselId }, "HostLeftBehind vessels");
        AssertIdSet(items, new[] { guestItem.ItemId, cloneItem.ItemId }, "HostLeftBehind items");

        // Survives WorldDatabase serialization round trip
        var reloaded = new WorldDatabase();
        reloaded.LoadWorldState(db.SerializeWorldState());
        Assert(HostLeftBehind.TryRead(reloaded, out Guid[] rv, out uint[] ri), "reloaded sidecar must decode");
        AssertIdSet(rv, vessels, "reloaded vessels");
        AssertIdSet(ri, items, "reloaded items");

        // Empty lists round trip
        var emptyDb = WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
        emptyDb.Vessels.Clear();
        emptyDb.VesselByBoatIndex.Clear();
        var solo = emptyDb.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "Solo", "", false, true);
        HostLeftBehind.Store(emptyDb, OwnerExportView.Create(emptyDb, solo.PlayerId));
        Assert(HostLeftBehind.TryRead(emptyDb, out Guid[] ev, out uint[] ei) && ev.Length == 0 && ei.Length == 0,
            "empty HostLeftBehind must round trip");

        // Damaged bytes cases
        byte[] valid = (byte[])db.Sidecars["host_left_behind"].Clone();
        var damagedCases = new List<byte[]>
        {
            Array.Empty<byte>(),
            new byte[] { 1, 2, 3 },
            valid.Take(valid.Length - 1).ToArray(),
            valid.Concat(new byte[] { 0 }).ToArray(),
        };
        var flippedMagic = (byte[])valid.Clone(); flippedMagic[0] ^= 0xFF; damagedCases.Add(flippedMagic);
        var flippedVersion = (byte[])valid.Clone(); flippedVersion[4] ^= 0x01; damagedCases.Add(flippedVersion);
        var flippedBody = (byte[])valid.Clone(); flippedBody[10] ^= 0x01; damagedCases.Add(flippedBody);
        var flippedCrc = (byte[])valid.Clone(); flippedCrc[flippedCrc.Length - 1] ^= 0x80; damagedCases.Add(flippedCrc);

        // Valid-CRC payloads containing semantically invalid entries (Guid.Empty, duplicate Guid, 0u item, duplicate item)
        byte[] BuildWithCrc(Action<BinaryWriter> writeBody)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            writeBody(bw);
            byte[] body = ms.ToArray();
            uint crc = Crc32.Compute(body);
            bw.Write(crc);
            return ms.ToArray();
        }
        damagedCases.Add(BuildWithCrc(bw => { bw.Write(0x424C4853u); bw.Write((byte)1); bw.Write(1); bw.Write(Guid.Empty.ToByteArray()); bw.Write(0); }));
        var dupGuid = Guid.NewGuid();
        damagedCases.Add(BuildWithCrc(bw => { bw.Write(0x424C4853u); bw.Write((byte)1); bw.Write(2); bw.Write(dupGuid.ToByteArray()); bw.Write(dupGuid.ToByteArray()); bw.Write(0); }));
        damagedCases.Add(BuildWithCrc(bw => { bw.Write(0x424C4853u); bw.Write((byte)1); bw.Write(0); bw.Write(1); bw.Write(0u); }));
        damagedCases.Add(BuildWithCrc(bw => { bw.Write(0x424C4853u); bw.Write((byte)1); bw.Write(0); bw.Write(2); bw.Write(42u); bw.Write(42u); }));
        // Valid-CRC payloads with huge vessel/item counts
        damagedCases.Add(BuildWithCrc(bw => { bw.Write(0x424C4853u); bw.Write((byte)1); bw.Write(int.MaxValue); bw.Write(0); }));
        damagedCases.Add(BuildWithCrc(bw => { bw.Write(0x424C4853u); bw.Write((byte)1); bw.Write(65537); bw.Write(0); }));
        damagedCases.Add(BuildWithCrc(bw => { bw.Write(0x424C4853u); bw.Write((byte)1); bw.Write(0); bw.Write(int.MaxValue); }));
        damagedCases.Add(BuildWithCrc(bw => { bw.Write(0x424C4853u); bw.Write((byte)1); bw.Write(0); bw.Write(1000001); }));

        // Version 2 also says what the save got.
        Assert(HostLeftBehind.TryReadAll(db, out _, out _, out Guid[] saved, out uint nextItem) &&
            saved.OrderBy(id => id).SequenceEqual(view.Database.Vessels.Keys.OrderBy(id => id)) && nextItem == Math.Max(db.NextItemId, 5003u),
            "boats of the save and the next item number");
        damagedCases.Add(BuildWithCrc(bw => { bw.Write(0x424C4853u); bw.Write((byte)2); bw.Write(0); bw.Write(0); }));
        damagedCases.Add(BuildWithCrc(bw => { bw.Write(0x424C4853u); bw.Write((byte)2); bw.Write(0); bw.Write(0); bw.Write(1); bw.Write(7u); }));
        damagedCases.Add(BuildWithCrc(bw => { bw.Write(0x424C4853u); bw.Write((byte)2); bw.Write(0); bw.Write(0); bw.Write(int.MaxValue); bw.Write(7u); }));
        damagedCases.Add(BuildWithCrc(bw => { bw.Write(0x424C4853u); bw.Write((byte)2); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0u); }));
        damagedCases.Add(BuildWithCrc(bw => { bw.Write(0x424C4853u); bw.Write((byte)2); bw.Write(1); bw.Write(dupGuid.ToByteArray()); bw.Write(0);
            bw.Write(1); bw.Write(dupGuid.ToByteArray()); bw.Write(7u); }));

        for (int i = 0; i < damagedCases.Count; i++)
        {
            db.Sidecars["host_left_behind"] = damagedCases[i];
            Assert(!HostLeftBehind.TryRead(db, out _, out _), "damaged case " + i + " must return false");
        }
    }

    private static void TestOwnerExportViewSourceUntouched()
    {
        var (db, owner, guest, hostCrew) = CreateHostCrewFixture();
        hostCrew.UseSharedTreasury = true;
        hostCrew.Treasury = new[] { 900, 100, 0, 0 };
        guest.PersonalReserve = new[] { 400, 50, 0, 0 };
        var ownerBoat = AddTestVessel(db, 10, 10, hostCrew.CrewId, owner.PlayerId);
        var guestBoat = AddTestVessel(db, 40, 40, hostCrew.CrewId, guest.PlayerId);
        var cloneBoat = AddTestVessel(db, 1000, 10, hostCrew.CrewId, owner.PlayerId);
        AddTestItem(db, 7001, 50, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, owner.PlayerId, vesselId: ownerBoat.VesselId);
        AddTestItem(db, 7002, 50, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, guest.PlayerId, vesselId: ownerBoat.VesselId);
        AddTestItem(db, 7003, 50, ItemPlacementKind.VesselDeck, ItemAccessMode.Public, vesselId: guestBoat.VesselId);
        AddTestItem(db, 7004, 50, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, owner.PlayerId, vesselId: cloneBoat.VesselId);
        AddTestItem(db, 7005, CoopGuideScrollPolicy.PrefabIndex, ItemPlacementKind.PlayerBelt,
            ItemAccessMode.Personal, owner.PlayerId, holderPlayer: owner.PlayerId, slotKey: 0, amount: CoopGuideScrollPolicy.ReservedAmount);
        db.OwnedHouses[201] = hostCrew.CrewId;
        db.OwnedHouseOriginalBuyers[201] = owner.PlayerId;
        db.OwnedHouses[202] = hostCrew.CrewId;
        db.OwnedHouseOriginalBuyers[202] = guest.PlayerId;

        byte[] beforeWorld = db.SerializeWorldState();
        byte[] beforeProfiles = db.SerializeProfiles(Array.Empty<OperationReceiptRecord>());
        byte[] beforeMarkets = db.SerializeMarkets();

        var view = OwnerExportView.Create(db, owner.PlayerId);
        // Mutate the returned detached database to prove zero aliasing
        view.Database.Vessels.Clear();
        view.Database.Items.Clear();
        view.Database.Players[owner.PlayerId].Currencies[0] = -12345;
        view.Database.Sidecars.Clear();

        byte[] afterWorld = db.SerializeWorldState();
        byte[] afterProfiles = db.SerializeProfiles(Array.Empty<OperationReceiptRecord>());
        byte[] afterMarkets = db.SerializeMarkets();

        Assert(beforeWorld.SequenceEqual(afterWorld), "source world state bytes changed");
        Assert(beforeProfiles.SequenceEqual(afterProfiles), "source profiles bytes changed");
        Assert(beforeMarkets.SequenceEqual(afterMarkets), "source markets bytes changed");
    }

    private static void TestOwnerExportViewOwnerOnlyWorld()
    {
        var db = WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
        db.Vessels.Clear();
        db.VesselByBoatIndex.Clear();
        db.Items.Clear();
        var owner = db.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "SoloOwner", "", false, true);
        owner.HasCompletedInitialSpawn = true;
        owner.Currencies = new[] { 250, 50, 10, 0 };
        owner.PersonalReserve = new[] { 50, 0, 0, 0 };
        var crew = db.Crews[owner.CrewId];
        crew.SavedMissions.Add(new MissionEntry { MissionIndex = 0, OriginPort = 2, DestinationPort = 0, GoodPrefabIndex = 60, GoodCount = 2 });

        var dhow = AddTestVessel(db, 10, 10, crew.CrewId, owner.PlayerId);
        var sanbuq = AddTestVessel(db, 20, 20, crew.CrewId, owner.PlayerId);
        owner.SupportKind = SupportAnchorKind.Vessel;
        owner.SupportVesselId = dhow.VesselId;
        owner.SupportBoatIndex = dhow.BoatIndex;
        db.OwnedHouses[201] = crew.CrewId;
        db.OwnedHouseOriginalBuyers[201] = owner.PlayerId;
        db.PersistHousesSidecar();

        var deckItem = AddTestItem(db, 101, 50, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, owner.PlayerId, vesselId: dhow.VesselId);
        var crate = AddTestItem(db, 102, 70, ItemPlacementKind.VesselDeck, ItemAccessMode.Public, vesselId: sanbuq.VesselId);
        var inCrate = AddTestItem(db, 103, 71, ItemPlacementKind.Container, ItemAccessMode.Public, parentItemId: crate.ItemId);
        var belt = AddTestItem(db, 104, 52, ItemPlacementKind.PlayerBelt, ItemAccessMode.Personal, owner.PlayerId, holderPlayer: owner.PlayerId, slotKey: 0);
        var hand = AddTestItem(db, 105, 53, ItemPlacementKind.PlayerHand, ItemAccessMode.Personal, owner.PlayerId, holderPlayer: owner.PlayerId);
        var shore = AddTestItem(db, 106, 54, ItemPlacementKind.WorldShore, ItemAccessMode.Public);
        var missionCargo = AddTestItem(db, 107, 60, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, owner.PlayerId, vesselId: dhow.VesselId, missionIndex: 0);

        var view = OwnerExportView.Create(db, owner.PlayerId);
        Assert(view.LeftVessels.Count == 0 && view.LeftItems.Count == 0,
            "owner-only world with vanilla hulls must leave nothing behind");
        AssertIdSet(view.Database.Vessels.Keys, new[] { dhow.VesselId, sanbuq.VesselId }, "all vanilla vessels kept");
        AssertIdSet(view.Database.OwnedHouses.Keys, new ushort[] { 201 }, "owner house kept");
        AssertIdSet(view.Database.Items.Keys, new[] { deckItem.ItemId, crate.ItemId, inCrate.ItemId, belt.ItemId, hand.ItemId, shore.ItemId, missionCargo.ItemId },
            "all owner-only items kept");
        Assert(view.Database.Players[owner.PlayerId].Currencies.SequenceEqual(new[] { 300, 50, 10, 0 }),
            "owner wallet preserves Currencies + PersonalReserve");
        Assert(view.Database.Crews[crew.CrewId].SavedMissions.Count == 1, "owner solo mission kept");
        Assert(view.Database.Players[owner.PlayerId].SupportKind == SupportAnchorKind.Vessel &&
            view.Database.Players[owner.PlayerId].SupportVesselId == dhow.VesselId,
            "owner stays on kept boat");
    }

    private static void TestOwnerExportViewRound1Regressions()
    {
        // 1. Must Fix 1: Crew-access non-mission items (belt, hand, starter on boat) kept when keptMissionCrewId == Guid.Empty.
        // 1a: World without host_crew, owner in IsExplicitTeam.
        {
            var db = WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
            db.Vessels.Clear();
            db.VesselByBoatIndex.Clear();
            var owner = db.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "Owner", "", false, true);
            var guest = db.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "Guest", "", false, true);
            var team = db.Crews[owner.CrewId];
            team.IsExplicitTeam = true;
            db.Crews.Remove(guest.CrewId);
            guest.CrewId = team.CrewId;
            team.MemberPlayerIds.Add(guest.PlayerId);
            var boat = AddTestVessel(db, 10, 10, team.CrewId, owner.PlayerId);

            var beltCrew = AddTestItem(db, 101, 50, ItemPlacementKind.PlayerBelt, ItemAccessMode.Crew, ownerCrew: team.CrewId, holderPlayer: owner.PlayerId, slotKey: 0);
            var handCrew = AddTestItem(db, 102, 51, ItemPlacementKind.PlayerHand, ItemAccessMode.Crew, ownerCrew: team.CrewId, holderPlayer: owner.PlayerId);
            var starterOnBoat = AddTestItem(db, 103, 52, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, ownerCrew: team.CrewId, vesselId: boat.VesselId);
            var otherCrewMissionCargo = AddTestItem(db, 104, 60, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, ownerCrew: team.CrewId, vesselId: boat.VesselId, missionIndex: 0);

            var view = OwnerExportView.Create(db, owner.PlayerId);
            AssertIdSet(view.Database.Items.Keys, new[] { beltCrew.ItemId, handCrew.ItemId, starterOnBoat.ItemId },
                "non-host explicit team must keep owner's non-mission Crew items");
            AssertIdSet(view.LeftItems, new[] { otherCrewMissionCargo.ItemId },
                "non-host explicit team mission cargo must go to LeftItems");
        }

        // 1b: World WITH host_crew, owner moved into otherCrew -> non-mission items of ownerCrew and hostCrew kept.
        {
            var (db, owner, _, hostCrew) = CreateHostCrewFixture();
            var otherCrew = new CrewRecord { CrewId = Guid.NewGuid(), Name = "Other", IsExplicitTeam = true };
            db.Crews[otherCrew.CrewId] = otherCrew;
            hostCrew.MemberPlayerIds.Remove(owner.PlayerId);
            owner.CrewId = otherCrew.CrewId;
            otherCrew.MemberPlayerIds.Add(owner.PlayerId);
            var boat = AddTestVessel(db, 10, 10, hostCrew.CrewId, owner.PlayerId);

            var beltOtherCrew = AddTestItem(db, 111, 50, ItemPlacementKind.PlayerBelt, ItemAccessMode.Crew, ownerCrew: otherCrew.CrewId, holderPlayer: owner.PlayerId, slotKey: 0);
            var handHostCrew = AddTestItem(db, 112, 51, ItemPlacementKind.PlayerHand, ItemAccessMode.Crew, ownerCrew: hostCrew.CrewId, holderPlayer: owner.PlayerId);
            var deckHostCrew = AddTestItem(db, 113, 52, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, ownerCrew: hostCrew.CrewId, vesselId: boat.VesselId);
            var otherMissionCargo = AddTestItem(db, 114, 60, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, ownerCrew: otherCrew.CrewId, vesselId: boat.VesselId, missionIndex: 0);

            var view = OwnerExportView.Create(db, owner.PlayerId);
            AssertIdSet(view.Database.Items.Keys, new[] { beltOtherCrew.ItemId, handHostCrew.ItemId, deckHostCrew.ItemId },
                "owner in otherCrew keeps non-mission Crew items from ownerCrew/hostCrew");
            AssertIdSet(view.LeftItems, new[] { otherMissionCargo.ItemId },
                "otherCrew mission cargo goes to LeftItems");
            // Minor 2: boat re-bound to otherCrew must be in otherCrew.OwnedVesselIds; host_crew sidecar removed because hostCrew was removed.
            Assert(view.Database.Crews[otherCrew.CrewId].OwnedVesselIds.Contains(boat.VesselId),
                "re-bound kept vessel must be listed in ownerCrew.OwnedVesselIds");
            Assert(!view.Database.Sidecars.ContainsKey(HostCrewRecord.Key),
                "host_crew sidecar must be removed when hostCrewId is not in export db");
        }

        // 2. Must Fix 3 & 5: Host-crew mission cargo on left boat / in left crate / in guest hand -> LeftItems;
        //    guest personal item with unmatched MissionIndex >= 0 -> LeftItems.
        {
            var (db, owner, guest, hostCrew) = CreateHostCrewFixture();
            hostCrew.SavedMissions.Add(new MissionEntry { MissionIndex = 0, GoodPrefabIndex = 60, GoodCount = 3 });
            var ownerBoat = AddTestVessel(db, 10, 10, hostCrew.CrewId, owner.PlayerId);
            var guestBoat = AddTestVessel(db, 40, 40, hostCrew.CrewId, guest.PlayerId);
            var guestCrateOnOwnerBoat = AddTestItem(db, 200, 70, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, guest.PlayerId, vesselId: ownerBoat.VesselId);

            var validMission = AddTestItem(db, 201, 60, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, guest.PlayerId, vesselId: ownerBoat.VesselId, missionIndex: 0);
            var missionOnLeftBoat = AddTestItem(db, 202, 60, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, ownerCrew: hostCrew.CrewId, vesselId: guestBoat.VesselId, missionIndex: 0);
            var missionInLeftCrate = AddTestItem(db, 203, 60, ItemPlacementKind.Container, ItemAccessMode.Crew, ownerCrew: hostCrew.CrewId, parentItemId: guestCrateOnOwnerBoat.ItemId, missionIndex: 0);
            var missionInGuestHand = AddTestItem(db, 204, 60, ItemPlacementKind.PlayerHand, ItemAccessMode.Crew, ownerCrew: hostCrew.CrewId, holderPlayer: guest.PlayerId, missionIndex: 0);
            var guestStaleMissionSlot = AddTestItem(db, 205, 60, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, guest.PlayerId, vesselId: ownerBoat.VesselId, missionIndex: 3);
            var guestWrongPrefabMission = AddTestItem(db, 206, 99, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, guest.PlayerId, vesselId: ownerBoat.VesselId, missionIndex: 0);

            var view = OwnerExportView.Create(db, owner.PlayerId);
            AssertIdSet(view.Database.Items.Keys, new[] { validMission.ItemId }, "only matched host-crew mission cargo on kept boat stays");
            AssertIdSet(view.LeftItems, new[]
            {
                guestCrateOnOwnerBoat.ItemId, missionOnLeftBoat.ItemId, missionInLeftCrate.ItemId,
                missionInGuestHand.ItemId, guestStaleMissionSlot.ItemId, guestWrongPrefabMission.ItemId,
            }, "mission cargo on left boat/crate/guest hand and mismatched guest mission items must go to LeftItems");
        }

        // 3. Must Fix 2 & 5: Stale SceneKey ("parent:202", "parent:10000;inv:105"), stale LastConfirmedSceneKey,
        //    stale HolderPlayerId on deck item, stale ParentItemId on deck/belt, and cyclic ParentItemId graph.
        {
            var (db, owner, guest, hostCrew) = CreateHostCrewFixture();
            var ownerBoat = AddTestVessel(db, 10, 10, hostCrew.CrewId, owner.PlayerId);
            db.OwnedHouses[202] = hostCrew.CrewId;
            db.OwnedHouseOriginalBuyers[202] = guest.PlayerId;
            db.PersistHousesSidecar();

            var beltStaleScene = AddTestItem(db, 301, 50, ItemPlacementKind.PlayerBelt, ItemAccessMode.Personal, owner.PlayerId,
                holderPlayer: owner.PlayerId, slotKey: 0, sceneKey: "parent:202");
            var handStaleLastConf = AddTestItem(db, 302, 51, ItemPlacementKind.PlayerHand, ItemAccessMode.Personal, owner.PlayerId,
                holderPlayer: owner.PlayerId, sceneKey: "parent:202");
            handStaleLastConf.LastConfirmedKind = SupportAnchorKind.Shore;
            handStaleLastConf.LastConfirmedSceneKey = "parent:202";
            var crate = AddTestItem(db, 303, 70, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, owner.PlayerId, vesselId: ownerBoat.VesselId);
            var inCrateStaleCloneScene = AddTestItem(db, 304, 71, ItemPlacementKind.Container, ItemAccessMode.Public,
                parentItemId: crate.ItemId, sceneKey: "parent:10000;inv:105");
            var deckStaleHolder = AddTestItem(db, 305, 52, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, owner.PlayerId,
                vesselId: ownerBoat.VesselId, holderPlayer: guest.PlayerId, parentItemId: 999999u);
            // Cyclic container graph A <-> B
            var cycA = AddTestItem(db, 310, 70, ItemPlacementKind.Container, ItemAccessMode.Personal, owner.PlayerId, parentItemId: 311);
            var cycB = AddTestItem(db, 311, 70, ItemPlacementKind.Container, ItemAccessMode.Personal, owner.PlayerId, parentItemId: 310);

            var view = OwnerExportView.Create(db, owner.PlayerId);
            AssertIdSet(view.Database.Items.Keys, new[] { beltStaleScene.ItemId, handStaleLastConf.ItemId, crate.ItemId, inCrateStaleCloneScene.ItemId, deckStaleHolder.ItemId },
                "items with stale SceneKey/HolderPlayerId must be kept");
            AssertIdSet(view.LeftItems, new[] { cycA.ItemId, cycB.ItemId }, "cyclic ParentItemId containers must go to LeftItems");
            Assert(view.Database.Items[beltStaleScene.ItemId].SceneKey == "", "belt stale parent:202 must be cleared");
            Assert(view.Database.Items[handStaleLastConf.ItemId].SceneKey == "" &&
                view.Database.Items[handStaleLastConf.ItemId].LastConfirmedSceneKey == "",
                "hand stale SceneKey and LastConfirmedSceneKey must be cleared");
            Assert(view.Database.Items[inCrateStaleCloneScene.ItemId].SceneKey == "inv:105",
                "kept child in crate must strip parent:10000 while preserving inv:105");
            Assert(view.Database.Items[deckStaleHolder.ItemId].HolderPlayerId == Guid.Empty &&
                view.Database.Items[deckStaleHolder.ItemId].ParentItemId == 0u,
                "deck item stale HolderPlayerId and ParentItemId must be cleared");
        }

        // 4. Must Fix 4 & 5: WST8 NativeWalls + NativeLampSockets, MushroomDoses + native-mushroom:1 sidecar,
        //    legacy mission sidecars, and keptCrewId == Guid.Empty.
        {
            const DurableWorldFeatures features = DurableWorldFeatures.ScopedAuthorityV1 |
                                                  DurableWorldFeatures.NativeWallsV1 |
                                                  DurableWorldFeatures.NativeLampSocketsV1 |
                                                  DurableWorldFeatures.NativeConsumptionV1 |
                                                  DurableWorldFeatures.CompleteNativeConsumptionV1 |
                                                  DurableWorldFeatures.StrangeMushroomDeliveryV1;
            var (db, owner, guest, hostCrew) = CreateHostCrewFixture();
            db.InitializeDurableCommandWorld(features);
            var ownerBoat = AddTestVessel(db, 10, 10, hostCrew.CrewId, owner.PlayerId);
            var guestBoat = AddTestVessel(db, 40, 40, hostCrew.CrewId, guest.PlayerId);

            // Valid wall hook + mounted lamp on ownerBoat
            var ownerWallHook = new ItemRecord
            {
                ItemId = 401, PrefabIndex = NativeLampSocketCatalog.LampHook, Placement = ItemPlacementKind.Fixture,
                VesselId = ownerBoat.VesselId, ItemRevision = 2, LifecycleRevision = 2,
                LocalPos = new Vector3(1f, 1f, 1f), LastConfirmedKind = SupportAnchorKind.Vessel,
                LastConfirmedVesselId = ownerBoat.VesselId, LastConfirmedPos = new Vector3(1f, 1f, 1f),
                NativeWall = new NativeWallMountMark(NativeWallFrame.VesselWalkColV1, ownerBoat.VesselId,
                    ownerBoat.Generation, 401, NativeLampSocketCatalog.LampHook, 2, ownerBoat.BoatIndex, ownerBoat.PrefabIndex),
            };
            var ownerLamp = new ItemRecord
            {
                ItemId = 402, PrefabIndex = 110, Placement = ItemPlacementKind.Fixture,
                VesselId = ownerBoat.VesselId, ParentItemId = 401, NativeSocket = NativeSocketKind.VanillaLamp,
                ItemRevision = 2, LifecycleRevision = 2, LocalPos = new Vector3(1f, 1f, 1f),
                LastConfirmedKind = SupportAnchorKind.Vessel, LastConfirmedVesselId = ownerBoat.VesselId,
                LastConfirmedPos = new Vector3(1f, 1f, 1f),
            };
            // Wall hook + lamp on guestBoat (must be left and not crash WST8 serialization)
            var guestWallHook = new ItemRecord
            {
                ItemId = 403, PrefabIndex = NativeLampSocketCatalog.LampHook, Placement = ItemPlacementKind.Fixture,
                VesselId = guestBoat.VesselId, ItemRevision = 2, LifecycleRevision = 2,
                LocalPos = new Vector3(1f, 1f, 1f), LastConfirmedKind = SupportAnchorKind.Vessel,
                LastConfirmedVesselId = guestBoat.VesselId, LastConfirmedPos = new Vector3(1f, 1f, 1f),
                NativeWall = new NativeWallMountMark(NativeWallFrame.VesselWalkColV1, guestBoat.VesselId,
                    guestBoat.Generation, 403, NativeLampSocketCatalog.LampHook, 2, guestBoat.BoatIndex, guestBoat.PrefabIndex),
            };
            var guestLamp = new ItemRecord
            {
                ItemId = 404, PrefabIndex = 110, Placement = ItemPlacementKind.Fixture,
                VesselId = guestBoat.VesselId, ParentItemId = 403, NativeSocket = NativeSocketKind.VanillaLamp,
                ItemRevision = 2, LifecycleRevision = 2, LocalPos = new Vector3(1f, 1f, 1f),
                LastConfirmedKind = SupportAnchorKind.Vessel, LastConfirmedVesselId = guestBoat.VesselId,
                LastConfirmedPos = new Vector3(1f, 1f, 1f),
            };
            // Kept boat hook with corrupt/stale NativeWall referencing guestBoat -> mark must be cleared so WST8 serializes cleanly
            var corruptWallHook = new ItemRecord
            {
                ItemId = 405, PrefabIndex = NativeLampSocketCatalog.LampHook, Placement = ItemPlacementKind.Fixture,
                VesselId = ownerBoat.VesselId, ItemRevision = 2, LifecycleRevision = 2,
                LocalPos = new Vector3(2f, 1f, 1f), LastConfirmedKind = SupportAnchorKind.Vessel,
                LastConfirmedVesselId = ownerBoat.VesselId, LastConfirmedPos = new Vector3(2f, 1f, 1f),
                NativeWall = new NativeWallMountMark(NativeWallFrame.VesselWalkColV1, guestBoat.VesselId,
                    guestBoat.Generation, 405, NativeLampSocketCatalog.LampHook, 2, guestBoat.BoatIndex, guestBoat.PrefabIndex),
            };
            db.Items[401] = ownerWallHook;
            db.Items[402] = ownerLamp;
            db.Items[403] = guestWallHook;
            db.Items[404] = guestLamp;
            db.NativeLampSocketOwnership.Restore(db.Items.Values);

            // Guest MushroomDose + materialized native-mushroom:1 sidecar + legacy mission sidecars
            db.SetMushroomDose(guest.PlayerId, new NativeMushroomDose(1, 1000, 10f));
            db.SerializeWorldState(); // materializes native-mushroom:1 for guest
            Assert(db.Sidecars.ContainsKey("native-mushroom:1"), "precondition: native-mushroom:1 materialized");
            db.Items[405] = corruptWallHook;
            db.Sidecars["mission-accept-fence:v1:" + guest.PlayerId.ToString("N")] = new byte[] { 1, 0, 0, 0 };
            db.Sidecars["mission-history:v1:" + guest.PlayerId.ToString("N")] = new byte[] { 1, 2, 3 };
            db.Sidecars["mission-accept-fence:v1:" + owner.PlayerId.ToString("N")] = new byte[] { 2, 0, 0, 0 };

            var view = OwnerExportView.Create(db, owner.PlayerId);
            AssertIdSet(view.Database.Items.Keys, new uint[] { 401, 402, 405 }, "WST8 kept items");
            AssertIdSet(view.LeftItems, new uint[] { 403, 404 }, "WST8 left boat wall/lamp in LeftItems");
            Assert(view.Database.Items[401].NativeWall.HasValue && view.Database.Items[402].NativeSocket == NativeSocketKind.VanillaLamp,
                "valid wall+lamp on kept boat preserved");
            Assert(!view.Database.Items[405].NativeWall.HasValue, "invalid wall mark pointing to left boat must be cleared");
            Assert(!view.Database.MushroomDoses.ContainsKey(guest.PlayerId) &&
                !view.Database.Sidecars.ContainsKey("native-mushroom:1"),
                "guest mushroom dose and stale native-mushroom:1 sidecar must be removed");
            Assert(!view.Database.Sidecars.ContainsKey("mission-accept-fence:v1:" + guest.PlayerId.ToString("N")) &&
                !view.Database.Sidecars.ContainsKey("mission-history:v1:" + guest.PlayerId.ToString("N")) &&
                view.Database.Sidecars.ContainsKey("mission-accept-fence:v1:" + owner.PlayerId.ToString("N")),
                "legacy mission sidecars of guests removed while owner's kept");

            var rt = new WorldDatabase();
            rt.LoadWorldState(view.Database.SerializeWorldState());
            rt.LoadProfiles(view.Database.SerializeProfiles(Array.Empty<OperationReceiptRecord>()));
            Assert(rt.Items[401].NativeWall.HasValue && rt.Items[402].NativeSocket == NativeSocketKind.VanillaLamp,
                "WST8 export view must serialize and reload cleanly");
        }

        // 5. Must Fix 1 (Round 2): keptCrewId == Guid.Empty preserves owner's house by synthesizing a solo crew;
        //    without houses, resets ownerPlayer.CrewId to Guid.Empty.
        {
            var db = WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
            db.Vessels.Clear();
            db.VesselByBoatIndex.Clear();
            var owner = db.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "CrewlessOwner", "", false, true);
            Guid missingCrewId = owner.CrewId;
            db.Crews.Remove(missingCrewId);
            var boat = AddTestVessel(db, 10, 10, missingCrewId, owner.PlayerId);
            db.OwnedHouses[201] = missingCrewId;
            db.OwnedHouseOriginalBuyers[201] = owner.PlayerId;
            db.PersistHousesSidecar();
            var houseItem = AddTestItem(db, 501, 50, ItemPlacementKind.WorldShore, sceneKey: "parent:201");

            var view = OwnerExportView.Create(db, owner.PlayerId);
            Guid synthCrewId = view.Database.Players[owner.PlayerId].CrewId;
            Assert(synthCrewId != Guid.Empty && synthCrewId != missingCrewId && view.Database.Crews.ContainsKey(synthCrewId),
                "crewless owner with house must synthesize a valid solo crew in export db");
            Assert(view.Database.OwnedHouses.TryGetValue(201, out Guid houseCrew) && houseCrew == synthCrewId &&
                view.Database.OwnedHouseOriginalBuyers[201] == owner.PlayerId,
                "owner house must stay kept and bound to synthesized crew");
            Assert(view.Database.Crews[synthCrewId].OwnedVesselIds.Contains(boat.VesselId),
                "kept boat must be listed in synthesized crew OwnedVesselIds");
            Assert(view.Database.Items.ContainsKey(houseItem.ItemId) && view.Database.Items[houseItem.ItemId].SceneKey == "parent:201",
                "item inside kept house must remain with parent:201");
            var boot = JoinBootstrapCodec.Decode(view.Database.BuildJoinBootstrapRaw(owner.PlayerId, 1, fullWorldExport: true));
            Assert(boot.PlayerCrewHouses != null && boot.PlayerCrewHouses.Contains((ushort)201),
                "owner house must appear in JoinBootstrapData.PlayerCrewHouses");
            var rt = new WorldDatabase();
            rt.LoadWorldState(view.Database.SerializeWorldState());
            Assert(rt.OwnedHouses.TryGetValue(201, out Guid reloadedHouseCrew) && reloadedHouseCrew == synthCrewId,
                "owner house must survive SerializeWorldState -> LoadWorldState");

            // Without houses, crewless owner resets CrewId to Guid.Empty.
            var dbNoHouse = WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
            dbNoHouse.Vessels.Clear();
            dbNoHouse.VesselByBoatIndex.Clear();
            var ownerNoHouse = dbNoHouse.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "CrewlessNoHouse", "", false, true);
            dbNoHouse.Crews.Remove(ownerNoHouse.CrewId);
            var viewNoHouse = OwnerExportView.Create(dbNoHouse, ownerNoHouse.PlayerId);
            Assert(viewNoHouse.Database.Players[ownerNoHouse.PlayerId].CrewId == Guid.Empty &&
                viewNoHouse.Database.Crews.Count == 0 && viewNoHouse.Database.OwnedHouses.Count == 0,
                "crewless owner without houses must reset CrewId to Guid.Empty");
        }
    }

    private static void TestOwnerExportViewRound2Regressions()
    {
        // 1. Must Fix 1b: owner != Guid.Empty but ownerPlayer == null -> house goes to leftHouses and items in it go to LeftItems.
        {
            var db = WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
            db.Vessels.Clear();
            db.VesselByBoatIndex.Clear();
            Guid missingOwner = Guid.NewGuid();
            Guid someCrew = Guid.NewGuid();
            db.OwnedHouses[201] = someCrew;
            db.OwnedHouseOriginalBuyers[201] = missingOwner;
            db.PersistHousesSidecar();
            var itemInHouse = AddTestItem(db, 601, 50, ItemPlacementKind.WorldShore, sceneKey: "parent:201");

            var view = OwnerExportView.Create(db, missingOwner);
            Assert(view.Database.OwnedHouses.Count == 0 && view.Database.OwnedHouseOriginalBuyers.Count == 0,
                "house must not be kept when ownerPlayer does not exist");
            Assert(!view.Database.Items.ContainsKey(itemInHouse.ItemId) && view.LeftItems.Contains(itemInHouse.ItemId),
                "item inside unkept house must go to LeftItems");
        }

        // 2. Must Fix 2: WST8 nailed deck hook (NativeWall == null) with valid lamp, competing lamp, and nested child on lamp.
        {
            const DurableWorldFeatures features = DurableWorldFeatures.ScopedAuthorityV1 |
                                                  DurableWorldFeatures.NativeWallsV1 |
                                                  DurableWorldFeatures.NativeLampSocketsV1;
            var (db, owner, _, hostCrew) = CreateHostCrewFixture();
            db.InitializeDurableCommandWorld(features);
            var ownerBoat = AddTestVessel(db, 10, 10, hostCrew.CrewId, owner.PlayerId);

            var deckHook = new ItemRecord
            {
                ItemId = 410, PrefabIndex = NativeLampSocketCatalog.LampHook, Placement = ItemPlacementKind.VesselDeck,
                Nailed = true, VesselId = ownerBoat.VesselId, LocalPos = new Vector3(1f, 1f, 1f),
                LastConfirmedKind = SupportAnchorKind.Vessel, LastConfirmedVesselId = ownerBoat.VesselId,
            };
            var validLamp = new ItemRecord
            {
                ItemId = 411, PrefabIndex = 110, Placement = ItemPlacementKind.Fixture,
                VesselId = ownerBoat.VesselId, ParentItemId = 410, NativeSocket = NativeSocketKind.VanillaLamp,
                ItemRevision = 2, LifecycleRevision = 2, LocalPos = new Vector3(1f, 1f, 1f),
                LastConfirmedKind = SupportAnchorKind.Vessel, LastConfirmedVesselId = ownerBoat.VesselId,
            };
            var competingOnHook = new ItemRecord
            {
                ItemId = 412, PrefabIndex = 110, Placement = ItemPlacementKind.Container,
                VesselId = ownerBoat.VesselId, ParentItemId = 410, NativeSocket = NativeSocketKind.None,
                ItemRevision = 2, LifecycleRevision = 2, LocalPos = new Vector3(1f, 1f, 1f),
                LastConfirmedKind = SupportAnchorKind.Vessel, LastConfirmedVesselId = ownerBoat.VesselId,
            };
            var childOnLamp = new ItemRecord
            {
                ItemId = 413, PrefabIndex = 50, Placement = ItemPlacementKind.Container,
                VesselId = ownerBoat.VesselId, ParentItemId = 411,
                LocalPos = new Vector3(1f, 1f, 1f),
                LastConfirmedKind = SupportAnchorKind.Vessel, LastConfirmedVesselId = ownerBoat.VesselId,
            };
            db.Items[410] = deckHook;
            db.Items[411] = validLamp;
            db.Items[412] = competingOnHook;
            db.Items[413] = childOnLamp;

            var view = OwnerExportView.Create(db, owner.PlayerId);
            Assert(view.Database.Items[411].NativeSocket == NativeSocketKind.VanillaLamp &&
                view.Database.Items[411].ParentItemId == 410u,
                "lowest-ItemId valid lamp must stay mounted on deck hook");
            Assert(view.Database.Items[412].NativeSocket == NativeSocketKind.None &&
                view.Database.Items[412].ParentItemId == 0u &&
                view.Database.Items[412].Placement == ItemPlacementKind.VesselDeck,
                "overlapping child on occupied deck hook must clear ParentItemId and detach to VesselDeck");
            Assert(view.Database.Items[413].ParentItemId == 0u &&
                view.Database.Items[413].Placement == ItemPlacementKind.VesselDeck,
                "item parented onto mounted lamp must detach cleanly to VesselDeck");

            var rt = new WorldDatabase();
            rt.LoadWorldState(view.Database.SerializeWorldState());
            Assert(rt.Items[411].NativeSocket == NativeSocketKind.VanillaLamp,
                "WST8 nailed deck hook export view must serialize and reload without overlap errors");
        }

        // 3. Must Fix 3: closed / fenced host_crew crate (AccessMode == Crew, MissionIndex >= 0) on owner's boat/belt stays kept with MissionIndex == -1.
        {
            var (db, owner, _, hostCrew) = CreateHostCrewFixture();
            hostCrew.SavedMissions.Add(new MissionEntry { MissionIndex = 0, GoodPrefabIndex = 60, GoodCount = 2 });
            var ownerBoat = AddTestVessel(db, 10, 10, hostCrew.CrewId, owner.PlayerId);

            var activeCargo = AddTestItem(db, 701, 60, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, ownerCrew: hostCrew.CrewId, vesselId: ownerBoat.VesselId, missionIndex: 0);
            var closedSlotCrate = AddTestItem(db, 702, 61, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, ownerCrew: hostCrew.CrewId, vesselId: ownerBoat.VesselId, missionIndex: 2);
            var fencedBeltCrate = AddTestItem(db, 703, 60, ItemPlacementKind.PlayerBelt, ItemAccessMode.Crew, ownerCrew: hostCrew.CrewId, holderPlayer: owner.PlayerId, slotKey: 0, missionIndex: 0);
            LegacyMissionCargoFence.Record(db, new uint[] { fencedBeltCrate.ItemId });

            var view = OwnerExportView.Create(db, owner.PlayerId);
            AssertIdSet(view.Database.Items.Keys, new[] { activeCargo.ItemId, closedSlotCrate.ItemId, fencedBeltCrate.ItemId },
                "closed and fenced host_crew crates on owner's boat/belt must stay kept");
            Assert(view.LeftItems.Count == 0, "closed/fenced host_crew crates must not go to LeftItems");
            Assert(view.Database.Items[activeCargo.ItemId].MissionIndex == 0, "active host_crew mission cargo keeps MissionIndex");
            Assert(view.Database.Items[closedSlotCrate.ItemId].MissionIndex == -1 &&
                view.Database.Items[fencedBeltCrate.ItemId].MissionIndex == -1,
                "closed/fenced host_crew crates must reset MissionIndex to -1 so they cannot rebind");
        }

        // 4. Minor 1: owner's own Co-op Guide on deck with stale HolderPlayerId = guest is omitted (NOT in LeftItems).
        {
            var (db, owner, guest, hostCrew) = CreateHostCrewFixture();
            var ownerBoat = AddTestVessel(db, 10, 10, hostCrew.CrewId, owner.PlayerId);
            var ownerDeckGuideStaleHolder = AddTestItem(db, 801, CoopGuideScrollPolicy.PrefabIndex, ItemPlacementKind.VesselDeck,
                ItemAccessMode.Personal, owner.PlayerId, vesselId: ownerBoat.VesselId, holderPlayer: guest.PlayerId, amount: CoopGuideScrollPolicy.ReservedAmount);

            var view = OwnerExportView.Create(db, owner.PlayerId);
            Assert(!view.Database.Items.ContainsKey(ownerDeckGuideStaleHolder.ItemId) &&
                !view.LeftItems.Contains(ownerDeckGuideStaleHolder.ItemId),
                "owner's Co-op Guide on deck with stale HolderPlayerId must be omitted, not sent to LeftItems");
        }
    }
}
