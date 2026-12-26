using System;
using System.IO;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        internal string CommitAdminNativeVesselSpawn(Guid operation,string fingerprint,int prefab,Guid crew,Guid owner,
            VesselSpawnPlan plan,long now,out VesselRecord vessel)
        {
            vessel=null;
            lock(_txLock)
            {
                if(!_wal.CanWriteDurableFeature(DurableWorldFeatures.AdminWorkbenchV1))return "";
                string key=operation.ToString("N");
                string prior=FindAdminReceipt(_db,key);
                if(prior!=null)
                {
                    if(!prior.StartsWith("spawn/"+fingerprint+"/",StringComparison.Ordinal))return "";
                    return prior;
                }
                ushort idx=_db.AllocateClonedBoatIndex();
                if(idx<WorldDatabase.FirstClonedBoatIndex || _db.VesselByBoatIndex.ContainsKey(idx))return "";
                Guid id=Guid.NewGuid();
                var receipt="spawn/"+fingerprint+"/"+id.ToString("N")+"/"+idx;
                CommitCrewMutation(owner,CrewMutationSubOp.AdminNativeVesselSpawn,now,w=>
                {
                    w.Write(operation.ToByteArray());w.Write(fingerprint);w.Write(id.ToByteArray());w.Write(idx);w.Write(prefab);
                    w.Write(crew.ToByteArray());w.Write(owner.ToByteArray());w.Write(plan.RealPos.x);w.Write(plan.RealPos.y);w.Write(plan.RealPos.z);
                    w.Write(plan.Rot.x);w.Write(plan.Rot.y);w.Write(plan.Rot.z);w.Write(plan.Rot.w);
                },() => ApplyAdminNativeVesselSpawn(operation,fingerprint,id,idx,prefab,crew,owner,plan.RealPos,plan.Rot));
                _db.Vessels.TryGetValue(id,out vessel);
                return receipt;
            }
        }

        private void ReplayAdminNativeVesselSpawn(BinaryReader r)
        {
            Guid operation=new Guid(r.ReadBytes(16));
            string fingerprint=r.ReadString();
            Guid id=new Guid(r.ReadBytes(16));
            ushort idx=r.ReadUInt16();int prefab=r.ReadInt32();
            Guid crew=new Guid(r.ReadBytes(16)), owner=new Guid(r.ReadBytes(16));
            var pos=new Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
            var rot=new Quaternion(r.ReadSingle(),r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
            if(!_db.IsDurableCommandWorld || (_db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1)!=0 || fingerprint.Length!=64 || id==Guid.Empty || operation==Guid.Empty || idx<WorldDatabase.FirstClonedBoatIndex)
                throw new InvalidDataException("Invalid admin spawn WAL payload.");
            // Startup scan verifies the physical promotion marker for this reserved crew subtype.
            _db.Sidecars[DurableWorldLayout.FeatureSidecar]=DurableWorldLayout.Encode(_db.RequiredDurableFeatures|DurableWorldFeatures.AdminWorkbenchV1);
            ApplyAdminNativeVesselSpawn(operation,fingerprint,id,idx,prefab,crew,owner,pos,rot);
        }

        private void ApplyAdminNativeVesselSpawn(Guid op,string fingerprint,Guid vesselId,ushort idx,int prefab,Guid crew,Guid owner,
            Vector3 pos,Quaternion rot)
        {
            string key=op.ToString("N"),expected="spawn/"+fingerprint+"/"+vesselId.ToString("N")+"/"+idx;
            string prior=FindAdminReceipt(_db,key);
            if(prior==expected)return;
            if((!_db.Sidecars.ContainsKey("world_admin_receipts") &&
                (_db.Sidecars.Count>=WorldDatabase.MaxInlineSidecarEntries || !CheckpointWriter.HasSidecarRoom(_db,1))) ||
                prior!=null || _db.Vessels.ContainsKey(vesselId) || _db.VesselByBoatIndex.ContainsKey(idx) ||
                !_db.Crews.TryGetValue(crew,out var record) || !record.MemberPlayerIds.Contains(owner))
                throw new InvalidDataException("Admin spawn WAL identity or owner conflict.");
            ApplyPluginSpawnVessel(vesselId,idx,prefab,crew,owner,pos,rot,true,VesselSpawnService.DefaultAnchorageAnchorLength,false);
            RecordAdminReceipt(_db,key,expected);
        }
    }
}
