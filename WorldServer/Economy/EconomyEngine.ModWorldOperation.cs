using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;
using Wire = SailwindCoop.Net.ModWorldOperationWire;

namespace SailwindCoop.WorldServer
{
    internal sealed class ModWorldOperationReplay : IWalRecordHandler
    {
        private readonly EconomyEngine _economy;
        private readonly ModStateStore _mods;
        internal ModWorldOperationReplay(EconomyEngine economy, ModStateStore mods) { _economy=economy; _mods=mods; }
        public WalOpKind OpKind => WalOpKind.ModWorldOperationV1;
        public void ApplyReplay(WalRecord r) => _economy.ReplayModWorldOperation(_mods,r);
    }

    public sealed partial class EconomyEngine
    {
        internal Action<WorldDatabase> FenceModOperations;
        internal Action<WorldDatabase> FencePlayerHomeDeeds, FenceRadKnifeWood;
        internal struct ModWorldUpdatedHolder
        {
            internal uint ItemId;
            internal Guid HolderPlayerId;
            internal uint PreviousRevision;
        }
        internal sealed class ModWorldChange
        {
            internal ulong Operation;
            internal readonly List<ModStateDeltaEntry> Deltas = new List<ModStateDeltaEntry>();
            internal readonly List<KeyValuePair<uint, Guid>> ConsumedHolders = new List<KeyValuePair<uint, Guid>>();
            internal readonly List<ModWorldUpdatedHolder> UpdatedHolders = new List<ModWorldUpdatedHolder>();
        }
        private sealed class ModWorldFacts
        {
            internal uint Mod;
            internal Wire.Request Request;
            internal byte[] Hash, StateBytes;
            internal uint[] Created;
            internal Guid[] VesselIds;
            internal ItemRecord[] SourceAfter;
            internal Guid WalletCrew;
            internal int WalletAfter;
            internal ModStateStore.WorldStateStage State;
        }

