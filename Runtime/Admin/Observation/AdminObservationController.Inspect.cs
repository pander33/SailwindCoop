using System;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed partial class AdminObservationController
    {
        private AdminTargetRef? _inspectSelection;
        private AdminObservationScope _inspectScope;
        private Collider _inspectCollider;
        private string _inspectAimLabel;
        private bool _inspectPicking;
        internal void BeginInspection()
        {
            _inspectSelection=null;
            _inspectCollider=null;
            _inspectAimLabel="Aim at an object and press I.";
            _inspectPicking=TryStartFree();
        }
        internal bool CanPickInspection => _coop.Dedicated?.AdminWorkbench.HasAction("inspect.target")==true;

        internal void TickInspection()
        {
            if(!_inspectPicking)return;
            if(!CanPickInspection){_inspectPicking=false;_inspectSelection=null;_inspectCollider=null;return;}
            if(Input.GetKeyDown(KeyCode.I)) CaptureInspectionTarget();
        }

        private void CaptureInspectionTarget()
        {
            _inspectSelection=null; _inspectCollider=null;
            _inspectAimLabel="No local target.";
            var camera=RenderCamera;
            var session=_coop.Dedicated;
            var scope=GetScope();
            if(camera==null||session==null||!CanPickInspection||!CoordSpace.Ready||CoordSpace.ShiftingThisFrame||
                !Guid.TryParse(session.WorldId,out var world)||world==Guid.Empty) return;
            // A single ray. Do not select through scenery, traverse unloaded scenes, or mutate colliders.
            if(!Physics.Raycast(camera.ViewportPointToRay(new Vector3(.5f,.5f,0f)),out var hit,100f,
                camera.cullingMask,QueryTriggerInteraction.Ignore)||hit.collider==null) return;
            var col=hit.collider;
            var item=col.GetComponentInParent<ShipItem>();
            if(item==null) {
                var proxy=col.GetComponentInParent<ItemRigidbody>();
                if(proxy!=null)item=proxy.GetShipItem();
            }
            AdminTargetRef candidate=default;
            if(item!=null)
            {
                _inspectAimLabel="Local item (no canonical ID).";
                if(_coop.Items.TrySharedIdentity(item,out int id,out int prefab)&&
                    id>0&&session.ItemLedger.IsLive((uint)id)&&session.ItemLedger.TryGet((uint)id,out var row))
                    candidate=new AdminTargetRef(AdminTargetKind.Item,world,session.WorldEpoch,numericId:(uint)id,
                        prefabIndex:prefab,revision:row.Revision);
            }
            else
            {
                // A remote avatar may not have a native hit collider; the map can still select it.
                var online=session.LatestCrewRoster?.OnlinePlayers;
                if(online!=null) foreach(var player in online)
                {
                    if(player==null||player.NetId==session.AssignedNetId)continue;
                    if(_coop.Players.TryGetObservationAvatar(player.NetId,out var avatar)&&
                        (col.transform==avatar||col.transform.IsChildOf(avatar)))
                    {
                        candidate=new AdminTargetRef(AdminTargetKind.Player,world,session.WorldEpoch,
                            id:player.PlayerId,numericId:player.NetId);
                        break;
                    }
                }
                if(!candidate.IsValid)
                {
                    // Exact hull ancestry only. Do not turn a scenery hit into a nearby vessel.
                    for(Transform t=col.transform;t!=null;t=t.parent)
                    {
                        ushort index=BoatLocator.IndexOf(t);
                        if(index==0||index==BoatLocator.NoBoat)continue;
                        var auth=_coop.Authority;
                        if(auth!=null&&!auth.IsServerBoatFenced(index)&&
                            (auth.SimulatesBoat(index)||auth.DrivesRemoteBoat(index))&&
                            session.Bubbles.TryGetKnownVesselState(index,out var v)&&v!=null)
                            candidate=new AdminTargetRef(AdminTargetKind.Vessel,world,session.WorldEpoch,
                                id:v.VesselId,boatIndex:index,generation:v.Generation,vesselId:v.VesselId);
                        break;
                    }
                }
                if(!candidate.IsValid)_inspectAimLabel="Local collider (unregistered or unloaded network target).";
            }
            if(candidate.IsValid)
            {
                _inspectSelection=candidate;
                _inspectScope=scope;
                _inspectAimLabel="Selected "+candidate.Kind+". Esc, then Admin tools / Inspect.";
            }
            _inspectCollider=col;
        }

        internal bool TakeInspectionSelection(out AdminTargetRef target)
        {
            target=default;
            if(_inspectSelection.HasValue&&CanPickInspection&&_inspectScope.Matches(GetScope()))
                target=_inspectSelection.Value;
            _inspectSelection=null; _inspectCollider=null;
            return target.IsValid;
        }

        private void EndInspection()
        {
            _inspectPicking=false;
            _inspectCollider=null;
            // Selection is a one-shot identity, consumed when opening Inspect. A changed
            // session, bubble, or grant makes it unusable immediately.
        }

        internal void DrawInspection()
        {
            if(!_inspectPicking)return;
            var camera=RenderCamera;
            if(camera==null||!CanPickInspection)return;
            GUI.Box(new Rect(Screen.width/2f-210,72,420,48),
                "I: Select at crosshair | Esc: return\n"+(_inspectAimLabel??""));
            GUI.Label(new Rect(Screen.width/2f-5,Screen.height/2f-12,16,24),"+");
            // Draw the actual hit collider's AABB in screen space, never instantiate a
            // collider/renderer. Omit bounds behind the camera or during origin shift.
            if(_inspectCollider==null||!_inspectCollider.enabled||!_inspectCollider.gameObject.activeInHierarchy||
                CoordSpace.ShiftingThisFrame)return;
            Bounds bounds=_inspectCollider.bounds;
            Vector3 min=bounds.min,max=bounds.max;
            float left=float.MaxValue,right=float.MinValue,bottom=float.MaxValue,top=float.MinValue;
            for(int i=0;i<8;i++)
            {
                Vector3 p=camera.WorldToScreenPoint(new Vector3((i&1)==0?min.x:max.x,(i&2)==0?min.y:max.y,(i&4)==0?min.z:max.z));
                if(p.z<=0)return;
                left=Mathf.Min(left,p.x);right=Mathf.Max(right,p.x);bottom=Mathf.Min(bottom,p.y);top=Mathf.Max(top,p.y);
            }
            left=Mathf.Clamp(left,0,Screen.width);right=Mathf.Clamp(right,0,Screen.width);
            top=Mathf.Clamp(top,0,Screen.height);bottom=Mathf.Clamp(bottom,0,Screen.height);
            if(right<=left||top<=bottom)return;
            var previous=GUI.color;
            try
            {
                GUI.color=Color.cyan;
                GUI.DrawTexture(new Rect(left,Screen.height-top,right-left,2),Texture2D.whiteTexture);
                GUI.DrawTexture(new Rect(left,Screen.height-bottom,right-left,2),Texture2D.whiteTexture);
                GUI.DrawTexture(new Rect(left,Screen.height-top,2,top-bottom),Texture2D.whiteTexture);
                GUI.DrawTexture(new Rect(right,Screen.height-top,2,top-bottom),Texture2D.whiteTexture);
            }
            finally {GUI.color=previous;}
        }
    }
}
