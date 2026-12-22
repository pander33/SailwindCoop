using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Wire = SailwindCoop.Net.ModWorldOperationWire;

internal static partial class Program
{
    private static void ExerciseWorldOperation(string root)
    {
        Guid run=Guid.NewGuid();
        var cfg = new ServerConfig {WorldId="v5-world-operation",WorldName="Transactions",Port=0,UseRealStarterWorld=false,
            ShareMods=false,DurableCommandWorld=true,DurableNativeConsumptionV1=true,CrewMode=ServerConfig.CrewModeSoloTeams,
            CheckpointIntervalSeconds=600};
        var a=IdentityCrypto.GenerateIdentity();var b=IdentityCrypto.GenerateIdentity();
        var registration=MakeModRec(V5Guid,ModRequirementPolicy.ClientOptional);
        registration.Flags |= Wire.RegistrationFlag | ModScopeWire.ScopeAwareRegistration;
        uint mod=registration.ModId;
        var t=new ModApiSmokeTransport();
        var host=V5Host(root,t,null,cfg);
        ushort boat=host.Database.Vessels.Values.First().BoatIndex;
        uint first=0,second=0;
        uint Join(uint sid,ClientIdentity who)
        {
            var net=AuthenticateModClient(host,t,sid,who,"Sailor"+sid,new[]{registration},out var rejected,null,
                gameVersion:"1.0.5",coreFeatures:HelloExtClientFeatures.NativeConsumptionV1,nativeDomains:NativeDomainContract.Meals);
            Assert(net!=0 && !rejected,"V5 client admitted: "+string.Join(";",t.Disconnects.Select(x=>x.Detail)));
            Assert((V5Ack(t,sid).EffectiveModApis.Single(x=>x.ModId==mod).NegotiatedFlags&Wire.NegotiatedFlag)!=0,"V5 feature negotiated.");
            return net;
        }
        Wire.Reply Send(uint sid,Wire.Request q)
        {
            int before=t.Sent.Count;
            SendModWireMsg(host,sid,new ModPacketReliableMsg {RoutingTarget=ModRoutingTarget.ToWorldServer,
                ModId=mod,MessageId=Wire.RequestId,Payload=Wire.Encode(q)});
            var packet=t.Sent.Skip(before).Where(p=>p.SessionId==sid).Select(p=>p.Msg).OfType<ModPacketReliableMsg>().LastOrDefault(p=>p.MessageId==Wire.ResponseId);
            Assert(packet!=null && packet.PeerNetId==1,"Expected a WorldServer reply.");
            if(!Wire.TryRead(packet.Payload,out Wire.Reply response))throw new Exception("Invalid v5 reply.");return response;
        }
        try
        {
            uint netA=Join(10,a),netB=Join(11,b);
            var pA=host.Database.Players[a.PlayerId]; pA.Currencies[0]=1000;
            var pB=host.Database.Players[b.PlayerId]; pB.Currencies[0]=1000;
            pA.SupportKind=pB.SupportKind=SupportAnchorKind.Shore;
            pA.SupportPos=pB.SupportPos=Vector3.zero;
            host.StepClustering(500000L,forceRun:true);
            uint epoch=host.Clusterer.CurrentBubbles.Values.Single(x=>x.MemberNetIds.Contains(netA)).BubbleEpoch;
            const uint remove=780,update=781;
            host.Database.Items[remove]=new ItemRecord {ItemId=remove,PrefabIndex=89,Placement=ItemPlacementKind.PlayerBelt,HolderPlayerId=a.PlayerId};
            pA.BeltItemIds[1]=remove;
            host.Database.Items[update]=new ItemRecord {ItemId=update,PrefabIndex=93,Placement=ItemPlacementKind.PlayerHand,HolderPlayerId=a.PlayerId};
            host.WriteEmbeddedCheckpoint(); // persist native preimages; the next restart must recover only the compound WAL frame.
            Assert((host.Database.RequiredDurableFeatures & DurableWorldFeatures.ModWorldOperationsV1)==0,"No marker before first operation.");
            var q=new Wire.Request {Id=run,BubbleEpoch=epoch,Consumed=new[]{new Wire.Item {Id=remove,Revision=1}},
                Updated=new[]{new Wire.Item {Id=update,Revision=1,Amount=3,Health=60}},ChargeRegion=0,ChargeAmount=500,
                Created=new[]{new Wire.Spawn{PrefabIndex=82,Pos=Vector3.zero,Rot=Quaternion.identity,Amount=1},
                    new Wire.Spawn{PrefabIndex=80,BoatIndex=boat,Rot=Quaternion.identity,Amount=2}},
                States=new[]{new Wire.State { Write=new ModStateWriteOp {Scope=ModStateScope.Global,KeyId=21,WritePolicy=ModWritePolicy.TransactionalCasOnly,
                    OpFlags=ModStateOpFlags.Persistent|ModStateOpFlags.CheckExpectedRevision,Value=new byte[]{8}}},new Wire.State{CreatedIndex=1,
                    Write=new ModStateWriteOp {Scope=ModStateScope.Item,KeyId=22,WritePolicy=ModWritePolicy.ScopeAuthorityOnly,Value=new byte[]{7}}}}
            };
            var cheap=new Wire.Request{Id=Guid.NewGuid(),BubbleEpoch=epoch,ChargeRegion=0,ChargeAmount=2000};
            var tooExpensive=Send(10,cheap); Assert(tooExpensive.Status==OperationReceiptStatus.Rejected && pA.Currencies[0]==1000,
                "Insufficient funds change nothing: "+tooExpensive.Error);
            q.Updated[0].Revision=999; Assert(Send(10,q).Status==OperationReceiptStatus.Conflict && host.Database.Items[remove].Placement==ItemPlacementKind.PlayerBelt &&
                pA.Currencies[0]==1000,"Stale source cannot partially charge or consume."); q.Updated[0].Revision=1;
            var applied=Send(10,q);Assert(applied.Status==OperationReceiptStatus.Applied,"Compound request applied: "+applied.Error);
            Assert(applied.Created.Length==2 && (host.Database.RequiredDurableFeatures&DurableWorldFeatures.ModWorldOperationsV1)!=0,"World elected durable mod operations.");
            first=applied.Created[0];second=applied.Created[1];
            Assert(host.Database.Items[first].PrefabIndex==82 && host.Database.Items[second].PrefabIndex==80 &&
                host.Database.Items[second].Placement==ItemPlacementKind.VesselDeck && host.Database.Items[update].Amount==3 &&
                host.Database.Items[update].Health==60 && host.Database.Items[update].Placement==ItemPlacementKind.PlayerHand &&
                pA.Currencies[0]==500 && pA.BeltItemIds[1]==0 && host.Database.Items[remove].Placement==ItemPlacementKind.Tombstone,"Item, custody, wallet and belt changed once.");
            Assert(host.ModApi.TryGetGlobal(mod,21,out var global,out _) && global.Single()==8 &&
                host.ModApi.TryGetItem(second,mod,22,out var state,out _) && state.Single()==7,"New-ID and global mod state changed together.");
            var messages=t.Sent.Where(x=>x.SessionId==11).Select(x=>x.Msg).ToArray();
            Assert(messages.OfType<DespawnObjectMsg>().Any(x=>x.InstanceId==(int)remove) &&
                messages.OfType<BubbleControlEnvelopeMsg>().Any(x=>x.SubType==NativeConsumptionWire.PublicItem &&
                    NativeConsumptionWire.TryItem(x.Payload,out var u) && u.Item==update && u.Amount==3) &&
                messages.OfType<ModStateDeltaMsg>().Any(x=>x.Entries.Any(e=>e.KeyId==21)),
                "Second client saw the removal, non-positional hand update and state change.");
            q.Updated[0].Revision=2;q.BubbleEpoch++;Assert(Send(10,q).Created.SequenceEqual(applied.Created) && pA.Currencies[0]==500,"Retry returns old IDs, no new debit.");
            q.ChargeAmount++; Assert(Send(10,q).Status==OperationReceiptStatus.Conflict,"Different terms, same ID: conflict.");
            var compete=new Wire.Request{Id=Guid.NewGuid(),BubbleEpoch=epoch,ChargeRegion=0,ChargeAmount=100,States=new[]{q.States[0]}};
            Assert(Send(11,compete).Status==OperationReceiptStatus.Conflict && pB.Currencies[0]==1000,"Losing a state CAS does not spend the second player's money.");
        }
        finally {host.SimulateCrashDispose();}
        t=new ModApiSmokeTransport();host=V5Host(root,t,null,cfg);
        try
        {
            Assert(host.ReplayedWalRecords>0 && host.Database.Players[a.PlayerId].Currencies[0]==500 &&
                host.Database.Items[781].Health==60 && host.ModApi.TryGetItem(second,mod,22,out var value,out _) && value.Single()==7,
                "Crash replay recovered wallet, item, state and receipt from the same frame.");
            Join(12,a);
            var q=new Wire.Request{Id=run,StatusOnly=true};
            ulong cut=host.Database.LastOperationId;var result=Send(12,q);
            Assert(result.Status==OperationReceiptStatus.Applied && result.Created.SequenceEqual(new[]{first,second}) &&
                cut==host.Database.LastOperationId,"Read-only status after reconnect needs no new frame.");
        }
        finally {host.Dispose();}
    }
}
