using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        private string _spawnSearch="", _spawnStatus="";
        private bool _spawnOnly;
        private int _spawnPage, _spawnMenuPage, _spawnTotal;
        private AdminSpawnCatalogEntry[] _spawnRows=Array.Empty<AdminSpawnCatalogEntry>();
        private AdminSpawnCatalogEntry _spawnSelected;
        private AdminSpawnInput _spawnInput;
        private AdminSpawnPreview _spawnPreview;
        private Guid _spawnPending, _spawnPreviewId, _spawnOp, _spawnRun;
        private readonly Dictionary<string, AdminSpawnReceiptGuard> _spawnReceipts =
            new Dictionary<string, AdminSpawnReceiptGuard>(StringComparer.Ordinal);
        private AdminSpawnReceiptGuard _spawnReceipt = new AdminSpawnReceiptGuard();
        private bool _spawnReceiptScopeReady;
        private bool _spawnReceiptReview;
        private AdminWorkbenchPhase _spawnPendingPhase;
        private float _spawnTimeout;
        private uint[] _spawnResult;

        partial void RegisterAdminQuarantinePages(List<AdminPage> pages);
        partial void RegisterAdminEntityPages(List<AdminPage> pages)
        {
            pages.Add(new AdminPage("Spawn catalog",AdminSpawnWire.List,BuildAdminSpawn,ResetAdminSpawn,BeginAdminSpawn,BackAdminSpawn,AdminWindowSection.Objects));
            RegisterAdminQuarantinePages(pages);
        }

        private void BeginAdminSpawn()
        {
            var session=_coop.Dedicated;
            string scope=session?.AdminReceiptScopeKey??"";
            _spawnReceiptScopeReady=!string.IsNullOrEmpty(scope);
            if(_spawnReceiptScopeReady&&!_spawnReceipts.TryGetValue(scope,out _spawnReceipt))
            {
                if(_spawnReceipts.Count>=16)
                {
                    var discard=_spawnReceipts.FirstOrDefault(e=>!e.Value.Unresolved);
                    if(discard.Key!=null)_spawnReceipts.Remove(discard.Key);
                }
                if(_spawnReceipts.Count>=16)_spawnReceiptScopeReady=false;
                else _spawnReceipts.Add(scope,_spawnReceipt=new AdminSpawnReceiptGuard());
            }
            if(!_spawnReceiptScopeReady)_spawnReceipt=new AdminSpawnReceiptGuard();
            _spawnSearch="";_spawnOnly=false;_spawnPage=0;_spawnMenuPage=0;
            var preset=_nextLabSpawnPreset;
            _activeLabSpawnPreset=false;
            if(preset!=null && session?.AdminWorkbench.Grant?.IsLab==true &&
                _spawnReceiptScopeReady && !_spawnReceipt.Unresolved)
            {
                var input=AdminLabPresets.Input(preset);
                if(input!=null)
                {
                    _activeLabSpawnPreset=true; _spawnSelected=preset; _spawnInput=input;
                    PrepareAdminSpawn(); // Preview only; the normal confirmation and receipt path applies.
                    return;
                }
            }
            QueryAdminSpawn();
        }
        private void ResetAdminSpawn()
        {
            // Discard the ephemeral confirmation, never apply on leave. Preserve only a
            // previously submitted operation identity for explicit receipt recovery.
            _spawnStatus="";_spawnRows=Array.Empty<AdminSpawnCatalogEntry>();_spawnSelected=null;_spawnInput=null;
            _spawnPreview=null;_spawnPending=Guid.Empty;_spawnPreviewId=Guid.Empty;_spawnOp=Guid.Empty;
            _spawnRun=Guid.Empty;_spawnResult=null;_spawnTotal=0;_spawnReceiptReview=false;_activeLabSpawnPreset=false;
        }
        private bool BackAdminSpawn()
        {
            if(_spawnSelected==null&&_spawnResult==null&&_spawnPreview==null)return false;
            bool wasPreset=_activeLabSpawnPreset;
            _spawnPending=Guid.Empty;_spawnSelected=null;_spawnInput=null;_spawnPreview=null;_spawnResult=null;
            _spawnPreviewId=Guid.Empty;_spawnOp=Guid.Empty;_spawnStatus="";_activeLabSpawnPreset=false;
            return !wasPreset; // native Back closes a preset leaf; explicit catalog button opens its listing.
        }

        private bool SendAdminSpawn(AdminWorkbenchPhase phase, string action, byte[] payload, Guid operation=default,
            Guid preview=default,Guid run=default)
        {
            var client=_coop.Dedicated?.AdminWorkbench;
            if(client==null||!client.HasAction(action)||_spawnPending!=Guid.Empty)return false;
            var id=Guid.NewGuid();
            var req=new AdminWorkbenchRequest{RequestId=id,RunId=run==Guid.Empty?client.Grant.RunId:run,
                OperationId=operation,PreviewId=preview,Phase=phase,ActionId=action,Payload=payload??Array.Empty<byte>()};
            if(!client.Send(req)){_spawnStatus="Request could not be sent.";Refresh();return false;}
            _spawnPending=id;_spawnPendingPhase=phase;_spawnTimeout=Time.realtimeSinceStartup+8f;
            _spawnStatus="Waiting for server...";Refresh();return true;
        }
        private void QueryAdminSpawn()
        {
            _spawnRows=Array.Empty<AdminSpawnCatalogEntry>();_spawnMenuPage=0;
            SendAdminSpawn(AdminWorkbenchPhase.Query,AdminSpawnWire.List,AdminSpawnWire.EncodeList(_spawnSearch,_spawnPage,_spawnOnly));
        }

        private void PrepareAdminSpawn()
        {
            if(!_spawnReceiptScopeReady||_spawnReceipt.Unresolved||_spawnInput==null||_spawnSelected?.CanSpawn!=true)return;
            if(_activeLabSpawnPreset && _coop.Dedicated.AdminWorkbench.Grant?.IsLab!=true)return;
            _spawnRun=_coop.Dedicated.AdminWorkbench.Grant.RunId;_spawnOp=AdminWorkbenchWire.NewOperationId(_spawnRun);
            SendAdminSpawn(AdminWorkbenchPhase.Prepare,AdminSpawnWire.Spawn,AdminSpawnWire.EncodeSpawn(_spawnInput),_spawnOp,run:_spawnRun);
        }
        private void ConfirmAdminSpawn()
        {
            if(!_spawnReceiptScopeReady||_spawnPreview==null||_spawnPreviewId==Guid.Empty||_spawnPending!=Guid.Empty)return;
            if(_activeLabSpawnPreset && (_coop.Dedicated.AdminWorkbench.Grant?.IsLab!=true || !AdminLabPresets.MatchesShorePreview(_spawnPreview,_spawnInput)))return;
            if(!_spawnReceipt.Submit(_spawnOp,_spawnRun))return;
            if(!SendAdminSpawn(AdminWorkbenchPhase.Apply,AdminSpawnWire.Spawn,Array.Empty<byte>(),_spawnOp,_spawnPreviewId,_spawnRun))
                _spawnStatus="Submission uncertain. Check the same operation.";
            _spawnPreview=null;_spawnPreviewId=Guid.Empty;Refresh();
        }
        private void CheckAdminSpawnReceipt()
        {
            if(_spawnReceipt.Operation==Guid.Empty)return;
            SendAdminSpawn(AdminWorkbenchPhase.Status,AdminSpawnWire.Spawn,Array.Empty<byte>(),_spawnReceipt.Operation,run:_spawnReceipt.Run);
        }
        private void PollAdminSpawn()
        {
            if(_spawnPending==Guid.Empty)return;
            if(!_coop.Dedicated.AdminWorkbench.TryTake(_spawnPending,out var reply))
            {
                if(Time.realtimeSinceStartup<_spawnTimeout)return;
                _spawnPending=Guid.Empty;
                _spawnStatus=_spawnPendingPhase==AdminWorkbenchPhase.Apply?
                    "No receipt yet. Check last operation; do not spawn again.":"Request timed out. Refresh or check receipt.";
                return;
            }
            var phase=_spawnPendingPhase;_spawnPending=Guid.Empty;_spawnStatus=reply.Message;
            _spawnReceipt.Observe(phase,reply);
            if(phase==AdminWorkbenchPhase.Query&&reply.Code==AdminWorkbenchCode.Ok&&
                AdminSpawnWire.TryReadListReply(reply.Payload,out _spawnTotal,out var rows))
                _spawnRows=rows;
            else if(phase==AdminWorkbenchPhase.Prepare&&reply.Code==AdminWorkbenchCode.Prepared&&
                reply.OperationId==_spawnOp&&reply.RunId==_spawnRun&&reply.PreviewId!=Guid.Empty&&
                AdminSpawnWire.TryReadPreview(reply.Payload,out var preview)&&preview.Key==_spawnInput?.Key&&preview.Positions.Length==_spawnInput.Count)
            {
                if(_activeLabSpawnPreset && !AdminLabPresets.MatchesShorePreview(preview,_spawnInput))
                {_spawnPreview=null;_spawnPreviewId=Guid.Empty;_spawnStatus="Shore setup only. Stand on clear shore; preview again.";}
                else {_spawnPreview=preview;_spawnPreviewId=reply.PreviewId;_spawnStatus="Nothing created yet.";}
            }
            else if((phase==AdminWorkbenchPhase.Apply||phase==AdminWorkbenchPhase.Status)&&reply.Code==AdminWorkbenchCode.Applied&&
                AdminSpawnWire.TryReadIds(reply.Payload,out var ids))
            {_spawnResult=ids;_spawnStatus="Committed; check projection in world.";}
            else if(string.IsNullOrEmpty(_spawnStatus))_spawnStatus="Invalid or unavailable response.";
        }

        private string BuildAdminSpawn(List<Entry> rows,out Entry primary)
        {
            primary=default;PollAdminSpawn();
            var client=_coop.Dedicated.AdminWorkbench;
            bool busy=_spawnPending!=Guid.Empty, canWrite=_spawnReceiptScopeReady&&client.HasAction(AdminSpawnWire.Spawn);
            if(AdminTypedText!=null)return "Enter item/provider/ID search:\n"+AdminTypedText;
            if(_spawnReceipt.Unresolved)
            {
                if(_spawnReceiptReview)
                {
                    rows.Add(AdminEntry("Keep unresolved",AdminSpawnWire.List,()=>{_spawnReceiptReview=false;Refresh();}));
                    primary=AdminEntry("I checked; dismiss unknown",AdminSpawnWire.Spawn,()=>{
                        _spawnReceipt.DismissReviewed();_spawnReceiptReview=false;_spawnSelected=null;
                        _spawnInput=null;_spawnStatus="Prior outcome acknowledged, not confirmed.";Refresh();
                    },!busy);
                    return "Inspect the world first. Dismiss does not undo or prove the old spawn.\n"+_spawnStatus;
                }
                rows.Add(AdminEntry("Check same receipt",AdminSpawnWire.Spawn,CheckAdminSpawnReceipt,!busy));
                rows.Add(AdminEntry("Copy operation ID",AdminSpawnWire.List,()=>GUIUtility.systemCopyBuffer=_spawnReceipt.Operation.ToString("N")));
                primary=AdminEntry("Acknowledge after inspection",AdminSpawnWire.Spawn,()=>{_spawnReceiptReview=true;Refresh();},!busy);
                return "Previous spawn outcome is unresolved.\nDo not repeat it blindly.\n"+_spawnStatus;
            }
            if(_spawnResult!=null)
            {
                rows.Add(AdminEntry("Check receipt again",AdminSpawnWire.Spawn,CheckAdminSpawnReceipt,!busy));
                rows.Add(AdminEntry("Back to catalog",AdminSpawnWire.List,()=>{BackAdminSpawn();QueryAdminSpawn();}));
                primary=AdminEntry("Copy exact IDs",AdminSpawnWire.Spawn,()=>GUIUtility.systemCopyBuffer=string.Join(", ",_spawnResult.Select(id=>id.ToString()).ToArray()));
                return "Committed "+_spawnResult.Length+" item(s). IDs: "+_spawnResult[0]+
                    (_spawnResult.Length>1?" ... "+_spawnResult[_spawnResult.Length-1]:"")+"\n"+_spawnStatus;
            }
            if(_spawnPreview!=null)
            {
                var preview=_spawnPreview;var first=preview.Positions[0];var last=preview.Positions[preview.Positions.Length-1];
                var frame=preview.VesselId==Guid.Empty?"Real shore":"Local vessel "+preview.VesselId.ToString("N").Substring(0,8)+" g"+preview.Generation;
                rows.Add(AdminEntry("Cancel preview",AdminSpawnWire.List,()=>{_spawnPreview=null;_spawnPreviewId=Guid.Empty;_spawnStatus="Cancelled.";Refresh();}));
                primary=AdminEntry("Create "+preview.Positions.Length+" item(s)",AdminSpawnWire.Spawn,ConfirmAdminSpawn,!busy);
                return preview.Key+"\n"+frame+" | "+preview.Owner+"\n"+SpawnPositionText(first)+" to "+SpawnPositionText(last)+
                    "\nCanonical spacing checked, not terrain.\n"+_spawnStatus;
            }
            if(_spawnSelected!=null)
            {
                var e=_spawnSelected;
                if(_activeLabSpawnPreset && e.CanSpawn&&canWrite)
                {
                    primary=AdminEntry("Preview 3 public items on shore",AdminSpawnWire.Spawn,PrepareAdminSpawn,!busy);
                    rows.Add(AdminEntry("Back to catalog",AdminSpawnWire.List,()=>{BackAdminSpawn();QueryAdminSpawn();},!busy));
                }
                else if(e.CanSpawn&&canWrite)
                {
                    rows.Add(AdminEntry("Count: "+_spawnInput.Count+" (change)",AdminSpawnWire.Spawn,()=>{
                        _spawnInput.Count=(byte)(_spawnInput.Count==1?3:_spawnInput.Count==3?5:_spawnInput.Count==5?10:1);Refresh();
                    },!busy));
                    rows.Add(AdminEntry("Owner: "+_spawnInput.Owner,AdminSpawnWire.Spawn,()=>{
                        _spawnInput.Owner=(AdminSpawnOwner)(((int)_spawnInput.Owner+1)%3);Refresh();
                    },!busy));
                    primary=AdminEntry("Preview near me",AdminSpawnWire.Spawn,PrepareAdminSpawn,!busy);
                }
                else rows.Add(AdminEntry("Back to catalog",AdminSpawnWire.List,()=>{BackAdminSpawn();Refresh();}));
                return e.Label+" #"+e.NativeId+"\n"+e.Provider+" "+e.Version+"\n"+
                    (e.CanSpawn?(canWrite?"Qualified. Near accepted support.":"Read-only: creating items needs operator rights."):e.BlockedReason)+
                    "\n"+_spawnStatus;
            }
            var entries=new List<Entry>();
            entries.Add(AdminEntry("Search: "+(string.IsNullOrEmpty(_spawnSearch)?"all":_spawnSearch),AdminSpawnWire.List,()=>
                BeginAdminTyping(_spawnSearch,value=>{_spawnSearch=value;_spawnPage=0;QueryAdminSpawn();},32),!busy));
            entries.Add(AdminEntry(_spawnOnly?"Show all":"Qualified only",AdminSpawnWire.List,()=>{
                _spawnOnly=!_spawnOnly;_spawnPage=0;QueryAdminSpawn();
            },!busy));
            if(_spawnReceipt.Operation!=Guid.Empty&&canWrite)
                entries.Add(AdminEntry("Last spawn receipt",AdminSpawnWire.Spawn,CheckAdminSpawnReceipt,!busy));
            foreach(var row in _spawnRows)
            {
                var captured=row;
                entries.Add(AdminWindowRecord(AdminEntry((captured.CanSpawn?"":"[View] ")+captured.Label+" #"+captured.NativeId,
                    AdminSpawnWire.List,()=>{
                        _spawnSelected=captured;_spawnInput=new AdminSpawnInput{Key=captured.Key};
                        _spawnStatus="";Refresh();
                    },!busy),captured.Category+" | "+captured.Provider+" "+captured.Version+" | "+(captured.CanSpawn?"Qualified":captured.BlockedReason)));
            }
            if(_spawnPage>0)entries.Add(AdminEntry("Previous catalog page",AdminSpawnWire.List,()=>{--_spawnPage;QueryAdminSpawn();},!busy));
            if((_spawnPage+1)*AdminSpawnWire.PageSize<_spawnTotal)
                entries.Add(AdminEntry("Next catalog page",AdminSpawnWire.List,()=>{++_spawnPage;QueryAdminSpawn();},!busy));
            entries.Add(AdminEntry("Refresh catalog",AdminSpawnWire.List,QueryAdminSpawn,!busy));
            PaginateEntries(entries,rows,ref _spawnMenuPage,delta=>{_spawnMenuPage+=delta;Refresh();});
            return _spawnTotal+" catalog entries. Page "+(_spawnPage+1)+"\n"+(_spawnReceiptScopeReady?_spawnStatus:"Read-only: receipt scope unavailable.");
        }

        private static string SpawnPositionText(Vector3 p)=>string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "({0:0.0},{1:0.0},{2:0.0})",p.x,p.y,p.z);
    }
}
