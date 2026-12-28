using System;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    // Status sends the *originating* durable operation/run but the authenticated
    // server reply names its *current* workbench run. Only the exact request and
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
