using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    internal sealed class AdminSpawnPlan
    {
        internal readonly string Key, Proof, Version;
        internal readonly int Prefab;
        internal readonly float Health, Amount;
        internal readonly bool Qualified;
        internal readonly ItemPlacementKind Placement;
        internal readonly Guid Vessel, OwnerPlayer, OwnerCrew;
        internal readonly uint Generation;
        internal readonly ItemAccessMode Access;
        internal readonly Vector3[] Positions;

        internal AdminSpawnPlan(AdminSpawnCatalogEntry entry, ItemPlacementKind placement, Guid vessel,
            uint generation, Guid ownerPlayer, Guid ownerCrew, ItemAccessMode access, Vector3[] positions)
        {
            Key=entry.Key; Proof=entry.Proof; Version=entry.Version; Prefab=entry.NativeId; Health=entry.Health; Amount=entry.Amount;
            Qualified=entry.CanSpawn && entry.Kind==AdminSpawnKind.Item;
            Placement=placement; Vessel=vessel; Generation=generation; OwnerPlayer=ownerPlayer; OwnerCrew=ownerCrew;
            Access=access; Positions=(Vector3[])positions.Clone();
        }
        internal byte[] Fingerprint()
        {
            using var stream=new MemoryStream();
            using (var w=new BinaryWriter(stream,Encoding.UTF8,true))
            {
                w.Write(Key??""); w.Write(Proof??""); w.Write(Version??""); w.Write(Prefab); w.Write(Health); w.Write(Amount);
                w.Write((byte)Placement); w.Write(Vessel.ToByteArray()); w.Write(Generation);
                w.Write(OwnerPlayer.ToByteArray()); w.Write(OwnerCrew.ToByteArray()); w.Write((byte)Access);
                w.Write(Positions.Length);
                foreach(var pos in Positions){ w.Write(pos.x); w.Write(pos.y); w.Write(pos.z); }
            }
            using var sha=SHA256.Create(); return sha.ComputeHash(stream.ToArray());
        }
    }

    // One immutable bounded receipt history. Unlike a recent-request LRU,
    // a full history refuses new spawns rather than losing item provenance.
    // Operation and resulting IDs are written by the same WAL reducer.
    internal static class AdminSpawnLedger
    {
        internal const string Key = "admin.workbench.spawn.v1";
        internal const int MaxBatches = 4096;
        private const int MaxBytes = 1024*1024;
        internal sealed class Receipt
        {
            internal Guid Actor, RunId, OperationId;
            internal byte[] Fingerprint;
            internal uint[] Ids;
        }
        internal static bool IsReserved(string key)=>string.Equals(key,Key,StringComparison.Ordinal);
        internal static bool TryGet(WorldDatabase db,Guid op,out Receipt receipt)
        {
            receipt=Read(db).FirstOrDefault(r=>r.OperationId==op); return receipt!=null;
        }
        internal static bool TryGetProvenance(WorldDatabase db,uint itemId,out Receipt receipt)
        {
            receipt=Read(db).FirstOrDefault(r=>Array.IndexOf(r.Ids,itemId)>=0);return receipt!=null;
        }
        internal static bool HasRoom(WorldDatabase db,List<Receipt> history)
            => history.Count<MaxBatches && CheckpointWriter.HasSidecarRoom(db,(db.Sidecars.ContainsKey(Key)?0:1)+(db.Sidecars.ContainsKey(DurableWorldLayout.FeatureSidecar)?0:1));
        internal static List<Receipt> Read(WorldDatabase db)
        {
            var result=new List<Receipt>();
            if(!db.Sidecars.TryGetValue(Key,out byte[] raw))return result;
            if((db.RequiredDurableFeatures&DurableWorldFeatures.AdminWorkbenchV1)==0||raw==null||raw.Length<5||raw.Length>MaxBytes)throw Bad();
            using var r=new BinaryReader(new MemoryStream(raw,false));
            if(r.ReadByte()!=1)throw Bad();
            int n=r.ReadInt32();if(n<0||n>MaxBatches)throw Bad();
            var operations=new HashSet<Guid>();var ids=new HashSet<uint>();
            for(int i=0;i<n;i++)
            {
                var receipt=ReadReceipt(r);
                if(!operations.Add(receipt.OperationId)||receipt.Ids.Any(id=>!ids.Add(id)))throw Bad();
                result.Add(receipt);
            }
            if(r.BaseStream.Position!=raw.Length)throw Bad();
            return result;
        }
        internal static byte[] Append(List<Receipt> history,Receipt receipt)
        {
            if(history.Count>=MaxBatches)throw Bad();
            using var stream=new MemoryStream();
            using(var w=new BinaryWriter(stream,Encoding.UTF8,true)){
                w.Write((byte)1); w.Write(history.Count+1);
                foreach(var old in history) WriteReceipt(w,old);
                WriteReceipt(w,receipt);
            }
            if(stream.Length>MaxBytes)throw Bad();
            return stream.ToArray();
        }
        internal static void WriteReceipt(BinaryWriter w,Receipt receipt)
        {
            w.Write(receipt.Actor.ToByteArray());w.Write(receipt.RunId.ToByteArray());w.Write(receipt.OperationId.ToByteArray());
            w.Write(receipt.Fingerprint);w.Write((byte)receipt.Ids.Length);foreach(uint id in receipt.Ids)w.Write(id);
        }
        internal static Receipt ReadReceipt(BinaryReader r)
        {
            var receipt=new Receipt{Actor=new Guid(r.ReadBytes(16)),RunId=new Guid(r.ReadBytes(16)),
                OperationId=new Guid(r.ReadBytes(16)),Fingerprint=r.ReadBytes(32)};
            int n=r.ReadByte();
            if(receipt.Actor==Guid.Empty||receipt.RunId==Guid.Empty||receipt.OperationId==Guid.Empty||
               receipt.Fingerprint.Length!=32||n<1||n>AdminSpawnWire.MaxBatch)throw Bad();
            receipt.Ids=new uint[n];
            for(int i=0;i<n;i++){
                uint id=r.ReadUInt32();if(id==0||id>int.MaxValue||i>0&&id<=receipt.Ids[i-1])throw Bad();
                receipt.Ids[i]=id;
            }
            return receipt;
        }
        internal static InvalidDataException Bad()=>new InvalidDataException("Invalid admin spawn receipt or WAL facts.");
    }

    public sealed partial class EconomyEngine
    {
        // Only the workbench server resolver creates an AdminSpawnPlan. This
        // engine method does not accept a wire-supplied prefab or amount.
        internal bool CommitAdminSpawnBatch(Guid actor,Guid run,Guid op,AdminSpawnPlan plan,long now,
            out AdminSpawnLedger.Receipt receipt,out bool isNew,out string error)
        {
            receipt=null;isNew=false;error="";
            if(actor==Guid.Empty||run==Guid.Empty||op==Guid.Empty||now<=0||plan==null||!ValidAdminSpawnPlan(plan))
            {error="Invalid spawn plan.";return false;}
            lock(_txLock)
            {
                if(!_db.AllowsPrefab(plan.Prefab)){error="Unknown world item prefab.";return false;}
                if(_wal?.CanWriteDurableFeature(DurableWorldFeatures.AdminWorkbenchV1)!=true){error="Durable admin storage is not fenced.";return false;}
                var history=AdminSpawnLedger.Read(_db); byte[] fingerprint=plan.Fingerprint();
                var previous=history.FirstOrDefault(r=>r.OperationId==op);
                if(previous!=null)
                {
                    if(previous.Actor!=actor||previous.RunId!=run||!previous.Fingerprint.SequenceEqual(fingerprint))
                    {error="Operation identity conflict.";return false;}
                    receipt=previous;return true;
                }
                if(!AdminSpawnLedger.HasRoom(_db,history)){error="Spawn receipt history of this world is full.";return false;}
                if(!_db.Players.TryGetValue(actor,out var player)||player==null||
                    plan.Access==ItemAccessMode.Personal&&plan.OwnerPlayer!=actor||
                    plan.Access==ItemAccessMode.Crew&&(player.CrewId==Guid.Empty||player.CrewId!=plan.OwnerCrew||!_db.Crews.TryGetValue(plan.OwnerCrew,out var crew)||crew==null||!crew.MemberPlayerIds.Contains(actor))||
                    plan.Vessel!=Guid.Empty&&(!_db.Vessels.TryGetValue(plan.Vessel,out var vessel)||vessel==null||
                        vessel.Generation!=plan.Generation||vessel.IsStored||vessel.ActiveYardVisitId!=Guid.Empty))
                {error="Spawn owner or target has changed.";return false;}
                uint[] ids=NextSpawnIds(plan.Positions.Length);
                if(ids==null){error="No available item IDs.";return false;}
                var candidate=new AdminSpawnLedger.Receipt{Actor=actor,RunId=run,OperationId=op,Fingerprint=fingerprint,Ids=ids};
                byte[] blob=AdminSpawnLedger.Append(history,candidate);
                var items=new ItemRecord[ids.Length];
                for(int i=0;i<ids.Length;i++)
                {
                    var pos=plan.Positions[i];
                    items[i]=new ItemRecord{
                        ItemId=ids[i],PrefabIndex=plan.Prefab,Health=plan.Health,Amount=plan.Amount,LastTickUtcMs=now,
                        IsSold=true,MissionIndex=-1,Placement=plan.Placement,VesselId=plan.Vessel,
                        OwnerPlayerId=plan.OwnerPlayer,OwnerCrewId=plan.OwnerCrew,AccessMode=plan.Access,
                        LocalPos=pos,LocalRot=Quaternion.identity,LastConfirmedPos=pos,LastConfirmedRot=Quaternion.identity,
                        LastConfirmedKind=plan.Vessel==Guid.Empty?SupportAnchorKind.Shore:SupportAnchorKind.Vessel,
                        LastConfirmedVesselId=plan.Vessel,
                    };
                }
                CommitCrewMutation(actor,CrewMutationSubOp.AdminSpawnBatch,now,w=>{
                    AdminSpawnLedger.WriteReceipt(w,candidate);
                    foreach(var item in items)WorldDatabase.WriteItem(w,item,7);
                },()=>InstallAdminSpawn(candidate,items,blob));
                receipt=candidate;isNew=true;return true;
            }
        }

        private uint[] NextSpawnIds(int count)
        {
            uint candidate=Math.Max(1u,_db.NextItemId);var ids=new uint[count];
            for(int i=0;i<count;i++){
                while(candidate<=int.MaxValue&&_db.Items.ContainsKey(candidate))candidate++;
                if(candidate>int.MaxValue)return null;ids[i]=candidate++;
            }
            return ids;
        }
        private static bool ValidAdminSpawnPlan(AdminSpawnPlan plan)
            =>plan.Qualified&&!string.IsNullOrEmpty(plan.Key)&&!string.IsNullOrEmpty(plan.Proof)&&plan.Prefab>=0&&plan.Prefab<=65535&&
              IsFiniteVec3(new Vector3(plan.Amount,plan.Health,0))&&plan.Health>=0&&plan.Amount>=0&&
              plan.Positions.Length>0&&plan.Positions.Length<=AdminSpawnWire.MaxBatch&&plan.Positions.All(ValidSpawnPosition)&&
              Separated(plan.Positions)&&
              (plan.Placement==ItemPlacementKind.WorldShore&&plan.Vessel==Guid.Empty&&plan.Generation==0||
               plan.Placement==ItemPlacementKind.VesselDeck&&plan.Vessel!=Guid.Empty&&plan.Generation!=0)&&
              (plan.Access==ItemAccessMode.Personal&&plan.OwnerPlayer!=Guid.Empty&&plan.OwnerCrew==Guid.Empty||
               plan.Access==ItemAccessMode.Crew&&plan.OwnerPlayer==Guid.Empty&&plan.OwnerCrew!=Guid.Empty||
               plan.Access==ItemAccessMode.Public&&plan.OwnerPlayer==Guid.Empty&&plan.OwnerCrew==Guid.Empty);
        private static bool Separated(Vector3[] positions)
        {
            for(int i=0;i<positions.Length;i++)for(int j=0;j<i;j++)if((positions[i]-positions[j]).sqrMagnitude<.64f)return false;
            return true;
        }
        internal static bool ValidSpawnPosition(Vector3 pos)=>IsFiniteVec3(pos)&&
            Math.Abs(pos.x)<=2000000f&&Math.Abs(pos.z)<=2000000f&&Math.Abs(pos.y)<=10000f;
        private void InstallAdminSpawn(AdminSpawnLedger.Receipt receipt,ItemRecord[] items,byte[] blob)
        {
            for(int i=0;i<items.Length;i++)_db.Items.Add(items[i].ItemId,items[i]);
            _db.NextItemId=Math.Max(_db.NextItemId,receipt.Ids[receipt.Ids.Length-1]+1u);
            _db.Sidecars[AdminSpawnLedger.Key]=blob;
        }
        private void ApplyAdminSpawnBatch(BinaryReader r,Guid walActor,long utcMs)
        {
            if(!_db.IsDurableCommandWorld||(_db.RequiredDurableFeatures&DurableWorldFeatures.AtomicIntentV1)!=0)throw AdminSpawnLedger.Bad();
            var receipt=AdminSpawnLedger.ReadReceipt(r); var items=new ItemRecord[receipt.Ids.Length];
            if(receipt.Actor!=walActor||utcMs<=0||!_db.Players.TryGetValue(walActor,out var actor)||actor==null)throw AdminSpawnLedger.Bad();
            for(int i=0;i<items.Length;i++)items[i]=WorldDatabase.ReadItem(r,7);
            var history=AdminSpawnLedger.Read(_db);
            // Replay validates the stored facts; no today's catalog or client
            // registration is consulted while replaying an already committed item.
            // Volatile item allocations may be absent from the durable cut. Preserve
            // the stored IDs/allocator high watermark, not a recalculated gapless sequence.
            // ReadReceipt already enforces strictly ascending, bounded nonzero IDs.
            if(r.BaseStream.Position!=r.BaseStream.Length||history.Any(e=>e.OperationId==receipt.OperationId)||
                !AdminSpawnLedger.HasRoom(_db,history)||receipt.Ids[0]<Math.Max(1u,_db.NextItemId)||
                receipt.Ids.Any(id=>_db.Items.ContainsKey(id)))
                throw AdminSpawnLedger.Bad();
            for(int i=0;i<items.Length;i++)
            {
                var item=items[i];
                if(item==null||item.ItemId!=receipt.Ids[i]||item.PrefabIndex<0||item.PrefabIndex>65535||
                    item.MissionIndex!=-1||!item.IsSold||item.Nailed||item.ParentItemId!=0||item.HolderPlayerId!=Guid.Empty||
                    item.ItemRevision!=1||item.LifecycleRevision!=1||item.Amount<0||item.Health<0||
                    !IsFiniteVec3(new Vector3(item.Amount,item.Health,0))||!ValidSpawnPosition(item.LocalPos)||
                    item.Placement!=ItemPlacementKind.WorldShore&&item.Placement!=ItemPlacementKind.VesselDeck||
                    (item.Placement==ItemPlacementKind.WorldShore)!=(item.VesselId==Guid.Empty)||
                    item.AccessMode==ItemAccessMode.Personal&&item.OwnerPlayerId!=receipt.Actor||
                    item.AccessMode==ItemAccessMode.Crew&&(item.OwnerCrewId==Guid.Empty||item.OwnerCrewId!=actor.CrewId||
                        !_db.Crews.TryGetValue(item.OwnerCrewId,out var ownCrew)||ownCrew==null||!ownCrew.MemberPlayerIds.Contains(walActor))||
                    item.VesselId!=Guid.Empty&&(!_db.Vessels.TryGetValue(item.VesselId,out var target)||target==null||target.IsStored)||
                    item.SlotKey!=0||item.DaysInStorage!=0||item.LastTickUtcMs!=utcMs||
                    !string.IsNullOrEmpty(item.TombstoneReason)||!string.IsNullOrEmpty(item.SceneKey)||!string.IsNullOrEmpty(item.LastConfirmedSceneKey)||
                    item.LastConfirmedKind!=(item.VesselId==Guid.Empty?SupportAnchorKind.Shore:SupportAnchorKind.Vessel)||
                    item.LastConfirmedVesselId!=item.VesselId||!item.LastConfirmedPos.Equals(item.LocalPos)||
                    !item.LastConfirmedRot.Equals(Quaternion.identity)||!item.LocalRot.Equals(Quaternion.identity)||
                    item.ExtraValues.Any(v=>v!=0f))
                    throw AdminSpawnLedger.Bad();
            }
            byte[] updated=AdminSpawnLedger.Append(history,receipt);
            _db.Sidecars[DurableWorldLayout.FeatureSidecar]=DurableWorldLayout.Encode(_db.RequiredDurableFeatures|DurableWorldFeatures.AdminWorkbenchV1);
            InstallAdminSpawn(receipt,items,updated);
        }
    }
}
