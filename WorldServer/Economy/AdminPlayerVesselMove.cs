using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // One ordinary world mutation and one existing technical receipt. No new history.
    internal sealed class AdminPlayerVesselMoveFacts
    {
        internal const DurableWorldFeatures Features=DurableWorldFeatures.AdminWorkbenchV1|DurableWorldFeatures.AdminPlayerVesselMoveV1;
        internal Guid Operation, Selected, Vessel;
        internal uint Generation;
        internal ushort Boat;
        internal short Port;
        internal string Fingerprint, Scene;
        internal Vector3 Berth, Shore;
        internal Quaternion Rotation;
        internal Guid[] Riders=Array.Empty<Guid>(); // stable canonical vessel anchors; preserve exact local poses
        internal bool? UsedPierBerth;

        internal void Write(BinaryWriter w)
        {
            w.Write(Operation.ToByteArray());w.Write(Fingerprint);w.Write(Selected.ToByteArray());w.Write(Vessel.ToByteArray());
            w.Write(Generation);w.Write(Boat);w.Write(Port);w.Write(Scene);
            void Vec(Vector3 v){w.Write(v.x);w.Write(v.y);w.Write(v.z);}
            Vec(Berth);Vec(Shore);w.Write(Rotation.x);w.Write(Rotation.y);w.Write(Rotation.z);w.Write(Rotation.w);
            w.Write(Riders.Length);foreach(var id in Riders)w.Write(id.ToByteArray());
            if(UsedPierBerth.HasValue)w.Write(UsedPierBerth.Value);
        }
        internal static AdminPlayerVesselMoveFacts Read(BinaryReader r)
        {
            Guid Id()=>new Guid(r.ReadBytes(16));
            Vector3 Vec()=>new Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
            var f=new AdminPlayerVesselMoveFacts{Operation=Id(),Fingerprint=r.ReadString(),Selected=Id(),Vessel=Id(),
                Generation=r.ReadUInt32(),Boat=r.ReadUInt16(),Port=r.ReadInt16(),Scene=r.ReadString(),Berth=Vec(),Shore=Vec(),
                Rotation=new Quaternion(r.ReadSingle(),r.ReadSingle(),r.ReadSingle(),r.ReadSingle())};
            int n=r.ReadInt32();
            if(n<0||n>(r.BaseStream.Length-r.BaseStream.Position)/16)throw Bad();
            f.Riders=new Guid[n];for(int i=0;i<n;i++)f.Riders[i]=Id();
            if(r.BaseStream.Position<r.BaseStream.Length)
            {
                byte b=r.ReadByte();
                if(b>1)throw Bad();
                f.UsedPierBerth=b!=0;
            }
            if(r.BaseStream.Position!=r.BaseStream.Length)throw Bad();
            return f;
        }
        internal static InvalidDataException Bad()=>new InvalidDataException("Invalid atomic admin relocation facts.");
    }

    public sealed partial class EconomyEngine
    {
        internal bool CommitAdminPlayerVesselMove(AdminPlayerVesselMoveFacts f,long now)
        {
            lock(_txLock)
            {
                if(_wal?.CanWriteDurableFeature(AdminPlayerVesselMoveFacts.Features)!=true)return false;
                string prior=FindAdminReceipt(_db,f.Operation.ToString("N"));
                if(prior!=null)return prior==f.Fingerprint;
                ValidateAdminPlayerMove(f);
                CommitCrewMutation(f.Selected,CrewMutationSubOp.AdminPlayerVesselMove,now,f.Write,()=>ApplyAdminPlayerVesselMove(f));
                return true;
            }
        }
        private void ReplayAdminPlayerVesselMove(BinaryReader r)
        {
            var f=AdminPlayerVesselMoveFacts.Read(r);
            string prior=FindAdminReceipt(_db,f.Operation.ToString("N"));
            if(prior!=null){if(prior!=f.Fingerprint)throw AdminPlayerVesselMoveFacts.Bad();return;}
            ValidateAdminPlayerMove(f);ApplyAdminPlayerVesselMove(f);
        }
        private void ValidateAdminPlayerMove(AdminPlayerVesselMoveFacts f)
        {
            var bad=AdminPlayerVesselMoveFacts.Bad();
            if(!_db.IsDurableCommandWorld||(_db.RequiredDurableFeatures&DurableWorldFeatures.AtomicIntentV1)!=0||
                f.Operation==Guid.Empty||f.Selected==Guid.Empty||f.Generation==uint.MaxValue||f.Port<0||
                (f.Scene!="AlAnkh"&&f.Scene!="Emerald"&&f.Scene!="Aestrin")||
                !WorldServerHost.IsFinite(f.Berth)||!WorldServerHost.IsFinite(f.Shore)||!WorldServerHost.IsFinite(f.Rotation)||
                f.Fingerprint?.Length!=44||Convert.FromBase64String(f.Fingerprint).Length!=32||
                !_db.Players.TryGetValue(f.Selected,out var selected)||
                !_db.Vessels.TryGetValue(f.Vessel,out var vessel)||vessel.IsStored||vessel.BoatIndex!=f.Boat||vessel.Generation!=f.Generation||
                !(_db.VesselByBoatIndex.TryGetValue(f.Boat,out var mapped)&&mapped==f.Vessel)||
                !CheckpointWriter.HasSidecarRoom(_db,_db.Sidecars.ContainsKey(AdminReceiptHistoryKey)?0:1))throw bad;
            var expected=new HashSet<Guid>();
            foreach(var p in _db.Players.Values)
            {
                if(SupportsVessel(_db,p,vessel,out bool conflict))
                {
                    if(p.SupportVesselId!=f.Vessel||p.SupportBoatIndex!=f.Boat||!WorldServerHost.IsFinite(p.SupportPos)||
                        !WorldServerHost.IsFinite(p.SupportRot))throw bad;
                    expected.Add(p.PlayerId);
                }
                else if(conflict)throw bad;
            }
            if(f.Riders.Distinct().Count()!=f.Riders.Length||!expected.SetEquals(f.Riders)||
                (!expected.Contains(f.Selected)&& (selected.SupportKind!=SupportAnchorKind.Shore||selected.SupportVesselId!=Guid.Empty||selected.SupportBoatIndex!=0)))
                throw bad;
            foreach(var other in _db.Vessels.Values)
                if(other!=vessel&&other.Moorings.Any(m=>VesselRecoveryPlanner.IsIncomingMooring(m,f.Boat))&&other.Generation==uint.MaxValue)throw bad;
        }
        private void ApplyAdminPlayerVesselMove(AdminPlayerVesselMoveFacts f)
        {
            var vessel=_db.Vessels[f.Vessel];
            // Existing committed hull/cargo identities and condition are retained.
            vessel.Generation=f.Generation+1;
            vessel.LastCheckpointTick=0L;
            bool pier=f.UsedPierBerth??false;
            WorldDatabase.StarterPierBerth pierBerth=default;
            bool identified=pier&&VesselSpawnService.TryIdentifyPierBerth(f.Berth,out pierBerth,Ports?.ExtraBerths);
            VesselSpawnService.ApplySpawnPlacement(vessel,new VesselSpawnPlan(f.Berth,f.Rotation,!pier,
                pier?0f:VesselSpawnService.DefaultAnchorageAnchorLength,pier,pier,f.Port,identified?pierBerth:default));
            foreach(var other in _db.Vessels.Values)
                if(other!=vessel&&other.Moorings.RemoveAll(m=>VesselRecoveryPlanner.IsIncomingMooring(m,f.Boat))>0)other.Generation++;
            foreach(var id in f.Riders)
            {
                var player=_db.Players[id];player.SupportSceneKey=f.Scene;player.LastVisitedPort=f.Port;
            }
            if(!f.Riders.Contains(f.Selected))
            {
                var p=_db.Players[f.Selected];p.SupportKind=SupportAnchorKind.Shore;p.SupportVesselId=Guid.Empty;p.SupportBoatIndex=0;
                p.SupportPos=f.Shore;p.SupportRot=Quaternion.identity;p.SupportSceneKey=f.Scene;p.LastVisitedPort=f.Port;
            }
            _db.Sidecars[DurableWorldLayout.FeatureSidecar]=DurableWorldLayout.Encode(_db.RequiredDurableFeatures|AdminPlayerVesselMoveFacts.Features);
            vessel.AdminOperation=f.Operation.ToString("N");RecordAdminReceipt(_db,vessel.AdminOperation,f.Fingerprint);
        }
    }
}
