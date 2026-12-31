using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAdminWorkbenchPlayersVessels(string root)
    {
        string world = Path.Combine(root, "admin-workbench-roster");
        var cfg = new ServerConfig { WorldId = "admin-roster", Port = 0, CrewMode = "solo_teams" };
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            // Name search is also a substring search over GUIDs. Fixed IDs
            // keep the "Bea" test independent of accidental hexadecimal bea.
            var owner = host.Database.GetOrCreatePlayer(Guid.ParseExact("11111111111111111111111111111111", "N"), "Ada", "");
            var guest = host.Database.GetOrCreatePlayer(Guid.ParseExact("22222222222222222222222222222222", "N"), "Bea", "");
            var vessel = host.Database.Vessels.Values.First();
            vessel.OwnerCrewId = owner.CrewId;
            vessel.OriginalOwnerPlayerId = owner.PlayerId;
            vessel.HullDamage = 0.6f;
            vessel.WaterLevel = 0.3f;

            var page = host.AdminRosterPlayers(AdminRosterWire.ReadQuery(AdminRosterWire.EncodeQuery(0, 1, "Bea")));
            Assert(page.Total == 1 && page.Rows.Length == 1 && page.Rows[0].Id == guest.PlayerId &&
                !page.Rows[0].Online, "A4 stable player list filters records, offline marked separately");
            Assert(AdminRosterWire.ReadPlayers(AdminRosterWire.WritePlayers(page)).Rows[0].Id == guest.PlayerId,
                "A4 player page round trip preserves identity");
            var exact = host.AdminRosterPlayers(AdminRosterWire.ReadQuery(AdminRosterWire.EncodeQuery(0, 1, guest.PlayerId.ToString("N"))));
            Assert(exact.Total == 1 && exact.Rows.Length == 1 && exact.Rows[0].Id == guest.PlayerId,
                "A4 full player GUID lookup independently preserves exact identity");
            var boats = host.AdminRosterVessels(AdminRosterWire.ReadQuery(AdminRosterWire.EncodeQuery(0, 1, vessel.VesselId.ToString("N"))));
            Assert(boats.Total == 1 && boats.Rows[0].Id == vessel.VesselId &&
                boats.Rows[0].Generation == vessel.Generation && boats.Rows[0].OwnerId == owner.PlayerId,
                "A4 vessel card exact identity, ownership and generation");
            Assert(AdminRosterWire.ReadVessels(AdminRosterWire.WriteVessels(boats)).Rows[0].Id == vessel.VesselId,
                "A4 vessel page round trip");
            bool rejected = false;
            try { AdminRosterWire.ReadQuery(AdminRosterWire.EncodeQuery(0, 10, "") .Concat(new byte[] { 1 }).ToArray()); }
            catch (InvalidDataException) { rejected = true; }
            Assert(rejected, "A4 trailing payload bytes rejected");

            var target = AdminRosterWire.ReadTarget(AdminRosterWire.EncodeTarget(vessel.VesselId, vessel.Generation, reason: "testing"));
            Guid op = Guid.NewGuid();
            var preview = host.AdminRosterPrepare("vessels.repair", target, op);
            Assert(preview.Preview.Blocked.Length == 0 && vessel.HullDamage == 0.6f,
                "A4 repair preview is read only");
            vessel.Generation++;
            Assert(!host.AdminRosterApply(preview).Applied && vessel.HullDamage == 0.6f,
                "A4 changed vessel generation invalidates preview");
            target.Generation = vessel.Generation;
            preview = host.AdminRosterPrepare("vessels.repair", target, op);
            Assert(host.AdminRosterApply(preview).Applied && vessel.HullDamage == 0 && vessel.WaterLevel == 0.3f,
                "A4 repair uses existing domain transaction and preserves water");
            Assert(EconomyEngine.FindAdminReceipt(host.Database, op.ToString("N")) != null,
                "A4 repair receipt durable through existing WAL");
            // Preview includes offline support references; stale support cannot be evacuated.
            guest.SupportKind=SupportAnchorKind.Vessel;
            guest.SupportVesselId=vessel.VesselId;guest.SupportBoatIndex=vessel.BoatIndex;
            var hidden=host.AdminRosterPrepare("vessels.quarantine",
                AdminRosterWire.ReadTarget(AdminRosterWire.EncodeTarget(vessel.VesselId,vessel.Generation,confirmLast:true)),Guid.NewGuid());
            Assert(hidden.Preview.Impact.Contains("Offline anchors: 1"),"A4 quarantine reports offline anchors in preview");
            var evacuate=host.AdminRosterPrepare("players.evacuate",
                AdminRosterWire.ReadTarget(AdminRosterWire.EncodeTarget(guest.PlayerId,port:0)),Guid.NewGuid());
            Assert(evacuate.Preview.Blocked.Length==0,"A4 offline player evacuation preview");
            guest.SupportBoatIndex++;
            Assert(!host.AdminRosterApply(evacuate).Applied && guest.SupportKind==SupportAnchorKind.Vessel,
                "A4 changed support invalidates evacuation before mutation");
            // Authorization still belongs to A0; A4 separately blocks owner and operator targets.
            host.EmbeddedOwnerPlayerId=owner.PlayerId;
            var protectedPlayer=AdminRosterWire.ReadTarget(AdminRosterWire.EncodeTarget(owner.PlayerId));
            Assert(host.AdminRosterPrepare("players.ban",protectedPlayer,Guid.NewGuid()).Preview.Blocked.Length!=0,
                "A4 refuses moderation of Embedded owner");
            var inactivePlayer=AdminRosterWire.ReadTarget(AdminRosterWire.EncodeTarget(guest.PlayerId));
            var ban=host.AdminRosterPrepare("players.ban",inactivePlayer,Guid.NewGuid());
            Assert(ban.Preview.Blocked.Length==0 && !host.Identity.IsBanned(guest.PlayerId),"A4 ban preview is read only");
            Assert(host.AdminRosterApply(ban).Applied && host.Identity.IsBanned(guest.PlayerId),"A4 exact GUID ban uses identity transaction");
            Assert(!host.AdminRosterApply(ban).Applied,"A4 stale moderation intent does not mutate again");
            var unban=host.AdminRosterPrepare("players.unban",inactivePlayer,Guid.NewGuid());
            Assert(host.AdminRosterApply(unban).Applied && !host.Identity.IsBanned(guest.PlayerId),"A4 exact GUID unban");
            var unknown = host.AdminRosterPrepare("vessels.purge", target, Guid.NewGuid());
            Assert(unknown.Preview.Blocked.Length != 0, "A4 hard purge is never an online operation");
        }
        TestAdminWorkbenchNativeSpawn(root);
    }
    private static void TestAdminWorkbenchNativeSpawn(string root)
    {
        string world=Path.Combine(root,"admin-workbench-spawn");
        var cfg=new ServerConfig{WorldId=Guid.NewGuid().ToString("N"), Port=0, CrewMode="solo_teams"};
        int expectedCount; Guid spawnOp=Guid.NewGuid();
        var host=new WorldServerHost(world,new NullTransport(),cfg,prelockedCheckpoints:null,standardStandaloneWorlds:true);
        try
        {
            var owner=host.Database.GetOrCreatePlayer(Guid.NewGuid(),"Spawn owner","");
            // Spawn is exact native only, and the same operation returns a retained receipt.
            int surveyed = host.Ports.GetAllPorts().First(p=>host.Ports.HasSurveyedAnchorage(p.PortIndex)).PortIndex;
            var spawnRequest = new AdminNativeVesselSpawn
            {
                PrefabIndex=10, TemplateSceneIndex=10, GameBuild="1.0.7", AssemblyHash=SailwindBuildProfile.Assembly107,
                CrewId=owner.CrewId, OwnerId=owner.PlayerId, PortIndex=surveyed
            };

            var spawnedPreview=host.AdminRosterPrepareSpawn(spawnRequest,spawnOp);
            Assert(spawnedPreview.Preview.Blocked.Length==0,"A4 native spawn has surveyed berth and exact mapped proof");
            var large=AdminNativeVesselSpawnWire.Decode(AdminNativeVesselSpawnWire.Encode(spawnRequest));
            large.PrefabIndex=large.TemplateSceneIndex=70;
            large.PortIndex=18;
            var jong=host.AdminRosterPrepareSpawn(large,Guid.NewGuid());
            Assert(jong.Preview.Blocked.Length==0 && VesselSpawnService.TryGetUnownedStarterShowcasePos(host.Database,18,out var cog) &&
                (jong.Plan.RealPos-cog).sqrMagnitude>=28f*28f,"admin Jong spawn clears unowned Cog at Siren Song");
            var display=VesselSpawnService.GetRegionStarterBerths(2)[0].BoatPos;
            host.Ports.RegisterCustomAnchorage(18,new VesselSpawnService.AnchorageSpec(
                display-Vector3.right*37.1f,Vector3.right,Vector3.forward,-.6f,Quaternion.identity,1,28,1.1f,36));
            Assert(host.AdminRosterPrepareSpawn(large,Guid.NewGuid()).Preview.Blocked.Length!=0,
                "admin spawn rejects a full grid when the fixed fallback is the unowned display hull");
            var denied=AdminNativeVesselSpawnWire.Decode(AdminNativeVesselSpawnWire.Encode(spawnRequest));
            denied.TemplateSceneIndex=20;
            Assert(host.AdminRosterPrepareSpawn(denied,Guid.NewGuid()).Preview.Blocked.Length!=0,"A4 different template refused");
            int before=host.Database.Vessels.Count;
            var spawned=host.AdminRosterApplySpawn(spawnedPreview);
            Assert(spawned.Applied && host.Database.Vessels.Count==before+1,"A4 spawn commits one clone");
            Assert(host.AdminRosterApplySpawn(spawnedPreview).Applied && host.Database.Vessels.Count==before+1,"A4 spawn replay no duplicate");
            Assert(EconomyEngine.FindAdminReceipt(host.Database,spawnOp.ToString("N"))!=null,"A4 spawn stored receipt");
            Assert((host.Database.RequiredDurableFeatures & DurableWorldFeatures.AdminWorkbenchV1)!=0,"A4 marker prevents downgrade before WAL mutation");
            expectedCount=host.Database.Vessels.Count;
        }
        finally { host.SimulateCrashDispose(); }
        using(var reopened=new WorldServerHost(world,new NullTransport(),cfg,prelockedCheckpoints:null,standardStandaloneWorlds:true))
        {
            Assert(reopened.ReplayedWalRecords>=1 && reopened.Database.Vessels.Count==expectedCount &&
                EconomyEngine.FindAdminReceipt(reopened.Database,spawnOp.ToString("N"))!=null,
                "A4 WAL crash replay restores exactly one spawned vessel and receipt");
        }
    }
    private static void TestAdminWorkbenchNativeSpawnWorldPack(string root)
    {
        Guid op=Guid.NewGuid(),actor=Guid.NewGuid();
        var fixture=new M5OwnedPackFixture(root,pending:false,beforeStop:host=>
        {
            var owner=host.Database.GetOrCreatePlayer(actor,"Pack boat owner","");
            int port=host.Ports.GetAllPorts().First(p=>host.Ports.HasSurveyedAnchorage(p.PortIndex)).PortIndex;
            var req=new AdminNativeVesselSpawn{PrefabIndex=10,TemplateSceneIndex=10,GameBuild="1.0.7",
                AssemblyHash=SailwindBuildProfile.Assembly107,CrewId=owner.CrewId,OwnerId=actor,PortIndex=port};
            Assert(host.AdminRosterApplySpawn(host.AdminRosterPrepareSpawn(req,op)).Applied,"A4 pack seed has a committed on-disk admin vessel receipt");
        });
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(fixture.Source,out var original,out _,out _),"A4 original pack checkpoint");
        string receipt=EconomyEngine.FindAdminReceipt(original,op.ToString("N"));
        Assert(receipt!=null && receipt.StartsWith("spawn/"),"A4 receipt includes output identity");
        Guid created=Guid.Parse(receipt.Split('/')[2]);
        string stage=M5EmptyPackStage(fixture.Root,"admin-vessel-dedicated");
        string target=Path.Combine(Path.GetDirectoryName(stage),"admin-vessel-target");
        using(var transfer=StoppedWorldPackPreparation.CreateVerifiedStage(fixture.Source,stage,target,
            StoppedWorldPackPreparation.TargetShell.Dedicated,fixture.Fingerprint,fixture.OwnerKey))transfer.ConfirmPreparation(transfer.Preview);
        string returned=M5EmptyPackStage(fixture.Root,"admin-vessel-embedded");
        string returnTarget=Path.Combine(Path.GetDirectoryName(returned),fixture.WorldId.ToString("N"));
        using(var transfer=StoppedWorldPackPreparation.CreateVerifiedStage(stage,returned,returnTarget,
            StoppedWorldPackPreparation.TargetShell.Embedded,fixture.Fingerprint,fixture.OwnerKey))transfer.ConfirmPreparation(transfer.Preview);
        foreach(string copy in new[]{stage,returned})
        {
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(copy,out var result,out _,out _) &&
                (result.RequiredDurableFeatures & DurableWorldFeatures.AdminWorkbenchV1)!=0 &&
                EconomyEngine.FindAdminReceipt(result,op.ToString("N"))==receipt &&
                result.Vessels.TryGetValue(created,out var vessel) && vessel.OriginalOwnerPlayerId==actor,
                "A4 full WorldPack retains actual vessel and precise receipt in both directions");
        }
        string json=Path.Combine(fixture.Root,"admin-vessel-lossy.json");
        Refused(()=>SailwindCoop.Server.PortableWorldTransferCli.WriteWorldOnly(fixture.Source,json,
            ServerConfig.ReadRequiredPrimaryConfig(Path.Combine(fixture.Source,"server.config.json"),true,out _)),
            "A4 portable JSON must reject lossy admin receipt export");
        Assert(!File.Exists(json),"A4 portable refusal before output publication");
    }
    private static void TestAdminRosterPendingTradeAndFallback(string root)
    {
        string world=Path.Combine(root,"admin-roster-pending-trade");
        var cfg=new ServerConfig{WorldId="admin-roster-pending-trade",Port=0,CrewMode="solo_teams"};
        Guid vesselId=Guid.Empty,foreignOwner=Guid.Empty,op=Guid.NewGuid();
        const uint itemId=9001;
        var host=new WorldServerHost(world,new NullTransport(),cfg);
        try
        {
            var owner=host.Database.GetOrCreatePlayer(Guid.NewGuid(),"Owner","");
            var guest=host.Database.GetOrCreatePlayer(Guid.NewGuid(),"Foreign owner","");
            foreignOwner=guest.PlayerId;
            var vessel=host.Database.Vessels.Values.First();
            vesselId=vessel.VesselId; vessel.OwnerCrewId=owner.CrewId; vessel.OriginalOwnerPlayerId=owner.PlayerId;
            var target=AdminRosterWire.ReadTarget(AdminRosterWire.EncodeTarget(vesselId,vessel.Generation,confirmLast:true));
            // An unrelated shore trade must not freeze vessel admin tools.
            host.Database.Items[8999]=new ItemRecord{ItemId=8999,PrefabIndex=1,Placement=ItemPlacementKind.Tombstone,
                BeforeSale=new ItemRecord{ItemId=8999,PrefabIndex=1,Placement=ItemPlacementKind.WorldShore}};
            var clean=host.AdminRosterPrepare("vessels.quarantine",target,op);
            Assert(clean.Preview.Blocked.Length==0,"A4 clean hull may be quarantined");
            host.Database.Items[8998]=new ItemRecord{ItemId=8998,PrefabIndex=1,Placement=ItemPlacementKind.VesselDeck,VesselId=vesselId,
                UnpaidPurchase=true,OwnerPlayerId=owner.PlayerId};
            Assert(host.AdminRosterPrepare("vessels.quarantine",target,Guid.NewGuid()).Preview.Blocked.Contains("pending_trade"),
                "A4 unpaid optimistic deck item is blocked before it can disappear from committed baseline");
            host.Database.Items.Remove(8998);
            // The unpaid parent is on shore; its committed child falls back onto the target hull.
            host.Database.Items[8997]=new ItemRecord{ItemId=8997,PrefabIndex=1,Placement=ItemPlacementKind.WorldShore,UnpaidPurchase=true};
            host.Database.Items[8996]=new ItemRecord{ItemId=8996,PrefabIndex=1,Placement=ItemPlacementKind.Container,ParentItemId=8997,
                LastConfirmedKind=SupportAnchorKind.Vessel,LastConfirmedVesselId=vesselId,LastConfirmedPos=new Vector3(1,1,1)};
            Assert(host.AdminRosterPrepare("vessels.quarantine",target,Guid.NewGuid()).Preview.Blocked.Contains("pending_trade"),
                "A4 committed child released by omitted unpaid parent reaches target hull");
            host.Database.Items.Remove(8997);host.Database.Items.Remove(8996);
            var foreign=new ItemRecord{ItemId=itemId,PrefabIndex=1,Placement=ItemPlacementKind.VesselDeck,VesselId=vesselId,
                OwnerPlayerId=foreignOwner,AccessMode=ItemAccessMode.Personal,LastConfirmedKind=SupportAnchorKind.Vessel,
                LastConfirmedVesselId=vesselId,LastConfirmedPos=new Vector3(1,1,1)};
            // Protocol 152's optimistic sale hides this row in the live collection but not in a checkpoint.
            host.Database.Items[itemId]=new ItemRecord{ItemId=itemId,PrefabIndex=1,Placement=ItemPlacementKind.Tombstone,
                BeforeSale=foreign,OwnerPlayerId=foreignOwner};
            host.Database.NextItemId=itemId+1;
            host.ExecuteAdminCommand("save");
            var checkpoint=host.Checkpoints.CurrentGeneration; ulong watermark=host.Database.LastOperationId;
            var raced=host.AdminRosterPrepare("vessels.quarantine",target,Guid.NewGuid());
            Assert(raced.Preview.Blocked.Length!=0,"A4 pending sale is visible as a blocker even when live tombstone looks empty");
            Assert(!host.AdminRosterApply(clean).Applied && vessel.StorageKind==0 &&
                host.Checkpoints.CurrentGeneration==checkpoint && host.Database.LastOperationId==watermark,
                "A4 stale clean preview cannot hide a checkpoint-restored foreign item or publish WAL/checkpoint");
            Assert(EconomyEngine.FindAdminReceipt(host.Database,op.ToString("N"))==null,"A4 refusal has no receipt");
        }
        finally {host.SimulateCrashDispose();}
        using(var reopen=new WorldServerHost(world,new NullTransport(),cfg))
        {
            Assert(reopen.Database.Vessels[vesselId].StorageKind==0 && reopen.Database.Items[itemId].Placement==ItemPlacementKind.VesselDeck &&
                reopen.Database.Items[itemId].OwnerPlayerId==foreignOwner && reopen.Database.Items[itemId].VesselId==vesselId,
                "A4 crash reopening restores foreign item on still-active hull");
        }

        string transferWorld=Path.Combine(root,"admin-roster-fallback");
        using(var h=new WorldServerHost(transferWorld,new NullTransport(),new ServerConfig{WorldId="admin-roster-fallback",Port=0,CrewMode="solo_teams"}))
        {
            var db=h.Database;
            var owner=db.GetOrCreatePlayer(Guid.NewGuid(),"Origin","");
            var recipient=db.GetOrCreatePlayer(Guid.NewGuid(),"Recipient","");
            var v=db.Vessels.Values.First();
            v.OwnerCrewId=owner.CrewId;v.OriginalOwnerPlayerId=owner.PlayerId;
            owner.SupportKind=SupportAnchorKind.Vessel;owner.SupportVesselId=v.VesselId;owner.SupportBoatIndex=v.BoatIndex;
            db.Crews[owner.CrewId].OwnedVesselIds.Add(v.VesselId);
            var fallback=new VesselRecord{VesselId=Guid.NewGuid(),BoatIndex=1000,PrefabIndex=10,OwnerCrewId=owner.CrewId,RealPos=new Vector3(70,0,70)};
            db.Vessels[fallback.VesselId]=fallback;db.VesselByBoatIndex[fallback.BoatIndex]=fallback.VesselId;
            db.Crews[owner.CrewId].OwnedVesselIds.Add(fallback.VesselId);
            var t=AdminRosterWire.ReadTarget(AdminRosterWire.EncodeTarget(v.VesselId,v.Generation,crewId:recipient.CrewId));
            var preview=h.AdminRosterPrepare("vessels.transfer",t,Guid.NewGuid());
            Assert(preview.Preview.Blocked.Length==0 && preview.Preview.Impact.Contains(recipient.PlayerId.ToString("N")) &&
                preview.Preview.Impact.Contains(fallback.VesselId.ToString("N")),
                "A4 transfer preview discloses actual resolved owner and exact fallback vessel");
            fallback.IsStored=true;
            Assert(!h.AdminRosterApply(preview).Applied && v.OwnerCrewId==owner.CrewId &&
                owner.SupportVesselId==v.VesselId,"A4 fallback transition invalidates transfer before displacement");
        }
        string lampWorld=Path.Combine(root,"admin-roster-native-lamp-fence");
        using(var seed=new CheckpointWriter(lampWorld))
        {
            seed.AcquireWorldLock(); seed.CreateFreshDurableCommandLayout(DurableWorldFeatures.NativeLampSocketsV1);
            seed.EnsureTemplate();
            var db=WorldDatabase.CreateDefault("admin-roster-native-lamp-fence");
            db.InitializeDurableCommandWorld(DurableWorldFeatures.NativeLampSocketsV1);
            seed.WriteAdminBaseline(db.CloneSnapshot(),Array.Empty<OperationReceiptRecord>());
        }
        using(var lamp=new WorldServerHost(lampWorld,new NullTransport(),
            new ServerConfig{WorldId="admin-roster-native-lamp-fence",RequireScopedAuthorityV1=true,DurableCommandWorld=true,Port=0},
            prelockedCheckpoints:null,qualifyNativeLampLayoutForTests:true))
        {
            var boat=lamp.Database.AddStarterVessel(10,new Vector3(20,0,20));
            var target=AdminRosterWire.ReadTarget(AdminRosterWire.EncodeTarget(boat.VesselId,boat.Generation));
            ulong watermark=lamp.Database.LastOperationId;var generation=lamp.Checkpoints.CurrentGeneration;
            var preview=lamp.AdminRosterPrepare("vessels.repair",target,Guid.NewGuid());
            Assert(preview.Preview.Blocked.Any(b=>b.Contains("native lamp socket")) && !lamp.AdminRosterApply(preview).Applied &&
                lamp.Database.LastOperationId==watermark && lamp.Checkpoints.CurrentGeneration==generation,
                "A4 legacy mutation unavailable in native-layout world at preview, not after confirmation");
        }
    }
}
