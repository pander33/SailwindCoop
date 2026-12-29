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
        private Transform _moveHull,_moveWalk,_moveObserver;
        private int _moveBodyScene,_movePlayScene,_moveProbeAttempts;
        private Rigidbody _moveBoatBody;
        private CharacterController _moveBody;
        private OVRPlayerController _moveMotor;
        private PlayerClimb _moveClimb;
        private PlayerSwimming _moveSwim;
        private AdminBodyShoreAnchor _moveShoreProof;
        private BoatTeleport.AdminRiderSupportWitness _moveRiderSupport;
        private bool _moveHoldMotor,_moveHoldClimb,_moveHoldSwim,_moveFrozen,_moveCargoHeld,_moveReady,_moveCommitted,_movePreparedOk,_moveRetryAttempted;
        private uint _moveEpoch,_moveGeneration;
        private Vector3 _moveDestination,_moveSource,_moveHullDestination;
        private Quaternion _moveSourceRot;
        private float _moveDeadline,_moveFixed,_moveProofAt=-1f,_moveNextProjectionProbe;
        private VesselHandoverSnapshotMsg _moveFinal;
        private AdminPlayerMoveControl.BoundChart[] _moveBoundCharts;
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
            return c?.Authority!=null&&!c.Authority.IsServerBoatFenced(d.Boat)&&(c.Authority.SimulatesBoat(d.Boat)||c.Authority.DrivesRemoteBoat(d.Boat))&&
                Bubbles.TryGetKnownVesselState(d.Boat,out var manifest)&&manifest!=null&&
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
            _moveObserver=observer;_moveBodyScene=_moveBody.gameObject.scene.handle;_movePlayScene=UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
            bool rider=(d.Roles&AdminPlayerMoveControl.Rider)!=0;
            if(rider)
            {
                if(!MoveKnownHull(d,d.Generation,out _moveHull,out _moveWalk)||
                    !LocalEmbark.TryGetFrame(out var hull,out var walk)||hull!=_moveHull||walk!=_moveWalk||
                    !c.Teleport.TryObserveAdminRiderSupport(hull,walk,_moveBody,observer,out _moveRiderSupport))return false;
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
            _moveHull=hull;_moveWalk=walk;_moveBoatBody=BoatSync.ResolveSaveableBody(hull)?.GetComponent<Rigidbody>();
            if(_moveBoatBody==null)return false;
            _moveFrozen=true;
            if(!c.Boats.FreezeForHandover(d.Boat,out var pos,out var rot,out var lin,out var ang)||!_moveBoatBody.isKinematic)return false;
            BubbleClientController.CaptureBoatSubsystems(hull,out var ropes,out var rudder,out var wheel,out var anchor,out var damage,true);
            var items=c.Items.CaptureHandoverDeckItems(hull);
            _moveBoundCharts=c.Items.CaptureAdminMoveBoundCharts(hull,walk);
            // Store exact source rows and velocity BEFORE any partially
            // successful native puppet/pose apply; refusal can restore them.
            _moveFinal=new VesselHandoverSnapshotMsg{HandoverId=0,NewEpoch=0,BoatIndex=d.Boat,Generation=d.Generation,
                Tick=CurrentStreamTick,RealPos=pos,Rot=rot,LinearVel=lin,AngularVel=ang,RopeLengths=ropes,RudderInput=rudder,
                WheelLocked=wheel,Anchor=anchor,Moorings=BubbleClientController.CaptureBoatMoorings(d.Boat,hull),Damage=damage,LiveItems=items};
            BoatDamageSync.CaptureFlooding(hull,_moveFinal);
            _moveCargoHeld=true;
            if(c.Items.ApplyHandoverDeckItems(hull,items,out var reason,restoreVelocity:false))return true;
            Plugin.Logger?.LogWarning("[Admin move] native deck preparation: "+reason);
            return false;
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
            if(!committed){if(!ReleaseMoveHolds())MoveUncertain("native refusal release");else ResetAdminPlayerMove();return;}
            if(generation!=_moveDirective.Generation+1||!_movePreparedOk||_moveCommitted)return;
            // Ship physics is handed to the ordinary relocation runner;
            // the exact character motor remains held until destination proof.
            bool restored=ReleaseMoveHolds(releaseMotor:false);
            _moveCommitted=true;_moveEpoch=epoch;_moveGeneration=generation;_moveDestination=dest;_moveHullDestination=hullDest;_moveProofAt=-1f;
            _moveDeadline=Time.realtimeSinceStartup+40f;_moveFixed=Time.fixedTime;_moveNextProjectionProbe=Time.realtimeSinceStartup+1f;_moveProbeAttempts=0;
            if(!restored)MoveUncertain("native hull restoration");

        }

        private void RefusePlayerMove()
        {
            if(_moveDirective==null||_moveCommitted)return;
            _moveReady=true;_movePreparedOk=false;
            SendMovePacket(AdminPlayerMoveControl.ReadyAt(_moveDirective.Token,false,Vector3.zero,Quaternion.identity,null));
        }
        private bool MoveBodyCurrent(Transform currentWalk=null)=>
            _moveBody!=null&&_moveBody==Refs.charController&&_moveMotor!=null&&_moveMotor==Refs.ovrController&&
            _moveBody.enabled&&_moveBody.gameObject.activeInHierarchy&&
            (_moveBody.gameObject.scene.handle==_moveBodyScene||currentWalk!=null&&
                _moveBody.transform.parent==currentWalk&&_moveBody.gameObject.scene==currentWalk.gameObject.scene)&&
            UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle==_movePlayScene&&
            CoopBehaviour.Instance?.Players?.ResolveLocalPlayerBodyNow()==_moveObserver;

        private bool MoveSourceProved()
        {
            var d=_moveDirective;var c=CoopBehaviour.Instance;
            if(d==null||!MoveNativeContext()||d.PoseEpoch!=PlayerPoseEpoch)return false;
            if(_moveFrozen&&(!MoveKnownHull(d,d.Generation,out var h,out var w)||h!=_moveHull||w!=_moveWalk||
                !c.Authority.SimulatesBoat(d.Boat)||_moveBoatBody==null||!_moveBoatBody.isKinematic||
                BoatSync.ResolveSaveableBody(h)?.GetComponent<Rigidbody>()!=_moveBoatBody||
                !c.Items.AdminMoveBoundChartsStillCurrent(h,w,_moveBoundCharts)))return false;
            if((d.Roles&(AdminPlayerMoveControl.Rider|AdminPlayerMoveControl.Ashore))==0)return true;
            if(!MoveBodyCurrent(_moveWalk))return false;
            var body=c.Players.ResolveLocalPlayerBodyNow();if(body==null||body!=_moveObserver)return false;
            if((d.Roles&AdminPlayerMoveControl.Rider)!=0)
                return LocalEmbark.TryGetFrame(out var hull,out var walk)&&hull==_moveHull&&walk==_moveWalk&&
                    (hull.InverseTransformPoint(body.position)-_moveSource).sqrMagnitude<=.25f&&
                    (walk.InverseTransformPoint(_moveBody.transform.position)-_moveSource).sqrMagnitude<=.25f&&
                    Quaternion.Angle(Quaternion.Inverse(hull.rotation)*body.rotation,_moveSourceRot)<=5f&&Quaternion.Angle(Quaternion.Inverse(walk.rotation)*_moveBody.transform.rotation,_moveSourceRot)<=5f&&
                    c.Teleport.PreservesAdminRiderSupport(hull,walk,_moveBody,body,_moveRiderSupport);
            return !LocalEmbark.TryGetFrame(out _,out _)&&(CoordSpace.LocalToReal(body.position)-_moveSource).sqrMagnitude<=.25f;
        }

        private bool MoveSettlementContext()
        {
            var c=CoopBehaviour.Instance;var d=_moveDirective;
            return d!=null&&c!=null&&ReferenceEquals(c.Dedicated,this)&&HasPublishedWorldSession&&IsConnected&&
                WorldEpoch==d.World&&PlayerPoseEpoch==_moveEpoch&&
                GameState.playing&&!GameState.currentlyLoading&&GameState.loadingScenes==0&&!GameState.recovering&&
                !GameState.sleeping&&!GameState.inBed&&!c.WorldGameplayPaused&&!c.LeavingWorld&&!c.HostThisGameTransitionVisible&&
                !c.AdminBodyFlightActive&&!c.AdminFreeBodyRelocationBlocked&&!c.AdminObservationActive&&
                !HasUnsettledBodyFlightWork&&CoordSpace.Ready&&c.Teleport!=null&&!c.Teleport.Busy&&c.Players!=null;
        }

        private bool MoveArrivalProved(out Vector3 local)
        {
            local=default;var d=_moveDirective;var c=CoopBehaviour.Instance;
            if(!MoveSettlementContext()||
                PendingPanelLanding!=null||VesselRelocationRunner.IsRelocating||!CoordSpace.Ready||Refs.charController==null||
                !Refs.charController.enabled||Time.fixedTime<=_moveFixed)return false;
            var body=c.Players.ResolveLocalPlayerBodyNow();if(body==null||body!=_moveObserver)return false;
            if((d.Roles&AdminPlayerMoveControl.Rider)!=0)
            {
                if(!MoveKnownHull(d,_moveGeneration,out var hull,out var walk)||
                    hull!=_moveHull||walk!=_moveWalk||
                    !LocalEmbark.TryGetFrame(out var h,out var w)||h!=hull||w!=walk||!MoveBodyCurrent(walk)||
                    !c.Teleport.ProvesAdminDeckLanding(hull,walk,body.position))return false;
                var hullBody=BoatSync.ResolveSaveableBody(hull);if(hullBody==null)return false;
                var actual=CoordSpace.LocalToReal(hullBody.position);var diff=actual-_moveHullDestination;
                if(diff.x*diff.x+diff.z*diff.z>25f||Math.Abs(diff.y)>10f)return false;
                local=hull.InverseTransformPoint(body.position);return (local-_moveDestination).sqrMagnitude<=.25f&&
                    (walk.InverseTransformPoint(_moveBody.transform.position)-local).sqrMagnitude<=.25f&&
                    Quaternion.Angle(Quaternion.Inverse(hull.rotation)*body.rotation,_moveSourceRot)<=5f&&
                    Quaternion.Angle(Quaternion.Inverse(walk.rotation)*_moveBody.transform.rotation,_moveSourceRot)<=5f&&
                    c.Teleport.PreservesAdminRiderSupport(hull,walk,_moveBody,body,_moveRiderSupport);
            }
            if(!MoveBodyCurrent()||LocalEmbark.TryGetFrame(out _,out _))return false;
            if(_moveShoreProof==null)
            {
                if(!AdminBodyShoreAnchor.TrySettleMovedShore(_moveBody,_moveMotor,_moveClimb,_moveSwim,_moveObserver,_moveDestination,out _moveShoreProof))return false;
                // Refresh native water status on the newly proved static floor
                // without releasing the main motor or climbing input.
                if(_moveHoldSwim&&_moveSwim!=null){_moveSwim.enabled=true;_moveHoldSwim=false;}
                return false;
            }
            if(!_moveShoreProof.MovedShoreStillGrounded(_moveDestination))return false;
            local=CoordSpace.LocalToReal(body.position);return (local-_moveDestination).sqrMagnitude<=4f;
        }
        private void TickAdminPlayerMove()
        {
            try{TickAdminPlayerMoveCore();}
            catch(Exception e){if(_moveDirective!=null){if(_moveCommitted)MoveUncertain("native move exception: "+e.GetType().Name);else RefusePlayerMove();}}
        }
        private void TickAdminPlayerMoveCore()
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
                    _movePreparedOk=SendMovePacket(AdminPlayerMoveControl.ReadyAt(d.Token,true,_moveSource,_moveSourceRot,_moveFinal,_moveBoundCharts));if(!_movePreparedOk)RefusePlayerMove();
                }
                catch{RefusePlayerMove();}
            }
            else if(_moveCommitted)
            {
                if((d.Roles&(AdminPlayerMoveControl.Rider|AdminPlayerMoveControl.Ashore))==0)
                {
                    if(ReleaseMoveHolds()&&SendMovePacket(AdminPlayerMoveControl.Arrival(d.Token,_moveEpoch,true,Vector3.zero)))
                    {ResetAdminPlayerMove();return;}
                    if(Time.realtimeSinceStartup>=_moveDeadline)
                    {
                        // This participant's character did not move. Ordinary
                        // scope handoff owns the retired hull; never stop their
                        // unrelated scene solely for a missing producer receipt.
                        ResetAdminPlayerMove();Plugin.Logger?.LogWarning("[Admin move] producer release requires verification.");
                    }
                    return;
                }
                // PendingPanelLanding ordinarily runs from SendLocalPose.
                // This hold suppresses it, so start the exact surveyed point here.
                var landing=PendingPanelLanding;
                if((d.Roles&AdminPlayerMoveControl.Ashore)!=0&&landing!=null&&MoveSettlementContext()&&!VesselRelocationRunner.IsRelocating)
                {
                    VesselRelocationRunner.StartPlayerOnlyRelocation(CoopBehaviour.Instance,null,null,_moveDestination-Vector3.up,
                        destinationPortIndex:-1,onDone:(ok,_)=>{if(ok&&GameState.loadingScenes==0&&ReferenceEquals(PendingPanelLanding,landing))PendingPanelLanding=null;});
                    _moveProofAt=-1f;
                }
                // The exact decision and lifecycle are separate ordered frames.
                // Promptly ask once the new actor epoch has not arrived; the
                // server may replay only the still-current committed projection.
                if(PlayerPoseEpoch!=_moveEpoch&&_moveProbeAttempts<3&&Time.realtimeSinceStartup>=_moveNextProjectionProbe)
                {SendMovePacket(AdminPlayerMoveControl.QueryDecision(d.Token));_moveProbeAttempts++;_moveNextProjectionProbe=Time.realtimeSinceStartup+2f;}
                if(MoveArrivalProved(out var pos))
                {
                    if(_moveProofAt<0)_moveProofAt=Time.fixedTime;
                    else if(Time.fixedTime>_moveProofAt&&ReleaseMoveHolds()&&SendMovePacket(AdminPlayerMoveControl.Arrival(d.Token,_moveEpoch,true,pos)))
                    {ResetAdminPlayerMove();CoopBehaviour.Instance?.ShowToast("Moved with the selected vessel.",5f);return;}
                }
                else _moveProofAt=-1f;
                if(Time.realtimeSinceStartup>=_moveDeadline)
                {
                    if(!_moveRetryAttempted&&TryReprojectCommittedMove())
                    {_moveRetryAttempted=true;_moveDeadline=Time.realtimeSinceStartup+30f;_moveProofAt=-1f;return;}
                    SendMovePacket(AdminPlayerMoveControl.Arrival(d.Token,_moveEpoch,false,Vector3.zero));
                    MoveUncertain("committed native arrival could not be proved");
                }
            }
            if(!_moveCommitted&&Time.realtimeSinceStartup>=_moveDeadline)
            {
                if(_moveProbeAttempts++<3){SendMovePacket(AdminPlayerMoveControl.QueryDecision(d.Token));_moveDeadline=Time.realtimeSinceStartup+2f;}
                else MoveUncertain("exact authoritative preparation result timed out");
            }
        }

        private bool TryReprojectCommittedMove()
        {
            var d=_moveDirective;var c=CoopBehaviour.Instance;
            if(!_moveCommitted||!MoveSettlementContext()||VesselRelocationRunner.IsRelocating)return false;
            if((d.Roles&AdminPlayerMoveControl.Ashore)!=0)
            {
                if(!MoveBodyCurrent())return false;
                _moveShoreProof=null;
                VesselRelocationRunner.StartPlayerOnlyRelocation(c,null,null,_moveDestination-Vector3.up,destinationPortIndex:-1,
                    onDone:(ok,_)=>{if(ok&&GameState.loadingScenes==0)PendingPanelLanding=null;});
                return true;
            }
            if(!MoveKnownHull(d,_moveGeneration,out var hull,out var walk)||!MoveBodyCurrent(walk)||
                !Bubbles.TryGetKnownVesselState(d.Boat,out var manifest)||manifest==null)return false;
            var actualBody=BoatSync.ResolveSaveableBody(hull);if(actualBody==null)return false;
            // Never replay the whole ship. Same generation can legitimately
            // sail after others arrive; only a verified own-character local
            // landing on the still-exact destination is retryable.
            if((CoordSpace.LocalToReal(actualBody.position)-_moveHullDestination).sqrMagnitude>25f)return false;
            if(!c.Teleport.TryAdminDeckFloor(hull,walk,_moveBody,_moveDestination,out var floor)||
                (floor-_moveDestination).sqrMagnitude>.16f||!c.Players.AdminDeckClear(hull,d.Boat,_moveDestination))return false;
            return c.Teleport.PlaceAdminDeckExactPose(hull,walk,_moveDestination,_moveSourceRot,_moveBody);
        }

        private void MoveUncertain(string reason)
        {
            Plugin.Logger?.LogWarning("[Admin move] "+reason);
            CoopBehaviour.Instance?.InvalidateLoadedHostWorld();
            try{ResetAdminPlayerMove();}
            finally{EndLink("admin-player-vessel-move-uncertain","Relocation outcome needs verification. Reconnect to load the authoritative character position.");}
        }

        private bool ReleaseMoveHolds(bool releaseMotor=true)
        {
            var d=_moveDirective;var c=CoopBehaviour.Instance;
            bool ok=true;
            void Release(ref bool held,Action exact)
            {
                if(!held)return;
                try{exact();held=false;}catch{ok=false;}
            }
            if(releaseMotor)
            {
                bool heldMotor=_moveHoldMotor;
                Release(ref _moveHoldMotor,()=>{if(_moveMotor==null)throw new InvalidOperationException();_moveMotor.enabled=true;});
                Release(ref _moveHoldClimb,()=>{if(_moveClimb==null)throw new InvalidOperationException();_moveClimb.enabled=true;});
                Release(ref _moveHoldSwim,()=>{if(_moveSwim==null)throw new InvalidOperationException();_moveSwim.enabled=true;});
                if(heldMotor&&_moveMotor!=null&&_moveMotor.enabled)
                {
                    try{_moveMotor.Stop();}catch{ok=false;}
                }
            }
            bool frozen=_moveFrozen;_moveFrozen=false; // exclude our own hold from ordinary handover check
            bool ownsSource=d!=null&&c?.Authority!=null&&c.Authority.SimulatesBoat(d.Boat)&&
                !c.Authority.IsScopedLeasePending(d.Boat)&&!BoatSync.IsHandoverAwaitingSnapshot(d.Boat)&&
                BoatGenerationBook.Session.Get(d.Boat)==d.Generation&&_moveHull!=null&&
                BoatSync.ResolveSaveableBody(_moveHull)?.GetComponent<Rigidbody>()==_moveBoatBody;
            if(ownsSource)
            {
                if(frozen){try{c.Boats?.DisengageSlave(d.Boat);}catch{ok=false;_moveFrozen=true;}}
                Release(ref _moveCargoHeld,()=>{
                    if(c.Items==null)throw new InvalidOperationException("Missing held deck");
                    if(!c.Items.ReleaseAdminMoveDeckItems(_moveHull,_moveFinal?.LiveItems,out var reason))
                    {
                        Plugin.Logger?.LogWarning("[Admin move] native deck release: "+reason);
                        throw new InvalidOperationException("Native deck release failed");
                    }
                });
            }
            else _moveCargoHeld=false; // ordinary scope handover owns a replacement hold
            return ok;
        }
        private void ResetAdminPlayerMove()
        {
            if(_moveDirective==null)
            {
                _moveHoldMotor=_moveHoldClimb=_moveHoldSwim=_moveFrozen=_moveCargoHeld=false;
                return;
            }
            bool committed=_moveCommitted;
            bool released=ReleaseMoveHolds();
            _moveDirective=null;_moveHull=_moveWalk=_moveObserver=null;_moveBody=null;_moveMotor=null;_moveClimb=null;_moveSwim=null;
            _moveFinal=null;_moveBoundCharts=null;_moveBoatBody=null;_moveShoreProof=null;_moveRiderSupport=default;
            _moveHoldMotor=_moveHoldClimb=_moveHoldSwim=_moveFrozen=_moveCargoHeld=false;
            _moveRetryAttempted=false;_moveProbeAttempts=0;
            _moveReady=_moveCommitted=_movePreparedOk=false;_moveEpoch=_moveGeneration=0;
            if(!released||committed)CoopBehaviour.Instance?.InvalidateLoadedHostWorld();
        }
    }
}
