using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;
using Wire = SailwindCoop.Net.SwapLureWire;

namespace SailwindCoop.WorldServer
{
    // One writer lock, one durable fact frame, detached postimages. The slot is not inferred
    // from rod health or a client visual: health alone cannot identify a previous lure.
    internal sealed class SwapLureWal : IWalRecordHandler
    {
        private const string Prefix = "bf_lure_v1_";
        private const int BucketBytes = 256 * 1024;
        private readonly WalTransactionService _tx;
        private readonly Action<WorldDatabase, DurableWorldFeatures> _fence;
        internal SwapLureWal(WalTransactionService tx, Action<WorldDatabase, DurableWorldFeatures> fence = null) { _tx=tx; _fence=fence; }
        public WalOpKind OpKind => WalOpKind.SwapLureV1;
        internal static bool IsReserved(string key) => key != null && key.StartsWith(Prefix,StringComparison.OrdinalIgnoreCase);
        internal static bool HasLiveCanonicalSlots(WorldDatabase db) => HasLiveSlots(db, dormant: false);
        internal static bool HasLiveDormantStockSlots(WorldDatabase db) => HasLiveSlots(db, dormant: true);
        private static bool HasLiveSlots(WorldDatabase db, bool dormant)
        {
            if(db==null||(db.RequiredDurableFeatures&DurableWorldFeatures.SwapLureV1)==0)return false;
            return db.Sidecars.Any(kv=>kv.Key.StartsWith(Prefix+"s_",StringComparison.OrdinalIgnoreCase)&&
                uint.TryParse(kv.Key.Substring((Prefix+"s_").Length),out uint id)&&db.Items.TryGetValue(id,out var rod)&&
                rod.PrefabIndex==Wire.RodPrefab&&rod.Placement!=ItemPlacementKind.Tombstone&&
                IsDormantStockSlot(db,id,kv.Value)==dormant);
        }
        private static string SlotKey(uint rod) => Prefix+"s_"+rod.ToString(System.Globalization.CultureInfo.InvariantCulture);
        private static string DormantKey(uint rod) => Prefix+"d_"+rod.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // The extra proof is written ONLY at verified native genesis. Keep the old-format slot
        // alongside it so an older server conservatively requires the adapter and never treats
        // the proof as a legacy unknown rod. An older actual swap replaces the slot with a
        // higher revision; the former proof can never make that postimage dormant again.
        private static bool IsDormantStockSlot(WorldDatabase db,uint rod,byte[] savedSlot) =>
            db.Sidecars.TryGetValue(DormantKey(rod),out var proof)&&savedSlot!=null&&proof.SequenceEqual(savedSlot)&&
            Wire.TryRead(savedSlot,out Wire.Projection p)&&p.Epoch==db.WorldEpoch&&p.Rod==rod&&
                p.RodRevision==1&&p.SlotRevision==1&&p.LurePrefab==99&&p.Health==0f&&p.Amount==12f&&p.RodHealth>0f;

