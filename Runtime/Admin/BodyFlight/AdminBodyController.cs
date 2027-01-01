using System;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopBehaviour
    {
        private AdminBodyController _adminBody;
        internal AdminBodyController BodyAdmin => _adminBody??(_adminBody=new AdminBodyController(this));
        private AdminFreeBodyController _adminFreeBody;
        internal AdminFreeBodyController FreeBodyAdmin=>_adminFreeBody??(_adminFreeBody=new AdminFreeBodyController(this));
        internal bool ProjectedAdminBodyActive=>_adminBody?.Active==true;
        internal bool AdminBodyFlightActive => ProjectedAdminBodyActive||_adminFreeBody?.Active==true;
        internal bool AdminFreeBodyDetached=>_adminFreeBody?.Detached==true;
        internal bool AdminFreeBodyWheelSpeedActive=>_adminFreeBody?.WheelSpeedActive==true;
        internal bool AdminFreeBodyRelocationBlocked=>_adminFreeBody?.RelocationBlocked==true;
        internal bool AdminFreeBodyNeedsColdScene=>_adminFreeBody?.NeedsColdScene==true;
        internal bool PrepareAdminFreeBodySave()=>_adminFreeBody?.PrepareSaveAtCurrentBody()!=false;
        internal void EvacuateFreeBodyObstruction()=>LeaveTerminatedBorrowedWorld("admin-flight-obstruction",
            "The character is obstructed. Reload the scene before continuing.",reportError:true);
        internal bool PrepareAdminFreeBodyReconnect()=>_adminFreeBody?.PrepareReconnect()!=false;
        internal bool NeedsAdminFlightOwnerPose(DedicatedClientSession s)=>_adminFreeBody?.NeedsOwnerPose(s)==true;
        internal bool FreeBodySecondaryMovementLeased(CharacterController body)=>_adminFreeBody?.OwnsSecondary(body)==true;
        internal bool FreeBodyEmbarkLeased(PlayerEmbarkerNew e)=>_adminFreeBody?.OwnsEmbark(e)==true;
        internal void ObserveFreeBodyPose(DedicatedClientSession s,PlayerStateMsg p,uint sentSequence)=>_adminFreeBody?.ObservePose(s,p,sentSequence);
        internal bool AdminBodyInputBlocked => _adminBody?.InputBlocked==true;
        internal bool BodyMovementLeased(OVRPlayerController v)=>_adminBody?.Owns(v)==true||_adminFreeBody?.Owns(v)==true;
        internal bool BodySecondaryMovementLeased(CharacterController body)=>_adminBody?.OwnsSecondary(body)==true||FreeBodySecondaryMovementLeased(body);
        internal bool BodyEmbarkLeased(PlayerEmbarkerNew e)=>_adminBody?.OwnsEmbark(e)==true||_adminFreeBody?.OwnsEmbark(e)==true;
        internal void ReturnAdminBodyFlight(DedicatedClientSession s,Guid id)
        {_adminBody?.ReturnNotice(s,id);_adminFreeBody?.Recall(s,id);}
        internal void ConfirmAdminBodyControl(DedicatedClientSession s,WorldAdminEnvelopeMsg msg)
        {_adminBody?.ConfirmControl(s,msg);_adminFreeBody?.ConfirmControl(s,msg);}
        internal void ProjectAdminBody(PlayerStateMsg p)=>_adminBody?.Project(p);
        internal void EvacuateAdminBody()=>LeaveTerminatedBorrowedWorld("admin-flight-restore","No clear landing. Returning to the title; reconnect from your shore anchor.",reportError:true);
        internal void ArmBodySceneDiscard(){_discardDedicatedWorldOnLoadEnd=true;_fastReconnectFallbackPending=false;Reconnect?.Cancel();}
    }

    internal sealed class AdminBodyController
    {
        private readonly CoopBehaviour _coop;
        internal AdminBodyController(CoopBehaviour coop){_coop=coop;}
        private AdminBodyShoreAnchor _anchor;
        private DedicatedClientSession _session;
        private Guid _run,_operation,_request;
        private uint _serial,_bubble,_bubbleEpoch,_normalEpoch;
        private long _join;private ulong _world;
        private float _deadline,_recoverAt;private bool _noclip,_land;
        private readonly AdminBodyCollisionLease _collision=new AdminBodyCollisionLease();
        private string _status;
        private AdminWorkbenchRequest _deferredApply;
        private bool _marketDrained,_quitRequested;
        private float _nextRelease,_releaseUntil;
        private readonly AdminBodyRecoveryGate _returnGate=new AdminBodyRecoveryGate();
        private readonly AdminObservationReleaseFence _release=new AdminObservationReleaseFence();
        private bool InGameplay=>_coop.PlayingCoop&&!GameState.inCursorMenu&&!_coop.ModalOverlayOpen&&Application.isFocused;
        private static bool KeysHeld()=>Input.GetKey(KeyCode.W)||Input.GetKey(KeyCode.A)||Input.GetKey(KeyCode.S)||Input.GetKey(KeyCode.D)||Input.GetKey(KeyCode.Space)||Input.GetKey(KeyCode.LeftControl)||Input.GetKey(KeyCode.LeftShift)||Input.GetKey(KeyCode.Home)||Input.GetMouseButton(0)||Input.GetMouseButton(1);
        internal bool InputBlocked=>Active||(_release.Blocking&&InGameplay);
        internal bool Active=>_anchor!=null;
        internal bool Owns(OVRPlayerController motor)=>Active&&_anchor.Motor==motor;
        internal bool OwnsEmbark(PlayerEmbarkerNew e)=>Active&&_anchor.Embark==e;
        internal bool OwnsSecondary(CharacterController cc)=>cc!=null&&_anchor?.Body!=null&&
            AdminBodyRecoveryGate.NativeMoverOwned(Active,_anchor.Body.GetInstanceID(),cc.GetInstanceID());
        private bool NativeContext=>AdminBodyNative.Ready&&AdminObservationInputPatches.Ready&&SessionGateway.IsGameplayConnected()&&
            _coop.PlayingCoop&&!_coop.AdminObservationInputBlocked&&_coop.Dedicated?.AdminTeleportInFlight!=true&&GameState.playing&&!GameState.currentlyLoading&&GameState.loadingScenes==0&&
            !GameState.recovering&&!GameState.sleeping&&GameState.inBed==null&&!GameState.inCursorMenu&&
            !_coop.WorldGameplayPaused&&!_coop.ModalOverlayOpen&&!_coop.MenuTypingText&&!_coop.HostThisGameTransitionVisible&&
            _coop.Knockdown?.Down!=true&&_coop.Sit?.Sitting!=true&&_coop.Teleport?.JoiningCrewVessel!=true&&
            !VesselRelocationRunner.IsRelocating&&_coop.Dedicated?.PendingPanelLanding==null&&_coop.Dedicated?.HoldsNativeRescueWallet!=true&&
            !BoatCamera.on&&!FreeCamCompat.IsFreeCameraOn&&!FreeCamCompat.IsPhotoModeOpen&&!Settings.VRLookEnabled&&
            GameState.currentBoat==null&&!PlayerSwimming.swimming&&!PlayerSwimming.observerSwimming&&!PlayerSwimming.inShallowWater&&
            CoordSpace.Ready&&Application.isFocused;

        private bool SameLink=>_session!=null&&ReferenceEquals(_session,_coop.Dedicated)&&_session.HasPublishedWorldSession&&
            _session.JoinTicket==_join&&_session.WorldEpoch==_world;
        private bool SameGrant=>SameLink&&_session.AdminWorkbench.Grant?.RunId==_run&&_session.AdminWorkbench.Grant.IsLab&&
            _session.AdminWorkbench.HasAction(_noclip?AdminBodyFlightWire.Noclip:AdminBodyFlightWire.Fly)&&
            _session.PlayerPoseEpoch==_normalEpoch&&_coop.Authority?.HasBubbleAssignment==true&&
            _coop.Authority.ActiveBubbleId==_bubble&&_coop.Authority.ActiveBubbleEpoch==_bubbleEpoch&&!SessionGateway.IsBubbleLeader();
        internal void Confirm(AdminWorkbenchReply preview)
        {
            if(Active||preview==null||preview.Code!=AdminWorkbenchCode.Prepared||!NativeContext||
                !AdminBodyShoreAnchor.Capture(out var anchor))
            { _coop.NotifyAdminObservation("Flight not started: stand still on clear, solid shore with empty hands.");return; }
            var s=_coop.Dedicated;if(s==null)return;
            _noclip=preview.ActionId==AdminBodyFlightWire.Noclip;_session=s;_run=preview.RunId;_operation=preview.OperationId;
            _join=s.JoinTicket;_world=s.WorldEpoch;_normalEpoch=s.PlayerPoseEpoch;_bubble=_coop.Authority.ActiveBubbleId;_bubbleEpoch=_coop.Authority.ActiveBubbleEpoch;
            WalletSync.Instance?.FlushDedicatedDelta();
            if(!SameGrant||s.HasUnsettledBodyFlightWork){Clear();_coop.NotifyAdminObservation("Finish the pending purchase, wallet update or repair before flying.");return;}
            var req=new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,RunId=_run,ActionId=preview.ActionId,
                OperationId=_operation,PreviewId=preview.PreviewId};
            // Input is held from this frame. Drain the reliable Market lane AFTER earlier commits.
            if(!s.SendMarketEnvelope(new WorldAdminEnvelopeMsg{SubType=AdminBodyFlightWire.MarketFence,Payload=_operation.ToByteArray()}))
            {Clear();_coop.NotifyAdminObservation("Flight request was not sent.");return;}
            _returnGate.Reset();_anchor=anchor;_deferredApply=req;_deadline=Time.realtimeSinceStartup+8f;_status="Waiting for prior market operations.";
        }
        internal void ConfirmControl(DedicatedClientSession s,WorldAdminEnvelopeMsg m)
        {
            if(!Active||!SameLink||!ReferenceEquals(s,_session))return;
            if(m.SubType==AdminBodyFlightWire.MarketFence&&m.Payload?.Length==16&&new Guid(m.Payload)==_operation)_marketDrained=true;
            if(_land&&m.SubType==AdminBodyFlightWire.Released&&AdminBodyFlightWire.IsRelease(m.Payload,_operation,(uint)s.SessionId,_normalEpoch))
                _returnGate.AcceptReleaseAck();
        }
        internal void Project(PlayerStateMsg p)
        {
            // While applying or restoring the avatar never produces an ordinary airborne pose.
            // Serial zero is an explicit no-lease frame; the server always drops it.
            if(!Active)return;
            p.Frame=CoordFrame.World;p.BoatIndex=AdminBodyFlightWire.ProjectionMarker;p.PoseEpoch=_serial;
            p.Pos=_anchor.SameBody&&CoordSpace.Ready?CoordSpace.LocalToReal(_anchor.Body.transform.position):_anchor.RootReal;
            p.Vel=Vector3.zero;p.SitFlags=p.Hands=p.Emote=0;p.UnsoldHeldPrefab=0;p.HasLocalAnim=true;p.MoveSpeed=p.TurnRate=0f;
        }
        internal void ReturnNotice(DedicatedClientSession s,Guid id)
        {if(Active&&ReferenceEquals(s,_session)&&id==_operation)RequestReturn("Server recalled this flight.");}
        private void RequestReturn(string reason)
        {if(!Active||_land)return;_land=true;_recoverAt=Time.realtimeSinceStartup;_status=reason;}
        internal void Tick()
        {
            if(!Active){if(_release.Blocking)_release.Tick(InGameplay,KeysHeld());return;}
            try
            {
                float now=Time.realtimeSinceStartup;
                if(SameLink)_session.AdminWorkbench.RefreshCapabilities();
                if(!_land&&(!SameGrant||!NativeContext||!_anchor.SameBody||!_anchor.Body.enabled||!_anchor.Motor.enabled||!_anchor.MoversEnabled||
                    now>=_deadline||Input.GetKeyDown(KeyCode.Home)||Input.GetKeyDown(KeyCode.Escape)))
                    RequestReturn("Returning to the departure point.");
                if(_land){TryReturn(now);return;}
                if(_deferredApply!=null)
                {
                    if(!_marketDrained)return;
                    if(_session.HasUnsettledBodyFlightWork||!_anchor.SameBody)
                    {RequestReturn("A previous transaction or placement has not finished.");return;}
                    _returnGate.ApplyAttempted();
                    if(!_session.AdminWorkbench.Send(_deferredApply))
                    {RequestReturn("Flight clearance was not confirmed.");return;}
                    _request=_deferredApply.RequestId;_deferredApply=null;_status="Waiting for flight clearance.";return;
                }
                if(_request!=Guid.Empty)
                {
                    if(!_session.AdminWorkbench.TryTake(_request,out var reply))return;
                    _request=Guid.Empty;
                    if(reply.Code!=AdminWorkbenchCode.Applied||!AdminBodyFlightWire.TryGrant(reply.Payload,out var id,out var serial,out var a,out var mode)||
                        id!=_operation||mode!=_noclip||(a-_anchor.RootReal).sqrMagnitude>2.25f)
                    {RequestReturn(reply.Message.Length==0?"Flight clearance changed.":reply.Message);return;}
                    _serial=serial;_anchor.Motor.Stop();AdminBodyNative.ResetClimbMomentum(_anchor.Climb,_anchor.Motor);
                    if(_collision.Begin(_noclip,_anchor.Body.detectCollisions))_anchor.Body.detectCollisions=false;
                    _deadline=now+(AdminBodyFlightWire.DurationMs*.001f)-2f;_status=null;
                }
                var cc=_anchor.Body;
                float speed=Input.GetKey(KeyCode.LeftShift)?(Input.GetKey(KeyCode.LeftAlt)?30:15):6;
                Vector3 forward=Vector3.ProjectOnPlane(cc.transform.forward,Vector3.up).normalized;
                Vector3 right=Vector3.Cross(Vector3.up,forward);
                Vector3 input=forward*(Key(KeyCode.W)-Key(KeyCode.S))+right*(Key(KeyCode.D)-Key(KeyCode.A))+Vector3.up*(Key(KeyCode.Space)-Key(KeyCode.LeftControl));
                var real=CoordSpace.LocalToReal(cc.transform.position);
                var offset=real-_anchor.RootReal;
                if(offset.sqrMagnitude>(AdminBodyFlightWire.Radius+1)*(AdminBodyFlightWire.Radius+1)){RequestReturn("Left flight bounds.");return;}
                Vector3 wanted=Vector3.ClampMagnitude(offset+Vector3.ClampMagnitude(input,1)*speed*Mathf.Min(Time.unscaledDeltaTime,.075f),AdminBodyFlightWire.Radius-.2f);
                wanted.y=Mathf.Clamp(wanted.y,-1.75f,AdminBodyFlightWire.Height-.2f);
                var move=wanted-offset;
                if(_noclip)cc.transform.position+=move;else cc.Move(move);
            }
            catch(Exception){RequestReturn("Flight stopped: native controller changed.");}
        }
        private static int Key(KeyCode k)=>Input.GetKey(k)?1:0;
        private void TryReturn(float now)
        {
            var a=_anchor;
            if(a.OldBodyGone){RestoreCollision();a.ReleaseHeldMotor();End(_status);return;}
            bool superseded=SameLink&&_session.PlayerPoseEpoch!=_normalEpoch;
            if(_returnGate.CanRelease(_serial==0&&!superseded,false,()=>!superseded&&a.Restore(),a.HoldNativeMotor,
                now-_recoverAt>=2f,Evacuate))
            {
                if(WaitForRelease(now)){RestoreCollision();a.ReleaseHeldMotor();End(_status);}
                return;
            }
            _status="Shore point obstructed. Holding the character until safe landing or title reload.";
        }
        private void Evacuate()
        {
            if(_quitRequested)return;_quitRequested=true;
            try{_coop.EvacuateAdminBody();}catch{_quitRequested=false;throw;}
        }
        private bool WaitForRelease(float now)
        {
            if(!_returnGate.RequiresReleaseAck)return true;
            _anchor.HoldNativeMotor();_status="Shore reached. Waiting for the server to release flight controls.";
            if(_releaseUntil==0)_releaseUntil=now+6f;
            if(!SameLink||now>=_releaseUntil){Evacuate();return false;}
            if(now>=_nextRelease)
            {
                _nextRelease=now+.65f;
                _session.SendWorkbenchEnvelope(AdminBodyFlightWire.End(_operation,(uint)_session.SessionId,_normalEpoch));
            }
            return false;
        }
        private void RestoreCollision()
        {
            if(_collision.TryRestore(out bool original)&&_anchor?.Body!=null&&_anchor.Body.detectCollisions!=original)
                _anchor.Body.detectCollisions=original;
        }
        internal void Teardown()
        {
            if(!Active)return;
            var a=_anchor;RequestReturn("Returning from the LAB.");
            bool superseded=SameLink&&_session.PlayerPoseEpoch!=_normalEpoch;
            bool needAck=_returnGate.RequiresReleaseAck;
            if(a.OldBodyGone||!needAck&&_returnGate.CanRelease(_serial==0&&!superseded,false,()=>!superseded&&a.Restore(),a.HoldNativeMotor,false,()=>{}))
            {RestoreCollision();a.ReleaseHeldMotor();End(null);return;}
            a.HoldNativeMotor();
            // Do not recurse into Teardown. This marks the actual borrowed-world exit path;
            // the next TickJoinFlow restores the slot and loads the native title. Keep all
            // fences and the exact motor until the old scene is gone or a landing is verified.
            _coop.ArmBodySceneDiscard();_recoverAt=float.NegativeInfinity;
        }
        private void End(string text)
        {
            try{_release.Begin(InGameplay,KeysHeld());}
            finally{Clear();if(!string.IsNullOrEmpty(text))_coop.NotifyAdminObservation(text);}
        }
        private void Clear()
        {_anchor=null;_session=null;_request=_run=_operation=Guid.Empty;_serial=0;_deferredApply=null;_land=_marketDrained=_quitRequested=false;_nextRelease=_releaseUntil=0;_status=null;}
        internal void Draw()
        {
            if(Active)GUI.Label(new Rect(16,54,680,38),_status??("LAB body flight | "+(_noclip?"NOCLIP":"collisions on")+" | "+
                Mathf.Max(0,Mathf.CeilToInt(_deadline-Time.realtimeSinceStartup))+"s | WASD, Space/Ctrl, Shift | Home: return"));
        }
    }
}
