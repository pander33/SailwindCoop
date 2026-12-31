using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private sealed class DeckTeleportPlan
        {
            internal WorldClientSession Actor, Target;
            internal AdminDeckTeleportWire.Directive Projection;
            internal AdminWorkbenchRole Role;
            internal bool Lab;
            internal ulong Acl;
            internal uint Subscription, TargetEpoch;
            internal ScopedJoinKey Join;
            internal string SourceFence, TargetFence;
            internal long Until;
            internal bool Remote, Staged, DrainInteractive, DrainMarket, Returning;
            internal uint SourceAfterBubble, SourceAfterEpoch;
            internal long StageAt, ReturnUntil, StageMotionTick; internal uint StageTargetSequence;
            internal AdminWorkbenchCode ReturnCode;
            internal string ReturnText;
            internal readonly Dictionary<ushort,DeckStageHull> Hulls=new Dictionary<ushort,DeckStageHull>();
            internal string SourcePlayerFence;
            internal WorldClientSession SourceLeader, DestinationLeader;
            internal Vector3 SourceWorld;
        }
        private sealed class DeckStageHull
        {
            internal Guid Vessel; internal uint Generation; internal WorldClientSession Leader;
            internal ScopedLease? Prior;
        }
        private readonly Dictionary<WorldClientSession,DeckTeleportPlan> _deckTeleports=new Dictionary<WorldClientSession,DeckTeleportPlan>();
        private void RegisterAdminDeckTeleport(AdminWorkbenchRegistry registry)
        {
            registry.AddWrite(AdminDeckTeleportWire.Action,false,PrepareDeckTeleport,ApplyDeckTeleport,
                waitForNativeAck:true,receiptOnly:true);
        }
        private bool TryDeckAnchor(WorldClientSession s,out VesselRecord vessel,out Vector3 local)
        {
            vessel=null;local=default;
            if(!SupportTargetLive(s)||s.AdminBodyFlight!=null||FreeBodySupportHeld(s)||s.IsRelocating||IsPaused||
                s.PendingTeleportGuardUntilMs>CurrentLogicMs()||!SupportFreshPose(s)||
                !Database.Players.TryGetValue(s.PlayerId,out var p)||!p.HasCompletedInitialSpawn||p.IsSleeping||
                p.SupportKind!=SupportAnchorKind.Vessel||p.SupportVesselId==Guid.Empty||
                s.MirrorPoseVessel!=p.SupportVesselId||s.AboardBoatIndex!=p.SupportBoatIndex||
                !Database.Vessels.TryGetValue(p.SupportVesselId,out vessel)||vessel.IsStored||vessel.Generation==0||
                vessel.BoatIndex!=s.AboardBoatIndex||vessel.Generation!=s.MirrorPoseGeneration||
                vessel.ActiveYardVisitId!=Guid.Empty||vessel.AssignedBubbleId!=s.Routing.BubbleId||
                vessel.SimState!=VesselSimState.Simulated||Handovers.HasActiveHandover(vessel.BoatIndex)||
                IsDeckAuthorityPending(vessel.BoatIndex)||!EconomyEngine.ValidSpawnPosition(s.MirrorPose)||
                (p.SupportPos-s.MirrorPose).sqrMagnitude>.001f||
                !TryResolveVesselHullLocalToWorldPose(vessel,s.MirrorPose,Quaternion.identity,out _,out _,out bool known)||!known)return false;
            local=s.MirrorPose;
            return local.sqrMagnitude<10000f;
        }
        private bool DeckActorClear(WorldClientSession s,bool custody,bool staged=false)
        {
            return SupportOperator(s)&&s.AdminBodyFlight==null&&!FreeBodySupportHeld(s)&&s.AdminBodyYieldUntil<=ClockMs&&(!s.IsRelocating||staged&&s.AdminDeckTravelBoatIndex!=0&&s.PendingTeleportVesselId==Guid.Empty&&!s.AwaitingPanelLanding)&&!IsPaused&&
                s.PendingTeleportGuardUntilMs<=CurrentLogicMs()&&s.NativeRescue?.HoldingWallet!=true&&s.NativeRescue?.WaitingForShore!=true&&
                s.BeltWithdrawal==null&&s.PendingWalletDeltas.Count==0&&!s.DrainingWallet&&s.PendingCaulkOperation==0&&
                s.StagedLeaderFreightHand.Item==0&&(s.PreparedNativeShelfQuote==null||s.PreparedNativeShelfQuote.ExpiresAtLogicMs<CurrentLogicMs())&&
                (!custody||!HasUnsettledBodyHand(s.PlayerId)&&!PendingTradeTouchesPlayer(s.PlayerId))&&(staged?SupportStableBubble(s):SupportFreshPose(s));
        }
        private bool DeckPair(WorldClientSession a,WorldClientSession b,out VesselRecord source,out VesselRecord target,out Vector3 from,out Vector3 to,bool custody=true)
        {
            source=null;target=null;from=to=default;
            if(a.AdminPlayerMoveToken!=Guid.Empty||a.AdminPlayerMoveLanding||b?.AdminPlayerMoveToken!=Guid.Empty||b?.AdminPlayerMoveLanding==true||a==b||!DeckActorClear(a,custody)||b==null||b.AdminDirectTeleportPending||!TryDeckAnchor(b,out target,out to))return false;
            if(a.AboardBoatIndex!=0){
                if(!TryDeckAnchor(a,out source,out from))return false;
            }else{
                if(!Database.Players.TryGetValue(a.PlayerId,out var p)||p.SupportKind!=SupportAnchorKind.Shore||
                    p.SupportVesselId!=Guid.Empty||a.MirrorPoseVessel!=Guid.Empty||!p.HasCompletedInitialSpawn||p.IsSleeping||
                    !IsReasonablePos(p.SupportPos)||(p.SupportPos-a.Routing.RealPos).sqrMagnitude>4f)return false;
                from=a.Routing.RealPos;
            }
            // This action never transfers a crew, owner, private control, or
            // simulation entitlement. A foreign private vessel is not a destination.
            if(target.PrivateControls&&!target.AllowsControls(a.PlayerId))return false;
            if(a.Routing.BubbleId==b.Routing.BubbleId)
                return a.Routing.BubbleEpoch==b.Routing.BubbleEpoch&&
                    (a.Routing.RealPos-b.Routing.RealPos).sqrMagnitude<=AdminDeckTeleportWire.MaxRange*AdminDeckTeleportWire.MaxRange;
            // Do not temporarily abandon a source vessel or its only producer. A
            // verified source shore and an independent settled simulator are required.
            return source==null&&TryDeckRemoteLeaders(a,b,target,out _,out _);
        }
        private bool StableDeckLeader(WorldClientSession leader,uint bubbleId,bool checkVessels=true)
        {
            if(leader==null||leader.Stage!=PeerJoinStage.Playing||!leader.Routing.IsPlaying||leader.IsRelocating||
                leader.AdminBodyFlight!=null||leader.AdminBodyYieldUntil>ClockMs||leader.DegradedHost||leader.AdminDirectTeleportPending||
                !ReferenceEquals(RosterPlayingPeer(leader.PlayerId),leader)||
                leader.Routing.BubbleId!=bubbleId||
                !Clusterer.CurrentBubbles.TryGetValue(bubbleId,out var bubble)||bubble.LeaderNetId!=leader.NetId||
                bubble.BubbleEpoch!=leader.Routing.BubbleEpoch||
                !bubble.MemberNetIds.Contains(leader.NetId))return false;
            if(checkVessels)foreach(ushort boat in bubble.SimulatedBoatIndices)
                if(Handovers.HasActiveHandover(boat)||IsDeckAuthorityPending(boat)||
                    RequiresScopedAuthorityV1&&!CanPublishScopedVessel(leader,boat))return false;
            return true;
        }
        private bool FreshDeckMotion(VesselRecord vessel,WorldClientSession leader) =>
            _vesselPoseHeads.TryGetValue(vessel.BoatIndex,out var head)&&head.VesselId==vessel.VesselId&&
            head.Generation==vessel.Generation&&head.Producer==leader.NetId&&head.HasMotion&&
            head.MotionReceivedAt<=ClockMs&&ClockMs-head.MotionReceivedAt<=5000;
        private bool SourceDeckIndependent(ActiveBubble bubble,WorldClientSession leader)
        {
            foreach(ushort boat in bubble.SimulatedBoatIndices)
                if(!Database.TryGetVesselByBoatIndex(boat,out var vessel)||vessel.IsStored||
                    (vessel.RealPos-leader.Routing.RealPos).sqrMagnitude>BubbleClusterer.MergeBaseMeters*BubbleClusterer.MergeBaseMeters)
                    return false;
            return true;
        }
        private bool CaptureDeckStageHulls(DeckTeleportPlan p)
        {
            p.Hulls.Clear();
            foreach(var leader in new[]{p.SourceLeader,p.DestinationLeader}){
                if(!Clusterer.CurrentBubbles.TryGetValue(leader.Routing.BubbleId,out var bubble))return false;
                foreach(ushort boat in bubble.SimulatedBoatIndices){
                    // The admission/return cut is bounded; giant or changing
                    // topologies can continue normally rather than being staged.
                    if(p.Hulls.Count>=128||!Database.TryGetVesselByBoatIndex(boat,out var vessel)||vessel.IsStored||p.Hulls.ContainsKey(boat))return false;
                    var h=new DeckStageHull{Vessel=vessel.VesselId,Generation=vessel.Generation,Leader=leader};
                    if(RequiresScopedAuthorityV1){
                        if(!_scopedLeases.TryGetValue(boat,out var prior)||!CanPublishScopedVessel(leader,boat))return false;
                        h.Prior=prior;
                    }
                    p.Hulls.Add(boat,h);
                }
            }
            return p.Hulls.ContainsKey(p.Projection.Boat);
        }
        private bool DeckRemoteWorkClear(WorldClientSession s)
        {
            // Ordered interactive + market barriers have arrived from the
            // settled source. Also refuse operations already held by the host.
            if(_handOffers.Values.Any(o=>(o.Payer==s||o.Payee==s)&&!o.Used&&!o.Withdrawn)||
                _nativeSocketTickets.Values.Any(t=>t.Player==s.PlayerId)||
                _nativeWallTickets.Values.Any(t=>t.Player==s.PlayerId)||
                _nativeRescueIntents.HasActive(s.PlayerId,Database.WorldEpoch,CurrentLogicMs())||
                _durableRescueTickets.HasActive(s.PlayerId,Database.WorldEpoch,CurrentLogicMs())||
                _shipyardQuotes.HasActive(s.PlayerId,Database.WorldEpoch,CurrentLogicMs()))return false;
            return DeckActorClear(s,custody:true);
        }
        private bool TryDeckRemoteLeaders(WorldClientSession actor,WorldClientSession target,VesselRecord vessel,
            out WorldClientSession sourceLeader,out WorldClientSession destLeader)
        {
            sourceLeader=destLeader=null;
            return Clusterer.CurrentBubbles.TryGetValue(actor.Routing.BubbleId,out var source)&&
                Clusterer.CurrentBubbles.TryGetValue(target.Routing.BubbleId,out var dest)&&
                source.BubbleId!=dest.BubbleId&&source.LeaderNetId!=actor.NetId&&dest.LeaderNetId!=actor.NetId&&
                _sessionsByNetId.TryGetValue(source.LeaderNetId,out sourceLeader)&&_sessionsByNetId.TryGetValue(dest.LeaderNetId,out destLeader)&&
                StableDeckLeader(sourceLeader,source.BubbleId)&&StableDeckLeader(destLeader,dest.BubbleId)&&SourceDeckIndependent(source,sourceLeader)&&
                (sourceLeader.Routing.RealPos-actor.Routing.RealPos).sqrMagnitude<=BubbleClusterer.SplitMeters*BubbleClusterer.SplitMeters&&
                (actor.Routing.RealPos-target.Routing.RealPos).sqrMagnitude<=AdminDeckTeleportWire.MaxRemoteRange*AdminDeckTeleportWire.MaxRemoteRange&&FreshDeckMotion(vessel,destLeader);
        }
        private AdminWorkbenchPrepared PrepareDeckTeleport(WorldClientSession s,AdminWorkbenchRequest r)
        {
            if(r.Payload?.Length!=16||s.AdminDirectTeleportPending)return SupportBlock("Deck teleport unavailable.");
            var b=RosterPlayingPeer(new Guid(r.Payload));
            if(!DeckPair(s,b,out var source,out var target,out var from,out var to)||
                !Clusterer.CurrentBubbles.TryGetValue(b.Routing.BubbleId,out var bubble)||bubble.LeaderNetId==0)
                return SupportBlock("Deck teleport requires a settled supported pose, a non-private or personally permitted deck, and either the same loaded bubble within 80 m or an independently simulated remote deck from verified shore.");
            var p=new DeckTeleportPlan{Actor=s,Target=b,Role=ResolveWorkbenchRole(s),Lab=WorkbenchLabActive(),Acl=Identity.WorkbenchAclRevision,
                Subscription=s.SubscriptionId,Join=s.ScopedJoin,TargetEpoch=b.PlayerPoseEpoch,
                SourceFence=SupportFence(s),TargetFence=SupportFence(b),Until=ClockMs+30000,
                Projection=new AdminDeckTeleportWire.Directive{Run=r.RunId,Operation=r.OperationId,Token=Guid.NewGuid(),WorldEpoch=Database.WorldEpoch,
                    OldPoseEpoch=s.PlayerPoseEpoch,TargetNetId=b.NetId,Bubble=b.Routing.BubbleId,BubbleEpoch=b.Routing.BubbleEpoch,Leader=bubble.LeaderNetId,
                    Vessel=target.VesselId,Boat=target.BoatIndex,Generation=target.Generation,SourceVessel=source?.VesselId??Guid.Empty,
                    SourceBoat=source?.BoatIndex??0,SourceGeneration=source?.Generation??0,Source=from,Target=to}};
            p.Remote=s.Routing.BubbleId!=b.Routing.BubbleId;
            p.SourceWorld=s.Routing.RealPos;p.SourcePlayerFence=RosterPlayerFence(Database.Players[s.PlayerId]);
            if(p.Remote&&!TryDeckRemoteLeaders(s,b,target,out p.SourceLeader,out p.DestinationLeader))
                return SupportBlock("Remote deck simulation is not ready.");
            p.Projection.Remote=p.Remote;p.Projection.Phase=p.Remote?(byte)1:(byte)0;
            return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,
                "Teleport yourself onto a verified free deck near:\n"+SupportIdentity(b)+"\nBoat #"+target.BoatIndex+
                (p.Remote?"\nRemote deck must become physically available; otherwise the original shore remains.":"")+
                "\nOnly your character moves. Position is saved normally; no crew or vessel changes."),p);
        }
        private bool CommonDeckFence(DeckTeleportPlan p)
        {
            return p!=null&&p.Until>ClockMs&&p.Projection.WorldEpoch==Database.WorldEpoch&&p.Acl==Identity.WorkbenchAclRevision&&
                p.Role==ResolveWorkbenchRole(p.Actor)&&p.Lab==WorkbenchLabActive()&&p.Subscription==p.Actor.SubscriptionId&&
                p.Join.Equals(p.Actor.ScopedJoin)&&_adminWorkbench?.IsCurrentWorkbenchRun(p.Projection.Run)==true&&
                p.Projection.OldPoseEpoch==p.Actor.PlayerPoseEpoch&&p.TargetEpoch==p.Target.PlayerPoseEpoch;
        }
        private bool RemoteDeckTopology(DeckTeleportPlan p,bool custody)
        {
            var a=p.Actor;var b=p.Target;var d=p.Projection;
            return CommonDeckFence(p)&&DeckActorClear(a,custody,staged:true)&&SupportTargetLive(b)&&!b.AdminDirectTeleportPending&&
                !b.IsRelocating&&b.AdminBodyFlight==null&&!FreeBodySupportHeld(b)&&a.AdminDeckTravelBoatIndex==d.Boat&&a.AboardBoatIndex==0&&
                a.Routing.BubbleId==d.Bubble&&a.Routing.BubbleEpoch==d.BubbleEpoch&&
                b.Routing.BubbleId==d.Bubble&&b.Routing.BubbleEpoch==d.BubbleEpoch&&p.TargetFence==SupportFence(b)&&
                StableDeckLeader(p.DestinationLeader,d.Bubble,false)&&p.DestinationLeader.NetId==d.Leader&&
                p.SourceAfterBubble!=d.Bubble&&p.SourceLeader.Routing.BubbleId==p.SourceAfterBubble&&
                p.SourceLeader.Routing.BubbleEpoch==p.SourceAfterEpoch&&StableDeckLeader(p.SourceLeader,p.SourceAfterBubble,false)&&
                (p.SourceLeader.Routing.RealPos-p.SourceWorld).sqrMagnitude<=BubbleClusterer.SplitMeters*BubbleClusterer.SplitMeters&&
                Database.Players.TryGetValue(a.PlayerId,out var actor)&&RosterPlayerFence(actor)==p.SourcePlayerFence&&
                actor.SupportKind==SupportAnchorKind.Shore&&!actor.IsSleeping&&actor.HasCompletedInitialSpawn&&
                (actor.SupportPos-d.Source).sqrMagnitude<=4f&&
                Database.Vessels.TryGetValue(d.Vessel,out var vessel)&&!vessel.IsStored&&vessel.BoatIndex==d.Boat&&
                vessel.Generation==d.Generation&&vessel.AssignedBubbleId==d.Bubble&&vessel.SimState==VesselSimState.Simulated&&
                vessel.ActiveYardVisitId==Guid.Empty&&(!vessel.PrivateControls||vessel.AllowsControls(a.PlayerId));
        }
        // Exactly the original hulls and original scoped holders may rebind
        // their ordinary membership epoch. Never accept fallback/foreign
        // holders, new generation, parked source hull, or an unexpected cut.
        private bool RemoteDeckLeaseState(DeckTeleportPlan p,out bool ready)
        {
            ready=true;int count=0;
            foreach(var leader in new[]{p.SourceLeader,p.DestinationLeader}){
                if(!Clusterer.CurrentBubbles.TryGetValue(leader.Routing.BubbleId,out var bubble))return false;
                foreach(ushort boat in bubble.SimulatedBoatIndices){
                    count++;
                    if(!p.Hulls.TryGetValue(boat,out var h)||h.Leader!=leader||
                        !Database.TryGetVesselByBoatIndex(boat,out var vessel)||vessel.VesselId!=h.Vessel||vessel.Generation!=h.Generation||
                        vessel.IsStored||vessel.AssignedBubbleId!=bubble.BubbleId||vessel.SimState!=VesselSimState.Simulated)return false;
                    if(Handovers.TryGetActive(boat,out var pending)){
                        if(!RequiresScopedAuthorityV1||!h.Prior.HasValue||!pending.ScopedContinuingSource.HasValue||
                            !pending.ScopedContinuingSource.Value.Equals(h.Prior.Value)||pending.ScopedRetired||
                            pending.OldLeaderNetId!=leader.NetId||pending.NewLeaderNetId!=leader.NetId||
                            pending.VesselId!=h.Vessel||pending.NewBubbleId!=bubble.BubbleId||pending.NewEpoch!=bubble.BubbleEpoch)return false;
                        ready=false;continue;
                    }
                    if(RequiresScopedAuthorityV1){
                        if(!h.Prior.HasValue||!_scopedLeases.TryGetValue(boat,out var lease)||!lease.Holder.Equals(h.Prior.Value.Holder)||
                            lease.Vessel!=h.Vessel||lease.Generation!=h.Generation||lease.Bubble!=bubble.BubbleId||lease.Epoch!=bubble.BubbleEpoch||
                            !CanPublishScopedVessel(leader,boat))return false;
                        if(IsDeckAuthorityPending(boat))ready=false;
                    }else if(IsDeckAuthorityPending(boat))return false;
                }
            }
            return count==p.Hulls.Count;
        }
        private bool HasAppliedDeckLampScope(WorldClientSession s) =>
            s.NativeLampModeConfirmed&&HasAppliedNativeLampScope(s)&&s.NativeLampPendingBaselines==0;
        private bool RemoteDeckCurrent(DeckTeleportPlan p,bool custody,bool requireFresh)
        {
            if(!RemoteDeckTopology(p,custody)||!RemoteDeckLeaseState(p,out bool ready))return false;
            if(!ready||NativeLampSocketRuntime&&!HasAppliedDeckLampScope(p.Actor))return !requireFresh&&p.Projection.Phase==1;
            var d=p.Projection;
            if(!Database.Vessels.TryGetValue(d.Vessel,out var vessel)||!FreshDeckMotion(vessel,p.DestinationLeader)||
                !_vesselPoseHeads.TryGetValue(d.Boat,out var head)||head.MotionReceivedAt<p.StageAt||
                ((!RequiresScopedAuthorityV1||p.Hulls[d.Boat].Prior.HasValue&&_scopedLeases.TryGetValue(d.Boat,out var activeLease)&&
                    activeLease.Equals(p.Hulls[d.Boat].Prior.Value))&&head.MotionTick<=p.StageMotionTick)||
                unchecked((int)(p.Target.LastPlayerPoseSequence-p.StageTargetSequence))<=0||
                !TryDeckAnchor(p.Target,out var current,out var to))
                return !requireFresh&&p.Projection.Phase==1;
            // Exact actor and producer samples have both advanced.
            return current==vessel&&(to-d.Target).sqrMagnitude<=1f;
        }
        private bool DeckTeleportCurrent(DeckTeleportPlan p,bool custody=true,bool requireFresh=true)
        {
            if(p!=null&&p.Staged)return RemoteDeckCurrent(p,custody,requireFresh);
            if(!CommonDeckFence(p)||!DeckPair(p.Actor,p.Target,out var source,out var target,out var from,out var to,custody)||
                p.SourceFence!=SupportFence(p.Actor)||p.TargetFence!=SupportFence(p.Target)||
                p.Projection.OldPoseEpoch!=p.Actor.PlayerPoseEpoch||p.TargetEpoch!=p.Target.PlayerPoseEpoch||
                !Clusterer.CurrentBubbles.TryGetValue(p.Projection.Bubble,out var bubble)||bubble.BubbleEpoch!=p.Projection.BubbleEpoch||
                bubble.LeaderNetId!=p.Projection.Leader)return false;
            if(p.Remote&&(!TryDeckRemoteLeaders(p.Actor,p.Target,target,out var sourceLeader,out var destLeader)||
                sourceLeader!=p.SourceLeader||destLeader!=p.DestinationLeader))return false;
            var d=p.Projection;
            return d.Vessel==target.VesselId&&d.Boat==target.BoatIndex&&d.Generation==target.Generation&&
                d.SourceVessel==(source?.VesselId??Guid.Empty)&&d.SourceBoat==(source?.BoatIndex??0)&&
                d.SourceGeneration==(source?.Generation??0)&&
                (d.Source-from).sqrMagnitude<=1f&&(d.Target-to).sqrMagnitude<=1f;
        }
        private AdminWorkbenchReply ApplyDeckTeleport(WorldClientSession s,AdminWorkbenchRequest r,object state)
        {
            if(!(state is DeckTeleportPlan p)||p.Actor!=s||p.Projection.Operation!=r.OperationId||s.AdminDirectTeleportPending||
                !DeckTeleportCurrent(p)||!DeckPair(p.Actor,p.Target,out _,out _,out var from,out var to,custody:false))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Player, deck or bubble changed. Refresh.");
            p.Projection.Source=from;p.Projection.Target=to;p.SourceWorld=s.Routing.RealPos;
            p.Until=ClockMs+(p.Remote?18000:5000);
            _deckTeleports.Add(s,p);s.AdminDirectTeleportPending=true;
            try{
                // Remote phase 1 is only a freeze/drain request. Routing stays
                // in the true source until both ordered transport barriers.
                _transport.SendToPeer(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,AdminDeckTeleportWire.PackDirective(p.Projection));
            }catch{_deckTeleports.Remove(s);s.AdminDirectTeleportPending=false;throw;}
            return new AdminWorkbenchReply(AdminWorkbenchCode.Pending,"Waiting for a verified native deck landing.");
        }
        internal void HandleDeckTeleportDrain(WorldClientSession s,WorldAdminEnvelopeMsg packet,byte channel)
        {
            if(s==null||!_deckTeleports.TryGetValue(s,out var p)||!p.Remote||p.Staged||p.Returning||
                !AdminDeckTeleportWire.ReadDrain(packet,out var token)||token!=p.Projection.Token)return;
            if(channel==PeerExt.InteractiveChannel)p.DrainInteractive=true;
            else if(channel==PeerExt.MarketChannel)p.DrainMarket=true;
            else return;
            if(!p.DrainInteractive||!p.DrainMarket)return;
            if(!DeckTeleportCurrent(p)||!DeckRemoteWorkClear(s)||!CaptureDeckStageHulls(p)){
                FinishDeckTeleport(p,AdminWorkbenchCode.Conflict,"Pending personal work or source support changed.",0);return;
            }
            p.Staged=true;p.StageAt=ClockMs;p.StageTargetSequence=p.Target.LastPlayerPoseSequence;
            p.StageMotionTick=_vesselPoseHeads.TryGetValue(p.Projection.Boat,out var priorMotion)?priorMotion.MotionTick:long.MinValue;
            s.AdminDeckTravelFence=true;s.AdminDeckTravelBoatIndex=p.Projection.Boat;
            // Keep canonical/actual player position TRUE during interest
            // prewarming. Only the clustering input uses the destination.
            s.AdminDeckTravelRoutePos=p.Target.Routing.RealPos;s.HasMirrorPose=false;
            Clusterer.ResetPlayerBubbleAffinity(s.NetId);
            try{
                StepClustering(CurrentLogicMs(),forceRun:true);
                p.Projection.Bubble=p.Target.Routing.BubbleId;p.Projection.BubbleEpoch=p.Target.Routing.BubbleEpoch;
                p.TargetFence=SupportFence(p.Target);
                p.SourceAfterBubble=p.SourceLeader.Routing.BubbleId;p.SourceAfterEpoch=p.SourceLeader.Routing.BubbleEpoch;
                if(!RemoteDeckCurrent(p,custody:true,requireFresh:false)){
                    FinishDeckTeleport(p,AdminWorkbenchCode.Conflict,"Remote bubble could not be staged safely.",0);return;
                }
                PublishRemoteDeckLanding(p);
            }catch{
                FinishDeckTeleport(p,AdminWorkbenchCode.Conflict,"Remote staging was interrupted.",0);
            }
        }
        private void PublishRemoteDeckLanding(DeckTeleportPlan p)
        {
            if(p.Returning||!p.Staged||p.Projection.Phase!=1||!RemoteDeckCurrent(p,custody:false,requireFresh:true))return;
            if(!RemoteDeckCurrent(p,custody:true,requireFresh:true)){
                FinishDeckTeleport(p,AdminWorkbenchCode.Conflict,"Pending personal work changed.",0);return;
            }
            p.Projection.Phase=2;
            _transport.SendToPeer(p.Actor.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                AdminDeckTeleportWire.PackDirective(p.Projection));
        }
        internal void HandleDeckTeleportAck(WorldClientSession s,WorldAdminEnvelopeMsg packet)
        {
            if(s==null||!_deckTeleports.TryGetValue(s,out var p)||!AdminDeckTeleportWire.ReadAck(packet,out var token,out bool ok,out var pos,out var rot)||
                token!=p.Projection.Token||!ReferenceEquals(RosterPlayingPeer(s.PlayerId),s))return;
            if(p.Returning)return;if(!ok||p.Remote&&(!p.Staged||p.Projection.Phase!=2)||!DeckTeleportCurrent(p)||
                !AdminDeckTeleportWire.Bounded(p.Projection.Target,pos)||!AdminDeckTeleportWire.Bounded(p.Target.MirrorPose,pos)||
                !Database.Vessels.TryGetValue(p.Projection.Vessel,out var vessel)||!Database.Players.TryGetValue(s.PlayerId,out var actor)||
                !TryResolveVesselHullLocalToWorldPose(vessel,pos,rot,out Vector3 real,out _,out bool known)||!known||!DeckLandingClear(s,vessel,pos))
            {
                FinishDeckTeleport(p,AdminWorkbenchCode.Conflict,"No safe current deck landing; no teleport accepted.",0);return;
            }
            // The existing controller consumes the exact run/operation/actor/ACL
            // before mutation. No WAL receipt or world-format extension: the
            // accepted pose is normal walking persistence, saved by normal checkpoints.
            if(!ResolveDeckReceipt(p,AdminWorkbenchCode.Applied,"Arrived on deck. Position is saved normally."))
            {
                FinishDeckTeleport(p,AdminWorkbenchCode.Conflict,"Landing authorization expired.",0);return;
            }
            _deckTeleports.Remove(s);s.AdminDirectTeleportPending=false;
            s.AdminDeckTravelBoatIndex=0;s.AdminDeckTravelRoutePos=default;s.AdminDeckTravelFence=false;s.AdvancePlayerPoseEpoch();s.Routing.RealPos=real;s.AboardBoatIndex=vessel.BoatIndex;
            actor.SupportKind=SupportAnchorKind.Vessel;actor.SupportVesselId=vessel.VesselId;actor.SupportBoatIndex=vessel.BoatIndex;
            actor.SupportPos=pos;actor.SupportRot=NormalizePlayerSupportRot(rot);
            // Old-epoch poses remain fenced; the next ordinary genuine local
            // pose confirms mirror presentation in the new epoch.
            SendDeckResult(p,1);
        }
        private bool DeckLandingClear(WorldClientSession actor,VesselRecord vessel,Vector3 local)
        {
            foreach(var peer in _sessionsByNetId.Values){
                if(peer==actor||peer.Stage!=PeerJoinStage.Playing||peer.AboardBoatIndex!=vessel.BoatIndex)continue;
                if(!SupportFreshPose(peer)||peer.MirrorPoseVessel!=vessel.VesselId||peer.MirrorPoseGeneration!=vessel.Generation)return false;
                Vector3 delta=peer.MirrorPose-local;
                if(Math.Abs(delta.y)<2f&&delta.x*delta.x+delta.z*delta.z<1.44f)return false;
            }
            return true;
        }
        private bool ResolveDeckReceipt(DeckTeleportPlan p,AdminWorkbenchCode code,string text)=>
            _adminWorkbench?.TryResolvePending(p.Projection.Run,p.Projection.Operation,p.Actor,AdminDeckTeleportWire.Action,ClockMs,
                ResolveWorkbenchRole(p.Actor),WorkbenchLabActive(),Identity.WorkbenchAclRevision,new AdminWorkbenchReply(code,text))==true;
        private void SendDeckResult(DeckTeleportPlan p,byte native)
        {
            if(ReferenceEquals(RosterPlayingPeer(p.Actor.PlayerId),p.Actor))
                _transport.SendToPeer(p.Actor.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                    AdminDeckTeleportWire.Result(p.Projection.Token,native,p.Actor.PlayerPoseEpoch));
        }
        private void FinishDeckTeleport(DeckTeleportPlan p,AdminWorkbenchCode code,string text,byte native)
        {
            if(!_deckTeleports.ContainsKey(p.Actor)||p.Returning)return;
            if(p.Staged){
                // Keep the ingress/pose fence until ordinary clustering has
                // re-established membership at the actual canonical source.
                p.Returning=true;p.ReturnCode=code;p.ReturnText=text;p.ReturnUntil=ClockMs+6000;
                ClearDeckRoute(p.Actor);return;
            }
            CompleteDeckFailure(p,code,text,native);
        }
        private void CompleteDeckFailure(DeckTeleportPlan p,AdminWorkbenchCode code,string text,byte native)
        {
            if(!_deckTeleports.Remove(p.Actor))return;
            p.Actor.AdminDirectTeleportPending=false;p.Actor.AdminDeckTravelFence=false;
            ClearDeckRoute(p.Actor);
            ResolveDeckReceipt(p,code,text);SendDeckResult(p,native);
        }
        private void ClearDeckRoute(WorldClientSession actor)
        {
            if(actor.AdminDeckTravelBoatIndex==0)return;
            actor.AdminDeckTravelBoatIndex=0;actor.AdminDeckTravelRoutePos=default;actor.HasMirrorPose=false;
            Clusterer.ResetPlayerBubbleAffinity(actor.NetId);
        }
        private void FinishDeckReturn(DeckTeleportPlan p)
        {
            var a=p.Actor;
            // Do not restart clustering during a storage/stop cut. Ordinary
            // teardown disconnects the held actor without publishing a pose.
            if(_disposed||IsDraining||PreparingStop||RequiresStorageRecovery)return;
            if(!ReferenceEquals(RosterPlayingPeer(a.PlayerId),a)){
                _deckTeleports.Remove(a);a.AdminDirectTeleportPending=false;a.AdminDeckTravelFence=false;
                ClearDeckRoute(a);return;
            }
            StepClustering(CurrentLogicMs(),forceRun:true);
            if(SupportStableBubble(a)&&a.Routing.BubbleId!=p.Projection.Bubble&&(!NativeLampSocketRuntime||HasAppliedDeckLampScope(a))){
                CompleteDeckFailure(p,p.ReturnCode,p.ReturnText,0);return;
            }
            if(ClockMs>=p.ReturnUntil){
                // Never let an uncertain destination scope issue personal
                // commands. The next normal join uses its unchanged anchor.
                _deckTeleports.Remove(a);a.AdminDirectTeleportPending=false;a.AdminDeckTravelFence=false;
                ClearDeckRoute(a);ResolveDeckReceipt(p,AdminWorkbenchCode.Unknown,"Source routing requires reconnect.");
                DisconnectJoinPeer(a.SessionId,RejectReason.SessionLocked,"Reconnect to your original support.");
                OnAdminPeerDisconnected(a.SessionId,"admin-deck-return");
            }
        }
        private void TickAdminDeckTeleports(long now)
        {
            if(_deckTeleports.Count==0)return;
            foreach(var p in _deckTeleports.Values.ToArray()){
                if(p.Returning){FinishDeckReturn(p);continue;}
                if(now>=p.Until||!DeckTeleportCurrent(p,custody:false,requireFresh:false))
                    FinishDeckTeleport(p,AdminWorkbenchCode.Conflict,"Deck teleport expired or changed.",0);
                else if(p.Staged&&p.Projection.Phase==1)PublishRemoteDeckLanding(p);
            }
        }
        private void RetireAdminDeckTeleport(WorldClientSession s)
        {
            if(_deckTeleports.Count==0)return;
            if(_deckTeleports.TryGetValue(s,out var p)){
                _deckTeleports.Remove(s);s.AdminDirectTeleportPending=false;s.AdminDeckTravelFence=false;ClearDeckRoute(s);
                ResolveDeckReceipt(p,AdminWorkbenchCode.Conflict,"Actor disconnected before arrival.");
            }
            foreach(var other in _deckTeleports.Values.Where(p=>p.Target==s).ToArray())
                FinishDeckTeleport(other,AdminWorkbenchCode.Conflict,"Target disconnected before arrival.",0);
        }
    }
}
