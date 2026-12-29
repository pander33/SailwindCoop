using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private sealed class DirectTeleportPlan
        {
            internal WorldClientSession Actor,Target;
            internal string ActorFence,TargetFence,Scene;
            internal Guid DurableOperation;
            internal ulong Acl;
            internal uint Subscription;
            internal ScopedJoinKey Join;
            internal AdminWorkbenchRole Role;
            internal bool Lab;
            internal long Until;
            internal AdminPlayerTeleportWire.Directive Projection;
        }
        private readonly Dictionary<WorldClientSession,DirectTeleportPlan> _directTeleports=new Dictionary<WorldClientSession,DirectTeleportPlan>();
        private void RegisterAdminDirectTeleport(AdminWorkbenchRegistry registry)
        {
            registry.AddWrite(AdminPlayerTeleportWire.Action,false,PrepareDirectTeleport,ApplyDirectTeleport,
                (s,r)=>EconomyEngine.FindAdminReceipt(Database,RosterOperation(s,r).ToString("N"))==null?
                    new AdminWorkbenchReply(AdminWorkbenchCode.Unknown,"No retained relocation receipt."):
                    new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"Direct self relocation committed."),
                waitForNativeAck:true,receiptOnly:true);
        }

        private bool DirectTarget(WorldClientSession s)
        {
            return SupportTargetLive(s)&&!s.AdminDirectTeleportPending&&s.AdminBodyFlight==null&&!FreeBodySupportHeld(s)&&!s.IsRelocating&&
                s.PendingTeleportGuardUntilMs<=CurrentLogicMs()&&s.AboardBoatIndex==0&&s.MirrorPoseVessel==Guid.Empty&&SupportFreshPose(s)&&
                Database.Players.TryGetValue(s.PlayerId,out var p)&&p.SupportKind==SupportAnchorKind.Shore&&
                p.HasCompletedInitialSpawn&&!p.IsSleeping&&IsReasonablePos(p.SupportPos)&&(p.SupportPos-s.Routing.RealPos).sqrMagnitude<=4f;
        }
        private bool DirectPair(WorldClientSession a,WorldClientSession b,bool checkWork=true)
        {
            if(a.AdminPlayerMoveToken!=Guid.Empty||a.AdminPlayerMoveLanding||b?.AdminPlayerMoveToken!=Guid.Empty||b?.AdminPlayerMoveLanding==true||!SupportOperator(a)||!SupportShore(a,allowDirectPending:true,checkWork:checkWork)||a==b||!DirectTarget(b))return false;
            // SupportSceneKey is a saved join hint, not a current scene witness.
            // Current shared bubble and native loaded geometry prove this short move.
            return a.Routing.BubbleId==b.Routing.BubbleId&&a.Routing.BubbleEpoch==b.Routing.BubbleEpoch&&
                (a.Routing.RealPos-b.Routing.RealPos).sqrMagnitude<=AdminPlayerTeleportWire.MaxRange*AdminPlayerTeleportWire.MaxRange;
        }
        private AdminWorkbenchPrepared PrepareDirectTeleport(WorldClientSession s,AdminWorkbenchRequest r)
        {
            if(r.Payload?.Length!=16||!SupportOperator(s)||s.AdminDirectTeleportPending)return SupportBlock("Direct teleport unavailable.");
            var target=RosterPlayingPeer(new Guid(r.Payload));
            if(!DirectPair(s,target))return SupportBlock("Direct teleport requires two fresh, dry shore poses in the same loaded area (80 m). Use Visit at nearby pier for distant shore. Deck and unloaded targets are not supported.");
            if(Database.RequiresNativeLampSockets||!RosterReceiptRoom())return SupportBlock("Current storage layout does not support this relocation.");
            var p=new DirectTeleportPlan{Actor=s,Target=target,ActorFence=SupportFence(s),TargetFence=SupportFence(target),
                Scene=Database.Players[s.PlayerId].SupportSceneKey,DurableOperation=RosterOperation(s,r),Acl=Identity.WorkbenchAclRevision,
                Subscription=s.SubscriptionId,Join=s.ScopedJoin,Role=ResolveWorkbenchRole(s),Lab=WorkbenchLabActive(),
                Until=ClockMs+60000,Projection=new AdminPlayerTeleportWire.Directive{Run=r.RunId,Operation=r.OperationId,Token=Guid.NewGuid(),
                    WorldEpoch=Database.WorldEpoch,OldPoseEpoch=s.PlayerPoseEpoch,TargetNetId=target.NetId,Source=s.Routing.RealPos,Target=target.Routing.RealPos}};
            return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,
                "Teleport yourself near:\n"+SupportIdentity(target)+"\nA free, dry native surface 1–4 m from this player must be confirmed. No target, ship or crew changes."),p);
        }
        private bool DirectTeleportCurrent(DirectTeleportPlan p,bool checkWork=true)
        {
            if(p==null||p.Until<=ClockMs||p.Projection.WorldEpoch!=Database.WorldEpoch||p.Acl!=Identity.WorkbenchAclRevision||
                p.Role!=ResolveWorkbenchRole(p.Actor)||p.Lab!=WorkbenchLabActive()||p.Subscription!=p.Actor.SubscriptionId||
                !p.Join.Equals(p.Actor.ScopedJoin)||_adminWorkbench?.IsCurrentWorkbenchRun(p.Projection.Run)!=true||!DirectPair(p.Actor,p.Target,checkWork)||
                p.ActorFence!=SupportFence(p.Actor)||p.TargetFence!=SupportFence(p.Target)||p.Projection.OldPoseEpoch!=p.Actor.PlayerPoseEpoch||
                p.Projection.TargetNetId!=p.Target.NetId||p.Scene!=Database.Players[p.Actor.PlayerId].SupportSceneKey)return false;
            float drift=AdminPlayerTeleportWire.TargetDrift;
            return (p.Projection.Source-p.Actor.Routing.RealPos).sqrMagnitude<=drift*drift&&
                (p.Projection.Target-p.Target.Routing.RealPos).sqrMagnitude<=drift*drift;
        }

        private AdminWorkbenchReply ApplyDirectTeleport(WorldClientSession s,AdminWorkbenchRequest r,object state)
        {
            var p=state as DirectTeleportPlan;
            if(p==null||p.Actor!=s||p.DurableOperation!=RosterOperation(s,r)||s.AdminDirectTeleportPending||!DirectTeleportCurrent(p))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Player or support changed. Refresh.");
            p.Projection.Source=s.Routing.RealPos;p.Projection.Target=p.Target.Routing.RealPos;
            p.Until=ClockMs+5000;
            _directTeleports.Add(s,p);s.AdminDirectTeleportPending=true;
            try{
                _transport.SendToPeer(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,AdminPlayerTeleportWire.PackDirective(p.Projection));
            }catch{
                // No controller Pending receipt will be installed after a send
                // exception. Retire this lease so no late ACK can commit.
                _directTeleports.Remove(s);s.AdminDirectTeleportPending=false;throw;
            }
            return new AdminWorkbenchReply(AdminWorkbenchCode.Pending,"Waiting for a verified native landing.");
        }
        private bool DirectLandingClear(WorldClientSession actor,Vector3 position)
        {
            // Remote player avatars have no native colliders. Check the current
            // canonical positions as well, including a just-committed concurrent
            // teleport whose new mirror pose has not yet arrived.
            foreach(var peer in _sessionsById.Values)
                if(peer!=actor&&peer.Stage==PeerJoinStage.Playing&&peer.Routing.IsPlaying&&
                    peer.Routing.BubbleId==actor.Routing.BubbleId&&IsReasonablePos(peer.Routing.RealPos)&&
                    AdminPlayerTeleportWire.Occupied(position,peer.Routing.RealPos))return false;
            return true;
        }

        internal void HandleDirectTeleportAck(WorldClientSession s,WorldAdminEnvelopeMsg packet)
        {
            if(s==null||!_directTeleports.TryGetValue(s,out var p)||!AdminPlayerTeleportWire.ReadAck(packet,out var token,out bool ok,out var pos)||
                token!=p.Projection.Token||!ReferenceEquals(RosterPlayingPeer(s.PlayerId),s))return;
            if(!ok||!DirectTeleportCurrent(p)||!IsReasonablePos(pos)||
                !AdminPlayerTeleportWire.Bounded(p.Projection.Target,pos)||!AdminPlayerTeleportWire.Bounded(p.Target.Routing.RealPos,pos)||
                !DirectLandingClear(s,pos)||Database.RequiresNativeLampSockets||!RosterReceiptRoom()){
                FinishDirectTeleport(p,AdminWorkbenchCode.Conflict,"No safe current landing; no teleport committed.",0);return;
            }
            try{
                if(WriteAndPruneCheckpoint(adminBaseline:true)==null||RequiresStorageRecovery||IsDraining||!DirectTeleportCurrent(p)||!DirectLandingClear(s,pos)){
                    FinishDirectTeleport(p,AdminWorkbenchCode.Conflict,"Storage or player changed; no teleport committed.",0);return;
                }
                string facts=p.Actor.PlayerId.ToString("N")+"/"+p.Target.PlayerId.ToString("N")+"/"+
                    pos.x.ToString("R",CultureInfo.InvariantCulture)+"/"+pos.y.ToString("R",CultureInfo.InvariantCulture)+"/"+pos.z.ToString("R",CultureInfo.InvariantCulture);
                string fingerprint;
                using(var hash=SHA256.Create())fingerprint=BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(facts))).Replace("-","");
                // Same existing actor-only WAL mutation as the surveyed-pier
                // path. Port -1 preserves the original last-visited port.
                Economy.CommitAdminPlayerEvacuate(p.DurableOperation.ToString("N"),fingerprint,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),s.PlayerId,-1,p.Scene,pos);
                s.AdvancePlayerPoseEpoch();s.Routing.RealPos=pos;s.AboardBoatIndex=0;s.HasMirrorPose=false;
                s.AwaitingAdminDirectLanding=true;s.AdminDirectLandingAnchor=pos;s.AdminDirectLandingUntil=CurrentLogicMs()+2500;
                Clusterer.ResetPlayerBubbleAffinity(s.NetId);
                FinishDirectTeleport(p,AdminWorkbenchCode.Applied,"Direct self relocation committed.",1);
            }catch(Exception){
                FinishDirectTeleport(p,AdminWorkbenchCode.Unknown,"Relocation outcome uncertain; reconnect and check the receipt.",2);return;
            }
            StepClustering(CurrentLogicMs(),forceRun:true);
            BroadcastCrewRosterToAllPlaying();
        }
        private void FinishDirectTeleport(DirectTeleportPlan p,AdminWorkbenchCode code,string text,byte native)
        {
            if(!_directTeleports.Remove(p.Actor))return;
            p.Actor.AdminDirectTeleportPending=false;
            _adminWorkbench?.TryResolvePending(p.Projection.Run,p.Projection.Operation,p.Actor,AdminPlayerTeleportWire.Action,ClockMs,
                ResolveWorkbenchRole(p.Actor),WorkbenchLabActive(),Identity.WorkbenchAclRevision,new AdminWorkbenchReply(code,text));
            if(ReferenceEquals(RosterPlayingPeer(p.Actor.PlayerId),p.Actor))
                _transport.SendToPeer(p.Actor.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                    AdminPlayerTeleportWire.Result(p.Projection.Token,native,p.Actor.PlayerPoseEpoch));
        }
        private void TickAdminDirectTeleports(long now)
        {
            if(_directTeleports.Count==0)return;
            foreach(var p in _directTeleports.Values.ToArray())
                if(now>=p.Until||!DirectTeleportCurrent(p,checkWork:false))
                    FinishDirectTeleport(p,AdminWorkbenchCode.Conflict,"Target or landing permission expired; no teleport committed.",0);
        }
        private void RetireAdminDirectTeleport(WorldClientSession s)
        {
            if(_directTeleports.Count==0)return;
            if(_directTeleports.TryGetValue(s,out var p)){
                _directTeleports.Remove(s);s.AdminDirectTeleportPending=false;
                _adminWorkbench?.TryResolvePending(p.Projection.Run,p.Projection.Operation,p.Actor,AdminPlayerTeleportWire.Action,ClockMs,
                    ResolveWorkbenchRole(s),WorkbenchLabActive(),Identity.WorkbenchAclRevision,new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Actor disconnected before commit."));
            }
            foreach(var other in _directTeleports.Values.Where(p=>p.Target==s).ToArray())
                FinishDirectTeleport(other,AdminWorkbenchCode.Conflict,"Target disconnected before commit.",0);
        }
    }
}
