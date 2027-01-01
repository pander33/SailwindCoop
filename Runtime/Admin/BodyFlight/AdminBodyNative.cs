using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal static class AdminBodyNative
    {
        internal static bool Ready { get; private set; }
        internal static void Install(Harmony h)
        {
            var hooks=new PatchHookCatalog();
            hooks.Install(typeof(OVRPlayerController),"UpdateController",Type.EmptyTypes,m=>h.Patch(m,
                prefix:new HarmonyMethod(typeof(AdminBodyNative),nameof(RunNativeController))));
            hooks.Install(typeof(PlayerClimb),"Update",Type.EmptyTypes,m=>h.Patch(m,
                prefix:new HarmonyMethod(typeof(AdminBodyNative),nameof(RunNativeClimb))));
            hooks.Install(typeof(PlayerSwimming),"LateUpdate",Type.EmptyTypes,m=>h.Patch(m,
                prefix:new HarmonyMethod(typeof(AdminBodyNative),nameof(RunNativeSwim)),
                transpiler:new HarmonyMethod(typeof(AdminBodyNative),nameof(GuardSwimMovement))));
            foreach(string name in new[]{"ObserverTriggerEnter","OnTriggerEnter"})
                hooks.Install(typeof(PlayerEmbarkerNew),name,new[]{typeof(Collider)},m=>h.Patch(m,
                    prefix:new HarmonyMethod(typeof(AdminBodyNative),nameof(RunNativeEmbark))));
            hooks.Install(typeof(GameInput),"GetScrollAxis",Type.EmptyTypes,m=>h.Patch(m,
                prefix:new HarmonyMethod(typeof(AdminBodyNative),nameof(RunNativeScroll))));
            Ready=hooks.Installed==hooks.Total&&BoatField!=null&&Embarked!=null&&SmallCol!=null&&FrameDelay!=null&&
                ClimbBody?.FieldType==typeof(CharacterController)&&SwimBody?.FieldType==typeof(CharacterController)&&
                ClimbMotor?.FieldType==typeof(OVRPlayerController)&&FallMomentum?.FieldType==typeof(float)&&
                Jumping?.FieldType==typeof(bool)&&JumpDuration?.FieldType==typeof(float);
            if(!Ready)throw new InvalidOperationException(hooks.Detail);
        }
        private static readonly System.Reflection.FieldInfo ClimbBody=AccessTools.Field(typeof(PlayerClimb),"controller");
        private static readonly System.Reflection.FieldInfo ClimbMotor=AccessTools.Field(typeof(PlayerClimb),"ovrController");
        private static readonly System.Reflection.FieldInfo FallMomentum=AccessTools.Field(typeof(PlayerClimb),"fallMomentum");
        private static readonly System.Reflection.FieldInfo Jumping=AccessTools.Field(typeof(PlayerClimb),"jumping");
        private static readonly System.Reflection.FieldInfo JumpDuration=AccessTools.Field(typeof(PlayerClimb),"jumpDuration");
        private static readonly System.Reflection.FieldInfo SwimBody=AccessTools.Field(typeof(PlayerSwimming),"charController");
        internal static bool OwnClimb(PlayerClimb climb,CharacterController cc,OVRPlayerController motor)=>
            climb!=null&&cc!=null&&motor!=null&&ClimbBody.GetValue(climb) as CharacterController==cc&&ClimbMotor.GetValue(climb) as OVRPlayerController==motor;
        internal static bool OwnSwim(PlayerSwimming swim,CharacterController cc)=>
            swim!=null&&cc!=null&&SwimBody.GetValue(swim) as CharacterController==cc;
        internal static bool SettledClimb(PlayerClimb climb)=>climb!=null&&Jumping.GetValue(climb) is false&&
            FallMomentum.GetValue(climb) is float momentum&&Mathf.Abs(momentum)<.05f;
        internal static void ResetClimbMomentum(PlayerClimb climb,OVRPlayerController motor)
        {
            if(climb==null||motor==null)return;
            FallMomentum.SetValue(climb,0f);Jumping.SetValue(climb,false);JumpDuration.SetValue(climb,0f);motor.jumping=false;
        }
        // Native PlayerClimb.Update otherwise applies a *second* gravity/jump Move
        // after OVR.UpdateController is suppressed. All other climb work is own
        // locomotion tuning, except the camera mirror which must remain live.
        private static bool RunNativeClimb(PlayerClimb __instance,CharacterController ___controller)
        {
            if(CoopBehaviour.Instance?.BodySecondaryMovementLeased(___controller)!=true)return true;
            if(__instance.camRotMirror!=null&&Refs.ovrCameraRig!=null)
            {
                __instance.camRotMirror.localPosition=Refs.ovrCameraRig.localPosition;
                __instance.camRotMirror.localRotation=Refs.ovrCameraRig.localRotation;
            }
            return false;
        }
        // Dry-shore flight leases must not simultaneously run the native swimmer's
        // buoyancy/dive/jump Moves. It resumes untouched on a proven dry landing.
        private static bool RunNativeSwim(CharacterController ___charController)=>
            CoopBehaviour.Instance?.FreeBodySecondaryMovementLeased(___charController)==true||
            CoopBehaviour.Instance?.BodySecondaryMovementLeased(___charController)!=true;

        // Leave the native swimmer's state, water tests and camera updates
        // live in unrestricted flight. Suppress only its own Move calls.
        private static IEnumerable<CodeInstruction> GuardSwimMovement(IEnumerable<CodeInstruction> codes)
        {
            var move=AccessTools.Method(typeof(CharacterController),"Move",new[]{typeof(Vector3)});
            var wrapper=AccessTools.Method(typeof(AdminBodyNative),nameof(MoveSwimmer));
            int replaced=0;
            foreach(var instruction in codes)
            {
                if(instruction.Calls(move))
                {instruction.opcode=OpCodes.Call;instruction.operand=wrapper;replaced++;}
                yield return instruction;
            }
            if(replaced==0)throw new InvalidOperationException("Native swimmer movement signature changed.");
        }
        private static CollisionFlags MoveSwimmer(CharacterController c,Vector3 movement)=>
            CoopBehaviour.Instance?.FreeBodySecondaryMovementLeased(c)==true?CollisionFlags.None:c.Move(movement);

        private static readonly System.Reflection.MethodInfo Disembark=AccessTools.Method(typeof(PlayerEmbarkerNew),"PlayerDisembark",Type.EmptyTypes);
        internal static bool DetachForFreeFlight(PlayerEmbarkerNew embark,CharacterController body)
        {
            if(embark==null||body==null||embark.playerController!=body.transform||embark.playerObserver==null||
                embark.shiftingWorld==null||Disembark==null)return false;
            var observer=embark.playerObserver;
            var realPosition=observer.position;var realRotation=observer.rotation;
            bool needDetach=GameState.currentBoat!=null||body.transform.parent!=embark.shiftingWorld||
                observer.parent!=embark.shiftingWorld||Embarked.GetValue(embark) is true;
            if(needDetach)
            {
                if(GameState.currentBoat!=null||Embarked.GetValue(embark) is true)
                    Disembark.Invoke(embark,null);
                PlayerEmbarkGuard.SyncAfterScriptedDisembark(embark,clearCurrentBoat:true);
                if(GameState.currentBoat!=null||body.transform.parent!=embark.shiftingWorld||observer.parent!=embark.shiftingWorld)return false;
                bool enabled=body.enabled;body.enabled=false;
                try
                {
                    body.transform.SetPositionAndRotation(realPosition,realRotation);
                    observer.SetPositionAndRotation(realPosition,realRotation);
                    Physics.SyncTransforms();
                }
                finally{body.enabled=enabled;}
            }
            else PlayerEmbarkGuard.SyncAfterScriptedDisembark(embark,clearCurrentBoat:BoatShadow(embark)!=null);
            if(GameState.currentBoat!=null||body.transform.parent!=embark.shiftingWorld||observer.parent!=embark.shiftingWorld)return false;
            FrameDelay.SetValue(embark,0);
            return true;
        }
        private static readonly System.Reflection.FieldInfo BoatField=AccessTools.Field(typeof(PlayerEmbarkerNew),"currentBoat");
        private static readonly System.Reflection.FieldInfo Embarked=AccessTools.Field(typeof(PlayerEmbarkerNew),"embarked");
        private static readonly System.Reflection.FieldInfo SmallCol=AccessTools.Field(typeof(PlayerEmbarkerNew),"currentSmallCol");
        private static readonly System.Reflection.FieldInfo FrameDelay=AccessTools.Field(typeof(PlayerEmbarkerNew),"frameDelay");
        internal static object BoatShadow(PlayerEmbarkerNew e)=>BoatField.GetValue(e);
        // Native PlayerDisembark leaves the former EmbarkBoat on the separate
        // embarker probe. Only the exact retained reference, after settlement
        // and with both actual player frames on shore, can be a passive shadow.
        internal static bool IsClearShore(PlayerEmbarkerNew e,object shadow)=>e!=null&&Ready&&Embarked.GetValue(e) is bool embarked&&
            FrameDelay.GetValue(e) is int delay&&AdminBodyRecoveryGate.PassiveShoreFrame(shadow,BoatShadow(e),embarked,
                SmallCol.GetValue(e) as Collider !=null,delay);
        private static bool RunNativeEmbark(PlayerEmbarkerNew __instance)=>CoopBehaviour.Instance?.BodyEmbarkLeased(__instance)!=true;
        // Only this avatar's locomotion is owned. Desktop MouseLook, cameras, clocks and the
        // world's gravity/colliders are untouched. Collision-on uses CharacterController.Move.
        private static bool RunNativeController(OVRPlayerController __instance) =>
            CoopBehaviour.Instance?.BodyMovementLeased(__instance)!=true;
        private static bool RunNativeScroll(ref float __result)
        {
            if(CoopBehaviour.Instance?.AdminFreeBodyWheelSpeedActive!=true)return true;
            __result=0f;return false;
        }
    }

    internal sealed class AdminBodyShoreAnchor
    {
        internal CharacterController Body;
        internal OVRPlayerController Motor;
        internal PlayerClimb Climb;
        internal PlayerSwimming Swim;
        internal Collider Floor;
        internal PlayerEmbarkerNew Embark;
        private PlayerEmbarkerNewObserverCol _observerProbe;
        private Collider _observerTrigger;
        private Transform _observer,_shoreFrame;
        private object _embarkShadow;
        internal Vector3 RootReal, FloorLocal;
        internal Quaternion Rotation;
        internal int Scene;
        private UnityEngine.SceneManagement.Scene _playScene, _bodyScene;
        private OVRPlayerController _heldMotor;
        private PlayerClimb _heldClimb;
        private PlayerSwimming _heldSwim;
        internal bool MoversEnabled=>Climb!=null&&Climb.enabled&&Swim!=null&&Swim.enabled;
        internal bool OldBodyGone => Body==null || !_bodyScene.IsValid() || !_bodyScene.isLoaded || !_playScene.IsValid() || !_playScene.isLoaded;
        internal void HoldNativeMotor()
        {
            if(OldBodyGone)return;
            if(Motor==null&&Refs.ovrController!=null&&Refs.ovrController.transform==Body.transform)Motor=Refs.ovrController;
            if(Motor!=null&&Motor.enabled){Motor.enabled=false;_heldMotor=Motor;}
            // On a blocked return even plugin destruction/unpatch must not allow
            // native secondary gravity or swim movement back into the old avatar.
            var climb=Climb!=null?Climb:Body.GetComponent<PlayerClimb>();
            if(!AdminBodyNative.OwnClimb(climb,Body,Motor))
                foreach(var c in UnityEngine.Object.FindObjectsOfType<PlayerClimb>())
                    if(AdminBodyNative.OwnClimb(c,Body,Motor)){climb=c;break;}
            if(AdminBodyNative.OwnClimb(climb,Body,Motor)&&climb.enabled){climb.enabled=false;_heldClimb=climb;}
            var swim=Swim;
            if(!AdminBodyNative.OwnSwim(swim,Body))
                foreach(var s in UnityEngine.Object.FindObjectsOfType<PlayerSwimming>())
                    if(AdminBodyNative.OwnSwim(s,Body)){swim=s;break;}
            if(AdminBodyNative.OwnSwim(swim,Body)&&swim.enabled){swim.enabled=false;_heldSwim=swim;}
        }
        internal void ReleaseHeldMotor()
        {
            if(_heldMotor!=null&&!_heldMotor.enabled)_heldMotor.enabled=true;
            if(_heldClimb!=null&&!_heldClimb.enabled)_heldClimb.enabled=true;
            if(_heldSwim!=null&&!_heldSwim.enabled)_heldSwim.enabled=true;
            _heldMotor=null;_heldClimb=null;_heldSwim=null;
        }
        internal bool TryReleaseHeldMotorForDeck()
        {
            try{
                return AdminDeckReleaseGate.TryAll(
                    ()=>{if(!ReferenceEquals(_heldMotor,null)){if(_heldMotor==null)throw new InvalidOperationException("Motor disappeared.");_heldMotor.enabled=true;}},
                    ()=>{if(!ReferenceEquals(_heldClimb,null)){if(_heldClimb==null)throw new InvalidOperationException("Climb disappeared.");_heldClimb.enabled=true;}},
                    ()=>{if(!ReferenceEquals(_heldSwim,null)){if(_heldSwim==null)throw new InvalidOperationException("Swimmer disappeared.");_heldSwim.enabled=true;}});
            }finally{_heldMotor=null;_heldClimb=null;_heldSwim=null;}
        }
        private readonly Collider[] _overlap=new Collider[32];
        private readonly Collider[] _embarkOverlaps=new Collider[96];
        private readonly RaycastHit[] _hits=new RaycastHit[20];

        internal static bool Capture(out AdminBodyShoreAnchor anchor)
        {
            anchor=null;var cc=Refs.charController;var motor=Refs.ovrController;
            // PlayerClimb.Start deliberately disables incoming collider contacts. Unity's
            // CharacterController.Move still resolves scene collision with detectCollisions=false.
            if(cc==null||motor==null||!cc.enabled||!motor.enabled||!cc.isGrounded||!CoordSpace.Ready||
                GameState.currentBoat!=null||cc.transform!=motor.transform||Vector3.Angle(cc.transform.up,Vector3.up)>1||
                !InputScopePatches.CanObserveWithoutReleasingHands())return false;
            var a=new AdminBodyShoreAnchor{Body=cc,Motor=motor,Rotation=cc.transform.rotation,Scene=cc.gameObject.scene.handle};
            foreach(var climb in UnityEngine.Object.FindObjectsOfType<PlayerClimb>())
                if(AdminBodyNative.OwnClimb(climb,cc,motor)){if(a.Climb!=null)return false;a.Climb=climb;}
            foreach(var swim in UnityEngine.Object.FindObjectsOfType<PlayerSwimming>())
                if(AdminBodyNative.OwnSwim(swim,cc)){if(a.Swim!=null)return false;a.Swim=swim;}
            if(!a.MoversEnabled||!AdminBodyNative.SettledClimb(a.Climb)||PlayerSwimming.swimming||
                PlayerSwimming.observerSwimming||PlayerSwimming.inShallowWater)return false;
            a._playScene=UnityEngine.SceneManagement.SceneManager.GetActiveScene();a._bodyScene=cc.gameObject.scene;
            a.Embark=UnityEngine.Object.FindObjectOfType<PlayerEmbarkerNew>();
            if(a.Embark==null||Refs.observerMirror==null)return false;
            a._observer=a.Embark.playerObserver;a._shoreFrame=a.Embark.shiftingWorld;
            a._embarkShadow=AdminBodyNative.BoatShadow(a.Embark);
            a._observerProbe=UnityEngine.Object.FindObjectOfType<PlayerEmbarkerNewObserverCol>();
            if(a._observerProbe==null)return false;
            a._observerTrigger=a._observerProbe.GetComponent<Collider>();
            if(!a.SameShoreFrame||Vector3.Distance(cc.transform.position,a._observer.position)>.1f||
                Vector3.Distance(a._observer.position,a._observerProbe.transform.position)>.15f)return false;
            var p=cc.transform.position;
            if(!a.TrySurface(p,out var safe,out var floor)||Vector3.Distance(p,safe)>.45f)return false;
            a.RootReal=CoordSpace.LocalToReal(p);a.Floor=floor;a.FloorLocal=floor.transform.InverseTransformPoint(p);
            anchor=a;return true;
        }

        // Native embark first assigns an EmbarkBoat/walkCol, then changes GameState.currentBoat.
        // On shore BOTH controller and observer must still belong to the same original shifting world.
        internal bool SameShoreFrame=>_shoreFrame!=null&&_observer!=null&&Embark!=null&&Body!=null&&
            _observerProbe!=null&&_observerTrigger!=null&&_observerTrigger.enabled&&_observerTrigger.isTrigger&&
            _observerProbe.embarker==Embark&&_observerProbe.observer==_observer&&
            Embark.shiftingWorld==_shoreFrame&&Refs.shiftingWorld==_shoreFrame&&Refs.observerMirror!=null&&
            Refs.observerMirror.transform==_observer&&Embark.playerObserver==_observer&&Embark.playerController==Body.transform&&
            Body.transform.parent!=null&&_observer.parent!=null&&AdminBodyRecoveryGate.BothOnOriginalShore(_shoreFrame.GetInstanceID(),
                Body.transform.parent.GetInstanceID(),_observer.parent.GetInstanceID())&&GameState.currentBoat==null&&AdminBodyNative.IsClearShore(Embark,_embarkShadow);
        internal bool SameBody => SameShoreFrame && Body!=null && Motor!=null && Body==Refs.charController && Motor==Refs.ovrController &&
            Body.gameObject.scene.handle==Scene && Body.gameObject.activeInHierarchy&&
            AdminBodyNative.OwnClimb(Climb,Body,Motor)&&AdminBodyNative.OwnSwim(Swim,Body);
        internal bool Restore()
        {
            if(!SameBody||!CoordSpace.Ready)return false;
            var expected=CoordSpace.RealToLocal(RootReal);
            Vector3 candidate=Floor!=null?Floor.transform.TransformPoint(FloorLocal):expected;
            if((expected-candidate).sqrMagnitude>1f)candidate=expected;
            // Colliders may move into the old point while the operator is away. Only return
            // to a currently walkable floor with a free capsule. No blind controller enable.
            foreach(var off in Offsets)if(TrySurface(candidate+off,out var safe,out _)&&(safe-expected).sqrMagnitude<=10f)
            {
                Body.transform.SetPositionAndRotation(safe,Rotation);
                Physics.SyncTransforms(); // only our transform was edited
                AdminBodyNative.ResetClimbMomentum(Climb,Motor);
                if(Body.enabled&&Motor.enabled)Motor.Stop();
                return true;
            }
            return false;
        }
        // Deck projection rollback is narrower than LAB flight recovery. It may
        // disembark only this same captured body and restore only the original
        // positively checked floor. No neighbouring offset or new anchor.
        private bool _deckRawWitness;
        private Vector3 _deckFloorWitnessLocal,_deckFloorWitnessReal;
        private bool SameDeckRollbackIdentity(Transform attemptedWalk=null)=>!OldBodyGone&&Body!=null&&Body==Refs.charController&&
            Motor!=null&&Motor==Refs.ovrController&&Body.enabled&&Body.gameObject.activeInHierarchy&&
            (Body.gameObject.scene.handle==Scene||attemptedWalk!=null&&Body.transform.parent==attemptedWalk&&
                Body.gameObject.scene==attemptedWalk.gameObject.scene)&&UnityEngine.SceneManagement.SceneManager.GetActiveScene()==_playScene&&
            Embark!=null&&Embark.playerController==Body.transform&&Embark.playerObserver==_observer&&
            _observer!=null&&Refs.observerMirror!=null&&Refs.observerMirror.transform==_observer&&
            _shoreFrame!=null&&Embark.shiftingWorld==_shoreFrame&&Refs.shiftingWorld==_shoreFrame&&
            AdminBodyNative.OwnClimb(Climb,Body,Motor)&&AdminBodyNative.OwnSwim(Swim,Body);
        // Native CharacterController may be genuinely grounded while its
        // persisted root lies somewhat above the corrected ray floor (observed
        // 0.163/0.198/0.405m on the installed 1.0.7 game). The rollback must not
        // move that original character to a new height. Qualify BOTH the exact
        // raw capsule and the original corrected static floor; pin the latter
        // so an obstructed/moved floor cannot qualify later.
        private bool RawShoreCapsuleClear(Vector3 root)
        {
            var scale=Body.transform.lossyScale;
            if(scale.x<=0||Mathf.Abs(scale.x-scale.z)>.02f||scale.y<=0||
                Vector3.Angle(Vector3.up,Rotation*Vector3.up)>2)return false;
            float radius=Body.radius*scale.x,height=Mathf.Max(Body.height*scale.y,radius*2);
            if(radius<.05f||radius>1.5f||height<.25f||height>4f)return false;
            var center=root+Rotation*Vector3.Scale(Body.center,scale);
            var axis=Vector3.up*(height*.5f-radius);
            float inset=Mathf.Clamp(Body.skinWidth*.55f,.015f,.055f);
            int n=Physics.OverlapCapsuleNonAlloc(center-axis,center+axis,Mathf.Max(.035f,radius-inset),_overlap,
                Physics.DefaultRaycastLayers&~(1<<4),QueryTriggerInteraction.Ignore);
            if(n>=_overlap.Length)return false;
            for(int i=0;i<n;i++)if(_overlap[i]!=null&&!Self(_overlap[i]))return false;
            return NoEmbarkVolume(root,center-axis,center+axis,radius);
        }
        private bool TryDeckRawSource(Vector3 raw,bool capture)
        {
            if(!TrySurface(raw,out var corrected,out var floor,Rotation)||floor==null||floor!=Floor)return false;
            var localFloor=floor.transform.InverseTransformPoint(corrected);
            var realFloor=CoordSpace.LocalToReal(corrected);
            float drift=capture?0f:Mathf.Max((localFloor-_deckFloorWitnessLocal).sqrMagnitude,(realFloor-_deckFloorWitnessReal).sqrMagnitude);
            bool grounded=capture?Body.isGrounded:_deckRawWitness;
            if(!AdminDeckReleaseGate.RawShoreSource(grounded,floor==Floor,RawShoreCapsuleClear(raw),true,
                (corrected-raw).sqrMagnitude,drift))return false;
            if(capture){_deckRawWitness=true;_deckFloorWitnessLocal=localFloor;_deckFloorWitnessReal=realFloor;}
            return true;
        }
        internal bool CanReturnDeckSource()
        {
            if(!SameDeckRollbackIdentity()||!SameBody||!CoordSpace.Ready)return false;
            return TryDeckRawSource(CoordSpace.RealToLocal(RootReal),capture:true);
        }
        internal bool TryReturnFromDeck(Transform attemptedWalk)
        {
            if(!SameDeckRollbackIdentity(attemptedWalk)||!CoordSpace.Ready||!_deckRawWitness)return false;
            var expected=CoordSpace.RealToLocal(RootReal);
            if(!TryDeckRawSource(expected,capture:false))return false;
            if(!AdminBodyNative.DetachForFreeFlight(Embark,Body)||!AdminBodyNative.IsClearShore(Embark,null))return false;
            _embarkShadow=null; // native disembark clears the passive old shadow
            if(!SameBody)return false;
            Body.transform.SetPositionAndRotation(expected,Rotation);
            _observer.SetPositionAndRotation(expected,Rotation);
            Embark.transform.SetPositionAndRotation(expected,Rotation);
            AdminBodyNative.ResetClimbMomentum(Climb,Motor);
            Physics.SyncTransforms();
            return SameBody;
        }
        internal bool ReturnedFromDeck()
        {
            if(!SameDeckRollbackIdentity()||!SameBody||!CoordSpace.Ready||_observerProbe==null||!_deckRawWitness)return false;
            var actual=Body.transform.position;var expected=CoordSpace.RealToLocal(RootReal);
            return AdminDeckReleaseGate.ExactSource((actual-expected).sqrMagnitude,true)&&
                (_observer.position-actual).sqrMagnitude<=.01f&&(_observerProbe.transform.position-actual).sqrMagnitude<=.0225f&&
                Quaternion.Angle(Body.transform.rotation,Rotation)<=5f&&Quaternion.Angle(_observer.rotation,Rotation)<=5f&&
                TryDeckRawSource(actual,capture:false);
        }


        // Only a committed surveyed player+ship shore arrival calls this
        // positive native floor witness while its exact movers remain held.
        // CharacterController.Move (not an unchecked transform snap) sets an
        // actual below collision; a later fixed frame must still prove support.
        internal static bool TrySettleMovedShore(CharacterController cc,OVRPlayerController motor,PlayerClimb climb,
            PlayerSwimming swim,Transform expectedObserver,Vector3 expectedReal,out AdminBodyShoreAnchor proof)
        {
            proof=null;
            if(cc==null||motor==null||cc!=Refs.charController||motor!=Refs.ovrController||cc.transform!=motor.transform||
                !cc.enabled||!CoordSpace.Ready||GameState.currentBoat!=null||expectedObserver==null||
                !AdminBodyNative.OwnClimb(climb,cc,motor)||!AdminBodyNative.OwnSwim(swim,cc))return false;
            var a=new AdminBodyShoreAnchor{Body=cc,Motor=motor,Climb=climb,Swim=swim,
                Rotation=cc.transform.rotation,Scene=cc.gameObject.scene.handle,_playScene=UnityEngine.SceneManagement.SceneManager.GetActiveScene(),
                _bodyScene=cc.gameObject.scene,Embark=UnityEngine.Object.FindObjectOfType<PlayerEmbarkerNew>()};
            if(a.Embark==null||a.Embark.playerObserver!=expectedObserver||Refs.observerMirror==null)return false;
            a._observer=expectedObserver;a._shoreFrame=a.Embark.shiftingWorld;a._embarkShadow=AdminBodyNative.BoatShadow(a.Embark);
            a._observerProbe=UnityEngine.Object.FindObjectOfType<PlayerEmbarkerNewObserverCol>();
            if(a._observerProbe==null)return false;a._observerTrigger=a._observerProbe.GetComponent<Collider>();
            var root=cc.transform.position;
            if(!a.SameBody||!a.SameShoreFrame||!a.RawShoreCapsuleClear(root)||
                (CoordSpace.LocalToReal(root)-expectedReal).sqrMagnitude>4f||
                !a.TrySurface(root,out var safe,out var floor)||floor==null||
                safe.y>root.y+.04f||root.y-safe.y>.65f)return false;
            var flags=cc.Move(Vector3.down*Mathf.Clamp(root.y-safe.y+.08f,.08f,.73f));
            Physics.SyncTransforms();
            if((flags&CollisionFlags.Below)==0||!cc.isGrounded)return false;
            a.Floor=floor;a.RootReal=CoordSpace.LocalToReal(cc.transform.position);a.FloorLocal=floor.transform.InverseTransformPoint(cc.transform.position);
            proof=a;return true;
        }

        internal bool MovedShoreStillGrounded(Vector3 expectedReal)
        {
            if(!SameBody||!Body.enabled||!Body.isGrounded||!SameShoreFrame||Floor==null||
                !CoordSpace.Ready||PlayerSwimming.swimming||PlayerSwimming.observerSwimming||PlayerSwimming.inShallowWater)return false;
            Vector3 root=Body.transform.position;
            return (CoordSpace.LocalToReal(root)-expectedReal).sqrMagnitude<=4f&&
                (_observer.position-root).sqrMagnitude<=.04f&&RawShoreCapsuleClear(root)&&
                TrySurface(root,out var corrected,out var floor)&&floor==Floor&&(root-corrected).sqrMagnitude<=.45f*.45f;
        }
        // Reuse the native dry-shore recovery geometry for a separate, bounded
        // direct-player teleport. Neither this probe nor the search moves a body.
        internal bool TryDirectTeleportCandidate(Vector3 targetReal,Vector3 offset,out Vector3 result)
        {
            result=default;
            if(!SameBody||!CoordSpace.Ready||!TrySurface(CoordSpace.RealToLocal(targetReal)+offset,out var safe,out _))return false;
            Vector3 real=CoordSpace.LocalToReal(safe);
            if(!Net.AdminPlayerTeleportWire.Bounded(targetReal,real))return false;
            result=real;return true;
        }
        internal bool IsDirectTeleportLandingCurrent(Vector3 candidate)
        {
            return !OldBodyGone&&SameBody&&Body.enabled&&UnityEngine.SceneManagement.SceneManager.GetActiveScene()==_playScene&&
                CoordSpace.Ready&&(CoordSpace.LocalToReal(Body.transform.position)-candidate).sqrMagnitude<=.01f&&
                TryDirectTeleportFloor(candidate,out _);
        }
        internal bool TryDirectTeleportFloor(Vector3 candidate,out float floorY)
        {
            floorY=0;if(!SameBody||!CoordSpace.Ready)return false;
            Vector3 requested=CoordSpace.RealToLocal(candidate);
            if(!TrySurface(requested,out var safe,out _)||(safe-requested).sqrMagnitude>.01f)return false;
            var t=Body.transform;Vector3 scale=t.lossyScale;
            float radius=Body.radius*scale.x,height=Mathf.Max(Body.height*scale.y,radius*2);
            floorY=(safe+t.TransformVector(Body.center)-Vector3.up*(height*.5f)).y;
            return !float.IsNaN(floorY)&&!float.IsInfinity(floorY);
        }
        internal bool TryPlaceDirectTeleport(Vector3 candidate)
        {
            if(!TryDirectTeleportFloor(candidate,out _))return false;
            Body.transform.SetPositionAndRotation(CoordSpace.RealToLocal(candidate),Rotation);
            Physics.SyncTransforms();
            AdminBodyNative.ResetClimbMomentum(Climb,Motor);
            return SameBody&&(CoordSpace.LocalToReal(Body.transform.position)-candidate).sqrMagnitude<=.01f;
        }

        private static readonly Vector3[] Offsets={Vector3.zero,Vector3.right*.8f,Vector3.left*.8f,Vector3.forward*.8f,
            Vector3.back*.8f,Vector3.right*1.6f,Vector3.left*1.6f,Vector3.forward*1.6f,Vector3.back*1.6f,
            new Vector3(1,0,1),new Vector3(-1,0,1),new Vector3(1,0,-1),new Vector3(-1,0,-1)};
        private bool TrySurface(Vector3 root,out Vector3 safe,out Collider floor,Quaternion? capturedRotation=null)
        {
            safe=default;floor=null;var t=Body.transform;
            Vector3 scale=t.lossyScale;
            if(scale.x<=0||Mathf.Abs(scale.x-scale.z)>.02f||scale.y<=0||Vector3.Angle(Vector3.up,capturedRotation.HasValue?capturedRotation.Value*Vector3.up:t.up)>2)return false;
            float radius=Body.radius*scale.x,height=Mathf.Max(Body.height*scale.y,radius*2);
            if(radius<.05f||height<.25f||radius>1.5f||height>4)return false;
            Vector3 centerOffset=capturedRotation.HasValue?capturedRotation.Value*Vector3.Scale(Body.center,scale):t.TransformVector(Body.center);
            Vector3 basePoint=root+centerOffset-Vector3.up*(height*.5f);
            int mask=Physics.DefaultRaycastLayers & ~(1<<4); // no water
            int n=Physics.RaycastNonAlloc(basePoint+Vector3.up*.7f,Vector3.down,_hits,1.35f,mask,QueryTriggerInteraction.Ignore);
            if(n>=_hits.Length)return false;
            float near=float.MaxValue;RaycastHit hit=default;
            for(int i=0;i<n;i++)
            {
                var h=_hits[i]; if(h.collider==null||Self(h.collider)||h.distance>=near)continue;
                hit=h;near=h.distance;
            }
            if(near==float.MaxValue||hit.collider.attachedRigidbody!=null||hit.normal.y<.85f||
                hit.collider.GetComponentInParent<BoatMooringRopes>()!=null||hit.collider.GetComponentInParent<SaveablePrefab>()!=null)return false;
            float inset=Mathf.Clamp(Body.skinWidth*.55f,.015f,.055f);
            safe=root+Vector3.up*(hit.point.y-basePoint.y+.025f);
            var center=safe+centerOffset;
            Vector3 axis=Vector3.up*(height*.5f-radius);
            n=Physics.OverlapCapsuleNonAlloc(center-axis,center+axis,Mathf.Max(.035f,radius-inset),_overlap,mask,QueryTriggerInteraction.Ignore);
            if(n>=_overlap.Length)return false;
            for(int i=0;i<n;i++)if(_overlap[i]!=null&&!Self(_overlap[i]))return false;
            // A proposed grounding correction must not conceal overlap at the
            // actual departure point. Both the raw root and safe root are probed.
            Vector3 rawCenter=root+centerOffset;
            if(!NoEmbarkVolume(root,rawCenter-axis,rawCenter+axis,radius)||
                (safe-root).sqrMagnitude>.0001f&&!NoEmbarkVolume(safe,center-axis,center+axis,radius))return false;
            floor=hit.collider;return true;
        }
        // Native embark triggers are on layer 2 (ignored by DefaultRaycastLayers).
        // Query all layers and include the actual observer footprint, conservatively
        // enlarged for the observer trigger shell. This query is entry/landing only.
        private bool NoEmbarkVolume(Vector3 root,Vector3 bottom,Vector3 top,float radius)
        {
            int n=Physics.OverlapCapsuleNonAlloc(bottom-Vector3.up*.15f,top+Vector3.up*.15f,radius+.18f,
                _embarkOverlaps,Physics.AllLayers,QueryTriggerInteraction.Collide);
            if(!NoEmbarkHits(n))return false;
            // The real native observer probe can be larger than the motor capsule,
            // can be offset, and follows the observer in LateUpdate. Use its current
            // bounding sphere about its own transform (conservative for any rotation)
            // at the proposed body/observer root, not its old airborne position.
            var bounds=_observerTrigger.bounds;
            float shell=Vector3.Distance(bounds.center,_observerProbe.transform.position)+bounds.extents.magnitude;
            if(float.IsNaN(shell)||float.IsInfinity(shell)||shell<.05f||shell>4f)return false;
            n=Physics.OverlapSphereNonAlloc(root,shell+.16f,_embarkOverlaps,Physics.AllLayers,QueryTriggerInteraction.Collide);
            return NoEmbarkHits(n);
        }
        private bool NoEmbarkHits(int n)
        {
            if(n>=_embarkOverlaps.Length)return false;
            for(int i=0;i<n;i++)
            {
                var c=_embarkOverlaps[i];
                if(c!=null&&!Self(c)&&(c.CompareTag("EmbarkCol")||c.CompareTag("EmbarkColPlayer")))return false;
            }
            return true;
        }
        private bool Self(Collider c)=>c==Body||c.transform.IsChildOf(Body.transform)||
            _observer!=null&&c.transform.IsChildOf(_observer)||Embark!=null&&c.transform.IsChildOf(Embark.transform)||
            _observerProbe!=null&&c.transform.IsChildOf(_observerProbe.transform);
    }
}
