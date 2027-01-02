using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using SailwindCoop.Net;
using Wire=SailwindCoop.Net.SealCrateWire;

namespace SailwindCoop.WorldServer
{
    // Exact receipt keyed by actor and command GUID. Postimages include the entire
    // conversion so a crash after the WAL flush cannot recreate half a crate.
    internal sealed class SealCrateWal : IWalRecordHandler
    {
        private const string Prefix="bf_seal_v1_";
        private const int BucketBytes=256*1024;
        private readonly WalTransactionService _tx;
        private readonly Action<WorldDatabase,DurableWorldFeatures> _fence;
        internal SealCrateWal(WalTransactionService tx,Action<WorldDatabase,DurableWorldFeatures> fence=null){_tx=tx;_fence=fence;}
        private WorldDatabase Db=>_tx.Database;
        public WalOpKind OpKind=>WalOpKind.SealCrateV1;
        internal static bool IsReserved(string key)=>key!=null&&key.StartsWith(Prefix,StringComparison.OrdinalIgnoreCase);
        private static string ReceiptKey(Guid id)=>Prefix+id.ToByteArray()[0].ToString("x2",System.Globalization.CultureInfo.InvariantCulture);
        private Wire.Reply Recall(Guid actor,Wire.Request q)
        {
            if(!Db.Sidecars.TryGetValue(ReceiptKey(q.Id),out var bytes))return null;
            if(bytes.Length>BucketBytes)throw new InvalidDataException("Invalid seal receipt bucket.");
            using(var m=new MemoryStream(bytes,false))using(var r=new BinaryReader(m))
            while(m.Position<m.Length)
            {
                var who=new Guid(r.ReadBytes(16));int length=r.ReadUInt16();byte[] raw=r.ReadBytes(length);
                if(!Wire.TryRead(raw,out Wire.Request prior)||!Wire.TryRead(r.ReadBytes(20),out Wire.Reply result)||result.Id!=prior.Id)throw new InvalidDataException("Invalid seal receipt.");
                if(who==actor&&q.Id==prior.Id)return raw.SequenceEqual(q.Encode())?result:new Wire.Reply{Id=q.Id};
            }
            return null;
        }
        // Existing terminal results are not new writes. A peer can be loading or incompatible after
        // a committed decision; its admission state must not replace Applied with a synthetic refusal.
        internal Wire.Reply RecallCommitted(Guid actor,Wire.Request q)
        {
            lock(_tx.SyncRoot)
            {
                if(!q.Valid||actor==Guid.Empty||q.Epoch!=Db.WorldEpoch||!Db.Players.ContainsKey(actor)||!Db.IsDurableCommandWorld||!Db.RequiresNativeConsumption)return null;
                _tx.EnsureCommittedCutLocked();
                if((Db.RequiredDurableFeatures&DurableWorldFeatures.SealCrateV1)==0)return null;
                return Recall(actor,q);
            }
        }
        private bool CanRecord(Wire.Request q)
        {
            bool exists=Db.Sidecars.TryGetValue(ReceiptKey(q.Id),out var old);
            return (!exists||old.Length+38+q.Encode().Length<=BucketBytes)&&CheckpointWriter.HasSidecarRoom(Db,
                (exists?0:1)+(Db.Sidecars.ContainsKey(DurableWorldLayout.FeatureSidecar)?0:1));
        }
        private void Record(Guid actor,Wire.Request q,Wire.Reply result)
        {
            string key=ReceiptKey(q.Id);Db.Sidecars.TryGetValue(key,out var old);var raw=q.Encode();
            using(var m=new MemoryStream())using(var w=new BinaryWriter(m)){if(old!=null)w.Write(old);w.Write(actor.ToByteArray());w.Write((ushort)raw.Length);w.Write(raw);w.Write(result.Encode());Db.Sidecars[key]=m.ToArray();}
        }
        private static bool Ordinary(ItemRecord item)=>item!=null&&item.IsSold&&item.MissionIndex<0&&
            item.Placement!=ItemPlacementKind.Tombstone&&item.NativeSocket==NativeSocketKind.None&&!item.NativeWall.HasValue&&!item.Nailed&&
            !item.AtomicMissionRecoveryFence&&item.AtomicMissionFenceRevision==0&&item.AtomicMissionFenceLifecycle==0&&item.NativeSocketReleaseRevision==0&&
            item.ItemRevision<uint.MaxValue&&item.LifecycleRevision<uint.MaxValue&&item.ExtraValues!=null&&item.ExtraValues.Length==5;
        private static bool Loose(ItemRecord item)=>item.ParentItemId==0&&item.HolderPlayerId==Guid.Empty&&
            (item.Placement==ItemPlacementKind.WorldShore&&item.VesselId==Guid.Empty||item.Placement==ItemPlacementKind.VesselDeck&&item.VesselId!=Guid.Empty);
        private static bool Finite(float v)=>!float.IsNaN(v)&&!float.IsInfinity(v);
        private static bool CompatibleOwnership(ItemRecord crate,ItemRecord fish)=>fish.AccessMode==ItemAccessMode.Public||
            crate.AccessMode==fish.AccessMode&&crate.OwnerPlayerId==fish.OwnerPlayerId&&crate.OwnerCrewId==fish.OwnerCrewId;
        private bool Read(Wire.Ref reference,Guid actor,Func<ItemRecord,bool> authorize,out ItemRecord row)=>
            Db.Items.TryGetValue(reference.Id,out row)&&Ordinary(row)&&row.ItemRevision==reference.Revision&&
            ItemAccessPolicyEngine.CanUse(Db.Players[actor],row)&&authorize?.Invoke(row)==true;
        private bool HasChildren(uint id)=>Db.Items.Values.Any(x=>x!=null&&x.Placement!=ItemPlacementKind.Tombstone&&x.ParentItemId==id);
        private static ItemRecord Retire(ItemRecord before,long now)
        {
            var row=before.Clone();row.Placement=ItemPlacementKind.Tombstone;row.VesselId=Guid.Empty;row.ParentItemId=0;row.HolderPlayerId=Guid.Empty;
            row.SlotKey=0;row.ItemRevision++;row.LifecycleRevision++;row.TombstoneReason="SealCrateV1";row.LastTickUtcMs=now;
            row.NativeConsumeRevision=row.ItemRevision;return row;
        }
        private static ItemRecord Debited(ItemRecord before,long now)
        {
            var row=before.Clone();row.Amount-=1f;row.ItemRevision++;row.NativeConsumeRevision=row.ItemRevision;row.LastTickUtcMs=now;return row;
        }
        private static ItemRecord Output(ItemRecord crate,uint id,int prefab,float amount,float health,long now)
        {
            var row=new ItemRecord{ItemId=id,PrefabIndex=prefab,Amount=amount,Health=health,OwnerCrewId=crate.OwnerCrewId,OwnerPlayerId=crate.OwnerPlayerId,AccessMode=crate.AccessMode,
                Placement=crate.Placement,VesselId=crate.VesselId,SceneKey=crate.SceneKey,LocalPos=crate.LocalPos,LocalRot=crate.LocalRot,
                LastConfirmedKind=crate.LastConfirmedKind,LastConfirmedVesselId=crate.LastConfirmedVesselId,LastConfirmedSceneKey=crate.LastConfirmedSceneKey,
                LastConfirmedPos=crate.LastConfirmedPos,LastConfirmedRot=crate.LastConfirmedRot,LastTickUtcMs=now};return row;
        }
        private static bool SelectRecipe(ItemRecord crate,ItemRecord nails,ItemRecord hammer,ItemRecord[] fish,Guid actor,out int prefab,out float amount,out float health)
        {
            prefab=0;amount=health=0;
            if(!Ordinary(crate)||!Loose(crate)||crate.Amount!=0f||!(crate.PrefabIndex==Wire.EmptyCratePrefab||PortableItemCatalog103.IsCrate(crate.PrefabIndex))||
                !Ordinary(nails)||!Loose(nails)||nails.PrefabIndex!=Wire.NailsPrefab||!Finite(nails.Amount)||nails.Amount<1f||!Finite(nails.Health)||!nails.ExtraValues.All(Finite)||
                !Ordinary(hammer)||hammer.PrefabIndex!=Wire.HammerPrefab||hammer.Placement!=ItemPlacementKind.PlayerHand||hammer.HolderPlayerId!=actor||hammer.ParentItemId!=0||
                fish.Length==0||!Wire.TryRecipe(fish[0].PrefabIndex,out prefab,out int n)||n!=fish.Length)return false;
            int fishPrefab=fish[0].PrefabIndex;
            foreach(var row in fish)if(!Ordinary(row)||row.PrefabIndex!=fishPrefab||row.Placement!=ItemPlacementKind.Container||row.ParentItemId!=crate.ItemId||
                row.HolderPlayerId!=Guid.Empty||!CompatibleOwnership(crate,row))return false;
            return VanillaWarehouse102.TryFreightScalars(prefab,out amount,out health);
        }
        internal Wire.Reply Commit(Guid actor,Wire.Request q,long now,Func<ItemRecord,bool> authorize)
        {
            var deny=new Wire.Reply{Id=q.Id};
            lock(_tx.SyncRoot)
            {
                if(!q.Valid||actor==Guid.Empty||q.Epoch!=Db.WorldEpoch||now<=0||!Db.Players.ContainsKey(actor)||!Db.IsDurableCommandWorld||!Db.RequiresNativeConsumption)return deny;
                _tx.EnsureCommittedCutLocked();
                if((Db.RequiredDurableFeatures&DurableWorldFeatures.SealCrateV1)==0&&Db.Sidecars.Keys.Any(IsReserved))return deny;
                var prior=Recall(actor,q);if(prior!=null)return prior;
                if(_tx.IsReadOnly||_fence==null||(Db.RequiredDurableFeatures&DurableWorldFeatures.AtomicIntentV1)!=0||!CanRecord(q))return deny;
                ItemRecord[] pre=null;ItemRecord[] post=null;ItemRecord output=null;
                if(Read(q.Crate,actor,authorize,out var crate)&&Read(q.Nails,actor,authorize,out var nails)&&Read(q.Hammer,actor,authorize,out var hammer))
                {
                    var fish=new ItemRecord[q.Fish.Length];bool all=true;
                    for(int i=0;i<fish.Length;i++)if(!Read(q.Fish[i],actor,authorize,out fish[i])||HasChildren(q.Fish[i].Id)) {all=false;break;}
                    if(all&&!HasChildren(nails.ItemId)&&!HasChildren(hammer.ItemId)&&
                        Db.Items.Values.Where(x=>x!=null&&x.Placement!=ItemPlacementKind.Tombstone&&x.ParentItemId==crate.ItemId).Select(x=>x.ItemId).OrderBy(x=>x).SequenceEqual(q.Fish.Select(f=>f.Id))&&
                        SelectRecipe(crate,nails,hammer,fish,actor,out int prefab,out float amount,out float health)&&Db.AllowsPrefab(prefab))
                    {
                        uint id=Db.NextItemId;while(Wire.ValidId(id)&&Db.Items.ContainsKey(id))id++;
                        if(!Wire.ValidId(id))return deny;
                        pre=new[]{crate.Clone(),nails.Clone(),hammer.Clone()}.Concat(fish.Select(x=>x.Clone())).ToArray();
                        post=new[]{Retire(crate,now),Debited(nails,now)}.Concat(fish.Select(x=>Retire(x,now))).ToArray();
                        output=Output(crate,id,prefab,amount,health,now);
                    }
                }
                var result=new Wire.Reply{Id=q.Id,Output=output?.ItemId??0};
                _fence(Db,DurableWorldFeatures.SealCrateV1);
                if(_tx.Wal?.CanWriteDurableFeature(DurableWorldFeatures.SealCrateV1)!=true)return deny;
                using(var m=new MemoryStream())using(var w=new BinaryWriter(m))
                {
                    var raw=q.Encode();w.Write((ushort)raw.Length);w.Write(raw);
                    if(result.Applied){foreach(var row in pre)WorldDatabase.WriteItem(w,row,7);foreach(var row in post)WorldDatabase.WriteItem(w,row,7);WorldDatabase.WriteItem(w,output,7);}
                    _tx.CommitAndReceiptLocked(OpKind,actor,q.Id,now,m.ToArray(),result.Encode(),_=>Apply(actor,q,result,post,output));
                }
                return result;
            }
        }
        private void Apply(Guid actor,Wire.Request q,Wire.Reply result,ItemRecord[] post,ItemRecord output)
        {
            if(result.Applied)
            {
                var ids=new HashSet<uint>(post.Select(x=>x.ItemId));
                foreach(var player in Db.Players.Values)if(player.BeltItemIds!=null)
                    for(int i=0;i<player.BeltItemIds.Length;i++)if(ids.Contains(player.BeltItemIds[i]))player.BeltItemIds[i]=0;
                foreach(var row in post){row.NativeConsumeRevision=row.ItemRevision;Db.Items[row.ItemId]=row;Db.NextItemId=Math.Max(Db.NextItemId,row.ItemId+1);}
                Db.Items[output.ItemId]=output;Db.NextItemId=Math.Max(Db.NextItemId,output.ItemId+1);
            }
            Record(actor,q,result);
        }
        private static bool Same(ItemRecord a,ItemRecord b)
        {
            byte[] Bytes(ItemRecord x){using(var m=new MemoryStream())using(var w=new BinaryWriter(m)){WorldDatabase.WriteItem(w,x,7);return m.ToArray();}}
            return Bytes(a).SequenceEqual(Bytes(b));
        }
        public void ApplyReplay(WalRecord record)
        {
            if(!Db.IsDurableCommandWorld||!Db.RequiresNativeConsumption||record.PlayerId==Guid.Empty||!Db.Players.ContainsKey(record.PlayerId))throw new InvalidDataException("Invalid seal WAL actor.");
            using(var m=new MemoryStream(record.Facts,false))using(var r=new BinaryReader(m))
            {
                if(!Wire.TryRead(r.ReadBytes(r.ReadUInt16()),out Wire.Request q)||q.Id!=record.ClientRequestGuid||q.Epoch!=Db.WorldEpoch||
                    !Wire.TryRead(record.Receipt,out Wire.Reply result)||result.Id!=q.Id||Recall(record.PlayerId,q)!=null||!CanRecord(q))throw new InvalidDataException("Invalid seal WAL receipt.");
                ItemRecord[] post=null;ItemRecord output=null;
                if(result.Applied)
                {
                    var crate=WorldDatabase.ReadItem(r,7);var nails=WorldDatabase.ReadItem(r,7);var hammer=WorldDatabase.ReadItem(r,7);
                    var fish=q.Fish.Select(_=>WorldDatabase.ReadItem(r,7)).ToArray();
                    bool Exact(ItemRecord item,Wire.Ref f)=>item.ItemId==f.Id&&item.ItemRevision==f.Revision;
                    if(!Exact(crate,q.Crate)||!Exact(nails,q.Nails)||!Exact(hammer,q.Hammer)||!fish.Select((row,i)=>Exact(row,q.Fish[i])).All(x=>x)||
                        !SelectRecipe(crate,nails,hammer,fish,record.PlayerId,out int prefab,out float amount,out float health)||Db.Items.ContainsKey(result.Output)||
                        result.Output==q.Crate.Id||result.Output==q.Nails.Id||result.Output==q.Hammer.Id||q.Fish.Any(f=>f.Id==result.Output))throw new InvalidDataException("Invalid seal WAL preimages.");
                    post=Enumerable.Range(0,fish.Length+2).Select(_=>WorldDatabase.ReadItem(r,7)).ToArray();
                    var expected=new[]{Retire(crate,record.UtcMs),Debited(nails,record.UtcMs)}.Concat(fish.Select(x=>Retire(x,record.UtcMs))).ToArray();
                    output=WorldDatabase.ReadItem(r,7);
                    if(!post.Select((row,i)=>Same(row,expected[i])).All(x=>x)||!Same(output,Output(crate,result.Output,prefab,amount,health,record.UtcMs)))throw new InvalidDataException("Invalid seal WAL postimages.");
                }
                if(m.Position!=m.Length)throw new InvalidDataException("Trailing seal WAL facts.");
                Db.Sidecars[DurableWorldLayout.FeatureSidecar]=DurableWorldLayout.Encode(Db.RequiredDurableFeatures|DurableWorldFeatures.SealCrateV1);
                Apply(record.PlayerId,q,result,post,output);
            }
        }
    }
}
