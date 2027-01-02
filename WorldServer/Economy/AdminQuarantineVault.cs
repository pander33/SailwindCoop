using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // Private manifest-fenced vault. A hidden item's old ID remains reserved as an
    // inert canonical row. A generic gameplay tombstone is NEVER sufficient to restore.
    internal static partial class AdminQuarantineVault
    {
        internal const string Key="admin.workbench.quarantine.v1", Hidden="AdminQuarantineV1";
        internal const int MaxOps=512;
        internal const DurableWorldFeatures Features=DurableWorldFeatures.AdminWorkbenchV1|DurableWorldFeatures.AdminQuarantineV1;
        internal sealed class Plan
        {
            internal ItemRecord Source;
            internal bool Restore;
            internal bool Reposition;
            internal Vector3 Destination;
            internal Quaternion DestinationRot;
            internal Guid Origin, Actor;
            internal uint Generation;
            internal string World;
            internal ulong Epoch;
            internal uint Item=>Source.ItemId;
            internal uint Floor=>Source.ItemRevision+(Restore?2u:1u);
        }
        internal sealed class Receipt
        {
            internal Plan Plan;
            internal Guid Run,Op;
            internal Guid Actor=>Plan.Actor;
            internal Guid Origin=>Plan.Origin;
            internal uint Item=>Plan.Item;
            internal bool Restore=>Plan.Restore;
        }
        internal sealed class State
        {
            internal string World;internal ulong Epoch;
            internal readonly Dictionary<Guid,Receipt> ByOp=new Dictionary<Guid,Receipt>();
            internal readonly Dictionary<uint,Receipt> Active=new Dictionary<uint,Receipt>();
            internal void Add(Receipt r)
            {
                if(ByOp.Count==0){World=r.Plan.World;Epoch=r.Plan.Epoch;}
                if(ByOp.Count>=MaxOps||r.Plan.World!=World||r.Plan.Epoch!=Epoch||ByOp.ContainsKey(r.Op))throw Bad();
                if(r.Restore){
                    if(!Active.TryGetValue(r.Item,out var hidden)||r.Actor!=hidden.Actor||r.Origin!=hidden.Origin||
                        r.Plan.Generation!=hidden.Plan.Generation||!SameSource(r.Plan.Source,hidden.Plan.Source))throw Bad();
                    Active.Remove(r.Item);
                } else {
                    if(Active.ContainsKey(r.Item))throw Bad();
                    Active.Add(r.Item,r);
                }
                ByOp.Add(r.Op,r);
            }
        }
        // Sidecar buffers are installed atomically and never modified in place.
        // Querying an item's quarantine must not deserialize all receipts per physics tick.
        private static readonly ConditionalWeakTable<byte[],State> Cache=new ConditionalWeakTable<byte[],State>();
        private static readonly State Empty=new State();
        internal static State Read(WorldDatabase db)
        {
            if(!db.Sidecars.TryGetValue(Key,out byte[] raw))return Empty;
            if((db.RequiredDurableFeatures&Features)!=Features||raw==null||raw.Length<5||raw.Length>512*1024)throw Bad();
            var state=Cache.GetValue(raw, value=>{
                using var r=new BinaryReader(new MemoryStream(value,false));
                if(r.ReadByte()!=1)throw Bad();
                int n=r.ReadInt32();if(n<1||n>MaxOps)throw Bad();
                var result=new State();
                for(int i=0;i<n;i++)result.Add(ReadReceipt(r));
                if(r.BaseStream.Position!=value.Length)throw Bad();return result;
            });
            if(state.World!=db.WorldId||state.Epoch!=db.WorldEpoch)throw Bad();
            return state;
        }
        // Validate both the checkpoint and the final replay cut. A later receipt
        // is not permission to hide a missing archive or previous spawn origin.
        internal static void Validate(WorldDatabase db)
        {
            if(!db.Sidecars.ContainsKey(Key)&&(db.RequiredDurableFeatures&DurableWorldFeatures.AdminQuarantineV1)==0)return;
            var state=Read(db);var origins=AdminSpawnLedger.Read(db).ToDictionary(x=>x.OperationId);
            foreach(var r in state.ByOp.Values)
                if(!origins.TryGetValue(r.Origin,out var p)||p.Actor!=r.Actor||Array.IndexOf(p.Ids,r.Item)<0)throw Bad();
            foreach(var h in state.Active.Values)
                if(!db.Items.TryGetValue(h.Item,out var i)||i==null||!TradeSafe(i)||!SameSource(i,ResultRow(h.Plan)))throw Bad();
            foreach(var i in db.Items.Values)
                if(i!=null&&i.TombstoneReason==Hidden&&(!state.Active.ContainsKey(i.ItemId)||i.Placement!=ItemPlacementKind.Tombstone))throw Bad();
        }
        internal static bool Contains(WorldDatabase db,uint id)=>db.Sidecars.ContainsKey(Key)&&Read(db).Active.ContainsKey(id);
        internal static bool TryReceipt(WorldDatabase db,Guid op,out Receipt receipt)=>Read(db).ByOp.TryGetValue(op,out receipt);
        internal static bool Active(WorldDatabase db)=>Read(db).Active.Count!=0;
        internal const string ResetPlayerBlock = "Restore quarantined items before resetting a player.";
        internal static InvalidDataException Bad()=>new InvalidDataException("Invalid quarantine record. Preserve a complete stopped LAB backup.");
        private static bool Finite(float v)=>!float.IsNaN(v)&&!float.IsInfinity(v);
        private static bool SafeRot(Quaternion q)=>Finite(q.x)&&Finite(q.y)&&Finite(q.z)&&Finite(q.w)&&
            Math.Abs(q.x*q.x+q.y*q.y+q.z*q.z+q.w*q.w-1f)<.03f;
        internal static bool SupportedRow(ItemRecord i,Guid actor)
        {
            // First adapter covers loose native oakum and the five native chart templates.
            // No scripts, NPCs, fixtures, goods/escrow, containers or mod opaque state.
            if(i==null||i.ItemId==0||i.ItemId>int.MaxValue||i.PrefabIndex!=NativeCaulkCatalog.OakumPrefab&&(i.PrefabIndex<115||i.PrefabIndex>119)||
                i.ItemRevision==0||i.ItemRevision>uint.MaxValue-2||i.LifecycleRevision==0||i.LifecycleRevision>uint.MaxValue-2||
                i.Placement!=ItemPlacementKind.WorldShore&&i.Placement!=ItemPlacementKind.VesselDeck||
                (i.Placement==ItemPlacementKind.WorldShore)!=(i.VesselId==Guid.Empty)||i.LastConfirmedVesselId!=i.VesselId||
                i.LastConfirmedKind!=(i.VesselId==Guid.Empty?SupportAnchorKind.Shore:SupportAnchorKind.Vessel)||
                i.MissionIndex!=-1||!i.IsSold||i.DaysInStorage!=0||i.CargoStorageLastCountedDay!=0||i.CargoStorageStayRevision!=0||
                i.ParentItemId!=0||i.HolderPlayerId!=Guid.Empty||i.SlotKey!=0||i.Nailed||
                i.NativeSocket!=NativeSocketKind.None||i.NativeWall!=null||i.NativeSocketReleaseRevision!=0||i.NativeConsumeRevision!=0||
                i.AtomicMissionFenceLifecycle!=0||i.AtomicMissionFenceRevision!=0||i.AtomicMissionRecoveryFence||
                !string.IsNullOrEmpty(i.SceneKey)||!string.IsNullOrEmpty(i.LastConfirmedSceneKey)||!string.IsNullOrEmpty(i.TombstoneReason)||
                !EconomyEngine.ValidSpawnPosition(i.LocalPos)||!EconomyEngine.ValidSpawnPosition(i.LastConfirmedPos)||
                !SafeRot(i.LocalRot)||!SafeRot(i.LastConfirmedRot)||!Finite(i.Health)||!Finite(i.Amount)||i.Health<0||i.Amount<0||
                i.ExtraValues==null||i.ExtraValues.Length!=5||i.ExtraValues.Any(x=>x!=0f)||
                i.AccessMode!=ItemAccessMode.Personal&&i.AccessMode!=ItemAccessMode.Public||
                i.OwnerCrewId!=Guid.Empty||i.OwnerPlayerId!=(i.AccessMode==ItemAccessMode.Personal?actor:Guid.Empty))return false;
            return true;
        }

        // Administrative mutations that would advance an archived deck generation
        // would irreversibly invalidate exact restoration. Ordinary gameplay is not
        // gated here. Moves/removals can also advance other hulls whose moorings
        // target this vessel, so count those archives as affected too.
        internal static string HullMutationBlock(WorldDatabase db,VesselRecord vessel,string action)
        {
            if (vessel==null||!db.Sidecars.ContainsKey(Key)) return "";
            bool detachesIncoming=action=="recover"||action=="restore"||action=="refloat"||action=="teleport"||
                action=="quarantine"||action=="trash"||action=="purge";
            var affected=new HashSet<Guid>{vessel.VesselId};
            if (detachesIncoming)
                foreach (var other in db.Vessels.Values)
                    if (other?.Moorings!=null&&other.Moorings.Any(m=>m!=null&&m.IsVesselTarget&&m.TargetBoatIndex==vessel.BoatIndex))
                        affected.Add(other.VesselId);
            int count=Read(db).Active.Values.Count(r=>affected.Contains(r.Plan.Source.VesselId));
            return count==0?"":"Restore "+count+" quarantined item(s) on affected deck(s) first.";
        }

        // Initial LAB adapters cannot assert that an arbitrary sidecar has no references to
        // an item. Fail closed even for an apparently unrelated mod instead of erasing its data.
        internal static bool KnownSidecar(string k,byte[] payload=null)=>k==Key||WorldPrefabAuthority.IsReserved(k)||AdminItemTrash.IsReserved(k)||AdminSpawnLedger.IsReserved(k)||k==DurableWorldLayout.FeatureSidecar||
            k=="world_spawn"||k=="world_houses"||k==HostCrewRecord.Key||k==ServerModCompatCoordinator.SidecarPinnedCaps||
            WorldServerHost.IsForageSeedMetadata(k,payload);
        // A paid shelf transition can disappear or be reinstated by wallet resolution.
        internal static bool TradeSafe(ItemRecord i)=>i!=null&&!i.UnpaidPurchase&&i.BeforeSale==null;

        // A hide or ordinary restore commits to the source position. Inspection only reads the
        // archived identity; a moved restore checks its actual destination separately.
        internal static bool TryPlan(WorldDatabase db,Guid actor,uint id,bool restore,out Plan plan,out string reason)
        {
            if(!TryInspectPlan(db,actor,id,restore,out plan,out reason))return false;
            if(restore&&SpaceOccupied(db,plan,plan.Source.LocalPos)){
                reason="Another canonical item occupies the original position.";plan=null;return false;
            }
            return true;
        }

        internal static bool TryInspectPlan(WorldDatabase db,Guid actor,uint id,bool restore,out Plan plan,out string reason)
        {
            plan=null;reason="A test item you spawned in a durable LAB world is required.";
            if(db==null||!db.IsDurableCommandWorld||actor==Guid.Empty||!db.Players.ContainsKey(actor)||
                (db.RequiredDurableFeatures&DurableWorldFeatures.AtomicIntentV1)!=0||
                !db.Items.TryGetValue(id,out var current)||current==null||
                !AdminSpawnLedger.TryGetProvenance(db,id,out var origin)||origin.Actor!=actor)return false;
            if (restore && !db.AllowsPrefab(current.PrefabIndex)) { reason="Unknown item prefab. Require its mod first."; return false; }
            reason="Unknown item references in this world's private data.";
            foreach(var kv in db.Sidecars){
                if(KnownSidecar(kv.Key,kv.Value))continue;
                if(kv.Key==EconomyEngine.AdminReceiptHistoryKey&&EconomyEngine.IsCanonicalAdminReceiptHistory(kv.Value))continue;
                if(kv.Key==EmbeddedWorldOrigin.SidecarKey&&EmbeddedWorldOrigin.TryDecode(kv.Value,out var owner)&&owner.WorldId.ToString("N")==db.WorldId&&owner.Epoch==db.WorldEpoch)continue;
                if(kv.Key==ModStateStore.SidecarKey&&ModStateStore.QuarantineSafeSidecar(kv.Value))continue;
                if(CoopGuideScrollPolicy.IsReservedSidecar(kv.Key)&&
                    Guid.TryParseExact(kv.Key.Substring(CoopGuideScrollPolicy.SidecarPrefix.Length),"N",out var guideOwner)&&guideOwner!=Guid.Empty&&
                    kv.Value?.Length==4&&BitConverter.ToUInt32(kv.Value,0)!=0&&BitConverter.ToUInt32(kv.Value,0)!=id)continue;
                return false;
            }
            var state=Read(db);reason="Quarantine history is full. Preserve this LAB and use a new world.";
            // Reserve a future restore receipt for EVERY active entry; full history
            // can refuse new hides, never strand an item just because it is full.
            if(!restore&&state.ByOp.Count+state.Active.Count+2>MaxOps||
                state.ByOp.Count>=MaxOps||!CheckpointWriter.HasSidecarRoom(db,
                    (db.Sidecars.ContainsKey(Key)?0:1)+(db.Sidecars.ContainsKey(DurableWorldLayout.FeatureSidecar)?0:1)))return false;
            reason="Held, equipped, traded, mission, attached or otherwise dependent item.";
            if(!TradeSafe(current)||db.IsNativeLampSocketEndpoint(id)||db.Players.Values.Any(p=>p?.BeltItemIds!=null&&Array.IndexOf(p.BeltItemIds,id)>=0)||
                db.Items.Values.Any(x=>x!=null&&x.ItemId!=id&&(x.ParentItemId==id&&x.Placement!=ItemPlacementKind.Tombstone||x.BeforeSale?.ParentItemId==id))||
                db.Contracts.Values.Any(c=>c?.CargoItemIds?.Contains(id)==true))return false;
            ItemRecord source;
            if(restore)
            {
                reason="No matching vault entry and unchanged identity reservation.";
                if(!state.Active.TryGetValue(id,out var hidden)||hidden.Actor!=actor||hidden.Origin!=origin.OperationId||
                    !SameSource(current,ResultRow(hidden.Plan)))return false;
                source=hidden.Plan.Source;
            }
            else
            {
                if(state.Active.ContainsKey(id)||!SupportedRow(current,actor))return false;
                source=current;
            }
            uint gen=0;reason="The original deck is no longer available at the same generation.";
            if(source.VesselId!=Guid.Empty)
            {
                if(!db.Vessels.TryGetValue(source.VesselId,out var v)||v==null||v.IsStored||
                    v.ActiveYardVisitId!=Guid.Empty||v.Generation==0)return false;
                gen=v.Generation;
                if(restore&&state.Active[id].Plan.Generation!=gen)return false;
            }
            plan=new Plan{Source=source.Clone(),Origin=origin.OperationId,Actor=actor,World=db.WorldId,
                Epoch=db.WorldEpoch,Generation=gen,Restore=restore};reason="";return true;
        }
        // A reposition is deliberately a restore from the existing quarantine vault.
        // All pre-hide connections still have to reconnect; the source identity and
        // archived fields stay immutable. No second vault or undo log is introduced.
        internal static bool TryMovePlan(WorldDatabase db,Guid actor,uint id,Vector3 position,Quaternion rotation,out Plan plan,out string reason)
        {
            if(!TryInspectPlan(db,actor,id,true,out plan,out reason))return false;
            if(!ValidDestination(plan,position,rotation)) { reason="Destination is outside the supported placement range.";plan=null;return false; }
            if(SpaceOccupied(db,plan,position)){reason="Destination is occupied.";plan=null;return false;}
            plan.Reposition=true;plan.Destination=position;plan.DestinationRot=rotation;return true;
        }

        private static bool SpaceOccupied(WorldDatabase db,Plan plan,Vector3 position)
        {
            // Live unpaid purchases and recoverable sale preimages both occupy the proposed position.
            bool Occupies(ItemRecord x)=>x!=null&&x.ItemId!=plan.Item&&x.VesselId==plan.Source.VesselId&&
                (x.Placement==ItemPlacementKind.WorldShore||x.Placement==ItemPlacementKind.VesselDeck||x.Placement==ItemPlacementKind.Fixture)&&
                (x.LocalPos-position).sqrMagnitude<.64f;
            return db.Items.Values.Any(x=>Occupies(x)||Occupies(x?.BeforeSale));
        }
        private static bool ValidDestination(Plan p,Vector3 position,Quaternion rotation)=>p!=null&&p.Restore&&
            EconomyEngine.ValidSpawnPosition(position)&&SafeRot(rotation)&&(position-p.Source.LocalPos).sqrMagnitude<=64f;
        internal static ItemRecord ResultRow(Plan p)
        {
            var row=p.Source.Clone();
            row.ItemRevision+=p.Restore?2u:1u;row.LifecycleRevision+=p.Restore?2u:1u;
            row.LastLoosePose=default;
            if(p.Reposition){
                row.LocalPos=row.LastConfirmedPos=p.Destination;
                row.LocalRot=row.LastConfirmedRot=p.DestinationRot;
            }
            if(!p.Restore){
                row.Placement=ItemPlacementKind.Tombstone;row.TombstoneReason=Hidden;
                row.VesselId=row.LastConfirmedVesselId=Guid.Empty;
                row.LastConfirmedKind=SupportAnchorKind.Shore;
            }
            return row;
        }
        private static byte[] RowBytes(ItemRecord i)
        {
            using var ms=new MemoryStream();using var w=new BinaryWriter(ms);
            WorldDatabase.WriteItem(w,i,7);return ms.ToArray();
        }
        internal static bool SameSource(ItemRecord a,ItemRecord b)=>RowBytes(a).SequenceEqual(RowBytes(b));
        internal static bool Same(Plan a,Plan b)
        {
            if(a.Actor!=b.Actor||a.Origin!=b.Origin||a.World!=b.World||a.Epoch!=b.Epoch||a.Restore!=b.Restore||a.Generation!=b.Generation||a.Reposition!=b.Reposition||a.Reposition&&(!a.Destination.Equals(b.Destination)||!a.DestinationRot.Equals(b.DestinationRot)))return false;
            // LastTick is bookkeeping, not a new identity, owner or pose. It can change on every
            // identical resting sample; archive the newest under-lock row on actual commit.
            var lhs=a.Source.Clone();lhs.LastTickUtcMs=b.Source.LastTickUtcMs;
            return SameSource(lhs,b.Source);
        }
        internal static byte[] Append(WorldDatabase db,State state,Receipt receipt)
        {
            // An append-only binary history; dictionary iteration order is never relied on.
            using var ms=new MemoryStream();
            using(var w=new BinaryWriter(ms,System.Text.Encoding.UTF8,true)){
                w.Write((byte)1);w.Write(state.ByOp.Count+1);
                if(db.Sidecars.TryGetValue(Key,out var old))w.Write(old,5,old.Length-5);
                WriteReceipt(w,receipt);
            }
            if(ms.Length>512*1024)throw Bad();return ms.ToArray();
        }
        internal static void WriteReceipt(BinaryWriter w,Receipt r)
        {
            var p=r.Plan;w.Write(r.Run.ToByteArray());w.Write(r.Op.ToByteArray());w.Write(p.Actor.ToByteArray());
            w.Write(p.Origin.ToByteArray());w.Write(p.World);w.Write(p.Epoch);w.Write(p.Generation);
            w.Write((byte)(p.Reposition?2:p.Restore?1:0));WorldDatabase.WriteItem(w,p.Source,7);
            if(p.Reposition){w.Write(p.Destination.x);w.Write(p.Destination.y);w.Write(p.Destination.z);
                w.Write(p.DestinationRot.x);w.Write(p.DestinationRot.y);w.Write(p.DestinationRot.z);w.Write(p.DestinationRot.w);}
        }
        internal static Receipt ReadReceipt(BinaryReader r)
        {
            var run=new Guid(r.ReadBytes(16));var op=new Guid(r.ReadBytes(16));
            var actor=new Guid(r.ReadBytes(16));var origin=new Guid(r.ReadBytes(16));var world=r.ReadString();
            var epoch=r.ReadUInt64();var gen=r.ReadUInt32();var kind=r.ReadByte();var source=WorldDatabase.ReadItem(r,7);
            if(!AdminWorkbenchWire.IsOperationForRun(op,run)||origin==Guid.Empty||actor==Guid.Empty||world.Length==0||world.Length>128||
                epoch==0||kind>2||!SupportedRow(source,actor)||(source.VesselId==Guid.Empty)!=(gen==0))throw Bad();
            var plan=new Plan{Source=source,World=world,Epoch=epoch,Actor=actor,Origin=origin,
                Generation=gen,Restore=kind!=0,Reposition=kind==2};
            if(plan.Reposition){
                plan.Destination=new Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
                plan.DestinationRot=new Quaternion(r.ReadSingle(),r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
                if(!ValidDestination(plan,plan.Destination,plan.DestinationRot))throw Bad();
            }
            return new Receipt{Run=run,Op=op,Plan=plan}; // both old and moved restores share the same identity reservation

        }
    }

    public sealed partial class EconomyEngine
    {
        internal bool CommitAdminQuarantine(Guid actor,Guid run,Guid op,AdminQuarantineVault.Plan plan,long now,
            out AdminQuarantineVault.Receipt receipt,out bool created,out string error)
        {
            created=false;receipt=null;error="Invalid operation or durable format.";
            if(actor==Guid.Empty||!AdminWorkbenchWire.IsOperationForRun(op,run)||plan==null||plan.Actor!=actor||now<=0||
                _wal?.CanWriteDurableFeature(AdminQuarantineVault.Features)!=true)return false;
            lock(_txLock){
                var state=AdminQuarantineVault.Read(_db);
                if(state.ByOp.TryGetValue(op,out var previous)){
                    error="Operation identity conflict.";
                    if(previous.Run!=run||!AdminQuarantineVault.Same(previous.Plan,plan))return false;
                    receipt=previous;error="";return true;
                }
                if(AdminSpawnLedger.TryGet(_db,op,out _)){error="Operation ID already in the spawn ledger.";return false;}
                AdminQuarantineVault.Plan current;
                if(plan.Reposition ? !AdminQuarantineVault.TryMovePlan(_db,actor,plan.Item,plan.Destination,plan.DestinationRot,out current,out error)
                    : !AdminQuarantineVault.TryPlan(_db,actor,plan.Item,plan.Restore,out current,out error))return false;
                if(!AdminQuarantineVault.Same(plan,current)){error="Target or revision changed. Inspect it again.";return false;}
                var candidate=new AdminQuarantineVault.Receipt{Run=run,Op=op,Plan=current};
                var blob=AdminQuarantineVault.Append(_db,state,candidate);
                var result=AdminQuarantineVault.ResultRow(current);
                var marker=DurableWorldLayout.Encode(_db.RequiredDurableFeatures|AdminQuarantineVault.Features);
                CommitCrewMutation(actor,CrewMutationSubOp.AdminQuarantine,now,w=>AdminQuarantineVault.WriteReceipt(w,candidate),
                    ()=>InstallQuarantine(result,blob,marker));
                created=true;receipt=candidate;error="";return true;
            }
        }
        private void InstallQuarantine(ItemRecord row,byte[] blob,byte[] marker)
        {
            _db.Items[row.ItemId]=row;
            _db.Sidecars[DurableWorldLayout.FeatureSidecar]=marker;
            _db.Sidecars[AdminQuarantineVault.Key]=blob;
        }
        private void ApplyAdminQuarantine(BinaryReader r,Guid actor)
        {
            var next=AdminQuarantineVault.ReadReceipt(r);var p=next.Plan;var state=AdminQuarantineVault.Read(_db);
            if(!_db.IsDurableCommandWorld||actor!=p.Actor||p.World!=_db.WorldId||p.Epoch!=_db.WorldEpoch||
                r.BaseStream.Position!=r.BaseStream.Length||state.ByOp.Count>=AdminQuarantineVault.MaxOps||state.ByOp.ContainsKey(next.Op)||
                !_db.Items.TryGetValue(p.Item,out var existing)||existing==null||existing.PrefabIndex!=p.Source.PrefabIndex||
                !AdminSpawnLedger.TryGetProvenance(_db,p.Item,out var origin)||origin.Actor!=p.Actor||origin.OperationId!=p.Origin||
                AdminSpawnLedger.TryGet(_db,next.Op,out _)||!CheckpointWriter.HasSidecarRoom(_db,_db.Sidecars.ContainsKey(AdminQuarantineVault.Key)?0:1))
                throw AdminQuarantineVault.Bad();
            if(p.Restore){
                if(!state.Active.TryGetValue(p.Item,out var original)||original.Actor!=p.Actor||original.Origin!=p.Origin||
                    original.Plan.Generation!=p.Generation||!AdminQuarantineVault.SameSource(p.Source,original.Plan.Source)||
                    !AdminQuarantineVault.SameSource(existing,AdminQuarantineVault.ResultRow(original.Plan)))throw AdminQuarantineVault.Bad();
            }else if(existing.Placement==ItemPlacementKind.Tombstone||state.Active.ContainsKey(p.Item)||
                state.ByOp.Count+state.Active.Count+2>AdminQuarantineVault.MaxOps)throw AdminQuarantineVault.Bad();
            // The inspected image includes the accepted final loose pose, which may have
            // advanced after the last checkpoint without its own individual WAL record.
            var blob=AdminQuarantineVault.Append(_db,state,next);
            var marker=DurableWorldLayout.Encode(_db.RequiredDurableFeatures|AdminQuarantineVault.Features);
            InstallQuarantine(AdminQuarantineVault.ResultRow(p),blob,marker);
        }
    }
}
