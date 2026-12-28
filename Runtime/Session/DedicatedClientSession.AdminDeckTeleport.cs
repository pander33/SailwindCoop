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
        private Quaternion _deckRotation;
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
        private bool DeckLocalContext(AdminDeckTeleportWire.Directive d)
        {
            var c=CoopBehaviour.Instance;
            return d!=null&&c!=null&&ReferenceEquals(c.Dedicated,this)&&HasPublishedWorldSession&&IsConnected&&
                AdminBodyNative.Ready&&AdminObservationInputPatches.Ready&&Refs.charController!=null&&Refs.charController.enabled&&d.WorldEpoch==WorldEpoch&&d.OldPoseEpoch==PlayerPoseEpoch&&GameState.playing&&!GameState.currentlyLoading&&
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
                if(!AdminBodyShoreAnchor.Capture(out _deckShore)||(_deckShore.RootReal-d.Source).sqrMagnitude>2.25f)return false;
                _deckShore.HoldNativeMotor();_deckHeldShore=true;return true;
            }
            if(!DeckFrame(d.SourceBoat,d.SourceVessel,d.SourceGeneration,out _deckSourceHull,out _deckSourceWalk)||
                !LocalEmbark.TryGetFrame(out var hull,out var walk)||hull!=_deckSourceHull||walk!=_deckSourceWalk)return false;
            var body=CoopBehaviour.Instance.Players.ResolveLocalPlayerBodyNow();
            if(body==null||(hull.InverseTransformPoint(body.position)-d.Source).sqrMagnitude>2.25f||
                !CoopBehaviour.Instance.Teleport.TryAdminDeckFloor(hull,walk,_deckBody,_deckBody.transform.localPosition,out var floor)||
                (floor-_deckBody.transform.localPosition).sqrMagnitude>.16f)return false;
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
            _deckBody.enabled&&_deckBody.gameObject.activeInHierarchy&&_deckBody.gameObject.scene.handle==_deckBodyScene&&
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
        private bool DeckLanded(AdminDeckTeleportWire.Directive d,out Vector3 pos,out Quaternion rot)
        {
            pos=default;rot=Quaternion.identity;
            if(!SameDeckBody()||!DeckFrame(d.Boat,d.Vessel,d.Generation,out var hull,out var walk)||hull!=_deckHull||walk!=_deckWalk||
                !LocalEmbark.TryGetFrame(out var actualHull,out var actualWalk)||actualHull!=hull||actualWalk!=walk)return false;
            var body=CoopBehaviour.Instance?.Players?.ResolveLocalPlayerBodyNow();
            if(body==null)return false;
            pos=hull.InverseTransformPoint(body.position);rot=Quaternion.Inverse(hull.rotation)*body.rotation;
            var c=CoopBehaviour.Instance;
            return c.Teleport.ProvesAdminDeckLanding(hull,walk,body.position)&&
                c.Teleport.TryAdminDeckFloor(hull,walk,_deckBody,pos,out var floor)&&(floor-pos).sqrMagnitude<=.16f&&
                c.Players.AdminDeckClear(hull,d.Boat,pos)&&
                AdminDeckTeleportWire.Rotation(rot)&&AdminPlayerTeleportWire.Finite(pos)&&
                (pos-_deckCandidate).sqrMagnitude<=.25f&&(_deckBody.transform.localPosition-pos).sqrMagnitude<=.25f;
        }
        private void ReceiveDeckTeleport(WorldAdminEnvelopeMsg packet)
        {
            if(packet.SubType==AdminDeckTeleportWire.ResultSubtype){
                if(!AdminDeckTeleportWire.ReadResult(packet,out var token,out var code,out var epoch)||_deckProjection==null||
                    token!=_deckProjection.Token)return;
                uint old=_deckProjection.OldPoseEpoch,expected=old==uint.MaxValue?1u:old+1u;
                if(code==1&&_deckMoved&&_deckAckSent&&epoch==expected&&PlayerPoseEpoch==old&&
                    DeckLocalContext(_deckProjection)&&DeckAssignment(_deckProjection)&&DeckLanded(_deckProjection,out var pos,out var rot)&&(pos-_deckLanding).sqrMagnitude<=.25f&&Quaternion.Angle(rot,_deckRotation)<=5f){
                    if(!ReleaseDeckTeleport()){DeckTeleportUncertain();return;}PlayerPoseEpoch=epoch;
                    CoopBehaviour.Instance?.ShowToast("Arrived on deck. Position is saved normally.",5f);return;
                }
                if(code==0&&!_deckMoved&&epoch==old&&PlayerPoseEpoch==old){
                    if(!ReleaseDeckTeleport()){DeckTeleportUncertain();return;}CoopBehaviour.Instance?.ShowToast("Deck teleport cancelled.",5f);return;
                }
                DeckTeleportUncertain();return;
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
                if(!DeckLocalContext(d)||!CaptureDeckSource(d)){
                    RefuseDeckNative();return;
                }
                _deckCandidateIndex=0;
                if(d.Remote&&!SendDeckDrain(d.Token)){RefuseDeckNative();return;}
            }catch{RefuseDeckNative();}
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
        private void RefuseDeckNative()
        {
            if(_deckProjection==null)return;
            _deckAckSent=true;SendDeckAck(false);
            if(_deckMoved)DeckTeleportUncertain();
            else{
                _deckWater=null;
                // Keep the captured motor held until authority has returned
                // the source assignment. An early refusal never thaws movement.
                CoopBehaviour.Instance?.ShowToast("No proven safe native deck landing.",5f);
            }
        }
        private void TickAdminDeckTeleport()
        {
            var d=_deckProjection;
            if(d==null){if(_deckExpectedOperation!=Guid.Empty&&Time.realtimeSinceStartup>=_deckExpectUntil)ForgetExpectedDeckTeleport(_deckExpectedOperation);return;}
            if(Time.realtimeSinceStartup>=_deckDeadline){if(_deckMoved||d.Remote||!ReleaseDeckTeleport())DeckTeleportUncertain();return;}
            if(_deckAckSent)return;
            try{
                if(!DeckLocalContext(d)||!_deckMoved&&!SourceStillPresent(d)){RefuseDeckNative();return;}
                if(d.Phase==1)return; if(!DeckAssignment(d)){if(_deckMoved||!d.Remote){RefuseDeckNative();}return;}
                if(_deckHull==null||_deckWalk==null){
                    if(!DeckFrame(d.Boat,d.Vessel,d.Generation,out _deckHull,out _deckWalk)){
                        _deckHull=_deckWalk=null;
                        if(!d.Remote)RefuseDeckNative();
                        return;
                    }
                }
                if(!CurrentDeck(d,out var target)){
                    if(_deckMoved||!d.Remote)RefuseDeckNative();
                    return;
                }
                if(_deckMoved){
                    if(Time.fixedTime<=_deckPlacedFixed)return;
                    if(!InputScopePatches.CanObserveWithoutReleasingHands()||!DeckLanded(d,out _deckLanding,out _deckRotation)||
                        !DeckCandidate(d,_deckLanding,target,out _)){RefuseDeckNative();return;}
                    if(_deckNativeSupportFallback){
                        if(OceanRenderer.Instance==null){RefuseDeckNative();return;}
                        var point=BoatTeleport.AdminDeckWaterPoint(_deckHull,_deckBody,_deckLanding);
                        if(Vector3.ProjectOnPlane(point-_deckWaterPoint,Vector3.up).sqrMagnitude>.25f){
                            _deckWater=new SampleHeightHelper();_deckWaterPoint=point;
                        }
                        _deckWater.Init(_deckWaterPoint,.2f);
                        bool sample=_deckWater.Sample(out float wave);
                        if(sample?!AdminDeckGeometryPolicy.DryBySample(point.y,wave):
                            !ProvesNativeDeckWithoutSample(d,_deckLanding,target,sample)){
                            RefuseDeckNative();return;
                        }
                    }
                    _deckAckSent=true;if(!SendDeckAck(true))DeckTeleportUncertain();return;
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
                    if(_deckWater==null){RefuseDeckNative();return;}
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
                if(!CoopBehaviour.Instance.Teleport.PlaceAdminDeck(_deckHull,_deckWalk,_deckCandidate,_deckBody)){RefuseDeckNative();return;}
            }catch{RefuseDeckNative();}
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
                _deckBody=null;_deckMotor=null;_deckClimb=null;_deckSwim=null;_deckHull=_deckWalk=_deckSourceHull=_deckSourceWalk=null;
                _deckExpectedOperation=_deckExpectedRun=Guid.Empty;_deckExpectUntil=0;
            }
        }
        private void DeckTeleportUncertain()
        {
            // Native boarding has no fully verified reverse when a scene/hull
            // disappears. Never resume stale local support or guess a shore.
            // Reconnect reloads the still-current actor anchor (source if not
            // accepted, destination if accepted); old operation IDs never replay.
            CoopBehaviour.Instance?.InvalidateLoadedHostWorld();
            try{ReleaseDeckTeleport();}
            finally{EndLink("admin-deck-teleport-uncertain","Deck arrival uncertain. Reconnect to restore the authoritative character position.");}
        }
        private void ResetAdminDeckTeleport()
        {
            if(_deckProjection==null){
                _deckExpectedOperation=_deckExpectedRun=Guid.Empty;_deckExpectUntil=0;
                return;
            }
            bool uncertain=_deckMoved||_deckProjection.Remote;
            if(!ReleaseDeckTeleport()||uncertain)CoopBehaviour.Instance?.InvalidateLoadedHostWorld();
        }
    }
}
