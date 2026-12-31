using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using System.Reflection;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunHostCrewTests(string root)
    {
        Test("HostThisGame T02: new and imported crew only after complete owner import", () => HostCrewGenesis(root));
        Test("HostThisGame T02: guest spawn, money, title and replay at every operation", () => HostCrewLedger(root));
        Test("HostThisGame T02: full crew and legacy worlds", () => HostCrewBoundary(root));
        Test("HostThisGame T02: spawn options and owner money menu", () => HostCrewOptionsAndMenu(root));
        Test("HostThisGame: independent guest start (own boat & port) and WAL replay", () => HostCrewIndependentGuestStart(root));
    }

    private static void HostCrewGenesis(string root)
    {
        foreach (bool imported in new[] { false, true })
        {
            var owner = IdentityCrypto.GenerateIdentity();
            var db = WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
            EmbeddedWorldOrigin.RecordNew(db, owner.PlayerId, IdentityCrypto.ToHex(owner.PublicKey));
            var p = db.GetOrCreatePlayerWithOptions(owner.PlayerId, "Owner", "", false, true);
            var team = db.Crews[p.CrewId];
            if (imported)
            {
                db.IsNewWorld = false;
                db.PersistSpawnSidecar();
                VanillaOwnerImport.Capture(db, new PlayerRecord { PlayerId = p.PlayerId },
                    new[] { new MissionEntry { MissionIndex = 0, GoodCount = 8 } });
                team.SavedMissions.Add(new MissionEntry { MissionIndex = 0, GoodCount = 2 });
            }
            using var wal = new WalJournal(Path.Combine(root, "host-genesis-" + imported)); wal.OpenAndScan(0, out _);
            var e = new EconomyEngine(db, wal, new ReceiptCache());
            Assert(!e.EnsureHostCrew(p.PlayerId, 1), "no crew until spawn");
            Assert(e.CompleteInitialPlayerSpawn(p.PlayerId, 0, 0, Guid.Empty, 2, out _, out _, claimPrivateImport: true), "owner spawn");
            if (imported)
            {
                Assert(VanillaOwnerImport.HasPending(db) && !e.EnsureHostCrew(p.PlayerId, 3) && !team.IsExplicitTeam, "wait for remainder");
                Assert(!e.CreateOrRenameCrew(p.PlayerId, "Premature", true, 3, out _) &&
                    !e.SetCrewSharedTreasury(p.PlayerId, team.CrewId, true, true, 3, out _) && !team.UseSharedTreasury,
                    "pending import cannot start the shared wallet prematurely");
                var pendingGuest = db.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "Pending", "", false, true);
                Assert(!e.CompleteInitialPlayerSpawn(pendingGuest.PlayerId, 0, 0, Guid.Empty, 3, out _, out _) &&
                    !pendingGuest.HasCompletedInitialSpawn, "guest can retry after host crew activation");
                e.SyncCrewMissions(p.PlayerId, team.CrewId, Array.Empty<MissionEntry>(), 4);
                Assert(e.TryCompletePendingVanillaOwnerImport(p.PlayerId, 5), "finish import on next join");
                Assert(team.SavedMissions.Single().GoodCount == 8, "imported mission survives team formation");
            }
            Assert(e.EnsureHostCrew(p.PlayerId, 6), "ensure");
            var op = db.LastOperationId;
            Assert(e.EnsureHostCrew(p.PlayerId, 7) && op == db.LastOperationId, "ensure is idempotent");
            if (imported)
            {
                var pendingGuest = db.Players.Values.Single(v => v.PlayerId != p.PlayerId);
                Assert(e.CompleteInitialPlayerSpawn(pendingGuest.PlayerId, 0, 0, Guid.Empty, 8, out var created, out _) &&
                    !created && pendingGuest.CrewId == p.CrewId, "guest retry joins completed crew");
            }
            var mark = HostCrewRecord.Read(db);
            Assert(mark != null && mark.CrewId == team.CrewId && mark.OwnerPlayerId == p.PlayerId && team.IsExplicitTeam &&
                team.JoinPolicy == CrewJoinPolicy.Open &&
                !team.UseSharedTreasury && team.LeaderPlayerId == p.PlayerId && db.Vessels.Values.All(v => !v.PrivateControls), "crew defaults");
        }
    }

    private static void HostCrewLedger(string root)
    {
        var owner = IdentityCrypto.GenerateIdentity();
        var db = WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
        EmbeddedWorldOrigin.RecordNew(db, owner.PlayerId, IdentityCrypto.ToHex(owner.PublicKey));
        var a = db.GetOrCreatePlayerWithOptions(owner.PlayerId, "Owner", "", false, true);
        var b = db.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "Guest", "", false, true);
        var c = db.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "Late", "", false, true);
        var initial = db.CloneSnapshot();
        var prefix = new List<string>();
        // Check all saved world, profile, market and sidecar facts at each record boundary.
        string State(WorldDatabase d) => Convert.ToBase64String(d.SerializeWorldState()) + ":" +
            Convert.ToBase64String(d.SerializeProfiles(Array.Empty<OperationReceiptRecord>())) + ":" +
            Convert.ToBase64String(d.SerializeMarkets()) + ":" + string.Join(";", d.Sidecars.OrderBy(x => x.Key)
                .Select(x => x.Key + "=" + Convert.ToBase64String(x.Value)));
        string path = Path.Combine(root, "host-ledger");
        using (var wal = new WalJournal(path))
        {
            wal.OpenAndScan(0, out _); var e = new EconomyEngine(db, wal, new ReceiptCache());
            void Saved(bool ok) { Assert(ok && db.LastOperationId == (ulong)prefix.Count + 1, "one durable operation"); prefix.Add(State(db)); }
            void Delta(PlayerRecord who, int i, int qty, bool shared) => Saved(e.ApplyWalletDeltaExplicit(who.PlayerId,
                Guid.NewGuid(), i, qty, shared, 200 + prefix.Count, allowDebt: true).Status == (byte)OperationReceiptStatus.Applied);
            void Money(int[] actual, params int[] expected) => Assert(actual.SequenceEqual(expected),
                "wallet [" + string.Join(",", actual) + "] != [" + string.Join(",", expected) + "]");
            Saved(e.CompleteInitialPlayerSpawn(a.PlayerId, 0, 0, Guid.Empty, 10, out _, out _));
            Saved(e.EnsureHostCrew(a.PlayerId, 11)); var crew = db.Crews[a.CrewId]; int boats = db.Vessels.Count;
            Saved(e.CompleteInitialPlayerSpawn(b.PlayerId, 0, 1, Guid.Empty, 12, out var created, out _));
            WorldDatabase.GetRegionStarterSpec(1,out _,out _,out _,out _,out _,out var regionMoney,out _,out _,out _,out _);
            Assert(!created && boats == db.Vessels.Count && b.CrewId == a.CrewId && b.SupportVesselId == Guid.Empty &&
                !e.ClaimStarterBoatLater(b.PlayerId, 1, 13, out _, out _), "dock, no free boat now or later");
            Money(b.Currencies,regionMoney);
            Assert(ItemAccessPolicyEngine.CanUse(b, new ItemRecord { AccessMode=ItemAccessMode.Crew, OwnerCrewId=crew.CrewId }) &&
                ItemAccessPolicyEngine.CanUse(b,new ItemRecord{AccessMode=ItemAccessMode.Public}) &&
                !ItemAccessPolicyEngine.CanUse(b,new ItemRecord{AccessMode=ItemAccessMode.Personal, OwnerPlayerId=a.PlayerId}), "crew/public/personal");
            for (int i=0;i<4;i++){Delta(a,i,1000-a.Currencies[i],false);Delta(b,i,300-b.Currencies[i],false);}
            Saved(e.SetCrewSharedTreasury(a.PlayerId,crew.CrewId,true,false,14,out _));
            Money(crew.Treasury,1000,1000,1000,1000); Money(b.PersonalReserve,300,300,300,300);
            for (int i=0;i<4;i++) Delta(b,i,-400,true);
            Saved(e.SetCrewSharedTreasury(a.PlayerId,crew.CrewId,false,false,15,out _));
            Money(a.Currencies,600,600,600,600); Money(b.Currencies,300,300,300,300);
            for (int i=0;i<4;i++){Delta(a,i,1000+i-a.Currencies[i],false);Delta(b,i,300+i-b.Currencies[i],false);}
            Saved(e.CreditCrewMissionReward(a.PlayerId,0,20,new[]{b.PlayerId},20,out _,out _,out var pooled) && !pooled);
            Money(a.Currencies,1010,1001,1002,1003); Money(b.Currencies,310,301,302,303);
            Saved(e.PurchaseExclusiveHouse(b.PlayerId,202,1,21,out _));
            Saved(e.PurchaseCloneVessel(b.PlayerId,10,WorldDatabase.FirstClonedBoatIndex,1,Vector3.zero,Quaternion.identity,22,out var personalBoat,out _));
            Assert(personalBoat.OriginalOwnerPlayerId == b.PlayerId && db.OwnedHouseOriginalBuyers[202]==b.PlayerId,"personal title");
            // Players are offline in this fixture: toggling still accounts for every member.
            Saved(e.SetCrewSharedTreasury(a.PlayerId,crew.CrewId,true,false,23,out _));
            Money(crew.Treasury,1010,1001,1002,1003); Money(a.Currencies,0,0,0,0); Money(a.PersonalReserve,0,0,0,0);
            Money(b.PersonalReserve,310,301,302,301); Money(b.Currencies,0,0,0,0);
            var vessel=db.Vessels.Values.First(v=>v.OwnerCrewId==crew.CrewId);
            Saved(e.CompleteInitialPlayerSpawn(c.PlayerId,1,2,vessel.VesselId,24,out created,out _));
            WorldDatabase.GetRegionStarterSpec(2,out _,out _,out _,out _,out _,out var lateMoney,out _,out _,out _,out _);
            Assert(!created && c.CrewId==crew.CrewId && c.SupportVesselId==vessel.VesselId,"late aboard");
            Money(c.PersonalReserve,lateMoney); Money(c.Currencies,0,0,0,0);
            const string noMove="The crew uses the owner's wallet. There is nothing to deposit.";
            Assert(!e.DepositReserveToTreasury(b.PlayerId,0,1,25,out _,out var err) && err==noMove &&
              !e.WithdrawFromTreasury(a.PlayerId,0,1,25,out _,out err) && err==noMove &&
              !e.PromoteCrewLeader(a.PlayerId,b.PlayerId,false,25,out _) && !e.SetCrewSharedTreasury(b.PlayerId,crew.CrewId,false,false,25,out _),"refusals");
            Assert(!e.LeaveCrewToSolo(a.PlayerId,a.PlayerId,false,25,out _) && !e.JoinCrew(a.PlayerId,Guid.NewGuid(),25,out _) &&
                !e.ResetPlayer(a.PlayerId,25,out _,out _),"owner stays");
            bool purgeBlocked = false;
            try { e.CommitAdminPlayerPurge(Guid.NewGuid().ToString("N"), "T02", 25, a.PlayerId, null, null, null); }
            catch (InvalidOperationException) { purgeBlocked = true; }
            Assert(purgeBlocked && db.LastOperationId == (ulong)prefix.Count && crew.LeaderPlayerId == a.PlayerId,"owner purge refused without WAL");
            Saved(e.CreditCrewMissionReward(b.PlayerId,0,11,new[]{a.PlayerId},26,out _,out _,out pooled)&&pooled);
            Saved(e.PurchaseExclusiveHouse(b.PlayerId,203,1,27,out _));
            Saved(e.PurchaseCloneVessel(b.PlayerId,10,(ushort)(WorldDatabase.FirstClonedBoatIndex+WorldDatabase.ClonedBoatIndexStride),1,Vector3.zero,Quaternion.identity,28,out var sharedBoat,out _));
            Assert(sharedBoat.OriginalOwnerPlayerId==a.PlayerId && db.OwnedHouseOriginalBuyers[203]==a.PlayerId,"shared title");
            for(int i=0;i<4;i++) Delta(b,i,i==2?-1102:-400,true);
            var copy=db.CloneSnapshot();HostCrewMoney.Settle(copy);
            Assert(!copy.Crews[a.CrewId].UseSharedTreasury && crew.UseSharedTreasury,"snapshot only");
            Money(copy.Players[a.PlayerId].Currencies,621,601,-100,601); Money(a.Currencies,0,0,0,0);
            Money(copy.Players[b.PlayerId].Currencies,310,301,302,301);
            Saved(e.LeaveCrewToSolo(c.PlayerId,c.PlayerId,false,29,out _));Money(c.Currencies,lateMoney);
            Assert(c.CrewId!=crew.CrewId && e.CompleteInitialPlayerSpawn(c.PlayerId,0,0,Guid.Empty,30,out _,out _) && c.CrewId!=crew.CrewId,"no auto rejoin");
            Saved(e.SetCrewSharedTreasury(a.PlayerId,crew.CrewId,false,false,31,out _));
            Money(a.Currencies,621,601,-100,601);Money(b.Currencies,310,301,302,301);Money(crew.Treasury,0,0,0,0);
        }
        using var recovery=new WalJournal(path); recovery.OpenAndScan(0,out var records);
        var r=new EconomyEngine(initial,recovery,new ReceiptCache()); Assert(records.Count==prefix.Count,"record count");
        for(int i=0;i<records.Count;i++){r.ApplyWalReplay(records[i]);Assert(State(initial)==prefix[i],"WAL prefix "+i);}
    }

    private static void HostCrewOptionsAndMenu(string root)
    {
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), UseRealStarterWorld = true };
        using var host = new WorldServerHost(Path.Combine(root, "host-options"), new NullTransport(), cfg);
        var db = host.Database;
        var id = IdentityCrypto.GenerateIdentity();
        EmbeddedWorldOrigin.RecordNew(db, id.PlayerId, IdentityCrypto.ToHex(id.PublicKey));
        var owner = db.GetOrCreatePlayerWithOptions(id.PlayerId, "Owner", "", false, true);
        var guest = db.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "Guest", "", false, true);
        Assert(host.Economy.CompleteInitialPlayerSpawn(owner.PlayerId, 0, 0, Guid.Empty, 1, out _, out _) &&
            host.Economy.EnsureHostCrew(owner.PlayerId, 2), "owner joins");
        var ownVessel = db.Vessels.Values.First(v => v.OwnerCrewId == owner.CrewId);
        var starter = host.Economy.GrantStarterItems(owner.PlayerId, ownVessel.VesselId,
            new[] { new StarterItemTemplate { PrefabIndex = 1, BoatLocalRot = Quaternion.identity, Amount = 1f, Health = 1f } }, 2);
        Assert(starter != null && starter.Single().AccessMode == ItemAccessMode.Crew && starter.Single().OwnerCrewId == owner.CrewId,
            "starter items are available to crew with a personal wallet");
        var bought = new ItemRecord(); host.Economy.AssignPurchase(bought, owner.PlayerId, false);
        Assert(bought.AccessMode == ItemAccessMode.Crew && bought.OwnerCrewId == owner.CrewId,
            "new host crew items and containers default to shared access, independent of wallet mode");
        bought.Placement = ItemPlacementKind.PlayerBelt; bought.HolderPlayerId = owner.PlayerId;
        Assert(WorldServerHost.CanWithdrawBelt(bought, owner.PlayerId, bought.ItemRevision + 1) &&
            !WorldServerHost.CanWithdrawBelt(bought, guest.PlayerId, bought.ItemRevision + 1), "belt stays personal regardless of access mode");
        var other = new VesselRecord { VesselId = Guid.NewGuid(), BoatIndex = 900, OwnerCrewId = Guid.NewGuid() };
        db.Vessels.Add(other.VesselId, other);
        var build = typeof(WorldServerHost).GetMethod("BuildSpawnOptionsMsg", BindingFlags.NonPublic | BindingFlags.Instance);
        var options = (SpawnOptionsMsg)build.Invoke(host, new object[] { guest });
        Assert(options.Options.Count(o => o.Kind == 0) == 3 && options.Options.Where(o => o.Kind == 0)
            .All(o => o.BoatIndex == 0 && o.HullName == "" && o.StarterAmount > 0), "three paid-region docks, no boat");
        Assert(options.Options.Any(o => o.Kind == 1) && options.Options.Where(o => o.Kind == 1)
            .All(o => db.Vessels[o.VesselId].OwnerCrewId == owner.CrewId),
            "only actual host crew vessels offered");
        Assert(!host.Economy.CompleteInitialPlayerSpawn(guest.PlayerId, 1, 0, other.VesselId, 3, out _, out _),
            "unrelated vessel rejected");
        var f = new CrewMenuFixture(CrewMenuFixture.Team());
        f.Menu = new CrewMenu(f, roster => true);
        f.Menu.OpenTeam(); f.Press("Money");
        Assert(f.Find("Deposit") == null && f.Find("Withdraw") == null && f.Text.Contains("Treasury") && f.Text.Contains("reserve"),
            "host owner menu preserves totals but hides both actions");
        f.Menu = new CrewMenu(f, roster => false);
        f.Menu.OpenTeam(); f.Press("Money");
        Assert(f.Find("Deposit") != null && f.Find("Withdraw") != null, "normal crew menus retain both buttons");
    }

    private static void HostCrewBoundary(string root)
    {
        var owner=IdentityCrypto.GenerateIdentity();var db=WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
        var p=db.GetOrCreatePlayerWithOptions(owner.PlayerId,"Owner","",false,true);
        using var wal=new WalJournal(Path.Combine(root,"host-boundary"));wal.OpenAndScan(0,out _);
        var e=new EconomyEngine(db,wal,new ReceiptCache());
        Assert(e.CompleteInitialPlayerSpawn(p.PlayerId,0,0,Guid.Empty,1,out _,out _) && !e.EnsureHostCrew(p.PlayerId,2),"Dedicated untouched");
        EmbeddedWorldOrigin.RecordNew(db,p.PlayerId,IdentityCrypto.ToHex(owner.PublicKey));
        var mark=db.Sidecars["host_crew"];db.Sidecars.Remove("host_crew");
        Assert(!e.EnsureHostCrew(p.PlayerId,3) && !db.Crews[p.CrewId].IsExplicitTeam,"old Embedded untouched");
        db.Sidecars["host_crew"]=mark; Assert(e.EnsureHostCrew(p.PlayerId,4),"new Embedded");
        while(db.Crews[p.CrewId].MemberPlayerIds.Count<CrewRosterStateMsg.MaxMembers)db.Crews[p.CrewId].MemberPlayerIds.Add(Guid.NewGuid());
        var g=db.GetOrCreatePlayerWithOptions(Guid.NewGuid(),"Overflow","",false,true);
        Assert(e.CompleteInitialPlayerSpawn(g.PlayerId,0,0,Guid.Empty,5,out var boat,out _)&&!boat&&g.CrewId!=p.CrewId&&!g.StarterBoatGranted,"a guest beyond a full crew stays solo and may claim a boat");
    }

    private static void HostCrewIndependentGuestStart(string root)
    {
        var cfg = new ServerConfig
        {
            WorldId = Guid.NewGuid().ToString("N"),
            UseRealStarterWorld = true,
            EmbeddedGuestsStartInHostCrew = false,
        };
        string dir = Path.Combine(root, "host-independent-guest");
        Guid ownerPlayerId, guestPlayerId, legacyGuestPlayerId, boardingGuestPlayerId, guestBoatId, legacyBoatId, claimedBoatId;
        WorldDatabase initial;
        using (var host = new WorldServerHost(dir, new NullTransport(), cfg))
        {
            var db = host.Database;
            var ownerId = IdentityCrypto.GenerateIdentity();
            EmbeddedWorldOrigin.RecordNew(db, ownerId.PlayerId, IdentityCrypto.ToHex(ownerId.PublicKey));
            var owner = db.GetOrCreatePlayerWithOptions(ownerId.PlayerId, "Owner", "", false, true);
            var guest = db.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "SoloGuest", "", false, true);
            var legacyGuest = db.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "LegacySoloGuest", "", false, true);
            var boardingGuest = db.GetOrCreatePlayerWithOptions(Guid.NewGuid(), "BoardGuest", "", false, true);
            ownerPlayerId = owner.PlayerId;
            guestPlayerId = guest.PlayerId;
            legacyGuestPlayerId = legacyGuest.PlayerId;
            boardingGuestPlayerId = boardingGuest.PlayerId;
            initial = db.CloneSnapshot();

            Assert(host.Economy.CompleteInitialPlayerSpawn(owner.PlayerId, 0, 0, Guid.Empty, 1, out _, out _),
                "owner spawns first");
            Assert(!host.Economy.CompleteInitialPlayerSpawn(guest.PlayerId, 0, 2, Guid.Empty, 2, out _, out _, autoJoinHostCrew: false),
                "independent guest waits until owner's host crew is initialized");
            Assert(host.Economy.EnsureHostCrew(owner.PlayerId, 2), "owner creates host crew");
            var ownerBoat = db.Vessels.Values.First(v => v.OwnerCrewId == owner.CrewId);

            var build = typeof(WorldServerHost).GetMethod("BuildSpawnOptionsMsg", BindingFlags.NonPublic | BindingFlags.Instance);
            var options = (SpawnOptionsMsg)build.Invoke(host, new object[] { guest });
            var regions = options.Options.Where(o => o.Kind == 0).ToArray();
            Assert(regions.Length == 3 && regions.All(o => o.BoatIndex != 0 && !string.IsNullOrEmpty(o.HullName) &&
                o.StarterAmount > 0 && o.Subtitle.Contains("Cloned")),
                "independent mode offers all three regions with cloned starter boats");
            Assert(!options.Options.Any(o => o.Kind == SpawnOptionDto.KindEmbeddedHost),
                "independent mode never emits forced KindEmbeddedHost");

            // Missing/stored vessel on kind=1 must be rejected without minting a starter boat
            Assert(!host.Economy.CompleteInitialPlayerSpawn(guest.PlayerId, 1, 2, Guid.NewGuid(), 3, out _, out _, autoJoinHostCrew: false),
                "missing vessel on kind=1 is rejected cleanly");

            int boatsBefore = db.Vessels.Count;
            Assert(host.Economy.CompleteInitialPlayerSpawn(guest.PlayerId, 0, 2, Guid.Empty, 3,
                out bool createdBoat, out VesselRecord guestBoat, autoJoinHostCrew: false),
                "independent guest spawns in chosen region (Aestrin)");
            Assert(createdBoat && guestBoat != null && db.Vessels.Count == boatsBefore + 1 && guestBoat.IsDynamicClone,
                "independent guest receives a dynamic clone starter boat, keeping canonical scene indices free for owner");
            Assert(VesselSpawnService.TryGetUnownedStarterShowcasePos(db, 18, out var cog) &&
                guestBoat.RealPos != cog && guestBoat.NeedsInitialDockMooring,
                "independent starter uses another pier berth while the vanilla Cog is for sale");
            Assert(guest.CrewId != owner.CrewId && guest.StarterBoatGranted &&
                guestBoat.OwnerCrewId == guest.CrewId && guestBoat.OriginalOwnerPlayerId == guest.PlayerId,
                "independent guest stays in their own solo crew and owns their starter boat");
            guestBoatId = guestBoat.VesselId;

            // Legacy character import with autoJoinHostCrew = false
            var digest = new byte[32];
            for (int i = 0; i < digest.Length; i++) digest[i] = 0xAA;
            var legacy = new LegacyCharacterImportDto
            {
                ProfileDigest = digest,
                Currencies = new[] { 10, 20, 30, 40 },
                Reputation = new[] { 1, 2, 3, 4 },
                BeltItems = Array.Empty<LegacyBeltItemDto>(),
            };
            Assert(host.Economy.CompleteInitialPlayerSpawn(legacyGuest.PlayerId, 0, 1, Guid.Empty, 4,
                out bool createdLegacyBoat, out VesselRecord legacyBoat, legacyCharacter: legacy, autoJoinHostCrew: false),
                "legacy independent guest spawns in chosen region (Emerald)");
            Assert(createdLegacyBoat && legacyBoat != null && legacyBoat.IsDynamicClone &&
                legacyGuest.CrewId != owner.CrewId && legacyBoat.OwnerCrewId == legacyGuest.CrewId && legacyGuest.Currencies[1] == 20,
                "legacy independent guest stays in their own solo crew with a cloned boat and imported wallet");
            legacyBoatId = legacyBoat.VesselId;

            // Guest boarding owner's boat via kind=1 stays solo and keeps StarterBoatGranted=false, then claims a cloned starter boat later
            Assert(host.Economy.CompleteInitialPlayerSpawn(boardingGuest.PlayerId, 1, 0, ownerBoat.VesselId, 5,
                out bool boardCreated, out VesselRecord boarded, autoJoinHostCrew: false),
                "independent guest can spawn aboard owner's vessel via kind=1");
            Assert(!boardCreated && boarded?.VesselId == ownerBoat.VesselId &&
                boardingGuest.CrewId != owner.CrewId && !boardingGuest.StarterBoatGranted,
                "boarding guest stays in own solo crew and keeps starter boat grant");
            Assert(host.Economy.ClaimStarterBoatLater(boardingGuest.PlayerId, 2, 6, out VesselRecord claimedLater, out _),
                "boarding guest can claim starter boat later");
            Assert(claimedLater != null && claimedLater.IsDynamicClone && claimedLater.OwnerCrewId == boardingGuest.CrewId,
                "ClaimStarterBoatLater in hosted world also allocates a dynamic clone");
            Assert(claimedLater.RealPos != cog && claimedLater.RealPos != guestBoat.RealPos,
                "late clone claim avoids both the Cog showcase and the first guest");
            claimedBoatId = claimedLater.VesselId;
        }

        // WAL replay must preserve solo crews and cloned boats (never retroactively pull them into host crew)
        using var replayWal = new WalJournal(dir);
        replayWal.OpenAndScan(0, out var records);
        Assert(records.Count == 6, "expected 6 WAL records, got " + records.Count);
        var replayed = initial.CloneSnapshot();
        var replayEcon = new EconomyEngine(replayed, replayWal, new ReceiptCache());
        foreach (var rec in records) replayEcon.ApplyWalReplay(rec);
        var replayedOwner = replayed.Players[ownerPlayerId];
        var replayedGuest = replayed.Players[guestPlayerId];
        var replayedLegacy = replayed.Players[legacyGuestPlayerId];
        var replayedBoard = replayed.Players[boardingGuestPlayerId];
        Assert(replayedGuest.CrewId != replayedOwner.CrewId && replayedGuest.StarterBoatGranted &&
            replayed.Vessels.TryGetValue(guestBoatId, out var rGuestBoat) && rGuestBoat.IsDynamicClone && rGuestBoat.OwnerCrewId == replayedGuest.CrewId,
            "WAL replay keeps independent guest in their own solo crew with their cloned boat");
        Assert(replayedLegacy.CrewId != replayedOwner.CrewId && replayedLegacy.StarterBoatGranted &&
            replayed.Vessels.TryGetValue(legacyBoatId, out var rLegacyBoat) && rLegacyBoat.IsDynamicClone && rLegacyBoat.OwnerCrewId == replayedLegacy.CrewId,
            "WAL replay keeps legacy independent guest in their own solo crew with their cloned boat");
        Assert(replayedBoard.CrewId != replayedOwner.CrewId && replayedBoard.StarterBoatGranted &&
            replayed.Vessels.TryGetValue(claimedBoatId, out var rClaimedBoat) && rClaimedBoat.IsDynamicClone && rClaimedBoat.OwnerCrewId == replayedBoard.CrewId,
            "WAL replay keeps boarding guest's later claimed boat in their own solo crew");

        // OwnerExportView excludes independent guest boats so Save and stop leaves them in HostLeftBehind
        var exportView = OwnerExportView.Create(replayed, ownerPlayerId);
        Assert(exportView.LeftVessels.Contains(guestBoatId) && exportView.LeftVessels.Contains(legacyBoatId) &&
            exportView.LeftVessels.Contains(claimedBoatId),
            "Save and stop leaves all independent guest boats in HostLeftBehind");
    }
}
