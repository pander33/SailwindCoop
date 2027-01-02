using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunHostedGuestCarryoverTests(string root)
    {
        Test("HostThisGame T11: only a genesis for this owner accepts guests", TestCarryoverGenesisOnly);
        Test("HostThisGame T11: refusals keep the previous world unchanged", TestCarryoverRefusals);
        Test("HostThisGame T11: unqualified Vittles recipe worlds cannot cross a native guest carryover cut", TestCarryoverVittlesFence);
        Test("Vittles pruned namespace: native consumption, normal checkpoint pruning and cold export", () => TestVittlesPrunedAfterEating(root));
        Test("Vittles pruned namespace: damaged proof, unbound native rows and late overlays still refuse", TestVittlesPrunedProof);
        Test("Vittles native recipes carry guest IDs and VIT1 while the current solo owner wins",TestVittlesNativeCarryover);
        Test("Vittles native recipes refuse a full guest state cut rather than lose the carried recipe",TestVittlesCarryoverCapacity);
        Test("Vittles pure water: cold rehost preserves guest volume and scoped cut without resurrecting owner water",()=>TestVittlesPlainWaterCarryover(root));
        Test("Vittles native recipes: drying meat stays with the guest across cold rehost and cannot be written to the owner slot",()=>TestVittlesDryingGuest(root));
        Test("Vittles native recipes: unsupported packed guests survive cold rehost, never leak into native owner projection",()=>TestVittlesTransportOnlyGuests(root));
        Test("HostThisGame T11: rules 1-3 players, money and crews", TestCarryoverPlayersAndCrews);
        Test("HostThisGame T11: rules 4-6 boats, numbers, moorings and place", TestCarryoverVessels);
        Test("HostThisGame T11: rule 7 items, parents, belts and hands", TestCarryoverItems);
        Test("HostThisGame T11: rule 7 things from a boat the owner no longer has", TestCarryoverLostBoat);
        Test("HostThisGame T11: things used up, sold or removed since the write-back are skipped", TestCarryoverUsedUpThings);
        Test("HostThisGame T11: boats and things bought after the write-back come too", TestCarryoverLaterPurchases);
        Test("HostThisGame T11: a list from an earlier build is used as before", TestCarryoverOldList);
        Test("HostThisGame T11: rules 8-10 houses, missions and positions", TestCarryoverHousesMissionsPlaces);
        Test("HostThisGame T11: conservation, references and equal results", TestCarryoverConservation);
        Test("HostThisGame T11: sidecar rows with item ids", TestCarryoverItemSidecars);
        Test("HostThisGame T11: sidecar rows with boats", TestCarryoverBoatSidecars);
        Test("HostThisGame T11: pictures, charts and mod state", TestCarryoverMediaAndModState);
        Test("HostThisGame T11: debts come with the crate or stop the start", TestCarryoverDebts);
        Test("HostThisGame T11: freight, issued goods and unknown records", TestCarryoverIssued);
        Test("HostThisGame T11: rule 11 host crew, live and after WAL replay", () => TestCarryoverHostCrew(root));
        Test("HostThisGame T11: full host crew", () => TestCarryoverFullHostCrew(root));
        Test("HostThisGame T11: a guest of a long world accepts a mission at once", () => TestCarryoverMissionAfterLongWorld(root));
        Test("HostThisGame T11: owner joins as without guests", () => TestCarryoverOwnerJoin(root));
        Test("HostThisGame T11: three hosted worlds in a row", () => TestCarryoverThreeWorlds(root));
        Test("HostThisGame T11: old world without guests changes only the mark", TestCarryoverNothingToDo);
    }

    private const int CarryPortOwner = 2, CarryPortGuest = 11;

    /// <summary>An old hosted world with an owner, two guests in the host crew, one guest in an own crew and their things.</summary>
    private sealed class CarryWorld
    {
        internal ClientIdentity OwnerKey;
        internal WorldDatabase Old;
        internal PlayerRecord Owner, First, Second, Solo;
        internal CrewRecord HostCrew, SoloCrew;
        internal VesselRecord Slot, Clone, FirstBoat, SoloBoat, StoredBoat;
    }

    private static string CarryBytes(WorldDatabase db) => Convert.ToBase64String(db.SerializeWorldState()) + ":" +
        Convert.ToBase64String(db.SerializeProfiles(Array.Empty<OperationReceiptRecord>())) + ":" + string.Join(";",
            db.Sidecars.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => s.Key + "=" + Convert.ToBase64String(s.Value)));

    private static MissionEntry CarryMission(byte index, int good, int count, int destination) => new MissionEntry
    {
        MissionIndex = index, GoodPrefabIndex = good, GoodCount = count, OriginPort = 2, DestinationPort = destination,
        TotalPrice = 500, DueDay = 30, InsuranceLevel = 0f, Distance = 10f,
    };

    private static CarryWorld CreateCarryWorld(ClientIdentity key = null)
    {
        var c = new CarryWorld { OwnerKey = key ?? IdentityCrypto.GenerateIdentity() };
        var db = c.Old = WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
        db.IsNewWorld = false;
        db.Vessels.Clear();
        db.VesselByBoatIndex.Clear();
        db.Items.Clear();
        db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
        EmbeddedWorldOrigin.RecordNew(db, c.OwnerKey.PlayerId, IdentityCrypto.ToHex(c.OwnerKey.PublicKey));
        PlayerRecord Add(Guid id, string name, short port)
        {
            var p = db.GetOrCreatePlayerWithOptions(id, name, "", false, true);
            p.HasCompletedInitialSpawn = true;
            p.StarterBoatGranted = true;
            p.LastVisitedPort = port;
            p.SupportPos = new Vector3(100f, 2f, 100f);
            return p;
        }
        c.Owner = Add(c.OwnerKey.PlayerId, "Owner", CarryPortOwner);
        c.First = Add(Guid.NewGuid(), "First", CarryPortGuest);
        c.Second = Add(Guid.NewGuid(), "Second", CarryPortGuest);
        c.Solo = Add(Guid.NewGuid(), "Solo", CarryPortGuest);
        c.HostCrew = db.Crews[c.Owner.CrewId];
        c.HostCrew.IsExplicitTeam = true;
        c.HostCrew.LeaderPlayerId = c.Owner.PlayerId;
        foreach (var guest in new[] { c.First, c.Second })
        {
            db.Crews.Remove(guest.CrewId);
            guest.CrewId = c.HostCrew.CrewId;
            c.HostCrew.MemberPlayerIds.Add(guest.PlayerId);
        }
        c.SoloCrew = db.Crews[c.Solo.CrewId];
        HostCrewRecord.Record(db, c.Owner.PlayerId, c.HostCrew.CrewId);

        Guid host = c.HostCrew.CrewId;
        VesselRecord Boat(ushort index, int prefab, Guid crew, Guid title, float x, bool stored = false)
        {
            var v = AddTestVessel(db, index, prefab, crew, title, stored);
            v.RealPos = new Vector3(x, 0f, 50f);
            v.CustomName = "boat " + index;
            return v;
        }
        c.Slot = Boat(10, 10, host, c.Owner.PlayerId, 0f);
        c.Clone = Boat(1000, 10, host, c.Owner.PlayerId, 100f);
        c.FirstBoat = Boat(1010, 20, host, c.First.PlayerId, 200f);
        c.SoloBoat = Boat(20, 20, c.SoloCrew.CrewId, c.Solo.PlayerId, 300f);
        c.StoredBoat = Boat(1020, 20, host, c.First.PlayerId, 0f, stored: true);

        c.HostCrew.SavedMissions.Add(CarryMission(0, 40, 3, 5));
        c.SoloCrew.SavedMissions.Add(CarryMission(1, 41, 2, 6));
        Guid first = c.First.PlayerId, solo = c.Solo.PlayerId;
        AddTestItem(db, 1, 5, ItemPlacementKind.VesselDeck, vesselId: c.Slot.VesselId); // the owner's
        AddTestItem(db, 2, 90, ItemPlacementKind.VesselDeck, vesselId: c.Slot.VesselId); // the owner's crate
        AddTestItem(db, 3, 6, ItemPlacementKind.Container, ItemAccessMode.Personal, first, vesselId: c.Slot.VesselId, parentItemId: 2);
        AddTestItem(db, 4, 90, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, first, vesselId: c.Slot.VesselId);
        AddTestItem(db, 5, 90, ItemPlacementKind.Container, ItemAccessMode.Personal, first, vesselId: c.Slot.VesselId, parentItemId: 4);
        AddTestItem(db, 6, 7, ItemPlacementKind.Container, ItemAccessMode.Public, vesselId: c.Slot.VesselId, parentItemId: 5);
        AddTestItem(db, 7, 8, ItemPlacementKind.PlayerBelt, ItemAccessMode.Personal, first, holderPlayer: first, slotKey: 1);
        AddTestItem(db, 8, 9, ItemPlacementKind.PlayerHand, ItemAccessMode.Personal, c.Second.PlayerId, holderPlayer: c.Second.PlayerId);
        AddTestItem(db, 9, 11, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, ownerCrew: host, vesselId: c.Clone.VesselId);
        AddTestItem(db, 10, 40, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, ownerCrew: host, vesselId: c.FirstBoat.VesselId, missionIndex: 0);
        AddTestItem(db, 11, 40, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, first, vesselId: c.FirstBoat.VesselId, missionIndex: 0);
        AddTestItem(db, 12, 41, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, ownerCrew: c.SoloCrew.CrewId, vesselId: c.SoloBoat.VesselId, missionIndex: 1);
        AddTestItem(db, 13, 12, ItemPlacementKind.WorldShore, ItemAccessMode.Personal, solo, sceneKey: "Port_2;parent:1010");
        AddTestItem(db, 14, 13, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, first, vesselId: c.StoredBoat.VesselId);
        AddTestItem(db, 15, CoopGuideScrollPolicy.PrefabIndex, ItemPlacementKind.PlayerBelt, ItemAccessMode.Personal, c.Owner.PlayerId,
            holderPlayer: c.Owner.PlayerId, slotKey: 2, amount: CoopGuideScrollPolicy.ReservedAmount);
        c.First.BeltItemIds[1] = 7;
        c.Owner.BeltItemIds[2] = 15;
        c.First.Currencies = new[] { 70, 1, 2, 3 };
        c.Second.Currencies = new[] { 80, 0, 0, 0 };
        c.Solo.Currencies = new[] { 90, 0, 0, 0 };
        c.Solo.SupportKind = SupportAnchorKind.Vessel;
        c.Solo.SupportVesselId = c.SoloBoat.VesselId;
        c.Solo.SupportBoatIndex = c.SoloBoat.BoatIndex;
        c.Second.SupportKind = SupportAnchorKind.Vessel;
        c.Second.SupportVesselId = c.Slot.VesselId;
        c.Second.SupportBoatIndex = c.Slot.BoatIndex;
        c.Second.SupportPos = new Vector3(4f, 1f, 4f);
        db.DomainRevision = 5000;
        db.LastOperationId = 77;
        return c;
    }

    /// <summary>Save and stop, then a new import of the slot, shaped like WorldPackExporter.ConvertTrustedSolo.</summary>
    private static WorldDatabase NextCarryGenesis(ClientIdentity key, WorldDatabase old, Action<WorldDatabase> slot = null)
    {
        var view = OwnerExportView.Create(old, key.PlayerId);
        HostLeftBehind.Store(old, view);
        var db = WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
        db.IsNewWorld = false;
        db.Vessels.Clear();
        db.VesselByBoatIndex.Clear();
        db.Items.Clear();
        db.Players.Clear();
        db.Crews.Clear();
        db.WorldEpoch = 987654321UL;
        db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
        var escrow = new CrewRecord { CrewId = Guid.NewGuid(), Name = "Pending import", JoinPolicy = CrewJoinPolicy.InviteOnly, IsExplicitTeam = true };
        db.Crews.Add(escrow.CrewId, escrow);
        var boats = new Dictionary<Guid, Guid>();
        foreach (var v in view.Database.Vessels.Values)
        {
            var boat = v.Clone();
            boat.VesselId = boats[v.VesselId] = Guid.NewGuid();
            boat.OwnerCrewId = boat.OriginalOwnerPlayerId = escrow.CrewId;
            boat.PrivateControls = true;
            db.Vessels.Add(boat.VesselId, boat);
            db.VesselByBoatIndex[boat.BoatIndex] = boat.VesselId;
            escrow.OwnedVesselIds.Add(boat.VesselId);
        }
        foreach (var i in view.Database.Items.Values)
        {
            var item = i.Clone();
            ItemAccessPolicyEngine.SetAccess(item, ItemAccessMode.Public, Guid.Empty);
            item.HolderPlayerId = Guid.Empty;
            if (item.VesselId != Guid.Empty) item.VesselId = boats[item.VesselId];
            item.LastConfirmedVesselId = item.VesselId;
            db.Items.Add(item.ItemId, item);
            db.NextItemId = Math.Max(db.NextItemId, item.ItemId + 1);
        }
        foreach (ushort house in view.Database.OwnedHouses.Keys) db.OwnedHouses[house] = escrow.CrewId;
        var profile = view.Database.Players[key.PlayerId].Clone();
        profile.CrewId = Guid.Empty;
        profile.HasCompletedInitialSpawn = false;
        if (profile.SupportKind == SupportAnchorKind.Vessel) profile.SupportVesselId = boats[profile.SupportVesselId];
        VanillaOwnerImport.Capture(db, profile, view.Database.Crews[view.Database.Players[key.PlayerId].CrewId].SavedMissions,
            privateWallet: true, pendingAssetCrewId: escrow.CrewId, hostResume: true);
        EmbeddedWorldOrigin.RecordNew(db, key.PlayerId, IdentityCrypto.ToHex(key.PublicKey));
        db.PersistSpawnSidecar();
        db.PersistHousesSidecar();
        slot?.Invoke(db);
        return db;
    }

    private static ItemRecord CarriedItem(WorldDatabase fresh, WorldDatabase old, uint id)
    {
        // Every item of the fixture has its own prefab or place, and new numbers follow the order of the old ones.
        HostLeftBehind.TryRead(old, out _, out uint[] left);
        uint first = fresh.NextItemId - (uint)left.Length;
        int at = Array.IndexOf(left.OrderBy(i => i).ToArray(), id);
        Assert(at >= 0, "item " + id + " was not left behind");
        return fresh.Items[first + (uint)at];
    }

    private static void CarryRefuses(Action action, string part)
    {
        try { action(); }
        catch (InvalidDataException e)
        {
            Assert(e.Message.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0, "unexpected reason: " + e.Message);
            return;
        }
        throw new Exception("not refused: " + part);
    }

    private static void TestCarryoverGenesisOnly()
    {
        var c = CreateCarryWorld();
        var fresh = NextCarryGenesis(c.OwnerKey, c.Old);
        Guid owner = c.Owner.PlayerId;
        Assert(HostedGuestCarryover.CanApplyTo(fresh, owner) && !HostedGuestCarryover.CanApplyTo(fresh, c.First.PlayerId) &&
            !HostedGuestCarryover.CanApplyTo(c.Old, owner), "genesis for this owner only");
        var played = fresh.CloneSnapshot();
        played.LastOperationId = 1;
        Assert(!HostedGuestCarryover.CanApplyTo(played, owner), "a played world is no genesis");
        Assert(!HostedGuestCarryover.TryReadMark(fresh, out _), "no mark yet");
        HostedGuestCarryover.Apply(fresh, c.Old, 4, owner);
        Assert(!HostedGuestCarryover.CanApplyTo(fresh, owner), "never twice");
        Assert(HostedGuestCarryover.TryReadMark(fresh, out var mark) && mark.SourceWorld.ToString("N") == c.Old.WorldId && mark.SourceGeneration == 4 &&
            mark.HostCrewMembers.SequenceEqual(new[] { c.First.PlayerId, c.Second.PlayerId }), "mark facts");
        byte[] bytes = fresh.Sidecars[HostedGuestCarryover.SidecarKey];
        for (int i = 0; i < bytes.Length; i++)
        {
            var damaged = (byte[])bytes.Clone();
            damaged[i] ^= 1;
            fresh.Sidecars[HostedGuestCarryover.SidecarKey] = damaged;
            CarryRefuses(() => HostedGuestCarryover.TryReadMark(fresh, out _), "damaged");
        }
        fresh.Sidecars[HostedGuestCarryover.SidecarKey] = new byte[0];
        CarryRefuses(() => HostedGuestCarryover.TryReadMark(fresh, out _), "damaged");
    }

    private static void TestCarryoverRefusals()
    {
        void Case(string reason, Action<CarryWorld, WorldDatabase> change)
        {
            var c = CreateCarryWorld();
            var fresh = NextCarryGenesis(c.OwnerKey, c.Old);
            change(c, fresh);
            string before = CarryBytes(c.Old);
            CarryRefuses(() => HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId), reason);
            Assert(CarryBytes(c.Old) == before, "the previous world changed: " + reason);
        }
        Case("no readable list", (c, f) => c.Old.Sidecars.Remove(HostLeftBehind.SidecarKey));
        Case("no readable list", (c, f) => c.Old.Sidecars[HostLeftBehind.SidecarKey][8] ^= 1);
        Case("storage layout", (c, f) => c.Old.Sidecars[DurableWorldLayout.FeatureSidecar] = DurableWorldLayout.Encode(
            DedicatedWorldProfile.RequiredFeatures & ~DurableWorldFeatures.DeckCharts));
        Case("another player", (c, f) => c.Old.Sidecars.Remove(HostCrewRecord.Key));
        Case("already exists", (c, f) => { var boat = c.Clone.Clone(); boat.BoatIndex = 77; f.Vessels[boat.VesselId] = boat; f.VesselByBoatIndex[77] = boat.VesselId; });
        Case("no members", (c, f) =>
        {
            c.SoloCrew.MemberPlayerIds.Clear();
            c.Solo.CrewId = c.HostCrew.CrewId;
        });
        // A world gains these while it is played. A new import cannot have them yet.
        var ok = CreateCarryWorld();
        var genesis = NextCarryGenesis(ok.OwnerKey, ok.Old);
        ok.Old.Sidecars[DurableWorldLayout.FeatureSidecar] = DurableWorldLayout.Encode(
            DedicatedWorldProfile.RequiredFeatures | DurableWorldFeatures.SwapLureV1 | DurableWorldFeatures.DiceMatchesV1);
        HostedGuestCarryover.Apply(genesis, ok.Old, 1, ok.Owner.PlayerId);
    }

    private static void TestVittlesNativeCarryover()
    {
        var c=CreateCarryWorld();
        c.Old.Items[4].PrefabIndex=156;c.Old.Items[4].Health=3;
        var ids=VittlesNativeSave.Index(c.Old.Items.Values.Select(i=>new KeyValuePair<int,int>((int)i.ItemId,i.PrefabIndex)));
        VittlesNativeSave.Seed(c.Old,new Dictionary<string,string>{{"StirFry.vittles","4=fish:1.75;1=rice:2.5"}},ids);
        var source=new ModStateStore(c.Old);
        Assert(source.TryGetItem(4,GalleyScopedItem.ModId,GalleyScopedItem.Key,out var guestBytes,out uint guestRevision),"source scoped recipe");
        var fresh=NextCarryGenesis(c.OwnerKey,c.Old);
        var kept=fresh.Items.Values.Single(i=>i.PrefabIndex==c.Old.Items[1].PrefabIndex);
        VittlesNativeSave.Seed(fresh,new Dictionary<string,string>{{"StirFry.vittles",kept.ItemId+"=rice:4.5"}},new Dictionary<uint,int>{{kept.ItemId,kept.PrefabIndex}});
        Assert(VittlesNativeSave.ValidGenesis(fresh),"qualified VIT1 genesis");
        HostedGuestCarryover.Apply(fresh,c.Old,1,c.Owner.PlayerId);
        Assert((fresh.RequiredDurableFeatures&DurableWorldFeatures.VittlesScopedItemsV1)!=0,"carried VIT1 marker");
        var store=new ModStateStore(fresh);
        var guest=fresh.Items.Values.Single(i=>i.PrefabIndex==156);
        Assert(store.TryGetItem(guest.ItemId,GalleyScopedItem.ModId,GalleyScopedItem.Key,out var value,out uint revision)&&
            value.SequenceEqual(guestBytes)&&revision==guestRevision,"remapped guest exact bytes and revision retained");
        var result=new Dictionary<string,string>();
        VittlesNativeSave.Project(fresh,result,VittlesNativeSave.Index(fresh.Items.Values.Select(i=>new KeyValuePair<int,int>((int)i.ItemId,i.PrefabIndex))));
        Assert(result["StirFry.vittles"].Contains(kept.ItemId+"=rice:4.5")&&result["StirFry.vittles"].Contains(guest.ItemId+"=fish:1.75"),"guest overwrote owner or old owner resurrected");
    }

    private static WorldDatabase ColdVittles(string root,WorldDatabase state,string name)
    {
        string path=Path.Combine(root,name);
        using(var cp=new CheckpointWriter(path))
        {
            cp.AcquireWorldLock();cp.CreateFreshDurableCommandLayout(state.RequiredDurableFeatures);
            cp.WriteCheckpoint(state,Array.Empty<OperationReceiptRecord>());
        }
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(path,out var cold,out _,out _),"cold physical cut");
        Assert((cold.RequiredDurableFeatures&DurableWorldFeatures.VittlesScopedItemsV1)!=0,"physical VIT1 retained");
        return cold;
    }

    private static void TestVittlesPlainWaterCarryover(string root)
    {
        const uint ownerId=1,guestId=4;
        const float ownerWater=3.528552f, guestWater=19.9803f;
        var c=CreateCarryWorld();
        var db=c.Old;
        db.InitializeDurableCommandWorld(db.RequiredDurableFeatures|DurableWorldFeatures.VittlesScopedItemsV1);
        var state=new ModStateStore(db);
        byte[] Record(uint id,float current,out uint revision)
        {
            var item=db.Items[id];
            item.PrefabIndex=157;item.Health=current;item.Amount=0;item.ExtraValues=new float[5];
            var raw=GalleyScopedItem.Pack(157,20,0,null,new GalleyPotProfile(1,0,0,0,0,0));
            using var stream=new MemoryStream();
            using(var w=new BinaryWriter(stream,Encoding.UTF8,true)){w.Write((byte)1);w.Write(10d);w.Write(raw);}
            var bytes=stream.ToArray();
            Assert(state.TryWriteState(GalleyScopedItem.ModId,ModStateScope.Item,GalleyScopedItem.Key,Guid.Empty,id,"",bytes,
                ModVisibility.Public,ModWritePolicy.ScopeAuthorityOnly,true,false,out revision),"plain water's confirmed scope");
            return bytes;
        }
        Record(ownerId,ownerWater,out _);
        byte[] guestRecord=Record(guestId,guestWater,out uint guestRevision);
        state.SaveToSidecar(db);
        var cold=ColdVittles(root,db,"plain-water-source");
        Assert(!VittlesNativeSave.ValidGenesis(cold),"stale scoped cut is not proof of native genesis");
        var view=OwnerExportView.Create(cold,c.Owner.PlayerId);
        Assert(view.Database.Items[ownerId].Health==ownerWater&&!view.Database.Items.ContainsKey(guestId),"exact owner water; guest left");
        var retained=VittlesNativeSave.Index(view.Database.Items.Values.Select(i=>new KeyValuePair<int,int>((int)i.ItemId,i.PrefabIndex)));
        var native=new Dictionary<string,string>{{"OtherMod.keep","original"}};
        Assert(VittlesNativeSave.Project(view.Database,native,retained).Contains(ownerId)&&
            native["StirFry.vittles"]==""&&native["OtherMod.keep"]=="original","stale plain water asks for exact physical projection, no hidden recipe");
        var overlay=new Dictionary<string,string>{{"StirFry.vittles","1=rice:2.5"}};
        CarryRefuses(()=>VittlesNativeSave.Project(view.Database,overlay,retained),"Vittles");
        Assert(overlay["StirFry.vittles"]=="1=rice:2.5","contradictory late native recipe is not silently discarded");
        var next=NextCarryGenesis(c.OwnerKey,cold);
        VittlesNativeSave.Seed(next,native,VittlesNativeSave.Index(next.Items.Values.Select(i=>new KeyValuePair<int,int>((int)i.ItemId,i.PrefabIndex))));
        Assert(VittlesNativeSave.ValidGenesis(next),"plain native water requires no opaque recipe row");
        HostedGuestCarryover.Apply(next,cold,1,c.Owner.PlayerId);
        next=ColdVittles(root,next,"plain-water-rehost");
        var kept=CarriedItem(next,cold,guestId);
        Assert(kept.Health==guestWater && new ModStateStore(next).TryGetItem(kept.ItemId,GalleyScopedItem.ModId,GalleyScopedItem.Key,out var value,out uint revision)&&
            value.SequenceEqual(guestRecord)&&revision==guestRevision,"guest keeps the exact current water and original scoped cut after cold rehost");
    }
    private static void TestVittlesDryingGuest(string root)
    {
        const uint guestId=4;
        var c=CreateCarryWorld();
        var db=c.Old;
        // Sailwind 1.0.7 loose pork (39), personally owned by a guest on the host's deck.
        db.Items[guestId].PrefabIndex=39;
        db.Items[guestId].Amount=0;
        db.Items[1].PrefabIndex=156;db.Items[1].Health=3;
        var ids=VittlesNativeSave.Index(db.Items.Values.Select(i=>new KeyValuePair<int,int>((int)i.ItemId,i.PrefabIndex)));
        VittlesNativeSave.Seed(db,new Dictionary<string,string>{{"StirFry.vittles","1=rice:2.5"}},ids);
        // Actual binding wire: SaltMeat._drying membership is bit 20 with no body.
        byte[] raw=GalleyScopedItem.Pack(39,0,0,BitConverter.GetBytes(1<<20));
        using var buffer=new MemoryStream();
        using(var writer=new BinaryWriter(buffer,Encoding.UTF8,true))
        {writer.Write((byte)1);writer.Write(db.GameDay*24d+db.TimeOfDay);writer.Write(raw);}
        var payload=buffer.ToArray();
        var store=new ModStateStore(db);
        Assert(store.TryWriteState(GalleyScopedItem.ModId,ModStateScope.Item,GalleyScopedItem.Key,Guid.Empty,guestId,"",payload,
            ModVisibility.Public,ModWritePolicy.ScopeAuthorityOnly,true,false,out uint revision),"guest drying state");
        store.SaveToSidecar(db);
        var previous=ColdVittles(root,db,"drying-guest-source");
        var retained=previous.CloneSnapshot();
        retained.Items[guestId].OwnerPlayerId=c.Owner.PlayerId;
        CarryRefuses(()=>OwnerExportView.Create(retained,c.Owner.PlayerId),"Vittles");
        Assert(!VittlesNativeSave.ValidGenesis(previous),"transport-only flag cannot seed a native slot");

        var view=OwnerExportView.Create(previous,c.Owner.PlayerId);
        Assert(view.LeftItems.Contains(guestId)&&!view.Database.Items.ContainsKey(guestId),"guest meat must stay outside the native save");
        var native=new Dictionary<string,string>();
        VittlesNativeSave.Project(view.Database,native,VittlesNativeSave.Index(view.Database.Items.Values.Select(i=>new KeyValuePair<int,int>((int)i.ItemId,i.PrefabIndex))));
        Assert(native["StirFry.vittles"]=="1=rice:2.5","owner recipe survives the guest drying flag");
        var next=NextCarryGenesis(c.OwnerKey,previous);
        VittlesNativeSave.Seed(next,native,VittlesNativeSave.Index(next.Items.Values.Select(i=>new KeyValuePair<int,int>((int)i.ItemId,i.PrefabIndex))));
        HostedGuestCarryover.Apply(next,previous,1,c.Owner.PlayerId);
        next=ColdVittles(root,next,"drying-guest-rehost");
        var meat=CarriedItem(next,previous,guestId);
        Assert(meat.PrefabIndex==39 && meat.OwnerPlayerId==c.First.PlayerId &&
            new ModStateStore(next).TryGetItem(meat.ItemId,GalleyScopedItem.ModId,GalleyScopedItem.Key,out var carried,out uint rev) &&
            rev==revision && carried.SequenceEqual(payload),"guest drying flag and revision survive remap and cold read exactly");
    }

    private static void TestVittlesTransportOnlyGuests(string root)
    {
        var c=CreateCarryWorld();var db=c.Old;
        db.Items[1].PrefabIndex=156;db.Items[1].Health=3;
        db.Items[4].PrefabIndex=32707;db.Items[4].Health=1;
        db.Items[8].PrefabIndex=32708;db.Items[8].Health=1;db.Items[8].Amount=17;
        var ids=VittlesNativeSave.Index(db.Items.Values.Select(i=>new KeyValuePair<int,int>((int)i.ItemId,i.PrefabIndex)));
        VittlesNativeSave.Seed(db,new Dictionary<string,string>{{"StirFry.vittles","1=rice:2.5"}},ids);
        byte[] Record(uint id,bool pan)
        {
            using var raw=new MemoryStream();using(var w=new BinaryWriter(raw,Encoding.UTF8,true))
            {
                if(pan)
                {
                    w.Write(1);w.Write(.25f);w.Write(1000001);w.Write(1000002);w.Write(0);
                    w.Write((ushort)2);w.Write(1000001);w.Write(.5f);w.Write(1000002);w.Write(.25f);
                }
                else
                {
                    w.Write(1<<1);foreach(float v in new[]{.5f,.2f,.3f,.1f,.4f,.1f})w.Write(v);
                    w.Write(0);w.Write(1000001);w.Write(1000002);w.Write(0);w.Write(true);w.Write(0);
                }
            }
            byte[] transport=GalleyScopedItem.Pack(db.Items[id].PrefabIndex,pan?db.Items[id].Health:0f,0,raw.ToArray());
            using var stamped=new MemoryStream();using(var w=new BinaryWriter(stamped,Encoding.UTF8,true))
            {w.Write((byte)1);w.Write(db.GameDay*24d+db.TimeOfDay);w.Write(transport);}
            return stamped.ToArray();
        }
        byte[] skillet=Record(4,true),bowl=Record(8,false);
        var st=new ModStateStore(db);
        foreach(var entry in new[]{new KeyValuePair<uint,byte[]>(4,skillet),new KeyValuePair<uint,byte[]>(8,bowl)})
            Assert(st.TryWriteState(GalleyScopedItem.ModId,ModStateScope.Item,GalleyScopedItem.Key,Guid.Empty,entry.Key,"",entry.Value,
                ModVisibility.Public,ModWritePolicy.ScopeAuthorityOnly,true,false,out _),"real scoped record envelope");
        st.SaveToSidecar(db);
        CarryRefuses(()=>VittlesNativeSave.RequireExportable(db),"Vittles");
        Assert(!VittlesNativeSave.ValidGenesis(db),"raw genesis remains strictly native");
        var previous=ColdVittles(root,db,"opaque-vittles-source");
        var view=OwnerExportView.Create(previous,c.Owner.PlayerId);
        Assert(view.LeftItems.Contains(4u)&&view.LeftItems.Contains(8u),"two opaque guest items actually excluded by owner projection");
        var native=new Dictionary<string,string>();
        VittlesNativeSave.Project(view.Database,native,VittlesNativeSave.Index(view.Database.Items.Values.Select(i=>new KeyValuePair<int,int>((int)i.ItemId,i.PrefabIndex))));
        Assert(native["StirFry.vittles"]=="1=rice:2.5","only owner recipe projected into native slot");
        var next=NextCarryGenesis(c.OwnerKey,previous);
        VittlesNativeSave.Seed(next,native,VittlesNativeSave.Index(next.Items.Values.Select(i=>new KeyValuePair<int,int>((int)i.ItemId,i.PrefabIndex))));
        Assert(VittlesNativeSave.ValidGenesis(next),"raw Solo genesis is native-only before the carryover");
        next=ColdVittles(root,next,"opaque-vittles-genesis");
        HostedGuestCarryover.Apply(next,previous,1,c.Owner.PlayerId);
        next=ColdVittles(root,next,"opaque-vittles-carried");
        var carried=new ModStateStore(next);
        foreach(var entry in new[]{new KeyValuePair<int,byte[]>(32707,skillet),new KeyValuePair<int,byte[]>(32708,bowl)})
        {
            var item=next.Items.Values.Single(i=>i.PrefabIndex==entry.Key);
            Assert(carried.TryGetItem(item.ItemId,GalleyScopedItem.ModId,GalleyScopedItem.Key,out var value,out _)&&value.SequenceEqual(entry.Value),
                "opaque body retained exactly across physical replay and item remap");
        }
        var invalid=previous.CloneSnapshot();
        var box=invalid.Items[4];box.OwnerPlayerId=c.Owner.PlayerId;
        CarryRefuses(()=>OwnerExportView.Create(invalid,c.Owner.PlayerId),"Vittles");
        foreach(byte[] malformed in new[]{new byte[]{1,0,0,0,0},BitConverter.GetBytes(1<<21),new byte[]{0,0,16,0,1}})
        {
            var damaged=previous.CloneSnapshot();var badState=new ModStateStore(damaged);
            byte[] transport=GalleyScopedItem.Pack(32707,damaged.Items[4].Health,0,malformed);
            using var stamped=new MemoryStream();using(var w=new BinaryWriter(stamped,Encoding.UTF8,true))
            {w.Write((byte)1);w.Write(damaged.GameDay*24d+damaged.TimeOfDay);w.Write(transport);}
            Assert(badState.TryWriteState(GalleyScopedItem.ModId,ModStateScope.Item,GalleyScopedItem.Key,Guid.Empty,4,"",stamped.ToArray(),
                ModVisibility.Public,ModWritePolicy.ScopeAuthorityOnly,true,false,out _),"malformed inner, valid outer wrapper");
            badState.SaveToSidecar(damaged);
            CarryRefuses(()=>OwnerExportView.Create(damaged,c.Owner.PlayerId),"Vittles");
            CarryRefuses(()=>OwnerExportView.RequireCarryoverExportable(damaged,next,c.Owner.PlayerId),"Vittles");
        }
        Assert(!VittlesNativeSave.ValidGenesis(next),"carried opaque data cannot impersonate raw genesis");
    }

    private static void TestVittlesCarryoverCapacity()
    {
        var c=CreateCarryWorld();
        c.Old.Items[4].PrefabIndex=156;c.Old.Items[4].Health=3;
        var ids=VittlesNativeSave.Index(c.Old.Items.Values.Select(i=>new KeyValuePair<int,int>((int)i.ItemId,i.PrefabIndex)));
        VittlesNativeSave.Seed(c.Old,new Dictionary<string,string>{{"StirFry.vittles","4=fish:1.75"}},ids);
        var fresh=NextCarryGenesis(c.OwnerKey,c.Old);
        // A syntactically valid fresh SMA1 sidecar at its max row count. The unrelated
        // records occupy different global mod/key identities and each value is one byte.
        // Each separate cut is admissible; the merged recipe would exceed the physical bound.
        using var body=new MemoryStream();using(var w=new BinaryWriter(body,Encoding.UTF8,true))
        {
            w.Write(ModStateStore.FormatVersion);w.Write(256);
            for(uint i=0;i<256;i++){w.Write(i+1000);w.Write(256u);}
            w.Write(0);w.Write(ModStateStore.MaxEntriesTotal);
            for(int i=0;i<ModStateStore.MaxEntriesTotal;i++)
            {
                w.Write((uint)(1000+i/256));w.Write((ushort)1);w.Write((byte)ModStateScope.Global);
                w.Write((byte)ModVisibility.Public);w.Write((byte)ModWritePolicy.ScopeAuthorityOnly);w.Write((ushort)(i%256+1));
                w.Write(Guid.Empty.ToByteArray());w.Write(0u);w.Write("");w.Write((uint)(i%256+1));w.Write(1L);w.Write(1);w.Write((byte)9);
            }
        }
        byte[] raw=body.ToArray();fresh.Sidecars[ModStateStore.SidecarKey]=BitConverter.GetBytes(ModStateStore.MagicSma1)
            .Concat(raw).Concat(BitConverter.GetBytes(Crc32.Compute(raw))).ToArray();
        Assert(new ModStateStore(fresh).EnumerateKeys(1000u).Count==256,"valid control before the merge");
        string previousBytes=CarryBytes(c.Old);
        // Apply is allowed to change its detached destination on failure; callers throw that
        // unpublished candidate away. The real source remains untouched, and no new-world
        // marker may be accepted in place of its lost data.
        CarryRefuses(()=>HostedGuestCarryover.Apply(fresh,c.Old,1,c.Owner.PlayerId),"Vittles");
        Assert(CarryBytes(c.Old)==previousBytes,"capacity failure did not change old cookery data");
    }

    private static void TestCarryoverVittlesFence()
    {
        foreach(bool marked in new[] {true,false})
        {
            var c=CreateCarryWorld();var fresh=NextCarryGenesis(c.OwnerKey,c.Old);
            if(marked) c.Old.Sidecars[DurableWorldLayout.FeatureSidecar]=DurableWorldLayout.Encode(c.Old.RequiredDurableFeatures|DurableWorldFeatures.VittlesScopedItemsV1);
            else
            {
                // A transitional build could have committed an item-scoped Vittles sidecar before VIT1 was introduced.
                var store=new ModStateStore(c.Old,null,null,null);
                Assert(store.TryWriteState(GalleyScopedItem.ModId,ModStateScope.Item,GalleyScopedItem.Key,Guid.Empty,4,"",GalleyScopedItem.Pack(c.Old.Items[4].PrefabIndex,0,0,new byte[]{1,2,3}),
                    ModVisibility.Public,ModWritePolicy.ScopeAuthorityOnly,true,false,out _),"legacy unmarked recipe fixture");
                store.SaveToSidecar(c.Old);
            }
            string previousBytes=CarryBytes(c.Old), freshBytes=CarryBytes(fresh);
            CarryRefuses(()=>HostedGuestCarryover.Apply(fresh,c.Old,1,c.Owner.PlayerId),"Vittles");
            Assert(CarryBytes(c.Old)==previousBytes && CarryBytes(fresh)==freshBytes,
                "native guest carryover cannot lose a marked or retained recipe, publish a new world, or alter the source");
        }
    }

    private static void TestCarryoverPlayersAndCrews()
    {
        var c = CreateCarryWorld();
        c.First.CanonicalAcceptRevision = 4999;
        c.First.PreparedFreightHistory = new byte[] { 1 };
        c.First.IsOnline = c.First.IsSleeping = true;
        c.First.CurrentNetId = 5;
        c.First.CurrentBubbleId = 6;
        c.First.SleepTargetRate = 9f;
        c.First.Food = 33f;
        c.First.Reputation[1] = 7;
        c.SoloCrew.Treasury[0] = 12;
        c.SoloCrew.UseSharedTreasury = false;
        c.SoloCrew.MemberPlayerIds.Insert(0, Guid.NewGuid()); // somebody who no longer exists
        c.SoloCrew.LeaderPlayerId = c.SoloCrew.MemberPlayerIds[0];
        c.SoloCrew.PendingJoinRequests.Add(c.Owner.PlayerId);
        c.SoloCrew.PendingJoinRequests.Add(c.First.PlayerId);
        var empty = new CrewRecord { CrewId = Guid.NewGuid(), Name = "Nobody" };
        c.Old.Crews.Add(empty.CrewId, empty);
        // Sharing is on when the world stops.
        HostCrewMoney.Toggle(c.Old, HostCrewRecord.Read(c.Old), c.HostCrew, true);
        Assert(c.First.Currencies[0] == 0 && c.First.PersonalReserve[0] == 70, "fixture shares the purse");
        var fresh = NextCarryGenesis(c.OwnerKey, c.Old);
        var report = HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        Assert(report.Players == 3 && !fresh.Players.ContainsKey(c.Owner.PlayerId), "every guest, not the owner");
        var first = fresh.Players[c.First.PlayerId];
        Assert(first.Currencies.SequenceEqual(new[] { 70, 1, 2, 3 }) && first.PersonalReserve.All(m => m == 0) &&
            fresh.Players[c.Second.PlayerId].Currencies[0] == 80 && fresh.Players[c.Solo.PlayerId].Currencies[0] == 90, "own money back");
        Assert(first.CanonicalAcceptRevision == null && first.PreparedFreightHistory == null && !first.IsOnline && !first.IsSleeping &&
            first.CurrentNetId == 0 && first.CurrentBubbleId == 0 && first.SleepTargetRate == 1f && first.Food == 33f &&
            first.Reputation[1] == 7 && first.HasCompletedInitialSpawn, "session fields reset, character kept");
        Assert(!fresh.Crews.ContainsKey(c.HostCrew.CrewId) && !fresh.Crews.ContainsKey(empty.CrewId), "old host crew and empty crew are gone");
        var solo = fresh.Crews[first.CrewId];
        Assert(solo.MemberPlayerIds.SequenceEqual(new[] { first.PlayerId }) && solo.LeaderPlayerId == first.PlayerId && !solo.UseSharedTreasury &&
            !solo.IsExplicitTeam && first.CrewId != fresh.Players[c.Second.PlayerId].CrewId, "solo crew");
        var own = fresh.Crews[c.SoloCrew.CrewId];
        Assert(own.Treasury[0] == 12 && own.LeaderPlayerId == c.Solo.PlayerId && own.MemberPlayerIds.SequenceEqual(new[] { c.Solo.PlayerId }) &&
            own.PendingJoinRequests.SequenceEqual(new[] { c.First.PlayerId }) && own.SavedMissions.Count == 1, "other crew kept");
    }

    private static void TestCarryoverVessels()
    {
        var c = CreateCarryWorld();
        c.SoloBoat.PrefabIndex = 0; // a canonical hull may be saved without its model
        c.SoloBoat.RopeLengths = new[] { 3f };
        c.SoloBoat.LastPaidServiceOp = 7;
        c.SoloBoat.LastPaidServiceGeneration = 2;
        c.SoloBoat.AssignedBubbleId = 3;
        c.SoloBoat.ActiveYardVisitId = Guid.NewGuid();
        c.FirstBoat.Moorings.Add(new MooringLinkDto { IsVesselTarget = true, TargetBoatIndex = 20, IsActive = true });
        c.FirstBoat.Moorings.Add(new MooringLinkDto { IsVesselTarget = true, TargetBoatIndex = 10, IsActive = true });
        c.FirstBoat.Moorings.Add(new MooringLinkDto { TargetDockId = 4, IsActive = true });
        var nobody = AddTestVessel(c.Old, 1030, 20, Guid.Empty, Guid.Empty);
        nobody.RealPos = new Vector3(900f, 0f, 0f);
        var fresh = NextCarryGenesis(c.OwnerKey, c.Old);
        Guid escrow = VanillaOwnerImport.PendingAssetCrew(fresh);
        Guid slotBoat = fresh.VesselByBoatIndex[10];
        var report = HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        Assert(report.Vessels == 5 && report.MovedToDock == 0 && fresh.VesselByBoatIndex[10] == slotBoat && !fresh.VesselByBoatIndex.ContainsKey(20),
            "the native hull stays what the slot says");
        VesselRecord Now(VesselRecord v) => fresh.Vessels[v.VesselId];
        Assert(Now(c.SoloBoat).BoatIndex == 10000 && Now(c.Clone).BoatIndex == 10010 && Now(c.FirstBoat).BoatIndex == 10020 &&
            Now(c.StoredBoat).BoatIndex == 10030 && Now(nobody).BoatIndex == 10040, "new numbers in the order of the old ones");
        Assert(Now(c.SoloBoat).PrefabIndex == 20 && Now(c.SoloBoat).RopeLengths[0] == 3f && Now(c.SoloBoat).CustomName == "boat 20" &&
            Now(c.SoloBoat).LastPaidServiceOp == 0 && Now(c.SoloBoat).LastPaidServiceGeneration == 0 && Now(c.SoloBoat).AssignedBubbleId == 0 &&
            Now(c.SoloBoat).ActiveYardVisitId == Guid.Empty && Now(c.SoloBoat).RealPos.x == 300f, "boat state");
        Assert(Now(c.SoloBoat).OwnerCrewId == c.SoloCrew.CrewId && Now(c.FirstBoat).OwnerCrewId == fresh.Players[c.First.PlayerId].CrewId &&
            Now(c.FirstBoat).OriginalOwnerPlayerId == c.First.PlayerId && Now(c.StoredBoat).IsStored, "guests keep their boats");
        Assert(Now(c.Clone).OwnerCrewId == escrow && Now(c.Clone).OriginalOwnerPlayerId == escrow && Now(c.Clone).PrivateControls &&
            Now(nobody).OwnerCrewId == Guid.Empty, "the owner's boats wait for the owner");
        foreach (var crew in fresh.Crews.Values)
            Assert(crew.OwnedVesselIds.OrderBy(v => v).SequenceEqual(fresh.Vessels.Values.Where(v => v.OwnerCrewId == crew.CrewId)
                .Select(v => v.VesselId).OrderBy(v => v)), "fleet list of " + crew.Name);
        var ropes = Now(c.FirstBoat).Moorings;
        Assert(ropes.Count == 2 && ropes[0].TargetBoatIndex == 10000 && ropes[1].TargetDockId == 4, "moorings");
        Assert(report.Told.Contains(c.First.PlayerId) && report.Told.Contains(c.Solo.PlayerId), "told");

        // The owner sailed their own boat to the guest's place in solo.
        c = CreateCarryWorld();
        c.SoloBoat.Moorings.Add(new MooringLinkDto { IsVesselTarget = true, TargetBoatIndex = 1010 });
        fresh = NextCarryGenesis(c.OwnerKey, c.Old, f => f.Vessels[f.VesselByBoatIndex[10]].RealPos = new Vector3(203f, 0f, 50f));
        report = HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        var moved = fresh.Vessels[c.FirstBoat.VesselId];
        WorldPortCatalog.TryGetPort(CarryPortGuest, out PortCatalogEntry port);
        Assert(report.MovedToDock == 1 && (moved.RealPos - new Vector3(203f, 0f, 50f)).magnitude > 100f &&
            Math.Abs(moved.RealPos.x - port.X) + Math.Abs(moved.RealPos.z - port.Z) < 2000f &&
            fresh.Vessels[c.SoloBoat.VesselId].Moorings.Count == 0, "moved to the last port of its owner: " + moved.RealPos.x + " " + port.X);

        // Boats which lay side by side before stay side by side.
        c = CreateCarryWorld();
        c.FirstBoat.RealPos = new Vector3(3f, 0f, 50f);
        fresh = NextCarryGenesis(c.OwnerKey, c.Old);
        report = HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        Assert(report.MovedToDock == 0 && fresh.Vessels[c.FirstBoat.VesselId].RealPos.x == 3f, "rafted boats stay");
    }

    private static void TestCarryoverItems()
    {
        var c = CreateCarryWorld();
        c.Old.Items[4].LastConfirmedVesselId = c.FirstBoat.VesselId;
        c.Old.Items[13].LastConfirmedKind = SupportAnchorKind.Vessel;
        c.Old.Items[13].LastConfirmedVesselId = Guid.NewGuid();
        c.Old.Items[12].CargoStorageLastCountedDay = 400;
        c.Old.Items[12].ExtraValues[0] = 5f;
        c.Old.Items[11].LocalPos = new Vector3(8f, 1f, 0f);
        AddTestItem(c.Old, 16, 14, ItemPlacementKind.PlayerBelt, ItemAccessMode.Personal, c.First.PlayerId, holderPlayer: c.Owner.PlayerId, slotKey: 3);
        AddTestItem(c.Old, 17, 15, ItemPlacementKind.Container, ItemAccessMode.Personal, c.First.PlayerId, parentItemId: 7);
        c.Owner.BeltItemIds[3] = 16;
        c.Owner.SupportPos = new Vector3(55f, 2f, 55f);
        var fresh = NextCarryGenesis(c.OwnerKey, c.Old);
        fresh.GameDay = 20;
        Guid slotBoat = fresh.VesselByBoatIndex[10];
        uint next = fresh.NextItemId;
        var report = HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        Assert(HostLeftBehind.TryRead(c.Old, out _, out uint[] left) && report.Items == left.Length && fresh.NextItemId == next + left.Length,
            "one new number each");
        ItemRecord Now(uint id) => CarriedItem(fresh, c.Old, id);
        foreach (uint id in left) Assert(Now(id).PrefabIndex == c.Old.Items[id].PrefabIndex, "order of numbers");
        Assert(Now(3).ParentItemId == 0 && Now(3).Placement == ItemPlacementKind.VesselDeck && Now(3).VesselId == slotBoat &&
            Now(3).LocalPos == c.Old.Items[2].LocalPos, "a thing in the owner's crate lies loose at the crate");
        Assert(Now(4).VesselId == slotBoat && Now(4).AccessMode == ItemAccessMode.Personal && Now(4).OwnerPlayerId == c.First.PlayerId &&
            Now(4).LastConfirmedVesselId == c.FirstBoat.VesselId, "personal crate on the slot's boat");
        Assert(Now(5).ParentItemId == Now(4).ItemId && Now(6).ParentItemId == Now(5).ItemId && Now(6).Placement == ItemPlacementKind.Container &&
            Now(6).VesselId == slotBoat, "nested crates");
        Assert(fresh.Players[c.First.PlayerId].BeltItemIds[1] == Now(7).ItemId && Now(7).HolderPlayerId == c.First.PlayerId &&
            Now(7).Placement == ItemPlacementKind.PlayerBelt && Now(17).ParentItemId == Now(7).ItemId && Now(17).VesselId == Guid.Empty, "belt");
        Assert(Now(8).Placement == ItemPlacementKind.VesselDeck && Now(8).VesselId == slotBoat && Now(8).HolderPlayerId == Guid.Empty &&
            Now(8).LocalPos == c.Second.SupportPos, "a thing in a hand lies where the player stands");
        Assert(Now(9).AccessMode == ItemAccessMode.Public && Now(9).OwnerCrewId == Guid.Empty && Now(9).VesselId == c.Clone.VesselId, "crew thing");
        Assert(Now(12).AccessMode == ItemAccessMode.Crew && Now(12).OwnerCrewId == c.SoloCrew.CrewId && Now(12).CargoStorageLastCountedDay == 20 &&
            Now(12).ExtraValues[0] == 5f, "cargo of an own crew with its condition and calendar");
        Assert(Now(13).Placement == ItemPlacementKind.WorldShore && Now(13).SceneKey == "Port_2;parent:" + fresh.Vessels[c.FirstBoat.VesselId].BoatIndex &&
            Now(13).LastConfirmedKind == SupportAnchorKind.Shore && Now(13).LastConfirmedVesselId == Guid.Empty, "shore thing");
        Assert(Now(14).VesselId == c.StoredBoat.VesselId && Now(14).Placement == ItemPlacementKind.VesselDeck, "stored boat keeps its things");
        Assert(Now(16).Placement == ItemPlacementKind.WorldShore && Now(16).LocalPos == c.Owner.SupportPos && Now(16).HolderPlayerId == Guid.Empty &&
            Now(16).OwnerPlayerId == c.First.PlayerId, "a guest's thing in the owner's belt lies where the owner stood");
        Assert(fresh.Items.Values.Count(i => CoopGuideScrollPolicy.IsGuide(i.PrefabIndex, i.Amount)) == 0, "the owner's guide is not copied");

        // Things inside each other in a ring must not disappear.
        c = CreateCarryWorld();
        c.Old.Items[4].Placement = ItemPlacementKind.Container;
        c.Old.Items[4].ParentItemId = 5;
        fresh = NextCarryGenesis(c.OwnerKey, c.Old);
        HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        Assert(Now(4).ParentItemId == 0 && Now(5).ParentItemId == 0 && Now(6).ParentItemId == 0 &&
            Now(4).Placement == ItemPlacementKind.VesselDeck, "ring is opened");
    }

    // The world was played from the ordinary world list after its write-back: things on its list may be used up, sold or given back.
    private static void TestCarryoverUsedUpThings()
    {
        var c = CreateCarryWorld();
        var fresh = NextCarryGenesis(c.OwnerKey, c.Old);
        int before = fresh.Items.Count;
        HostLeftBehind.TryRead(c.Old, out Guid[] boats, out uint[] items);
        c.Old.Items.Remove(7); // on the first guest's belt
        c.Old.Items[4].Placement = ItemPlacementKind.Tombstone; // the crate which holds crate 5
        c.Old.Items[13].Placement = ItemPlacementKind.Tombstone;
        c.Old.Vessels.Remove(c.Clone.VesselId); // item 9 lay on it
        c.Old.VesselByBoatIndex.Remove(c.Clone.BoatIndex);
        c.HostCrew.OwnedVesselIds.Remove(c.Clone.VesselId);
        var report = HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        Assert(report.Players == 3 && report.Vessels == boats.Length - 1 && report.Items == items.Length - 3 &&
            fresh.Items.Count == before + items.Length - 3 && fresh.Items.Values.All(i => i.Placement != ItemPlacementKind.Tombstone),
            "everything else comes: " + report.Vessels + " boats, " + report.Items + " items");
        Assert(!fresh.Vessels.ContainsKey(c.Clone.VesselId) && fresh.Vessels.ContainsKey(c.FirstBoat.VesselId) &&
            fresh.Players[c.First.PlayerId].BeltItemIds.All(id => id == 0u), "no boat and no belt entry without the thing itself");
        var inner = fresh.Items.Values.Single(i => i.PrefabIndex == 7);
        var crate = fresh.Items[inner.ParentItemId];
        Assert(crate.PrefabIndex == 90 && crate.ParentItemId == 0u && crate.Placement == ItemPlacementKind.VesselDeck &&
            fresh.Vessels.ContainsKey(crate.VesselId), "a crate whose own crate is gone lies on the deck");
        var stranded = fresh.Items.Values.Single(i => i.PrefabIndex == 11);
        Assert(stranded.VesselId == Guid.Empty && stranded.Placement == ItemPlacementKind.WorldShore && stranded.ParentItemId == 0u,
            "a thing from a removed boat is ashore");
    }

    private static void TestCarryoverLaterPurchases()
    {
        var c = CreateCarryWorld();
        var old = c.Old;
        var fresh = NextCarryGenesis(c.OwnerKey, old);
        HostLeftBehind.TryRead(old, out Guid[] boats, out uint[] items);
        int before = fresh.Items.Count;
        Guid host = c.HostCrew.CrewId, owner = c.Owner.PlayerId, first = c.First.PlayerId, slot = c.Slot.VesselId;

        // The world is opened from the world list afterwards, and everybody buys something.
        var friendBoat = AddTestVessel(old, 30, 20, host, first);
        friendBoat.RealPos = new Vector3(900f, 0f, 900f);
        var ownerBoat = AddTestVessel(old, 1030, 20, host, owner);
        ownerBoat.RealPos = new Vector3(1200f, 0f, 900f);
        uint next = old.NextItemId;
        ItemRecord Later(int prefab, ItemPlacementKind where, ItemAccessMode access, Guid player = default, Guid crew = default, Guid vessel = default,
            uint parent = 0, Guid holder = default, byte slotKey = 0, int mission = -1) =>
            AddTestItem(old, next++, prefab, where, access, player, crew, vessel, parent, holder, slotKey, mission);
        Later(201, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, crew: host, vessel: friendBoat.VesselId); // gear of the new boat
        Later(202, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, crew: host, vessel: slot); // bought for the host crew
        var crate = Later(203, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, first, vessel: slot);
        Later(204, ItemPlacementKind.Container, ItemAccessMode.Personal, first, vessel: slot, parent: crate.ItemId);
        var belt = Later(205, ItemPlacementKind.PlayerBelt, ItemAccessMode.Crew, crew: host, holder: c.Second.PlayerId, slotKey: 3);
        c.Second.BeltItemIds[3] = belt.ItemId;
        Later(206, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, crew: c.SoloCrew.CrewId, vessel: c.SoloBoat.VesselId);
        Later(207, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, first, vessel: ownerBoat.VesselId);
        Later(208, ItemPlacementKind.Container, ItemAccessMode.Public, vessel: slot, parent: crate.ItemId);
        // The slot says what the owner has. Their later things and missions stay in the old world.
        Later(301, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, crew: host, vessel: ownerBoat.VesselId);
        Later(302, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, owner, vessel: slot);
        Later(303, ItemPlacementKind.PlayerBelt, ItemAccessMode.Crew, crew: host, holder: owner, slotKey: 4);
        Later(304, ItemPlacementKind.VesselDeck, ItemAccessMode.Public, vessel: slot);
        c.HostCrew.SavedMissions.Add(CarryMission(3, 305, 1, 7));
        Later(305, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, crew: host, vessel: slot, mission: 3);
        old.NextItemId = next;
        // Things of the slot change hands in the old world. The slot has them already.
        ItemAccessPolicyEngine.SetAccess(old.Items[1], ItemAccessMode.Personal, first);
        c.Slot.OriginalOwnerPlayerId = first;

        string source = CarryBytes(old);
        var report = HostedGuestCarryover.Apply(fresh, old, 1, owner);
        Assert(CarryBytes(old) == source, "the old world was changed");
        int[] came = fresh.Items.Values.Select(i => i.PrefabIndex).Where(p => p > 200).OrderBy(p => p).ToArray();
        Assert(came.SequenceEqual(new[] { 201, 202, 203, 204, 205, 206, 207, 208 }), "later things: " + string.Join(",", came));
        Assert(report.Items == items.Length + 8 && fresh.Items.Count == before + items.Length + 8, "nothing of the slot came twice");
        Assert(report.Vessels == boats.Length + 1 && fresh.Vessels.ContainsKey(friendBoat.VesselId) && !fresh.Vessels.ContainsKey(ownerBoat.VesselId) &&
            !fresh.Vessels.ContainsKey(slot), "later boats: " + report.Vessels);
        ItemRecord Now(int prefab) => fresh.Items.Values.Single(i => i.PrefabIndex == prefab);
        Assert(fresh.Vessels[friendBoat.VesselId].OwnerCrewId == fresh.Players[first].CrewId && Now(201).VesselId == friendBoat.VesselId, "the boat with its gear");
        Assert(Now(202).VesselId == fresh.VesselByBoatIndex[10] && Now(202).AccessMode == ItemAccessMode.Public, "a crew purchase lies on the owner's boat");
        Assert(Now(204).ParentItemId == Now(203).ItemId && Now(203).OwnerPlayerId == first, "a crate with its contents");
        Assert(fresh.Players[c.Second.PlayerId].BeltItemIds[3] == Now(205).ItemId, "belt");
        Assert(Now(206).OwnerCrewId == c.SoloCrew.CrewId && Now(206).VesselId == c.SoloBoat.VesselId, "another crew");
        Assert(Now(207).VesselId == Guid.Empty && Now(207).OwnerPlayerId == first, "a guest's thing from a boat that does not come");
        RequireNoDanglingReferences(fresh);
    }

    private static void TestCarryoverLaterCartOwnership(string root)
    {
        var c = CreateCarryWorld();
        var old = c.Old;
        Guid owner = c.Owner.PlayerId, guest = c.First.PlayerId, host = c.HostCrew.CrewId;
        var fresh = NextCarryGenesis(c.OwnerKey, old);
        old.NextItemId += 100; // make a copied CCO1 row unmistakable
        ItemRecord Cart(int prefab, Guid cartOwner, Guid player = default, Guid crew = default)
        {
            var item = AddTestItem(old, old.NextItemId, prefab, ItemPlacementKind.WorldShore,
                player != Guid.Empty ? ItemAccessMode.Personal : crew != Guid.Empty ? ItemAccessMode.Crew : ItemAccessMode.Public,
                player, crew, sceneKey: "inv:111");
            item.CargoCarrierOwnerPlayerId = cartOwner;
            item.LastConfirmedSceneKey = "port;inv:111;inv:9";
            item.DaysInStorage = 4;
            item.CargoStorageLastCountedDay = 1;
            item.CargoStorageStayRevision = 8;
            return item;
        }
        var crate = Cart(501, guest);
        AddTestItem(old, old.NextItemId, 502, ItemPlacementKind.Container, parentItemId: crate.ItemId);
        var stays = Cart(503, owner, crew: host);
        var child = AddTestItem(old, old.NextItemId, 504, ItemPlacementKind.Container, ItemAccessMode.Personal,
            guest, parentItemId: stays.ItemId);
        child.LastConfirmedSceneKey = "port;inv:111;inv:9";
        child.DaysInStorage = 5;
        var lost = Cart(505, owner, guest);
        lost.LocalPos = Vector3.zero;
        Cart(506, Guid.Empty, crew: host);
        Cart(507, guest, crew: host).MissionIndex = 3;
        Cart(508, guest, owner);
        old.Items[1].SceneKey = "inv:111"; // already written to Solo
        old.Items[1].Placement = ItemPlacementKind.WorldShore;
        old.Items[1].VesselId = Guid.Empty;
        old.Items[1].CargoCarrierOwnerPlayerId = guest;
        CargoCarrierOwnership.Save(old);

        for (int round = 1; round <= 2; round++)
        {
            var report = HostedGuestCarryover.Apply(fresh, old, round, owner);
            void Check(WorldDatabase db)
            {
                ItemRecord Row(int prefab) => db.Items.Values.Single(i => i.PrefabIndex == prefab);
                int[] actual = db.Items.Values.Select(i => i.PrefabIndex).Where(p => p >= 501 && p <= 508).OrderBy(p => p).ToArray();
                Assert(actual.SequenceEqual(new[] { 501, 502, 504, 505, 506 }), "cart selection: " + string.Join(",", actual));
                Assert(Row(5).VesselId != Guid.Empty && Row(501).ItemId != crate.ItemId &&
                    Row(502).ParentItemId == Row(501).ItemId, "Solo retained once and guest tree remapped");
                Assert(Row(501).CargoCarrierOwnerPlayerId == guest && WorldServerHost.CargoCarrierIndex(Row(501)) == 11 &&
                    Row(501).DaysInStorage == 4 && WorldServerHost.CargoCarrierIndex(Row(506)) == 11 &&
                    Row(506).CargoCarrierOwnerPlayerId == Guid.Empty, "personal and shared cart roots");
                foreach (var loose in new[] { Row(504), Row(505) })
                    Assert(loose.ParentItemId == 0 && loose.Placement == ItemPlacementKind.WorldShore &&
                        loose.SceneKey == "" && loose.LastConfirmedSceneKey == "port;inv:9" && loose.LocalPos != Vector3.zero &&
                        loose.CargoCarrierOwnerPlayerId == Guid.Empty && loose.DaysInStorage == 0 &&
                        loose.CargoStorageLastCountedDay == 0 && loose.CargoStorageStayRevision == 0, "detached " + loose.PrefabIndex);
                RequireNoDanglingReferences(db);
            }
            Check(fresh);
            Assert(!report.LeftOutSidecars.Contains(CargoCarrierOwnership.SidecarKey), "CCO1 is derived");
            string dir = Path.Combine(root, "carry-cart-" + round);
            using (var cp = new CheckpointWriter(dir))
            {
                cp.AcquireWorldLock();
                cp.CreateFreshDurableCommandLayout(fresh.RequiredDurableFeatures);
                cp.WriteCheckpoint(fresh, Array.Empty<OperationReceiptRecord>());
            }
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(dir, out old, out _, out _), "cart checkpoint reopens");
            Check(old);
            Assert(old.Sidecars[CargoCarrierOwnership.SidecarKey].Length == 24, "one rebuilt CCO1 row");
            if (round == 2) break;
            using (var wal = new WalJournal(Path.Combine(dir, "wal")))
            {
                wal.OpenAndScan(0, out _);
                JoinCarryOwner(CarryEngine(old, wal), old, owner);
            }
            fresh = NextCarryGenesis(c.OwnerKey, old);
        }
    }

    private static void TestCarryoverOldList()
    {
        // A list from an earlier build does not say what the save got, so nothing beyond the list may come.
        var c = CreateCarryWorld();
        var fresh = NextCarryGenesis(c.OwnerKey, c.Old);
        HostLeftBehind.TryRead(c.Old, out Guid[] boats, out uint[] items);
        using (var stream = new MemoryStream())
        using (var w = new BinaryWriter(stream))
        {
            w.Write(0x424C4853u); w.Write((byte)1);
            w.Write(boats.Length); foreach (Guid id in boats) w.Write(id.ToByteArray());
            w.Write(items.Length); foreach (uint id in items) w.Write(id);
            w.Write(Crc32.Compute(stream.ToArray()));
            c.Old.Sidecars["host_left_behind"] = stream.ToArray();
        }
        AddTestVessel(c.Old, 30, 20, c.HostCrew.CrewId, c.First.PlayerId);
        AddTestItem(c.Old, c.Old.NextItemId++, 201, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, c.First.PlayerId, vesselId: c.Slot.VesselId);
        var report = HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        Assert(report.Vessels == boats.Length && report.Items == items.Length, "old list: " + report.Vessels + " boats, " + report.Items + " items");
    }

    private static void TestCarryoverLostBoat()
    {
        var c = CreateCarryWorld();
        var gone = c.Old.Vessels[c.Old.VesselByBoatIndex[10]];
        gone.RealPos = new Vector3(1200f, 0.5f, -800f);
        gone.Rot = new Quaternion(0f, 0.70710677f, 0f, 0.70710677f);
        var fresh = NextCarryGenesis(c.OwnerKey, c.Old, f =>
        {
            Guid sold = f.VesselByBoatIndex[10];
            f.Vessels.Remove(sold);
            f.VesselByBoatIndex.Remove(10);
            f.Crews[VanillaOwnerImport.PendingAssetCrew(f)].OwnedVesselIds.Remove(sold);
            foreach (var i in f.Items.Values.Where(i => i.VesselId == sold)) { i.VesselId = Guid.Empty; i.Placement = ItemPlacementKind.WorldShore; }
            var profile = c.Owner.Clone();
            profile.SupportKind = SupportAnchorKind.Shore;
            profile.SupportVesselId = profile.CrewId = Guid.Empty;
        });
        HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        OwnerExportView.ResolveOwnerDockPose(fresh, c.First, out Vector3 dock, out _, out _);
        var things = new uint[] { 3, 4 }.Select(id => CarriedItem(fresh, c.Old, id)).ToArray();
        // The thing in the owner's crate (3) lay in crate 2, the guest's crate (4) on the deck itself.
        var places = new uint[] { 2, 4 }.Select(id => gone.RealPos + gone.Rot * c.Old.Items[id].LocalPos).ToArray();
        for (int i = 0; i < things.Length; i++)
            Assert(things[i].Placement == ItemPlacementKind.WorldShore && things[i].VesselId == Guid.Empty && !things[i].Nailed &&
                (things[i].LocalPos - places[i]).magnitude < 0.01f, "a thing stays where it lay in the world: " + things[i].LocalPos);
        Assert(CarriedItem(fresh, c.Old, 5).ParentItemId == things[1].ItemId && CarriedItem(fresh, c.Old, 5).VesselId == Guid.Empty, "contents follow");
        var second = fresh.Players[c.Second.PlayerId];
        Assert(second.SupportKind == SupportAnchorKind.Shore && second.SupportVesselId == Guid.Empty && second.SupportBoatIndex == 0 &&
            (second.SupportPos - dock).magnitude < 0.01f, "a guest who stood there is at the dock");
    }

    private static void TestCarryoverHousesMissionsPlaces()
    {
        var c = CreateCarryWorld();
        ushort[] houses = Enumerable.Range(1, 999).Select(i => (ushort)i).Where(WorldPortCatalog.IsHouseSceneIndex).Take(4).ToArray();
        void House(int i, Guid crew, Guid buyer) { c.Old.OwnedHouses[houses[i]] = crew; if (buyer != Guid.Empty) c.Old.OwnedHouseOriginalBuyers[houses[i]] = buyer; }
        House(0, c.HostCrew.CrewId, c.First.PlayerId);
        House(1, c.HostCrew.CrewId, c.Owner.PlayerId);
        House(2, c.SoloCrew.CrewId, c.Solo.PlayerId);
        House(3, c.HostCrew.CrewId, Guid.Empty);
        // A crate which the server took out of its mission, and one of a mission the owner has finished since then.
        AddTestItem(c.Old, 20, 40, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, ownerCrew: c.HostCrew.CrewId, vesselId: c.FirstBoat.VesselId, missionIndex: 0);
        LegacyMissionCargoFence.Record(c.Old, new uint[] { 20 });
        c.HostCrew.SavedMissions.Add(CarryMission(2, 44, 1, 7));
        AddTestItem(c.Old, 21, 44, ItemPlacementKind.VesselDeck, ItemAccessMode.Crew, ownerCrew: c.HostCrew.CrewId, vesselId: c.FirstBoat.VesselId, missionIndex: 2);
        var contract = new ContractRecord { ContractId = Guid.NewGuid(), CrewId = c.SoloCrew.CrewId, OwnerPlayerId = c.Solo.PlayerId, CargoItemIds = { 12, 999 } };
        c.Old.Contracts.Add(contract.ContractId, contract);
        c.SoloCrew.ActiveContracts.Add(contract.ContractId);
        var fresh = NextCarryGenesis(c.OwnerKey, c.Old, f =>
        {
            f.OwnedHouses[houses[2]] = VanillaOwnerImport.PendingAssetCrew(f); // the slot says the owner has it
            var profile = c.Owner.Clone();
            profile.CrewId = Guid.Empty;
            profile.BeltItemIds = new uint[5];
            VanillaOwnerImport.Capture(f, profile, new[] { CarryMission(0, 40, 3, 5) }, true, VanillaOwnerImport.PendingAssetCrew(f), hostResume: true);
        });
        Guid escrow = VanillaOwnerImport.PendingAssetCrew(fresh);
        HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        Assert(fresh.OwnedHouses[houses[0]] == fresh.Players[c.First.PlayerId].CrewId && fresh.OwnedHouseOriginalBuyers[houses[0]] == c.First.PlayerId &&
            fresh.OwnedHouses[houses[1]] == escrow && fresh.OwnedHouses[houses[2]] == escrow && fresh.OwnedHouses[houses[3]] == escrow, "houses");
        var again = fresh.CloneSnapshot();
        again.RestoreHousesSidecar();
        Assert(again.OwnedHouses[houses[0]] == fresh.OwnedHouses[houses[0]] && again.OwnedHouseOriginalBuyers[houses[0]] == c.First.PlayerId, "houses are saved");
        ItemRecord Now(uint id) => CarriedItem(fresh, c.Old, id);
        foreach (uint id in new uint[] { 10, 11 })
            Assert(Now(id).MissionIndex == 0 && Now(id).AccessMode == ItemAccessMode.Public && Now(id).OwnerPlayerId == Guid.Empty, "crate " + id + " of the owner's mission");
        Assert(Now(20).MissionIndex == -1 && Now(21).MissionIndex == -1 && Now(21).AccessMode == ItemAccessMode.Public, "ordinary cargo");
        Assert(Now(12).MissionIndex == 1, "mission of the own crew");
        Assert(fresh.Contracts[contract.ContractId].CargoItemIds.SequenceEqual(new[] { Now(12).ItemId }) &&
            fresh.Crews[c.SoloCrew.CrewId].ActiveContracts.Single() == contract.ContractId, "contract");
        var solo = fresh.Players[c.Solo.PlayerId];
        var second = fresh.Players[c.Second.PlayerId];
        Assert(solo.SupportVesselId == c.SoloBoat.VesselId && solo.SupportBoatIndex == fresh.Vessels[c.SoloBoat.VesselId].BoatIndex, "on the carried boat");
        Assert(second.SupportVesselId == fresh.VesselByBoatIndex[10] && second.SupportBoatIndex == 10 && second.SupportPos == c.Second.SupportPos, "on the slot's boat");
        Assert(fresh.Players[c.First.PlayerId].SupportPos == c.First.SupportPos, "on the shore");
    }

    private static void RequireNoDanglingReferences(WorldDatabase db)
    {
        void Player(Guid id, string what) => Assert(id == Guid.Empty || db.Players.ContainsKey(id), "unknown player: " + what);
        void Crew(Guid id, string what) => Assert(id == Guid.Empty || db.Crews.ContainsKey(id), "unknown crew: " + what);
        void Boat(Guid id, string what) => Assert(id == Guid.Empty || db.Vessels.ContainsKey(id), "unknown boat: " + what);
        Guid escrow = VanillaOwnerImport.PendingAssetCrew(db);
        foreach (var p in db.Players.Values)
        {
            Assert(db.Crews[p.CrewId].MemberPlayerIds.Contains(p.PlayerId), "crew of " + p.Name);
            Boat(p.SupportVesselId, "support");
            for (int i = 0; i < p.BeltItemIds.Length; i++)
                Assert(p.BeltItemIds[i] == 0 || db.Items[p.BeltItemIds[i]].HolderPlayerId == p.PlayerId, "belt of " + p.Name);
        }
        foreach (var crew in db.Crews.Values)
        {
            foreach (Guid m in crew.MemberPlayerIds.Concat(crew.PendingJoinRequests)) Player(m, "crew " + crew.Name);
            Player(crew.LeaderPlayerId, "leader");
            foreach (Guid b in crew.OwnedVesselIds) Boat(b, "fleet");
            foreach (Guid k in crew.ActiveContracts) Assert(db.Contracts.ContainsKey(k), "contract");
        }
        foreach (var v in db.Vessels.Values)
        {
            Assert(db.VesselByBoatIndex[v.BoatIndex] == v.VesselId, "boat number");
            Crew(v.OwnerCrewId, "boat");
            if (v.OriginalOwnerPlayerId != escrow) Player(v.OriginalOwnerPlayerId, "boat title");
            foreach (var m in v.Moorings) Assert(!m.IsVesselTarget || db.VesselByBoatIndex.ContainsKey(m.TargetBoatIndex), "mooring");
        }
        foreach (var i in db.Items.Values)
        {
            Assert(db.NextItemId > i.ItemId, "next number");
            Assert(i.ParentItemId == 0 || db.Items.ContainsKey(i.ParentItemId), "parent");
            Player(i.OwnerPlayerId, "item owner");
            Player(i.HolderPlayerId, "item holder");
            Crew(i.OwnerCrewId, "item");
            Boat(i.VesselId, "item");
            Boat(i.LastConfirmedVesselId, "last place");
        }
        foreach (var k in db.Contracts.Values)
        {
            Player(k.OwnerPlayerId, "contract");
            Crew(k.CrewId, "contract");
            foreach (uint i in k.CargoItemIds) Assert(db.Items.ContainsKey(i), "contract cargo");
        }
        foreach (Guid crew in db.OwnedHouses.Values) Crew(crew, "house");
    }

    private static void TestCarryoverConservation()
    {
        var c = CreateCarryWorld();
        var genesis = NextCarryGenesis(c.OwnerKey, c.Old);
        string before = CarryBytes(c.Old);
        int slotItems = genesis.Items.Count;
        var fresh = genesis.CloneSnapshot();
        var twin = genesis.CloneSnapshot();
        var report = HostedGuestCarryover.Apply(fresh, c.Old, 9, c.Owner.PlayerId);
        HostedGuestCarryover.Apply(twin, c.Old, 9, c.Owner.PlayerId);
        Assert(CarryBytes(c.Old) == before, "the previous world is not changed");
        Assert(CarryBytes(fresh) == CarryBytes(twin), "equal inputs give equal results");
        const int guides = 1;
        Assert(slotItems + report.Items + guides == c.Old.Items.Count && fresh.Items.Count == slotItems + report.Items, "no item lost or doubled");
        Assert(fresh.Players.Values.Sum(p => (long)p.Currencies.Sum()) == c.First.Currencies.Sum() + c.Second.Currencies.Sum() + c.Solo.Currencies.Sum(), "money");
        RequireNoDanglingReferences(fresh);
        Assert(VanillaOwnerImport.TryReadHostResume(fresh, c.Owner.PlayerId, out _), "the owner's exact return is still possible");
    }

    private static byte[] CarryCompat(Action<BinaryWriter> body)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write(0x534D4331u);
        body(w);
        w.Flush();
        return ms.ToArray();
    }

    private static BinaryReader ReadCompat(WorldDatabase db, string key)
    {
        var r = new BinaryReader(new MemoryStream(db.Sidecars[key], false), Encoding.UTF8);
        Assert(r.ReadUInt32() == 0x534D4331u, "header of " + key);
        return r;
    }

    private static void CarryEnd(BinaryReader r, string what) => Assert(r.BaseStream.Position == r.BaseStream.Length, "end of " + what);

    private static void TestCarryoverItemSidecars()
    {
        var c = CreateCarryWorld();
        var side = c.Old.Sidecars;
        side["compat:alarmclock"] = CarryCompat(w =>
        {
            w.Write(2);
            foreach (int id in new[] { 1, 4 }) { w.Write(id); w.Write(90); w.Write(30); w.Write(true); w.Write(12.5); w.Write(3u); }
        });
        side["compat:soupmug"] = CarryCompat(w => { w.Write(1); w.Write(7); for (int i = 0; i < 5; i++) w.Write((float)i); });
        side["compat:itemdetails"] = CarryCompat(w => { w.Write(1); w.Write(9u); w.Write("hung"); w.Write((byte)2); });
        side["compat:keepsakes"] = CarryCompat(w =>
        {
            w.Write(2);
            w.Write(4); w.Write((sbyte)1); w.Write(9); w.Write(true);
            w.Write(4); w.Write((sbyte)2); w.Write(1); w.Write(true); // the owner's thing on it stays with the owner
            w.Write(1); w.Write(12); w.Write(true);
            w.Write(1); w.Write(300); w.Write(1f); w.Write(2f); w.Write(3f);
        });
        side["compat:hookshangmore"] = CarryCompat(w =>
        {
            w.Write(2);
            w.Write((byte)0); w.Write(true); w.Write((ushort)1010); w.Write(10); w.Write(40); w.Write(11); w.Write(40);
            w.Write((byte)0); w.Write(true); w.Write((ushort)10); w.Write(1); w.Write(5); w.Write(2); w.Write(90);
        });
        var line = new ClotheslineStateMsg { Lines = new[]
        {
            new ClotheslineStateMsg.Line { HookA = 10, HookB = 11, Items = new[] { new ClotheslineStateMsg.Hung { Item = 9, Side = 1, Along = 0.5f },
                new ClotheslineStateMsg.Hung { Item = 1 } } },
            new ClotheslineStateMsg.Line { HookA = 1, HookB = 11, Items = new ClotheslineStateMsg.Hung[0] },
        } };
        var data = new NetDataWriter();
        line.Serialize(data);
        side["compat:clothesline"] = CarryCompat(w => { w.Write(data.Length); w.Write(data.Data, 0, data.Length); });
        Assert(HammockSaveLedger.Write(c.Old, new Dictionary<uint, HammockSaveLedger.Row> { [9] = new HammockSaveLedger.Row { Prefab = 11, State = "low" },
            [1] = new HammockSaveLedger.Row { Prefab = 5, State = "owner" } }), "hammock fixture");
        var fresh = NextCarryGenesis(c.OwnerKey, c.Old, f =>
        {
            f.Sidecars["compat:alarmclock"] = CarryCompat(w => { w.Write(1); w.Write(1); w.Write(90); w.Write(45); w.Write(false); w.Write(1.0); w.Write(1u); });
            f.Sidecars["compat:keepsakes"] = CarryCompat(w => { w.Write(0); w.Write(0); w.Write(1); w.Write(301); w.Write(4f); w.Write(5f); w.Write(6f); });
        });
        var report = HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        Assert(report.LeftOutSidecars.Count == 0, "left out: " + string.Join(",", report.LeftOutSidecars));
        int Now(uint id) => (int)CarriedItem(fresh, c.Old, id).ItemId;
        using (var r = ReadCompat(fresh, "compat:alarmclock"))
        {
            Assert(r.ReadInt32() == 2 && r.ReadInt32() == 1 && r.ReadInt32() == 90 && r.ReadInt32() == 45, "clock of the slot stays");
            r.ReadBoolean(); r.ReadDouble(); r.ReadUInt32();
            Assert(r.ReadInt32() == Now(4) && r.ReadInt32() == 90 && r.ReadInt32() == 30 && r.ReadBoolean() && r.ReadDouble() == 12.5 && r.ReadUInt32() == 3u, "clock");
            CarryEnd(r, "clocks");
        }
        using (var r = ReadCompat(fresh, "compat:soupmug")) Assert(r.ReadInt32() == 1 && r.ReadInt32() == Now(7) && r.ReadSingle() == 0f && r.ReadSingle() == 1f, "mug");
        using (var r = ReadCompat(fresh, "compat:itemdetails")) Assert(r.ReadInt32() == 1 && r.ReadUInt32() == Now(9) && r.ReadString() == "hung" && r.ReadByte() == 2, "details");
        using (var r = ReadCompat(fresh, "compat:keepsakes"))
        {
            Assert(r.ReadInt32() == 1 && r.ReadInt32() == Now(4) && r.ReadSByte() == 1 && r.ReadInt32() == Now(9) && r.ReadBoolean(), "rack");
            Assert(r.ReadInt32() == 1 && r.ReadInt32() == Now(12) && r.ReadBoolean(), "incense");
            Assert(r.ReadInt32() == 1 && r.ReadInt32() == 301, "treasures come from the slot");
        }
        using (var r = ReadCompat(fresh, "compat:hookshangmore"))
        {
            Assert(r.ReadInt32() == 1 && r.ReadByte() == 0 && r.ReadBoolean() && r.ReadUInt16() == fresh.Vessels[c.FirstBoat.VesselId].BoatIndex &&
                r.ReadInt32() == Now(10) && r.ReadInt32() == 40 && r.ReadInt32() == Now(11) && r.ReadInt32() == 40, "hook");
            CarryEnd(r, "hooks");
        }
        using (var r = ReadCompat(fresh, "compat:clothesline"))
        {
            var msg = new ClotheslineStateMsg();
            msg.Deserialize(new NetDataReader(r.ReadBytes(r.ReadInt32())));
            Assert(msg.Lines.Length == 1 && msg.Lines[0].HookA == Now(10) && msg.Lines[0].HookB == Now(11) && msg.Lines[0].Items.Length == 1 &&
                msg.Lines[0].Items[0].Item == Now(9) && msg.Lines[0].Items[0].Along == 0.5f && msg.Lines[0].Items[0].Side == 1, "clothesline");
        }
        var hammocks = HammockSaveLedger.Read(fresh);
        Assert(hammocks.Count == 1 && hammocks[(uint)Now(9)].State == "low", "hammock");

        // One damaged record costs that record only.
        c.Old.Sidecars["compat:soupmug"] = new byte[] { 1, 2, 3 };
        c.Old.Sidecars["compat:alarmclock"] = CarryCompat(w => w.Write(5));
        fresh = NextCarryGenesis(c.OwnerKey, c.Old, f => f.Sidecars["compat:alarmclock"] = CarryCompat(w => w.Write(0)));
        byte[] own = fresh.Sidecars["compat:alarmclock"];
        report = HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        Assert(report.LeftOutSidecars.OrderBy(k => k).SequenceEqual(new[] { "compat:alarmclock", "compat:soupmug" }) && !fresh.Sidecars.ContainsKey("compat:soupmug") &&
            fresh.Sidecars["compat:alarmclock"].SequenceEqual(own), "damaged records are reported");
    }

    private static void TestCarryoverBoatSidecars()
    {
        var c = CreateCarryWorld();
        var side = c.Old.Sidecars;
        side["compat:boatcolors"] = CarryCompat(w =>
        {
            w.Write(5);
            foreach (string key in new[] { "1010_hull", "10_hull", "hull", "vessel:" + c.FirstBoat.VesselId.ToString("N") + " trim",
                "vessel:" + new Guid("10101010-0000-0000-0000-000000000001").ToString("N") + " trim" })
            { w.Write(key); for (int i = 0; i < 4; i++) w.Write(0.25f * i); }
        });
        side["compat:sailpaint"] = CarryCompat(w => { w.Write(2); w.Write("boat:1010/mast:20/sail:0"); w.Write("e:star"); w.Write("boat:10/mast:1/sail:0"); w.Write("e:sun"); });
        side["compat:saildamage"] = CarryCompat(w => { w.Write(1); w.Write("20/1/233/0"); for (int i = 0; i < SailDamageEntry.ValueCount; i++) w.Write(0.5f); });
        byte[] Pets(Guid boat, byte body) => CarryCompat(w => { w.Write(1); w.Write(boat.ToByteArray()); w.Write(2); w.Write(new[] { body, body }); w.Write(1); w.Write((byte)7); });
        side["compat:pet-vessel-v1"] = Pets(c.FirstBoat.VesselId, 5);
        side["compat:tarp-anchors-v1"] = CarryCompat(w =>
        {
            w.Write(2);
            foreach (Guid id in new[] { Guid.Empty, c.SoloBoat.VesselId }) { w.Write(id.ToByteArray()); w.Write(true); w.Write("{}"); }
        });
        var fresh = NextCarryGenesis(c.OwnerKey, c.Old);
        var report = HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        Assert(report.LeftOutSidecars.Count == 0, "left out: " + string.Join(",", report.LeftOutSidecars));
        ushort first = fresh.Vessels[c.FirstBoat.VesselId].BoatIndex, solo = fresh.Vessels[c.SoloBoat.VesselId].BoatIndex;
        using (var r = ReadCompat(fresh, "compat:boatcolors")) {
            Assert(r.ReadInt32() == 2 && r.ReadString() == first + "_hull" && r.ReadSingle() == 0f && r.ReadSingle() == 0.25f, "colours");
            r.ReadSingle(); r.ReadSingle();
            Assert(r.ReadString() == "vessel:" + c.FirstBoat.VesselId.ToString("N") + " trim", "paint keyed by vessel ID follows a carried ship only");
        }
        using (var r = ReadCompat(fresh, "compat:sailpaint")) Assert(r.ReadInt32() == 1 && r.ReadString() == "boat:" + first + "/mast:20/sail:0" && r.ReadString() == "e:star", "sail paint");
        using (var r = ReadCompat(fresh, "compat:saildamage")) Assert(r.ReadInt32() == 1 && r.ReadString() == solo + "/1/233/0" && r.ReadSingle() == 0.5f, "sail damage");
        using (var r = ReadCompat(fresh, "compat:pet-vessel-v1"))
        {
            Assert(r.ReadInt32() == 1 && new Guid(r.ReadBytes(16)) == c.FirstBoat.VesselId && r.ReadInt32() == 2 && r.ReadByte() == 5, "pet");
            r.ReadByte();
            Assert(r.ReadInt32() == 0, "the purchase stamp of the old world is not copied");
            CarryEnd(r, "pets");
        }
        using (var r = ReadCompat(fresh, "compat:tarp-anchors-v1")) Assert(r.ReadInt32() == 1 && new Guid(r.ReadBytes(16)) == c.SoloBoat.VesselId, "tarp");
    }

    private static byte[] CarryModState(params (byte scope, Guid entity, uint item, uint revision)[] rows)
    {
        using var body = new MemoryStream();
        using var w = new BinaryWriter(body, Encoding.UTF8);
        w.Write(ModStateStore.FormatVersion);
        w.Write(1); w.Write(77u); w.Write(500u);
        w.Write(0);
        w.Write(rows.Length);
        foreach (var row in rows)
        {
            w.Write(77u); w.Write((ushort)1); w.Write(row.scope); w.Write((byte)0); w.Write((byte)0); w.Write((ushort)3);
            w.Write(row.entity.ToByteArray()); w.Write(row.item); w.Write(row.scope == 4 ? "scene" : ""); w.Write(row.revision); w.Write(1L); w.Write(1); w.Write((byte)9);
        }
        w.Flush();
        byte[] bytes = body.ToArray();
        return BitConverter.GetBytes(ModStateStore.MagicSma1).Concat(bytes).Concat(BitConverter.GetBytes(Crc32.Compute(bytes))).ToArray();
    }

    private static void TestCarryoverMediaAndModState()
    {
        var c = CreateCarryWorld();
        byte[] image = { 1, 2, 3 }, hash = System.Security.Cryptography.SHA256.HashData(image);
        byte[] Painting(int id)
        {
            var w = new NetDataWriter();
            new PaintingStateMsg { InstanceId = id, PrefabIndex = 90, HasPicture = true, ImageHash = hash }.Serialize(w);
            return w.CopyData();
        }
        c.Old.Sidecars["compat:paintings"] = CarryCompat(w =>
        {
            w.Write(2);
            foreach (int id in new[] { 1, 4 }) { byte[] p = Painting(id); w.Write(p.Length); w.Write(p); }
            w.Write(1); w.Write(hash.Length); w.Write(hash); w.Write((byte)1); w.Write(image.Length); w.Write(image);
        });
        c.Old.Items[9].AccessMode = ItemAccessMode.Public;
        c.Old.Items[9].OwnerCrewId = Guid.Empty;
        var witness = new DurableChartSnapshot.Witness(Guid.Parse(c.Old.WorldId), c.Old.WorldEpoch, 9, 11, c.Old.Items[9].LifecycleRevision, c.Clone.VesselId, c.Clone.Generation);
        Assert(DurableChartCheckpoint.TryRecordCommitted(c.Old, witness, 11, 6, Array.Empty<ChartMark>()), "chart fixture");
        c.Old.Sidecars["modapi:v1"] = CarryModState((0, Guid.Empty, 0, 1), (1, c.FirstBoat.VesselId, 0, 2), (1, c.Slot.VesselId, 0, 3), (2, Guid.Empty, 4, 4),
            (2, Guid.Empty, 1, 5), (3, c.Solo.PlayerId, 0, 6), (3, c.Owner.PlayerId, 0, 7), (4, Guid.Empty, 0, 8));
        var fresh = NextCarryGenesis(c.OwnerKey, c.Old, f => f.Sidecars["modapi:v1"] = CarryModState((0, Guid.Empty, 0, 50)));
        var report = HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        Assert(report.LeftOutSidecars.Count == 0, "left out: " + string.Join(",", report.LeftOutSidecars));
        using (var r = ReadCompat(fresh, "compat:paintings"))
        {
            Assert(r.ReadInt32() == 1, "one painting");
            var state = new PaintingStateMsg();
            state.Deserialize(new NetDataReader(r.ReadBytes(r.ReadInt32())));
            Assert(state.InstanceId == CarriedItem(fresh, c.Old, 4).ItemId && state.ImageHash.SequenceEqual(hash) && r.ReadInt32() == 1, "its picture");
        }
        Assert(DurableChartCheckpoint.Read(fresh, CarriedItem(fresh, c.Old, 9).ItemId, 11, out ulong revision, out _) == DurableChartCheckpoint.ReadStatus.Available &&
            revision == 6, "chart on the deck of a carried boat");
        var store = new ModStateStore(fresh, log: text => throw new Exception(text));
        Assert(store.TryGetVessel(c.FirstBoat.VesselId, 77, 3, out _, out _) && !store.TryGetVessel(c.Slot.VesselId, 77, 3, out _, out _) &&
            store.TryGetItem(CarriedItem(fresh, c.Old, 4).ItemId, 77, 3, out _, out uint item) && item == 4 && store.TryGetPlayer(c.Solo.PlayerId, 77, 3, out _, out _) &&
            !store.TryGetPlayer(c.Owner.PlayerId, 77, 3, out _, out _) && store.TryGetGlobal(77, 3, out _, out uint global) && global == 50, "mod state by scope");
    }

    private static byte[] CarryCredit(params (uint item, Guid owner)[] rows)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        foreach (var row in rows) { w.Write(row.item); w.Write(row.owner.ToByteArray()); w.Write(2); w.Write(100); w.Write(5); w.Write((byte)1); }
        return ms.ToArray();
    }

    private static void TestCarryoverDebts()
    {
        var c = CreateCarryWorld();
        c.Old.Sidecars["cargo.v1.catalog"] = new byte[] { 1 };
        c.Old.Sidecars["cargo.v1.credit"] = CarryCredit((1, c.Owner.PlayerId), (4, c.First.PlayerId));
        c.Old.Sidecars["cargo.v1.pricegrid.items"] = new uint[] { 1, 4 }.SelectMany(BitConverter.GetBytes).ToArray();
        c.Old.Sidecars["compat:financedcargo"] = CarryCompat(w => { w.Write(true); w.Write(true); w.Write(2); w.Write(1); w.Write(4); });
        var fresh = NextCarryGenesis(c.OwnerKey, c.Old, f =>
        {
            f.Sidecars["cargo.v1.catalog"] = new byte[] { 1 };
            f.Sidecars["cargo.v1.credit"] = CarryCredit((1, c.Owner.PlayerId));
        });
        HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        uint crate = CarriedItem(fresh, c.Old, 4).ItemId;
        Assert(fresh.Sidecars["cargo.v1.credit"].SequenceEqual(CarryCredit((1, c.Owner.PlayerId), (crate, c.First.PlayerId))), "credit");
        Assert(fresh.Sidecars["cargo.v1.pricegrid.items"].SequenceEqual(BitConverter.GetBytes(crate)), "paid cargo");
        using (var r = ReadCompat(fresh, "compat:financedcargo"))
            Assert(r.ReadBoolean() && r.ReadBoolean() && r.ReadInt32() == 1 && r.ReadInt32() == crate, "financed cargo");

        fresh = NextCarryGenesis(c.OwnerKey, c.Old);
        CarryRefuses(() => HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId), "cargo debts");
        c.Old.Sidecars.Remove("cargo.v1.credit");
        byte[] Loans(int id) => CarryCompat(w => { w.Write(1UL); w.Write(1); w.Write(c.First.PlayerId.ToByteArray()); w.Write(id); w.Write(10); w.Write(1); w.Write(0); w.Write(2); w.Write(1.0); w.Write(false); });
        c.Old.Sidecars["compat:owner_bound_cargo.v1"] = Loans(4);
        fresh = NextCarryGenesis(c.OwnerKey, c.Old);
        CarryRefuses(() => HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId), "cargo loans");
        c.Old.Sidecars["compat:owner_bound_cargo.v1"] = Loans(1);
        fresh = NextCarryGenesis(c.OwnerKey, c.Old);
        HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        Assert(!fresh.Sidecars.ContainsKey("compat:owner_bound_cargo.v1"), "a loan on the owner's own crate is not ours");
    }

    private static void TestCarryoverIssued()
    {
        var c = CreateCarryWorld();
        var side = c.Old.Sidecars;
        string Guide(PlayerRecord p) => CoopGuideScrollPolicy.SidecarKey(p.PlayerId);
        side[Guide(c.First)] = BitConverter.GetBytes(7u);
        side[Guide(c.Second)] = BitConverter.GetBytes(999u);
        side[Guide(c.Owner)] = BitConverter.GetBytes(15u);
        string starter = WorldContentStarterBeltLedger.Key(9, "lamp", c.Solo.PlayerId);
        side[starter] = BitConverter.GetBytes(12u);
        Guid issue = Guid.NewGuid();
        byte[] Freight(params uint[] ids)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write(issue.ToByteArray());
            WorldDatabase.WriteSavedMission(w, c.SoloCrew.SavedMissions[0]);
            w.Write(ids.Length);
            foreach (uint id in ids) w.Write(id);
            return ms.ToArray();
        }
        string freight = "freight:v1:" + c.SoloCrew.CrewId.ToString("N") + ":1", hostFreight = "freight:v1:" + c.HostCrew.CrewId.ToString("N") + ":0";
        side[freight] = Freight(12, 500);
        c.Old.MushroomDoses[c.First.PlayerId] = NativeMushroomDose.Schedule(default, 5, 1, 1f);
        side["bf_lure_v1_s_4"] = new byte[] { 1 };
        side["plugin.somebody"] = new byte[] { 1 };
        side["compat:market"] = new byte[] { 9 };
        side["world_admin_receipts"] = new byte[] { 9 };
        var fresh = NextCarryGenesis(c.OwnerKey, c.Old);
        var report = HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        Assert(fresh.Items[BitConverter.ToUInt32(fresh.Sidecars[Guide(c.First)], 0)].PrefabIndex == 8, "guide of a guest");
        Assert(BitConverter.ToUInt32(fresh.Sidecars[Guide(c.Second)], 0) == 0 && !fresh.Sidecars.ContainsKey(Guide(c.Owner)), "already issued");
        uint crate = BitConverter.ToUInt32(fresh.Sidecars[starter], 0);
        Assert(fresh.Items[crate].PrefabIndex == 41, "starter goods");
        using (var r = new BinaryReader(new MemoryStream(fresh.Sidecars[freight])))
        {
            Assert(new Guid(r.ReadBytes(16)) == issue && WorldDatabase.ReadSavedMission(r).Equals(c.SoloCrew.SavedMissions[0]) && r.ReadInt32() == 2 && r.ReadUInt32() == crate, "freight");
            uint delivered = r.ReadUInt32();
            Assert(delivered != 500 && !fresh.Items.ContainsKey(delivered) && delivered < fresh.NextItemId, "a delivered crate still counts as given out");
        }
        Assert(fresh.MushroomDoses.Count == 0 && !fresh.Sidecars.ContainsKey(hostFreight) && !fresh.Sidecars.ContainsKey("compat:market") &&
            !fresh.Sidecars.ContainsKey("world_admin_receipts"), "facts of the old world stay there");
        Assert(report.LeftOutSidecars.OrderBy(k => k, StringComparer.Ordinal).SequenceEqual(new[] { "bf_lure_v1_", "plugin.somebody" }),
            "reported: " + string.Join(",", report.LeftOutSidecars));
    }

    private static EconomyEngine CarryEngine(WorldDatabase db, WalJournal wal) => new EconomyEngine(db, wal, new ReceiptCache());

    private static void JoinCarryOwner(EconomyEngine e, WorldDatabase db, Guid owner)
    {
        if (!db.Players.ContainsKey(owner)) db.GetOrCreatePlayerWithOptions(owner, "Owner", "", false, true);
        Assert(e.CompleteInitialPlayerSpawn(owner, 0, 0, Guid.Empty, 2, out _, out _, claimPrivateImport: true), "owner spawn");
        Assert(e.EnsureHostCrew(owner, 3), "host crew");
    }

    private static void TestCarryoverHostCrew(string root)
    {
        var c = CreateCarryWorld();
        var fresh = NextCarryGenesis(c.OwnerKey, c.Old);
        HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        Guid owner = c.Owner.PlayerId, first = c.First.PlayerId, second = c.Second.PlayerId;
        fresh.GetOrCreatePlayerWithOptions(owner, "Owner", "", false, true);
        var replay = fresh.CloneSnapshot();
        string path = Path.Combine(root, "carry-host-crew");
        var missions = fresh.Items.Values.Where(i => i.MissionIndex == 0).Select(i => i.ItemId).ToArray();
        Assert(missions.Length == 2, "fixture crates");
        using (var wal = new WalJournal(path))
        {
            wal.OpenAndScan(0, out _);
            JoinCarryOwner(CarryEngine(fresh, wal), fresh, owner);
        }
        var crew = fresh.Crews[fresh.Players[owner].CrewId];
        Assert(crew.MemberPlayerIds.SequenceEqual(new[] { owner, first, second }) && crew.LeaderPlayerId == owner && !crew.UseSharedTreasury &&
            fresh.Players[first].CrewId == crew.CrewId && fresh.Players[c.Solo.PlayerId].CrewId == c.SoloCrew.CrewId, "guests are back in the host crew");
        Assert(fresh.Vessels[c.FirstBoat.VesselId].OwnerCrewId == crew.CrewId && fresh.Vessels[c.FirstBoat.VesselId].OriginalOwnerPlayerId == first &&
            fresh.Vessels[c.Clone.VesselId].OwnerCrewId == crew.CrewId && fresh.Vessels[c.Clone.VesselId].OriginalOwnerPlayerId == owner, "boats");
        Assert(missions.All(id => fresh.Items[id].Placement != ItemPlacementKind.Tombstone) && crew.SavedMissions.Count == 1, "mission crates survive");
        Assert(fresh.Players[first].Currencies[0] == 70, "money stays personal");
        RequireNoDanglingReferences(fresh);
        using (var wal = new WalJournal(path))
        {
            wal.OpenAndScan(0, out var records);
            var engine = CarryEngine(replay, wal);
            foreach (var record in records) engine.ApplyWalReplay(record);
        }
        Assert(CarryBytes(replay) == CarryBytes(fresh), "WAL replay gives the same world");

        // A full crew leaves the rest solo, and a world without the mark is as before.
        var full = NextCarryGenesis(c.OwnerKey, c.Old);
        HostedGuestCarryover.Apply(full, c.Old, 1, owner);
        full.Sidecars.Remove(HostedGuestCarryover.SidecarKey);
        using (var wal = new WalJournal(Path.Combine(root, "carry-no-mark")))
        {
            wal.OpenAndScan(0, out _);
            JoinCarryOwner(CarryEngine(full, wal), full, owner);
            Assert(full.Crews[full.Players[owner].CrewId].MemberPlayerIds.Single() == owner && full.Players[first].CrewId != full.Players[owner].CrewId, "no mark, no change");
        }
    }

    private static void TestCarryoverOwnerJoin(string root)
    {
        var c = CreateCarryWorld();
        c.Owner.Currencies = new[] { 11, 22, 33, 44 };
        c.Owner.SupportKind = SupportAnchorKind.Vessel;
        c.Owner.SupportVesselId = c.Slot.VesselId;
        c.Owner.SupportBoatIndex = 10;
        c.Owner.SupportPos = new Vector3(2f, 3f, 4f);
        AddTestItem(c.Old, 30, 16, ItemPlacementKind.PlayerBelt, ItemAccessMode.Personal, c.Owner.PlayerId, holderPlayer: c.Owner.PlayerId, slotKey: 0);
        c.Owner.BeltItemIds[0] = 30;
        var genesis = NextCarryGenesis(c.OwnerKey, c.Old);
        var with = genesis.CloneSnapshot();
        HostedGuestCarryover.Apply(with, c.Old, 1, c.Owner.PlayerId);
        string Join(WorldDatabase db, string name)
        {
            using var wal = new WalJournal(Path.Combine(root, name));
            wal.OpenAndScan(0, out _);
            JoinCarryOwner(CarryEngine(db, wal), db, c.Owner.PlayerId);
            var p = db.Players[c.Owner.PlayerId];
            return string.Join("|", p.SupportKind, p.SupportVesselId, p.SupportBoatIndex, p.SupportPos.x, p.SupportPos.y, p.SupportPos.z, string.Join(",", p.Currencies),
                string.Join(",", p.BeltItemIds), string.Join(",", db.Crews[p.CrewId].SavedMissions.Select(m => m.MissionIndex + ":" + m.GoodPrefabIndex)));
        }
        string alone = Join(genesis, "carry-alone"), guests = Join(with, "carry-guests");
        Assert(alone == guests && alone.Contains("11,22,33,44") && alone.Contains("30,0"), "alone " + alone + " / with guests " + guests);
    }

    private static void TestCarryoverThreeWorlds(string root)
    {
        var c = CreateCarryWorld();
        Guid owner = c.Owner.PlayerId;
        var world = c.Old;
        for (int round = 1; round <= 3; round++)
        {
            var next = NextCarryGenesis(c.OwnerKey, world);
            var report = HostedGuestCarryover.Apply(next, world, round, owner);
            Assert(report.Vessels == 4, "round " + round + " carries " + report.Vessels + " boats");
            // The checkpoint of the genesis is the only durable form of the carry-over.
            string dir = Path.Combine(root, "carry-round-" + round);
            WorldDatabase loaded;
            using (var writer = new CheckpointWriter(dir))
            {
                writer.AcquireWorldLock();
                writer.CreateFreshDurableCommandLayout(next.RequiredDurableFeatures);
                writer.EnsureTemplate();
                writer.WriteCheckpoint(next, Array.Empty<OperationReceiptRecord>());
                Assert(writer.TryLoadLatestValid(out loaded, out _, out _), "checkpoint loads");
            }
            loaded.RestoreHousesSidecar();
            Assert(HostedGuestCarryover.TryReadMark(loaded, out var mark) && mark.HostCrewMembers.Length == 2, "saved mark");
            using (var wal = new WalJournal(Path.Combine(dir, "wal")))
            {
                wal.OpenAndScan(0, out _);
                JoinCarryOwner(CarryEngine(loaded, wal), loaded, owner);
            }
            RequireNoDanglingReferences(loaded);
            var clone = loaded.Vessels[c.Clone.VesselId];
            var guest = loaded.Vessels[c.FirstBoat.VesselId];
            Assert(clone.CustomName == "boat 1000" && clone.OriginalOwnerPlayerId == owner && guest.CustomName == "boat 1010" && guest.OriginalOwnerPlayerId == c.First.PlayerId,
                "boats in round " + round);
            Assert(loaded.Items.Values.Count(i => i.PrefabIndex == 11 && i.VesselId == clone.VesselId) == 1 &&
                loaded.Items.Values.Count(i => i.PrefabIndex == 40 && i.VesselId == guest.VesselId) == 2, "cargo in round " + round);
            Assert(loaded.Players[c.First.PlayerId].Currencies[0] == 70 && loaded.Items[loaded.Players[c.First.PlayerId].BeltItemIds[1]].PrefabIndex == 8, "guest in round " + round);
            Assert(loaded.Items.Values.Count(i => i.Placement != ItemPlacementKind.Tombstone) == 14, "items in round " + round);
            world = loaded;
        }
    }

    private static void TestCarryoverNothingToDo()
    {
        var c = CreateCarryWorld();
        var db = c.Old;
        foreach (var guest in new[] { c.First, c.Second, c.Solo }) db.Players.Remove(guest.PlayerId);
        c.HostCrew.MemberPlayerIds.RemoveAll(id => id != c.Owner.PlayerId);
        db.Crews.Remove(c.SoloCrew.CrewId);
        foreach (var boat in new[] { c.Clone, c.FirstBoat, c.SoloBoat, c.StoredBoat }) { db.Vessels.Remove(boat.VesselId); db.VesselByBoatIndex.Remove(boat.BoatIndex); }
        foreach (uint id in db.Items.Keys.Where(id => id > 2).ToArray()) db.Items.Remove(id);
        c.Owner.BeltItemIds = new uint[5];
        var fresh = NextCarryGenesis(c.OwnerKey, db);
        string before = CarryBytes(fresh);
        var report = HostedGuestCarryover.Apply(fresh, db, 3, c.Owner.PlayerId);
        Assert(report.Players == 0 && report.Vessels == 0 && report.Items == 0 && report.Told.Count == 0 && fresh.Sidecars.Remove(HostedGuestCarryover.SidecarKey), "nothing carried");
        Assert(CarryBytes(fresh) == before, "only the mark was added");
    }

    private static void TestCarryoverMissionAfterLongWorld(string root)
    {
        var c = CreateCarryWorld();
        c.Solo.CanonicalAcceptRevision = 4990;
        var fresh = NextCarryGenesis(c.OwnerKey, c.Old);
        HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        Assert(c.Old.DomainRevision == 5000 && fresh.DomainRevision < 4990, "fixture revisions");
        using var wal = new WalJournal(Path.Combine(root, "carry-accept"));
        wal.OpenAndScan(0, out _);
        var receipt = CarryEngine(fresh, wal).AcceptCanonicalMission(c.Solo.PlayerId, new CanonicalMissionAcceptRequest
        {
            RequestId = Guid.NewGuid(), CrewId = c.SoloCrew.CrewId, WorldEpoch = fresh.WorldEpoch, JournalRevision = fresh.DomainRevision,
            DockPosition = new Vector3(1f, 2f, 3f), DockRotation = Quaternion.identity,
            Offer = new MissionEntry { OriginPort = 9, DestinationPort = 0, GoodCount = 2, TotalPrice = 180, GoodPrefabIndex = 26,
                DueDay = fresh.GameDay + 5, Distance = 10 },
        }, 1000, out uint[] crates);
        Assert(receipt.Status == (byte)OperationReceiptStatus.Applied && crates.Length == 2, "refused: " + receipt.Status + " " + System.Text.Encoding.UTF8.GetString(receipt.ResultPayload));
    }

    private static void TestCarryoverFullHostCrew(string root)
    {
        var c = CreateCarryWorld();
        for (int i = c.HostCrew.MemberPlayerIds.Count; i < CrewRosterStateMsg.MaxMembers + 1; i++)
        {
            var p = c.Old.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "Guest " + i, "", false, true);
            p.HasCompletedInitialSpawn = true;
            c.Old.Crews.Remove(p.CrewId);
            p.CrewId = c.HostCrew.CrewId;
            c.HostCrew.MemberPlayerIds.Add(p.PlayerId);
        }
        Guid last = c.HostCrew.MemberPlayerIds.Last();
        var fresh = NextCarryGenesis(c.OwnerKey, c.Old);
        HostedGuestCarryover.Apply(fresh, c.Old, 1, c.Owner.PlayerId);
        using var wal = new WalJournal(Path.Combine(root, "carry-full"));
        wal.OpenAndScan(0, out _);
        JoinCarryOwner(CarryEngine(fresh, wal), fresh, c.Owner.PlayerId);
        var crew = fresh.Crews[fresh.Players[c.Owner.PlayerId].CrewId];
        Assert(crew.MemberPlayerIds.Count == CrewRosterStateMsg.MaxMembers && !crew.MemberPlayerIds.Contains(last) &&
            fresh.Crews[fresh.Players[last].CrewId].LeaderPlayerId == last, "the last guest keeps a crew of their own");
    }
}