        // Active and busy are observations of the current in-process session/transfer; they are never read from a request.
        internal Wire.Reply TransactModWorldOperation(ModStateStore mods, Guid actor, uint net, ActiveBubble bubble,
            uint mod, ushort schema, Wire.Request request, long now, Func<bool> active, Func<uint,bool> busy, out ModWorldChange change,
            Func<ushort,bool> vesselBusy = null, bool requireRecipe = false, Func<ItemRecord,bool> radCutWitness = null)
        {
            change=null;
            Wire.Reply Deny(string error,OperationReceiptStatus status=OperationReceiptStatus.Rejected) =>
                new Wire.Reply {Id=request.Id,Status=status,Error=error};
            if(actor==Guid.Empty || net==0 || mod==0 || schema==0 || mods==null || active==null || busy==null) return Deny("No active mod session.");
            byte[] hash=request.StatusOnly?null:Wire.IntentHash(request);
            Wire.Reply Observe()
            {
                WalTx.EnsureCommittedCutLocked();
                if(!active()) return Deny("This mod is not active in this world.");
                var known=ModWorldOperationHistory.Find(_db,actor,mod,request.Id,hash);
                if(known!=null) return known;
                if(request.StatusOnly) return Deny("No committed operation with this ID.",OperationReceiptStatus.UnknownOrArchived);
                foreach (var spawn in request.Created)
                    if (!_db.AllowsPrefab(spawn.PrefabIndex)) return Deny("Unknown world item prefab #" + spawn.PrefabIndex + ".");
                if(!_db.IsDurableCommandWorld || _wal?.CanWriteDurableCommands!=true ||
                    (_db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1)!=0 || FenceModOperations==null)
                    return Deny("This world does not support durable mod operations.");
                return null;
            }
            // Only a valid, admitted request with an available ledger can elect a durable outcome.
            // When a server recipe is registered for (mod, schema), it is always enforced strictly;
            // otherwise, unless RequireModWorldRecipes is set, structural/custody/wallet/CAS/WAL invariants govern.
            Recipe selected = null;
            ModWorldRecipeContext context = null;
            byte[] authorityCut = null;
            lock(_txLock)
            {
                var result=Observe();if(result!=null)return result;
                if(_modWorldRecipes.TryGetValue(RecipeKey(mod,schema),out selected))
                {
                    if((context=CaptureRecipe(actor,request,out authorityCut))==null)
                        return Deny("No world rule is available for this operation.");
                }
                else if(requireRecipe && mod!=RadKnifeWood.Mod)
                {
                    return Deny("No world rule is available for this operation.");
                }
            }
            // Only the server builds executable terms when a recipe is installed. No author/plugin callback runs under a writer lock.
            bool authorized = selected == null || RecipeMatches(selected,context,hash);
            bool recordable=false;
            Wire.Reply Stage(out ModWorldFacts candidate)
            {
                candidate=null; recordable=false;
                var cached=Observe(); if(cached!=null) return cached;
                if(selected!=null)
                {
                    if(!_modWorldRecipes.TryGetValue(RecipeKey(mod,schema),out var current) || !ReferenceEquals(current,selected) ||
                        CaptureRecipe(actor,request,out var currentCut)==null || !authorityCut.SequenceEqual(currentCut))
                        return Deny("The world rule or its inputs changed; no operation was recorded.",OperationReceiptStatus.Conflict);
                }
                else if(_modWorldRecipes.ContainsKey(RecipeKey(mod,schema)))
                {
                    return Deny("The world rule or its inputs changed; no operation was recorded.",OperationReceiptStatus.Conflict);
                }
                if(!_db.Players.TryGetValue(actor,out var p) || p.CurrentNetId!=net ||
                    bubble==null || !bubble.MemberNetIds.Contains(net) || bubble.BubbleEpoch!=request.BubbleEpoch)
                    return Deny("The player's area has changed.",OperationReceiptStatus.Conflict);
                if(!ModWorldOperationHistory.HasRoom(_db,request.Id))
                    return Deny("World operation history is full; nothing was applied.");
                // A refusal by the selected rule is terminal too. Record it only after confirming
                // the same session, recipe and inputs. A status query must never re-run the rule.
                recordable=true;
                bool rad = mod == RadKnifeWood.Mod;
                if (rad && (schema != 1 || !RadKnifeWoodCut.Permitted(_db,actor,request,radCutWitness)))
                    return Deny("This is not an available empty container for your held knife.");
                if (mod == PlayerHomeDeed.Mod && PlayerHomeDeeds.Check(_db, actor, schema, request) is string deedError) return Deny(deedError);
                if (!authorized) return Deny("The world rule does not authorize these terms.");
                foreach(var src in request.Consumed.Concat(request.Updated))
                {
                    if(src.Id>=int.MaxValue || !_db.Items.TryGetValue(src.Id,out var item) || item.Placement==ItemPlacementKind.Tombstone ||
                        item.ItemRevision!=src.Revision || item.ItemRevision==uint.MaxValue ||
                        item.LifecycleRevision==uint.MaxValue) return Deny("An item has changed.",OperationReceiptStatus.Conflict);
                    bool personalCustody = item.Placement==ItemPlacementKind.PlayerHand || item.Placement==ItemPlacementKind.PlayerBelt ||
                        item.HolderPlayerId!=Guid.Empty;
                    if (personalCustody)
                    {
                        if (item.HolderPlayerId!=actor)
                            return Deny("The player is not responsible for this item.");
                    }
                    else if (!rad && mods.ScopeAuthority?.Invoke(new ModStateKey {ModId=mod,Scope=ModStateScope.Item,EntityUInt=src.Id})!=net)
                        return Deny("The player is not responsible for this item.");
                    if(item.MissionIndex>=0 || IsBoundFreightItem(item) || !item.IsSold || item.HasPendingWalletTrade ||
                        item.AtomicMissionRecoveryFence || item.AtomicMissionFenceRevision!=0 || item.AtomicMissionFenceLifecycle!=0 ||
                        // Cart storage days and the active stay have their own journal/calendar. A generic
                        // item postimage cannot edit or retire that placement, including unmanaged native carts.
                        WorldServerHost.CargoCarrierIndex(item)>=0 || busy(src.Id) || item.NativeWall.HasValue || item.NativeSocket!=NativeSocketKind.None || _db.IsNativeLampSocketEndpoint(src.Id) || item.NativeSocketReleaseRevision!=0)
                        return Deny("The item is reserved by another operation.");
                }
                // Refuse to orphan attached children. Reparenting them is a separate world action.
                if(request.Consumed.Length!=0 && _db.Items.Values.Any(i=>i.Placement!=ItemPlacementKind.Tombstone &&
                    request.Consumed.Any(x=>x.Id==i.ParentItemId))) return Deny("Remove attached items first.");
                var f=new ModWorldFacts{Mod=mod,Request=request,Hash=hash,Created=PeekNextItemIds(request.Created.Length),
                    VesselIds=new Guid[request.Created.Length]};
                f.SourceAfter = new ItemRecord[request.Consumed.Length+request.Updated.Length];
                int sourceIndex=0;
                foreach(var x in request.Consumed.Concat(request.Updated))
                {
                    var item=_db.Items[x.Id].Clone();item.ItemRevision++;item.LastTickUtcMs=now;
                    if(sourceIndex<request.Consumed.Length)
                    {
                        if(rad)
                        {
                            item.LastConfirmedKind=item.VesselId==Guid.Empty?SupportAnchorKind.Shore:SupportAnchorKind.Vessel;
                            item.LastConfirmedVesselId=item.VesselId;
                            item.LastConfirmedPos=item.LocalPos; item.LastConfirmedRot=item.LocalRot;
                        }
                        item.Placement=ItemPlacementKind.Tombstone;item.VesselId=Guid.Empty;item.HolderPlayerId=Guid.Empty;
                        item.ParentItemId=0;item.TombstoneReason="ModWorldOperation";item.LifecycleRevision++;
                    }
                    else
                    {
                        if(x.Amount.HasValue)item.Amount=x.Amount.Value;
                        if(x.Health.HasValue)item.Health=x.Health.Value;
                        if(item.ExtraValues==null || item.ExtraValues.Length!=5 ||
                            !NativeConsumptionWal.Project(_db.WorldEpoch,1,item).Valid)
                            return Deny("This item does not support a replicated scalar update.");
                        item.NativeConsumeRevision=item.ItemRevision;
                    }
                    f.SourceAfter[sourceIndex++]=item;
                }
                for(int i=0;i<f.Created.Length;++i)
                {
                    if(f.Created[i]==0 || f.Created[i]>=int.MaxValue) return Deny("No available world item ID.");
                    var spawn=request.Created[i];
                    if (rad)
                    {
                        var id=f.SourceAfter[0].LastConfirmedVesselId;
                        if(id!=Guid.Empty && (!_db.Vessels.TryGetValue(id,out var ship) || ship.IsStored ||
                            !bubble.SimulatedBoatIndices.Contains(ship.BoatIndex) || vesselBusy?.Invoke(ship.BoatIndex)==true))
                            return Deny("The container's vessel is not available.");
                        f.VesselIds[i]=id;
                    }
                    else if(spawn.BoatIndex.HasValue)
                    {
                        if(!_db.TryGetVesselByBoatIndex(spawn.BoatIndex.Value,out var v) || v.IsStored ||
                            !bubble.SimulatedBoatIndices.Contains(v.BoatIndex) || vesselBusy?.Invoke(v.BoatIndex)==true)
                            return Deny("The selected vessel is not available.");
                        f.VesselIds[i]=v.VesselId;
                    }
                }
                if(request.ChargeAmount>0)
                {
                    var wallet=ResolveActiveWallet(p,out var crew);
                    if(wallet==null || wallet.Length<=request.ChargeRegion || wallet[request.ChargeRegion]<request.ChargeAmount)
                        return Deny("Not enough money.");
                    f.WalletCrew=crew?.CrewId??Guid.Empty; f.WalletAfter=wallet[request.ChargeRegion]-request.ChargeAmount;
                }
                if(!mods.StageWorldOperation(actor,net,bubble,mod,schema,request,f.Created,out f.State,out var fail))
                    return Deny((OperationReceiptStatus)fail.Status==OperationReceiptStatus.Conflict?"Mod state has changed.":"Mod state write refused.",
                        (OperationReceiptStatus)fail.Status);
                f.StateBytes=f.State.Facts;
                candidate=f; return null;
            }
            Wire.Reply FinishRefusal(Wire.Reply result)
            {
                if(!recordable) return result;
                var cached=Observe();if(cached!=null)return cached;
                if(selected!=null)
                {
                    if(!_modWorldRecipes.TryGetValue(RecipeKey(mod,schema),out var current) || !ReferenceEquals(current,selected) ||
                        CaptureRecipe(actor,request,out var cut)==null || !authorityCut.SequenceEqual(cut))
                        return Deny("The world rule changed.");
                }
                else if(_modWorldRecipes.ContainsKey(RecipeKey(mod,schema)))
                {
                    return Deny("The world rule changed.");
                }
                if(!ModWorldOperationHistory.HasRoom(_db,request.Id)) return Deny("World operation history is full; nothing was applied.");
                var bytes=Wire.EncodeJournalRequest(request);
                var facts=EncodeFacts(w=>{w.Write((byte)2);w.Write(mod);w.Write(bytes.Length);w.Write(bytes);});
                if((_db.RequiredDurableFeatures & DurableWorldFeatures.ModWorldOperationsV1)==0) FenceModOperations(_db);
                if(!_wal.CanWriteDurableFeature(DurableWorldFeatures.ModWorldOperationsV1)) return Deny("World storage cannot commit this operation.");
                result.Durable=true; result.Intent=(byte[])hash.Clone();
                var refused=WalTx.CommitAndReceiptLocked(WalOpKind.ModWorldOperationV1,actor,request.Id,now,facts,Wire.Encode(result),
                    op=>ModWorldOperationHistory.Record(_db,actor,mod,hash,result));
                // Only the server-side history grew: no joining player has to load a new snapshot for it.
                ObserveProjectedJoinWrite(refused.OperationId);
                return result;
            }
            ModWorldFacts preview;
            lock(_txLock){var denied=Stage(out preview);if(denied!=null)return FinishRefusal(denied);}
            // User/plugin policy can re-enter; it never runs inside the transaction or WAL reducer. Re-stage after it returns.
            if(PluginHooks!=null)
            {
                var policy=PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext {PlayerId=actor,ActorNetId=net,
                    OpKind=WalOpKind.ModWorldOperationV1,TotalCostOrDelta=-request.ChargeAmount,CurrencyIndex=request.ChargeRegion});
                if(policy.IsDenied) { lock(_txLock) return FinishRefusal(Deny(LimitModReason(policy.Reason))); }
                foreach(var h in preview.State.Hooks)
                {
                    policy=PluginHooks.EvaluateBeforeModStateWrite(h);
                    if(policy.IsDenied) { lock(_txLock) return FinishRefusal(Deny(LimitModReason(policy.Reason))); }
                }
            }
            lock(_txLock)
            {
                var denied=Stage(out var f); if(denied!=null)return FinishRefusal(denied);
                if(!f.Created.SequenceEqual(preview.Created) || f.WalletCrew!=preview.WalletCrew || f.WalletAfter!=preview.WalletAfter ||
                    !f.VesselIds.SequenceEqual(preview.VesselIds) || !f.StateBytes.SequenceEqual(preview.StateBytes))
                    return FinishRefusal(Deny("World state changed while preparing this operation.",OperationReceiptStatus.Conflict));
                var result=new Wire.Reply {Id=request.Id, Status=OperationReceiptStatus.Applied, Durable=true,Intent=(byte[])f.Hash.Clone(),Created=f.Created};
                var facts=EncodeModWorldFacts(f);
                var required=f.Mod==PlayerHomeDeed.Mod ? PlayerHomeDeeds.Features : f.Mod==RadKnifeWood.Mod ? RadKnifeWoodCut.Features : DurableWorldFeatures.ModWorldOperationsV1;
                if((_db.RequiredDurableFeatures & required)!=required)
                {
                    var fence=f.Mod==PlayerHomeDeed.Mod ? FencePlayerHomeDeeds : f.Mod==RadKnifeWood.Mod ? FenceRadKnifeWood : FenceModOperations;
                    if(fence==null) return Deny("World storage cannot commit this operation.");
                    fence(_db);
                }
                if(!_wal.CanWriteDurableFeature(required)) return Deny("World storage cannot commit this operation.");
                var effects=new ModWorldChange();
                foreach(var x in request.Consumed)
                    if(_db.Items.TryGetValue(x.Id,out var pre) && pre.Placement==ItemPlacementKind.PlayerHand && pre.HolderPlayerId!=Guid.Empty)
                        effects.ConsumedHolders.Add(new KeyValuePair<uint,Guid>(x.Id,pre.HolderPlayerId));
                foreach(var x in request.Updated)
                    if(_db.Items.TryGetValue(x.Id,out var pre) && pre.Placement==ItemPlacementKind.PlayerHand && pre.HolderPlayerId!=Guid.Empty)
                        effects.UpdatedHolders.Add(new ModWorldUpdatedHolder {ItemId=x.Id,HolderPlayerId=pre.HolderPlayerId,PreviousRevision=pre.ItemRevision});
                var receipt=WalTx.CommitAndReceiptLocked(WalOpKind.ModWorldOperationV1,actor,request.Id,now,facts,Wire.Encode(result),
                    op=>ApplyModWorldFacts(actor,now,f,f.State.Apply,effects.Deltas));
                effects.Operation=receipt.OperationId; change=effects; return result;
            }
        }

