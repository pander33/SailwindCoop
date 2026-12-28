using System;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    // One temporary snapshot of the preceding landing/save obligation while
    // a NEW Apply is outstanding. No replay or operation history.
    internal sealed class AdminFreeFlightAttempt<T> where T:class
    {
        internal T SettlingSession, UsedSession;
        internal Guid SettlingToken;
        internal long Join,UsedJoin;
        internal ulong World;
        internal uint Epoch;
        internal string Action;
        internal bool Noclip,Recalled;
        private bool _cancelRequested;

        internal void RequestCancel()=>_cancelRequested=true;

        internal bool TryApplied(AdminWorkbenchReply reply,bool receivedFromServer,Guid attempted,string expectedAction,out bool startNative)
        {
            startNative=false;
            if(!receivedFromServer||reply==null||attempted==Guid.Empty||reply.OperationId!=attempted||
                reply.ActionId!=expectedAction||reply.Code!=AdminWorkbenchCode.Applied||
                reply.Payload?.Length!=16||new Guid(reply.Payload)!=attempted)return false;
            startNative=!_cancelRequested;
            return true;
        }

        internal bool TryRejected(AdminWorkbenchReply reply,bool receivedFromServer,Guid attempted,string expectedAction,
            out AdminFreeFlightAttempt<T> previous)
        {
            previous=null;
            // LIVE Apply has only one mutation point, before returning Applied.
            // These exact correlated server replies prove it was not reached.
            // Synthetic/lost receipts, partial/unknown results and failed local
            // transport must keep the new token's ordinary landing fence.
            if(!receivedFromServer||reply==null||attempted==Guid.Empty||reply.OperationId!=attempted||
                reply.ActionId!=expectedAction||
                (reply.Code!=AdminWorkbenchCode.Expired&&reply.Code!=AdminWorkbenchCode.Conflict&&reply.Code!=AdminWorkbenchCode.Denied))
                return false;
            previous=this;
            return true;
        }
    }
}