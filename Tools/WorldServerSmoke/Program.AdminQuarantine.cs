using System;
using System.IO;
using System.Linq;
using UnityEngine;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{

    private static void TestAdminQuarantineLive(string root)
    {
        var cfg=new ServerConfig{WorldId="admin-quarantine-live",DurableCommandWorld=true,UseRealStarterWorld=false};
        var identity=IdentityCrypto.GenerateIdentity();var actorId=identity.PlayerId;
        var pos=EconomyEngine.MerchantAnchor(0);var qpos=pos+new Vector3(1,.3f,1);
        var run=Guid.NewGuid();var spawn=Guid.NewGuid();uint id;
        string world=Path.Combine(root,cfg.WorldId);
        using(var setup=new WorldServerHost(world,new NullTransport(),cfg)){
            var db=setup.Database;var player=db.GetOrCreatePlayer(actorId,"Tester","");
            player.HasCompletedInitialSpawn=true;player.SupportPos=pos;
            var e=AdminSpawnCatalog.Build(setup.ItemCatalog,db,null,true,false).Single(x=>x.Key=="vanilla:oakum");
            var plan=new AdminSpawnPlan(e,ItemPlacementKind.WorldShore,Guid.Empty,0,actorId,Guid.Empty,ItemAccessMode.Personal,new[]{qpos});
            Assert(setup.WriteEmbeddedCheckpoint()!=null,"write synthetic rollback point");
            setup.Checkpoints.FenceOptionalFeature(db,AdminQuarantineVault.Features);
            Assert(setup.Economy.CommitAdminSpawnBatch(actorId,run,spawn,plan,123,out var batch,out _,out var why),"spawn "+why);
            id=batch.Ids.Single();
            Assert(AdminQuarantineVault.TryPlan(db,actorId,id,false,out var q,out why),"seed hide "+why);
            Assert(setup.Economy.CommitAdminQuarantine(actorId,run,AdminWorkbenchWire.NewOperationId(run),q,124,out _,out _,out why),"hide "+why);
            setup.SimulateCrashDispose();
        }
        cfg.AdminWorkbenchTesterIds.Add(actorId.ToString("N"));
        var transport=new ModApiSmokeTransport();using var host=new WorldServerHost(world,transport,cfg);
        var db2=host.Database;
        var old=IdentityCrypto.GenerateIdentity();AuthenticateModClient(host,transport,211,old,"old",Array.Empty<ModRegistrationRecord>(),out var oldRejected,coreFeatures:HelloExtClientFeatures.CargoStorageAge,
            configureSignedHello:(hello,offer)=>{Assert(offer.AdminQuarantineV1&&offer.AdminWorkbenchV1&&offer.StampedBoatState,"combined capability omitted");hello.AdminWorkbenchV1=true;});
        Assert(oldRejected&&!host.SessionsByIdInternal.ContainsKey(211),"old client entered an active vault");
        var net=AuthenticateModClient(host,transport,212,identity,"Tester",Array.Empty<ModRegistrationRecord>(),out var bad,coreFeatures:HelloExtClientFeatures.CargoStorageAge,
            configureSignedHello:(hello,offer)=>{hello.AdminWorkbenchV1=true;hello.AdminQuarantineV1=offer.AdminQuarantineV1;});
        Assert(!bad,"qualified client rejected: "+transport.Disconnects.LastOrDefault().Detail);
        var actor=host.Sessions.ByNetId[net];actor.SupportsDedicatedCaulk=true;
        Assert(actor.AdminProjectionSession>0&&actor.SupportsAdminQuarantine,"no projection epoch");
        var boot=JoinBootstrapCodec.Decode(db2.BuildJoinBootstrapRaw(actorId,0,false,false,adminProjection:true));
        var marker=boot.Items.Single(x=>x.ItemId==id);
        Assert(marker.Placement==ItemPlacementKind.Tombstone&&marker.TombstoneReason==AdminQuarantineVault.Hidden&&marker.PrefabIndex==0&&
            marker.OwnerPlayerId==Guid.Empty,"late join projected item contents instead of private floor");
        Assert(!JoinBootstrapCodec.Decode(db2.BuildJoinBootstrapRaw(actorId,0)).Items.Any(x=>x.ItemId==id),"legacy bootstrap leaked placeholder");
        db2.Players[actorId].HasCompletedInitialSpawn=true;db2.Players[actorId].SupportPos=pos;
        SendModWireMsg(host,212,new PlayerStateMsg{NetId=net,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity});
        host.Tick(host.ClockMs+500L);
        transport.Sent.Clear();
        var discover=new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=AdminWorkbenchPhase.Discover};
        SendModWireMsg(host,212,AdminWorkbenchWire.PackRequest(discover));
        var env=transport.Sent.Select(x=>x.Msg).OfType<WorldAdminEnvelopeMsg>().Single(m=>m.SubType==AdminWorkbenchWire.ReplySubtype);
        Assert(AdminWorkbenchWire.TryReadReply(env,out var grant)&&grant.Actions.Contains(AdminQuarantineWire.Inspect)&&
            !grant.Actions.Contains(AdminQuarantineWire.Hide)&&!grant.Actions.Contains(AdminQuarantineWire.Restore),"active vault granted write permission outside LAB");
        AdminWorkbenchRequest Req(bool restore){
            var i=db2.Items[id];
            return new AdminWorkbenchRequest{ActionId=restore?AdminQuarantineWire.Restore:AdminQuarantineWire.Hide,
                RunId=run,OperationId=AdminWorkbenchWire.NewOperationId(run),Payload=AdminQuarantineWire.TargetBytes(new AdminQuarantineWire.Target(id,i.ItemRevision,i.LifecycleRevision,restore))};
        }
        // A server->client lifecycle notification is not an alternate client mutation route.
        transport.Sent.Clear();SendModWireMsg(host,212,AdminQuarantineWire.Project(id,3,false));
        Assert(AdminQuarantineVault.Contains(db2,id)&&!transport.Sent.Any(p=>p.Msg is WorldAdminEnvelopeMsg m&&m.SubType==AdminQuarantineWire.ProjectionSubtype),
            "client presentation packet reached canonical mutation or relay");
        var r=Req(true);var ready=host.PrepareAdminQuarantine(actor,r);
        Assert(ready.Reply.Code==AdminWorkbenchCode.Prepared,"restore preview: "+ready.Reply.Message+" / "+string.Join(",",db2.Sidecars.Keys));
        transport.Sent.Clear();
        var result=host.ApplyAdminQuarantine(actor,r,ready.State);
        Assert(result.Code==AdminWorkbenchCode.Applied,"live restore: "+result.Message);
        var packets=transport.Sent.Where(x=>x.SessionId==212).Select(x=>x.Msg).ToList();
        int opened=packets.FindIndex(m=>m is WorldAdminEnvelopeMsg env&&AdminQuarantineWire.ReadProjection(env,out var t)&&!t.Hidden&&t.Id==id&&t.Revision==3);
        int body=packets.FindIndex(m=>m is SpawnObjectMsg obj&&obj.InstanceId==id&&obj.IsBaselineItem&&obj.Revision==3);
        Assert(opened>=0&&body>opened,"missing release then authoritative baseline");
        transport.Sent.Clear();Assert(host.StatusAdminQuarantine(actor,r).Code==AdminWorkbenchCode.Applied&&transport.Sent.Count==0,"receipt check republished body");
        var next=Req(false);var preview=host.PrepareAdminQuarantine(actor,next);Assert(preview.Reply.Code==AdminWorkbenchCode.Prepared,"second hide "+preview.Reply.Message);
        actor.SupportsAdminQuarantine=false;Assert(host.ApplyAdminQuarantine(actor,next,preview.State).Code==AdminWorkbenchCode.Conflict&&
            db2.Items[id].Placement==ItemPlacementKind.WorldShore&&transport.Sent.Count==0,"negotiation lost before commit");
        actor.SupportsAdminQuarantine=true;
        actor.PendingCaulkOperation=42;actor.PendingCaulkTarget=new CaulkIntent(db2.WorldEpoch,1,1,1,1,1,(int)id,db2.Items[id].PrefabIndex);
        Assert(host.ApplyAdminQuarantine(actor,next,preview.State).Code==AdminWorkbenchCode.Conflict&&
            db2.Items[id].Placement==ItemPlacementKind.WorldShore&&transport.Sent.Count==0,"quarantined oakum with unresolved native action");
        actor.PendingCaulkOperation=0;actor.PendingCaulkTarget=default;
        Assert(host.ApplyAdminQuarantine(actor,next,preview.State).Code==AdminWorkbenchCode.Applied,"second hide");
        Assert(transport.Sent.Any(p=>p.Msg is WorldAdminEnvelopeMsg env&&AdminQuarantineWire.ReadProjection(env,out var t)&&t.Hidden&&t.Revision==4),"no live revisioned hide");
        var barrier=host.PrepareAdminQuarantine(actor,Req(true)).Reply;
        Assert(barrier.Code==AdminWorkbenchCode.Conflict&&barrier.Message.Contains("rejoin")&&!barrier.Message.Contains("restart"),
            "restore barrier must advise reconnect on this running one-launch LAB without suggesting a server restart");
        ulong epoch=actor.AdminProjectionSession;
        host.OnPeerDisconnected(212,"reconnect fixture");
        net=AuthenticateModClient(host,transport,213,identity,"Tester",Array.Empty<ModRegistrationRecord>(),out bad,
            coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(hello,offer)=>{hello.AdminWorkbenchV1=true;hello.AdminQuarantineV1=offer.AdminQuarantineV1;});
        Assert(!bad,"same-run reconnect failed");
        actor=host.Sessions.ByNetId[net];actor.SupportsDedicatedCaulk=true;
        Assert(actor.AdminProjectionSession>epoch,"reused old projection epoch");
        db2.Players[actorId].HasCompletedInitialSpawn=true;db2.Players[actorId].SupportPos=pos;
        SendModWireMsg(host,213,new PlayerStateMsg{NetId=net,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity});
        host.Tick(host.ClockMs+500L);
        var again=Req(true);preview=host.PrepareAdminQuarantine(actor,again);
        Assert(preview.Reply.Code==AdminWorkbenchCode.Prepared,"new epoch restore: "+preview.Reply.Message);
        Assert(host.ApplyAdminQuarantine(actor,again,preview.State).Code==AdminWorkbenchCode.Applied&&db2.Items[id].ItemRevision==5&&
            db2.Items[id].Placement==ItemPlacementKind.WorldShore,"same running server did not restore old identity after all clients rejoined");
    }

    private static void TestAdminQuarantineUi()
    {
        var g=new AdminQuarantineReceiptGate();Guid old=Guid.NewGuid(),now=Guid.NewGuid(),op=AdminWorkbenchWire.NewOperationId(old);
        var t=new AdminQuarantineWire.Target(12,9,3,false);
        Assert(g.Submit(old,op,AdminQuarantineWire.Hide,t)&&g.Unresolved,"submitted receipt lost");
        var reply=new AdminWorkbenchReply(AdminWorkbenchCode.Unknown){ActionId=AdminQuarantineWire.Hide,RunId=now,OperationId=op};
        g.Observe(AdminWorkbenchPhase.Status,reply);g.DismissAfterInspection(13);
        Assert(g.Unresolved&&!g.Submit(now,Guid.NewGuid(),AdminQuarantineWire.Restore,new AdminQuarantineWire.Target(12,10,4,true)),"unknown ACK allowed second mutation");
        reply.Code=AdminWorkbenchCode.Applied;reply.Payload=AdminQuarantineWire.TargetBytes(new AdminQuarantineWire.Target(12,10,4,true));
        reply.ActionId=AdminQuarantineWire.Restore;g.Observe(AdminWorkbenchPhase.Status,reply);Assert(g.Unresolved,"wrong action resolved operation");
        reply.ActionId=AdminQuarantineWire.Hide;g.Observe(AdminWorkbenchPhase.Apply,reply);Assert(g.Unresolved,"wrong run apply resolved operation");
        g.Observe(AdminWorkbenchPhase.Status,reply);Assert(!g.Unresolved,"durable status from old run did not resolve");
    }

    private static void TestAdminQuarantineFullPack(string root)
    {
        Guid actor=Guid.NewGuid(),run=Guid.NewGuid(),spawn=Guid.NewGuid(),op=AdminWorkbenchWire.NewOperationId(run);
        uint id=0;
        // Test the generic storage format on an unmarked synthetic fixture only: A5 separately refuses exporting a certified LAB.
        var f=new M5OwnedPackFixture(root,pending:false,beforeStop:host=>{
            var db=host.Database;var p=db.GetOrCreatePlayer(actor,"LAB fixture","");p.HasCompletedInitialSpawn=true;
            var pos=EconomyEngine.MerchantAnchor(0);
            var e=AdminSpawnCatalog.Build(host.ItemCatalog,db,null,true,false).Single(x=>x.Key=="vanilla:oakum");
            var plan=new AdminSpawnPlan(e,ItemPlacementKind.WorldShore,Guid.Empty,0,actor,Guid.Empty,ItemAccessMode.Personal,new[]{pos});
            host.Checkpoints.FenceOptionalFeature(db,AdminQuarantineVault.Features);
            Assert(host.Economy.CommitAdminSpawnBatch(actor,run,spawn,plan,123,out var batch,out _,out var why),"full pack fixture spawn "+why);
            id=batch.Ids.Single();
            Assert(AdminQuarantineVault.TryPlan(db,actor,id,false,out var q,out why),"full pack preview "+why+" / "+string.Join(",",db.Sidecars.Keys));
            Assert(host.Economy.CommitAdminQuarantine(actor,run,op,q,125,out _,out _,out why),"pack hide "+why);
        });
        string stage=M5EmptyPackStage(f.Root,"vault-full-copy");string target=Path.Combine(Path.GetDirectoryName(stage),"vault-dedicated");
        using(var pack=StoppedWorldPackPreparation.CreateVerifiedStage(f.Source,stage,target,StoppedWorldPackPreparation.TargetShell.Dedicated,f.Fingerprint,f.OwnerKey)){
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(stage,out var db,out _,out var m)&&m.DurableFingerprint()==f.Fingerprint,"staged cut mismatch");
            AdminQuarantineVault.Validate(db);
            Assert(db.Sidecars.TryGetValue("world_forage_seed_v1",out var forageProof) &&
                WorldServerHost.IsForageSeedMetadata("world_forage_seed_v1",forageProof),
                "Full WorldPack preserves the exact world forage baseline proof");
            Assert(AdminQuarantineVault.Contains(db,id)&&AdminQuarantineVault.TryReceipt(db,op,out var r)&&r.Actor==actor&&r.Origin==spawn&&
                r.Plan.Source.PrefabIndex==NativeCaulkCatalog.OakumPrefab&&r.Plan.Source.Health==0f&&r.Plan.Source.Amount==200f&&r.Plan.Source.OwnerPlayerId==actor,
                "full WorldPack lost canonical vault image or receipt");
        }
    }

    private static void TestAdminQuarantineVault(string root)
    {
        Guid actor=Guid.NewGuid(), run=Guid.NewGuid(), spawn=Guid.NewGuid(), hide=AdminWorkbenchWire.NewOperationId(run), restore=AdminWorkbenchWire.NewOperationId(run);
        var cfg=new ServerConfig{WorldId="admin-quarantine-facts",DurableCommandWorld=true,UseRealStarterWorld=false};
        string path=Path.Combine(root,cfg.WorldId);uint id; Vector3 pos=new Vector3(50,1,100);
        using(var host=new WorldServerHost(path,new NullTransport(),cfg))
        {
            var db=host.Database;
            db.Players[actor]=new PlayerRecord{PlayerId=actor,HasCompletedInitialSpawn=true};
            Assert(host.WriteEmbeddedCheckpoint()!=null,"quarantine baseline");
            var e=AdminSpawnCatalog.Build(host.ItemCatalog,db,null,true,false).Single(x=>x.Key=="vanilla:oakum");
            var plan=new AdminSpawnPlan(e,ItemPlacementKind.WorldShore,Guid.Empty,0,actor,Guid.Empty,ItemAccessMode.Personal,new[]{pos});
            host.Checkpoints.FenceOptionalFeature(db,DurableWorldFeatures.AdminWorkbenchV1);
            Assert(host.Economy.CommitAdminSpawnBatch(actor,run,spawn,plan,123,out var batch,out _,out _),"spawn fixture");
            host.Checkpoints.FenceOptionalFeature(db,DurableWorldFeatures.AdminQuarantineV1);
            id=batch.Ids.Single();
            var it=db.Items[id];var old=it.Clone();
            it.NativeConsumeRevision=it.ItemRevision;Assert(!AdminQuarantineVault.TryPlan(db,actor,id,false,out _,out _),"runtime-only native scalar fence accepted");it.NativeConsumeRevision=0;
            it.UnpaidPurchase=true;Assert(!AdminQuarantineVault.TryPlan(db,actor,id,false,out _,out _),"pending purchase accepted");it.UnpaidPurchase=false;
            it.BeforeSale=old.Clone();Assert(!AdminQuarantineVault.TryPlan(db,actor,id,false,out _,out _),"pending paid sale accepted");it.BeforeSale=null;
            Assert(!AdminQuarantineVault.TryPlan(db,Guid.NewGuid(),id,false,out _,out _),"foreign origin accepted");
            Assert(!AdminQuarantineVault.TryPlan(db,actor,id+1,false,out _,out _),"unknown ID accepted");
            db.Players[actor].BeltItemIds[1]=id;
            Assert(!AdminQuarantineVault.TryPlan(db,actor,id,false,out _,out _),"belt reference accepted");
            db.Players[actor].BeltItemIds[1]=0;
            db.Items[id+1]=new ItemRecord{ItemId=id+1,Placement=ItemPlacementKind.Container,ParentItemId=id};
            Assert(!AdminQuarantineVault.TryPlan(db,actor,id,false,out _,out _),"child dependency accepted");
            db.Items.Remove(id+1);
            db.Sidecars["test.opaque"]=new byte[]{7};
            Assert(!AdminQuarantineVault.TryPlan(db,actor,id,false,out _,out _),"opaque sidecar accepted");
            db.Sidecars.Remove("test.opaque");
            Assert(AdminQuarantineVault.TryPlan(db,actor,id,false,out var q,out var why),"preview: "+why+" keys="+string.Join(",", db.Sidecars.Keys));
            it.Health-=1;
            Assert(!host.Economy.CommitAdminQuarantine(actor,run,hide,q,180,out _,out _,out _),"same-revision changed payload accepted");
            it.Health=old.Health;
            it.LastTickUtcMs++;
            Assert(host.Economy.CommitAdminQuarantine(actor,run,hide,q,181,out var receipt,out bool created,out why)&&created,"quarantine: "+why);
            Assert(db.Items[id].Placement==ItemPlacementKind.Tombstone&&AdminQuarantineVault.Contains(db,id),"missing durable quarantine reservation");
            Assert(host.Economy.CommitAdminQuarantine(actor,run,hide,q,182,out _,out created,out why)&&!created,"retry applied twice");
            Assert(!host.Economy.CommitAdminQuarantine(actor,Guid.NewGuid(),hide,q,183,out _,out _,out _),"foreign run accepted");
            Assert(!AdminQuarantineVault.TryPlan(db,actor,id,false,out _,out _),"already quarantined twice");
            bool blocked=false;try{OwnerExportView.Create(db,actor);}catch(InvalidDataException){blocked=true;}
            Assert(blocked&&AdminQuarantineVault.Contains(db,id),"Solo export discarded vault");
            host.SimulateCrashDispose();
        }
        using(var host=new WorldServerHost(path,new NullTransport(),cfg))
        {
            var db=host.Database;
            Assert(AdminQuarantineVault.TryReceipt(db,hide,out var hr)&&hr.Actor==actor&&hr.Item==id,"lost hide receipt");
            Assert(AdminQuarantineVault.TryPlan(db,actor,id,true,out var q,out var why),"restart restore preview: "+why);
            host.Wal.AfterFrameFlushForTest=()=>throw new IOException("injected termination after durable restore");
            ExpectWalFence(()=>host.Economy.CommitAdminQuarantine(actor,run,restore,q,185,out _,out _,out _));
            Assert(AdminQuarantineVault.Contains(db,id)&&!AdminQuarantineVault.TryReceipt(db,restore,out _),"publish-before-flush");
            host.SimulateCrashDispose();
        }
        using(var host=new WorldServerHost(path,new NullTransport(),cfg))
        {
            var db=host.Database;var it=db.Items[id];
            Assert(!AdminQuarantineVault.Contains(db,id)&&it.Placement==ItemPlacementKind.WorldShore&&it.LocalPos==pos&&
                it.OwnerPlayerId==actor&&it.ItemRevision==3&&it.LifecycleRevision==3&&it.Health==0f&&it.Amount==200f,"inexact restart restore");
            Assert(AdminQuarantineVault.TryReceipt(db,restore,out var r)&&r.Restore&&r.Item==id&&r.Origin==spawn,"lost restore origin");
            Assert(AdminSpawnLedger.TryGetProvenance(db,id,out var p)&&p.OperationId==spawn,"lost A2 origin");
            Assert(!AdminQuarantineVault.TryPlan(db,actor,id,true,out _,out _),"repeat restore created a second copy");
        }
    }
}
