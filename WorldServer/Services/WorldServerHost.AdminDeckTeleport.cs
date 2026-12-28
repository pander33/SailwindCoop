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
            internal bool Remote, Staged, SawDestinationPose; internal uint SourceAfterBubble, SourceAfterEpoch;
            internal string SourcePlayerFence;
            internal WorldClientSession SourceLeader, DestinationLeader;
            internal Vector3 SourceWorld;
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
            if(!SupportTargetLive(s)||s.AdminBodyFlight!=null||s.IsRelocating||IsPaused||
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
            return SupportOperator(s)&&s.AdminBodyFlight==null&&s.AdminBodyYieldUntil<=ClockMs&&(!s.IsRelocating||staged&&s.AdminDeckTravelBoatIndex!=0&&s.PendingTeleportVesselId==Guid.Empty&&!s.AwaitingPanelLanding)&&!IsPaused&&
                s.PendingTeleportGuardUntilMs<=CurrentLogicMs()&&s.NativeRescue?.HoldingWallet!=true&&s.NativeRescue?.WaitingForShore!=true&&
                s.BeltWithdrawal==null&&s.PendingWalletDeltas.Count==0&&!s.DrainingWallet&&s.PendingCaulkOperation==0&&
                s.StagedLeaderFreightHand.Item==0&&(s.PreparedNativeShelfQuote==null||s.PreparedNativeShelfQuote.ExpiresAtLogicMs<CurrentLogicMs())&&
                (!custody||!HasUnsettledBodyHand(s.PlayerId)&&!PendingTradeTouchesPlayer(s.PlayerId))&&(staged?SupportStableBubble(s):SupportFreshPose(s));
        }
        private bool DeckPair(WorldClientSession a,WorldClientSession b,out VesselRecord source,out VesselRecord target,out Vector3 from,out Vector3 to,bool custody=true)
        {
            source=null;target=null;from=to=default;
            if(a==b||!DeckActorClear(a,custody)||b==null||b.AdminDirectTeleportPending||!TryDeckAnchor(b,out target,out to))return false;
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
        private bool TryDeckRemoteLeaders(WorldClientSession actor,WorldClientSession target,VesselRecord vessel,
            out WorldClientSession sourceLeader,out WorldClientSession destLeader)
        {
            sourceLeader=destLeader=null;
            return Clusterer.CurrentBubbles.TryGetValue(actor.Routing.BubbleId,out var source)&&
                Clusterer.CurrentBubbles.TryGetValue(target.Routing.BubbleId,out var dest)&&
                source.BubbleId!=dest.BubbleId&&source.LeaderNetId!=actor.NetId&&dest.LeaderNetId!=actor.NetId&&
                _sessionsByNetId.TryGetValue(source.LeaderNetId,out sourceLeader)&&_sessionsByNetId.TryGetValue(dest.LeaderNetId,out destLeader)&&
                StableDeckLeader(sourceLeader,source.BubbleId)&&StableDeckLeader(destLeader,dest.BubbleId)&&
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
            p.Projection.Remote=p.Remote;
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
        private bool RemoteDeckCurrent(DeckTeleportPlan p,bool custody,bool requireFresh)
        {
            var a=p.Actor;var b=p.Target;var d=p.Projection;
            if(!CommonDeckFence(p)||!DeckActorClear(a,custody,staged:true)||!SupportTargetLive(b)||b.AdminDirectTeleportPending||
                b.IsRelocating||b.AdminBodyFlight!=null||a.AdminDeckTravelBoatIndex!=d.Boat||a.AboardBoatIndex!=0||
                a.Routing.BubbleId!=d.Bubble||a.Routing.BubbleEpoch!=d.BubbleEpoch||
                b.Routing.BubbleId!=d.Bubble||b.Routing.BubbleEpoch!=d.BubbleEpoch||p.TargetFence!=SupportFence(b)||
                !StableDeckLeader(p.DestinationLeader,d.Bubble,custody)||p.DestinationLeader.NetId!=d.Leader||
                p.SourceAfterBubble==d.Bubble||p.SourceLeader.Routing.BubbleId!=p.SourceAfterBubble||
                p.SourceLeader.Routing.BubbleEpoch!=p.SourceAfterEpoch||!StableDeckLeader(p.SourceLeader,p.SourceAfterBubble,custody)||
                (p.SourceLeader.Routing.RealPos-p.SourceWorld).sqrMagnitude>BubbleClusterer.SplitMeters*BubbleClusterer.SplitMeters||
                !Database.Players.TryGetValue(a.PlayerId,out var actor)||RosterPlayerFence(actor)!=p.SourcePlayerFence||
                actor.SupportKind!=SupportAnchorKind.Shore||actor.IsSleeping||!actor.HasCompletedInitialSpawn||
                (actor.SupportPos-d.Source).sqrMagnitude>4f||
                !Database.Vessels.TryGetValue(d.Vessel,out var vessel)||vessel.IsStored||vessel.BoatIndex!=d.Boat||
                vessel.Generation!=d.Generation||vessel.AssignedBubbleId!=d.Bubble||vessel.SimState!=VesselSimState.Simulated||
                vessel.ActiveYardVisitId!=Guid.Empty||Handovers.HasActiveHandover(vessel.BoatIndex)||IsDeckAuthorityPending(vessel.BoatIndex)||
                vessel.PrivateControls&&!vessel.AllowsControls(a.PlayerId)||!FreshDeckMotion(vessel,p.DestinationLeader))return false;
            // Expected membership change invalidates the target's previous
            // mirror epoch. Require its own newly accepted pose for commit.
            if(!TryDeckAnchor(b,out var current,out var to))
                return !requireFresh&&!p.SawDestinationPose;
            p.SawDestinationPose=true;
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
                if(p.Remote){
                    p.Staged=true;s.AdminDeckTravelBoatIndex=p.Projection.Boat;
                    s.Routing.RealPos=p.Target.Routing.RealPos;s.HasMirrorPose=false;
                    Clusterer.ResetPlayerBubbleAffinity(s.NetId);
                    StepClustering(CurrentLogicMs(),forceRun:true);
                    // Rebind exactly once to the expected membership assignment
                    // while retaining the two existing authority producers.
                    p.Projection.Bubble=p.Target.Routing.BubbleId;p.Projection.BubbleEpoch=p.Target.Routing.BubbleEpoch;
                    p.TargetFence=SupportFence(p.Target);
                    p.SourceAfterBubble=p.SourceLeader.Routing.BubbleId;p.SourceAfterEpoch=p.SourceLeader.Routing.BubbleEpoch;
                    if(!RemoteDeckCurrent(p,custody:true,requireFresh:false)){
                        _deckTeleports.Remove(s);s.AdminDirectTeleportPending=false;RestoreDeckRoute(p);
                        return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Remote bubble could not be staged safely.");
                    }
                }
                _transport.SendToPeer(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,AdminDeckTeleportWire.PackDirective(p.Projection));
            }catch{_deckTeleports.Remove(s);s.AdminDirectTeleportPending=false;RestoreDeckRoute(p);throw;}
            return new AdminWorkbenchReply(AdminWorkbenchCode.Pending,"Waiting for a verified native deck landing.");
        }
        internal void HandleDeckTeleportAck(WorldClientSession s,WorldAdminEnvelopeMsg packet)
        {
            if(s==null||!_deckTeleports.TryGetValue(s,out var p)||!AdminDeckTeleportWire.ReadAck(packet,out var token,out bool ok,out var pos,out var rot)||
                token!=p.Projection.Token||!ReferenceEquals(RosterPlayingPeer(s.PlayerId),s))return;
            if(!ok||!DeckTeleportCurrent(p)||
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
            s.AdminDeckTravelBoatIndex=0;s.AdvancePlayerPoseEpoch();s.Routing.RealPos=real;s.AboardBoatIndex=vessel.BoatIndex;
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
            if(!_deckTeleports.Remove(p.Actor))return;
            p.Actor.AdminDirectTeleportPending=false;RestoreDeckRoute(p);
            ResolveDeckReceipt(p,code,text);
            SendDeckResult(p,native);
        }
        private void RestoreDeckRoute(DeckTeleportPlan p)
        {
            if(!p.Staged)return;
            p.Staged=false;p.Actor.AdminDeckTravelBoatIndex=0;
            // Canonical actor row never changed during prewarm. Return only
            // routing interest; normal current source pose follows after release.
            if(p.Actor.PlayerPoseEpoch==p.Projection.OldPoseEpoch&&Database.Players.TryGetValue(p.Actor.PlayerId,out var actor)&&
                actor.SupportKind==SupportAnchorKind.Shore&&RosterPlayerFence(actor)==p.SourcePlayerFence&&
                (actor.SupportPos-p.Projection.Source).sqrMagnitude<=4f)
            {
                p.Actor.Routing.RealPos=p.SourceWorld;p.Actor.HasMirrorPose=false;
                Clusterer.ResetPlayerBubbleAffinity(p.Actor.NetId);
            }
        }
        private void TickAdminDeckTeleports(long now)
        {
            if(_deckTeleports.Count==0)return;
            foreach(var p in _deckTeleports.Values.ToArray())
                if(now>=p.Until||!DeckTeleportCurrent(p,custody:false,requireFresh:false))
                    FinishDeckTeleport(p,AdminWorkbenchCode.Conflict,"Deck teleport expired or changed.",0);
        }
        private void RetireAdminDeckTeleport(WorldClientSession s)
        {
            if(_deckTeleports.Count==0)return;
            if(_deckTeleports.TryGetValue(s,out var p)){
                _deckTeleports.Remove(s);s.AdminDirectTeleportPending=false;RestoreDeckRoute(p);
                ResolveDeckReceipt(p,AdminWorkbenchCode.Conflict,"Actor disconnected before arrival.");
            }
            foreach(var other in _deckTeleports.Values.Where(p=>p.Target==s).ToArray())
                FinishDeckTeleport(other,AdminWorkbenchCode.Conflict,"Target disconnected before arrival.",0);
        }
    }
}
