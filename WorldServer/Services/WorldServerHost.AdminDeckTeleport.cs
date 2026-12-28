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
            if(!SupportPeer(s)||s.AdminBodyFlight!=null||s.IsRelocating||IsPaused||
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
        private bool DeckActorClear(WorldClientSession s,bool custody)
        {
            return SupportOperator(s)&&s.AdminBodyFlight==null&&!s.IsRelocating&&!IsPaused&&
                s.PendingTeleportGuardUntilMs<=CurrentLogicMs()&&s.NativeRescue?.HoldingWallet!=true&&s.NativeRescue?.WaitingForShore!=true&&
                s.BeltWithdrawal==null&&s.PendingWalletDeltas.Count==0&&!s.DrainingWallet&&s.PendingCaulkOperation==0&&
                s.StagedLeaderFreightHand.Item==0&&(s.PreparedNativeShelfQuote==null||s.PreparedNativeShelfQuote.ExpiresAtLogicMs<CurrentLogicMs())&&
                (!custody||!HasUnsettledBodyHand(s.PlayerId)&&!PendingTradeTouchesPlayer(s.PlayerId))&&SupportFreshPose(s);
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
            return a.Routing.BubbleId==b.Routing.BubbleId&&a.Routing.BubbleEpoch==b.Routing.BubbleEpoch&&
                (a.Routing.RealPos-b.Routing.RealPos).sqrMagnitude<=AdminDeckTeleportWire.MaxRange*AdminDeckTeleportWire.MaxRange;
        }
        private AdminWorkbenchPrepared PrepareDeckTeleport(WorldClientSession s,AdminWorkbenchRequest r)
        {
            if(r.Payload?.Length!=16||s.AdminDirectTeleportPending)return SupportBlock("Deck teleport unavailable.");
            var b=RosterPlayingPeer(new Guid(r.Payload));
            if(!DeckPair(s,b,out var source,out var target,out var from,out var to)||
                !Clusterer.CurrentBubbles.TryGetValue(s.Routing.BubbleId,out var bubble)||bubble.LeaderNetId==0)
                return SupportBlock("Deck teleport requires a current loaded deck in your bubble (80 m), settled source, and non-private or personally permitted destination.");
            var p=new DeckTeleportPlan{Actor=s,Target=b,Role=ResolveWorkbenchRole(s),Lab=WorkbenchLabActive(),Acl=Identity.WorkbenchAclRevision,
                Subscription=s.SubscriptionId,Join=s.ScopedJoin,TargetEpoch=b.PlayerPoseEpoch,
                SourceFence=SupportFence(s),TargetFence=SupportFence(b),Until=ClockMs+30000,
                Projection=new AdminDeckTeleportWire.Directive{Run=r.RunId,Operation=r.OperationId,Token=Guid.NewGuid(),WorldEpoch=Database.WorldEpoch,
                    OldPoseEpoch=s.PlayerPoseEpoch,TargetNetId=b.NetId,Bubble=b.Routing.BubbleId,BubbleEpoch=b.Routing.BubbleEpoch,Leader=bubble.LeaderNetId,
                    Vessel=target.VesselId,Boat=target.BoatIndex,Generation=target.Generation,SourceVessel=source?.VesselId??Guid.Empty,
                    SourceBoat=source?.BoatIndex??0,SourceGeneration=source?.Generation??0,Source=from,Target=to}};
            return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,
                "Teleport yourself onto a verified free deck near:\n"+SupportIdentity(b)+"\nBoat #"+target.BoatIndex+
                "\nOnly your character moves. Position is saved normally; no crew or vessel changes."),p);
        }
        private bool DeckTeleportCurrent(DeckTeleportPlan p,bool custody=true)
        {
            if(p==null||p.Until<=ClockMs||p.Projection.WorldEpoch!=Database.WorldEpoch||p.Acl!=Identity.WorkbenchAclRevision||
                p.Role!=ResolveWorkbenchRole(p.Actor)||p.Lab!=WorkbenchLabActive()||p.Subscription!=p.Actor.SubscriptionId||
                !p.Join.Equals(p.Actor.ScopedJoin)||_adminWorkbench?.IsCurrentWorkbenchRun(p.Projection.Run)!=true||
                !DeckPair(p.Actor,p.Target,out var source,out var target,out var from,out var to,custody)||
                p.SourceFence!=SupportFence(p.Actor)||p.TargetFence!=SupportFence(p.Target)||
                p.Projection.OldPoseEpoch!=p.Actor.PlayerPoseEpoch||p.TargetEpoch!=p.Target.PlayerPoseEpoch||
                !Clusterer.CurrentBubbles.TryGetValue(p.Projection.Bubble,out var bubble)||bubble.BubbleEpoch!=p.Projection.BubbleEpoch||
                bubble.LeaderNetId!=p.Projection.Leader)return false;
            var d=p.Projection;
            return d.Vessel==target.VesselId&&d.Boat==target.BoatIndex&&d.Generation==target.Generation&&
                d.SourceVessel==(source?.VesselId??Guid.Empty)&&d.SourceBoat==(source?.BoatIndex??0)&&
                d.SourceGeneration==(source?.Generation??0)&&
                (d.Source-from).sqrMagnitude<=1f&&(d.Target-to).sqrMagnitude<=1f;
        }
        private AdminWorkbenchReply ApplyDeckTeleport(WorldClientSession s,AdminWorkbenchRequest r,object state)
        {
            if(!(state is DeckTeleportPlan p)||p.Actor!=s||p.Projection.Operation!=r.OperationId||s.AdminDirectTeleportPending||
                !DeckTeleportCurrent(p))return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Player, deck or bubble changed. Refresh.");
            p.Until=ClockMs+5000;
            _deckTeleports.Add(s,p);s.AdminDirectTeleportPending=true;
            try{_transport.SendToPeer(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,AdminDeckTeleportWire.PackDirective(p.Projection));}
            catch{_deckTeleports.Remove(s);s.AdminDirectTeleportPending=false;throw;}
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
            s.AdvancePlayerPoseEpoch();s.Routing.RealPos=real;s.AboardBoatIndex=vessel.BoatIndex;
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
            p.Actor.AdminDirectTeleportPending=false;
            ResolveDeckReceipt(p,code,text);
            SendDeckResult(p,native);
        }
        private void TickAdminDeckTeleports(long now)
        {
            if(_deckTeleports.Count==0)return;
            foreach(var p in _deckTeleports.Values.ToArray())
                if(now>=p.Until||!DeckTeleportCurrent(p,custody:false))
                    FinishDeckTeleport(p,AdminWorkbenchCode.Conflict,"Deck teleport expired or changed.",0);
        }
        private void RetireAdminDeckTeleport(WorldClientSession s)
        {
            if(_deckTeleports.Count==0)return;
            if(_deckTeleports.TryGetValue(s,out var p)){
                _deckTeleports.Remove(s);s.AdminDirectTeleportPending=false;
                ResolveDeckReceipt(p,AdminWorkbenchCode.Conflict,"Actor disconnected before arrival.");
            }
            foreach(var other in _deckTeleports.Values.Where(p=>p.Target==s).ToArray())
                FinishDeckTeleport(other,AdminWorkbenchCode.Conflict,"Target disconnected before arrival.",0);
        }
    }
}
