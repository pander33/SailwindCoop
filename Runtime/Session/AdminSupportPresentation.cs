using System;
using SailwindCoop.Net;
using K=SailwindCoop.Net.AdminSupportWire.Kind;

namespace SailwindCoop.Runtime
{
    // One current invitation, independent from transient informational notices.
    // The displayed choice and its token are inseparable until a matching outcome or expiry.
    internal sealed class AdminSupportPresentation
    {
        private Guid _token;
        private string _invitation="";
        private float _until;
        private bool _waiting;
        internal string LastMessage {get;private set;}="";
        internal bool HelpOpen {get;private set;}

        internal Guid Invitation(float now)=>now<_until?_token:Guid.Empty;
        internal string InvitationText(float now)=>Invitation(now)!=Guid.Empty?_invitation:"";
        internal bool WaitingForChoice(float now)=>Invitation(now)!=Guid.Empty&&_waiting;
        private void ClearInvitation(){_token=Guid.Empty;_invitation="";_until=0;_waiting=false;}
        internal void Reset(){ClearInvitation();LastMessage="";HelpOpen=false;}
        internal void Expire(float now){
            if(_token==Guid.Empty||now<_until)return;
            bool pending=_waiting;
            ClearInvitation();LastMessage=pending?"Teleport result not confirmed. Check your current position.":"Admin invitation expired.";
        }
        internal bool MarkChoiceSent(Guid token,float now){
            if(token==Guid.Empty||token!=Invitation(now)||_waiting)return false;
            _waiting=true;
            _until=Math.Max(_until,now+15f); // preserve an in-flight consent through the final ACK window
            return true;
        }

        // Returns just the new toast, or null for a malformed/stale message. The menu
        // separately reads InvitationText; even valid unrelated notices cannot replace it.
        internal string Observe(AdminSupportWire.Frame frame,float now)
        {
            if(frame==null)return null;
            Expire(now);
            if(frame.Type==K.Invite){
                if(frame.Token==Guid.Empty||string.IsNullOrWhiteSpace(frame.Text)||frame.Token==_token)return null;
                _token=frame.Token;_invitation=frame.Text;_until=now+60f;_waiting=false;
                LastMessage=frame.Text+" Respond in Co-op.";return LastMessage;
            }
            if(frame.Token!=Guid.Empty){
                if(frame.Type!=K.Result||frame.Token!=Invitation(now))return null;
                ClearInvitation();LastMessage=frame.Text;return LastMessage;
            }
            switch(frame.Type){
                case K.HelpOpen:HelpOpen=true;break;
                case K.HelpClosed:HelpOpen=false;break;
                case K.Notice:case K.Warning:case K.Result:break;
                default:return null;
            }
            LastMessage=(frame.Type==K.Warning?"Admin warning: ":"")+frame.Text;return LastMessage;
        }
    }

    // A native self-teleport starts only after the menu has released its input owner.
    // The immutable Apply must be the one reviewed, with a receipt installed before sending.
    internal enum AdminTeleportHandoffResult { Unavailable, NativeNotReady, Sent, Uncertain }
    internal static class AdminTeleportHandoff
    {
        internal static AdminTeleportHandoffResult Dispatch(AdminWorkbenchRequest request,string expectedAction,bool contextReady,
            Func<Guid,Guid,bool> expect,Action<AdminSupportSubmission> remember,Func<AdminWorkbenchRequest,bool> send,Action<Guid> forget)
        {
            if(!contextReady||request==null||request.Phase!=AdminWorkbenchPhase.Apply||request.ActionId!=expectedAction||
                request.RequestId==Guid.Empty||request.PreviewId==Guid.Empty||request.Payload==null||request.Payload.Length!=0||
                !AdminWorkbenchWire.IsOperationForRun(request.OperationId,request.RunId))return AdminTeleportHandoffResult.Unavailable;
            try{if(!expect(request.OperationId,request.RunId))return AdminTeleportHandoffResult.NativeNotReady;}
            catch{forget(request.OperationId);return AdminTeleportHandoffResult.NativeNotReady;}
            // Register the existing technical receipt before transport; a thrown/uncertain Send
            // never grants permission to repeat the operation with a fresh ID.
            try{remember(new AdminSupportSubmission(request.OperationId,request.RunId,request.PreviewId,request.ActionId));}
            catch{forget(request.OperationId);return AdminTeleportHandoffResult.Unavailable;}
            try{if(send(request))return AdminTeleportHandoffResult.Sent;}
            catch{ /* outcome unknown */ }
            forget(request.OperationId);return AdminTeleportHandoffResult.Uncertain;
        }
    }

    // The existing AWB technical submission, not a local operation history.
    // Only an explicit Status=Unknown permits the user's subsequent reviewed local discard.
    internal sealed class AdminSupportSubmission
    {
        internal readonly Guid Operation,Run,Preview;
        internal readonly string Action;
        internal bool MayDismiss {get;private set;}
        internal AdminSupportSubmission(Guid operation,Guid run,Guid preview,string action){Operation=operation;Run=run;Preview=preview;Action=action;}
        internal void BeginStatus()=>MayDismiss=false;

        // Scope/ACL errors originate before receipt lookup and omit the original
        // preview. Do not interpret them as a no-mutation verdict. A committed
        // durable status may omit the preview, but is still operation/actor-correlated.
        internal bool Observe(AdminWorkbenchPhase phase,AdminWorkbenchCode code,bool receivedFromServer,Guid replyPreview){
            MayDismiss=receivedFromServer&&phase==AdminWorkbenchPhase.Status&&code==AdminWorkbenchCode.Unknown;
            if(!receivedFromServer||(phase!=AdminWorkbenchPhase.Apply&&phase!=AdminWorkbenchPhase.Status))return false;
            if(code==AdminWorkbenchCode.Applied)return true;
            if(Preview==Guid.Empty||replyPreview!=Preview)return false;
            return code==AdminWorkbenchCode.Conflict||code==AdminWorkbenchCode.Denied||
                code==AdminWorkbenchCode.Unsupported||code==AdminWorkbenchCode.Invalid||
                code==AdminWorkbenchCode.Expired||code==AdminWorkbenchCode.Failed;
        }
    }
}