        private static string LimitModReason(string text) => string.IsNullOrEmpty(text)?"Operation refused.":text.Length>120?text.Substring(0,120):text;
        private static byte[] EncodeModWorldFacts(ModWorldFacts f) => EncodeFacts(w=>{
            w.Write((byte)1); w.Write(f.Mod); byte[] q=Wire.EncodeJournalRequest(f.Request); w.Write(q.Length); w.Write(q);
            w.Write(f.WalletCrew.ToByteArray()); w.Write(f.WalletAfter);
            for(int i=0;i<f.Created.Length;++i){w.Write(f.Created[i]);w.Write(f.VesselIds[i].ToByteArray());}
            foreach(var item in f.SourceAfter) WorldDatabase.WriteItem(w,item,7);
            w.Write(f.StateBytes.Length);w.Write(f.StateBytes);
        });

        internal void ReplayModWorldOperation(ModStateStore mods, WalRecord r)
        {
            if (r==null || r.PlayerId==Guid.Empty || !_db.IsDurableCommandWorld ||
                (_db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1)!=0) throw new InvalidDataException("Invalid mod world operation layout.");
            using(var stream=new MemoryStream(r.Facts,false))
            using(var b=new BinaryReader(stream))
            {
                int version=b.ReadByte(); if(version!=1 && version!=2) throw new InvalidDataException("Unknown mod operation facts version.");
                var f=new ModWorldFacts {Mod=b.ReadUInt32()}; int len=b.ReadInt32();
                if(f.Mod==0 || len<18 || len>Wire.MaxBytes || !Wire.TryRead(b.ReadBytes(len),out f.Request) ||
                    f.Request.StatusOnly || f.Request.Attempt!=Guid.Empty || f.Request.Id!=r.ClientRequestGuid) throw new InvalidDataException("Invalid mod operation WAL request.");
                f.Hash=Wire.IntentHash(f.Request);
                if(version==2)
                {
                    if(stream.Position!=stream.Length || !Wire.TryRead(r.Receipt,out Wire.Reply noEffect) ||
                        noEffect.Attempt!=Guid.Empty || !noEffect.Durable || !noEffect.Intent.SequenceEqual(f.Hash) || noEffect.Id!=r.ClientRequestGuid || (noEffect.Status!=OperationReceiptStatus.Conflict && noEffect.Status!=OperationReceiptStatus.Rejected))
                        throw new InvalidDataException("Invalid no-effect mod operation.");
                    _db.Sidecars[DurableWorldLayout.FeatureSidecar]=DurableWorldLayout.Encode(_db.RequiredDurableFeatures|DurableWorldFeatures.ModWorldOperationsV1);
                    ModWorldOperationHistory.Record(_db,r.PlayerId,f.Mod,f.Hash,noEffect);
                    return;
                }
                f.WalletCrew=new Guid(b.ReadBytes(16)); f.WalletAfter=b.ReadInt32();
                f.Created=new uint[f.Request.Created.Length];f.VesselIds=new Guid[f.Created.Length];
                for(int i=0;i<f.Created.Length;++i){f.Created[i]=b.ReadUInt32(); f.VesselIds[i]=new Guid(b.ReadBytes(16));}
                var sources=f.Request.Consumed.Concat(f.Request.Updated).ToArray();
                f.SourceAfter=new ItemRecord[sources.Length];
                for(int i=0;i<sources.Length;i++)
                {
                    var item=WorldDatabase.ReadItem(b,7); var x=sources[i]; bool removed=i<f.Request.Consumed.Length;
                    if(item.ItemId!=x.Id || item.ItemRevision!=checked(x.Revision+1) || item.MissionIndex>=0 || !item.IsSold ||
                        removed!=(item.Placement==ItemPlacementKind.Tombstone) || removed && (item.HolderPlayerId!=Guid.Empty || item.ParentItemId!=0) ||
                        x.Amount.HasValue&&item.Amount!=x.Amount.Value || x.Health.HasValue&&item.Health!=x.Health.Value)
                        throw new InvalidDataException("Invalid authoritative mod operation item.");
                    if(!removed)item.NativeConsumeRevision=item.ItemRevision;
                    f.SourceAfter[i]=item;
                }
                len=b.ReadInt32(); if(len<7 || len>64*1024 || len!=stream.Length-stream.Position) throw new InvalidDataException("Invalid mod state length.");
                var applyState=mods.ReplayWorldOperationState(f.Mod,f.Request.States,f.Created,b.ReadBytes(len));
                if(!Wire.TryRead(r.Receipt,out Wire.Reply reply) || reply.Status!=OperationReceiptStatus.Applied ||
                    reply.Attempt!=Guid.Empty || !reply.Durable || !f.Hash.SequenceEqual(reply.Intent) || reply.Id!=r.ClientRequestGuid || !reply.Created.SequenceEqual(f.Created) ||
                    f.Created.Any(x=>_db.Items.ContainsKey(x)) ||
                    !_db.Players.ContainsKey(r.PlayerId) || !ModWorldOperationHistory.HasRoom(_db,r.ClientRequestGuid) ||
                    ModWorldOperationHistory.Find(_db,r.PlayerId,f.Mod,r.ClientRequestGuid,null)!=null) throw new InvalidDataException("Invalid mod operation receipt.");
                bool rad = f.Mod == RadKnifeWood.Mod;
                if (rad && (f.SourceAfter.Length != 1 || !RadKnifeWoodCut.Shape(f.Request, f.SourceAfter[0]) ||
                    !f.SourceAfter[0].IsSold || f.SourceAfter[0].Nailed || f.SourceAfter[0].UnpaidPurchase ||
                    f.VesselIds.Any(id=>id!=f.SourceAfter[0].LastConfirmedVesselId) ||
                    f.SourceAfter[0].LastConfirmedKind!=(f.VesselIds[0]==Guid.Empty?SupportAnchorKind.Shore:SupportAnchorKind.Vessel) ||
                    f.Created.Distinct().Count()!=f.Created.Length))
                    throw new InvalidDataException("Invalid container cut facts.");
                for(int i=0;i<f.Created.Length;++i)
                    if(f.Created[i]==0 || f.Created[i]>=int.MaxValue || !rad && f.Request.Created[i].BoatIndex.HasValue != (f.VesselIds[i]!=Guid.Empty) ||
                        f.VesselIds[i]!=Guid.Empty && (!_db.Vessels.TryGetValue(f.VesselIds[i],out var v) || !rad && v.BoatIndex!=f.Request.Created[i].BoatIndex.Value))
                        throw new InvalidDataException("Mod operation vessel differs.");
                var q=f.Request;
                if(q.ChargeAmount>0)
                {
                    int[] wallet=f.WalletCrew==Guid.Empty?_db.Players[r.PlayerId].Currencies:
                        _db.Crews.TryGetValue(f.WalletCrew,out var c)?c.Treasury:null;
                    if(wallet==null || wallet.Length<=q.ChargeRegion || f.WalletAfter<0 ||
                        (long)f.WalletAfter+q.ChargeAmount>int.MaxValue) throw new InvalidDataException("Mod operation wallet preimage differs.");
                }
                else if(f.WalletAfter!=0 || f.WalletCrew!=Guid.Empty) throw new InvalidDataException("Unexpected wallet facts.");
                _db.Sidecars[DurableWorldLayout.FeatureSidecar]=DurableWorldLayout.Encode(_db.RequiredDurableFeatures|WalJournal.RequiredFeatureFor(r));
                ApplyModWorldFacts(r.PlayerId,r.UtcMs,f,applyState,null,true);
            }
        }

