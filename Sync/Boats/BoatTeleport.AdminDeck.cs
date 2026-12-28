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
        internal bool TryAdminDeckFloor(Transform hull,Transform walk,CharacterController cc,Vector3 proposed,out Vector3 safe)
        {
            safe=default;if(hull==null||walk==null||cc==null||!cc.enabled||!hull.gameObject.activeInHierarchy||
                !walk.gameObject.activeInHierarchy||!AdminPlayerTeleportWire.Finite(proposed))return false;
            Vector3 scale=cc.transform.lossyScale;
            if((scale-Vector3.one).sqrMagnitude>.0025f||(walk.lossyScale-Vector3.one).sqrMagnitude>.0025f)return false;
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
            Vector3 pos=root+up*(Vector3.Dot(support.point-feet,up)+.035f);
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
            for(int i=0;i<count;i++){var col=_adminDeckOverlaps[i];if(col!=null&&!Self(cc,col)&&!col.transform.IsChildOf(walk))return false;}
            return AdminPlayerTeleportWire.Finite(safe)&&PlayerEmbarkGuard.ProvesAdminDeckPoint(hull,walk,hull.TransformPoint(safe));
        }
        private static bool Self(CharacterController cc,Collider col)=>
            col==cc||col.transform.IsChildOf(cc.transform);
        internal bool ProvesAdminDeckLanding(Transform hull,Transform walk,Vector3 bodyWorld)
        {
            var emb=Embarker();
            return emb!=null&&PlayerEmbarkGuard.ProvesAdminDeckPoint(hull,walk,bodyWorld,emb);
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