        // Better Fishing 1.7.2's SaveLure/LoadLure use extraValue0, not the rod's health, to
        // distinguish a vanilla hook (0) from spoon/swimbait/topwater (1/2/3). The native
        // save cannot represent the equipped item's other fields or the operation receipts.
        internal static void ProjectNativeRodSlots(WorldDatabase detached)
        {
            if ((detached.RequiredDurableFeatures & DurableWorldFeatures.SwapLureV1) == 0) return;
            foreach (var row in detached.Items.Values)
            {
                if (row.PrefabIndex != Wire.RodPrefab || row.Placement == ItemPlacementKind.Tombstone ||
                    !detached.Sidecars.TryGetValue(SlotKey(row.ItemId), out var bytes) ||
                    IsDormantStockSlot(detached,row.ItemId,bytes)) continue;
                if (!Wire.TryRead(bytes, out Wire.Projection slot) || slot.Epoch != detached.WorldEpoch ||
                    slot.Rod != row.ItemId || slot.RodRevision > row.ItemRevision ||
                    row.ExtraValues == null || row.ExtraValues.Length != 5)
                    throw new InvalidDataException("Cannot export the fitted Better Fishing lure for rod " + row.ItemId + ".");
                row.ExtraValues[0] = slot.LurePrefab == 99 ? 0f : slot.LurePrefab - 802;
            }
        }
        // Only a freshly saved source from the exact 1.7.2 adapter qualifies. Its
        // unequip coroutine instantiates the pristine prefab, which has (health, amount)
        // = (0,12) for each of the three modded lures or the pristine native hook.
        // Zero alone is also the default of an unrecognized visual. A stock hook is
        // admitted only by a separate live witness captured with the exact source save.
        private static bool TryNativeGrant(ItemRecord rod, out int prefab, bool witnessedStockHook = false)
        {
            prefab = 0;
            if (rod == null || rod.PrefabIndex != Wire.RodPrefab || !Wire.ValidId(rod.ItemId) ||
                rod.ItemRevision != 1 || !rod.IsSold || rod.Placement == ItemPlacementKind.Tombstone ||
                !Wire.ValidScalar(rod.Health) || rod.Health <= 0f || rod.ExtraValues?.Length != 5)
                return false;
            float tag = rod.ExtraValues[0];
            if (tag == 0f && witnessedStockHook) { prefab = 99; return true; }
            if (tag != 1f && tag != 2f && tag != 3f) return false;
            prefab = 802 + (int)tag;
            return true;
        }

        internal static void SeedNativeHostedSlots(WorldDatabase db, bool exactNativeSave, uint[] stockHooks = null)
        {
            if (!exactNativeSave || db == null || db.WorldEpoch != 1 || db.LastOperationId != 0 ||
                (!VittlesNativeSave.ValidSoloFeatures(db, DedicatedWorldProfile.RequiredFeatures) &&
                    !VittlesNativeSave.ValidSoloFeatures(db, DedicatedWorldProfile.RequiredFeatures | PlayerHomeDeeds.Features)) || db.Sidecars.Keys.Any(IsReserved)) return;
            // The caller supplies only IDs from the identical fresh post-save source;
            // require the canonical row's exact prefab, tag, health and genesis revision too.
            var witnessed = new System.Collections.Generic.HashSet<uint>(stockHooks ?? Array.Empty<uint>());
            var rows = db.Items.Values.Where(r => TryNativeGrant(r, out _, witnessed.Contains(r.ItemId))).ToArray();
            if (rows.Length == 0) return;
            int dormantCount=rows.Count(r=>witnessed.Contains(r.ItemId)&&r.ExtraValues[0]==0f);
            if (!CheckpointWriter.HasSidecarRoom(db, rows.Length+dormantCount))
                throw new InvalidDataException("Too many fitted Better Fishing lures for a complete hosted save.");
            foreach (var row in rows)
            {
                TryNativeGrant(row, out int prefab, witnessed.Contains(row.ItemId));
                byte[] slot=new Wire.Projection(db.WorldEpoch,row.ItemId,row.ItemRevision,1,prefab,0f,12f,row.Health).Encode();
                db.Sidecars.Add(SlotKey(row.ItemId),slot);
                if(prefab==99)db.Sidecars.Add(DormantKey(row.ItemId),(byte[])slot.Clone());
            }
            db.Sidecars[DurableWorldLayout.FeatureSidecar] = DurableWorldLayout.Encode(db.RequiredDurableFeatures | DurableWorldFeatures.SwapLureV1);
        }

        // The private staging writer admits only the existing baseline or these exact
        // genesis slots, never historical receipts, arbitrary flags or extra mod grants.
        internal static bool IsPrivateSoloGenesis(WorldDatabase db) => IsPrivateSoloGenesis(db, db.RequiredDurableFeatures);

