using System;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    // Transport bridge owns grant lifetime, correlation and link reset.
    internal sealed partial class AdminWorkbenchClient
    {
        internal AdminWorkbenchReply Grant => ActiveGrant();
        internal bool CanOpen => Grant != null;
        internal bool HasAction(string actionId) => Array.IndexOf(Grant?.Actions ?? Array.Empty<string>(), actionId) >= 0;

        internal bool Send(AdminWorkbenchRequest request)
        {
            bool sent = false;
            SendCore(request, ref sent);
            return sent;
        }

        internal bool TryTake(Guid requestId, out AdminWorkbenchReply reply)
        {
            reply = null;
            TakeCore(requestId, ref reply);
            return reply != null;
        }

        internal void RefreshCapabilities() => RefreshCore();

        private AdminWorkbenchReply ActiveGrant()
        {
            AdminWorkbenchReply grant = null;
            GrantCore(ref grant);
            return grant;
        }

        partial void GrantCore(ref AdminWorkbenchReply grant);
        partial void SendCore(AdminWorkbenchRequest request, ref bool sent);
        partial void TakeCore(Guid requestId, ref AdminWorkbenchReply reply);
        partial void RefreshCore();
    }

    public sealed partial class DedicatedClientSession
    {
        internal AdminWorkbenchClient AdminWorkbench { get; } = new AdminWorkbenchClient();
    }
}
