using System;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private long _moveHelloTicket=long.MinValue;
        private AdminPlayerMoveControl.Directive _moveDirective;
        private Transform _moveHull,_moveWalk;
        private Rigidbody _moveBoatBody;
        private CharacterController _moveBody;
        private OVRPlayerController _moveMotor;
        private PlayerClimb _moveClimb;
        private PlayerSwimming _moveSwim;
        private bool _moveHoldMotor,_moveHoldClimb,_moveHoldSwim,_moveFrozen,_moveReady,_moveCommitted,_movePreparedOk;
        private uint _moveEpoch,_moveGeneration;
        private Vector3 _moveDestination,_moveSource,_moveHullDestination;
        private Quaternion _moveSourceRot;
        private float _moveDeadline,_moveFixed,_moveProofAt=-1f;
        private VesselHandoverSnapshotMsg _moveFinal;
        internal bool PlayerMoveInputBlocked=>_moveDirective!=null&&(_moveDirective.Roles&(AdminPlayerMoveControl.Rider|AdminPlayerMoveControl.Ashore))!=0;
        internal bool PlayerMoveHoldsBoat(ushort boat)=>_moveFrozen&&_moveDirective?.Boat==boat;

        private bool MoveNativeContext()
        {
            var c=CoopBehaviour.Instance;
            return c!=null&&ReferenceEquals(c.Dedicated,this)&&HasPublishedWorldSession&&IsConnected&&
                GameState.playing&&!GameState.currentlyLoading&&GameState.loadingScenes==0&&!GameState.recovering&&
                !GameState.sleeping&&!GameState.inBed&&!c.WorldGameplayPaused&&!c.LeavingWorld&&!c.HostThisGameTransitionVisible&&
                !c.AdminBodyFlightActive&&!c.AdminFreeBodyRelocationBlocked&&!c.AdminObservationActive&&
                !_moveCommitted&&PendingPanelLanding==null&&!VesselRelocationRunner.IsRelocating&&
                !HasUnsettledBodyFlightWork&&CoordSpace.Ready&&c.Teleport!=null&&!c.Teleport.Busy&&c.Players!=null;
        }
        private bool MoveKnownHull(AdminPlayerMoveControl.Directive d,uint generation,out Transform hull,out Transform walk)
        {
            hull=walk=null;var c=CoopBehaviour.Instance;
            return c?.Authority!=null&&Bubbles.TryGetKnownVesselState(d.Boat,out var manifest)&&manifest!=null&&
                manifest.VesselId==d.Vessel&&manifest.Generation==generation&&BoatGenerationBook.Session.Get(d.Boat)==generation&&
                c.Teleport.TryAdminDeckFrame(d.Boat,out hull,out walk);
        }

        private bool HoldMoveParticipant(AdminPlayerMoveControl.Directive d)
        {
            var c=CoopBehaviour.Instance;
            _moveBody=Refs.charController;_moveMotor=Refs.ovrController;
            if(_moveBody==null||_moveMotor==null||_moveBody.transform!=_moveMotor.transform||!_moveBody.enabled||!_moveMotor.enabled||
                !AdminBodyNative.Ready||!AdminObservationInputPatches.Ready||c.ModalOverlayOpen||c.MenuTypingText||
                c.Knockdown?.Down==true||c.Sit?.Sitting==true||PlayerSit.Instance?.Sitting==true||
                c.Dice?.Input?.BlocksDirectTeleport==true||!InputScopePatches.CanObserveWithoutReleasingHands())return false;
            var observer=c.Players.ResolveLocalPlayerBodyNow();if(observer==null)return false;
            bool rider=(d.Roles&AdminPlayerMoveControl.Rider)!=0;
            if(rider)
            {
                if(!MoveKnownHull(d,d.Generation,out _moveHull,out _moveWalk)||
                    !LocalEmbark.TryGetFrame(out var hull,out var walk)||hull!=_moveHull||walk!=_moveWalk||
                    !c.Teleport.ProvesAdminDeckLanding(hull,walk,observer.position))return false;
                _moveSource=hull.InverseTransformPoint(observer.position);_moveSourceRot=Quaternion.Inverse(hull.rotation)*observer.rotation;
            }
            else
            {
                if(LocalEmbark.TryGetFrame(out _,out _))return false;
                _moveSource=CoordSpace.LocalToReal(observer.position);_moveSourceRot=Quaternion.identity;
            }
            if((_moveSource-d.Local).sqrMagnitude>2.25f||!AdminDeckTeleportWire.Rotation(_moveSourceRot))return false;
            foreach(var climb in UnityEngine.Object.FindObjectsOfType<PlayerClimb>())
                if(AdminBodyNative.OwnClimb(climb,_moveBody,_moveMotor)){if(_moveClimb!=null)return false;_moveClimb=climb;}
            foreach(var swim in UnityEngine.Object.FindObjectsOfType<PlayerSwimming>())
                if(AdminBodyNative.OwnSwim(swim,_moveBody)){if(_moveSwim!=null)return false;_moveSwim=swim;}
            if(_moveClimb==null||!_moveClimb.enabled||_moveSwim==null||!_moveSwim.enabled||!AdminBodyNative.SettledClimb(_moveClimb))return false;
            _moveMotor.enabled=false;_moveHoldMotor=true;
            _moveClimb.enabled=false;_moveHoldClimb=true;
            _moveSwim.enabled=false;_moveHoldSwim=true;
            return true;
        }

        private bool HoldMoveProducer(AdminPlayerMoveControl.Directive d)
        {
            var c=CoopBehaviour.Instance;
            if(c?.Authority==null||!c.Authority.SimulatesBoat(d.Boat)||c.Authority.IsScopedLeasePending(d.Boat)||
                BoatSync.IsHandoverAwaitingSnapshot(d.Boat)||!MoveKnownHull(d,d.Generation,out var hull,out var walk)||
                !c.Boats.TryGetSimulatedBodyPose(d.Boat,out _,out _,out _,out _))return false;
            // Do not change any other producer or bubble. The exact hull is
            // pinned using the existing handover physics hold.
            if(!c.Boats.FreezeForHandover(d.Boat,out var pos,out var rot,out var lin,out var ang))return false;
            _moveFrozen=true;_moveHull=hull;_moveWalk=walk;
            _moveBoatBody=BoatSync.ResolveSaveableBody(hull)?.GetComponent<Rigidbody>();if(_moveBoatBody==null||!_moveBoatBody.isKinematic)return false;
            BubbleClientController.CaptureBoatSubsystems(hull,out var ropes,out var rudder,out var wheel,out var anchor,out var damage,true);
            var items=c.Items.CaptureHandoverDeckItems(hull);
            if(!c.Items.ApplyHandoverDeckItems(hull,items,restoreVelocity:false))return false;
            _moveFinal=new VesselHandoverSnapshotMsg{HandoverId=0,NewEpoch=0,BoatIndex=d.Boat,Generation=d.Generation,
                Tick=CurrentStreamTick,RealPos=pos,Rot=rot,LinearVel=lin,AngularVel=ang,RopeLengths=ropes,RudderInput=rudder,
                WheelLocked=wheel,Anchor=anchor,Moorings=BubbleClientController.CaptureBoatMoorings(d.Boat,hull),Damage=damage,LiveItems=items};
            BoatDamageSync.CaptureFlooding(hull,_moveFinal);
            return true;
        }

        private bool SendMovePacket(WorldAdminEnvelopeMsg msg,byte channel=PeerExt.InteractiveChannel)
        {
            if(!IsConnected||!HasPublishedWorldSession||_serverPeer?.ConnectionState!=ConnectionState.Connected||!CanSendScopedMessage(msg))return false;
            if(channel==PeerExt.MarketChannel)return SendMarketEnvelope(msg);
            try{_serverPeer.Send(Protocol.WriteShared(msg),channel,DeliveryMethod.ReliableOrdered);NetTrafficStats.RecordSend(msg.Type,msg.Payload.Length+7);return true;}
            catch{return false;}
        }

        private void ReceiveAdminPlayerMove(WorldAdminEnvelopeMsg msg)
        {
            if(AdminPlayerMoveControl.ReadStart(msg,out var d))
            {
                if(_moveDirective!=null||DirectTeleportPoseBlocked||d.World!=WorldEpoch||d.PoseEpoch!=PlayerPoseEpoch)return;
                _moveSource=Vector3.zero;_moveSourceRot=Quaternion.identity;_moveDirective=d;_moveDeadline=Time.realtimeSinceStartup+9f;_moveFixed=Time.fixedTime;
                try
                {
                    if(!MoveNativeContext()||
                        ((d.Roles&(AdminPlayerMoveControl.Rider|AdminPlayerMoveControl.Ashore))!=0&&!HoldMoveParticipant(d))||
                        ((d.Roles&AdminPlayerMoveControl.Producer)!=0&&!HoldMoveProducer(d)))
                    {RefusePlayerMove();return;}
                }
                catch(Exception e){Plugin.Logger?.LogWarning("[Admin move] native preparation: "+e.GetType().Name);RefusePlayerMove();}
                return;
            }
            if(!AdminPlayerMoveControl.ReadDecision(msg,out var token,out var committed,out var generation,out var epoch,out var dest,out var hullDest)||
                _moveDirective==null||_moveDirective.Token!=token)return;
            if(!committed){ResetAdminPlayerMove();return;}
            if(generation!=_moveDirective.Generation+1||!_movePreparedOk)return;
            // Native mover hold is separate from ongoing logical input fence.
            bool restored=ReleaseMoveHolds(releaseMotor:false);
            _moveCommitted=true;_moveEpoch=epoch;_moveGeneration=generation;_moveDestination=dest;_moveHullDestination=hullDest;_moveProofAt=-1f;
            _moveDeadline=Time.realtimeSinceStartup+40f;_moveFixed=Time.fixedTime;
            if(!restored)Plugin.Logger?.LogWarning("[Admin move] native mover restoration requires verification.");
            if((_moveDirective.Roles&(AdminPlayerMoveControl.Rider|AdminPlayerMoveControl.Ashore))==0)ResetAdminPlayerMove();
        }

        private void RefusePlayerMove()
        {
            if(_moveDirective==null||_moveCommitted)return;
            _moveReady=true;_movePreparedOk=false; // only send once; release after exact authoritative refusal
            SendMovePacket(AdminPlayerMoveControl.ReadyAt(_moveDirective.Token,false,Vector3.zero,Quaternion.identity,null));
        }
        private bool MoveSourceProved()
        {
            var d=_moveDirective;var c=CoopBehaviour.Instance;
            if(d==null||!MoveNativeContext()||d.PoseEpoch!=PlayerPoseEpoch)return false;
            if(_moveFrozen&&(!MoveKnownHull(d,d.Generation,out var h,out var w)||h!=_moveHull||w!=_moveWalk||
                !c.Authority.SimulatesBoat(d.Boat)||_moveBoatBody==null||!_moveBoatBody.isKinematic||BoatSync.ResolveSaveableBody(h)?.GetComponent<Rigidbody>()!=_moveBoatBody))return false;
            if((d.Roles&(AdminPlayerMoveControl.Rider|AdminPlayerMoveControl.Ashore))==0)return true;
            if(_moveBody==null||Refs.charController!=_moveBody||_moveMotor==null||Refs.ovrController!=_moveMotor)return false;
            var body=c.Players.ResolveLocalPlayerBodyNow();if(body==null)return false;
            if((d.Roles&AdminPlayerMoveControl.Rider)!=0)
                return LocalEmbark.TryGetFrame(out var hull,out var walk)&&hull==_moveHull&&walk==_moveWalk&&
                    (hull.InverseTransformPoint(body.position)-_moveSource).sqrMagnitude<=.25f;
            return !LocalEmbark.TryGetFrame(out _,out _)&&(CoordSpace.LocalToReal(body.position)-_moveSource).sqrMagnitude<=.25f;
        }

        private bool MoveArrivalProved(out Vector3 local)
        {
            local=default;var d=_moveDirective;var c=CoopBehaviour.Instance;
            if(d==null||c==null||!HasPublishedWorldSession||!IsConnected||WorldEpoch!=d.World||PlayerPoseEpoch!=_moveEpoch||
                !GameState.playing||GameState.currentlyLoading||GameState.loadingScenes!=0||GameState.recovering||
                PendingPanelLanding!=null||VesselRelocationRunner.IsRelocating||!CoordSpace.Ready||Refs.charController==null||
                !Refs.charController.enabled||Time.fixedTime<=_moveFixed)return false;
            var body=c.Players.ResolveLocalPlayerBodyNow();if(body==null)return false;
            if((d.Roles&AdminPlayerMoveControl.Rider)!=0)
            {
                if(!MoveKnownHull(d,_moveGeneration,out var hull,out var walk)||
                    !LocalEmbark.TryGetFrame(out var h,out var w)||h!=hull||w!=walk||
                    !c.Teleport.ProvesAdminDeckLanding(hull,walk,body.position))return false;
                var hullBody=BoatSync.ResolveSaveableBody(hull);if(hullBody==null)return false;
                var actual=CoordSpace.LocalToReal(hullBody.position);var diff=actual-_moveHullDestination;
                if(diff.x*diff.x+diff.z*diff.z>25f||Math.Abs(diff.y)>10f)return false;
                local=hull.InverseTransformPoint(body.position);return (local-_moveDestination).sqrMagnitude<=.25f;
            }
            if(LocalEmbark.TryGetFrame(out _,out _)||PlayerSwimming.swimming||PlayerSwimming.observerSwimming||
                !Refs.charController.isGrounded)return false;
            local=CoordSpace.LocalToReal(body.position);return (local-_moveDestination).sqrMagnitude<=4f;
        }
        private void TickAdminPlayerMove()
        {
            if(SupportsAdminWorkbenchV1&&IsConnected&&HasPublishedWorldSession&&_moveHelloTicket!=JoinTicket)
            {
                if(SendWorkbenchEnvelope(AdminPlayerMoveControl.Hello()))_moveHelloTicket=JoinTicket;
            }
            var d=_moveDirective;if(d==null)return;
            if(!_moveCommitted&&!_moveReady&&Time.fixedTime>_moveFixed)
            {
                try
                {
                    if(!MoveSourceProved()||!SendMovePacket(AdminPlayerMoveControl.Drained(d.Token),PeerExt.MarketChannel)||
                        !SendMovePacket(AdminPlayerMoveControl.Drained(d.Token)))
                    {RefusePlayerMove();return;}
                    _moveReady=true;
                    _movePreparedOk=SendMovePacket(AdminPlayerMoveControl.ReadyAt(d.Token,true,_moveSource,_moveSourceRot,_moveFinal));if(!_movePreparedOk)RefusePlayerMove();
                }
                catch{RefusePlayerMove();}
            }
            else if(_moveCommitted)
            {
                // The old panel landing path runs from SendLocalPose, which is held
                // until this exact combined operation settles. Start the selected
                // surveyed shore point explicitly, never a different native recovery node.
                var landing=PendingPanelLanding;
                if((d.Roles&AdminPlayerMoveControl.Ashore)!=0&&landing!=null&&PlayerPoseEpoch==_moveEpoch&&
                    GameState.playing&&!GameState.currentlyLoading&&GameState.loadingScenes==0&&!VesselRelocationRunner.IsRelocating)
                {
                    VesselRelocationRunner.StartPlayerOnlyRelocation(CoopBehaviour.Instance,null,null,_moveDestination-Vector3.up,
                        destinationPortIndex:-1,onDone:(ok,_)=>{if(ok&&GameState.loadingScenes==0&&ReferenceEquals(PendingPanelLanding,landing))PendingPanelLanding=null;});
                    _moveProofAt=-1f;
                }
                if(MoveArrivalProved(out var pos))
                {
                    if(_moveProofAt<0)_moveProofAt=Time.fixedTime;
                    else if(Time.fixedTime>_moveProofAt&&ReleaseMoveHolds()&&SendMovePacket(AdminPlayerMoveControl.Arrival(d.Token,_moveEpoch,true,pos)))
                    {ResetAdminPlayerMove();CoopBehaviour.Instance?.ShowToast("Moved with the selected vessel.",5f);return;}
                }
                else _moveProofAt=-1f;
                if(Time.realtimeSinceStartup>=_moveDeadline)
                {
                    SendMovePacket(AdminPlayerMoveControl.Arrival(d.Token,_moveEpoch,false,Vector3.zero));
                    ResetAdminPlayerMove();CoopBehaviour.Instance?.ShowToast("Relocation committed; verify your current position.",5f);
                }
            }
            // Before commit exact refusal or transport teardown releases holds;
            // a delayed authoritative result must not race a local timeout.
        }

        private bool ReleaseMoveHolds(bool releaseMotor=true)
        {
            var d=_moveDirective;var c=CoopBehaviour.Instance;
            bool frozen=_moveFrozen;_moveFrozen=false;
            bool restore=AdminDeckReleaseGate.TryAll(
                ()=>{if(releaseMotor&&_moveHoldMotor&&_moveMotor!=null)_moveMotor.enabled=true;},
                ()=>{if(releaseMotor&&_moveHoldClimb&&_moveClimb!=null)_moveClimb.enabled=true;},
                ()=>{if(releaseMotor&&_moveHoldSwim&&_moveSwim!=null)_moveSwim.enabled=true;},
                ()=>{
                    if(frozen&&d!=null&&c?.Authority!=null&&c.Authority.SimulatesBoat(d.Boat)&&
                        !c.Authority.IsScopedLeasePending(d.Boat)&&!BoatSync.IsHandoverAwaitingSnapshot(d.Boat))
                    {c.Boats?.DisengageSlave(d.Boat);c.Items?.ReleaseHandoverDeckItems(_moveHull,_moveFinal?.LiveItems);}
                });
            if(releaseMotor)_moveHoldMotor=_moveHoldClimb=_moveHoldSwim=false;return restore;
        }
        private void ResetAdminPlayerMove()
        {
            if(_moveDirective==null)return;
            ReleaseMoveHolds();_moveDirective=null;_moveHull=_moveWalk=null;_moveBody=null;_moveMotor=null;_moveClimb=null;_moveSwim=null;
            _moveFinal=null;_moveBoatBody=null;_moveReady=_moveCommitted=_movePreparedOk=false;_moveEpoch=_moveGeneration=0;
        }
    }
}