        internal static bool IsPrivateSoloGenesis(WorldDatabase db, DurableWorldFeatures features)
        {
            if (features == DedicatedWorldProfile.RequiredFeatures)
                return !db.Sidecars.Keys.Any(IsReserved);
            if (features != (DedicatedWorldProfile.RequiredFeatures | DurableWorldFeatures.SwapLureV1)) return false;
            int count = 0;
            foreach (var kv in db.Sidecars.Where(kv => IsReserved(kv.Key)))
            {
                if(!Wire.TryRead(kv.Value,out Wire.Projection p))return false;
                if(kv.Key==DormantKey(p.Rod))
                {
                    if(!db.Sidecars.TryGetValue(SlotKey(p.Rod),out var paired)||!IsDormantStockSlot(db,p.Rod,paired))return false;
                    continue;
                }
                bool dormant=IsDormantStockSlot(db,p.Rod,kv.Value);
                if(kv.Key!=SlotKey(p.Rod)||!db.Items.TryGetValue(p.Rod,out var rod)||!TryNativeGrant(rod,out int prefab,dormant)||
                    p.Epoch!=db.WorldEpoch||p.RodRevision!=rod.ItemRevision||p.SlotRevision!=1||p.LurePrefab!=prefab||
                    p.Health!=0f||p.Amount!=12f||p.RodHealth!=rod.Health)return false;
                count++;
            }
            // Validate every materialized private genesis slot against its native row, and
            // require the full nonzero tagged set even if extra witnessed stock slots exist.
            return count > 0 && db.Items.Values.Where(r => TryNativeGrant(r, out _))
                .All(r => db.Sidecars.ContainsKey(SlotKey(r.ItemId)));
        }

