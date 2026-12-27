using System;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        partial void RegisterAdminInspector(AdminWorkbenchRegistry registry) =>
            registry.AddRead("inspect.target", QueryInspectTarget);

        private AdminWorkbenchReply QueryInspectTarget(WorldClientSession viewer,AdminWorkbenchRequest request)
        {
            if(!AdminTargetRef.TryRead(request.Payload,out var target))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"Invalid inspection target.");
            return ReadInspectTarget(target,viewer);
        }

        // Domain read only; a separately authenticated panel may call without a
        // game viewer. Null is never a fabricated game actor or a local 3D source.
        internal AdminWorkbenchReply ReadInspectTarget(AdminTargetRef target,WorldClientSession viewer=null)
        {
            if(!target.MatchesWorld(Database.WorldId,Database.WorldEpoch))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"World changed.");
            long stamp=CurrentLogicMs();
            var s=new AdminInspectSnapshot { Source=AdminObservationSource.LastKnown, LogicStampMs=stamp,
                ConfiguredTps=Math.Max(1,Math.Min(60,Config.TicksPerSecond)) };
            ActiveBubble bubble=null;
            VesselRecord vessel=null;
            switch(target.Kind)
            {
                case AdminTargetKind.Player:
                    if(!_sessionsByNetId.TryGetValue(target.NumericId,out var p)||p.PlayerId!=target.Id||
                        p.Stage!=PeerJoinStage.Playing||!IsReasonablePos(p.Routing.RealPos)) return InspectMissing();
                    Clusterer.CurrentBubbles.TryGetValue(p.Routing.BubbleId,out bubble);
                    bool pose=p.HasMirrorPose && p.MirrorPoseAt<=stamp && p.MirrorPoseBubble==p.Routing.BubbleId &&
                        p.MirrorPoseEpoch==p.Routing.BubbleEpoch;
                    // A player's deck-local input and the vessel body pose are separate
                    // streams. Routing.RealPos is composed from both and may be updated
                    // by a vessel packet without a new player packet. A player receipt
                    // does not certify that composed world position, even on a live boat.
                    bool composed=p.AboardBoatIndex!=0||p.MirrorPoseVessel!=Guid.Empty||
                        Database.Players.TryGetValue(p.PlayerId,out var support)&&support.SupportKind==SupportAnchorKind.Vessel;
                    VesselRecord supportVessel=null;
                    if(composed&&pose&&p.MirrorPoseVessel!=Guid.Empty&&
                        Database.Vessels.TryGetValue(p.MirrorPoseVessel,out var exactHull)&&!exactHull.IsStored&&
                        exactHull.BoatIndex==p.AboardBoatIndex&&exactHull.Generation==p.MirrorPoseGeneration)
                        supportVessel=exactHull;
                    if(pose&&!composed) {s.AgeMs=stamp-p.MirrorPoseAt;s.AgeBasis=InspectAgeBasis.Receipt;s.Producer=p.NetId;}
                    s.Writer=composed?0u:p.NetId; s.Name=AdminObservationWire.BoundName(p.PlayerName);
                    s.Frame=InspectFrame.Real; InspectPosition(s,p.Routing.RealPos);
                    s.PingMs=p.HasPingSample?p.PingMs:-1;
                    s.Target=new AdminTargetRef(target.Kind,target.WorldId,target.WorldEpoch,id:p.PlayerId,numericId:p.NetId,
                        vesselId:supportVessel?.VesselId??Guid.Empty,boatIndex:supportVessel?.BoatIndex??0,
                        generation:supportVessel?.Generation??0,bubbleId:p.Routing.BubbleId,bubbleEpoch:p.Routing.BubbleEpoch,
                        leaderNetId:bubble?.LeaderNetId??0,poseEpoch:p.PlayerPoseEpoch);
                    if(!composed&&pose&&s.AgeMs<=5000&&bubble!=null&&bubble.BubbleEpoch==p.Routing.BubbleEpoch)
                        s.Source=InspectSource(viewer,bubble);
                    break;
                case AdminTargetKind.Vessel:
                    if(!Database.Vessels.TryGetValue(target.Id,out vessel)||vessel.IsStored||
                        vessel.BoatIndex!=target.BoatIndex||vessel.Generation!=target.Generation||!IsReasonablePos(vessel.RealPos))
                        return InspectMissing();
                    Clusterer.CurrentBubbles.TryGetValue(vessel.AssignedBubbleId,out bubble);
                    s.Target=new AdminTargetRef(target.Kind,target.WorldId,target.WorldEpoch,id:vessel.VesselId,boatIndex:vessel.BoatIndex,
                        prefabIndex:vessel.PrefabIndex,generation:vessel.Generation,vesselId:vessel.VesselId,
                        bubbleId:vessel.AssignedBubbleId,bubbleEpoch:bubble?.BubbleEpoch??0,leaderNetId:bubble?.LeaderNetId??0);
                    s.Frame=InspectFrame.Real; InspectPosition(s,vessel.RealPos);
                    s.Owner=vessel.OwnerCrewId; s.Name=AdminObservationWire.BoundName(vessel.CustomName);
                    SetInspectVesselAuthority(s,viewer,vessel,bubble);
                    if(s.Writer!=0&&_vesselPoseHeads.TryGetValue(vessel.BoatIndex,out var head)&&head.VesselId==vessel.VesselId&&
                        head.Generation==vessel.Generation&&head.Producer==s.Writer&&head.HasMotion)
                        SetInspectEstimatedAge(s,head.Producer,head.MotionTick,stamp);
                    break;
                case AdminTargetKind.Item:
                    if(!Database.Items.TryGetValue(target.NumericId,out var item)||item.PrefabIndex!=target.PrefabIndex||
                        item.Placement==ItemPlacementKind.Tombstone||item.Placement==ItemPlacementKind.PlayerBelt||
                        target.LifecycleRevision!=0&&item.LifecycleRevision!=target.LifecycleRevision) return InspectMissing();
                    s.Owner=item.OwnerPlayerId; s.Holder=item.HolderPlayerId; s.Parent=item.ParentItemId;
                    s.Name=AdminObservationWire.BoundName(ItemCatalog.DescribeItem(item.PrefabIndex));
                    s.Provider=_worldContent!=null&&_worldContent.Prefabs.TryGetValue(item.PrefabIndex,out var product)&&product.Mod?.Registration!=null?
                        "World Content "+product.Mod.Registration.ModId.ToString("x8"):"Not established";
                    s.Placement=(byte)item.Placement;
                    if(item.VesselId!=Guid.Empty&&Database.Vessels.TryGetValue(item.VesselId,out vessel)&&!vessel.IsStored)
                        Clusterer.CurrentBubbles.TryGetValue(vessel.AssignedBubbleId,out bubble);
                    else vessel=null;
                    // Shore pose producer is known only if its current scoped observation matches.
                    if(vessel==null && item.LastLoosePose.BubbleId!=0 &&
                        Clusterer.CurrentBubbles.TryGetValue(item.LastLoosePose.BubbleId,out var shore) &&
                        item.LastLoosePose.Matches(shore.BubbleId,shore.BubbleEpoch,shore.LeaderNetId,item.ItemRevision))
                        bubble=shore;
                    s.Target=new AdminTargetRef(target.Kind,target.WorldId,target.WorldEpoch,numericId:item.ItemId,
                        prefabIndex:item.PrefabIndex,revision:item.ItemRevision,lifecycleRevision:item.LifecycleRevision,
                        vesselId:vessel?.VesselId??Guid.Empty,boatIndex:vessel?.BoatIndex??0,generation:vessel?.Generation??0,
                        bubbleId:bubble?.BubbleId??0,bubbleEpoch:bubble?.BubbleEpoch??0,leaderNetId:bubble?.LeaderNetId??0);
                    if(item.Placement==ItemPlacementKind.WorldShore&&item.SceneKey==""&&IsReasonablePos(item.LocalPos))
                        s.Frame=InspectFrame.Real;
                    else if(item.Placement==ItemPlacementKind.VesselDeck&&vessel!=null&&IsFinite(item.LocalPos))
                        s.Frame=InspectFrame.VesselBody; // durable ItemRecord uses body-local, not hull-local
                    if(s.Frame!=InspectFrame.None) InspectPosition(s,item.LocalPos);
                    if(vessel!=null) SetInspectVesselAuthority(s,viewer,vessel,bubble);
                    else if(bubble!=null) s.Writer=bubble.LeaderNetId;
                    if(item.Placement==ItemPlacementKind.PlayerHand)
                    {
                        s.Writer=0; // the holder's stream is distinct from a loose physics lease
                        if(_onlineSessionByPlayerId.TryGetValue(item.HolderPlayerId,out var hs)&&_sessionsById.TryGetValue(hs,out var holder)&&
                            holder.Stage==PeerJoinStage.Playing)s.Writer=holder.NetId;
                    }
                    else if(s.Writer!=0&&bubble!=null&&item.LastLoosePose.Matches(bubble.BubbleId,bubble.BubbleEpoch,s.Writer,item.ItemRevision))
                        SetInspectEstimatedAge(s,s.Writer,item.LastLoosePose.SampleTick,stamp);
                    break;
                case AdminTargetKind.Bubble:
                    if(!Clusterer.CurrentBubbles.TryGetValue(target.BubbleId,out bubble)||bubble.BubbleEpoch!=target.BubbleEpoch||
                        !IsReasonablePos(bubble.Centroid)) return InspectMissing();
                    s.Target=new AdminTargetRef(target.Kind,target.WorldId,target.WorldEpoch,numericId:bubble.BubbleId,
                        bubbleId:bubble.BubbleId,bubbleEpoch:bubble.BubbleEpoch,leaderNetId:bubble.LeaderNetId);
                    s.Frame=InspectFrame.Real; InspectPosition(s,bubble.Centroid); s.Source=InspectSource(viewer,bubble);
                    s.AgeMs=0; s.AgeBasis=InspectAgeBasis.Metadata; // current cluster metadata, not client physics sample
                    break;
                default: return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"Unknown target kind.");
            }
            if(bubble!=null)
            {
                s.MemberCount=bubble.MemberNetIds.Count; s.SimulatedCount=bubble.SimulatedBoatIndices.Count;
                if(target.Kind==AdminTargetKind.Bubble){s.Members=new uint[Math.Min(16,bubble.MemberNetIds.Count)];
                    bubble.MemberNetIds.CopyTo(0,s.Members,0,s.Members.Length);}
                s.PrewarmCount=bubble.PrewarmBoatIndices.Count; s.HorizonCount=bubble.HorizonBoatIndices.Count;
                if(_sessionsByNetId.TryGetValue(target.Kind==AdminTargetKind.Player?target.NumericId:bubble.LeaderNetId,out var lead))
                {
                    s.PingMs=lead.HasPingSample?lead.PingMs:-1;
                    lead.LeaderLink.ReadTransport(stamp,0,out _,out float jitter,out _,out int count);
                    s.LinkSamples=count;
                    if(count>=2)s.JitterMs=jitter;
                }
            }
            return s.Target.IsValid?new AdminWorkbenchReply(AdminWorkbenchCode.Ok,"Current server view.",AdminInspectWire.Encode(s)):InspectMissing();
        }

        private static void SetInspectEstimatedAge(AdminInspectSnapshot s,uint producer,long tick,long now)
        {
            // Client-estimated network timestamp can be skewed. Report it as an
            // estimate (never a receipt time or durable simulation tick).
            if(tick>0&&tick<=now){s.AgeMs=now-tick;s.AgeBasis=InspectAgeBasis.SourceEstimate;s.Producer=producer;}
        }

        private static AdminWorkbenchReply InspectMissing() =>
            new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Target unavailable or changed. Select again.");

        private static void InspectPosition(AdminInspectSnapshot s,Vector3 p) {s.X=p.x;s.Y=p.y;s.Z=p.z;}

        private static AdminObservationSource InspectSource(WorldClientSession viewer,ActiveBubble bubble) =>
            viewer!=null&&viewer.Routing.BubbleId==bubble.BubbleId&&viewer.Routing.BubbleEpoch==bubble.BubbleEpoch
                ?AdminObservationSource.LocalLive:AdminObservationSource.RemoteLive;

        private void SetInspectVesselAuthority(AdminInspectSnapshot s,WorldClientSession viewer,VesselRecord vessel,ActiveBubble bubble)
        {
            s.Handover=Handovers.HasActiveHandover(vessel.BoatIndex);
            if(bubble!=null&&bubble.SimulatedBoatIndices.Contains(vessel.BoatIndex)&&!s.Handover&&
                _sessionsByNetId.TryGetValue(bubble.LeaderNetId,out var lead)&&CanPublishScopedVessel(lead,vessel.BoatIndex))
                s.Writer=bubble.LeaderNetId;
            // Keep LastKnown for the server pose; proxy classification is independent of sample freshness.
            if(viewer!=null&&Clusterer.CurrentBubbles.TryGetValue(viewer.Routing.BubbleId,out var view)&&view.BubbleEpoch==viewer.Routing.BubbleEpoch)
            {
                if(view.HorizonBoatIndices.Contains(vessel.BoatIndex))s.Source=AdminObservationSource.Horizon;
                else if(view.PrewarmBoatIndices.Contains(vessel.BoatIndex))s.Source=AdminObservationSource.Prewarm;
            }
        }
    }
}
