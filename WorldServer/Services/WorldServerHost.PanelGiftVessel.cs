#if HEADLESS_SERVER
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Net;
using Row=System.Collections.Generic.Dictionary<string,object>;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private Row PanelGiftCatalog(Row request)
        {
            if(!PanelFields(request,"action","runId")||!PanelGuid(request,"runId",out Guid run)||run!=_panelWorkbenchRun)
                return PanelWorkbenchError("conflict","Refresh the current world workbench.");
            lock(WalTx.SyncRoot)
            {
                if(!PanelWorkbenchAvailable)return PanelWorkbenchError("busy");
                var catalog=AdminGiveVesselCatalog();
                var row=PanelWorkbenchPage(catalog.Select(x=>new Row
                {
                    ["prefabIndex"]=x.PrefabIndex,["label"]=x.Label,["provider"]=x.Provider,
                    ["blockedReason"]=x.BlockedReason,["canGive"]=x.CanGive
                }).ToList(),catalog.Length);
                row["ports"]=Ports.GetAllPorts().Where(p=>Ports.HasSurveyedAnchorage(p.PortIndex)).OrderBy(p=>p.PortIndex)
                    .Select(p=>new Row{["portIndex"]=p.PortIndex,["label"]=RosterText(p.Name,64)}).ToList();
                return row;
            }
        }

        // Stable in the exact world epoch and bound to the local-panel principal,
        // never the game identity or a caller-supplied crew. Old run Apply is
        // rejected by the common dispatcher; only Status can read a retained receipt.
        private Guid PanelGiftKey(Guid run,Guid op)
        {
            using(var h=SHA256.Create())
            {
                byte[] key=h.ComputeHash(Encoding.UTF8.GetBytes("admin-roster-panel-gift-v1/"+Database.WorldId+"/"+
                    Database.WorldEpoch.ToString(CultureInfo.InvariantCulture)+"/"+run.ToString("N")+"/"+op.ToString("N")));
                byte[] id=new byte[16];Array.Copy(key,id,16);return new Guid(id);
            }
        }

        private Row PanelGiftReceipt(Guid run,Guid op)
        {
            string receipt=EconomyEngine.FindAdminReceipt(Database,PanelGiftKey(run,op).ToString("N"));
            if(receipt==null||!receipt.StartsWith("spawn/",StringComparison.Ordinal))return null;
            var row=PanelMutationReply(op,AdminWorkbenchCode.Applied,SpawnReceiptMessage(receipt));
            row["runId"]=run.ToString("N");row["receiptDurability"]="durable";row["action"]="give-boat";
            return row;
        }

        private Row PanelGiftPreviewFacts(Row row,Guid playerId,int prefab,int port,AdminRosterSpawnPrepared plan)
        {
            Database.Players.TryGetValue(playerId,out var p);
            row["action"]="give-boat";
            row["playerId"]=playerId.ToString("N");row["prefabIndex"]=prefab;row["portIndex"]=port;
            Guid crew=plan?.Request?.CrewId??p?.CrewId??Guid.Empty;
            row["crewId"]=crew.ToString("N");row["playerName"]=RosterText(p?.Name??"",64);
            row["crewName"]=RosterText(RosterCrewName(crew),64);
            row["label"]=RosterText(VesselCatalogService.Default.DescribeHull(prefab),64);
            row["portName"]=RosterText(Ports.TryGetPort(port,out var info)?info.Name:"",64);
            row["impact"]=plan?.Preview.Impact??"";
            row["blocked"]=plan?.Preview.Blocked??Array.Empty<string>();
            row["receiptDurability"]="durable";
            return row;
        }

        private Row RunPanelGiftMutation(Row request,bool preview,long now,Guid run,Guid op)
        {
            if(!PanelGuid(request,"playerId",out var player)||!PanelInt(request,"prefabIndex",1,ushort.MaxValue,out int prefab)||
                !PanelInt(request,"portIndex",0,int.MaxValue,out int port))return PanelWorkbenchError("invalid");
            var keys=new[]{"action","runId","operationId","playerId","prefabIndex","portIndex"};
            string fingerprint=null,confirm=null;
            if(!preview)
            {
                keys=keys.Concat(new[]{"fingerprint","confirm"}).ToArray();
                if(!PanelText(request,"fingerprint",out fingerprint)||!PanelText(request,"confirm",out confirm))
                    return PanelWorkbenchError("invalid");
            }
            if(!PanelFields(request,keys))return PanelWorkbenchError("invalid");
            var payload=Encoding.ASCII.GetBytes(player.ToString("N")+"/"+prefab.ToString(CultureInfo.InvariantCulture)+"/"+port.ToString(CultureInfo.InvariantCulture));
            if(_panelWorkbenchOperations.TryGetValue(op,out var existing))
            {
                if(existing.Action!="give-boat"||!existing.Payload.SequenceEqual(payload))
                    return PanelWorkbenchError("conflict","Operation ID already has a different intent.");
                if(!preview&&(fingerprint!=existing.Fingerprint||confirm!=existing.Confirm))
                    return PanelWorkbenchError("conflict","Exact preview and GIVE confirmation are required.");
                if(existing.Terminal!=null)return PanelGiftReceipt(run,op)??new Row(existing.Terminal);
                if(now>=existing.ExpiresAt){existing.PreparedState=null;return PanelWorkbenchError("expired","Preview expired; no boat given.");}
                if(preview)return new Row(existing.Preview);
                if(!PanelWorkbenchAvailable)return PanelWorkbenchError("busy");
                existing.Terminal=PanelMutationReply(op,AdminWorkbenchCode.Unknown,"Outcome unknown; check the same receipt.");
                try
                {
                    AdminRosterResult result;
                    lock(WalTx.SyncRoot)
                        result=AdminRosterApplySpawn(existing.PreparedState as AdminRosterSpawnPrepared);
                    existing.Terminal=PanelMutationReply(op,result.Applied?AdminWorkbenchCode.Applied:AdminWorkbenchCode.Conflict,
                        result.Applied?result.Message:result.Error);
                    existing.Terminal["action"]="give-boat";existing.Terminal["receiptDurability"]="durable";
                }
                catch(Exception){/* an effect may have committed; keep only the technical uncertain receipt */}
                existing.PreparedState=null;
                return PanelGiftReceipt(run,op)??new Row(existing.Terminal);
            }
            if(!preview)return PanelWorkbenchError("unknown","Preview or receipt unavailable. Do not retry an uncertain gift.");
            if(_panelWorkbenchOperations.Count>=PanelWorkbenchMaxOperations)
            {
                if(_panelWorkbenchOperations.Values.Any(x=>x.Terminal==null&&now<x.ExpiresAt))
                    return PanelWorkbenchError("busy","Too many pending previews.");
                _panelWorkbenchRun=Guid.NewGuid();_panelWorkbenchOperations.Clear();
                return PanelWorkbenchError("conflict","Receipt window rotated; refresh.");
            }
            AdminRosterSpawnPrepared prepared;
            lock(WalTx.SyncRoot)
            {
                if(!PanelWorkbenchAvailable)return PanelWorkbenchError("busy");
                // Do not bind a new preview to an already committed operation (e.g.
                // a retained receipt after rotation). Check status, never make a second boat.
                if(PanelGiftReceipt(run,op)!=null)return PanelWorkbenchError("conflict","Operation already used; check its receipt.");
                Database.Players.TryGetValue(player,out var owner);
                prepared=AdminRosterPrepareGive(player,owner?.CrewId??Guid.Empty,prefab,port,PanelGiftKey(run,op));
            }
            bool allowed=prepared.Preview.Blocked.Length==0;
            var reply=PanelGiftPreviewFacts(PanelMutationReply(op,allowed?AdminWorkbenchCode.Prepared:AdminWorkbenchCode.Conflict,
                allowed?prepared.Preview.Impact:prepared.Preview.Blocked[0]),player,prefab,port,prepared);
            if(!allowed)return reply;
            fingerprint=Guid.NewGuid().ToString("N");
            reply["fingerprint"]=fingerprint;reply["confirmText"]="GIVE";reply["expiresInMs"]=PanelWorkbenchPreviewMs;
            _panelWorkbenchOperations.Add(op,new PanelWorkbenchOperation
            {
                Action="give-boat",Payload=payload,Fingerprint=fingerprint,Confirm="GIVE",
                PreparedState=prepared,ExpiresAt=now+PanelWorkbenchPreviewMs,Preview=reply
            });
            return new Row(reply);
        }
    }
}
#endif
