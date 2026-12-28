using System;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    internal enum AdminRosterMoveDispatchResult { Unavailable, Sent, Uncertain }
    internal static class AdminRosterMoveHandoff
    {
        // The prepared Apply is immutable across the native modal close. Installing
        // the same existing receipt before transport prevents blind repeat on a lost ACK.
        internal static AdminRosterMoveDispatchResult Dispatch(AdminWorkbenchRequest request,string expectedAction,bool contextReady,
            Action<AdminSupportSubmission> remember,Func<AdminWorkbenchRequest,bool> send)
        {
            if(!contextReady||request==null||request.Phase!=AdminWorkbenchPhase.Apply||request.ActionId!=expectedAction||
                request.RequestId==Guid.Empty||request.PreviewId==Guid.Empty||request.Payload==null||request.Payload.Length!=0||
                !AdminWorkbenchWire.IsOperationForRun(request.OperationId,request.RunId))return AdminRosterMoveDispatchResult.Unavailable;
            try{remember(new AdminSupportSubmission(request.OperationId,request.RunId,request.PreviewId,request.ActionId));}
            catch{return AdminRosterMoveDispatchResult.Unavailable;}
            try{if(send(request))return AdminRosterMoveDispatchResult.Sent;}
            catch{ /* outcome unknown; the technical receipt remains */ }
            return AdminRosterMoveDispatchResult.Uncertain;
        }
    }

    // Status sends the originating durable operation/run but the authenticated
    // server reply names its current workbench run. Only the exact request and
    // current same-world/actor scope can consume the retained technical receipt.
    internal static class AdminRosterReceiptReply
    {
        internal static bool Correlates(AdminSupportSubmission receipt,AdminWorkbenchPhase phase,
            Guid requestId,Guid requestedGrantRun,Guid currentGrantRun,string requestedScope,string currentScope,
            AdminWorkbenchReply reply,bool receivedFromServer)
        {
            return receivedFromServer&&receipt!=null&&reply!=null&&requestId!=Guid.Empty&&
                !string.IsNullOrEmpty(requestedScope)&&string.Equals(requestedScope,currentScope,StringComparison.Ordinal)&&
                requestedGrantRun!=Guid.Empty&&currentGrantRun==requestedGrantRun&&reply.RunId==currentGrantRun&&
                reply.RequestId==requestId&&reply.OperationId==receipt.Operation&&reply.ActionId==receipt.Action&&
                (phase==AdminWorkbenchPhase.Status||phase==AdminWorkbenchPhase.Apply&&receipt.Run==requestedGrantRun);
        }
    }
}
