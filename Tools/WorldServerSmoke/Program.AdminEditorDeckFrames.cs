using System;
using System.IO;
using System.Linq;
using UnityEngine;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestAdminEditorDeckFrames(string root)
    {
        var cfg=new ServerConfig{WorldId=Guid.NewGuid().ToString("N"),DurableCommandWorld=true,UseRealStarterWorld=false};
        var transport=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),transport,cfg);
        var db=host.Database;var identity=IdentityCrypto.GenerateIdentity();var run=Guid.NewGuid();
        var player=db.GetOrCreatePlayer(identity.PlayerId,"Deck tester","");
        var shore=EconomyEngine.MerchantAnchor(0);player.HasCompletedInitialSpawn=true;player.SupportPos=shore;
        var vessel=db.Vessels.Values.First();vessel.PrefabIndex=10;
        var entry=AdminSpawnCatalog.Build(host.ItemCatalog,db,null,true,false).Single(e=>e.Key=="vanilla:oakum");
        // On the surveyed dhow the hull child is yawed -90 degrees and raised 1.55 m.
        // (12,0,0) in the player's hull frame is (0,1.55,12) in the item's body frame.
        var hullPose=new Vector3(12,0,0);var sourceBody=new Vector3(0,1.55f,13);
        var destBody=sourceBody+Vector3.forward*2;
        var plan=new AdminSpawnPlan(entry,ItemPlacementKind.VesselDeck,vessel.VesselId,vessel.Generation,
            identity.PlayerId,Guid.Empty,ItemAccessMode.Personal,new[]{sourceBody});
        Assert(host.WriteEmbeddedCheckpoint()!=null,"deck fixture checkpoint");host.Checkpoints.FenceOptionalFeature(db,AdminQuarantineVault.Features);
        Assert(host.Economy.CommitAdminSpawnBatch(identity.PlayerId,run,AdminWorkbenchWire.NewOperationId(run),plan,123,out var spawn,out _,out var why),why);
        uint id=spawn.Ids.Single();
        Assert(AdminQuarantineVault.TryPlan(db,identity.PlayerId,id,false,out var hide,out why),why);
        Assert(host.Economy.CommitAdminQuarantine(identity.PlayerId,run,AdminWorkbenchWire.NewOperationId(run),hide,124,out _,out _,out why),why);
        uint net=AuthenticateModClient(host,transport,215,identity,"Deck tester",Array.Empty<ModRegistrationRecord>(),out var bad,
            coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(hello,offer)=>{hello.AdminWorkbenchV1=true;hello.AdminQuarantineV1=offer.AdminQuarantineV1;});
        Assert(!bad,"deck peer admission");var actor=host.Sessions.ByNetId[net];actor.SupportsDedicatedCaulk=true;
        var shorePose=new PlayerStateMsg{NetId=net,Frame=CoordFrame.World,Pos=shore,Rot=Quaternion.identity};
        SendModWireMsg(host,215,shorePose);host.Tick(host.ClockMs+500L);
        AdminSpawnPreview PreviewFactory()
        {
            var req=new AdminWorkbenchRequest{ActionId=AdminSpawnWire.Spawn,RunId=run,OperationId=AdminWorkbenchWire.NewOperationId(run),
                Payload=AdminSpawnWire.EncodeSpawn(new AdminSpawnInput{Key=entry.Key,Count=1,Owner=AdminSpawnOwner.Personal})};
            var prepared=host.PrepareAdminItemSpawn(actor,req);
            Assert(prepared.Reply.Code==AdminWorkbenchCode.Prepared,"factory preview: "+prepared.Reply.Message);
            Assert(AdminSpawnWire.TryReadPreview(prepared.Reply.Payload,out var result),"factory preview payload");return result;
        }
        var grid=new Vector3(0,.3f,1.3f);
        var shorePreview=PreviewFactory();
        Assert(shorePreview.VesselId==Guid.Empty&&(shorePreview.Positions.Single()-(shore+grid)).sqrMagnitude<.0001f,"shore positions must remain origin-stable real");
        var bubble=host.Clusterer.CurrentBubbles[actor.Routing.BubbleId];
        vessel.AssignedBubbleId=bubble.BubbleId;vessel.SimState=VesselSimState.Simulated;
        actor.AboardBoatIndex=vessel.BoatIndex;actor.MirrorPoseVessel=vessel.VesselId;actor.MirrorPoseGeneration=vessel.Generation;
        player=db.Players[actor.PlayerId];player.HasCompletedInitialSpawn=true;player.SupportKind=SupportAnchorKind.Vessel;player.SupportVesselId=vessel.VesselId;
        void Pose(Vector3 hull){actor.MirrorPose=player.SupportPos=hull;}
        var hidden=db.Items[id];
        var target=new AdminTargetRef(AdminTargetKind.Item,Guid.Parse(db.WorldId),db.WorldEpoch,numericId:id,prefabIndex:166,boatIndex:vessel.BoatIndex,
            revision:hidden.ItemRevision,lifecycleRevision:hidden.LifecycleRevision,vesselId:vessel.VesselId,generation:vessel.Generation,
            bubbleId:bubble.BubbleId,bubbleEpoch:bubble.BubbleEpoch,leaderNetId:bubble.LeaderNetId,poseEpoch:actor.PlayerPoseEpoch);
        AdminWorkbenchRequest move=null;
        AdminWorkbenchPrepared Prepare(Vector3 dest)=>host.PrepareEditorMove(actor,move=new AdminWorkbenchRequest{ActionId=AdminObjectEditWire.Move,RunId=run,
            OperationId=AdminWorkbenchWire.NewOperationId(run),Payload=AdminObjectEditWire.Encode(new AdminObjectEditWire.Pose(target,dest,Quaternion.identity,true))});
        Pose(hullPose);
        var deckPreview=PreviewFactory();
        Assert(deckPreview.VesselId==vessel.VesselId&&(deckPreview.Positions.Single()-(new Vector3(0,1.55f,12)+grid)).sqrMagnitude<.0001f,
            "factory preview persisted the player hull anchor as if it were body local");
        var result=Prepare(destBody);
        Assert(result.Reply.Code==AdminWorkbenchCode.Prepared,"near actor and deck item are in different local frames: "+result.Reply.Message);
        // Same raw coordinates are NOT the same physical position. The canonical source must block.
        Pose(sourceBody);
        Assert(Prepare(sourceBody).Reply.Code==AdminWorkbenchCode.Conflict,"compared owner hull coordinates directly with a body-local item");
        // Source is 14 m from the owner but the destination is 18 m. Check the destination independently.
        Pose(new Vector3(-1,0,0));
        Assert(Prepare(sourceBody+Vector3.forward*4).Reply.Code==AdminWorkbenchCode.Conflict,"out-of-reach body-local destination accepted");
        Pose(hullPose);vessel.PrefabIndex=777;
        Assert(Prepare(destBody).Reply.Code==AdminWorkbenchCode.Conflict,"unknown hull transform treated as identity");
        Assert(AdminQuarantineVault.Contains(db,id),"a geometry check changed the archived item");
        vessel.PrefabIndex=10;
        var fresh=Prepare(destBody);
        Assert(fresh.Reply.Code==AdminWorkbenchCode.Prepared,"fresh deck preview: "+fresh.Reply.Message);
        Assert(AdminObjectEditWire.ReadChallenge(fresh.Reply.Payload,out var challenge),"deck challenge");
        var proof=new AdminObjectEditWire.SurfaceProof(challenge,2,destBody-Vector3.up*.25f,Vector3.up);
        var checkedSurface=host.SubmitEditorSurface(actor,new AdminWorkbenchRequest{ActionId=AdminObjectEditWire.Surface,RunId=run,Payload=AdminObjectEditWire.EncodeProof(proof)});
        Assert(checkedSurface.Code==AdminWorkbenchCode.Ok,"body-local deck witness: "+checkedSurface.Message);
        var applied=host.ApplyAdminQuarantine(actor,move,fresh.State);
        var restored=db.Items[id];
        Assert(applied.Code==AdminWorkbenchCode.Applied&&restored.VesselId==vessel.VesselId&&
            restored.LocalPos.Equals(destBody)&&restored.LastConfirmedPos.Equals(destBody),"restored canonical pose differs from proved deck body pose: "+applied.Message);
    }
}
