using SailwindCoop.Runtime;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class BoatTeleport
    {
        internal bool TryAdminDeckFrame(ushort index,out Transform hull,out Transform walk)
        {
            var coop=CoopBehaviour.Instance;
            hull=ResolveBoatTransform(coop,index);walk=hull!=null?WalkCopy(hull):null;
            return !Busy&&hull!=null&&walk!=null&&hull.gameObject.activeInHierarchy&&walk.gameObject.activeInHierarchy&&
                BoatLocator.IndexOf(hull)==index&&!IsFarGhostProxy(coop,hull)&&Reflect()&&_mDisembark!=null;
        }
        // Only a proved native walk copy can be used. No generic amidships fallback,
        // per-frame registry scan, item release or free-camera transform.
        private RaycastHit[] _adminDeckHits;
        private Collider[] _adminDeckOverlaps;
        private struct DeckFloorProof
        {
            internal Collider Collider;
            internal Vector3 Point,Normal;
        }
        internal bool TryAdminDeckFloor(Transform hull,Transform walk,CharacterController cc,Vector3 proposed,out Vector3 safe)
            =>TryAdminDeckFloorWitness(hull,walk,cc,proposed,out safe,out _);
        private bool TryAdminDeckFloorWitness(Transform hull,Transform walk,CharacterController cc,Vector3 proposed,out Vector3 safe,out DeckFloorProof proof)
        {
            safe=default;proof=default;if(hull==null||walk==null||cc==null||!cc.enabled||!hull.gameObject.activeInHierarchy||
                !walk.gameObject.activeInHierarchy||!AdminPlayerTeleportWire.Finite(proposed))return false;
            Vector3 scale=cc.transform.lossyScale;
            if((scale-Vector3.one).sqrMagnitude>.0025f||(walk.lossyScale-Vector3.one).sqrMagnitude>.0025f||(hull.lossyScale-Vector3.one).sqrMagnitude>.0025f)return false;
            float radius=cc.radius,height=Mathf.Max(cc.height,radius*2);
            if(radius<.05f||radius>1.5f||height<.25f||height>4f)return false;
            Vector3 up=walk.up;Vector3 root=walk.TransformPoint(proposed);
            Vector3 centerOffset=walk.TransformVector(cc.center);
            Vector3 feet=root+centerOffset-up*(height*.5f);
            int mask=Physics.DefaultRaycastLayers & ~(1<<4);
            if(_adminDeckHits==null)_adminDeckHits=new RaycastHit[24];
            if(_adminDeckOverlaps==null)_adminDeckOverlaps=new Collider[48];
            int count=Physics.RaycastNonAlloc(feet+up*.7f,-up,_adminDeckHits,1.35f,mask,QueryTriggerInteraction.Ignore);
            if(count>=_adminDeckHits.Length)return false;
            float best=float.MaxValue;RaycastHit support=default;
            for(int i=0;i<count;i++){var hit=_adminDeckHits[i];
                if(hit.collider==null||Self(cc,hit.collider)||hit.distance>=best)continue;
                best=hit.distance;support=hit;
            }
            if(best==float.MaxValue||!support.collider.transform.IsChildOf(walk)||
                Vector3.Dot(support.normal,up)<.85f||support.collider.attachedRigidbody!=null||support.collider.GetComponentInParent<PickupableItem>()!=null)return false;
            Vector3 pos=root+up*(Vector3.Dot(support.point-feet,up)+AdminDeckGeometryPolicy.FloorLift);
            Vector3 center=pos+centerOffset,axis=up*(height*.5f-radius);
            float capsuleRadius=Mathf.Max(.035f,radius-Mathf.Clamp(cc.skinWidth*.55f,.015f,.055f));
            count=Physics.OverlapCapsuleNonAlloc(center-axis,center+axis,capsuleRadius,_adminDeckOverlaps,mask,QueryTriggerInteraction.Ignore);
            if(count>=_adminDeckOverlaps.Length)return false;
            for(int i=0;i<count;i++){var col=_adminDeckOverlaps[i];if(col!=null&&!Self(cc,col))return false;}
            safe=walk.InverseTransformPoint(pos);
            // The moving hull and its walk copy may be in different physical
            // spaces. Check the actual hull too, including cargo and deck obstructions.
            Vector3 hc=hull.TransformPoint(safe+cc.center),ha=hull.up*(height*.5f-radius);
            count=Physics.OverlapCapsuleNonAlloc(hc-ha,hc+ha,capsuleRadius,_adminDeckOverlaps,mask,QueryTriggerInteraction.Ignore);
            if(count>=_adminDeckOverlaps.Length)return false;
            for(int i=0;i<count;i++){var col=_adminDeckOverlaps[i];if(col!=null&&!Self(cc,col)&&!col.transform.IsChildOf(walk)&&!IsNativeHullPhysicsEnvelope(hull,cc,col))return false;}
            if(!AdminPlayerTeleportWire.Finite(safe)||!PlayerEmbarkGuard.ProvesAdminDeckPoint(hull,walk,hull.TransformPoint(safe)))return false;
            proof=new DeckFloorProof{Collider=support.collider,Point=walk.InverseTransformPoint(support.point),Normal=walk.InverseTransformDirection(support.normal).normalized};
            return true;
        }
        internal readonly struct AdminRiderSupportWitness
        {
            internal readonly Collider Floor;
            internal readonly Vector3 LocalPoint,LocalNormal;
            internal readonly float RootGap;
            internal AdminRiderSupportWitness(Collider floor,Vector3 point,Vector3 normal,float gap)
            {Floor=floor;LocalPoint=point;LocalNormal=normal;RootGap=gap;}
        }

        // Existing native rider support only. No capsule relocation, overlap
        // search or corrective root is appropriate for a physically grounded
        // player who was carried with the same exact deck. The nearest actual
        // current floor under that own controller must belong to this walk
        // copy, and its measured clearance is carried as a source witness.
        internal bool TryObserveAdminRiderSupport(Transform hull,Transform walk,CharacterController cc,Transform observer,
            out AdminRiderSupportWitness witness)
        {
            witness=default;
            if(hull==null||walk==null||cc==null||observer==null||!cc.enabled||!cc.gameObject.activeInHierarchy||
                !cc.isGrounded||!hull.gameObject.activeInHierarchy||!walk.gameObject.activeInHierarchy||
                cc.transform.parent!=walk||observer.parent!=hull||
                !ProvesAdminDeckLanding(hull,walk,observer.position))return false;
            if((cc.transform.lossyScale-Vector3.one).sqrMagnitude>.0025f||(walk.lossyScale-Vector3.one).sqrMagnitude>.0025f||
                (hull.lossyScale-Vector3.one).sqrMagnitude>.0025f)return false;
            float radius=cc.radius,height=Mathf.Max(cc.height,radius*2);
            if(radius<.05f||radius>1.5f||height<.25f||height>4f)return false;
            Vector3 up=walk.up,root=cc.transform.position,center=cc.transform.TransformPoint(cc.center);
            float centerOffset=Vector3.Dot(center-root,up);
            float maximumGap=Mathf.Min(4.5f,height+Mathf.Abs(centerOffset)+Mathf.Clamp(cc.skinWidth,.01f,.15f)+.25f);
            float originUp=Mathf.Max(.35f,height*.6f);
            Vector3 rayRoot=center-up*centerOffset;
            if(!AdminPlayerTeleportWire.Finite(rayRoot)||float.IsNaN(maximumGap)||float.IsInfinity(maximumGap))return false;
            if(_adminDeckHits==null)_adminDeckHits=new RaycastHit[24];
            int count=Physics.RaycastNonAlloc(rayRoot+up*originUp,-up,_adminDeckHits,originUp+maximumGap+.05f,
                Physics.DefaultRaycastLayers & ~(1<<4),QueryTriggerInteraction.Ignore);
            if(count>=_adminDeckHits.Length)return false;
            float best=float.MaxValue;RaycastHit support=default;
            for(int i=0;i<count;i++)
            {
                var hit=_adminDeckHits[i];
                if(hit.collider==null||Self(cc,hit.collider)||hit.distance>=best)continue;
                best=hit.distance;support=hit;
            }
            if(best==float.MaxValue)return false;
            bool exactWalk=support.collider.transform.IsChildOf(walk)&&support.collider.attachedRigidbody==null&&
                support.collider.GetComponentInParent<PickupableItem>()==null&&support.collider.GetComponentInParent<CharacterController>()==null;
            float gap=Vector3.Dot(root-support.point,up);
            if(!AdminDeckGeometryPolicy.ExistingRiderSupport(cc.isGrounded,cc.transform.parent==walk&&observer.parent==hull,
                exactWalk,gap,maximumGap,Vector3.Dot(support.normal,up)))return false;
            var point=walk.InverseTransformPoint(support.point);
            var normal=walk.InverseTransformDirection(support.normal).normalized;
            if(!AdminPlayerTeleportWire.Finite(point)||!AdminPlayerTeleportWire.Finite(normal))return false;
            witness=new AdminRiderSupportWitness(support.collider,point,normal,gap);
            return true;
        }

        internal bool PreservesAdminRiderSupport(Transform hull,Transform walk,CharacterController cc,Transform observer,
            AdminRiderSupportWitness captured)
        {
            return captured.Floor!=null&&TryObserveAdminRiderSupport(hull,walk,cc,observer,out var current)&&
                AdminDeckGeometryPolicy.PreservedRiderSupport(current.Floor==captured.Floor,
                    (current.LocalPoint-captured.LocalPoint).sqrMagnitude,current.RootGap-captured.RootGap,
                    Vector3.Dot(current.LocalNormal,captured.LocalNormal));
        }

        // Sailwind 1.0.7 small dhow: the actual BoatCapsule is attached to
        // the direct physical parent of the embark hull. This native vessel
        // collision envelope is ignored by the native character's own layer;
        // the independent walk copy proves the floor and actual occupancy.
        // Never skip another boat, a child rail, cargo or an arbitrary layer.
        private static bool IsNativeHullPhysicsEnvelope(Transform hull,CharacterController cc,Collider col)
        {
            var parent=hull.parent;var rb=col.attachedRigidbody;
            return parent!=null&&AdminDeckGeometryPolicy.NativePhysicsEnvelope(col.transform==parent,
                rb!=null&&rb.transform==parent,col is CapsuleCollider,col.CompareTag("Boat"),
                col.gameObject.layer==LayerMask.NameToLayer("BoatCapsule"),
                Physics.GetIgnoreLayerCollision(cc.gameObject.layer,col.gameObject.layer));
        }
        internal static Vector3 AdminDeckWaterPoint(Transform hull,CharacterController cc,Vector3 safe)=>
            hull.TransformPoint(safe+cc.center-Vector3.up*(Mathf.Max(cc.height,cc.radius*2)*.5f+AdminDeckGeometryPolicy.FloorLift));

        // If Crest has no result for this candidate after its bounded current
        // query, the normal native board operation uses a positive walk floor.
        // Add stronger evidence: the selected current avatar is actually at
        // the supported root on the SAME exact walk collider and floor plane.
        // This is a support proof, not a guessed water height. A measured wet
        // candidate is never routed through this fallback.
        internal bool NativeAdminDeckSupport(Transform hull,Transform walk,CharacterController cc,Vector3 candidate,Vector3 target,bool sampleAvailable)
        {
            if(sampleAvailable||!TryAdminDeckFloorWitness(hull,walk,cc,candidate,out var c,out var cp)||
                !TryAdminDeckFloorWitness(hull,walk,cc,target,out var t,out var tp))return false;
            if((c-candidate).sqrMagnitude>.04f)return false;
            bool standing=(t-target).sqrMagnitude<=.12f*.12f;
            float plane=Mathf.Abs(Vector3.Dot(cp.Point-tp.Point,tp.Normal));
            float rise=hull.TransformPoint(cp.Point).y-hull.TransformPoint(tp.Point).y;
            return AdminDeckGeometryPolicy.NativeSupportedDeck(sampleAvailable,standing,cp.Collider==tp.Collider,
                Vector3.Dot(cp.Normal,tp.Normal)>=.995f,plane,rise);
        }

        private static bool Self(CharacterController cc,Collider col)=>
            col==cc||col.transform.IsChildOf(cc.transform);
        internal bool ProvesAdminDeckLanding(Transform hull,Transform walk,Vector3 bodyWorld)
        {
            var emb=Embarker();
            return emb!=null&&PlayerEmbarkGuard.ProvesAdminDeckPoint(hull,walk,bodyWorld,emb);
        }
        internal bool PlaceAdminDeckExactPose(Transform hull,Transform walk,Vector3 local,Quaternion rotation,CharacterController cc)
        {
            if(!AdminDeckTeleportWire.Rotation(rotation)||!PlaceAdminDeck(hull,walk,local,cc))return false;
            var emb=Embarker();
            if(emb==null||emb.playerObserver==null||!LocalEmbark.TryGetFrame(out var actualHull,out var actualWalk)||actualHull!=hull||actualWalk!=walk)return false;
            cc.transform.localRotation=rotation;emb.playerObserver.localRotation=rotation;
            Physics.SyncTransforms();
            return true;
        }
        internal bool PlaceAdminDeck(Transform hull,Transform walk,Vector3 local,CharacterController cc)
        {
            var emb=Embarker();
            if(emb==null||emb.playerObserver==null||cc==null||!cc.enabled||!Reflect()||_mDisembark==null||
                !InputScopePatches.CanObserveWithoutReleasingHands())return false;
            bool arrived=false;
            cc.enabled=false;
            try{
                if(LocalEmbark.TryGetFrame(out Transform fromHull,out Transform fromWalk)&&fromHull==hull&&fromWalk==walk){
                    cc.transform.localPosition=local;
                    emb.playerObserver.localPosition=local;
                }else{
                    if(GameState.currentBoat!=null)_mDisembark.Invoke(emb,null);
                    emb.playerObserver.position=hull.TransformPoint(local);
                    _fCurrentBoat.SetValue(emb,new EmbarkBoat(hull,walk));
                    emb.debugOutCurrentBoat=hull;
                    _mToWalkCol.Invoke(emb,null);
                    _mEmbark.Invoke(emb,null);
                }
                arrived=LocalEmbark.TryGetFrame(out var actualHull,out var actualWalk)&&actualHull==hull&&actualWalk==walk;
            }
            finally{cc.enabled=true;}
            Physics.SyncTransforms();
            if(arrived)PlayerEmbarkGuard.SyncAfterScriptedEmbark(emb,hull,walk);
            return arrived;
        }
    }

    public sealed partial class PlayerSync
    {
        internal bool AdminDeckAvatar(uint id,Transform hull,ushort boat,out Vector3 local)
        {
            local=default;
            if(hull==null||!_remotes.TryGetValue(id,out var a)||a.RenderedPose==null||
                a.RenderedPose.Frame!=CoordFrame.Boat||a.RenderedPose.BoatIndex!=boat||a.RenderedPose.Boat!=hull||
                !TryGetObservationAvatar(id,out var avatar))return false;
            local=hull.InverseTransformPoint(avatar.position);
            return AdminPlayerTeleportWire.Finite(local);
        }
        // Standing/water/posture comes from the newest exact native wire
        // witness, not the interpolated avatar (which may still be on deck
        // after the sender jumped, sat or entered water). Ordinary old peers
        // without these bits remain valid for a real positive water sample.
        internal bool AdminDeckStandingTarget(uint id,Transform hull,ushort boat,Vector3 rendered,out Vector3 rooted)
        {
            rooted=default;
            if(hull==null||!_remotes.TryGetValue(id,out var a)||!a.HasLastRecvSample||a.RenderedPose==null)return false;
            var s=a.LastRecvSample;float receiveAge=Time.unscaledTime-a.StateAt;
            if(receiveAge<0f||receiveAge>1.5f||!AdminPlayerTeleportWire.Finite(s.Pos))return false;
            bool frame=s.Frame==CoordFrame.Boat&&s.BoatIndex==boat&&a.RenderedPose.Frame==CoordFrame.Boat&&
                a.RenderedPose.BoatIndex==boat&&a.RenderedPose.Boat==hull;
            bool close=(s.Pos-rendered).sqrMagnitude<=.25f;
            bool upright=(s.Hands&(PlayerStateMsg.Lying|PlayerStateMsg.Sitting))==0;
            if(!AdminDeckGeometryPolicy.TargetGrounded(s.Hands,frame,close,a.LastCaptureAge+receiveAge*1000.0,upright))return false;
            rooted=s.Pos;return true;
        }
        internal bool AdminDeckClear(Transform hull,ushort boat,Vector3 local)
        {
            foreach(var kv in _remotes){
                var a=kv.Value;
                if(!a.HasPoseFrame||a.LastPoseFrame!=CoordFrame.Boat||a.LastPoseBoatIndex!=boat)continue;
                if(!AdminDeckAvatar(kv.Key,hull,boat,out var other))return false;
                Vector3 d=local-other;
                if(Mathf.Abs(d.y)<2f&&d.x*d.x+d.z*d.z<1.44f)return false;
            }
            return true;
        }
    }
}