        private void RestoreModOperationBelts(ItemRecord[] rows)
        {
            if (rows.Length == 0) return;
            var affected = new HashSet<uint>();
            var slots = new List<ItemRecord>();
            foreach (var row in rows)
            {
                affected.Add(row.ItemId);
                if (row.Placement != ItemPlacementKind.PlayerBelt) continue;
                if (!_db.Players.TryGetValue(row.HolderPlayerId, out var owner) || owner.BeltItemIds == null ||
                    row.SlotKey >= owner.BeltItemIds.Length ||
                    slots.Any(s => s.HolderPlayerId == row.HolderPlayerId && s.SlotKey == row.SlotKey))
                    throw new InvalidDataException("Invalid mod operation belt placement.");
                slots.Add(row);
            }

            // Hand/belt moves between checkpoints do not have their own journal frames.
            // Remove *all* old bindings before installing any new ones, including swaps.
            foreach (var player in _db.Players.Values)
            {
                var belt = player.BeltItemIds;
                if (belt == null) continue;
                for (int i = 0; i < belt.Length; ++i)
                    if (affected.Contains(belt[i])) belt[i] = 0;
            }
            foreach (var entry in slots) RestoreBeltSlot(entry, _db.Players[entry.HolderPlayerId]);
        }

        private void RestoreBeltSlot(ItemRecord entry, PlayerRecord holder)
        {
            var belt = holder.BeltItemIds;
            if (_db.Items.TryGetValue(belt[entry.SlotKey], out var old) &&
                old.ItemId != entry.ItemId && old.Placement == ItemPlacementKind.PlayerBelt &&
                old.HolderPlayerId == entry.HolderPlayerId && old.SlotKey == entry.SlotKey)
            {
                _db.RestoreHandPlacement(old);
                if (old.ItemRevision != uint.MaxValue) ++old.ItemRevision;
            }
            belt[entry.SlotKey] = entry.ItemId;
        }