        private static string ReceiptKey(Guid id) => Prefix+"r_"+id.ToByteArray()[0].ToString("x2",System.Globalization.CultureInfo.InvariantCulture);
        private WorldDatabase Db => _tx.Database;
        internal Wire.Projection GetProjection(uint rod)
        {
            var stored=GetStoredProjection(rod,out bool dormant);
            // No projection, ACK or scalar fence for vanilla stock awaiting first real swap.
            return dormant?default:stored;
        }
        private Wire.Projection GetStoredProjection(uint rod,out bool dormant)
        {
            dormant=false;
            if(!Db.Items.TryGetValue(rod,out var row)||row.PrefabIndex!=Wire.RodPrefab||row.Placement==ItemPlacementKind.Tombstone)return default;
            if(!Db.Sidecars.TryGetValue(SlotKey(rod),out var bytes))return default;
            if((Db.RequiredDurableFeatures&DurableWorldFeatures.SwapLureV1)==0)throw new InvalidDataException("Unmarked lure sidecar.");
            if(!Wire.TryRead(bytes,out Wire.Projection p)||p.Rod!=rod||p.Epoch!=Db.WorldEpoch)throw new InvalidDataException("Invalid canonical lure slot.");
            dormant=IsDormantStockSlot(Db,rod,bytes);
            // Rod state (e.g. pose and wear) may have advanced since the last swap.
            return new Wire.Projection(p.Epoch,p.Rod,row.ItemRevision,p.SlotRevision,p.LurePrefab,p.Health,p.Amount,row.Health);
        }
        private Wire.Reply Recall(Guid actor, Wire.Request request)
        {
            if(!Db.Sidecars.TryGetValue(ReceiptKey(request.Id),out var bytes))return null;
            if(bytes.Length>BucketBytes)throw new InvalidDataException("Invalid lure receipt bucket.");
            using(var m=new MemoryStream(bytes,false))using(var r=new BinaryReader(m))
            while(m.Position<m.Length)
            {
                var who=new Guid(r.ReadBytes(16)); var raw=r.ReadBytes(44); int count=r.ReadByte();
                if(!Wire.TryRead(raw,out Wire.Request prior)||!Wire.TryRead(r.ReadBytes(count),out Wire.Reply reply)||reply.Id!=prior.Id)
                    throw new InvalidDataException("Invalid lure receipt.");
                if(who==actor&&prior.Id==request.Id)return raw.SequenceEqual(request.Encode())?reply:new Wire.Reply{Id=request.Id};
            }
            return null;
        }
        private bool CanRecord(Wire.Request q,bool slot)
        {
            string r=ReceiptKey(q.Id); bool has=Db.Sidecars.TryGetValue(r,out var old);
            return (!has||old.Length+119<=BucketBytes) && CheckpointWriter.HasSidecarRoom(Db,
                (has?0:1)+(slot&&!Db.Sidecars.ContainsKey(SlotKey(q.Rod))?1:0)+(Db.Sidecars.ContainsKey(DurableWorldLayout.FeatureSidecar)?0:1));
        }
        private void Record(Guid actor, Wire.Request request, Wire.Reply result)
        {
            string key=ReceiptKey(request.Id); Db.Sidecars.TryGetValue(key,out var old);
            byte[] reply=result.Encode(); using(var m=new MemoryStream())using(var w=new BinaryWriter(m))
            { if(old!=null)w.Write(old);w.Write(actor.ToByteArray());w.Write(request.Encode());w.Write((byte)reply.Length);w.Write(reply);Db.Sidecars[key]=m.ToArray(); }
        }
        private static bool Ordinary(ItemRecord item) => item!=null&&item.IsSold&&item.MissionIndex<0&&
            item.ParentItemId==0&&item.NativeSocket==NativeSocketKind.None&&!item.NativeWall.HasValue&&!item.Nailed&&
            !item.AtomicMissionRecoveryFence&&item.AtomicMissionFenceRevision==0&&item.AtomicMissionFenceLifecycle==0&&
            item.NativeSocketReleaseRevision==0&&item.ItemRevision<uint.MaxValue&&item.LifecycleRevision<uint.MaxValue;
        internal Wire.Reply Commit(Guid actor, Wire.Request q, long now, Func<ItemRecord,bool> authorizeRod)
        {
            var deny=new Wire.Reply {Id=q.Id};
            lock(_tx.SyncRoot)
            {
                if(!q.Valid||actor==Guid.Empty||q.Epoch!=Db.WorldEpoch||now<=0||!Db.Players.ContainsKey(actor)||!Db.IsDurableCommandWorld)return deny;
                _tx.EnsureCommittedCutLocked();
                if((Db.RequiredDurableFeatures&DurableWorldFeatures.SwapLureV1)==0 && Db.Sidecars.Keys.Any(IsReserved))return deny;
                var prior=Recall(actor,q); if(prior!=null)return prior;
                if(_tx.IsReadOnly||_fence==null||(Db.RequiredDurableFeatures&DurableWorldFeatures.AtomicIntentV1)!=0||!CanRecord(q,true))return deny;
                ItemRecord afterRod=null, afterSource=null, returned=null;
                var slot=GetStoredProjection(q.Rod,out bool dormant);
                if(Db.Items.TryGetValue(q.Rod,out var rod)&&Ordinary(rod)&&rod.PrefabIndex==Wire.RodPrefab&&rod.ItemRevision==q.RodRevision&&
                    (rod.Placement==ItemPlacementKind.WorldShore||rod.Placement==ItemPlacementKind.VesselDeck)&&
                    Wire.ValidScalar(rod.Health)&&(dormant?0u:slot.SlotRevision)==q.SlotRevision&&
                    // A legacy equipped rod has no reliable identity/properties. Never guess its prior lure.
                    // A dormant proof is safe only while the ordinary native save field has not become another lure.
                    (rod.Health<=0f||slot.Valid&&(!dormant||rod.ExtraValues?.Length==5&&rod.ExtraValues[0]==0f))&&authorizeRod?.Invoke(rod)==true&&
                    Db.Items.TryGetValue(q.Incoming,out var source)&&Ordinary(source)&&source.ItemRevision==q.IncomingRevision&&
                    ItemAccessPolicyEngine.CanUse(Db.Players[actor],source)&&Wire.IsLure(source.PrefabIndex)&&source.Placement==ItemPlacementKind.PlayerHand&&source.HolderPlayerId==actor&&
                    Wire.ValidScalar(source.Health)&&Wire.ValidScalar(source.Amount)&&
                    !Db.Items.Values.Any(i=>i.Placement!=ItemPlacementKind.Tombstone&&i.ParentItemId==source.ItemId))
                {
                    afterRod=rod.Clone();afterRod.Health=1f;afterRod.ItemRevision++;afterRod.NativeConsumeRevision=afterRod.ItemRevision;afterRod.LastTickUtcMs=now;
                    afterSource=source.Clone();afterSource.Placement=ItemPlacementKind.Tombstone;afterSource.HolderPlayerId=Guid.Empty;
                    afterSource.VesselId=Guid.Empty;afterSource.ItemRevision++;afterSource.NativeConsumeRevision=afterSource.ItemRevision;afterSource.LifecycleRevision++;afterSource.TombstoneReason="SwapLureV1";afterSource.LastTickUtcMs=now;
                    if(rod.Health>0f)
                    {
                        uint id=Db.NextItemId;while(Wire.ValidId(id)&&Db.Items.ContainsKey(id))id++;
                        if(!Wire.ValidId(id)||!Db.AllowsPrefab(slot.LurePrefab))return deny;
                        // Return to the exact hand location of the consumed incoming lure. A new ID
                        // avoids resurrecting a retired identity or admitting delayed old packets.
                        returned=new ItemRecord{ItemId=id,PrefabIndex=slot.LurePrefab,Amount=slot.Amount,Health=slot.Health,
                            Placement=ItemPlacementKind.PlayerHand,HolderPlayerId=actor,OwnerPlayerId=actor,AccessMode=ItemAccessMode.Personal,
                            LocalPos=source.LocalPos,LocalRot=source.LocalRot,LastConfirmedKind=source.LastConfirmedKind,
                            LastConfirmedVesselId=source.LastConfirmedVesselId,LastConfirmedPos=source.LastConfirmedPos,
                            LastConfirmedRot=source.LastConfirmedRot,LastConfirmedSceneKey=source.LastConfirmedSceneKey,LastTickUtcMs=now};
                    }
                }
                var result=afterRod==null?deny:new Wire.Reply{Id=q.Id,Applied=true,Returned=returned?.ItemId??0,GrantAvailable=returned!=null,
                    Projection=new Wire.Projection(q.Epoch,q.Rod,afterRod.ItemRevision,q.SlotRevision+1,afterSource.PrefabIndex,afterSource.Health,afterSource.Amount,afterRod.Health)};
                // The new feature marker must be on disk before even the first no-effect frame.
                if((Db.RequiredDurableFeatures&DurableWorldFeatures.SwapLureV1)==0)_fence(Db,DurableWorldFeatures.SwapLureV1);
                if(_tx.Wal?.CanWriteDurableFeature(DurableWorldFeatures.SwapLureV1)!=true)return deny;
                using(var m=new MemoryStream())using(var w=new BinaryWriter(m))
                {
                    w.Write(q.Encode());if(result.Applied){WorldDatabase.WriteItem(w,afterRod,7);WorldDatabase.WriteItem(w,afterSource,7);if(returned!=null)WorldDatabase.WriteItem(w,returned,7);}
                    _tx.CommitAndReceiptLocked(OpKind,actor,q.Id,now,m.ToArray(),result.Encode(),_=>Apply(actor,q,result,afterRod,afterSource,returned));
                }
                return result;
            }
        }
        private void Apply(Guid actor, Wire.Request q, Wire.Reply result, ItemRecord rod, ItemRecord source, ItemRecord returned)
        {
            if(result.Applied)
            {
                foreach(var player in Db.Players.Values)if(player.BeltItemIds!=null)
                    for(int i=0;i<player.BeltItemIds.Length;i++)if(player.BeltItemIds[i]==q.Incoming)player.BeltItemIds[i]=0;
                rod.NativeConsumeRevision=rod.ItemRevision;Db.Items[rod.ItemId]=rod;source.NativeConsumeRevision=source.ItemRevision;Db.Items[source.ItemId]=source;
                if(returned!=null){Db.Items[returned.ItemId]=returned;Db.NextItemId=Math.Max(Db.NextItemId,returned.ItemId+1);}
                Db.NextItemId=Math.Max(Db.NextItemId,Math.Max(rod.ItemId,source.ItemId)+1);
                Db.Sidecars[SlotKey(q.Rod)]=result.Projection.Encode();
                Db.Sidecars.Remove(DormantKey(q.Rod)); // promotion and receipt share the same WAL effect
            }
            Record(actor,q,result);
        }
        public void ApplyReplay(WalRecord record)
        {
            if(!Db.IsDurableCommandWorld||record.PlayerId==Guid.Empty||!Db.Players.ContainsKey(record.PlayerId))throw new InvalidDataException("Invalid lure WAL actor.");
            using(var m=new MemoryStream(record.Facts,false))using(var r=new BinaryReader(m))
            {
                if(!Wire.TryRead(r.ReadBytes(44),out Wire.Request q)||q.Id!=record.ClientRequestGuid||q.Epoch!=Db.WorldEpoch||
                    !Wire.TryRead(record.Receipt,out Wire.Reply result)||result.Id!=q.Id||result.GrantAvailable!=(result.Returned!=0)||Recall(record.PlayerId,q)!=null||!CanRecord(q,result.Applied))throw new InvalidDataException("Invalid lure WAL receipt.");
                ItemRecord rod=null,source=null,returned=null;
                if(result.Applied)
                {
                    rod=WorldDatabase.ReadItem(r,7);source=WorldDatabase.ReadItem(r,7);if(result.Returned!=0)returned=WorldDatabase.ReadItem(r,7);
                    var p=result.Projection;var old=GetStoredProjection(q.Rod,out bool dormant);
                    // Older writers conservatively exposed the paired genesis slot as revision 1.
                    // Their already-durable q1 swap can be replayed, never re-executed by the live route.
                    bool previousMatches=dormant ? q.SlotRevision==0||q.SlotRevision==old.SlotRevision : q.SlotRevision==old.SlotRevision;
                    if(rod.ItemId!=q.Rod||rod.PrefabIndex!=Wire.RodPrefab||rod.ItemRevision!=q.RodRevision+1||rod.Health!=1f||
                        source.ItemId!=q.Incoming||source.ItemRevision!=q.IncomingRevision+1||source.Placement!=ItemPlacementKind.Tombstone||source.HolderPlayerId!=Guid.Empty||
                        p.Rod!=q.Rod||p.Epoch!=q.Epoch||p.RodRevision!=rod.ItemRevision||p.SlotRevision!=q.SlotRevision+1||
                        p.RodHealth!=rod.Health||p.LurePrefab!=source.PrefabIndex||p.Health!=source.Health||p.Amount!=source.Amount||!previousMatches||
                        returned!=null&&(returned.ItemId!=result.Returned||Db.Items.ContainsKey(returned.ItemId)||returned.HolderPlayerId!=record.PlayerId||
                            returned.Placement!=ItemPlacementKind.PlayerHand||returned.PrefabIndex!=old.LurePrefab||returned.Amount!=old.Amount||returned.Health!=old.Health))
                        throw new InvalidDataException("Invalid lure WAL postimages.");
                }
                if(m.Position!=m.Length)throw new InvalidDataException("Trailing lure WAL facts.");
                Db.Sidecars[DurableWorldLayout.FeatureSidecar]=DurableWorldLayout.Encode(Db.RequiredDurableFeatures|DurableWorldFeatures.SwapLureV1);
                Apply(record.PlayerId,q,result,rod,source,returned);
            }
        }
    }
}
