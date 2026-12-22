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
        internal sealed class ModWorldChange
        {
            internal ulong Operation;
            internal readonly List<ModStateDeltaEntry> Deltas = new List<ModStateDeltaEntry>();
        }
        private sealed class ModWorldFacts
        {
            internal uint Mod;
            internal Wire.Request Request;
            internal byte[] Hash, StateBytes;
            internal uint[] Created;
            internal Guid[] VesselIds;
            internal Guid WalletCrew;
            internal int WalletAfter;
            internal ModStateStore.WorldStateStage State;
        }

        // Active and busy are observations of the current in-process session/transfer; they are never read from a request.
        internal Wire.Reply TransactModWorldOperation(ModStateStore mods, Guid actor, uint net, ActiveBubble bubble,
            uint mod, ushort schema, Wire.Request request, long now, Func<bool> active, Func<uint,bool> busy, out ModWorldChange change)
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
                if(!_db.IsDurableCommandWorld || _wal?.CanWriteDurableCommands!=true ||
                    (_db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1)!=0 || FenceModOperations==null)
                    return Deny("This world does not support durable mod operations.");
                return null;
            }
            Wire.Reply Stage(out ModWorldFacts candidate)
            {
                candidate=null;
                var cached=Observe(); if(cached!=null) return cached;
                if(!_db.Players.TryGetValue(actor,out var p) || p.CurrentNetId!=net ||
                    bubble==null || !bubble.MemberNetIds.Contains(net) || bubble.BubbleEpoch!=request.BubbleEpoch)
                    return Deny("The player's area has changed.",OperationReceiptStatus.Conflict);
                if(!ModWorldOperationHistory.HasRoom(_db,request.Id,request.Created.Length))
                    return Deny("World operation history is full; nothing was applied.");
                foreach(var src in request.Consumed.Concat(request.Updated))
                {
                    if(!_db.Items.TryGetValue(src.Id,out var item) || item.Placement==ItemPlacementKind.Tombstone ||
                        item.ItemRevision!=src.Revision || item.ItemRevision==uint.MaxValue ||
                        item.LifecycleRevision==uint.MaxValue) return Deny("An item has changed.",OperationReceiptStatus.Conflict);
                    bool held = (item.Placement==ItemPlacementKind.PlayerHand || item.Placement==ItemPlacementKind.PlayerBelt) &&
                        item.HolderPlayerId==actor;
                    if(!held && mods.ScopeAuthority?.Invoke(new ModStateKey {ModId=mod,Scope=ModStateScope.Item,EntityUInt=src.Id})!=net)
                        return Deny("The player is not responsible for this item.");
                    if(item.MissionIndex>=0 || IsBoundFreightItem(item) || !item.IsSold ||
                        item.AtomicMissionRecoveryFence || item.AtomicMissionFenceRevision!=0 || item.AtomicMissionFenceLifecycle!=0 ||
                        busy(src.Id) || _db.IsNativeLampSocketEndpoint(src.Id) || item.NativeSocketReleaseRevision!=0)
                        return Deny("The item is reserved by another operation.");
                }
                // Refuse to orphan attached children. Reparenting them is a separate world action.
                if(request.Consumed.Length!=0 && _db.Items.Values.Any(i=>i.Placement!=ItemPlacementKind.Tombstone &&
                    request.Consumed.Any(x=>x.Id==i.ParentItemId))) return Deny("Remove attached items first.");
                var f=new ModWorldFacts{Mod=mod,Request=request,Hash=hash,Created=PeekNextItemIds(request.Created.Length),
                    VesselIds=new Guid[request.Created.Length]};
                for(int i=0;i<f.Created.Length;++i)
                {
                    if(f.Created[i]==0 || f.Created[i]>int.MaxValue) return Deny("No available world item ID.");
                    var spawn=request.Created[i];
                    if(spawn.BoatIndex.HasValue)
                    {
                        if(!_db.TryGetVesselByBoatIndex(spawn.BoatIndex.Value,out var v)) return Deny("The selected vessel is not available.");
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
            ModWorldFacts preview;
            lock(_txLock){var denied=Stage(out preview);if(denied!=null)return denied;}
            // User/plugin policy can re-enter; it never runs inside the transaction or WAL reducer. Re-stage after it returns.
            if(PluginHooks!=null)
            {
                var policy=PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext {PlayerId=actor,ActorNetId=net,
                    OpKind=WalOpKind.ModWorldOperationV1,TotalCostOrDelta=-request.ChargeAmount,CurrencyIndex=request.ChargeRegion});
                if(policy.IsDenied) return Deny(LimitModReason(policy.Reason));
                foreach(var h in preview.State.Hooks)
                {
                    policy=PluginHooks.EvaluateBeforeModStateWrite(h);
                    if(policy.IsDenied) return Deny(LimitModReason(policy.Reason));
                }
            }
            lock(_txLock)
            {
                var denied=Stage(out var f); if(denied!=null)return denied;
                if(!f.Created.SequenceEqual(preview.Created) || f.WalletCrew!=preview.WalletCrew || f.WalletAfter!=preview.WalletAfter ||
                    !f.VesselIds.SequenceEqual(preview.VesselIds) || !f.StateBytes.SequenceEqual(preview.StateBytes))
                    return Deny("World state changed while preparing this operation.",OperationReceiptStatus.Conflict);
                var result=new Wire.Reply {Id=request.Id, Status=OperationReceiptStatus.Applied, Created=f.Created};
                var facts=EncodeModWorldFacts(f);
                if((_db.RequiredDurableFeatures & DurableWorldFeatures.ModWorldOperationsV1)==0) FenceModOperations(_db);
                if(!_wal.CanWriteDurableFeature(DurableWorldFeatures.ModWorldOperationsV1)) return Deny("World storage cannot commit this operation.");
                var effects=new ModWorldChange();
                var receipt=WalTx.CommitAndReceiptLocked(WalOpKind.ModWorldOperationV1,actor,request.Id,now,facts,Wire.Encode(result),
                    op=>ApplyModWorldFacts(actor,now,f,f.State.Apply,effects.Deltas));
                effects.Operation=receipt.OperationId; change=effects; return result;
            }
        }

        private static string LimitModReason(string text) => string.IsNullOrEmpty(text)?"Operation refused.":text.Length>120?text.Substring(0,120):text;
        private static byte[] EncodeModWorldFacts(ModWorldFacts f) => EncodeFacts(w=>{
            w.Write((byte)1); w.Write(f.Mod); byte[] q=Wire.Encode(f.Request); w.Write(q.Length); w.Write(q);
            w.Write(f.WalletCrew.ToByteArray()); w.Write(f.WalletAfter);
            for(int i=0;i<f.Created.Length;++i){w.Write(f.Created[i]);w.Write(f.VesselIds[i].ToByteArray());}
            w.Write(f.StateBytes.Length);w.Write(f.StateBytes);
        });

        internal void ReplayModWorldOperation(ModStateStore mods, WalRecord r)
        {
            if (r==null || r.PlayerId==Guid.Empty || !_db.IsDurableCommandWorld ||
                (_db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1)!=0) throw new InvalidDataException("Invalid mod world operation layout.");
            using(var stream=new MemoryStream(r.Facts,false))
            using(var b=new BinaryReader(stream))
            {
                if(b.ReadByte()!=1) throw new InvalidDataException("Unknown mod operation facts version.");
                var f=new ModWorldFacts {Mod=b.ReadUInt32()}; int len=b.ReadInt32();
                if(f.Mod==0 || len<18 || len>Wire.MaxBytes || !Wire.TryRead(b.ReadBytes(len),out f.Request) ||
                    f.Request.StatusOnly || f.Request.Id!=r.ClientRequestGuid) throw new InvalidDataException("Invalid mod operation WAL request.");
                f.Hash=Wire.IntentHash(f.Request); f.WalletCrew=new Guid(b.ReadBytes(16)); f.WalletAfter=b.ReadInt32();
                f.Created=new uint[f.Request.Created.Length];f.VesselIds=new Guid[f.Created.Length];
                for(int i=0;i<f.Created.Length;++i){f.Created[i]=b.ReadUInt32(); f.VesselIds[i]=new Guid(b.ReadBytes(16));}
                len=b.ReadInt32(); if(len<7 || len>64*1024 || len!=stream.Length-stream.Position) throw new InvalidDataException("Invalid mod state length.");
                var applyState=mods.ReplayWorldOperationState(f.Mod,f.Request.States.Length,b.ReadBytes(len));
                if(!Wire.TryRead(r.Receipt,out Wire.Reply reply) || reply.Status!=OperationReceiptStatus.Applied ||
                    reply.Id!=r.ClientRequestGuid || !reply.Created.SequenceEqual(f.Created) ||
                    !PeekNextItemIds(f.Created.Length).SequenceEqual(f.Created) ||
                    !_db.Players.ContainsKey(r.PlayerId) || !ModWorldOperationHistory.HasRoom(_db,r.ClientRequestGuid,f.Created.Length) ||
                    ModWorldOperationHistory.Find(_db,r.PlayerId,f.Mod,r.ClientRequestGuid,null)!=null) throw new InvalidDataException("Invalid mod operation receipt.");
                foreach(var item in f.Request.Consumed.Concat(f.Request.Updated))
                    if(!_db.Items.TryGetValue(item.Id,out var existing) || existing.Placement==ItemPlacementKind.Tombstone ||
                        existing.ItemRevision!=item.Revision) throw new InvalidDataException("Mod operation item preimage differs.");
                for(int i=0;i<f.Created.Length;++i)
                    if(f.Created[i]==0 || f.Created[i]>int.MaxValue || f.Request.Created[i].BoatIndex.HasValue != (f.VesselIds[i]!=Guid.Empty) ||
                        f.VesselIds[i]!=Guid.Empty && (!_db.Vessels.TryGetValue(f.VesselIds[i],out var v) || v.BoatIndex!=f.Request.Created[i].BoatIndex.Value))
                        throw new InvalidDataException("Mod operation vessel differs.");
                var q=f.Request;
                if(q.ChargeAmount>0)
                {
                    int[] wallet=f.WalletCrew==Guid.Empty?_db.Players[r.PlayerId].Currencies:
                        _db.Crews.TryGetValue(f.WalletCrew,out var c)?c.Treasury:null;
                    if(wallet==null || wallet.Length<=q.ChargeRegion || f.WalletAfter<0 ||
                        (long)f.WalletAfter+q.ChargeAmount!=wallet[q.ChargeRegion]) throw new InvalidDataException("Mod operation wallet preimage differs.");
                }
                else if(f.WalletAfter!=0 || f.WalletCrew!=Guid.Empty) throw new InvalidDataException("Unexpected wallet facts.");
                _db.Sidecars[DurableWorldLayout.FeatureSidecar]=DurableWorldLayout.Encode(_db.RequiredDurableFeatures|DurableWorldFeatures.ModWorldOperationsV1);
                ApplyModWorldFacts(r.PlayerId,r.UtcMs,f,applyState,null);
            }
        }

        private void ApplyModWorldFacts(Guid actor,long now,ModWorldFacts f,Action<long,List<ModStateDeltaEntry>> applyState,List<ModStateDeltaEntry> deltas)
        {
            var q=f.Request;
            if(q.ChargeAmount>0)
            {
                int[] w=f.WalletCrew==Guid.Empty?_db.Players[actor].Currencies:_db.Crews[f.WalletCrew].Treasury;
                w[q.ChargeRegion]=f.WalletAfter;
            }
            foreach(var x in q.Consumed)
            {
                var prev=_db.Items[x.Id];
                if(prev.Placement==ItemPlacementKind.PlayerBelt && _db.Players.TryGetValue(prev.HolderPlayerId,out var owner) && owner.BeltItemIds!=null)
                    for(int i=0;i<owner.BeltItemIds.Length;++i) if(owner.BeltItemIds[i]==x.Id) owner.BeltItemIds[i]=0;
                ApplyPluginDespawnItem(x.Id);
                prev.TombstoneReason="ModWorldOperation"; prev.ItemRevision++; prev.LastTickUtcMs=now;
            }
            foreach(var x in q.Updated)
            {
                var existing=_db.Items[x.Id];
                if(x.Amount.HasValue) existing.Amount=x.Amount.Value;
                if(x.Health.HasValue) existing.Health=x.Health.Value;
                existing.ItemRevision++; existing.LastTickUtcMs=now; existing.NativeConsumeRevision=existing.ItemRevision;
            }
            for(int i=0;i<f.Created.Length;++i)
            {
                var s=q.Created[i]; var vessel=f.VesselIds[i];
                ApplyPluginSpawnItem(f.Created[i],s.PrefabIndex,vessel==Guid.Empty?ItemPlacementKind.WorldShore:ItemPlacementKind.VesselDeck,
                    vessel,s.Pos,NormalizeQuatOrIdentity(s.Rot),Guid.Empty,Guid.Empty);
                var item=_db.Items[f.Created[i]]; item.Amount=s.Amount; item.LastTickUtcMs=now;
                item.LastConfirmedKind=vessel==Guid.Empty?SupportAnchorKind.Shore:SupportAnchorKind.Vessel;
                item.LastConfirmedPos=s.Pos; item.LastConfirmedRot=item.LocalRot;
            }
            applyState(now,deltas);
            ModWorldOperationHistory.Record(_db,actor,f.Mod,q.Id,f.Hash,f.Created);
        }
    }
}
