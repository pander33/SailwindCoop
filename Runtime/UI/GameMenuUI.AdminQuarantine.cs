using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        private string _qText="",_qStatus="";
        private AdminQuarantineWire.Target _qTarget;
        private Guid _qPending,_qPreview,_qOp,_qRun;
        private uint _qQuery;
        private float _qUntil;
        private bool _qInspected,_qCanPrepare,_qReviewed;
        private AdminWorkbenchPhase _qPhase;
        private readonly Dictionary<string,AdminQuarantineReceiptGate> _qScopes=new Dictionary<string,AdminQuarantineReceiptGate>();
        private AdminQuarantineReceiptGate _qGate;

        partial void RegisterAdminQuarantinePages(List<AdminPage> pages)=>
            pages.Add(new AdminPage("Item quarantine",AdminQuarantineWire.Inspect,BuildVaultPage,ResetVaultPage,OpenVaultPage,BackVaultPage,AdminWindowSection.Objects));
        private void OpenVaultPage()
        {
            var s=_coop.Dedicated;ResetVaultPage();
            string scope=s?.AdminReceiptScopeKey??"";
            if(string.IsNullOrEmpty(scope)){_qStatus="Authenticated world identity required for receipt recovery.";return;}
            if(!_qScopes.TryGetValue(scope,out _qGate)){
                if(_qScopes.Count>=16){
                    var old=_qScopes.FirstOrDefault(e=>!e.Value.Unresolved);
                    if(old.Key!=null)_qScopes.Remove(old.Key);
                }
                if(_qScopes.Count<16)_qScopes.Add(scope,_qGate=new AdminQuarantineReceiptGate());
            }
            if(_qGate?.Unresolved==true){_qText=_qGate.Target.Id.ToString();_qStatus="Check the submitted operation before taking another action.";}
            else QueryVault(0);
        }
        private void ResetVaultPage()
        {
            _qPending=_qPreview=_qOp=_qRun=Guid.Empty;_qTarget=default;_qInspected=_qCanPrepare=_qReviewed=false;
            _qStatus=_qText="";_qGate=null;
        }
        private bool BackVaultPage()
        {
            if(_qPreview==Guid.Empty)return false;
            _qPreview=_qOp=_qRun=Guid.Empty;_qCanPrepare=false;_qStatus="Cancelled. Inspect again.";return true;
        }
        private bool SendVault(AdminWorkbenchPhase phase,string action,byte[] payload,Guid op=default,Guid preview=default,Guid run=default)
        {
            var c=_coop.Dedicated?.AdminWorkbench;if(c==null||!c.HasAction(action)||_qPending!=Guid.Empty)return false;
            var req=new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),RunId=run==Guid.Empty?c.Grant.RunId:run,
                OperationId=op,PreviewId=preview,ActionId=action,Phase=phase,Payload=payload??Array.Empty<byte>()};
            if(!c.Send(req)){_qStatus="Request was not sent.";Refresh();return false;}
            _qPending=req.RequestId;_qPhase=phase;_qUntil=Time.realtimeSinceStartup+8f;_qStatus="Waiting for server...";Refresh();return true;
        }
        private void QueryVault(uint id)
        {
            _qQuery=id;_qCanPrepare=_qInspected=false;_qPreview=Guid.Empty;
            SendVault(AdminWorkbenchPhase.Query,AdminQuarantineWire.Inspect,AdminQuarantineWire.TargetBytes(new AdminQuarantineWire.Target(id,0,0,false)));
        }
        private string VaultAction=>_qTarget.Hidden?AdminQuarantineWire.Restore:AdminQuarantineWire.Hide;
        private void PrepareVault()
        {
            if(_qGate==null||_qGate.Unresolved||!_qCanPrepare||!_qInspected)return;
            _qRun=_coop.Dedicated.AdminWorkbench.Grant.RunId;_qOp=AdminWorkbenchWire.NewOperationId(_qRun);
            SendVault(AdminWorkbenchPhase.Prepare,VaultAction,AdminQuarantineWire.TargetBytes(_qTarget),_qOp,run:_qRun);
        }
        private void ConfirmVault()
        {
            if(_qGate==null||_qGate.Unresolved||_qPreview==Guid.Empty||_qPending!=Guid.Empty)return;
            if(SendVault(AdminWorkbenchPhase.Apply,VaultAction,Array.Empty<byte>(),_qOp,_qPreview,_qRun)){
                _qGate.Submit(_qRun,_qOp,VaultAction,_qTarget);_qPreview=Guid.Empty;_qCanPrepare=false;_qReviewed=false;
            }
        }
        private void PollVault()
        {
            if(_qPending==Guid.Empty)return;
            if(!_coop.Dedicated.AdminWorkbench.TryTake(_qPending,out var reply)){
                if(Time.realtimeSinceStartup<_qUntil)return;
                _qPending=Guid.Empty;_qPreview=Guid.Empty;_qStatus=_qGate?.Unresolved==true?
                    "No receipt. Check the same operation; do not repeat it.":"Request timed out. Inspect again.";return;
            }
            var phase=_qPhase;_qPending=Guid.Empty;_qStatus=reply.Message;
            if(phase==AdminWorkbenchPhase.Query){
                bool valid=AdminQuarantineWire.ReadTarget(reply.Payload,out var t)&&t.Id==_qQuery&&t.Id>0&&t.Revision>0&&t.Life>0;
                _qInspected=valid;_qTarget=valid?t:default;_qCanPrepare=valid&&reply.Code==AdminWorkbenchCode.Ok;
                bool absent=reply.Code==AdminWorkbenchCode.Unsupported&&t.Id==_qQuery&&t.Id!=0&&t.Revision==0&&t.Life==0;
                if(_qGate?.Unresolved==true&&(valid||absent)&&_qGate.Target.Id==t.Id)_qReviewed=true;
            }
            if(phase==AdminWorkbenchPhase.Prepare){
                bool exact=AdminQuarantineWire.ReadTarget(reply.Payload,out var t)&&t.Id==_qTarget.Id&&t.Hidden==_qTarget.Hidden&&
                    t.Revision==_qTarget.Revision&&t.Life==_qTarget.Life;
                _qPreview=reply.Code==AdminWorkbenchCode.Prepared&&exact?reply.PreviewId:Guid.Empty;
                _qCanPrepare=false;
            }
            if(_qGate!=null&&(phase==AdminWorkbenchPhase.Apply||phase==AdminWorkbenchPhase.Status)){
                _qGate.Observe(phase,reply);_qCanPrepare=false;_qInspected=false;
            }
        }
        private string BuildVaultPage(List<Entry> rows,out Entry primary)
        {
            primary=default;PollVault();bool idle=_qPending==Guid.Empty;
            if(AdminTypedText!=null)return "Enter exact numeric item ID:\n"+AdminTypedText;
            if(_qGate?.Unresolved==true){
                var g=_qGate;
                primary=AdminEntry("Check same receipt",g.Action,()=>SendVault(AdminWorkbenchPhase.Status,g.Action,
                    Array.Empty<byte>(),g.Operation,run:g.Run),idle);
                rows.Add(AdminEntry("Inspect #"+g.Target.Id,AdminQuarantineWire.Inspect,()=>QueryVault(g.Target.Id),idle));
                if(_qReviewed)rows.Add(AdminEntry("Acknowledge inspected result",AdminQuarantineWire.Inspect,()=>{
                    g.DismissAfterInspection(g.Target.Id);_qReviewed=_qCanPrepare=false;_qStatus="Acknowledged. Inspect again before a new operation.";Refresh();},idle));
                return "Receipt pending for #"+g.Target.Id+"\n"+g.Operation.ToString("N")+"\n"+_qStatus;
            }
            if(_qPreview!=Guid.Empty){
                primary=AdminEntry(_qTarget.Hidden?"Confirm restore":"Confirm quarantine",VaultAction,ConfirmVault,idle);
                rows.Add(AdminEntry("Cancel",AdminQuarantineWire.Inspect,()=>{BackVaultPage();Refresh();},idle));
                return _qStatus;
            }
            rows.Add(AdminEntry("Item ID: "+(_qText==""?"select":_qText),AdminQuarantineWire.Inspect,
                ()=>BeginAdminTyping(_qText,value=>{
                    _qText=value;if(uint.TryParse(value,out uint id)&&id>0&&id<=int.MaxValue)QueryVault(id);
                    else{_qInspected=_qCanPrepare=false;_qStatus="Invalid item ID.";Refresh();}
                },10),idle));
            rows.Add(AdminEntry("My test IDs",AdminQuarantineWire.Inspect,()=>QueryVault(0),idle));
            if(_qInspected&&_qCanPrepare&&_qGate!=null&&_coop.Dedicated.AdminWorkbench.HasAction(VaultAction))
                primary=AdminEntry(_qTarget.Hidden?"Preview restore":"Preview quarantine",VaultAction,PrepareVault,idle);
            return string.IsNullOrEmpty(_qStatus)?"Only your loose test items. No permanent deletion.":_qStatus;
        }
    }
}
