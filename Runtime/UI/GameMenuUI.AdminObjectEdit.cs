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

        private AdminObjectEditWire.Pose? _editSource;
        private Vector3 _editPosition;
        private Quaternion _editRotation;
        private GameObject _editGhost;
        private Material _editMaterial;
        private string _editPendingAction="";
        private uint _editRequestedId;
        private byte[] _editExpectedIntent;
        private AdminObjectEditWire.Challenge? _editChallenge;
        private AdminSpawnPreview _editDuplicatePreview;
        private sealed class EditorPendingReceipt
        {
            internal Guid Run,Op;
            internal string Action;
            internal AdminTargetRef Target;
            internal uint CheckedFactoryId;
            internal string CheckedMove;
        }
        // Only unresolved technical receipts, bounded by authenticated world scope;
        // successful operations disappear rather than forming an action history.
        private readonly Dictionary<string,EditorPendingReceipt> _editReceipts=new Dictionary<string,EditorPendingReceipt>();
        private EditorPendingReceipt EditorReceipt=>EditorScopeReady&&_editReceipts.TryGetValue(_coop.Dedicated.AdminReceiptScopeKey,out var r)?r:null;
        partial void RegisterAdminObjectEditPages(List<AdminPage> pages)=>
            pages.Add(new AdminPage("World editor",AdminObjectEditWire.Move,BuildObjectEditor,ResetObjectEditor,null,BackObjectEditor,AdminWindowSection.Objects));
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
            ClearEditorGhost();_editSource=null;_editText=_editMessage=_editAction="";_editPage=0;
            _editPending=_editPreview=_editOp=_editRun=Guid.Empty;_editExpectedIntent=null;_editChallenge=null;_editDuplicatePreview=null;_editRequestedId=0;
        }
        private bool BackObjectEditor()
        {
            if(_editPreview==Guid.Empty)return false;
            _editPreview=Guid.Empty;_editChallenge=null;_editDuplicatePreview=null;ClearEditorGhost();_editMessage="Cancelled. Item remains in its previous state.";return true;
        }
        private bool SendEditor(AdminWorkbenchPhase phase,string action,byte[] payload,Guid op=default,Guid preview=default,Guid run=default,bool refresh=true)
        {
            if(_editPending!=Guid.Empty)return false;
            var c=_coop.Dedicated?.AdminWorkbench;if(c==null||!c.HasAction(action))return false;
            var q=new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),RunId=run==Guid.Empty?c.Grant.RunId:run,OperationId=op,
                PreviewId=preview,Phase=phase,ActionId=action,Payload=payload??Array.Empty<byte>()};
            if(!c.Send(q)){_editMessage="Request not sent.";if(refresh)Refresh();return false;}
            _editPending=q.RequestId;_editPhase=phase;_editPendingAction=action;_editDeadline=Time.realtimeSinceStartup+8f;
            _editMessage="Waiting for server...";if(refresh)Refresh();return true;
        }
        private void QueryEditor(uint id)
        {
            _editSource=null;_editPreview=Guid.Empty;_editPage=0;ClearEditorGhost();
            if(id==0||id>int.MaxValue){_editMessage="Invalid item ID.";Refresh();return;}
            _editRequestedId=id;SendEditor(AdminWorkbenchPhase.Query,AdminObjectEditWire.Inspect,BitConverter.GetBytes(id));
        }
        private bool EditorScopeReady=>!string.IsNullOrEmpty(_coop.Dedicated?.AdminReceiptScopeKey);
        private bool EditorUncertain=>EditorReceipt!=null;
        private void PrepareEditor(string action)
        {
            if(!_editSource.HasValue||!EditorScopeReady||EditorUncertain||_editPending!=Guid.Empty||_editPreview!=Guid.Empty)return;
            var s=_editSource.Value;
            byte[] data;
            if(action==AdminObjectEditWire.Move)
            {
                if(!EditorSurfaceClear(s.Target,_editPosition)){_editMessage="No clear, verified surface under that pose. Only the current leader may place it.";Refresh();return;}
                data=AdminObjectEditWire.Encode(new AdminObjectEditWire.Pose(s.Target,_editPosition,_editRotation,true));
            }
            else data=s.Target.Encode();
            if(action==AdminObjectEditWire.Move)ShowEditorGhost();
            _editExpectedIntent=data;_editChallenge=null;_editDuplicatePreview=null;
            _editAction=action;_editRun=_coop.Dedicated.AdminWorkbench.Grant.RunId;
            _editOp=AdminWorkbenchWire.NewOperationId(_editRun);
            SendEditor(AdminWorkbenchPhase.Prepare,action,data,_editOp,run:_editRun);
        }
        private void ConfirmEditor()
        {
            if(_editPreview==Guid.Empty||!EditorScopeReady||EditorUncertain||_editReceipts.Count>=16)return;
            if(_editAction==AdminObjectEditWire.Move)
            {
                if(!_editChallenge.HasValue||!TryEditorSurface(_editChallenge.Value.Pose.Target,_editChallenge.Value.Pose.Position,_editChallenge.Value.Pose.Rotation,
                    out byte support,out Vector3 hit,out Vector3 normal))
                {_editPreview=Guid.Empty;ClearEditorGhost();_editMessage="Surface changed. Preview again.";Refresh();return;}
                var proof=new AdminObjectEditWire.SurfaceProof(_editChallenge.Value,support,hit,normal);
                SendEditor(AdminWorkbenchPhase.Query,AdminObjectEditWire.Surface,AdminObjectEditWire.EncodeProof(proof),run:_editRun);
                return;
            }
            SubmitEditorApply(true);
        }
        private void SubmitEditorApply(bool refresh)
        {
            if(_editPreview==Guid.Empty||!_editSource.HasValue||!EditorScopeReady||EditorUncertain||_editReceipts.Count>=16)return;
            _editReceipts.Add(_coop.Dedicated.AdminReceiptScopeKey,new EditorPendingReceipt{Op=_editOp,Run=_editRun,Action=_editAction,Target=_editSource.Value.Target});
            if(!SendEditor(AdminWorkbenchPhase.Apply,_editAction,Array.Empty<byte>(),_editOp,_editPreview,_editRun,refresh:false))
                _editMessage="Send outcome uncertain. Check the same receipt.";
            _editPreview=Guid.Empty;ClearEditorGhost();if(refresh)Refresh();
        }
        private void PollEditor()
        {
            if(_editPending==Guid.Empty)return;
            if(!_coop.Dedicated.AdminWorkbench.TryTake(_editPending,out var reply)){
                if(Time.realtimeSinceStartup<_editDeadline)return;
                _editPending=Guid.Empty;_editPreview=Guid.Empty;_editChallenge=null;ClearEditorGhost();
                _editMessage=EditorUncertain?"No receipt. Check the same operation.":"Request timed out. Inspect again.";return;
            }
            var phase=_editPhase;string action=_editPendingAction;_editPending=Guid.Empty;_editMessage=reply.Message;
            if(phase==AdminWorkbenchPhase.Query&&action==AdminObjectEditWire.Inspect&&reply.Code==AdminWorkbenchCode.Ok&&
                AdminObjectEditWire.Read(reply.Payload,out var s)&&s.Target.NumericId==_editRequestedId&&s.Target.MatchesWorld(_coop.Dedicated.WorldId,_coop.Dedicated.WorldEpoch))
            {
                _editSource=s;_editPosition=s.Position;_editRotation=s.Rotation;
                var unresolved=EditorReceipt;
                if(unresolved?.Action==AdminObjectEditWire.Move&&AdminObjectEditWire.MatchesMoveInspection(unresolved.Target,s))
                    unresolved.CheckedMove="Item #"+s.Target.NumericId+" rev "+s.Target.Revision+(s.Hidden?" remains quarantined":" is visible")+" at "+SpawnPositionText(s.Position);
            }
            if(phase==AdminWorkbenchPhase.Prepare&&reply.Code==AdminWorkbenchCode.Prepared&&reply.OperationId==_editOp&&reply.RunId==_editRun&&reply.ActionId==_editAction&&_editExpectedIntent!=null)
            {
                if(action==AdminObjectEditWire.Move&&AdminObjectEditWire.MatchesMovePreview(reply.Payload,_editExpectedIntent,_editRun,_editOp,out var c))
                {_editChallenge=c;_editPreview=reply.PreviewId;}
                else if(action==AdminObjectEditWire.Duplicate&&AdminObjectEditWire.MatchesDuplicatePreview(reply.Payload,_editExpectedIntent,out var sp))
                {_editDuplicatePreview=sp;_editPreview=reply.PreviewId;}
                else{_editPreview=Guid.Empty;_editMessage="Server preview did not match the selected intent.";ClearEditorGhost();}
            }
            if(phase==AdminWorkbenchPhase.Query&&action==AdminObjectEditWire.Surface)
            {
                if(reply.Code==AdminWorkbenchCode.Ok&&_editChallenge.HasValue&&_editPreview!=Guid.Empty&&
                    reply.Payload.SequenceEqual(AdminObjectEditWire.EncodeChallenge(_editChallenge.Value))&&
                    TryEditorSurface(_editChallenge.Value.Pose.Target,_editChallenge.Value.Pose.Position,_editChallenge.Value.Pose.Rotation,out _,out _,out _))
                    SubmitEditorApply(false);
                else{_editPreview=Guid.Empty;_editChallenge=null;ClearEditorGhost();_editMessage="Surface proof changed or expired. Preview again.";}
            }
            var receipt=EditorReceipt;
            if(receipt!=null&&(phase==AdminWorkbenchPhase.Apply||phase==AdminWorkbenchPhase.Status)&&reply.OperationId==receipt.Op&&reply.ActionId==receipt.Action)
            {
                if(ConfirmedEditorReceipt(reply,receipt)||phase==AdminWorkbenchPhase.Apply&&(reply.Code==AdminWorkbenchCode.Conflict||reply.Code==AdminWorkbenchCode.Invalid||reply.Code==AdminWorkbenchCode.Expired||reply.Code==AdminWorkbenchCode.Denied))
                {
                    _editReceipts.Remove(_coop.Dedicated.AdminReceiptScopeKey);_editSource=null;ClearEditorGhost();
                    if(reply.Code==AdminWorkbenchCode.Applied&&reply.ActionId==AdminObjectEditWire.Duplicate&&AdminSpawnWire.TryReadIds(reply.Payload,out var ids))_editMessage+=" New ID #"+ids[0];
                }
                else if(phase==AdminWorkbenchPhase.Status&&reply.Code==AdminWorkbenchCode.Unknown&&receipt.Action==AdminObjectEditWire.Duplicate&&
                    AdminSpawnWire.TryReadIds(reply.Payload,out var generic)&&generic.Length==1)
                    receipt.CheckedFactoryId=generic[0]; // authoritative same-operation read, not an Applied duplicate
            }
        }
        private static bool ConfirmedEditorReceipt(AdminWorkbenchReply reply,EditorPendingReceipt receipt)
        {
            if(reply.Code!=AdminWorkbenchCode.Applied)return false;
            return reply.ActionId==AdminObjectEditWire.Duplicate?
                AdminSpawnWire.TryReadIds(reply.Payload,out var ids)&&ids.Length==1:
                reply.ActionId==AdminObjectEditWire.Move&&AdminQuarantineWire.ReadTarget(reply.Payload,out var t)&&t.Id==receipt.Target.NumericId&&!t.Hidden&&
                    t.Revision==receipt.Target.Revision+1&&t.Life==receipt.Target.LifecycleRevision+1;
        }
        private void AcknowledgeCheckedEditorReceipt()
        {
            var r=EditorReceipt;if(r==null||r.CheckedFactoryId==0&&string.IsNullOrEmpty(r.CheckedMove))return;
            _editReceipts.Remove(_coop.Dedicated.AdminReceiptScopeKey);_editSource=null;ClearEditorGhost();
            _editMessage=(r.CheckedFactoryId!=0?"Factory record #"+r.CheckedFactoryId:r.CheckedMove)+" checked; original action not confirmed or undone.";Refresh();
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
            if(_editGhost!=null){ if(!_editSource.HasValue||!EditorWorldPose(_editSource.Value.Target,_editPosition,_editRotation,out var gp,out var gr,out _,out _))ClearEditorGhost(); else{_editGhost.transform.position=gp;_editGhost.transform.rotation=gr;} }
            if(AdminTypedText!=null)return "Enter exact test item ID:\n"+AdminTypedText;
            if(EditorReceipt is EditorPendingReceipt receipt)
            {
                if(receipt.Action==AdminObjectEditWire.Move)rows.Add(AdminEntry("Inspect exact item #"+receipt.Target.NumericId,AdminObjectEditWire.Inspect,()=>QueryEditor(receipt.Target.NumericId),idle));
                if(receipt.CheckedFactoryId!=0||!string.IsNullOrEmpty(receipt.CheckedMove))rows.Add(AdminEntry("Acknowledge checked result",AdminObjectEditWire.Inspect,AcknowledgeCheckedEditorReceipt,idle));
                primary=AdminEntry("Check same receipt",receipt.Action,()=>SendEditor(AdminWorkbenchPhase.Status,receipt.Action,Array.Empty<byte>(),receipt.Op,run:receipt.Run),idle);
                return "Previous operation uncertain. Do not retry blindly.\n"+(receipt.CheckedMove??_editMessage)+(receipt.CheckedFactoryId!=0?"\nFactory record #"+receipt.CheckedFactoryId+" (action unknown).":"");
            }
            if(_editReceipts.Count>=16)return "Too many unresolved receipts. Resolve an earlier authenticated-world receipt before editing.";
            if(_editPreview!=Guid.Empty){
                primary=AdminEntry("Confirm",_editAction,ConfirmEditor,idle);
                rows.Add(AdminEntry("Cancel",AdminObjectEditWire.Inspect,()=>{BackObjectEditor();Refresh();},idle));
                string Frame(AdminTargetRef target)=>target.VesselId==Guid.Empty?"Real shore":"Deck #"+target.BoatIndex+" g"+target.Generation+" / "+target.VesselId.ToString("N").Substring(0,8);
                if(_editChallenge.HasValue){var p=_editChallenge.Value.Pose;return "Restore #"+p.Target.NumericId+" / prefab "+p.Target.PrefabIndex+"\n"+Frame(p.Target)+" "+SpawnPositionText(p.Position)+
                    "\nRotation "+SpawnPositionText(p.Rotation.eulerAngles)+"\n"+_editMessage;}
                if(_editDuplicatePreview!=null&&_editSource.HasValue){var target=_editSource.Value.Target;var p=_editDuplicatePreview;return "Duplicate #"+target.NumericId+" / prefab "+target.PrefabIndex+
                    "\n"+Frame(target)+" "+SpawnPositionText(p.Positions[0])+"\nOwner: "+p.Owner+" (you), factory defaults, identity rotation.\n"+_editMessage;}
                return "Invalid preview.";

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
        private bool EditorWorldPose(AdminTargetRef t,Vector3 p,Quaternion q,out Vector3 position,out Quaternion rotation,out Transform hull,out Transform body)
        {
            hull=null;body=null;position=p;rotation=q;
            if(!CoordSpace.Ready||CoordSpace.ShiftingThisFrame)return false;
            if(t.VesselId==Guid.Empty){position=CoordSpace.RealToLocal(p);return true;}
            if(!_coop.Dedicated.Bubbles.TryGetKnownVesselState(t.BoatIndex,out var v)||v==null||v.VesselId!=t.VesselId||v.Generation!=t.Generation)return false;
            hull=BoatLocator.FindByIndex(t.BoatIndex);
            if(hull==null)return false;
            var rigidbody=BoatSync.FindBody(hull);
            if(rigidbody==null)return false;
            body=rigidbody.transform;
            // Canonical ItemRecord and restore manifests are saveable-body-local,
            // not hull-local like player support poses. Keep the two distinct.
            position=body.TransformPoint(p);rotation=body.rotation*q;return true;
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
        private bool EditorSurfaceClear(AdminTargetRef target,Vector3 p)=>TryEditorSurface(target,p,_editRotation,out _,out _,out _);
        private bool TryEditorSurface(AdminTargetRef target,Vector3 p,Quaternion proposedRotation,out byte support,out Vector3 hitPoint,out Vector3 hitNormal)
        {
            support=0;hitPoint=hitNormal=default;
            if(!SessionGateway.IsBubbleLeader()||!TryEditorTemplateBounds(target.PrefabIndex,out var box)||
                !EditorWorldPose(target,p,proposedRotation,out var point,out var rotation,out var hull,out var body))return false;
            var up=body==null?Vector3.up:body.up;
            var center=point+rotation*box.center;var half=box.extents+Vector3.one*.015f;
            float vertical=Mathf.Abs(Vector3.Dot(rotation*Vector3.right,up))*half.x+
                Mathf.Abs(Vector3.Dot(rotation*Vector3.up,up))*half.y+Mathf.Abs(Vector3.Dot(rotation*Vector3.forward,up))*half.z;
            // Require a known supporting surface close below the entire bounding box.
            if(!Physics.Raycast(center-up*vertical+.15f*up,-up,out var hit,.65f,Physics.AllLayers,QueryTriggerInteraction.Ignore)||
                hit.collider==null||hit.collider.GetComponentInParent<ShipItem>()!=null||Vector3.Dot(hit.normal,up)<.7f||hit.distance<.17f)return false;
            if(hit.collider.GetComponentInParent<NPCAnimations>()!=null||hit.collider.GetComponentInParent<NPCBoatController>()!=null||
                hit.collider.GetComponentInParent<OVRPlayerController>()!=null)return false;
            if(hull!=null){
                if(!hit.collider.transform.IsChildOf(hull)||body==null||hit.collider.attachedRigidbody==null||hit.collider.attachedRigidbody.transform!=body)return false;
                support=2;hitPoint=body.InverseTransformPoint(hit.point);hitNormal=body.InverseTransformDirection(hit.normal).normalized;
            }else{
                if(hit.collider.attachedRigidbody!=null||!(hit.collider is TerrainCollider)&&!hit.collider.gameObject.isStatic||
                    BoatLocator.FindAllBoats().Any(b=>b!=null&&hit.collider.transform.IsChildOf(b)))return false;
                support=1;hitPoint=CoordSpace.LocalToReal(hit.point);hitNormal=hit.normal.normalized;
            }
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
            ClearEditorGhost();if(!_editSource.HasValue||!TryEditorTemplateBounds(_editSource.Value.Target.PrefabIndex,out var bounds)||!EditorWorldPose(_editSource.Value.Target,_editPosition,_editRotation,out var p,out var q,out _,out _))return;
            var shader=Shader.Find("Sprites/Default");if(shader==null)return;
            _editGhost=new GameObject("Admin placement preview"){hideFlags=HideFlags.DontSave};
            _editGhost.transform.position=p;_editGhost.transform.rotation=q;
            // Keep the visual outside the gameplay hull hierarchy.
            var line=_editGhost.AddComponent<LineRenderer>();line.useWorldSpace=false;line.widthMultiplier=.022f;
            _editMaterial=new Material(shader){color=EditorSurfaceClear(_editSource.Value.Target,_editPosition)?Color.green:Color.red,hideFlags=HideFlags.DontSave};line.material=_editMaterial;
            var lo=bounds.min;var hi=bounds.max;
            Vector3 a=lo,b=new Vector3(hi.x,lo.y,lo.z),c=new Vector3(hi.x,lo.y,hi.z),d=new Vector3(lo.x,lo.y,hi.z),h=Vector3.up*bounds.size.y;
            var vertices=new[]{a,b,c,d,a,a+h,b+h,b,b+h,c+h,c,c+h,d+h,d,d+h,a+h};
            line.positionCount=vertices.Length;line.SetPositions(vertices);
        }
    }
}
