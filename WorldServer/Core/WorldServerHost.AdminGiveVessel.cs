using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using SailwindCoop.Net;
using LiteNetLib;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private bool ConsumeGiveVesselWitness(WorldClientSession s,AdminWorkbenchRequest req)
        {
            if(req.RunId!=AdminGiveVesselWire.WitnessFamily||req.ActionId!=AdminGiveVesselWire.WitnessAction)return false;
            if(SupportLive(s))
            {
                // A failed/changed observation revokes this link's earlier evidence.
                byte mask=0;
                bool accepted=s.AdminGiveNativeBuild107&&AdminGiveVesselWire.TryReadWitness(req,out mask);
                s.AdminGiveHullMask=accepted?mask:(byte)0;
                _transport.SendToPeer(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                    AdminGiveVesselWire.WitnessAck(req.RequestId,accepted,s.AdminGiveHullMask));
            }
            return true;
        }

        private string GiftHullBlocker(int prefab)
        {
            if(_disposed||PreparingStop||IsDraining||RequiresStorageRecovery||!Database.IsDurableCommandWorld||
                (Database.RequiredDurableFeatures&DurableWorldFeatures.AtomicIntentV1)!=0||!Wal.CanWriteDurableCommands)
                return "Durable admin storage is unavailable.";
            if(!AdminNativeVesselSpawnWire.NativeHullIds.Contains(prefab)||
                !VesselCatalogService.Default.TryGetVessel(prefab,out var stock)||
                !VesselCatalog.TryGetVessel(prefab,out var live)||!stock.Equals(live)||
                stock.IsHouse||!VesselCatalog.CanBuyShipSceneIndex((ushort)prefab))
                return "This hull is not a qualified stock vessel in this world.";
            byte mask=AdminGiveVesselWire.HullMask(prefab);
            if(mask==0||!_sessionsById.Values.Any(s=>s.AdminGiveNativeBuild107&&(s.AdminGiveHullMask&mask)!=0&&SupportLive(s)))
                return "No connected compatible player has verified this native hull template.";
            return "";
        }

        internal AdminGiveVesselEntry[] AdminGiveVesselCatalog()
        {
            lock(WalTx.SyncRoot)
                return AdminNativeVesselSpawnWire.NativeHullIds.Select(prefab=>new AdminGiveVesselEntry
                {
                    PrefabIndex=prefab,Label=RosterText(VesselCatalogService.Default.DescribeHull(prefab),64),
                    Provider="vanilla",BlockedReason=GiftHullBlocker(prefab)
                }).ToArray();
        }

        internal AdminRosterSpawnPrepared AdminRosterPrepareGive(Guid playerId,Guid crewId,int prefabIndex,int portIndex,Guid operation)
        {
            var p=new AdminRosterSpawnPrepared{IsGift=true,Operation=operation,Request=new AdminNativeVesselSpawn
                {OwnerId=playerId,CrewId=crewId,PrefabIndex=prefabIndex,PortIndex=portIndex}};
            lock(WalTx.SyncRoot)
            {
                if(operation==Guid.Empty||playerId==Guid.Empty||crewId==Guid.Empty||prefabIndex<1||prefabIndex>ushort.MaxValue||portIndex<0)
                {p.Preview.Blocked=new[]{"Invalid gift target."};return p;}
                using(var hash=SHA256.Create())
                    p.Fingerprint=IdentityCrypto.ToHex(hash.ComputeHash(AdminGiveVesselWire.EncodeTarget(playerId,crewId,prefabIndex,portIndex)));
                if(!TryRosterSpawnPlan(p.Request,out p.Plan,out string error,true))
                {p.Preview.Blocked=new[]{error};return p;}
                p.Preview.Impact="Give one new "+RosterText(VesselCatalog.DescribeHull(prefabIndex),24)+" for free."+
                    "\nRecipient "+RosterText(Database.Players[playerId].Name,24)+"\nID "+playerId.ToString("N")+
                    "\nCrew "+crewId.ToString("N")+"\nPort #"+portIndex+" "+RosterText(Ports.TryGetPort(portIndex,out var port)?port.Name:"",30)+
                    "\nAt "+p.Plan.RealPos.x.ToString("0.0")+", "+p.Plan.RealPos.z.ToString("0.0")+
                    "\nOld boats, wallet, and player position are unchanged.";
                return p;
            }
        }

        private void RegisterGiftVessel(AdminWorkbenchRegistry registry)
        {
            registry.AddRead(AdminGiveVesselWire.CatalogAction,(_,r)=>
            {
                if(r.Payload.Length!=0)return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"Unexpected catalog payload.");
                return new AdminWorkbenchReply(AdminWorkbenchCode.Ok,payload:AdminGiveVesselWire.WriteCatalog(AdminGiveVesselCatalog()));
            },AdminWorkbenchRole.Operator);
            registry.AddWrite(AdminGiveVesselWire.GiveAction,false,(s,r)=>
            {
                try
                {
                    var t=AdminGiveVesselWire.ReadTarget(r.Payload);
                    var p=AdminRosterPrepareGive(t.PlayerId,t.CrewId,t.PrefabIndex,t.PortIndex,RosterOperation(s,r));
                    return new AdminWorkbenchPrepared(new AdminWorkbenchReply(p.Preview.Blocked.Length==0?AdminWorkbenchCode.Prepared:AdminWorkbenchCode.Conflict,
                        p.Preview.Blocked.Length==0?p.Preview.Impact:p.Preview.Blocked[0],AdminRosterWire.WritePreview(p.Preview)),p);
                }
                catch(InvalidDataException ex){return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,ex.Message));}
            },(s,r,state)=>
            {
                if(!(state is AdminRosterSpawnPrepared p)||!p.IsGift||p.Operation!=RosterOperation(s,r))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Operation changed.");
                var result=AdminRosterApplySpawn(p);
                return result.Applied?new AdminWorkbenchReply(AdminWorkbenchCode.Applied,result.Message):new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,result.Error);
            },status:(s,r)=>
            {
                string receipt=EconomyEngine.FindAdminReceipt(Database,RosterOperation(s,r).ToString("N"));
                return receipt!=null&&receipt.StartsWith("spawn/",StringComparison.Ordinal)?
                    new AdminWorkbenchReply(AdminWorkbenchCode.Applied,SpawnReceiptMessage(receipt)):
                    new AdminWorkbenchReply(AdminWorkbenchCode.Unknown,"No retained receipt. Do not retry blindly.");
            },minRole:AdminWorkbenchRole.Operator,receiptOnly:true);
        }
    }
}
