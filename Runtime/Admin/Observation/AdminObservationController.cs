using System;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    /// <summary>An opt-in local render camera. It never writes to body, source camera, native colliders, items or WorldServer poses.</summary>
    internal sealed partial class AdminObservationController
    {
        private readonly CoopBehaviour _coop;
        private readonly AdminObservationState _state = new AdminObservationState();
        private readonly AdminObservationReleaseFence _release = new AdminObservationReleaseFence();
        private Camera _camera, _source;
        private GameObject _rig;
        private Transform _body, _target;
        private Vector3 _real;
        private float _yaw,_pitch,_nextRenew;
        private float _distance=12f;
        private CoopLog.Repeat _errors;
        internal AdminObservationController(CoopBehaviour coop) { _coop=coop; }
        internal static bool BlocksGameplayInput => CoopBehaviour.Instance?.AdminObservationInputBlocked == true || CoopBehaviour.Instance?.AdminBodyInputBlocked == true ||
            CoopBehaviour.Instance?.Dedicated?.DirectTeleportPoseBlocked == true;
        internal bool IsActive=>_state.IsActive;
        internal bool InputBlocked => IsActive || (_release.Blocking && SameInputContext);
        internal AdminObservationMode Mode=>_state.Mode;
        internal Camera RenderCamera => IsActive && _camera!=null && _camera.isActiveAndEnabled ? _camera : null;
        internal Camera NativeCamera=>IsActive && _source!=null && _source.isActiveAndEnabled ? _source : null;
        internal float Speed {get;private set;}=15f;
        internal float SpeedMultiplier {get;private set;}=AdminObservationBounds.MinSpeedMultiplier;
        internal float Zoom {get;private set;}=60f;
        internal string Status {get;private set;}="Camera inactive";
        internal void SetSpeed(float speed) { if(AdminObservationBounds.Finite(speed))Speed=Mathf.Clamp(speed,2f,60f); }
        internal void SetSpeedMultiplier(float multiplier) { if(AdminObservationBounds.Finite(multiplier))SpeedMultiplier=AdminObservationBounds.ClampSpeedMultiplier(multiplier); }
        internal void SetZoom(float zoom) { if(AdminObservationBounds.Finite(zoom))Zoom=Mathf.Clamp(zoom,25,90); }
        internal bool TryStartFree()=>TryStart(AdminObservationMode.Free,default);
        internal bool TryFollowPlayer(uint netId)
        {
            var id=FindPlayerId(netId); return TryStart(AdminObservationMode.Follow,AdminObservationTarget.Player(id,netId));
        }
        internal bool TryFollowVessel(Guid id,ushort boatIndex,uint generation)=>TryStart(AdminObservationMode.Follow,AdminObservationTarget.Vessel(id,boatIndex,generation));
        internal bool TryObserve(AdminObservationEntry row,bool orbit)
        {
            if(row==null||row.Source!=AdminObservationSource.LocalLive){Status="No live local target. Inspect its coordinates instead.";return false;}
            var t=row.Kind==AdminObservationKind.Player?AdminObservationTarget.Player(row.Id,row.NetId):row.Kind==AdminObservationKind.Vessel?AdminObservationTarget.Vessel(row.Id,row.BoatIndex,row.Generation):default;
            return TryStart(orbit?AdminObservationMode.Orbit:AdminObservationMode.Follow,t);
        }
        private Guid FindPlayerId(uint netId)
        {
            var ded=_coop.Dedicated;
            if(ded==null)return Guid.Empty;
            if(netId==ded.AssignedNetId)return ded.PlayerId;
            foreach(var p in ded.LatestCrewRoster?.OnlinePlayers??Array.Empty<OnlinePlayerEntryDto>())
                if(p!=null&&p.NetId==netId)return p.PlayerId;
            return Guid.Empty;
        }
        private bool TryGetTarget(AdminObservationTarget target,out Transform t)
        {
            t=null;
            if(!target.IsValid)return false;
            if(target.Kind==AdminObservationTargetKind.Player)
            {
                if(FindPlayerId(target.NetId)!=target.Id)return false;
                if(target.NetId==_coop.Dedicated.AssignedNetId)t=_coop.Players.LocalPlayerBody;
                else if(!_coop.Players.TryGetObservationAvatar(target.NetId,out t))return false;
            }
            else if(target.Kind==AdminObservationTargetKind.Vessel)
            {
                var authority=_coop.Authority;
                if(authority==null||authority.IsServerBoatFenced(target.BoatIndex)||
                    (!authority.SimulatesBoat(target.BoatIndex)&&!authority.DrivesRemoteBoat(target.BoatIndex)))return false;
                if(!_coop.Dedicated.Bubbles.TryGetKnownVesselState(target.BoatIndex,out var vessel)||vessel==null||vessel.VesselId!=target.Id||vessel.Generation!=target.Generation)return false;
                t=BoatLocator.FindByIndex(target.BoatIndex);
            }
            return t!=null&&t.gameObject.activeInHierarchy;
        }
        private AdminObservationScope GetScope()
        {
            var ded=_coop.Dedicated; var auth=_coop.Authority; var grant=ded?.AdminWorkbench.Grant;
            if(ded==null||auth==null||grant==null||!auth.HasBubbleAssignment)return default;
            return new AdminObservationScope(grant.RunId,ded.SessionId,ded.WorldEpoch,ded.PlayerPoseEpoch,auth.ActiveBubbleId,auth.ActiveBubbleEpoch,ded.JoinTicket);
        }
        private bool Granted=>_coop.Dedicated?.AdminWorkbench.HasAction("observe.camera")==true;
        // The camera follows the render frame. Sitting, leaning and world pause can
        // disable both movement controllers without invalidating that frame.
        private bool StableContext=>!_coop.AdminBodyFlightActive&&_coop.Dedicated?.AdminTeleportInFlight!=true&&AdminObservationInputPatches.Ready&&SessionGateway.IsGameplayConnected()&&_coop.PlayingCoop&&
            _coop.Dedicated!=null&&_coop.Dedicated.PendingPanelLanding==null&&!VesselRelocationRunner.IsRelocating&&
            !GameState.inCursorMenu&&!GameState.recovering&&!GameState.sleeping&&GameState.inBed==null&&
            !_coop.ModalOverlayOpen&&!_coop.MenuTypingText&&!_coop.HostThisGameTransitionVisible&&
            _coop.GameMenu?.WorldMenuOpen!=true&&_coop.Knockdown?.Down!=true&&_coop.Teleport?.JoiningCrewVessel!=true&&
            !BoatCamera.on&&!FreeCamCompat.IsFreeCameraOn&&!FreeCamCompat.IsPhotoModeOpen&&!Settings.VRLookEnabled&&
            CoordSpace.Ready;
        private bool TryStart(AdminObservationMode mode,AdminObservationTarget target)
        {
            if(IsActive)return false;
            try
            {
                if(!AdminObservationInputPatches.Ready){Status="Native input hooks are unavailable.";return false;}
                if(_release.Blocking){Status="Release the camera controls and try again.";return false;}
                if(!StableContext){Status="Return to the in-game first-person view before observing.";return false;}
                if(!Granted){Status="Camera permission expired or unavailable. Reopen Admin tools.";return false;}
                if(!InputScopePatches.CanObserveWithoutReleasingHands()){Status="Finish using your current item or control before observing.";return false;}
                var body=_coop.Players?.ResolveLocalPlayerBodyNow();
                var source=Camera.main;
                if(body==null||source==null||!source.isActiveAndEnabled||source.targetTexture!=null||source.orthographic){Status="Native camera or body is not ready.";return false;}
                Transform t=null;
                if(mode!=AdminObservationMode.Free&&(!TryGetTarget(target,out t)||!NearBody(body,t.position))) {Status="Target is not rendered within 500 m of your body.";return false;}
                if(!NearBody(body,source.transform.position,AdminObservationBounds.FirstPersonRadius)){Status="Return to your character view first.";return false;}
                if(!_state.TryStart(mode,target,GetScope(),Granted)){Status="Observation session or target changed. Reopen Admin tools.";return false;}
                _body=body;_source=source;_target=t;
                _real=CoordSpace.LocalToReal(source.transform.position);
                Vector3 e=source.transform.eulerAngles; _yaw=mode==AdminObservationMode.Follow && t!=null ? Mathf.DeltaAngle(t.eulerAngles.y,e.y) : e.y; _pitch=Mathf.Clamp(Mathf.DeltaAngle(0,e.x),-85,85);
                _distance=12; SpeedMultiplier=AdminObservationBounds.MinSpeedMultiplier; Zoom=Mathf.Clamp(source.fieldOfView,25,90); _nextRenew=Time.unscaledTime+3;
                var go=_rig=new GameObject("Coop Admin Observation Camera");
                _camera=go.AddComponent<Camera>(); _camera.enabled=false;
                _camera.CopyFrom(source); _camera.enabled=false;
                _camera.targetTexture=null; _camera.depth=source.depth+1; _camera.fieldOfView=Zoom;
                // The native camera stays enabled (and remains Camera.main), including its own listener and scripts.
                // Only this independent camera renders on top. Never clone the native rig or its listeners/controllers.
                if(_camera.clearFlags==CameraClearFlags.Depth||_camera.clearFlags==CameraClearFlags.Nothing)_camera.clearFlags=CameraClearFlags.Skybox;
                var nativeSky=source.GetComponent<Skybox>(); if(nativeSky!=null&&nativeSky.material!=null)go.AddComponent<Skybox>().material=nativeSky.material;
                _camera.transform.position=source.transform.position; _camera.transform.rotation=source.transform.rotation;
                go.AddComponent<AdminObservationRenderDriver>().Bind(this);
                _camera.enabled=true;
                Status="Camera active. Your character stays in the world.";
                return true;
            }
            catch(Exception e){Plugin.Logger.ReportError("[Admin Observation] start failed",e,ref _errors);Stop("Camera could not start.",notify:false);return false;}
        }
        private static bool NearBody(Transform body,Vector3 position,float radius=AdminObservationBounds.Radius)
        {
            if(body==null)return false;
            Vector3 anchor=body.position;
            return AdminObservationBounds.IsWithin(anchor.x,anchor.y,anchor.z,position.x,position.y,position.z,radius);
        }
        internal void Tick()
        {
            if(!IsActive){if(_release.Blocking)_release.Tick(SameInputContext,CameraKeysHeld());return;}
            try
            {
                if(Application.isFocused&&Input.GetKeyDown(KeyCode.Escape)){Stop("Returned to character.");return;}
                if(!_state.RemainsValid(GetScope(),Granted,StableContext)||_camera==null||NativeCamera==null||Camera.main!=_source||
                    _coop.Players?.LocalPlayerBody!=_body||_body==null){Stop("Returned to character: session, permission or camera changed.");return;}
                if(_state.Mode!=AdminObservationMode.Free&&(!TryGetTarget(_state.Target,out var current)||current!=_target||!NearBody(_body,current.position)))
                {Stop("Returned to character: observation target left the local view.");return;}
                if(Time.unscaledTime>=_nextRenew){_nextRenew=Time.unscaledTime+3;_coop.Dedicated.AdminWorkbench.RefreshCapabilities();}
                if(!Application.isFocused)return;
                _yaw=Mathf.Repeat(_yaw+Mathf.Clamp(Input.GetAxisRaw("Mouse X"),-20,20)*3f,360f);
                _pitch=Mathf.Clamp(_pitch-Mathf.Clamp(Input.GetAxisRaw("Mouse Y"),-20,20)*3f,-85,85);
                TickInspection(); float scroll=Input.mouseScrollDelta.y;
                if(_state.Mode==AdminObservationMode.Free)
                {
                    if(scroll!=0f)SpeedMultiplier=AdminObservationBounds.StepSpeedMultiplier(SpeedMultiplier,scroll);
                    Quaternion rotation=Quaternion.Euler(_pitch,_yaw,0);
                    Vector3 input=new Vector3(Key(KeyCode.D)-Key(KeyCode.A),Key(KeyCode.Space)-Key(KeyCode.LeftControl),Key(KeyCode.W)-Key(KeyCode.S));
                    if(input.sqrMagnitude>1)input=input.normalized;
                    Vector3 motion=(rotation*new Vector3(input.x,0,input.z)+Vector3.up*input.y);
                    if(motion.sqrMagnitude>1)motion=motion.normalized;
                    float speed=AdminObservationBounds.ComputeFreeMoveSpeed(Speed,SpeedMultiplier,Input.GetKey(KeyCode.LeftShift));
                    _real+=motion*speed*Mathf.Clamp(Time.unscaledDeltaTime,0f,.1f);
                }
                else _distance=Mathf.Clamp(_distance-scroll*2,3,80);
            }
            catch(Exception e){Plugin.Logger.ReportError("[Admin Observation] update failed",e,ref _errors);Stop("Camera stopped safely.");}
        }
        private static float Key(KeyCode key)=>Input.GetKey(key)?1f:0f;
        private bool SameInputContext => _coop.PlayingCoop && !GameState.inCursorMenu && !_coop.ModalOverlayOpen && Application.isFocused;
        private static bool CameraKeysHeld()=>Input.GetKey(KeyCode.W)||Input.GetKey(KeyCode.A)||Input.GetKey(KeyCode.S)||Input.GetKey(KeyCode.D)||
            Input.GetKey(KeyCode.LeftShift)||Input.GetKey(KeyCode.Space)||Input.GetKey(KeyCode.LeftControl)||Input.GetMouseButton(0)||Input.GetMouseButton(1);
        internal void RigDestroyed(GameObject rig) { if (ReferenceEquals(_rig,rig)) Stop("Camera was unloaded.", false); }
        internal void TickLate()
        {
            if(!IsActive||_camera==null)return;
            try
            {
                if(_body==null||!StableContext||!Granted||!GetScope().Matches(_state.Scope)||NativeCamera==null||Camera.main!=_source){Stop("Returned to character: observation invalidated.");return;}
                if(CoordSpace.ShiftingThisFrame){_camera.enabled=false;return;}
                if(!NearBody(_body,_source.transform.position,AdminObservationBounds.FirstPersonRadius)){Stop("Native view detached. Returned to character.");return;}
                Quaternion rotation=Quaternion.Euler(_pitch,_yaw,0);
                Vector3 pivot=Vector3.zero;
                if(_state.Mode!=AdminObservationMode.Free)
                {
                    if(!TryGetTarget(_state.Target,out var current)||current!=_target||!NearBody(_body,current.position)){Stop("Target no longer live.");return;}
                    float yaw=_state.Mode==AdminObservationMode.Follow?current.eulerAngles.y+_yaw:_yaw;
                    rotation=Quaternion.Euler(Mathf.Clamp(_pitch,-60,60),yaw,0);
                    pivot=current.position+Vector3.up*(_state.Target.Kind==AdminObservationTargetKind.Player?1.3f:3f);
                    _real=CoordSpace.LocalToReal(pivot-rotation*Vector3.forward*_distance);
                }
                Vector3 anchor=CoordSpace.LocalToReal(_body.position);
                if(!AdminObservationBounds.TryClamp(anchor.x,anchor.y,anchor.z,_real.x,_real.y,_real.z,AdminObservationBounds.Radius,out float x,out float y,out float z))
                {Stop("Invalid camera position.");return;}
                _real=new Vector3(x,y,z);
                _camera.transform.position=CoordSpace.RealToLocal(_real);
                if(_state.Mode!=AdminObservationMode.Free){Vector3 toward=pivot-_camera.transform.position;if(toward.sqrMagnitude>.01f)rotation=Quaternion.LookRotation(toward,Vector3.up);}
                _camera.transform.rotation=rotation;
                _camera.fieldOfView=Zoom;_camera.enabled=true;
            }
            catch(Exception e){Plugin.Logger.ReportError("[Admin Observation] render failed",e,ref _errors);Stop("Camera stopped safely.");}
        }
        internal void Stop(string reason="Returned to character.", bool releaseInput=true, bool notify=true)
        {
            bool active=IsActive||_rig!=null;
            EndInspection(); var camera=_camera;var rig=_rig; _camera=null;_rig=null;_source=null;_body=null;_target=null;_state.Stop();
            try{if(!releaseInput)_release.Clear();else if(active)_release.Begin(SameInputContext,CameraKeysHeld());}catch{_release.Clear();}
            try{if(camera!=null)camera.enabled=false;}catch{}
            try{if(rig!=null)UnityEngine.Object.Destroy(rig);}catch{}
            if(active){Status=reason;if(notify&&_coop.PlayingCoop)try{_coop.NotifyAdminObservation(reason);}catch{}}
        }
        internal void Draw()
        {
            if(!IsActive)return;
            float w=Mathf.Min(Screen.width-24,640);
            string controls=Mode==AdminObservationMode.Free
                ? "WASD / Space / Ctrl | Shift boost | Mouse | Wheel speed ("+AdminObservationBounds.FormatSpeedMultiplier(SpeedMultiplier)+")"
                : "Mouse orbit | Wheel distance";
            GUI.Box(new Rect((Screen.width-w)/2,12,w,54),"ADMIN CAMERA - "+Mode+" (body unchanged)\n"+controls+" | Esc return"); DrawInspection();
        }
    }
}