        private void ApplyModWorldFacts(Guid actor,long now,ModWorldFacts f,Action<long,List<ModStateDeltaEntry>> applyState,List<ModStateDeltaEntry> deltas,bool replay=false)
        {
            var q=f.Request;
            if (replay) RestoreModOperationBelts(f.SourceAfter);
            if(q.ChargeAmount>0)
            {
                int[] w=f.WalletCrew==Guid.Empty?_db.Players[actor].Currencies:_db.Crews[f.WalletCrew].Treasury;
                w[q.ChargeRegion]=f.WalletAfter;
            }
            foreach(var row in f.SourceAfter)
            {
                bool removed=row.Placement==ItemPlacementKind.Tombstone;
                if(removed && !replay)ApplyPluginDespawnItem(row.ItemId);
                if(removed && !replay)
                {
                    foreach(var p in _db.Players.Values)
                        if(p.BeltItemIds!=null)
                            for(int i=0;i<p.BeltItemIds.Length;++i) if(p.BeltItemIds[i]==row.ItemId)p.BeltItemIds[i]=0;
                }
                // Custody, pose and native observations can change between checkpoints without a separate WAL
                // frame. Replay installs the captured postimage; it must not re-run a current-session precondition.
                _db.Items[row.ItemId]=row;
                if(row.ItemId>=_db.NextItemId)_db.NextItemId=row.ItemId+1;
            }

            for(int i=0;i<f.Created.Length;++i)
            {
                var s=q.Created[i]; var vessel=f.VesselIds[i];
                ApplyPluginSpawnItem(f.Created[i],s.PrefabIndex,vessel==Guid.Empty?ItemPlacementKind.WorldShore:ItemPlacementKind.VesselDeck,
                    vessel,s.Pos,NormalizeQuatOrIdentity(s.Rot),Guid.Empty,Guid.Empty);
                var item=_db.Items[f.Created[i]]; item.Amount=s.Amount; item.LastTickUtcMs=now;
                item.LastConfirmedKind=vessel==Guid.Empty?SupportAnchorKind.Shore:SupportAnchorKind.Vessel;
                item.LastConfirmedPos=s.Pos; item.LastConfirmedRot=item.LocalRot;
                if (f.Mod == RadKnifeWood.Mod)
                    RadKnifeWoodCut.Apply(item, f.SourceAfter[0], vessel, f.Created.Length, i);
            }
            applyState(now,deltas);
            ModWorldOperationHistory.Record(_db,actor,f.Mod,f.Hash,new Wire.Reply {Id=q.Id,Status=OperationReceiptStatus.Applied, Durable=true,Intent=(byte[])f.Hash.Clone(),Created=f.Created});
        }
    }
}
