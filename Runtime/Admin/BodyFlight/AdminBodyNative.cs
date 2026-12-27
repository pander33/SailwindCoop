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
            Ready=hooks.Installed==hooks.Total&&BoatField!=null&&Embarked!=null;
            if(!Ready)throw new InvalidOperationException(hooks.Detail);
        }
        private static readonly System.Reflection.FieldInfo BoatField=AccessTools.Field(typeof(PlayerEmbarkerNew),"currentBoat");
        private static readonly System.Reflection.FieldInfo Embarked=AccessTools.Field(typeof(PlayerEmbarkerNew),"embarked");
        internal static bool IsClearShore(PlayerEmbarkerNew e)=>e!=null&&BoatField!=null&&Embarked!=null&&BoatField.GetValue(e)==null&&Embarked.GetValue(e) is false;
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
        private Transform _observer,_shoreFrame;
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
        private readonly RaycastHit[] _hits=new RaycastHit[20];

        internal static bool Capture(out AdminBodyShoreAnchor anchor)
        {
            anchor=null;var cc=Refs.charController;var motor=Refs.ovrController;
            if(cc==null||motor==null||!cc.enabled||!motor.enabled||!cc.detectCollisions||!cc.isGrounded||!CoordSpace.Ready||
                GameState.currentBoat!=null||cc.transform!=motor.transform||Vector3.Angle(cc.transform.up,Vector3.up)>1||
                !InputScopePatches.CanObserveWithoutReleasingHands())return false;
            var a=new AdminBodyShoreAnchor{Body=cc,Motor=motor,Rotation=cc.transform.rotation,Scene=cc.gameObject.scene.handle};
            a._playScene=UnityEngine.SceneManagement.SceneManager.GetActiveScene();a._bodyScene=cc.gameObject.scene;
            a.Embark=UnityEngine.Object.FindObjectOfType<PlayerEmbarkerNew>();
            if(a.Embark==null||Refs.observerMirror==null)return false;
            a._observer=a.Embark.playerObserver;a._shoreFrame=a.Embark.shiftingWorld;
            if(!a.SameShoreFrame)return false;
            var p=cc.transform.position;
            if(!a.TrySurface(p,out var safe,out var floor)||Vector3.Distance(p,safe)>.45f)return false;
            a.RootReal=CoordSpace.LocalToReal(p);a.Floor=floor;a.FloorLocal=floor.transform.InverseTransformPoint(p);
            anchor=a;return true;
        }

        // Native embark first assigns an EmbarkBoat/walkCol, then changes GameState.currentBoat.
        // On shore BOTH controller and observer must still belong to the same original shifting world.
        internal bool SameShoreFrame=>_shoreFrame!=null&&_observer!=null&&Embark!=null&&Body!=null&&
            Embark.shiftingWorld==_shoreFrame&&Refs.shiftingWorld==_shoreFrame&&Refs.observerMirror!=null&&
            Refs.observerMirror.transform==_observer&&Embark.playerObserver==_observer&&Embark.playerController==Body.transform&&
            Body.transform.parent!=null&&_observer.parent!=null&&AdminBodyRecoveryGate.BothOnOriginalShore(_shoreFrame.GetInstanceID(),
                Body.transform.parent.GetInstanceID(),_observer.parent.GetInstanceID())&&GameState.currentBoat==null&&AdminBodyNative.IsClearShore(Embark);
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
            floor=hit.collider;return true;
        }
        private bool Self(Collider c)=>c==Body||c.transform.IsChildOf(Body.transform);
    }
}
