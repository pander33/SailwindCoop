using System;
using System.IO;
using System.Linq;
using UnityEngine;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestAdminObjectEdit(string root)
    {
        var cfg=new ServerConfig{WorldId=Guid.NewGuid().ToString("N"),DurableCommandWorld=true,UseRealStarterWorld=false};
        var identity=IdentityCrypto.GenerateIdentity();var actorId=identity.PlayerId;
        var pos=EconomyEngine.MerchantAnchor(0);var source=pos+new Vector3(1,.3f,1);var dest=source+new Vector3(2,0,0);
        var rot=new Quaternion(0,.3826834f,0,.9238795f);var run=Guid.NewGuid();uint id;
        string world=Path.Combine(root,cfg.WorldId);
        using(var setup=new WorldServerHost(world,new NullTransport(),cfg)){
            var db=setup.Database;var player=db.GetOrCreatePlayer(actorId,"Tester","");player.HasCompletedInitialSpawn=true;player.SupportPos=pos;
            var entry=AdminSpawnCatalog.Build(setup.ItemCatalog,db,null,true,false).Single(x=>x.Key=="vanilla:oakum");
            var plan=new AdminSpawnPlan(entry,ItemPlacementKind.WorldShore,Guid.Empty,0,actorId,Guid.Empty,ItemAccessMode.Personal,new[]{source});
            Assert(setup.WriteEmbeddedCheckpoint()!=null,"fixture checkpoint");setup.Checkpoints.FenceOptionalFeature(db,AdminQuarantineVault.Features);
            Assert(setup.Economy.CommitAdminSpawnBatch(actorId,run,AdminWorkbenchWire.NewOperationId(run),plan,123,out var spawn,out _,out var why),why);id=spawn.Ids.Single();
            Assert(AdminQuarantineVault.TryPlan(db,actorId,id,false,out var q,out why),why);
            Assert(setup.Economy.CommitAdminQuarantine(actorId,run,AdminWorkbenchWire.NewOperationId(run),q,124,out _,out _,out why),why);
            setup.SimulateCrashDispose();
        }
        cfg.AdminWorkbenchTesterIds.Add(actorId.ToString("N"));
        var transport=new ModApiSmokeTransport();
        using(var host=new WorldServerHost(world,transport,cfg)){
            var db=host.Database;
            uint net=AuthenticateModClient(host,transport,212,identity,"Tester",Array.Empty<ModRegistrationRecord>(),out var bad,
                coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(hello,offer)=>{hello.AdminWorkbenchV1=true;hello.AdminQuarantineV1=offer.AdminQuarantineV1;});
            Assert(!bad,"test peer");var actor=host.Sessions.ByNetId[net];actor.SupportsDedicatedCaulk=true;
            db.Players[actorId].HasCompletedInitialSpawn=true;db.Players[actorId].SupportPos=pos;
            SendModWireMsg(host,212,new PlayerStateMsg{NetId=net,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity});host.Tick(host.ClockMs+500L);
            transport.Sent.Clear();
            SendModWireMsg(host,212,AdminWorkbenchWire.PackRequest(new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=AdminWorkbenchPhase.Discover}));
            var envelope=transport.Sent.Select(x=>x.Msg).OfType<WorldAdminEnvelopeMsg>().Single(m=>m.SubType==AdminWorkbenchWire.ReplySubtype);
            Assert(AdminWorkbenchWire.TryReadReply(envelope,out var grant)&&grant.Actions.Contains(AdminObjectEditWire.Inspect)&&
                !grant.Actions.Contains(AdminObjectEditWire.Move)&&!grant.Actions.Contains(AdminObjectEditWire.Duplicate)&&!grant.Actions.Contains(AdminObjectEditWire.Surface),"ordinary world's Discover exposed LAB writes or omitted typed inspection");
            var item=db.Items[id];var next=db.NextItemId;var count=db.Items.Count;
            var bubble=host.Clusterer.CurrentBubbles[actor.Routing.BubbleId];
            var reference=new AdminTargetRef(AdminTargetKind.Item,Guid.Parse(db.WorldId),db.WorldEpoch,numericId:id,prefabIndex:166,
                revision:item.ItemRevision,lifecycleRevision:item.LifecycleRevision,bubbleId:actor.Routing.BubbleId,bubbleEpoch:actor.Routing.BubbleEpoch,leaderNetId:bubble.LeaderNetId,poseEpoch:actor.PlayerPoseEpoch);
            var wrongItem=new AdminTargetRef(AdminTargetKind.Item,Guid.Parse(db.WorldId),db.WorldEpoch,numericId:id+1,prefabIndex:166,
                revision:item.ItemRevision,lifecycleRevision:item.LifecycleRevision,bubbleId:actor.Routing.BubbleId,bubbleEpoch:actor.Routing.BubbleEpoch,leaderNetId:bubble.LeaderNetId);
            Assert(AdminObjectEditWire.MatchesMoveInspection(reference,new AdminObjectEditWire.Pose(reference,source,rot,true))&&
                !AdminObjectEditWire.MatchesMoveInspection(reference,new AdminObjectEditWire.Pose(wrongItem,source,rot,true)),"uncertain receipt may only be acknowledged after authoritative read of exact same item");
            AdminWorkbenchRequest Req(Vector3 p)=>new AdminWorkbenchRequest{ActionId=AdminObjectEditWire.Move,RunId=run,
                OperationId=AdminWorkbenchWire.NewOperationId(run),Payload=AdminObjectEditWire.Encode(new AdminObjectEditWire.Pose(reference,p,rot,true))};
            var request=Req(dest);
            Assert(!AdminObjectEditWire.Read(request.Payload.Concat(new byte[]{1}).ToArray(),out _),"trailing wire data");
            Assert(host.PrepareEditorMove(actor,Req(source+new Vector3(9,0,0))).Reply.Code==AdminWorkbenchCode.Conflict,"range fence");
            var prepared=host.PrepareEditorMove(actor,request);
            Assert(prepared.Reply.Code==AdminWorkbenchCode.Prepared,"move preview: "+prepared.Reply.Message);
            Assert(db.NextItemId==next&&db.Items.Count==count&&AdminQuarantineVault.Contains(db,id),"preview mutated item");
            var abandoned=prepared;
            bool Released(AdminWorkbenchPrepared preview)
            {
                var flags=System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance;
                var state=preview.State;var w=state.GetType().GetField("Witness",flags).GetValue(state);
                var challenge=(AdminObjectEditWire.Challenge)w.GetType().GetField("Challenge",flags).GetValue(w);
                var active=(System.Collections.IDictionary)typeof(WorldServerHost).GetField("_editorWitnesses",flags).GetValue(host);
                return !active.Contains(challenge.Nonce)&&w.GetType().GetField("Plan",flags).GetValue(w)==null&&w.GetType().GetField("Actor",flags).GetValue(w)==null&&
                    state.GetType().GetField("Plan",flags).GetValue(state)==null;
            }
            Assert(host.ApplyAdminQuarantine(actor,request,prepared.State).Code==AdminWorkbenchCode.Conflict&&AdminQuarantineVault.Contains(db,id),"bare destination without a fresh native support witness was applied");
            AdminObjectEditWire.Challenge ReadChallenge(AdminWorkbenchPrepared preview){
                Assert(AdminObjectEditWire.ReadChallenge(preview.Reply.Payload,out var ch),"missing exact surface challenge: "+preview.Reply.Code+" / "+preview.Reply.Message);return ch;
            }
            AdminWorkbenchReply Prove(WorldClientSession current,AdminObjectEditWire.Challenge ch)=>host.SubmitEditorSurface(current,new AdminWorkbenchRequest{
                ActionId=AdminObjectEditWire.Surface,RunId=ch.Run,Payload=AdminObjectEditWire.EncodeProof(new AdminObjectEditWire.SurfaceProof(ch,1,ch.Pose.Position-Vector3.up*.3f,Vector3.up))});
            // A destination, nonce or actor pose epoch different from the prepared
            // challenge must never authorize the commit.
            var challenge=ReadChallenge(prepared);
            Assert(AdminObjectEditWire.MatchesMovePreview(prepared.Reply.Payload,request.Payload,request.RunId,request.OperationId,out _)&&
                !AdminObjectEditWire.MatchesMovePreview(prepared.Reply.Payload,Req(dest+Vector3.right).Payload,request.RunId,request.OperationId,out _)&&
                !AdminObjectEditWire.MatchesMovePreview(prepared.Reply.Payload,request.Payload,request.RunId,Guid.NewGuid(),out _),"late or changed move preview accepted");
            Assert(Prove(actor,new AdminObjectEditWire.Challenge(challenge.Pose,challenge.Run,challenge.Operation,Guid.NewGuid())).Code==AdminWorkbenchCode.Conflict,"forged nonce accepted");
            Assert(Prove(actor,new AdminObjectEditWire.Challenge(new AdminObjectEditWire.Pose(challenge.Pose.Target,dest+Vector3.right,rot,true),challenge.Run,challenge.Operation,challenge.Nonce)).Code==AdminWorkbenchCode.Conflict,"wrong pose accepted");
            uint actualLeader=bubble.LeaderNetId;bubble.LeaderNetId=actualLeader+1;
            Assert(Prove(actor,challenge).Code==AdminWorkbenchCode.Conflict,"authenticated former leader proof accepted");bubble.LeaderNetId=actualLeader;
            uint previousEpoch=actor.PlayerPoseEpoch;actor.PlayerPoseEpoch++;
            Assert(Prove(actor,challenge).Code==AdminWorkbenchCode.Conflict,"stale pose epoch accepted");actor.PlayerPoseEpoch=previousEpoch; // restore fixture state, never production logic
            reference=new AdminTargetRef(AdminTargetKind.Item,Guid.Parse(db.WorldId),db.WorldEpoch,numericId:id,prefabIndex:166,
                revision:item.ItemRevision,lifecycleRevision:item.LifecycleRevision,bubbleId:actor.Routing.BubbleId,bubbleEpoch:actor.Routing.BubbleEpoch,leaderNetId:bubble.LeaderNetId,poseEpoch:actor.PlayerPoseEpoch);
            request=Req(dest);prepared=host.PrepareEditorMove(actor,request);challenge=ReadChallenge(prepared);
            Assert(Prove(actor,challenge).Code==AdminWorkbenchCode.Ok&&Prove(actor,challenge).Code==AdminWorkbenchCode.Conflict,"fresh proof must be accepted exactly once");
            System.Threading.Thread.Sleep(2600); // real monotonic native-proof deadline, not simulation/game time
            host.Tick(host.ClockMs+500L);SendModWireMsg(host,212,new PlayerStateMsg{NetId=net,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity});host.Tick(host.ClockMs+550L);
            Assert(Released(prepared),"normal Tick retained expired surface proof, archived plan or actor");
            bubble=host.Clusterer.CurrentBubbles[actor.Routing.BubbleId];reference=new AdminTargetRef(AdminTargetKind.Item,Guid.Parse(db.WorldId),db.WorldEpoch,numericId:id,prefabIndex:166,revision:item.ItemRevision,lifecycleRevision:item.LifecycleRevision,bubbleId:actor.Routing.BubbleId,bubbleEpoch:actor.Routing.BubbleEpoch,leaderNetId:bubble.LeaderNetId,poseEpoch:actor.PlayerPoseEpoch);
            Assert(host.ApplyAdminQuarantine(actor,request,prepared.State).Code==AdminWorkbenchCode.Conflict&&AdminQuarantineVault.Contains(db,id),"expired geometry proof applied");
            request=Req(dest);prepared=host.PrepareEditorMove(actor,request);
            Assert(Prove(actor,ReadChallenge(prepared)).Code==AdminWorkbenchCode.Ok,"renewed proof after expiry");
            var pending=new ItemRecord{ItemId=db.AllocateItemId(),PrefabIndex=80,Placement=ItemPlacementKind.WorldShore,LocalPos=dest};
            var pendingSale=pending.Clone();pendingSale.Placement=ItemPlacementKind.Tombstone;pendingSale.BeforeSale=pending;
            db.Items.Add(pendingSale.ItemId,pendingSale);transport.Sent.Clear();
            Assert(host.ApplyAdminQuarantine(actor,request,prepared.State).Code==AdminWorkbenchCode.Conflict&&AdminQuarantineVault.Contains(db,id)&&transport.Sent.Count==0,
                "sale preimage intersected destination");db.Items.Remove(pendingSale.ItemId);
            // The old spot can become occupied after the hide, even by a pending sale preimage.
            // Restoring there is unsafe; moving the hidden target elsewhere does not use that spot.
            pending.LocalPos=source;
            db.Items.Add(pendingSale.ItemId,pendingSale);
            Assert(!AdminQuarantineVault.TryPlan(db,actorId,id,true,out _,out var blockedReason)&&
                blockedReason.Contains("original position"),"ordinary restore must reject occupied source");
            transport.Sent.Clear();
            var inspectId=Guid.NewGuid();
            SendModWireMsg(host,212,AdminWorkbenchWire.PackRequest(new AdminWorkbenchRequest{
                RequestId=inspectId,RunId=grant.RunId,Phase=AdminWorkbenchPhase.Query,
                ActionId=AdminObjectEditWire.Inspect,Payload=BitConverter.GetBytes(id)}));
            var inspected=transport.Sent.Select(x=>x.Msg).OfType<WorldAdminEnvelopeMsg>()
                .Where(x=>x.SubType==AdminWorkbenchWire.ReplySubtype).Select(x=>AdminWorkbenchWire.TryReadReply(x,out var reply)?reply:null)
                .Single(x=>x?.RequestId==inspectId);
            Assert(inspected.Code==AdminWorkbenchCode.Ok&&AdminObjectEditWire.Read(inspected.Payload,out var shown)&&
                shown.Hidden&&shown.Target.NumericId==id,"cannot inspect hidden target while old spot is occupied: "+inspected.Message);
            request=Req(dest);prepared=host.PrepareEditorMove(actor,request);
            Assert(Prove(actor,ReadChallenge(prepared)).Code==AdminWorkbenchCode.Ok,"renewed proof");
            var result=host.ApplyAdminQuarantine(actor,request,prepared.State);
            Assert(result.Code==AdminWorkbenchCode.Applied,"restore move: "+result.Message);
            Assert(ReferenceEquals(db.Items[pendingSale.ItemId],pendingSale)&&pendingSale.Placement==ItemPlacementKind.Tombstone&&
                ReferenceEquals(pendingSale.BeforeSale,pending)&&pending.LocalPos.Equals(source),"moving touched the pending sale at the old location");
            db.Items.Remove(pendingSale.ItemId); // fixture only
            var after=db.Items[id];Assert(!AdminQuarantineVault.Contains(db,id)&&after.LocalPos.Equals(dest)&&after.LocalRot.Equals(rot)&&
                after.LastConfirmedPos.Equals(dest)&&after.LastConfirmedRot.Equals(rot)&&after.Amount==200&&after.OwnerPlayerId==actorId&&
                after.LifecycleRevision==item.LifecycleRevision+1&&after.ItemRevision==item.ItemRevision+1&&after.ItemId==id,"move lost identity or durable fields");
            var packets=transport.Sent.Where(x=>x.SessionId==212).Select(x=>x.Msg).ToList();
            int floor=packets.FindIndex(m=>m is WorldAdminEnvelopeMsg env&&AdminQuarantineWire.ReadProjection(env,out var t)&&!t.Hidden&&t.Id==id&&t.Revision==after.ItemRevision);
            int body=packets.FindIndex(m=>m is SpawnObjectMsg obj&&(uint)obj.InstanceId==id&&obj.IsBaselineItem&&obj.Revision==after.ItemRevision&&obj.Pos.Equals(dest)&&obj.Rot.Equals(rot));
            Assert(floor>=0&&body>floor,"missing authenticated floor before destination projection");
            transport.Sent.Clear();Assert(host.StatusAdminQuarantine(actor,request).Code==AdminWorkbenchCode.Applied&&transport.Sent.Count==0,"receipt republished");
            Assert(host.ApplyAdminQuarantine(actor,request,prepared.State).Code==AdminWorkbenchCode.Applied&&transport.Sent.Count==0&&db.Items.Count==count,"duplicate apply");
            // Duplicate never clones the source's remaining amount, and an unchanged
            // semantic revision does not let a stale source position pass Apply.
            var liveRef=new AdminTargetRef(AdminTargetKind.Item,Guid.Parse(db.WorldId),db.WorldEpoch,numericId:id,prefabIndex:166,
                revision:after.ItemRevision,lifecycleRevision:after.LifecycleRevision,bubbleId:actor.Routing.BubbleId,bubbleEpoch:actor.Routing.BubbleEpoch,leaderNetId:bubble.LeaderNetId,poseEpoch:actor.PlayerPoseEpoch);
            AdminWorkbenchRequest Duplicate()=>new AdminWorkbenchRequest{ActionId=AdminObjectEditWire.Duplicate,RunId=run,
                OperationId=AdminWorkbenchWire.NewOperationId(run),Payload=liveRef.Encode()};
            after.Amount=12;var dup=Duplicate();var dupPreview=host.PrepareEditorDuplicate(actor,dup);
            Assert(dupPreview.Reply.Code==AdminWorkbenchCode.Prepared,"duplicate preview: "+dupPreview.Reply.Message);
            after.LocalPos+=new Vector3(.1f,0,0);
            Assert(host.ApplyEditorDuplicate(actor,dup,dupPreview.State).Code==AdminWorkbenchCode.Conflict&&db.Items.Count==count,"unchanged-revision pose drift duplicated source");
            after.LocalPos=dest;dup=Duplicate();dupPreview=host.PrepareEditorDuplicate(actor,dup);
            Assert(dupPreview.Reply.Code==AdminWorkbenchCode.Prepared,"fresh duplicate preview: "+dupPreview.Reply.Message);
            Assert(AdminObjectEditWire.ReadDuplicatePreview(dupPreview.Reply.Payload,out var duplicateTarget,out var factoryPreview)&&duplicateTarget.Encode().SequenceEqual(dup.Payload)&&factoryPreview.Owner==AdminSpawnOwner.Personal,"duplicate preview must bind source, factory owner and exact frame");
            Assert(AdminObjectEditWire.MatchesDuplicatePreview(dupPreview.Reply.Payload,dup.Payload,out _)&&!AdminObjectEditWire.MatchesDuplicatePreview(dupPreview.Reply.Payload,reference.Encode(),out _),"stale selected duplicate target accepted");
            var dupResult=host.ApplyEditorDuplicate(actor,dup,dupPreview.State);
            bool idsRead=AdminSpawnWire.TryReadIds(dupResult.Payload,out var ids);
            Assert(dupResult.Code==AdminWorkbenchCode.Applied&&idsRead&&ids.Length==1&&ids[0]!=id&&
                db.Items[ids[0]].Amount==200&&after.Amount==12&&db.Items.Count==count+1,"duplicate copied source state or ID");
            Assert(host.ApplyEditorDuplicate(actor,dup,dupPreview.State).Code==AdminWorkbenchCode.Unknown&&db.Items.Count==count+1,"action-blind durable factory receipt mislabeled or duplicate applied twice");
            var statusReq=new AdminWorkbenchRequest{ActionId=AdminSpawnWire.Spawn,RunId=dup.RunId,OperationId=dup.OperationId,Phase=AdminWorkbenchPhase.Status};
            var factoryStatus=(AdminWorkbenchReply)typeof(WorldServerHost).GetMethod("StatusAdminItemSpawn",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)
                .Invoke(host,new object[]{actor,statusReq});
            Assert(factoryStatus.Code==AdminWorkbenchCode.Applied&&factoryStatus.Message.Contains("Initiating action is not recorded")&&
                AdminSpawnWire.TryReadIds(factoryStatus.Payload,out var checkedIds)&&checkedIds.SequenceEqual(ids),"factory fallback must preserve exact IDs without naming the original action");
            // Persist the test source's actual original value for the later WAL replay
            // assertion; the deliberate runtime-only scalar variation is discarded.
            after.Amount=200;
            // Every old connection (including the issuer) must leave before the
            // moved ID can be restored. The rejected attempt does not change it.
            var hideReq=new AdminWorkbenchRequest{ActionId=AdminQuarantineWire.Hide,RunId=run,OperationId=AdminWorkbenchWire.NewOperationId(run),
                Payload=AdminQuarantineWire.TargetBytes(new AdminQuarantineWire.Target(id,after.ItemRevision,after.LifecycleRevision,false))};
            var hide=host.PrepareAdminQuarantine(actor,hideReq);
            Assert(hide.Reply.Code==AdminWorkbenchCode.Prepared,"second hide: "+hide.Reply.Message);
            Assert(host.ApplyAdminQuarantine(actor,hideReq,hide.State).Code==AdminWorkbenchCode.Applied,"second hide commit");
            var hidden=db.Items[id];
            var movedAgain=dest+new Vector3(1,0,0);
            AdminWorkbenchRequest NewMove(WorldClientSession current){
                var b=host.Clusterer.CurrentBubbles[current.Routing.BubbleId];
                var target=new AdminTargetRef(AdminTargetKind.Item,Guid.Parse(db.WorldId),db.WorldEpoch,numericId:id,prefabIndex:166,
                    revision:hidden.ItemRevision,lifecycleRevision:hidden.LifecycleRevision,bubbleId:current.Routing.BubbleId,bubbleEpoch:current.Routing.BubbleEpoch,leaderNetId:b.LeaderNetId,poseEpoch:current.PlayerPoseEpoch);
                return new AdminWorkbenchRequest{ActionId=AdminObjectEditWire.Move,RunId=run,OperationId=AdminWorkbenchWire.NewOperationId(run),
                    Payload=AdminObjectEditWire.Encode(new AdminObjectEditWire.Pose(target,movedAgain,rot,true))};
            }
            var denied=host.PrepareEditorMove(actor,NewMove(actor));
            Assert(denied.Reply.Code==AdminWorkbenchCode.Conflict&&denied.Reply.Message.Contains("rejoin")&&AdminQuarantineVault.Contains(db,id),"moved restore bypassed reconnect barrier");
            host.OnPeerDisconnected(212,"reconnect fixture");
            System.Threading.Thread.Sleep(300);host.Tick(host.ClockMs+500L);
            Assert(Released(abandoned),"normal Tick retained abandoned disconnected challenge and its archived plan/actor");
            net=AuthenticateModClient(host,transport,213,identity,"Tester",Array.Empty<ModRegistrationRecord>(),out bad,
                coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(hello,offer)=>{hello.AdminWorkbenchV1=true;hello.AdminQuarantineV1=offer.AdminQuarantineV1;});
            Assert(!bad,"rejoin");actor=host.Sessions.ByNetId[net];actor.SupportsDedicatedCaulk=true;db.Players[actorId].HasCompletedInitialSpawn=true;db.Players[actorId].SupportPos=pos;
            SendModWireMsg(host,213,new PlayerStateMsg{NetId=net,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity});host.Tick(host.ClockMs+500L);
            var reqAgain=NewMove(actor);var previewAgain=host.PrepareEditorMove(actor,reqAgain);
            Assert(previewAgain.Reply.Code==AdminWorkbenchCode.Prepared,"restore after reconnect: "+previewAgain.Reply.Message);
            Assert(Prove(actor,ReadChallenge(previewAgain)).Code==AdminWorkbenchCode.Ok,"new leader proof after reconnect");
            Assert(host.ApplyAdminQuarantine(actor,reqAgain,previewAgain.State).Code==AdminWorkbenchCode.Applied&&db.Items[id].LocalPos.Equals(movedAgain),"move after reconnect failed");
            dest=movedAgain;
            host.SimulateCrashDispose();
        }
        // Synthetic unmarked storage fixture only. A certified LAB cannot be reopened.
        using(var recovered=new WorldServerHost(world,new NullTransport(),cfg)){
            var item=recovered.Database.Items[id];Assert(item.LocalPos.Equals(dest)&&item.LocalRot.Equals(rot)&&item.OwnerPlayerId==actorId&&item.Amount==200&&
                !AdminQuarantineVault.Contains(recovered.Database,id),"WAL replay lost moved restore");
        }
    }
}
