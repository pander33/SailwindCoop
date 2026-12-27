using System;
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
            foreach(string name in new[]{"ObserverTriggerEnter","OnTriggerEnter"})
                hooks.Install(typeof(PlayerEmbarkerNew),name,new[]{typeof(Collider)},m=>h.Patch(m,
                    prefix:new HarmonyMethod(typeof(AdminBodyNative),nameof(RunNativeEmbark))));
            Ready=hooks.Installed==hooks.Total&&BoatField!=null&&Embarked!=null&&SmallCol!=null&&FrameDelay!=null;
            if(!Ready)throw new InvalidOperationException(hooks.Detail);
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
    }

    internal sealed class AdminBodyShoreAnchor
    {
        internal CharacterController Body;
        internal OVRPlayerController Motor;
        internal Collider Floor;
        internal PlayerEmbarkerNew Embark;
        private PlayerEmbarkerNewObserverCol _observerProbe;
        private Collider _observerTrigger;
        private Transform _observer,_shoreFrame;
        private object _embarkShadow;
        internal Vector3 RootReal, FloorLocal;
        internal Quaternion Rotation;
        internal int Scene;
        private UnityEngine.SceneManagement.Scene _playScene, _bodyScene; private bool _heldMotor;
        internal bool OldBodyGone => Body==null || !_bodyScene.IsValid() || !_bodyScene.isLoaded || !_playScene.IsValid() || !_playScene.isLoaded;
        internal void HoldNativeMotor()
        {
            if(OldBodyGone)return;
            if(Motor==null&&Refs.ovrController!=null&&Refs.ovrController.transform==Body.transform)Motor=Refs.ovrController;
            if(Motor!=null&&Motor.enabled){Motor.enabled=false;_heldMotor=true;}
        }
        internal void ReleaseHeldMotor(){if(_heldMotor&&Motor!=null&&!Motor.enabled)Motor.enabled=true;_heldMotor=false;}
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
            Body.gameObject.scene.handle==Scene && Body.gameObject.activeInHierarchy;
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
                if(Body.enabled&&Motor.enabled)Motor.Stop();
                return true;
            }
            return false;
        }
        private static readonly Vector3[] Offsets={Vector3.zero,Vector3.right*.8f,Vector3.left*.8f,Vector3.forward*.8f,
            Vector3.back*.8f,Vector3.right*1.6f,Vector3.left*1.6f,Vector3.forward*1.6f,Vector3.back*1.6f,
            new Vector3(1,0,1),new Vector3(-1,0,1),new Vector3(1,0,-1),new Vector3(-1,0,-1)};
        private bool TrySurface(Vector3 root,out Vector3 safe,out Collider floor)
        {
            safe=default;floor=null;var t=Body.transform;
            Vector3 scale=t.lossyScale;
            if(scale.x<=0||Mathf.Abs(scale.x-scale.z)>.02f||scale.y<=0||Vector3.Angle(Vector3.up,t.up)>2)return false;
            float radius=Body.radius*scale.x,height=Mathf.Max(Body.height*scale.y,radius*2);
            if(radius<.05f||height<.25f||radius>1.5f||height>4)return false;
            Vector3 centerOffset=t.TransformVector(Body.center);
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
