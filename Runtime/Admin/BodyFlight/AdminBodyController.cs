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
        internal bool AdminBodyFlightActive => _adminBody?.Active==true;
        internal bool AdminBodyInputBlocked => _adminBody?.InputBlocked==true;
        internal bool BodyMovementLeased(OVRPlayerController v)=>_adminBody?.Owns(v)==true;
        internal void ReturnAdminBodyFlight(DedicatedClientSession s,Guid id)=>_adminBody?.ReturnNotice(s,id);
        internal void ProjectAdminBody(PlayerStateMsg p)=>_adminBody?.Project(p);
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
        private float _deadline,_recoverAt;private bool _noclip,_land,_changedCollision;
        private string _status;
        private readonly AdminObservationReleaseFence _release=new AdminObservationReleaseFence();
        private bool InGameplay=>_coop.PlayingCoop&&!GameState.inCursorMenu&&!_coop.ModalOverlayOpen&&Application.isFocused;
        private static bool KeysHeld()=>Input.GetKey(KeyCode.W)||Input.GetKey(KeyCode.A)||Input.GetKey(KeyCode.S)||Input.GetKey(KeyCode.D)||Input.GetKey(KeyCode.Space)||Input.GetKey(KeyCode.LeftControl)||Input.GetKey(KeyCode.LeftShift)||Input.GetKey(KeyCode.Home)||Input.GetMouseButton(0)||Input.GetMouseButton(1);
        internal bool InputBlocked=>Active||(_release.Blocking&&InGameplay);
        internal bool Active=>_anchor!=null;
        internal bool Owns(OVRPlayerController motor)=>Active&&_anchor.Motor==motor;
        private bool NativeContext=>AdminBodyNative.Ready&&AdminObservationInputPatches.Ready&&SessionGateway.IsGameplayConnected()&&
            _coop.PlayingCoop&&!_coop.AdminObservationInputBlocked&&GameState.playing&&!GameState.currentlyLoading&&GameState.loadingScenes==0&&
            !GameState.recovering&&!GameState.sleeping&&GameState.inBed==null&&!GameState.inCursorMenu&&
            !_coop.WorldGameplayPaused&&!_coop.ModalOverlayOpen&&!_coop.MenuTypingText&&!_coop.HostThisGameTransitionVisible&&
            _coop.Knockdown?.Down!=true&&_coop.Sit?.Sitting!=true&&_coop.Teleport?.JoiningCrewVessel!=true&&
            !VesselRelocationRunner.IsRelocating&&_coop.Dedicated?.PendingPanelLanding==null&&_coop.Dedicated?.HoldsNativeRescueWallet!=true&&
            !BoatCamera.on&&!FreeCamCompat.IsFreeCameraOn&&!FreeCamCompat.IsPhotoModeOpen&&!Settings.VRLookEnabled&&
            GameState.currentBoat==null&&CoordSpace.Ready&&Application.isFocused;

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
            if(!SameGrant){Clear();return;}
            var req=new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,RunId=_run,ActionId=preview.ActionId,
                OperationId=_operation,PreviewId=preview.PreviewId};
            if(!s.AdminWorkbench.Send(req)){Clear();_coop.NotifyAdminObservation("Flight request was not sent.");return;}
            _anchor=anchor;_request=req.RequestId;_deadline=Time.realtimeSinceStartup+8f;_status="Waiting for flight clearance.";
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
                if(!_land&&(!SameGrant||!NativeContext||!_anchor.SameBody||!_anchor.Body.enabled||!_anchor.Motor.enabled||
                    now>=_deadline||Input.GetKeyDown(KeyCode.Home)||Input.GetKeyDown(KeyCode.Escape)))
                    RequestReturn("Returning to the departure point.");
                if(_land){TryReturn(now);return;}
                if(_request!=Guid.Empty)
                {
                    if(!_session.AdminWorkbench.TryTake(_request,out var reply))return;
                    _request=Guid.Empty;
                    if(reply.Code!=AdminWorkbenchCode.Applied||!AdminBodyFlightWire.TryGrant(reply.Payload,out var id,out var serial,out var a,out var mode)||
                        id!=_operation||mode!=_noclip||(a-_anchor.RootReal).sqrMagnitude>2.25f)
                    {RequestReturn(reply.Message.Length==0?"Flight clearance changed.":reply.Message);return;}
                    _serial=serial;_anchor.Motor.Stop();
                    if(_noclip){_anchor.Body.detectCollisions=false;_changedCollision=true;}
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
            if(_serial==0||!_anchor.SameBody||_anchor.Restore())
            {RestoreCollision();End(_status);return;}
            _status="Shore point obstructed: finding safe footing.";
            if(now-_recoverAt<2f)return;
            // Never hand the avatar to native physics in an airway or inside a wall.
            // End the private world link; the authoritative shore anchor was never overwritten.
            var s=_session;_coop.InvalidateLoadedHostWorld();
            if(s!=null&&s.HasPublishedWorldSession)s.Stop("No safe landing; rejoin the disposable LAB from shore.",failed:true);
            if(Active){RestoreCollision();End("No safe landing. Rejoin the LAB from shore.");}
        }
        private void RestoreCollision()
        {
            if(_changedCollision&&_anchor?.Body!=null&&!_anchor.Body.detectCollisions)_anchor.Body.detectCollisions=true;
            _changedCollision=false;
        }
        internal void Teardown()
        {
            if(!Active)return;
            try{if(_serial!=0&&_anchor.SameBody&&!_anchor.Restore())_coop.InvalidateLoadedHostWorld();}
            catch(Exception){_coop.InvalidateLoadedHostWorld();}
            finally{RestoreCollision();End(null);}
        }
        private void End(string text)
        {
            try{_release.Begin(InGameplay,KeysHeld());if(SameLink&&_operation!=Guid.Empty)_session.SendWorkbenchEnvelope(AdminBodyFlightWire.End(_operation));}
            finally{Clear();if(!string.IsNullOrEmpty(text))_coop.NotifyAdminObservation(text);}
        }
        private void Clear()
        {_anchor=null;_session=null;_request=_run=_operation=Guid.Empty;_serial=0;_land=_changedCollision=false;_status=null;}
        internal void Draw()
        {
            if(Active)GUI.Label(new Rect(16,54,680,38),_status??("LAB body flight | "+(_noclip?"NOCLIP":"collisions on")+" | "+
                Mathf.Max(0,Mathf.CeilToInt(_deadline-Time.realtimeSinceStartup))+"s | WASD, Space/Ctrl, Shift | Home: return"));
        }
    }
}
