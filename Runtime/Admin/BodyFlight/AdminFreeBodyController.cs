using System;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    // LIVE Character flight is native locomotion, not a second simulation or
    // presentation-only pose. Normal movement, streaming, authority and input
    // for other gameplay remain in their ordinary pipelines.
    internal sealed class AdminFreeBodyController
    {
        private readonly CoopBehaviour _coop;
        internal AdminFreeBodyController(CoopBehaviour coop){_coop=coop;}
        private DedicatedClientSession _session,_usedSession;
        private long _usedJoin;
        // A relocation may change PlayerPoseEpoch without replacing the
        // connection. Preserve the final-pose requirement for that same owner.
        internal bool NeedsOwnerPose(DedicatedClientSession s)=>ReferenceEquals(s,_usedSession)&&s?.JoinTicket==_usedJoin;
        private Guid _token,_request;
        private AdminFreeFlightAttempt<DedicatedClientSession> _beforeApply;
        private uint _epoch;
        private long _join;
        private ulong _world;
        private string _action;
        private CharacterController _body;
        private OVRPlayerController _motor;
        private PlayerClimb _climb;
        private PlayerSwimming _swim;
        private PlayerEmbarkerNew _embark;
        private bool _flying,_settling,_noclip,_hasClear,_blockedScene,_exitRequested,_recalled;
        private bool _heldMotor,_heldClimb,_heldSwim;
        private UnityEngine.SceneManagement.Scene _playScene;
        private int _stopFrame;
        private readonly RaycastHit[] _landingHits=new RaycastHit[24];
        internal bool NeedsColdScene=>_blockedScene;
        internal bool PrepareSaveAtCurrentBody()
        {
            if(_blockedScene)return false;
            if(!_flying)return true;
            if(!SameBody||!DetachedFrame)return false;
            if(_noclip&&!ClearAt(_body.transform.position))
            {
                if(!TryNearbyClear(out var corrected))return false;
                ApplyClearPoint(corrected);
            }
            // The direct terminal capture may precede the next native mirror
            // LateUpdate. Use the same actual current controller point now.
            _embark.playerObserver.SetPositionAndRotation(_body.transform.position,_body.transform.rotation);
            return !_noclip||ClearAt(_body.transform.position);
        }
        private float _replyUntil,_nextGround;
        private Vector3 _lastClearReal;
        private readonly Collider[] _overlaps=new Collider[48];
        private readonly AdminBodyCollisionLease _collision=new AdminBodyCollisionLease();
        internal bool Active=>_flying||_request!=Guid.Empty;
        internal bool Detached=>_flying;
        internal bool WheelSpeedEnabled { get; private set; }
        internal float SpeedMultiplier { get; private set; } = AdminObservationBounds.MinSpeedMultiplier;
        private bool WheelInputBlocked =>
            _coop.IsMoneyHandOffering ||
            _coop.Dice?.Input?.BlocksDirectTeleport == true ||
            BoatCamera.on ||
            FreeCamCompat.IsFreeCameraOn ||
            FreeCamCompat.IsPhotoModeOpen ||
            (MapTableCamera.instance != null && MapTableCamera.instance.currentMap != null);
        internal bool WheelSpeedActive => _flying && WheelSpeedEnabled && InputReady && !WheelInputBlocked;
        internal void SetWheelSpeedEnabled(bool enabled)
        {
            WheelSpeedEnabled=enabled;
            if(!enabled)SpeedMultiplier=AdminObservationBounds.MinSpeedMultiplier;
        }
        // Home restores ordinary movement where the pilot chooses. Only an
        // accepted native landing/release allows another native travel lease.
        internal bool RelocationBlocked=>Active||_settling||_blockedScene;
        internal bool Owns(OVRPlayerController m)=>_flying&&_motor==m;
        internal bool OwnsSecondary(CharacterController b)=>_flying&&_body==b;
        internal bool OwnsEmbark(PlayerEmbarkerNew e)=>_flying&&_embark==e;
        private bool SameLink=>_session!=null&&ReferenceEquals(_session,_coop.Dedicated)&&_session.HasPublishedWorldSession&&
            _session.IsConnected&&_session.JoinTicket==_join&&_session.WorldEpoch==_world&&_session.PlayerPoseEpoch==_epoch;
        private bool Authorized=>!_recalled&&SameLink&&_session.AdminWorkbench.Grant?.Role>=AdminWorkbenchRole.Operator&&
            _session.AdminWorkbench.HasAction(_action);
        private bool NativeContext=>AdminBodyNative.Ready&&_coop.PlayingCoop&&SessionGateway.IsGameplayConnected()&&
            GameState.playing&&!GameState.currentlyLoading&&!GameState.recovering&&GameState.inBed==null&&_coop.Dedicated?.AdminTeleportInFlight!=true&&
            _coop.Dedicated?.PendingPanelLanding==null&&!VesselRelocationRunner.IsRelocating&&
            _coop.Teleport?.JoiningCrewVessel!=true&&CoordSpace.Ready;
        private bool InputReady=>Application.isFocused&&!GameState.inCursorMenu&&!_coop.ModalOverlayOpen&&
            !_coop.MenuTypingText&&!_coop.WorldGameplayPaused&&!CoopKeybinds.SuppressGameplayInput;
        private bool DetachedFrame=>_embark!=null&&_embark.shiftingWorld!=null&&_body!=null&&_embark.playerObserver!=null&&
            GameState.currentBoat==null&&_body.transform.parent==_embark.shiftingWorld&&_embark.playerObserver.parent==_embark.shiftingWorld;
        private bool SameBody=>_body!=null&&_motor!=null&&_body==Refs.charController&&_motor==Refs.ovrController&&
            _body.transform==_motor.transform&&_body.gameObject.activeInHierarchy&&
            AdminBodyNative.OwnClimb(_climb,_body,_motor)&&AdminBodyNative.OwnSwim(_swim,_body)&&
            _embark!=null&&_embark.playerController==_body.transform&&_embark.playerObserver==Refs.observerMirror?.transform;
        internal void Confirm(AdminWorkbenchReply preview)
        {
            if(Active||_coop.ProjectedAdminBodyActive||_coop.AdminObservationInputBlocked||_coop.Dedicated?.AdminTeleportInFlight==true)return;
            var s=_coop.Dedicated;
            if(preview?.Code!=AdminWorkbenchCode.Prepared||!AdminFreeBodyFlightWire.IsAction(preview.ActionId)||
                s?.AdminWorkbench.Grant?.Role<AdminWorkbenchRole.Operator||s?.AdminWorkbench.HasAction(preview.ActionId)!=true||!NativeContext)
            {_coop.NotifyAdminObservation("Character flight unavailable.");return;}
            // A restart while naturally descending may still protect a prior
            // guest landing. An expired NEW preview must not discard that
            // old exact token, nor invent a first-use save obligation.
            _beforeApply=new AdminFreeFlightAttempt<DedicatedClientSession>{
                SettlingSession=_settling&&SameLink?_session:null,SettlingToken=_token,Join=_join,World=_world,Epoch=_epoch,
                Action=_action,Noclip=_noclip,Recalled=_recalled,UsedSession=_usedSession,UsedJoin=_usedJoin};
            _session=s;_join=s.JoinTicket;_world=s.WorldEpoch;_epoch=s.PlayerPoseEpoch;
            _action=preview.ActionId;_token=preview.OperationId;_noclip=_action==AdminFreeBodyFlightWire.Noclip;_recalled=false;
            var req=new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,ActionId=_action,RunId=preview.RunId,OperationId=_token,PreviewId=preview.PreviewId};
            _settling=true; // even a lost Apply reply may have installed guest protection
            _usedSession=s;_usedJoin=s.JoinTicket;
            if(!s.AdminWorkbench.Send(req)){_beforeApply=null;_coop.NotifyAdminObservation("Flight request was not confirmed.");return;}
            _request=req.RequestId;_replyUntil=Time.realtimeSinceStartup+13f;
        }
        private bool CaptureAndDetach()
        {
            _body=Refs.charController;_motor=Refs.ovrController;_climb=null;_swim=null;
            _playScene=UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            _embark=UnityEngine.Object.FindObjectOfType<PlayerEmbarkerNew>();
            if(_body==null||_motor==null||_embark==null||Refs.observerMirror==null)return false;
            foreach(var c in UnityEngine.Object.FindObjectsOfType<PlayerClimb>())
                if(AdminBodyNative.OwnClimb(c,_body,_motor)){if(_climb!=null)return false;_climb=c;}
            foreach(var s in UnityEngine.Object.FindObjectsOfType<PlayerSwimming>())
                if(AdminBodyNative.OwnSwim(s,_body)){if(_swim!=null)return false;_swim=s;}
            if(!SameBody)return false;
            // Exit an actual sit/control, not a held inventory item.
            bool seated=_coop.Sit?.Sitting==true;
            bool leavingNativeControl=GameState.currentBoat!=null||seated;
            if(seated)
            {
                if(_coop.WorldGameplayPaused||_coop.Knockdown?.Down==true||GameState.sleeping)return false;
                _coop.Sit.StandUp(restorePosition:false);
                if(!SameBody)return false;
            }
            // A seated player only regains the capsule after StandUp.
            if(!_body.enabled)return false;
            if(leavingNativeControl)
                foreach(var pointer in UnityEngine.Object.FindObjectsOfType<GoPointer>())InputScopePatches.ReleaseClick(pointer);
            if(!AdminBodyNative.DetachForFreeFlight(_embark,_body))return false;
            _coop.Players?.ForgetLocalBoatForAdminFlight();
            _motor.Stop();AdminBodyNative.ResetClimbMomentum(_climb,_motor);
            SpeedMultiplier=AdminObservationBounds.MinSpeedMultiplier;
            _hasClear=false;
            if(ClearAt(_body.transform.position))
            {_lastClearReal=CoordSpace.LocalToReal(_body.transform.position);_hasClear=true;}
            if(_collision.Begin(_noclip,_body.detectCollisions))
            {
                try{_body.detectCollisions=false;}
                catch
                {
                    if(_collision.TryRestore(out bool original)&&_body!=null)_body.detectCollisions=original;
                    throw;
                }
            }
            return true;
        }
        internal void Tick()
        {
            if(_blockedScene)
            {
                if(_body==null||!_body.gameObject.scene.IsValid()||!_body.gameObject.scene.isLoaded||!_playScene.IsValid()||!_playScene.isLoaded)
                {RestoreHeldMovers();Clear();return;}
                if(!_exitRequested)
                {
                    _exitRequested=true;
                    try{_coop.EvacuateFreeBodyObstruction();}catch(Exception){_exitRequested=false;}
                }
                return;
            }
            if(!Active&&!_settling)return;
            try
            {
                if(!SameLink){Teardown();return;}
                if(Active)_session.AdminWorkbench.RefreshCapabilities();
                if(_request!=Guid.Empty)
                {
                    if(InputReady&&Input.GetKeyDown(KeyCode.Home))Stop("Character flight disabled.");
                    // Read the exact server receipt first. A denial may itself
                    // retire the cached capabilities; it is still proof that
                    // this new operation never installed a lease.
                    if(!_session.AdminWorkbench.TryTake(_request,out var reply,out bool receivedFromServer))
                    {
                        if(Time.realtimeSinceStartup>=_replyUntil)
                        {_request=Guid.Empty;_beforeApply=null;_coop.NotifyAdminObservation("Flight authorization changed.");}
                        return;
                    }
                    _request=Guid.Empty;
                    var attempt=_beforeApply;
                    if(RollbackRejectedApply(reply,receivedFromServer))
                    {_coop.NotifyAdminObservation(reply.Message);return;}
                    if(attempt==null||!attempt.TryApplied(reply,receivedFromServer,_token,_action,out bool startNative))
                    {_coop.NotifyAdminObservation(reply.Message);return;}
                    if(!startNative)
                    {
                        // The server installed this exact grant, but the
                        // pilot canceled before receiving it. Do not capture
                        // or detach. Settle the actual ordinary body as-is.
                        _nextGround=0;_stopFrame=Time.frameCount;
                        return;
                    }
                    if(!Authorized||!NativeContext){_coop.NotifyAdminObservation("Flight authorization changed.");return;}
                    if(!CaptureAndDetach()){_coop.NotifyAdminObservation("Native character is changing; retry when ready.");return;}
                    _flying=true;_settling=false;
                }
                if(!_flying)return;
                if(!Authorized||!NativeContext||!SameBody||!DetachedFrame||!_body.enabled)
                {Stop("Character flight ended: session or native movement changed.");return;}
                if(InputReady&&Input.GetKeyDown(KeyCode.Home)){Stop("Character flight disabled.");return;}
                if(!InputReady)return;
                if(WheelSpeedActive)
                {
                    float scroll=Input.mouseScrollDelta.y;
                    if(scroll!=0f)SpeedMultiplier=AdminObservationBounds.StepSpeedMultiplier(SpeedMultiplier,scroll);
                }
                float baseSpeed=Input.GetKey(KeyCode.LeftShift)?(Input.GetKey(KeyCode.LeftAlt)?30f:15f):6f;
                float speed=WheelSpeedEnabled?AdminObservationBounds.ComputeFreeMoveSpeed(baseSpeed,SpeedMultiplier,false):baseSpeed;
                Vector3 forward=Vector3.ProjectOnPlane(_body.transform.forward,Vector3.up).normalized;
                Vector3 right=Vector3.Cross(Vector3.up,forward);
                Vector3 direction=forward*(Key(KeyCode.W)-Key(KeyCode.S))+right*(Key(KeyCode.D)-Key(KeyCode.A))+
                    Vector3.up*(Key(KeyCode.Space)-Key(KeyCode.LeftControl));
                var step=Vector3.ClampMagnitude(direction,1)*speed*Mathf.Clamp(Time.unscaledDeltaTime,0f,.075f);
                if(_noclip)
                {
                    _body.transform.position+=step;
                    if(!CoordSpace.ShiftingThisFrame&&ClearAt(_body.transform.position)){_lastClearReal=CoordSpace.LocalToReal(_body.transform.position);_hasClear=true;}
                }
                else _body.Move(step);
            }
            catch(Exception e){Plugin.Logger?.LogWarning("[Character flight] "+e.Message);Stop("Character flight ended: native movement changed.");}
        }
        private bool RollbackRejectedApply(AdminWorkbenchReply reply,bool receivedFromServer)
        {
            var attempt=_beforeApply;_beforeApply=null;
            if(attempt==null||!attempt.TryRejected(reply,receivedFromServer,_token,_action,out var old))return false;
            Clear();
            _usedSession=old.UsedSession;_usedJoin=old.UsedJoin;
            if(old.SettlingSession!=null)
            {
                _session=old.SettlingSession;_token=old.SettlingToken;_join=old.Join;_world=old.World;_epoch=old.Epoch;
                _action=old.Action;_noclip=old.Noclip;_recalled=old.Recalled;_settling=true;
            }
            return true;
        }
        private static int Key(KeyCode k)=>Input.GetKey(k)?1:0;
        private bool ClearAt(Vector3 root)
        {
            if(_body==null)return false;
            var t=_body.transform;var scale=t.lossyScale;
            float fullRadius=_body.radius*Mathf.Max(scale.x,scale.z);
            float radius=Mathf.Max(.035f,fullRadius-Mathf.Clamp(_body.skinWidth*.55f,.015f,.055f));
            var center=root+t.TransformVector(_body.center);
            var axis=t.up*Mathf.Max(0,_body.height*scale.y*.5f-fullRadius);
            int n=Physics.OverlapCapsuleNonAlloc(center-axis,center+axis,radius,_overlaps,
                Physics.DefaultRaycastLayers&~(1<<4),QueryTriggerInteraction.Ignore);
            if(n>=_overlaps.Length)return false;
            for(int i=0;i<n;i++)
            {
                var c=_overlaps[i];
                if(c!=null&&c!=_body&&!c.transform.IsChildOf(t)&&
                    (_embark==null||!c.transform.IsChildOf(_embark.transform))&&
                    (_embark?.playerObserver==null||!c.transform.IsChildOf(_embark.playerObserver)))return false;
            }
            return true;
        }
        private bool TryNearbyClear(out Vector3 chosen)
        {
            chosen=default;if(_body==null)return false;
            Vector3 pos=_body.transform.position;
            for(float d=.25f;d<=8f;d*=2)
                foreach(var dir in new[]{Vector3.up,Vector3.right,Vector3.left,Vector3.forward,Vector3.back,Vector3.down})
                {
                    var candidate=pos+dir*d;
                    if(!ClearAt(candidate))continue;
                    chosen=candidate;return true;
                }
            return false;
        }
        private void ApplyClearPoint(Vector3 safe)
        {
            _body.transform.position=safe;
            if(DetachedFrame)_embark.playerObserver.position=safe;
            Physics.SyncTransforms();
        }
        private bool ReleaseCollision()
        {
            if(_body==null){_collision.TryRestore(out _);return true;}
            if(_noclip&&_flying&&_body==Refs.charController&&CoordSpace.Ready&&!ClearAt(_body.transform.position))
            {
                // Noclip may end inside solid geometry. Prefer the actual chosen
                // point, then the closest clear capsule; never snap to departure.
                bool found=TryNearbyClear(out var safe);
                if(!found&&_hasClear)
                {
                    safe=CoordSpace.RealToLocal(_lastClearReal);
                    found=AdminBodyRecoveryGate.NearbyFreeCollisionCorrection((safe-_body.transform.position).sqrMagnitude)&&ClearAt(safe);
                }
                if(!found)return false;
                ApplyClearPoint(safe);
            }
            if(_collision.TryRestore(out bool original))_body.detectCollisions=original;
            return true;
        }
        internal void Stop(string reason)
        {
            if(_request!=Guid.Empty)
            {
                // Stop is local intent, not proof the in-flight Apply was
                // rejected. Keep its exact receipt and prior landing token.
                _beforeApply?.RequestCancel();
                if(!string.IsNullOrEmpty(reason))_coop.NotifyAdminObservation(reason);
                return;
            }
            _beforeApply=null;
            if(_flying)
            {
                bool collisionReleased=false;
                try{collisionReleased=ReleaseCollision();}catch(Exception e){Plugin.Logger?.LogWarning("[Character flight] Collision restore: "+e.Message);}
                if(!collisionReleased)
                {
                    // Stay in control if the administrator can still move out.
                    // On revocation/disconnect we cannot keep noclip; hold only
                    // this body until cold reconstruction actually removes it.
                    if(Authorized&&NativeContext&&SameBody)
                    {_coop.NotifyAdminObservation("Move clear of solid geometry before disabling noclip.");return;}
                    HoldBlockedScene();
                    return;
                }
                if(_motor!=null){_motor.Stop();AdminBodyNative.ResetClimbMomentum(_climb,_motor);}
                _flying=false;
                SpeedMultiplier=AdminObservationBounds.MinSpeedMultiplier;
                _settling=SameLink;
                _nextGround=0;_stopFrame=Time.frameCount;
                _coop.Players?.ForgetLocalBoatForAdminFlight();
            }
            if(!string.IsNullOrEmpty(reason))_coop.NotifyAdminObservation(reason);
        }

        // Send a witness for exactly the ordinary pose just emitted, without
        // rewriting that pose or blocking the gameplay lanes. While descending
        // naturally after Home, keep the last safe support until native touchdown.
        internal void ObservePose(DedicatedClientSession s,PlayerStateMsg p,uint sentSequence)
        {
            if(_flying||!_settling||!SameLink||!ReferenceEquals(s,_session)||_token==Guid.Empty||Time.frameCount<=_stopFrame||
                _request!=Guid.Empty||sentSequence==0||Time.realtimeSinceStartup<_nextGround||Refs.charController==null)return;
            var cc=Refs.charController;
            if(!NativeGuestLanding(cc,p.Frame))return;
            _nextGround=Time.realtimeSinceStartup+.25f;
            _session.SendWorkbenchEnvelope(AdminFreeBodyFlightWire.Support(_token,(uint)s.SessionId,_epoch,sentSequence,
                p.Frame==CoordFrame.Boat?p.BoatIndex:(ushort)0,!_flying));
        }
        internal byte[] GuestDepartureProof()
        {
            // Optional positive ground evidence only for newcomer spawn safety.
            // No ground evidence does not deny flight or change the actor.
            var cc=Refs.charController;var observer=Refs.observerMirror?.transform;
            if(cc==null||observer==null||!CoordSpace.Ready)return Array.Empty<byte>();
            var frame=LocalEmbark.TryGetFrame(out _,out _)?CoordFrame.Boat:CoordFrame.World;
            if(!NativeGuestLanding(cc,frame,allowWater:false))return Array.Empty<byte>();
            return AdminBodyFlightWire.Point(CoordSpace.LocalToReal(observer.position));
        }
        private bool NativeGuestLanding(CharacterController cc,CoordFrame frame,bool allowWater=true)
        {
            if(cc==null||!cc.enabled)return false;
            if(frame==CoordFrame.Boat)return cc.isGrounded&&LocalEmbark.TryGetFrame(out _,out _);
            // The native deck probe may still be catching up after detached
            // flight. Never classify a moving deck as a static world shore.
            if(GameState.currentBoat!=null||LocalEmbark.TryGetFrame(out _,out _))return false;
            if(!cc.isGrounded)
                return allowWater&&(PlayerSwimming.swimming||PlayerSwimming.observerSwimming||PlayerSwimming.inShallowWater);
            var t=cc.transform;var center=t.TransformPoint(cc.center);
            var foot=center-t.up*cc.height*t.lossyScale.y*.5f;
            int n=Physics.RaycastNonAlloc(foot+Vector3.up*.5f,Vector3.down,_landingHits,.9f,
                Physics.DefaultRaycastLayers&~(1<<4),QueryTriggerInteraction.Ignore);
            if(n>=_landingHits.Length)return false;
            Collider ground=null;float best=float.MaxValue;
            for(int i=0;i<n;i++)
            {
                var hit=_landingHits[i];var c=hit.collider;
                if(c==null||c==cc||c.transform.IsChildOf(t)||hit.distance>=best)continue;
                best=hit.distance;ground=c;
            }
            return ground!=null&&ground.attachedRigidbody==null&&ground.GetComponentInParent<BoatMooringRopes>()==null&&
                ground.GetComponentInParent<SaveablePrefab>()==null;
        }
        internal void ConfirmControl(DedicatedClientSession s,WorldAdminEnvelopeMsg m)
        {
            if(_settling&&SameLink&&ReferenceEquals(s,_session)&&m.SubType==AdminBodyFlightWire.Released&&
                AdminBodyFlightWire.IsRelease(m.Payload,_token,(uint)s.SessionId,_epoch))Clear();
        }
        internal void Recall(DedicatedClientSession s,Guid id)
        {
            if(ReferenceEquals(s,_session)&&id==_token)
            {_recalled=true;Stop("Administrator flight permission changed.");}
        }
        private void HoldBlockedScene()
        {
            if(_blockedScene)return;
            _blockedScene=true;
            _heldMotor=_motor!=null&&_motor.enabled;_heldClimb=_climb!=null&&_climb.enabled;_heldSwim=_swim!=null&&_swim.enabled;
            if(_heldMotor)_motor.enabled=false;if(_heldClimb)_climb.enabled=false;if(_heldSwim)_swim.enabled=false;
            _coop.ArmBodySceneDiscard();
        }
        private void RestoreHeldMovers()
        {
            if(_collision.TryRestore(out bool original)&&_body!=null)_body.detectCollisions=original;
            if(_heldMotor&&_motor!=null)_motor.enabled=true;if(_heldClimb&&_climb!=null)_climb.enabled=true;if(_heldSwim&&_swim!=null)_swim.enabled=true;
            _heldMotor=_heldClimb=_heldSwim=false;
        }
        internal bool PrepareReconnect()
        {
            Teardown();return !_blockedScene;
        }
        internal void Teardown()
        {
            if(_blockedScene)return;
            if(_flying)
            {
                bool released=false;try{released=ReleaseCollision();}catch(Exception){}
                if(!released){HoldBlockedScene();return;}
                if(_motor!=null)AdminBodyNative.ResetClimbMomentum(_climb,_motor);
            }
            Clear(); // used session/ticket survive an ordinary relocation in this link
        }
        private void Clear()
        {
            _request=_token=Guid.Empty;_beforeApply=null;_flying=_settling=_noclip=_hasClear=_blockedScene=_exitRequested=_recalled=false;
            SpeedMultiplier=AdminObservationBounds.MinSpeedMultiplier;
            _body=null;_motor=null;_climb=null;_swim=null;_embark=null;_session=null;_action=null;
        }
        internal void Draw()
        {
            if(!_flying)return;
            string wheel=WheelSpeedEnabled?" | Wheel speed ("+AdminObservationBounds.FormatSpeedMultiplier(SpeedMultiplier)+")":"";
            GUI.Label(new Rect(16,54,Mathf.Min(Screen.width-32,760),38),"Character flight | "+(_noclip?"NOCLIP":"collisions on")+" | WASD, Space/Ctrl, Shift"+wheel+" | Home: stop");
        }
    }
}
