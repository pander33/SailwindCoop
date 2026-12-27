using System;
using System.IO;
using System.Linq;
using UnityEngine;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestAdminQuarantineVault(string root)
    {
        Guid actor=Guid.NewGuid(), run=Guid.NewGuid(), spawn=Guid.NewGuid(), hide=Guid.NewGuid(), restore=Guid.NewGuid();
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
            Assert(host.Economy.CommitAdminQuarantine(actor,run,hide,q,181,out var receipt,out bool created,out why)&&created,"quarantine: "+why);
            Assert(db.Items[id].Placement==ItemPlacementKind.Tombstone&&AdminQuarantineVault.Contains(db,id),"missing durable quarantine reservation");
            Assert(host.Economy.CommitAdminQuarantine(actor,run,hide,q,182,out _,out created,out why)&&!created,"retry applied twice");
            Assert(!host.Economy.CommitAdminQuarantine(actor,Guid.NewGuid(),hide,q,183,out _,out _,out _),"foreign run accepted");
            Assert(!AdminQuarantineVault.TryPlan(db,actor,id,false,out _,out _),"already quarantined twice");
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
                it.OwnerPlayerId==actor&&it.ItemRevision==3&&it.LifecycleRevision==3&&it.Health==100&&it.Amount==10,"inexact restart restore");
            Assert(AdminQuarantineVault.TryReceipt(db,restore,out var r)&&r.Restore&&r.Item==id&&r.Origin==spawn,"lost restore origin");
            Assert(AdminSpawnLedger.TryGetProvenance(db,id,out var p)&&p.OperationId==spawn,"lost A2 origin");
            Assert(!AdminQuarantineVault.TryPlan(db,actor,id,true,out _,out _),"repeat restore created a second copy");
        }
    }
}
