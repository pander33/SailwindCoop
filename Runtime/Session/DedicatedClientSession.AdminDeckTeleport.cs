using System;
using Crest;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private Guid _deckExpectedOperation,_deckExpectedRun;
        private float _deckExpectUntil,_deckDeadline;
        private AdminDeckTeleportWire.Directive _deckProjection;
        private Transform _deckHull,_deckWalk,_deckSourceHull,_deckSourceWalk;
        private CharacterController _deckBody;
        private OVRPlayerController _deckMotor;
        private PlayerClimb _deckClimb;
        private PlayerSwimming _deckSwim;
        private AdminBodyShoreAnchor _deckShore;
        private bool _deckHeldMotor,_deckHeldClimb,_deckHeldSwim,_deckHeldShore,_deckMoved,_deckAckSent,_deckNativeSupportFallback;
        private Vector3 _deckCandidate,_deckLanding;
        private Quaternion _deckRotation,_deckSourceRotation;
        private Vector3 _deckSourceLocal;
        private bool _deckPositiveAttempted,_deckReturning,_deckReturnPlaced,_deckReturned,_deckRejected,_deckCommitReproof,_deckCommitReplaced,_deckReturnRechecked,_deckSettleExceptionLogged;
        private uint _deckCommitEpoch;
        private float _deckSettleUntil,_deckSettleFixed;
        private int _deckCandidateIndex,_deckBodyScene,_deckPlayScene; private float _deckPlacedFixed;
        private SampleHeightHelper _deckWater;
        private Vector3 _deckWaterPoint; private float _deckCandidateUntil;
        private readonly static Vector3[] DeckOffsets={
            Vector3.right*1.6f,Vector3.left*1.6f,Vector3.forward*1.6f,Vector3.back*1.6f,
            new Vector3(1.3f,0,1.3f),new Vector3(-1.3f,0,1.3f),new Vector3(1.3f,0,-1.3f),new Vector3(-1.3f,0,-1.3f),
            Vector3.right*2.7f,Vector3.left*2.7f,Vector3.forward*2.7f,Vector3.back*2.7f};

        internal bool ExpectDeckTeleport(Guid op,Guid run)
        {
            if(DirectTeleportPoseBlocked||!ExpectDirectTeleport(op,run))return false;
            ForgetExpectedDirectTeleport(op);
            _deckExpectedOperation=op;_deckExpectedRun=run;_deckExpectUntil=Time.realtimeSinceStartup+9f;return true;
        }
        internal void ForgetExpectedDeckTeleport(Guid op)
        {
            if(_deckExpectedOperation!=op)return;
            _deckExpectedOperation=_deckExpectedRun=Guid.Empty;_deckExpectUntil=0;
        }
        private bool DeckLocalContext(AdminDeckTeleportWire.Directive d) =>
            d!=null&&d.WorldEpoch==WorldEpoch&&d.OldPoseEpoch==PlayerPoseEpoch&&DeckTravelReady();

        internal bool DeckTravelReady()
        {
            var c=CoopBehaviour.Instance;
            return c!=null&&ReferenceEquals(c.Dedicated,this)&&HasPublishedWorldSession&&IsConnected&&
                AdminBodyNative.Ready&&AdminObservationInputPatches.Ready&&Refs.charController!=null&&Refs.charController.enabled&&GameState.playing&&!GameState.currentlyLoading&&
                GameState.loadingScenes==0&&!GameState.recovering&&!GameState.sleeping&&!GameState.inBed&&PlayerSit.Instance?.Sitting!=true&&
                !c.WorldGameplayPaused&&!c.ModalOverlayOpen&&!c.MenuTypingText&&!c.LeavingWorld&&!c.HostThisGameTransitionVisible&&
                !BoatCamera.on&&!FreeCamCompat.IsFreeCameraOn&&!FreeCamCompat.IsPhotoModeOpen&&!Settings.VRLookEnabled&&Application.isFocused&&
                !c.AdminObservationActive&&!c.AdminBodyFlightActive&&!c.AdminFreeBodyRelocationBlocked&&!c.AdminBodyInputBlocked&&!c.AdminObservationInputBlocked&&
                c.Knockdown?.Down!=true&&c.Sit?.Sitting!=true&&c.Dice?.Input?.BlocksDirectTeleport!=true&&
                !HoldsNativeRescueWallet&&GameState.currentShipyard==null&&
                PendingPanelLanding==null&&!VesselRelocationRunner.IsRelocating&&CoordSpace.Ready&&!HasUnsettledBodyFlightWork&&
                !PlayerSwimming.swimming&&!PlayerSwimming.observerSwimming&&!PlayerSwimming.inShallowWater&&
                c.Teleport!=null&&!c.Teleport.Busy&&c.Players!=null&&c.Authority!=null;
        }
        // Result settlement is target-independent but never bypasses an exact
        // live actor, play-scene or competing native relocation scope. A failed
        // native board may itself cause wet/swim or an inconsistent embark frame;
        // the known uncommitted source rollback must be able to repair that.
        private bool DeckSettlementContext(AdminDeckTeleportWire.Directive d,bool committed)
        {
            var c=CoopBehaviour.Instance;
            if(d==null||c==null)return false;
            bool exactLink=ReferenceEquals(c.Dedicated,this)&&HasPublishedWorldSession&&IsConnected;
            bool exactWorld=d.WorldEpoch==WorldEpoch&&d.OldPoseEpoch==PlayerPoseEpoch;
            bool playReady=GameState.playing&&!GameState.currentlyLoading&&GameState.loadingScenes==0&&
                !GameState.recovering&&!GameState.sleeping&&!GameState.inBed&&
                !c.WorldGameplayPaused&&!c.LeavingWorld&&!c.HostThisGameTransitionVisible&&CoordSpace.Ready;
            bool unlocked=AdminBodyNative.Ready&&AdminObservationInputPatches.Ready&&
                !c.AdminObservationActive&&!c.AdminObservationInputBlocked&&!c.AdminBodyFlightActive&&
                !c.AdminFreeBodyRelocationBlocked&&!c.AdminBodyInputBlocked&&
                c.Knockdown?.Down!=true&&c.Sit?.Sitting!=true&&PlayerSit.Instance?.Sitting!=true&&
                c.Dice?.Input?.BlocksDirectTeleport!=true&&!HoldsNativeRescueWallet&&
                GameState.currentShipyard==null&&PendingPanelLanding==null&&!VesselRelocationRunner.IsRelocating&&
                c.Teleport!=null&&!c.Teleport.Busy&&c.Teleport.JoiningCrewVessel!=true&&c.Players!=null&&c.Authority!=null&&
                !HasUnsettledBodyFlightWork;
            bool dry=!PlayerSwimming.swimming&&!PlayerSwimming.observerSwimming&&!PlayerSwimming.inShallowWater;
            return AdminDeckReleaseGate.CanSettle(exactLink,exactWorld,playReady,unlocked,SameDeckBody(),committed,dry);
        }
        private bool DeckAssignment(AdminDeckTeleportWire.Directive d)
        {
            var c=CoopBehaviour.Instance;
            return c?.Authority!=null&&c.Authority.ActiveBubbleId==d.Bubble&&c.Authority.ActiveBubbleEpoch==d.BubbleEpoch&&c.Authority.LeaderNetId==d.Leader;
        }
        internal bool HasAdminDeckProjection => _deckProjection!=null;
        internal bool WakingForAdminDeck(ushort boat,Guid vessel,uint generation)
        {
            var d=_deckProjection;
            return d!=null&&d.Phase!=1&&d.Boat==boat&&d.Vessel==vessel&&d.Generation==generation&&DeckAssignment(d);
        }
        private bool DeckFrame(ushort boat,Guid vessel,uint gen,out Transform hull,out Transform walk)
        {
            hull=walk=null;var c=CoopBehaviour.Instance;
            return c!=null&&c.Authority!=null&&!c.Authority.IsServerBoatFenced(boat)&&(c.Authority.SimulatesBoat(boat)||c.Authority.DrivesRemoteBoat(boat))&&
                Bubbles.TryGetKnownVesselState(boat,out var manifest)&&manifest!=null&&manifest.VesselId==vessel&&manifest.Generation==gen&&BoatGenerationBook.Session.Get(boat)==gen&&
                c.Teleport.TryAdminDeckFrame(boat,out hull,out walk);
        }
        private bool CaptureDeckSource(AdminDeckTeleportWire.Directive d)
        {
            _deckBody=Refs.charController;_deckMotor=Refs.ovrController;
            if(_deckBody==null||_deckMotor==null||_deckBody.transform!=_deckMotor.transform||!_deckBody.enabled||
                !_deckMotor.enabled||!_deckBody.isGrounded||!AdminBodyNative.Ready||!InputScopePatches.CanObserveWithoutReleasingHands())return false;
            _deckBodyScene=_deckBody.gameObject.scene.handle;
            _deckPlayScene=UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
            if(d.SourceVessel==Guid.Empty){
                if(!AdminBodyShoreAnchor.Capture(out _deckShore)){Plugin.Logger?.LogWarning("[AdminDeckTeleport] native shore capture refused.");return false;}
                if((_deckShore.RootReal-d.Source).sqrMagnitude>2.25f){Plugin.Logger?.LogWarning("[AdminDeckTeleport] captured shore differed from server source.");return false;}
                if(!_deckShore.CanReturnDeckSource()){Plugin.Logger?.LogWarning("[AdminDeckTeleport] exact raw shore return witness refused.");return false;}
                _deckShore.HoldNativeMotor();_deckHeldShore=true;return true;
            }
            if(!DeckFrame(d.SourceBoat,d.SourceVessel,d.SourceGeneration,out _deckSourceHull,out _deckSourceWalk)||
                !LocalEmbark.TryGetFrame(out var hull,out var walk)||hull!=_deckSourceHull||walk!=_deckSourceWalk)return false;
            var body=CoopBehaviour.Instance.Players.ResolveLocalPlayerBodyNow();
            if(body==null||(hull.InverseTransformPoint(body.position)-d.Source).sqrMagnitude>2.25f||
                !CoopBehaviour.Instance.Teleport.TryAdminDeckFloor(hull,walk,_deckBody,_deckBody.transform.localPosition,out var floor)||
                !AdminDeckReleaseGate.ExactSource((floor-_deckBody.transform.localPosition).sqrMagnitude,true))return false;
            _deckSourceLocal=hull.InverseTransformPoint(body.position);
            _deckSourceRotation=Quaternion.Inverse(hull.rotation)*body.rotation;
            if(!AdminDeckReleaseGate.ExactSource((_deckBody.transform.localPosition-_deckSourceLocal).sqrMagnitude,true)||
                !AdminDeckReleaseGate.ExactSource((floor-_deckSourceLocal).sqrMagnitude,true)||!AdminDeckTeleportWire.Rotation(_deckSourceRotation))return false;
            foreach(var climb in UnityEngine.Object.FindObjectsOfType<PlayerClimb>())
                if(AdminBodyNative.OwnClimb(climb,_deckBody,_deckMotor)){if(_deckClimb!=null)return false;_deckClimb=climb;}
            foreach(var swim in UnityEngine.Object.FindObjectsOfType<PlayerSwimming>())
                if(AdminBodyNative.OwnSwim(swim,_deckBody)){if(_deckSwim!=null)return false;_deckSwim=swim;}
            if(_deckClimb==null||!_deckClimb.enabled||_deckSwim==null||!_deckSwim.enabled||!AdminBodyNative.SettledClimb(_deckClimb))return false;
            _deckMotor.enabled=false;_deckHeldMotor=true;
            _deckClimb.enabled=false;_deckHeldClimb=true;
            _deckSwim.enabled=false;_deckHeldSwim=true;
            return true;
        }
        private bool SameDeckBody()=>_deckBody!=null&&_deckBody==Refs.charController&&_deckMotor!=null&&_deckMotor==Refs.ovrController&&
            _deckBody.enabled&&_deckBody.gameObject.activeInHierarchy&&
            (_deckBody.gameObject.scene.handle==_deckBodyScene||_deckMoved&&_deckWalk!=null&&_deckBody.transform.parent==_deckWalk&&
                _deckBody.gameObject.scene==_deckWalk.gameObject.scene)&&
            UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle==_deckPlayScene;
        private bool SourceStillPresent(AdminDeckTeleportWire.Directive d)
        {
            if(!SameDeckBody())return false;
            if(d.SourceVessel==Guid.Empty)return _deckShore!=null&&_deckShore.SameBody&&
                (CoordSpace.LocalToReal(_deckBody.transform.position)-d.Source).sqrMagnitude<=2.25f;
            return DeckFrame(d.SourceBoat,d.SourceVessel,d.SourceGeneration,out var hull,out var walk)&&
                hull==_deckSourceHull&&walk==_deckSourceWalk&&LocalEmbark.TryGetFrame(out var h,out var w)&&h==hull&&w==walk&&
                (_deckBody.transform.localPosition-d.Source).sqrMagnitude<=2.25f;
        }
        private bool CurrentDeck(AdminDeckTeleportWire.Directive d,out Vector3 target)
        {
            target=default;var c=CoopBehaviour.Instance;
            return DeckFrame(d.Boat,d.Vessel,d.Generation,out var hull,out var walk)&&hull==_deckHull&&walk==_deckWalk&&
                c.Players.AdminDeckAvatar(d.TargetNetId,hull,d.Boat,out target)&&(target-d.Target).sqrMagnitude<=2.25f;
        }
        private bool DeckCandidate(AdminDeckTeleportWire.Directive d,Vector3 local,Vector3 target,out Vector3 safe)
        {
            safe=default;var c=CoopBehaviour.Instance;
            return c.Teleport.TryAdminDeckFloor(_deckHull,_deckWalk,_deckBody,local,out safe)&&
                AdminDeckTeleportWire.Bounded(d.Target,safe)&&AdminDeckTeleportWire.Bounded(target,safe)&&
                c.Players.AdminDeckClear(_deckHull,d.Boat,safe);
        }
        private bool ProvesNativeDeckWithoutSample(AdminDeckTeleportWire.Directive d,Vector3 candidate,Vector3 renderedTarget,bool sampleAvailable)
        {
            var c=CoopBehaviour.Instance;
            return !sampleAvailable&&c.Players.AdminDeckStandingTarget(d.TargetNetId,_deckHull,d.Boat,renderedTarget,out var rooted)&&
                c.Teleport.NativeAdminDeckSupport(_deckHull,_deckWalk,_deckBody,candidate,rooted,sampleAvailable);
        }
        private bool DeckLanded(AdminDeckTeleportWire.Directive d,out Vector3 pos,out Quaternion rot,out string reason)
        {
            pos=default;rot=Quaternion.identity;reason="body or scene changed";
            if(!SameDeckBody())return false;
            reason="vessel authority or generation changed";
            if(!DeckFrame(d.Boat,d.Vessel,d.Generation,out var hull,out var walk)||hull!=_deckHull||walk!=_deckWalk)return false;
            reason="native embark frame mismatch";
            if(!LocalEmbark.TryGetFrame(out var actualHull,out var actualWalk)||actualHull!=hull||actualWalk!=walk)return false;
            var body=CoopBehaviour.Instance?.Players?.ResolveLocalPlayerBodyNow();
            if(body==null)return false;
            pos=hull.InverseTransformPoint(body.position);rot=Quaternion.Inverse(hull.rotation)*body.rotation;
            var c=CoopBehaviour.Instance;
            reason="native embark volume or current small trigger does not contain actual observer";
            if(!c.Teleport.ProvesAdminDeckLanding(hull,walk,body.position))return false;
            reason="actual walk floor or capsule changed";
            if(!c.Teleport.TryAdminDeckFloor(hull,walk,_deckBody,pos,out var floor)||(floor-pos).sqrMagnitude>.16f)return false;
            reason="another current player occupies arrival";
            if(!c.Players.AdminDeckClear(hull,d.Boat,pos))return false;
            reason="actual body or observer moved away from candidate";
            if(!AdminDeckTeleportWire.Rotation(rot)||!AdminPlayerTeleportWire.Finite(pos)||
                (pos-_deckCandidate).sqrMagnitude>.25f||(_deckBody.transform.localPosition-pos).sqrMagnitude>.25f)return false;
            reason=null;return true;
        }

        // Keep the native movers held until the original exact source support
        // is physically proved on a later fixed frame and the server rejected
        // this exact operation. An attempted positive ACK is not reversible
        // without such a result.
        private bool RestoreDeckSource(AdminDeckTeleportWire.Directive d)
        {
            if(!DeckSettlementContext(d,committed:false))return false;
            if(d.SourceVessel==Guid.Empty)return _deckShore!=null&&
                CoopBehaviour.Instance?.Players?.DirectTeleportAvatarClear(_deckShore.RootReal)==true&&_deckShore.TryReturnFromDeck(_deckWalk);
            var c=CoopBehaviour.Instance;
            if(!DeckFrame(d.SourceBoat,d.SourceVessel,d.SourceGeneration,out var hull,out var walk)||hull!=_deckSourceHull||walk!=_deckSourceWalk||
                !c.Teleport.TryAdminDeckFloor(hull,walk,_deckBody,_deckSourceLocal,out var safe)||
                !AdminDeckReleaseGate.ExactSource((safe-_deckSourceLocal).sqrMagnitude,true)||
                !c.Players.AdminDeckClear(hull,d.SourceBoat,safe))return false;
            return c.Teleport.PlaceAdminDeckExactPose(hull,walk,safe,_deckSourceRotation,_deckBody);
        }
        private bool DeckSourceRestored(AdminDeckTeleportWire.Directive d)
        {
            if(!DeckSettlementContext(d,committed:false))return false;
            if(d.SourceVessel==Guid.Empty)return _deckShore!=null&&_deckShore.ReturnedFromDeck()&&
                CoopBehaviour.Instance?.Players?.DirectTeleportAvatarClear(_deckShore.RootReal)==true;
            var c=CoopBehaviour.Instance;
            if(!DeckFrame(d.SourceBoat,d.SourceVessel,d.SourceGeneration,out var hull,out var walk)||hull!=_deckSourceHull||walk!=_deckSourceWalk||
                !LocalEmbark.TryGetFrame(out var actualHull,out var actualWalk)||actualHull!=hull||actualWalk!=walk)return false;
            var observer=c.Players.ResolveLocalPlayerBodyNow();if(observer==null)return false;
            var pos=hull.InverseTransformPoint(observer.position);
            return AdminDeckReleaseGate.ExactSource((pos-_deckSourceLocal).sqrMagnitude,true)&&
                AdminDeckReleaseGate.ExactSource((_deckBody.transform.localPosition-pos).sqrMagnitude,true)&&
                Quaternion.Angle(Quaternion.Inverse(hull.rotation)*observer.rotation,_deckSourceRotation)<=5f&&
                Quaternion.Angle(_deckBody.transform.localRotation,_deckSourceRotation)<=5f&&
                c.Teleport.ProvesAdminDeckLanding(hull,walk,observer.position)&&
                c.Teleport.TryAdminDeckFloor(hull,walk,_deckBody,pos,out var floor)&&
                AdminDeckReleaseGate.ExactSource((floor-pos).sqrMagnitude,true)&&c.Players.AdminDeckClear(hull,d.SourceBoat,pos);
        }
        private void BeginDeckReturn()
        {
            if(_deckReturning||_deckReturned)return;
            if(!AdminDeckReleaseGate.CanReturnSource(_deckMoved,_deckPositiveAttempted,_deckRejected,_deckCommitReproof)){
                DeckTeleportUncertain("cannot return after uncertain positive ACK");return;
            }
            _deckReturning=true;_deckSettleExceptionLogged=false;_deckSettleUntil=Time.realtimeSinceStartup+2f;
        }
        private void FinishDeckRefused()
        {
            if(!AdminDeckReleaseGate.RefusalComplete(_deckMoved,_deckReturned,_deckRejected))return;
            // A staged remote return may have restored its source roster only
            // with this exact Result. Recheck source occupancy and support now,
            // not merely against the preceding temporary destination roster.
            bool sourceCurrent=!_deckMoved;
            try{if(_deckMoved)sourceCurrent=DeckSourceRestored(_deckProjection);}
            catch(Exception e){Plugin.Logger?.LogWarning("[AdminDeckTeleport] source recheck: "+e.GetType().Name);}
            if(!sourceCurrent){
                if(_deckReturnRechecked){DeckTeleportUncertain("source changed after exact rejection");return;}
                _deckReturnRechecked=true;_deckReturned=_deckReturnPlaced=_deckReturning=false;BeginDeckReturn();return;
            }
            if(!ReleaseDeckTeleport()){DeckTeleportUncertain("restore native movers after refusal");return;}
            CoopBehaviour.Instance?.ShowToast("Deck teleport cancelled; original position restored.",5f);
        }
        private void TickDeckReturn(AdminDeckTeleportWire.Directive d)
        {
            if(Time.realtimeSinceStartup>=_deckSettleUntil){DeckTeleportUncertain("exact original source could not be restored");return;}
            try{
                if(!_deckReturnPlaced){
                    if(!RestoreDeckSource(d))return;
                    _deckReturnPlaced=true;_deckSettleFixed=Time.fixedTime;return;
                }
                if(Time.fixedTime<=_deckSettleFixed||!DeckSourceRestored(d))return;
                _deckReturned=true;_deckReturning=false;
                Plugin.Logger?.LogInfo("[AdminDeckTeleport] exact original support restored.");
                if(_deckRejected){FinishDeckRefused();return;}
                _deckAckSent=true;_deckDeadline=AdminDeckReleaseGate.RefusalResultDeadline(Time.realtimeSinceStartup,_deckDeadline,d.Remote);
                SendDeckAck(false);
            }catch(Exception e){
                if(!_deckSettleExceptionLogged){_deckSettleExceptionLogged=true;Plugin.Logger?.LogWarning("[AdminDeckTeleport] source restoration: "+e.GetType().Name);}
            }
        }
        private bool CommittedDeckCurrent(AdminDeckTeleportWire.Directive d,out string reason)
        {
            reason="own native context changed after commit";
            if(!DeckSettlementContext(d,committed:true))return false;
            reason="assignment changed after commit";
            if(!DeckAssignment(d))return false;
            if(!DeckLanded(d,out var pos,out var rot,out reason))return false;
            reason="committed landing point changed";
            return (pos-_deckLanding).sqrMagnitude<=.25f&&Quaternion.Angle(rot,_deckRotation)<=5f;
        }
        private void FinishDeckCommitted(uint epoch)
        {
            if(!ReleaseDeckTeleport()){DeckTeleportUncertain("restore native movers after commit");return;}
            PlayerPoseEpoch=epoch;CoopBehaviour.Instance?.ShowToast("Arrived on deck. Position is saved normally.",5f);
        }
        private void TickDeckCommitted(AdminDeckTeleportWire.Directive d)
        {
            if(Time.realtimeSinceStartup>=_deckSettleUntil){DeckTeleportUncertain("committed native destination could not be reproved");return;}
            try{
                if(PlayerPoseEpoch!=d.OldPoseEpoch){DeckTeleportUncertain("competing relocation after commit");return;}
                if(!DeckSettlementContext(d,committed:true))return;
                if(_deckCommitReplaced&&Time.fixedTime<=_deckSettleFixed)return;
                if(CommittedDeckCurrent(d,out _)){FinishDeckCommitted(_deckCommitEpoch);return;}
                if(_deckCommitReplaced||!SameDeckBody()||!DeckAssignment(d)||!DeckFrame(d.Boat,d.Vessel,d.Generation,out var hull,out var walk)||
                    hull!=_deckHull||walk!=_deckWalk)return;
                var c=CoopBehaviour.Instance;
                // At most once reapply the exact accepted local support, and
                // only while its current native floor/capsule still proves it.
                if(!c.Teleport.TryAdminDeckFloor(hull,walk,_deckBody,_deckLanding,out var safe)||
                    !AdminDeckReleaseGate.ExactSource((safe-_deckLanding).sqrMagnitude,true)||
                    !c.Players.AdminDeckClear(hull,d.Boat,_deckLanding))return;
                _deckCommitReplaced=true;
                if(!c.Teleport.PlaceAdminDeckExactPose(hull,walk,_deckLanding,_deckRotation,_deckBody))return;
                _deckSettleFixed=Time.fixedTime;
            }catch(Exception e){
                if(!_deckSettleExceptionLogged){_deckSettleExceptionLogged=true;Plugin.Logger?.LogWarning("[AdminDeckTeleport] committed native reproof: "+e.GetType().Name);}
            }
        }

        private void ReceiveDeckTeleport(WorldAdminEnvelopeMsg packet)
        {
            if(packet.SubType==AdminDeckTeleportWire.ResultSubtype){
                if(!AdminDeckTeleportWire.ReadResult(packet,out var token,out var code,out var epoch)||_deckProjection==null||
                    token!=_deckProjection.Token)return;
                uint old=_deckProjection.OldPoseEpoch,expected=old==uint.MaxValue?1u:old+1u;
                if(_deckCommitReproof&&code==1&&epoch==_deckCommitEpoch&&PlayerPoseEpoch==old)return;
                if(code==1&&_deckMoved&&_deckPositiveAttempted&&!_deckReturning&&!_deckReturned&&epoch==expected&&PlayerPoseEpoch==old){
                    bool current=false;string reason;
                    try{current=CommittedDeckCurrent(_deckProjection,out reason);}
                    catch(Exception e){reason="native proof exception: "+e.GetType().Name;}
                    if(current){FinishDeckCommitted(epoch);return;}
                    Plugin.Logger?.LogWarning("[AdminDeckTeleport] committed landing needs reproof: "+reason);
                    _deckCommitReproof=true;_deckCommitEpoch=epoch;_deckSettleExceptionLogged=false;_deckSettleUntil=Time.realtimeSinceStartup+2f;
                    return;
                }
                if(code==0&&epoch==old&&PlayerPoseEpoch==old&&!_deckCommitReproof){
                    _deckRejected=true;
                    if(_deckMoved&&!_deckReturned){BeginDeckReturn();return;}
                    FinishDeckRefused();return;
                }
                DeckTeleportUncertain("unexpected result or pose epoch");return;
            }
            if(!AdminDeckTeleportWire.ReadDirective(packet,out var d))return;
            if(_deckProjection!=null&&_deckProjection.Remote&&_deckProjection.Phase==1&&d.Remote&&d.Phase==2){
                var old=_deckProjection;
                if(d.Token!=old.Token||d.Operation!=old.Operation||d.Run!=old.Run||d.WorldEpoch!=old.WorldEpoch||
                    d.OldPoseEpoch!=old.OldPoseEpoch||d.TargetNetId!=old.TargetNetId||d.Vessel!=old.Vessel||d.Generation!=old.Generation||
                    d.Boat!=old.Boat||d.SourceVessel!=old.SourceVessel||!d.Source.Equals(old.Source)||!d.Target.Equals(old.Target)||d.Leader!=old.Leader)return;
                if(_deckAckSent||!DeckLocalContext(d)||!SourceStillPresent(d)){RefuseDeckNative();return;}
                _deckProjection=d;_deckCandidateIndex=0;
                return;
            }
            if(DirectTeleportPoseBlocked||d.Remote&&d.Phase!=1||
                d.Operation!=_deckExpectedOperation||d.Run!=_deckExpectedRun||Time.realtimeSinceStartup>=_deckExpectUntil)return;
            ForgetExpectedDeckTeleport(d.Operation);
            _deckProjection=d;_deckDeadline=Time.realtimeSinceStartup+(d.Remote?25f:7f);
            try{
                if(!DeckLocalContext(d)){RefuseDeckNative("native source context unavailable");return;}
                if(!CaptureDeckSource(d)){RefuseDeckNative("native source support unavailable");return;}
                _deckCandidateIndex=0;
                if(d.Remote&&!SendDeckDrain(d.Token)){RefuseDeckNative();return;}
            }catch(Exception e){RefuseDeckNative("native projection exception: "+e.GetType().Name);}
        }
        private bool SendDeckDrain(Guid token)
        {
            if(!HasPublishedWorldSession||!IsConnected||_serverPeer?.ConnectionState!=ConnectionState.Connected||HasUnsettledBodyFlightWork)return false;
            var msg=AdminDeckTeleportWire.Drain(token);
            if(!CanSendScopedMessage(msg))return false;
            try{
                if(!SendMarketEnvelope(msg))return false;
                _serverPeer.Send(Protocol.WriteShared(msg),PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered);
                NetTrafficStats.RecordSend(msg.Type,msg.Payload.Length+7);return true;
            }catch{return false;}
        }
        private bool SendDeckAck(bool ok)
        {
            if(!HasPublishedWorldSession||!IsConnected||_serverPeer?.ConnectionState!=ConnectionState.Connected||_deckProjection==null)return false;
            var msg=AdminDeckTeleportWire.Ack(_deckProjection.Token,ok,ok?_deckLanding:Vector3.zero,ok?_deckRotation:Quaternion.identity);
            if(!CanSendScopedMessage(msg))return false;
            try{_serverPeer.Send(Protocol.WriteShared(msg),PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered);NetTrafficStats.RecordSend(msg.Type,msg.Payload.Length+7);return true;}
            catch{return false;}
        }
        private void RefuseDeckNative(string reason="native landing refused")
        {
            if(_deckProjection==null)return;
            Plugin.Logger?.LogWarning("[AdminDeckTeleport] "+reason);
            _deckWater=null;
            if(_deckMoved&&!_deckReturned){BeginDeckReturn();return;}
            if(_deckRejected){FinishDeckRefused();return;}
            if(!_deckAckSent){_deckAckSent=true;SendDeckAck(false);}
            // Keep the motor held through the exact result; never thaw movement
            // merely because the native search refused.
            CoopBehaviour.Instance?.ShowToast("No proven safe native deck landing.",5f);
        }
        private void TickAdminDeckTeleport()
        {
            var d=_deckProjection;
            if(d==null){if(_deckExpectedOperation!=Guid.Empty&&Time.realtimeSinceStartup>=_deckExpectUntil)ForgetExpectedDeckTeleport(_deckExpectedOperation);return;}
            if(_deckReturning){TickDeckReturn(d);return;}
            if(_deckCommitReproof){TickDeckCommitted(d);return;}
            if(Time.realtimeSinceStartup>=_deckDeadline){
                if(_deckMoved&&!_deckPositiveAttempted&&!_deckReturned){BeginDeckReturn();return;}
                if(_deckMoved||d.Remote||!ReleaseDeckTeleport())DeckTeleportUncertain("exact result timed out");
                return;
            }
            if(_deckAckSent)return;
            try{
                if(!DeckLocalContext(d)){RefuseDeckNative("native context changed");return;} if(!_deckMoved&&!SourceStillPresent(d)){RefuseDeckNative("captured source changed");return;}
                if(d.Phase==1)return; if(!DeckAssignment(d)){if(_deckMoved||!d.Remote){RefuseDeckNative("destination assignment changed");}return;}
                if(_deckHull==null||_deckWalk==null){
                    if(!DeckFrame(d.Boat,d.Vessel,d.Generation,out _deckHull,out _deckWalk)){
                        _deckHull=_deckWalk=null;
                        if(!d.Remote)RefuseDeckNative("destination native hull or walk frame unavailable");
                        return;
                    }
                }
                if(!CurrentDeck(d,out var target)){
                    if(_deckMoved||!d.Remote)RefuseDeckNative("current target avatar changed");
                    return;
                }
                if(_deckMoved){
                    if(Time.fixedTime<=_deckPlacedFixed)return;
                    if(!InputScopePatches.CanObserveWithoutReleasingHands()){RefuseDeckNative("hands changed after native placement");return;}
                    if(!DeckLanded(d,out _deckLanding,out _deckRotation,out var reason)){RefuseDeckNative("post-placement: "+reason);return;}
                    if(!DeckCandidate(d,_deckLanding,target,out _)){RefuseDeckNative("post-placement: candidate or current target changed");return;}
                    if(_deckNativeSupportFallback){
                        if(OceanRenderer.Instance==null){RefuseDeckNative("wave state unavailable after placement");return;}
                        var point=BoatTeleport.AdminDeckWaterPoint(_deckHull,_deckBody,_deckLanding);
                        if(Vector3.ProjectOnPlane(point-_deckWaterPoint,Vector3.up).sqrMagnitude>.25f){
                            _deckWater=new SampleHeightHelper();_deckWaterPoint=point;
                        }
                        _deckWater.Init(_deckWaterPoint,.2f);
                        bool sample=_deckWater.Sample(out float wave);
                        if(sample?!AdminDeckGeometryPolicy.DryBySample(point.y,wave):
                            !ProvesNativeDeckWithoutSample(d,_deckLanding,target,sample)){
                            RefuseDeckNative("post-placement support or water changed");return;
                        }
                    }
                    _deckPositiveAttempted=true;_deckAckSent=true;Plugin.Logger?.LogInfo("[AdminDeckTeleport] positive native fixed-frame proof; awaiting authoritative result.");
                    if(!SendDeckAck(true))Plugin.Logger?.LogWarning("[AdminDeckTeleport] positive ACK delivery uncertain; waiting for exact result.");
                    return;
                }
                if(_deckHull.position.sqrMagnitude>AdminDeckTeleportWire.MaxRemoteRange*AdminDeckTeleportWire.MaxRemoteRange){RefuseDeckNative();return;}
                if(_deckWater==null){
                    while(_deckCandidateIndex<DeckOffsets.Length){
                        if(DeckCandidate(d,d.Target+DeckOffsets[_deckCandidateIndex++],target,out _deckCandidate)){
                            _deckWater=new SampleHeightHelper();
                            _deckWaterPoint=BoatTeleport.AdminDeckWaterPoint(_deckHull,_deckBody,_deckCandidate);_deckCandidateUntil=Time.realtimeSinceStartup+1f;
                            _deckWater.Init(_deckWaterPoint,.2f);break;
                        }
                    }
                    if(_deckWater==null){RefuseDeckNative("no current safe candidate");return;}
                }
                if(!DeckCandidate(d,_deckCandidate,target,out var corrected)||
                    (corrected-_deckCandidate).sqrMagnitude>.04f||OceanRenderer.Instance==null){_deckWater=null;return;}
                Vector3 worldNow=BoatTeleport.AdminDeckWaterPoint(_deckHull,_deckBody,_deckCandidate);
                if(Vector3.ProjectOnPlane(worldNow-_deckWaterPoint,Vector3.up).sqrMagnitude>.25f){
                    // Motion/shift resamples the same hull-local candidate, not
                    // the next offset. A bounded candidate deadline still wins.
                    _deckWater=new SampleHeightHelper();_deckWaterPoint=worldNow;
                    _deckWater.Init(_deckWaterPoint,.2f);
                    if(Time.realtimeSinceStartup<_deckCandidateUntil)return;
                }
                _deckWater.Init(_deckWaterPoint,.2f);
                bool gotWater=_deckWater.Sample(out float waterY);
                if(!gotWater&&Time.realtimeSinceStartup<_deckCandidateUntil)return;
                float floorY=worldNow.y;
                _deckNativeSupportFallback=!gotWater;
                if(gotWater?!AdminDeckGeometryPolicy.DryBySample(floorY,waterY):
                    !ProvesNativeDeckWithoutSample(d,_deckCandidate,target,gotWater)){
                    _deckWater=null;_deckNativeSupportFallback=false;return;
                }
                _deckMoved=true;_deckPlacedFixed=Time.fixedTime;
                if(!CoopBehaviour.Instance.Teleport.PlaceAdminDeck(_deckHull,_deckWalk,_deckCandidate,_deckBody)){RefuseDeckNative("native boarding call did not establish exact frame");return;}
                Plugin.Logger?.LogInfo("[AdminDeckTeleport] native boarding established; waiting for fixed-frame proof.");
            }catch(Exception e){RefuseDeckNative("native projection exception: "+e.GetType().Name);}
        }
        private bool ReleaseDeckMotor()
        {
            bool held=_deckHeldShore||_deckHeldMotor;
            try{
                return AdminDeckReleaseGate.TryAll(
                    ()=>{if(_deckShore!=null&&!_deckShore.TryReleaseHeldMotorForDeck())throw new InvalidOperationException("Shore movers unavailable.");},
                    ()=>{if(_deckHeldMotor){if(_deckMotor==null)throw new InvalidOperationException("Motor disappeared.");_deckMotor.enabled=true;}},
                    ()=>{if(_deckHeldClimb){if(_deckClimb==null)throw new InvalidOperationException("Climb disappeared.");_deckClimb.enabled=true;}},
                    ()=>{if(_deckHeldSwim){if(_deckSwim==null)throw new InvalidOperationException("Swimmer disappeared.");_deckSwim.enabled=true;}},
                    ()=>{if(held&&_deckMotor!=null&&_deckMotor.enabled)_deckMotor.Stop();});
            }finally{_deckHeldShore=_deckHeldMotor=_deckHeldClimb=_deckHeldSwim=false;}
        }
        private bool ReleaseDeckTeleport()
        {
            try{return ReleaseDeckMotor();}
            catch{return false;}
            finally{
                _deckProjection=null;_deckMoved=_deckAckSent=_deckNativeSupportFallback=false;_deckWater=null;_deckShore=null;
                _deckPositiveAttempted=_deckReturning=_deckReturnPlaced=_deckReturned=_deckRejected=_deckCommitReproof=_deckCommitReplaced=_deckReturnRechecked=_deckSettleExceptionLogged=false;
                _deckCommitEpoch=0;_deckSettleUntil=_deckSettleFixed=0;
                _deckBody=null;_deckMotor=null;_deckClimb=null;_deckSwim=null;_deckHull=_deckWalk=_deckSourceHull=_deckSourceWalk=null;
                _deckExpectedOperation=_deckExpectedRun=Guid.Empty;_deckExpectUntil=0;
            }
        }
        private void DeckTeleportUncertain(string reason)
        {
            // Native boarding has no fully verified reverse when a scene/hull
            // disappears. Never resume stale local support or guess a shore.
            // Reconnect reloads the still-current actor anchor (source if not
            // accepted, destination if accepted); old operation IDs never replay.
            Plugin.Logger?.LogWarning("[AdminDeckTeleport] uncertain: "+reason); CoopBehaviour.Instance?.InvalidateLoadedHostWorld();
            try{ReleaseDeckTeleport();}
            finally{EndLink("admin-deck-teleport-uncertain","Deck arrival uncertain. Reconnect to restore the authoritative character position.");}
        }
        private void ResetAdminDeckTeleport()
        {
            if(_deckProjection==null){
                _deckExpectedOperation=_deckExpectedRun=Guid.Empty;_deckExpectUntil=0;
                return;
            }
            bool uncertain=(_deckMoved&&!_deckReturned)||_deckProjection.Remote;
            if(!ReleaseDeckTeleport()||uncertain)CoopBehaviour.Instance?.InvalidateLoadedHostWorld();
        }
    }
}
