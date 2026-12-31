using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    internal sealed class AdminRosterSpawnPrepared
    {
        internal AdminRosterPreview Preview=new AdminRosterPreview();
        internal Guid Operation;
        internal string Fingerprint;
        internal AdminNativeVesselSpawn Request;
        internal VesselSpawnPlan Plan;
        internal bool IsGift;
    }

    public sealed partial class WorldServerHost
    {
        private bool TryRosterSpawnPlan(AdminNativeVesselSpawn d,out VesselSpawnPlan plan,out string error,bool gift=false)
        {
            plan=default;error="";
            if(RequiresStorageRecovery || IsDraining)
            {error="world unavailable";return false;}
            if(!Database.IsDurableCommandWorld || (Database.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1)!=0 || !Wal.CanWriteDurableCommands)
            {error="durable admin storage is unavailable";return false;}
            // The requester attests the exact live registry scene and observed stock module; the
            // server independently allows only canonical native sale/starter definitions.
            // No modded hull is admitted by number, name, or a world catalog override.
            if(gift)
            {
                error=GiftHullBlocker(d.PrefabIndex);
                if(error.Length!=0)return false;
            }
            if(!gift&&(d.GameBuild!="1.0.7" || !string.Equals(d.AssemblyHash,SailwindBuildProfile.Assembly107,StringComparison.OrdinalIgnoreCase) ||
                d.TemplateSceneIndex!=d.PrefabIndex) || !AdminNativeVesselSpawnWire.NativeHullIds.Contains(d.PrefabIndex) ||
                !VesselCatalogService.Default.TryGetVessel(d.PrefabIndex,out var stock) ||
                !VesselCatalog.TryGetVessel(d.PrefabIndex,out var live) || !stock.Equals(live) ||
                !VesselCatalog.CanBuyShipSceneIndex((ushort)d.PrefabIndex))
            {error="native template or server hull catalog is not qualified";return false;}
            if(d.OwnerId==Guid.Empty || d.CrewId==Guid.Empty || !Database.Players.TryGetValue(d.OwnerId,out var owner) ||
                owner.CrewId!=d.CrewId || !Database.Crews.TryGetValue(d.CrewId,out var crew) || !crew.MemberPlayerIds.Contains(d.OwnerId))
            {error="owner/crew not found or changed";return false;}
            Vector3? showcase=VesselSpawnService.TryGetUnownedStarterShowcasePos(Database,d.PortIndex,out var stockPos)
                ? (Vector3?)stockPos : null;
            if((gift&&!Ports.TryGetPort(d.PortIndex,out _))||!Ports.HasSurveyedAnchorage(d.PortIndex) ||
                !VesselSpawnService.TryFindSurveyedAnchoragePose(Database,d.PortIndex,
                    stock.AnchorageClearanceMeters,out Vector3 pos,out Quaternion rot,avoidPos:showcase,portCatalog:Ports,vesselCatalog:VesselCatalog) ||
                !IsFinite(pos) || !IsFinite(rot) || pos==Vector3.zero)
            {error="no surveyed anchorage";return false;}
            foreach(var v in Database.Vessels.Values)
            {
                if(v.IsStored)continue;
                if(!IsFinite(v.RealPos)){error="invalid active vessel pose";return false;}
                float clearance=Math.Max(stock.AnchorageClearanceMeters,VesselCatalog.GetHullAnchorageClearance(v.PrefabIndex));
                float x=v.RealPos.x-pos.x,z=v.RealPos.z-pos.z;
                if(x*x+z*z<clearance*clearance){error="anchorage occupied";return false;}
            }
            if(!RosterReceiptRoom()){error="checkpoint receipt capacity exhausted";return false;}
            if(Database.AllocateClonedBoatIndex()<WorldDatabase.FirstClonedBoatIndex)
            {error="clone capacity exhausted";return false;}
            plan=new VesselSpawnPlan(pos,rot,true,VesselSpawnService.DefaultAnchorageAnchorLength,false,false,d.PortIndex);
            return true;
        }

        private static bool SameRosterPlan(VesselSpawnPlan a,VesselSpawnPlan b)=>
            a.RealPos.Equals(b.RealPos) && a.Rot.Equals(b.Rot) && a.PortIndex==b.PortIndex &&
            a.AnchorSet==b.AnchorSet && a.AnchorLength==b.AnchorLength && a.NeedsInitialDockMooring==b.NeedsInitialDockMooring;

        internal AdminRosterSpawnPrepared AdminRosterPrepareSpawn(AdminNativeVesselSpawn request,Guid op)
        {
            var p=new AdminRosterSpawnPrepared{Operation=op,Request=AdminNativeVesselSpawnWire.Decode(AdminNativeVesselSpawnWire.Encode(request))};
            if(op==Guid.Empty){p.Preview.Blocked=new[]{"invalid operation"};return p;}
            using(var hash=SHA256.Create())p.Fingerprint=IdentityCrypto.ToHex(hash.ComputeHash(AdminNativeVesselSpawnWire.Encode(p.Request)));
            if(!TryRosterSpawnPlan(p.Request,out p.Plan,out string error)){p.Preview.Blocked=new[]{error};return p;}
            p.Preview.Impact="Spawn one "+RosterText(VesselCatalog.DescribeHull(request.PrefabIndex),24)+" in LAB."+
                "\nPort #"+request.PortIndex+"\nOwner "+RosterText(Database.Players[request.OwnerId].Name,24)+
                "\nID "+request.OwnerId.ToString("N")+"\nCrew "+request.CrewId.ToString("N")+
                "\nAt "+p.Plan.RealPos.x.ToString("0")+", "+p.Plan.RealPos.z.ToString("0");
            return p;
        }

        internal AdminRosterResult AdminRosterApplySpawn(AdminRosterSpawnPrepared p)
            => WithoutAdminHistory(() => AdminRosterApplySpawnCore(p));

        private AdminRosterResult AdminRosterApplySpawnCore(AdminRosterSpawnPrepared p)
        {
            AdminRosterResult Fail(string message)=>new AdminRosterResult{Error=message};
            if(p==null || p.Preview.Blocked.Length!=0)return Fail("blocked preview");
            string prior=EconomyEngine.FindAdminReceipt(Database,p.Operation.ToString("N"));
            if(prior!=null)return prior.StartsWith("spawn/"+p.Fingerprint+"/",StringComparison.Ordinal)?
                new AdminRosterResult{Applied=true,Message=SpawnReceiptMessage(prior)}:Fail("operation conflict");
            if(!TryRosterSpawnPlan(p.Request,out var current,out string error,p.IsGift) || !SameRosterPlan(current,p.Plan))
                return Fail(error.Length==0?"anchorage changed":error);
            // Extensibility hooks can deny the operation, but cannot move the confirmed
            // admin spawn to a location not included in its preview.
            if(!Economy.TryRunVesselSpawnPlanningHook(ref current,p.Request.PrefabIndex,false,out _) ||
                !SameRosterPlan(current,p.Plan) ||
                !TryRosterSpawnPlan(p.Request,out var afterHook,out error,p.IsGift) || !SameRosterPlan(afterHook,p.Plan))
                return Fail("spawn plan changed or denied");
            string receipt; VesselRecord vessel;
            lock(Economy.TxSyncRoot)
            {
                // Ensure owner/crew graph and the exact pre-spawn state survive a crash before
                // the new WAL record is replayed. A failed baseline never creates a vessel.
                if(WriteAndPruneCheckpoint(adminBaseline:true)==null)return Fail("checkpoint failed");
                if(!TryRosterSpawnPlan(p.Request,out var beforeCommit,out error,p.IsGift) || !SameRosterPlan(beforeCommit,p.Plan))
                    return Fail("spawn dependencies changed");
                Checkpoints.FenceOptionalFeature(Database,DurableWorldFeatures.AdminWorkbenchV1);
                if(!Wal.CanWriteDurableFeature(DurableWorldFeatures.AdminWorkbenchV1))return Fail("durable admin feature unavailable");
                receipt=Economy.CommitAdminNativeVesselSpawn(p.Operation,p.Fingerprint,p.Request.PrefabIndex,
                p.Request.CrewId,p.Request.OwnerId,current,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),out vessel);
            }
            if(receipt.Length==0)return Fail("spawn commit conflict");
            if(vessel!=null)
            {
                PublishItemUpdateExternal(new VesselLifecycleStateMsg{Kind=VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                    Succeeded=true,BoatIndex=vessel.BoatIndex,VesselId=vessel.VesselId,OwnerCrewId=vessel.OwnerCrewId,
                    Manifest=BuildVesselManifestExternal(vessel)});
                StepClustering(CurrentLogicMsExternal(),forceRun:true);
                BroadcastCrewRosterExternal();
                PublishVesselLifecycleEvent("spawned",vessel);
            }
            return new AdminRosterResult{Applied=true,Message=SpawnReceiptMessage(receipt)};
        }

        private static string SpawnReceiptMessage(string receipt)
        {
            string[] parts=receipt.Split('/');
            return parts.Length==4?"Committed vessel #"+parts[3]+"\nID "+parts[2]:"Committed.";
        }

        private void RegisterNativeRosterSpawn(AdminWorkbenchRegistry registry)
        {
            RegisterGiftVessel(registry);
            registry.AddWrite("vessels.spawn",true,(s,r)=>
            {
                try
                {
                    var p=AdminRosterPrepareSpawn(AdminNativeVesselSpawnWire.Decode(r.Payload),RosterOperation(s,r));
                    return new AdminWorkbenchPrepared(new AdminWorkbenchReply(p.Preview.Blocked.Length==0?AdminWorkbenchCode.Prepared:AdminWorkbenchCode.Conflict,
                        p.Preview.Impact,AdminRosterWire.WritePreview(p.Preview)),p);
                }
                catch(InvalidDataException ex){return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,ex.Message));}
            },(s,r,state)=>
            {
                var p=state as AdminRosterSpawnPrepared;
                if(p==null || p.Operation!=RosterOperation(s,r))return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Operation changed.");
                var result=AdminRosterApplySpawn(p);
                return result.Applied?new AdminWorkbenchReply(AdminWorkbenchCode.Applied,result.Message):new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,result.Error);
            },status:(s,r)=>
            {
                string receipt=EconomyEngine.FindAdminReceipt(Database,RosterOperation(s,r).ToString("N"));
                return receipt!=null && receipt.StartsWith("spawn/",StringComparison.Ordinal)?
                    new AdminWorkbenchReply(AdminWorkbenchCode.Applied,SpawnReceiptMessage(receipt)):
                    new AdminWorkbenchReply(AdminWorkbenchCode.Unknown,"No retained receipt. Do not retry blindly.");
            },minRole:AdminWorkbenchRole.Tester);
        }
    }
}
