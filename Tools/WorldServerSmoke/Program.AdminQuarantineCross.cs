using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAdminQuarantineDeckAdmin(string root)
    {
        var cfg=new ServerConfig{WorldId="admin-vault-deck",DurableCommandWorld=true,UseRealStarterWorld=false,CrewMode="solo_teams"};
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),new NullTransport(),cfg);
        var db=host.Database;
        var owner=db.GetOrCreatePlayer(Guid.NewGuid(),"Owner","");
        var guest=db.GetOrCreatePlayer(Guid.NewGuid(),"Unrelated owner","");
        var v=db.Vessels.Values.First();
        var other=db.Vessels.Values.First(x=>x!=v);
        v.OwnerCrewId=owner.CrewId;v.OriginalOwnerPlayerId=owner.PlayerId;
        other.OwnerCrewId=guest.CrewId;other.OriginalOwnerPlayerId=guest.PlayerId;
        db.Crews[owner.CrewId].OwnedVesselIds.Add(v.VesselId);
        db.Crews[guest.CrewId].OwnedVesselIds.Add(other.VesselId);
        v.HullDamage=.4f;
        var vgen=v.Generation;var otherGen=other.Generation;
        Guid run=Guid.NewGuid(),actor=owner.PlayerId;
        Assert(host.WriteEmbeddedCheckpoint()!=null,"prepare durable deck fixture");
        host.Checkpoints.FenceOptionalFeature(db,AdminQuarantineVault.Features);
        var e=AdminSpawnCatalog.Build(host.ItemCatalog,db,null,true,false).Single(x=>x.Key=="vanilla:oakum");
        var spawn=new AdminSpawnPlan(e,ItemPlacementKind.VesselDeck,v.VesselId,v.Generation,actor,Guid.Empty,ItemAccessMode.Personal,new[]{new Vector3(1,.3f,1)});
        Assert(host.Economy.CommitAdminSpawnBatch(actor,run,AdminWorkbenchWire.NewOperationId(run),spawn,123,out var batch,out _,out var why),"spawn deck item: "+why);
        uint id=batch.Ids.Single();var before=db.Items[id].Clone();
        bool Hidden() => AdminQuarantineVault.Contains(db,id);
        AdminRosterPrepared Prepare(string action,VesselRecord vessel,int port=-1,Guid crew=default,Guid newOwner=default) =>
            host.AdminRosterPrepare(action,AdminRosterWire.ReadTarget(AdminRosterWire.EncodeTarget(vessel.VesselId,vessel.Generation,port,crew,newOwner,confirmLast:true)),Guid.NewGuid());
        var staleRepair=Prepare("vessels.repair",v);
        Assert(staleRepair.Preview.Blocked.Length==0,"a live deck item alone must not block repair: "+string.Join(",",staleRepair.Preview.Blocked));
        Assert(AdminQuarantineVault.TryPlan(db,actor,id,false,out var q,out why),"deck hide preview: "+why);
        Assert(host.Economy.CommitAdminQuarantine(actor,run,AdminWorkbenchWire.NewOperationId(run),q,124,out _,out _,out why),"hide deck item: "+why);
        bool ClearBlock(AdminRosterPrepared p)=>p.Preview.Blocked.Any(s=>s.Contains("quarantined")&&s.Contains("1")&&s.Contains("Restore"));
        Assert(!host.AdminRosterApply(staleRepair).Applied&&v.Generation==vgen&&Hidden(),"A4 Apply reused pre-hide preview and stranded deck vault");
        Assert(!host.Economy.ResetPlayer(actor,124,out _,out var resetError)&&resetError==AdminQuarantineVault.ResetPlayerBlock&&
            db.Vessels.ContainsKey(v.VesselId)&&db.Players.ContainsKey(actor)&&Hidden(), "economy reset may not delete a vault origin");
        int port=host.Ports.GetAllPorts().First(p=>host.Ports.HasSurveyedAnchorage(p.PortIndex)).PortIndex;
        foreach(var p in new[]{
            Prepare("vessels.repair",v),Prepare("vessels.drain",v),Prepare("vessels.level",v),
            Prepare("vessels.recover",v,port),Prepare("vessels.quarantine",v),Prepare("vessels.trash",v),
            Prepare("vessels.transfer",v,crew:guest.CrewId,newOwner:guest.PlayerId)
        })
        {
            Assert(ClearBlock(p),"active deck vault must give an actionable count in "+p.Action+": "+string.Join(",",p.Preview.Blocked));
            Assert(!host.AdminRosterApply(p).Applied&&v.Generation==vgen&&Hidden(),"blocked hull mutation changed generation");
        }
        // A recovery/removal of the other hull can also increase this hull's
        // generation when its outgoing mooring to that other hull is detached.
        v.Moorings.Add(new MooringLinkDto{IsVesselTarget=true,TargetBoatIndex=other.BoatIndex,IsActive=true,SpringLength=2});
        foreach (var action in new[] { "refloat", "teleport" })
        {
            var request = RescueRequest(other.VesselId, action, new Dictionary<string, object>
                { ["x"] = 100000, ["z"] = 100000 });
            Assert(((string[])host.RunVesselAdmin(request)["blocked"]).Any(s => s.Contains("quarantined")),
                action + " must not detach a quarantined hull's mooring");
        }
        var indirect=Prepare("vessels.recover",other,port);
        Assert(ClearBlock(indirect)&&!host.AdminRosterApply(indirect).Applied&&v.Generation==vgen&&other.Generation==otherGen&&v.Moorings.Count==1,
            "related hull generation and mooring must be preserved while deck item is hidden");
        // A repair does not detach moorings or mutate unrelated generations.
        var unrelated=Prepare("vessels.repair",other);
        Assert(unrelated.Preview.Blocked.Length==0&&host.AdminRosterApply(unrelated).Applied&&other.Generation==otherGen+1&&v.Generation==vgen&&Hidden(),
            "unrelated safe A4 repair while vault is active");
        Assert(AdminQuarantineVault.TryPlan(db,actor,id,true,out q,out why),"deck restore survives unrelated A4 receipt: "+why);
        Assert(host.Economy.CommitAdminQuarantine(actor,run,AdminWorkbenchWire.NewOperationId(run),q,125,out _,out _,out why),"deck restore: "+why);
        Assert(!Hidden()&&db.Items[id].VesselId==v.VesselId&&db.Items[id].ItemRevision==before.ItemRevision+2&&
            db.Items[id].LocalPos==before.LocalPos&&db.Items[id].OwnerPlayerId==actor&&v.Generation==vgen,"exact deck ID restored under original generation");
        Assert(Prepare("vessels.repair",v).Preview.Blocked.Length==0,"hull unblocked after vault restore");
    }

    private static void TestAdminQuarantineReceiptShape(string root)
    {
        var cfg=new ServerConfig{WorldId="admin-vault-receipt",DurableCommandWorld=true,UseRealStarterWorld=false};
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),new NullTransport(),cfg);
        var db=host.Database;Guid actor=Guid.NewGuid(),run=Guid.NewGuid();
        db.GetOrCreatePlayer(actor,"Owner","");
        Assert(host.WriteEmbeddedCheckpoint()!=null,"receipt baseline");
        host.Checkpoints.FenceOptionalFeature(db,AdminQuarantineVault.Features);
        var e=AdminSpawnCatalog.Build(host.ItemCatalog,db,null,true,false).Single(x=>x.Key=="vanilla:oakum");
        var spawn=new AdminSpawnPlan(e,ItemPlacementKind.WorldShore,Guid.Empty,0,actor,Guid.Empty,ItemAccessMode.Personal,new[]{new Vector3(9,1,7)});
        Assert(host.Economy.CommitAdminSpawnBatch(actor,run,AdminWorkbenchWire.NewOperationId(run),spawn,123,out var batch,out _,out var why),"spawn fixture: "+why);
        uint id=batch.Ids.Single();
        const string key="world_admin_receipts";
        const string digest="AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
        string operation=Guid.NewGuid().ToString("N");
        string native=Guid.NewGuid().ToString("N");
        string vessel=Guid.NewGuid().ToString("N");
        string hex=new string('a',64);
        EconomyEngine.RecordAdminReceipt(db,operation,digest);
        EconomyEngine.RecordAdminReceipt(db,native,"spawn/"+hex+"/"+vessel+"/1000");
        byte[] history=db.Sidecars[key];
        Assert(AdminQuarantineVault.TryPlan(db,actor,id,false,out _,out why),"strict canonical mixed A4 receipt history: "+why);
        foreach(var bad in new[]
        {
            Encoding.UTF8.GetBytes(operation+":"+digest),
            Encoding.UTF8.GetBytes(operation+":"+digest+"\n"+operation+":"+digest+"\n"),
            Encoding.UTF8.GetBytes(operation+":item/"+id+"\n"),
            Encoding.UTF8.GetBytes(operation+":spawn/"+hex+"/"+vessel+"/1\n"),
            Encoding.UTF8.GetBytes(Guid.Empty.ToString("N")+":spawn/"+hex+"/"+vessel+"/1000\n"),
            Encoding.UTF8.GetBytes(operation+":spawn/"+hex+"/"+vessel+"/1000/"+id+"\n"),
            Encoding.UTF8.GetBytes("not-a-guid".PadRight(32,'0')+":"+digest+"\n"),
            Encoding.UTF8.GetBytes(operation+":"+digest+"\n\n"),
            new byte[]{255,0,10},new byte[200000]
        })
        {
            db.Sidecars[key]=bad;
            Assert(!AdminQuarantineVault.TryPlan(db,actor,id,false,out _,out _),"malformed known key must fail closed");
        }
        db.Sidecars[key]=history;
        const string forageKey="world_forage_seed_v1";
        Assert(db.Sidecars.TryGetValue(forageKey,out byte[] forageProof) &&
            forageProof.SequenceEqual(new byte[]{1}),"expected the real world forage baseline flag");
        foreach(var malformed in new byte[][]{null,Array.Empty<byte>(),new byte[]{0},new byte[]{2},new byte[]{1,0},BitConverter.GetBytes(id)})
        {
            db.Sidecars[forageKey]=malformed;
            Assert(!AdminQuarantineVault.TryPlan(db,actor,id,false,out _,out _),
                "A malformed forage baseline key is not a trusted no-item-reference sidecar");
            bool refused=false;
            try { WorldServerHost.ProjectForageCooldownsForNativeSave(db,new[]{-999f,-5f}); }
            catch(InvalidDataException){refused=true;}
            Assert(refused,"Malformed world baseline proof cannot clear native cooldowns");
        }
        db.Sidecars[forageKey]=forageProof;
        db.Sidecars[forageKey+".other"]=new byte[]{1};
        Assert(!AdminQuarantineVault.TryPlan(db,actor,id,false,out _,out _),"Similar prefix remains opaque");
        db.Sidecars.Remove(forageKey+".other");
        db.Sidecars["third-party.item.references"]=Encoding.UTF8.GetBytes(operation+":"+digest+"\n");
        Assert(!AdminQuarantineVault.TryPlan(db,actor,id,false,out _,out _),"unknown sidecar remains opaque");
        db.Sidecars.Remove("third-party.item.references");
        Assert(AdminQuarantineVault.TryPlan(db,actor,id,false,out var q,out why),"valid known receipt recovers eligibility");
        Assert(host.Economy.CommitAdminQuarantine(actor,run,AdminWorkbenchWire.NewOperationId(run),q,124,out _,out _,out why),"hide prior to legacy admin: "+why);
        var other=db.Vessels.Values.First();
        string lower="abcdefabcdefabcdefabcdefabcdefab";
        // Legacy public admin RPC uses the original N-format string as its receipt key.
        // Case variants are distinct for that producer, and all-zero N was accepted.
        foreach (string op in new[]{lower.ToUpperInvariant(),lower,Guid.Empty.ToString("N")})
        {
            uint generation=other.Generation;
            var req=new Dictionary<string,object>{["mode"]="preview",["action"]="repair",
                ["id"]=other.VesselId.ToString("N"),["operationId"]=op};
            req["fingerprint"]=host.RunVesselAdmin(req)["fingerprint"];
            req["mode"]="apply";
            Assert(host.RunVesselAdmin(req).ContainsKey("applied")&&other.Generation==generation+1&&
                EconomyEngine.FindAdminReceipt(db,op)!=null,"actual legacy RPC accepted each distinct operation key");
            Assert(AdminQuarantineVault.Contains(db,id),"legacy repair affected hidden reservation");
        }
        Assert(AdminQuarantineVault.TryPlan(db,actor,id,true,out q,out why),"legacy valid uppercase and empty receipt keys must not strand restore: "+why);
        Assert(host.Economy.CommitAdminQuarantine(actor,run,AdminWorkbenchWire.NewOperationId(run),q,125,out _,out _,out why)&&
            !AdminQuarantineVault.Contains(db,id)&&db.Items[id].ItemRevision==3&&db.Items[id].OwnerPlayerId==actor,
            "restore same legacy-compatible vault ID after maintenance: "+why);
    }
}
