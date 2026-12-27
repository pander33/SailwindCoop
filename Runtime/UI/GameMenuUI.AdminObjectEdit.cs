using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        private Guid _editPending,_editPreview,_editOp,_editRun;
        private AdminWorkbenchPhase _editPhase;
        private string _editAction="",_editText="",_editMessage="";
        private float _editDeadline;
        private int _editPage;
        private bool _editReviewUnknown;
        private uint _editUncertainTarget;
        private AdminObjectEditWire.Pose? _editSource;
        private Vector3 _editPosition;
        private Quaternion _editRotation;
        private GameObject _editGhost;
        private Material _editMaterial;
        // A single outstanding technical receipt, not a history. Retain across page closes and rejoin.
        private Guid _editUncertainOp,_editUncertainRun;
        private string _editUncertainAction="",_editUncertainScope="";
        partial void RegisterAdminObjectEditPages(List<AdminPage> pages)=>
            pages.Add(new AdminPage("World editor",AdminObjectEditWire.Move,BuildObjectEditor,ResetObjectEditor,null,BackObjectEditor));
        partial void InspectOpenEditor(AdminTargetRef target)
        {
            if(target.Kind!=AdminTargetKind.Item||!CheckAdminScope())return;
            var session=_coop.Dedicated;
            if(!target.MatchesWorld(session.WorldId,session.WorldEpoch)||!session.AdminWorkbench.HasAction(AdminObjectEditWire.Move))return;
            var page=AdminPages.FirstOrDefault(x=>x.RequiredActionId==AdminObjectEditWire.Move);
            if(page!=null){OpenAdminLeaf(page);_editText=target.NumericId.ToString();QueryEditor(target.NumericId);}
        }
        private void ResetObjectEditor()
        {
            ClearEditorGhost();_editSource=null;_editText=_editMessage=_editAction="";_editPage=0;_editReviewUnknown=false;
            _editPending=_editPreview=_editOp=_editRun=Guid.Empty;
        }
        private bool BackObjectEditor()
        {
            if(_editPreview==Guid.Empty)return false;
            _editPreview=Guid.Empty;ClearEditorGhost();_editMessage="Cancelled. Item remains in its previous state.";return true;
        }
        private bool SendEditor(AdminWorkbenchPhase phase,string action,byte[] payload,Guid op=default,Guid preview=default,Guid run=default)
        {
            if(_editPending!=Guid.Empty)return false;
            var c=_coop.Dedicated?.AdminWorkbench;if(c==null||!c.HasAction(action))return false;
            var q=new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),RunId=run==Guid.Empty?c.Grant.RunId:run,OperationId=op,
                PreviewId=preview,Phase=phase,ActionId=action,Payload=payload??Array.Empty<byte>()};
            if(!c.Send(q)){_editMessage="Request not sent.";Refresh();return false;}
            _editPending=q.RequestId;_editPhase=phase;_editDeadline=Time.realtimeSinceStartup+8f;
            _editMessage="Waiting for server...";Refresh();return true;
        }
        private void QueryEditor(uint id)
        {
            _editSource=null;_editPreview=Guid.Empty;_editPage=0;ClearEditorGhost();
            if(id==0||id>int.MaxValue){_editMessage="Invalid item ID.";Refresh();return;}
            SendEditor(AdminWorkbenchPhase.Query,AdminObjectEditWire.Inspect,BitConverter.GetBytes(id));
        }
        private bool EditorScopeReady=>!string.IsNullOrEmpty(_coop.Dedicated?.AdminReceiptScopeKey);
        private bool EditorUncertain=>_editUncertainOp!=Guid.Empty&&_editUncertainScope==_coop.Dedicated?.AdminReceiptScopeKey;
        private void PrepareEditor(string action)
        {
            if(!_editSource.HasValue||!EditorScopeReady||EditorUncertain)return;
            var s=_editSource.Value;
            byte[] data;
            if(action==AdminObjectEditWire.Move)
            {
                if(!EditorSurfaceClear(s.Target,_editPosition)){_editMessage="No clear, verified surface under that pose. Only the current leader may place it.";Refresh();return;}
                data=AdminObjectEditWire.Encode(new AdminObjectEditWire.Pose(s.Target,_editPosition,_editRotation,true));
            }
            else data=s.Target.Encode();
            if(action==AdminObjectEditWire.Move)ShowEditorGhost();
            _editAction=action;_editRun=_coop.Dedicated.AdminWorkbench.Grant.RunId;
            _editOp=AdminWorkbenchWire.NewOperationId(_editRun);
            SendEditor(AdminWorkbenchPhase.Prepare,action,data,_editOp,run:_editRun);
        }
        private void ConfirmEditor()
        {
            if(_editPreview==Guid.Empty||!EditorScopeReady||EditorUncertain||_editUncertainOp!=Guid.Empty)return;
            if(_editAction==AdminObjectEditWire.Move&&(!_editSource.HasValue||!EditorSurfaceClear(_editSource.Value.Target,_editPosition)))
            {_editPreview=Guid.Empty;ClearEditorGhost();_editMessage="Surface changed. Preview again.";Refresh();return;}
            _editUncertainOp=_editOp;_editUncertainRun=_editRun;_editUncertainAction=_editAction;_editUncertainScope=_coop.Dedicated.AdminReceiptScopeKey;
            _editUncertainTarget=_editSource?.Target.NumericId??0;
            if(!SendEditor(AdminWorkbenchPhase.Apply,_editAction,Array.Empty<byte>(),_editOp,_editPreview,_editRun))
                _editMessage="Send outcome uncertain. Check the same receipt.";
            _editPreview=Guid.Empty;ClearEditorGhost();Refresh();
        }
        private void PollEditor()
        {
            if(_editPending==Guid.Empty)return;
            if(!_coop.Dedicated.AdminWorkbench.TryTake(_editPending,out var reply)){
                if(Time.realtimeSinceStartup<_editDeadline)return;
                _editPending=Guid.Empty;_editPreview=Guid.Empty;ClearEditorGhost();
                _editMessage=EditorUncertain?"No receipt. Check the same operation.":"Request timed out. Inspect again.";return;
            }
            var phase=_editPhase;_editPending=Guid.Empty;_editMessage=reply.Message;
            if(phase==AdminWorkbenchPhase.Query&&reply.Code==AdminWorkbenchCode.Ok&&AdminObjectEditWire.Read(reply.Payload,out var s))
            {_editSource=s;_editPosition=s.Position;_editRotation=s.Rotation;}
            if(phase==AdminWorkbenchPhase.Prepare&&reply.Code==AdminWorkbenchCode.Prepared&&reply.OperationId==_editOp&&reply.RunId==_editRun&&reply.ActionId==_editAction)
            {_editPreview=reply.PreviewId;}
            if((phase==AdminWorkbenchPhase.Apply||phase==AdminWorkbenchPhase.Status)&&reply.OperationId==_editUncertainOp&&reply.ActionId==_editUncertainAction&&
                (ConfirmedEditorReceipt(reply)||phase==AdminWorkbenchPhase.Apply&&(reply.Code==AdminWorkbenchCode.Conflict||reply.Code==AdminWorkbenchCode.Invalid||reply.Code==AdminWorkbenchCode.Expired||reply.Code==AdminWorkbenchCode.Denied)))
            {
                _editUncertainOp=_editUncertainRun=Guid.Empty;_editUncertainAction=_editUncertainScope="";
                _editSource=null;ClearEditorGhost();
                if(reply.Code==AdminWorkbenchCode.Applied&&reply.ActionId==AdminObjectEditWire.Duplicate&&AdminSpawnWire.TryReadIds(reply.Payload,out var ids))
                    _editMessage+=" New ID #"+ids[0];
            }
        }
        private bool ConfirmedEditorReceipt(AdminWorkbenchReply reply)
        {
            if(reply.Code!=AdminWorkbenchCode.Applied)return false;
            return reply.ActionId==AdminObjectEditWire.Duplicate?
                AdminSpawnWire.TryReadIds(reply.Payload,out var ids)&&ids.Length==1:
                reply.ActionId==AdminObjectEditWire.Move&&AdminQuarantineWire.ReadTarget(reply.Payload,out var t)&&t.Id==_editUncertainTarget&&!t.Hidden;
        }
        private void DismissEditorUnknown()
        {
            _editUncertainOp=_editUncertainRun=Guid.Empty;_editUncertainAction=_editUncertainScope="";
            _editUncertainTarget=0;_editReviewUnknown=false;_editSource=null;ClearEditorGhost();
            _editMessage="Unknown outcome acknowledged; not confirmed or undone.";Refresh();
        }
        private void OpenEditorVault(uint id)
        {
            var page=AdminPages.FirstOrDefault(x=>x.RequiredActionId==AdminQuarantineWire.Inspect);
            if(page==null)return;OpenAdminLeaf(page);
            // V1 vault keeps its own unresolved-operation gate; don't override it.
            if(_qGate?.Unresolved!=true&&_qPending==Guid.Empty){_qText=id.ToString();QueryVault(id);}
            else if(_qGate?.Unresolved!=true){_qText=id.ToString();_qPending=Guid.Empty;QueryVault(id);}
        }
        private void ChangeEditorPose(Vector3 offset,float angle=0)
        {
            if(!_editSource.HasValue||(_editPosition+offset-_editSource.Value.Position).sqrMagnitude>64f){_editMessage="Maximum move distance is 8 m.";Refresh();return;}
            _editPosition+=offset;if(angle!=0)_editRotation=Quaternion.AngleAxis(angle,Vector3.up)*_editRotation;
            ShowEditorGhost();Refresh();
        }
        private string BuildObjectEditor(List<Entry> rows,out Entry primary)
        {
            primary=default;PollEditor();bool idle=_editPending==Guid.Empty;
            if(_editGhost!=null){ if(!_editSource.HasValue||!EditorWorldPose(_editSource.Value.Target,_editPosition,_editRotation,out var gp,out var gr,out _))ClearEditorGhost(); else{_editGhost.transform.position=gp;_editGhost.transform.rotation=gr;} }
            if(AdminTypedText!=null)return "Enter exact test item ID:\n"+AdminTypedText;
            if(_editUncertainOp!=Guid.Empty)
            {
                rows.Add(AdminEntry(_editReviewUnknown?"Dismiss unknown result":"I have inspected; review unknown result",AdminObjectEditWire.Inspect,()=>{
                    if(_editReviewUnknown)DismissEditorUnknown();else{_editReviewUnknown=true;Refresh();}},idle));
                if(!EditorUncertain)return "An editor receipt is unresolved in another authenticated world. Dismiss only if that LAB has ended or you inspected it.";
                primary=AdminEntry("Check same receipt",_editUncertainAction,()=>SendEditor(AdminWorkbenchPhase.Status,_editUncertainAction,Array.Empty<byte>(),_editUncertainOp,run:_editUncertainRun),idle);
                return "Previous operation uncertain. Do not retry blindly.\n"+_editMessage;
            }
            if(_editPreview!=Guid.Empty){
                primary=AdminEntry("Confirm",_editAction,ConfirmEditor,idle);
                rows.Add(AdminEntry("Cancel",AdminObjectEditWire.Inspect,()=>{BackObjectEditor();Refresh();},idle));
                return _editMessage;
            }
            rows.Add(AdminEntry("Item ID: "+(_editText==""?"select":_editText),AdminObjectEditWire.Inspect,()=>BeginAdminTyping(_editText,v=>{
                _editText=v;if(uint.TryParse(v,out uint id))QueryEditor(id);else{_editMessage="Invalid ID.";Refresh();}},10),idle));
            rows.Add(AdminEntry("Spawn catalog",AdminSpawnWire.List,()=>{var page=AdminPages.FirstOrDefault(x=>x.RequiredActionId==AdminSpawnWire.List);if(page!=null)OpenAdminLeaf(page);},idle));
            if(!_editSource.HasValue)return "Select a test item in Inspect, or enter its ID.\n"+_editMessage;
            var s=_editSource.Value;uint id=s.Target.NumericId;
            rows.Add(AdminEntry(s.Hidden?"Restore original pose":"Quarantine / Delete",AdminQuarantineWire.Inspect,()=>OpenEditorVault(id),idle));
            if(!s.Hidden){
                primary=AdminEntry("Duplicate factory defaults",AdminObjectEditWire.Duplicate,()=>PrepareEditor(AdminObjectEditWire.Duplicate),idle);
                return "Item #"+id+". To move or rotate: quarantine it, then have every old peer rejoin this running LAB. Reopen this page with the same ID.\n"+_editMessage;
            }
            var poseRows=new List<Entry>(rows);rows.Clear();
            poseRows.Add(AdminEntry("X -0.5 m",AdminObjectEditWire.Move,()=>ChangeEditorPose(Vector3.left*.5f),idle));
            poseRows.Add(AdminEntry("X +0.5 m",AdminObjectEditWire.Move,()=>ChangeEditorPose(Vector3.right*.5f),idle));
            poseRows.Add(AdminEntry("Y -0.25 m",AdminObjectEditWire.Move,()=>ChangeEditorPose(Vector3.down*.25f),idle));
            poseRows.Add(AdminEntry("Y +0.25 m",AdminObjectEditWire.Move,()=>ChangeEditorPose(Vector3.up*.25f),idle));
            poseRows.Add(AdminEntry("Z -0.5 m",AdminObjectEditWire.Move,()=>ChangeEditorPose(Vector3.back*.5f),idle));
            poseRows.Add(AdminEntry("Z +0.5 m",AdminObjectEditWire.Move,()=>ChangeEditorPose(Vector3.forward*.5f),idle));
            poseRows.Add(AdminEntry("Rotate +15 degrees",AdminObjectEditWire.Move,()=>ChangeEditorPose(Vector3.zero,15),idle));
            poseRows.Add(AdminEntry("Rotate -15 degrees",AdminObjectEditWire.Move,()=>ChangeEditorPose(Vector3.zero,-15),idle));
            PaginateEntries(poseRows,rows,ref _editPage,delta=>{_editPage+=delta;Refresh();});
            primary=AdminEntry("Preview restore at pose",AdminObjectEditWire.Move,()=>PrepareEditor(AdminObjectEditWire.Move),idle);
            return "Restore #"+id+" at "+SpawnPositionText(_editPosition)+". Same ID, no restart. Current leader only.\n"+_editMessage;
        }
        private bool EditorWorldPose(AdminTargetRef t,Vector3 p,Quaternion q,out Vector3 position,out Quaternion rotation,out Transform hull)
        {
            hull=null;position=p;rotation=q;
            if(!CoordSpace.Ready||CoordSpace.ShiftingThisFrame)return false;
            if(t.VesselId==Guid.Empty){position=CoordSpace.RealToLocal(p);return true;}
            if(!_coop.Dedicated.Bubbles.TryGetKnownVesselState(t.BoatIndex,out var v)||v==null||v.VesselId!=t.VesselId||v.Generation!=t.Generation)return false;
            hull=BoatLocator.FindByIndex(t.BoatIndex);if(hull==null)return false;
            position=hull.TransformPoint(p);rotation=hull.rotation*q;return true;
        }
        // Bound the actual qualified native template without instantiating it.
        // Include disabled non-trigger colliders conservatively, and decline unknown shapes.
        private static bool TryEditorTemplateBounds(int prefab,out Bounds bounds)
        {
            bounds=default;
            if(prefab!=166&&(prefab<115||prefab>119))return false;
            var directory=PrefabsDirectory.instance?.directory;
            if(directory==null||prefab>=directory.Length||directory[prefab]==null)return false;
            var root=directory[prefab];var save=root.GetComponent<SaveablePrefab>();
            if(save==null||save.prefabIndex!=prefab||root.GetComponent<ShipItem>()==null)return false;
            bool any=false;var scale=root.transform.localScale;
            foreach(var col in root.GetComponentsInChildren<Collider>(true)){
                if(col==null||col.isTrigger)continue;
                Bounds local;
                if(col is BoxCollider box)local=new Bounds(box.center,box.size);
                else if(col is SphereCollider sphere)local=new Bounds(sphere.center,Vector3.one*(2*sphere.radius));
                else if(col is CapsuleCollider capsule){var size=Vector3.one*(2*capsule.radius);size[capsule.direction]=Mathf.Max(size[capsule.direction],capsule.height);local=new Bounds(capsule.center,size);}
                else if(col is MeshCollider mesh&&mesh.sharedMesh!=null)local=mesh.sharedMesh.bounds;
                else return false;
                for(int i=0;i<8;i++){
                    var v=local.center+Vector3.Scale(local.extents,new Vector3((i&1)==0?-1:1,(i&2)==0?-1:1,(i&4)==0?-1:1));
                    var p=Vector3.Scale(root.transform.InverseTransformPoint(col.transform.TransformPoint(v)),scale);
                    if(!AdminFinite(p.x)||!AdminFinite(p.y)||!AdminFinite(p.z)||p.sqrMagnitude>4f)return false;
                    if(!any){bounds=new Bounds(p,Vector3.zero);any=true;}else bounds.Encapsulate(p);
                }
            }
            return any&&bounds.extents.x>0&&bounds.extents.y>0&&bounds.extents.z>0;
        }
        private static bool AdminFinite(float f)=>!float.IsNaN(f)&&!float.IsInfinity(f);
        private bool EditorSurfaceClear(AdminTargetRef target,Vector3 p)
        {
            if(!SessionGateway.IsBubbleLeader()||!TryEditorTemplateBounds(target.PrefabIndex,out var box)||
                !EditorWorldPose(target,p,_editRotation,out var point,out var rotation,out var hull))return false;
            var up=hull==null?Vector3.up:hull.up;
            var center=point+rotation*box.center;var half=box.extents+Vector3.one*.015f;
            float vertical=Mathf.Abs(Vector3.Dot(rotation*Vector3.right,up))*half.x+
                Mathf.Abs(Vector3.Dot(rotation*Vector3.up,up))*half.y+Mathf.Abs(Vector3.Dot(rotation*Vector3.forward,up))*half.z;
            // Require a known supporting surface close below the entire bounding box.
            if(!Physics.Raycast(center-up*vertical+.15f*up,-up,out var hit,.65f,Physics.AllLayers,QueryTriggerInteraction.Ignore)||
                hit.collider==null||hit.collider.GetComponentInParent<ShipItem>()!=null||Vector3.Dot(hit.normal,up)<.7f||hit.distance<.17f)return false;
            if(hull!=null&&!hit.collider.transform.IsChildOf(hull))return false;
            if(hull==null&&BoatLocator.FindAllBoats().Any(b=>b!=null&&hit.collider.transform.IsChildOf(b)))return false;
            return !Physics.CheckBox(center,half,rotation,Physics.AllLayers,QueryTriggerInteraction.Ignore);
        }
        private void ClearEditorGhost()
        {
            if(_editGhost!=null)UnityEngine.Object.Destroy(_editGhost);
            if(_editMaterial!=null)UnityEngine.Object.Destroy(_editMaterial);
            _editGhost=null;_editMaterial=null;
        }
        private void ShowEditorGhost()
        {
            ClearEditorGhost();if(!_editSource.HasValue||!TryEditorTemplateBounds(_editSource.Value.Target.PrefabIndex,out var bounds)||!EditorWorldPose(_editSource.Value.Target,_editPosition,_editRotation,out var p,out var q,out var hull))return;
            var shader=Shader.Find("Sprites/Default");if(shader==null)return;
            _editGhost=new GameObject("Admin placement preview"){hideFlags=HideFlags.DontSave};
            _editGhost.transform.position=p;_editGhost.transform.rotation=q;
            if(hull!=null)_editGhost.transform.SetParent(hull,true);
            var line=_editGhost.AddComponent<LineRenderer>();line.useWorldSpace=false;line.widthMultiplier=.022f;
            _editMaterial=new Material(shader){color=EditorSurfaceClear(_editSource.Value.Target,_editPosition)?Color.green:Color.red,hideFlags=HideFlags.DontSave};line.material=_editMaterial;
            var lo=bounds.min;var hi=bounds.max;
            Vector3 a=lo,b=new Vector3(hi.x,lo.y,lo.z),c=new Vector3(hi.x,lo.y,hi.z),d=new Vector3(lo.x,lo.y,hi.z),h=Vector3.up*bounds.size.y;
            var vertices=new[]{a,b,c,d,a,a+h,b+h,b,b+h,c+h,c,c+h,d+h,d,d+h,a+h};
            line.positionCount=vertices.Length;line.SetPositions(vertices);
        }
    }
}
