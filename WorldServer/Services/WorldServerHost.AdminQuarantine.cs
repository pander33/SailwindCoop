using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private ulong _adminProjectionCounter;
        // An unstamped Despawn/sale may have been queued on the old connection.
        // Never revive an ID while a pre-quarantine connection remains in this run.
        private readonly Dictionary<uint,ulong> _adminHiddenThrough=new Dictionary<uint,ulong>();
        private sealed class AdminVaultPreview
        {
            internal AdminQuarantineVault.Plan Plan;
            internal uint Bubble,Epoch;
            internal EditorSurfaceWitness Witness;
        }
        partial void RegisterAdminQuarantine(AdminWorkbenchRegistry registry)
        {
            registry.AddRead(AdminQuarantineWire.Inspect, InspectAdminItem);
            registry.AddWrite(AdminQuarantineWire.Hide,true,PrepareAdminQuarantine,ApplyAdminQuarantine,StatusAdminQuarantine,AdminWorkbenchRole.Tester);
            registry.AddWrite(AdminQuarantineWire.Restore,true,PrepareAdminQuarantine,ApplyAdminQuarantine,StatusAdminQuarantine,AdminWorkbenchRole.Tester);
        }
        private void RegisterQuarantinePeer(WorldClientSession s)
        {
            if(s.SupportsAdminQuarantine&&s.AdminProjectionSession==0) s.AdminProjectionSession=checked(++_adminProjectionCounter);
        }
        private AdminWorkbenchReply InspectAdminItem(WorldClientSession actor,AdminWorkbenchRequest req)
        {
            if(!AdminQuarantineWire.ReadTarget(req.Payload,out var target)||target.Revision!=0||target.Life!=0||target.Hidden)
                return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"Enter an exact item ID.");
            lock(WalTx.SyncRoot){
                if(target.Id==0){
                    string last=string.Join(", ",AdminSpawnLedger.Read(Database).Where(x=>x.Actor==actor.PlayerId)
                        .SelectMany(x=>x.Ids).Reverse().Take(8).Select(x=>x.ToString()).ToArray());
                    string active=string.Join(", ",AdminQuarantineVault.Read(Database).Active.Values.Where(x=>x.Actor==actor.PlayerId)
                        .OrderBy(x=>x.Item).Take(8).Select(x=>x.Item.ToString()).ToArray());
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Ok,"Your recent test IDs: "+(last==""?"none":last)+
                        "\nIn your vault: "+(active==""?"none":active)+".");
                }
                if(!Database.Items.TryGetValue(target.Id,out var i)||i==null||!AdminSpawnLedger.TryGetProvenance(Database,target.Id,out var origin)||
                    origin.Actor!=actor.PlayerId)return new AdminWorkbenchReply(AdminWorkbenchCode.Unsupported,"No matching test item for this identity in this LAB.",
                        AdminQuarantineWire.TargetBytes(new AdminQuarantineWire.Target(target.Id,0,0,false)));
                bool hidden=AdminQuarantineVault.Contains(Database,target.Id);
                var value=new AdminQuarantineWire.Target(target.Id,i.ItemRevision,i.LifecycleRevision,hidden);
                bool ok=AdminQuarantineVault.TryPlan(Database,actor.PlayerId,target.Id,hidden,out var plan,out var why);
                string desc=ok?QuarantineSummary(plan):why;
                return new AdminWorkbenchReply(ok?AdminWorkbenchCode.Ok:AdminWorkbenchCode.Conflict,
                    "Item #"+target.Id+" | "+ItemCatalog.DescribeItem(i.PrefabIndex)+"\n"+desc,AdminQuarantineWire.TargetBytes(value));
            }
        }
        private bool EligibleQuarantineScope(WorldClientSession actor,AdminQuarantineVault.Plan plan,out string error)
        {
            error="All clients must be playing and support the LAB vault projection. Finish joins or update clients.";
            if(_sessionsById.Count==0||_sessionsById.Values.Any(s=>s.Stage!=PeerJoinStage.Playing||!s.SupportsAdminQuarantine||
                s.AdminProjectionSession==0)||!actor.SupportsAdminQuarantine)return false;
            if(plan.Restore&&_adminHiddenThrough.TryGetValue(plan.Item,out var floor)&&
                _sessionsById.Values.Any(s=>s.AdminProjectionSession<=floor)){
                error="Keep this LAB running. Everyone connected when the item was quarantined must leave or rejoin before you restore it.";return false;
            }
            error="An active mission, credit, plugin or unresolved item dependency blocks this target.";
            if(_liveMissionCargoItemIds.Contains(plan.Item)||Economy.IsBoundFreightItem(plan.Source)||
                Economy.IsCargoCreditCollateral(plan.Item)||IsDeckAuthorityPending(itemId:plan.Item)||
                ModCompat?.HasKnownQuarantinePins()!=true||ModApi?.HasOpaqueQuarantineRefs==true||ModCompat?.TryGetCompatItemDetails(plan.Item,out _,out _)==true)return false;
            // The vault archives a canonical row, not a held caulking reply or the leader's partial chart seed.
            // Revalidate at Apply as those can start after preview without advancing an item's durable revision.
            error="Finish the pending native action or chart synchronization before changing this item.";
            if(_caulkStacks.ContainsKey(plan.Item)||_sessionsById.Values.Any(s=>s.PendingCaulkOperation!=0&&s.PendingCaulkTarget.Item==(int)plan.Item)||
                _oversizedCharts.ContainsKey(plan.Item)||_deckSeeds.Values.Any(x=>x.Header.Item==plan.Item&&x.Until>CurrentLogicMs()))return false;
            var expected=CurrentAdminSpawnCatalog(actor).Where(e=>e.Provider=="vanilla"&&e.NativeId==plan.Source.PrefabIndex&&e.CanSpawn).Take(2).ToArray();
            if(expected.Length!=1){error="The original native item adapter is not qualified for every connected client.";return false;}
            if(!TryAdminSpawnAnchor(actor,out _,out var vessel,out var anchor,out error))return false;
            if((vessel?.VesselId??Guid.Empty)!=plan.Source.VesselId||plan.Source.VesselId!=Guid.Empty&&vessel.Generation!=plan.Generation||
                (anchor-plan.Source.LocalPos).sqrMagnitude>16f*16f){
                error="Stand within 16 m of the original position, on the same shore or deck generation.";return false;
            }
            return true;
        }
        private static string QuarantineSummary(AdminQuarantineVault.Plan p)
        {
            var s=p.Source;var pos=s.LocalPos;
            return (p.Restore?"Restore":"Quarantine")+" #"+p.Item+" | rev "+s.ItemRevision+" / life "+s.LifecycleRevision+
                " | "+s.AccessMode+"\n"+(s.VesselId==Guid.Empty?"Shore":("Vessel "+s.VesselId.ToString("N").Substring(0,8)+" g"+p.Generation))+
                " ("+pos.x.ToString("0.0")+", "+pos.y.ToString("0.0")+", "+pos.z.ToString("0.0")+")"+
                (p.Restore?"\nSame ID, owner and item. Check the original surface.":"\nReversible. Rejoin before restore. No purge.");
        }
        internal AdminWorkbenchPrepared PrepareAdminQuarantine(WorldClientSession actor,AdminWorkbenchRequest req)
        {
            bool restore=req.ActionId==AdminQuarantineWire.Restore;
            if(!AdminQuarantineWire.ReadTarget(req.Payload,out var t)||t.Id==0||t.Revision==0||t.Life==0||restore!=t.Hidden)
                return RejectSpawn(AdminWorkbenchCode.Invalid,"Inspect the exact target and its revision first.");
            lock(WalTx.SyncRoot){
                if(AdminQuarantineVault.TryReceipt(Database,req.OperationId,out _)||AdminSpawnLedger.TryGet(Database,req.OperationId,out _))
                    return RejectSpawn(AdminWorkbenchCode.Conflict,"Operation already used. Check its receipt.");
                if(!AdminQuarantineVault.TryPlan(Database,actor.PlayerId,t.Id,restore,out var p,out var e)||
                    !EligibleQuarantineScope(actor,p,out e))return RejectSpawn(AdminWorkbenchCode.Conflict,e);
                var row=Database.Items[t.Id];
                if(row.ItemRevision!=t.Revision||row.LifecycleRevision!=t.Life)return RejectSpawn(AdminWorkbenchCode.Conflict,"Target changed since inspection.");
                return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,QuarantineSummary(p),req.Payload),
                    new AdminVaultPreview{Plan=p,Bubble=actor.Routing.BubbleId,Epoch=actor.Routing.BubbleEpoch});
            }
        }
        internal AdminWorkbenchReply ApplyAdminQuarantine(WorldClientSession actor,AdminWorkbenchRequest req,object state)
        {
            Scheduler.AssertServerThread(nameof(ApplyAdminQuarantine));
            if(!(state is AdminVaultPreview preview))return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"Missing quarantine preview.");
            lock(WalTx.SyncRoot){
                string expected=preview.Witness!=null?AdminObjectEditWire.Move:preview.Plan?.Restore==true?AdminQuarantineWire.Restore:AdminQuarantineWire.Hide;
                if(req.ActionId!=expected)return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Preview action changed.");
                if(AdminQuarantineVault.TryReceipt(Database,req.OperationId,out var prior))return QuarantineReceipt(actor,req,prior);
                // The editor witness owns the only archived-plan reference in a moved preview.
                // A normal tick can release that state even when the AWB preview is never used.
                var p=preview.Witness!=null?preview.Witness.Plan:preview.Plan;
                if(p==null)return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Surface challenge expired. Preview again.");
                if(actor.Routing.BubbleId!=preview.Bubble||actor.Routing.BubbleEpoch!=preview.Epoch)
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Simulation scope changed. Inspect again.");
                if(!EligibleQuarantineScope(actor,p,out var e))return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,e);
                if(p.Reposition&&(!EligibleEditorDestination(actor,p,out e)||!ConsumeEditorSurface(actor,preview,req)))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,string.IsNullOrEmpty(e)?"A fresh one-use native surface witness is required.":e);
                AdminQuarantineVault.Plan live;
                if((p.Reposition ? !AdminQuarantineVault.TryMovePlan(Database,actor.PlayerId,p.Item,p.Destination,p.DestinationRot,out live,out e)
                    : !AdminQuarantineVault.TryPlan(Database,actor.PlayerId,p.Item,p.Restore,out live,out e))||!AdminQuarantineVault.Same(live,p))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,string.IsNullOrEmpty(e)?"Target changed. Inspect again.":e);
                if(!Wal.CanWriteDurableFeature(AdminQuarantineVault.Features))
                    Checkpoints.FenceOptionalFeature(Database,AdminQuarantineVault.Features);
                if(!Economy.CommitAdminQuarantine(actor.PlayerId,req.RunId,req.OperationId,p,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    out var receipt,out bool committed,out e))return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,e);
                if(committed){
                    if(!p.Restore)_adminHiddenThrough[p.Item]=_adminProjectionCounter;
                    else _adminHiddenThrough.Remove(p.Item);
                    var msg=AdminQuarantineWire.Project(p.Item,p.Floor,!p.Restore);
                    foreach(var s in _sessionsById.Values.ToArray())
                        _transport.SendToPeer(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,msg);
                    if(p.Restore){
                        var it=Database.Items[p.Item];Database.Vessels.TryGetValue(it.VesselId,out var v);
                        var snap=BuildDirectItemSpawnMsg(it,v);snap.Tick=Database.ServerTick;
                        PublishScopedPluginItemSpawn(it,v,snap);
                    }
                }
                return QuarantineReceipt(actor,req,receipt);
            }
        }
        internal AdminWorkbenchReply StatusAdminQuarantine(WorldClientSession actor,AdminWorkbenchRequest req)
        {
            lock(WalTx.SyncRoot)return AdminQuarantineVault.TryReceipt(Database,req.OperationId,out var r)?QuarantineReceipt(actor,req,r):
                new AdminWorkbenchReply(AdminWorkbenchCode.Unknown,"No durable receipt for this operation. Inspect before doing anything else.");
        }
        private static AdminWorkbenchReply QuarantineReceipt(WorldClientSession actor,AdminWorkbenchRequest req,AdminQuarantineVault.Receipt r)
        {
            if(r.Actor!=actor.PlayerId||r.Run!=req.RunId||req.ActionId!=(r.Plan.Reposition?AdminObjectEditWire.Move:r.Restore?AdminQuarantineWire.Restore:AdminQuarantineWire.Hide))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Receipt identity or action mismatch.");
            return new AdminWorkbenchReply(AdminWorkbenchCode.Applied,(r.Restore?"Restored":"Quarantined")+" #"+r.Item+
                " | rev "+r.Plan.Floor+". Durable receipt; inspect the world to verify projection.",
                AdminQuarantineWire.TargetBytes(new AdminQuarantineWire.Target(r.Item,r.Plan.Floor,
                    r.Plan.Source.LifecycleRevision+(r.Restore?2u:1u),!r.Restore)));
        }
    }
}
