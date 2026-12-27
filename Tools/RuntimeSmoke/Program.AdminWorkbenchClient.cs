using System;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static void TestAdminWorkbenchClientLifecycle()
    {
        bool live=true;
        long ticket=1;
        float now=0;
        var run=Guid.NewGuid();
        AdminWorkbenchRequest queued=null;
        var client=new AdminWorkbenchClient(()=>live,()=>ticket,()=>now, packet=>AdminWorkbenchWire.TryReadRequest(packet,out queued));
        Assert(!client.CanOpen && !client.HasAction("test.write"),"no admin menu before authenticated discovery");
        client.RefreshCapabilities();
        Assert(queued.Phase==AdminWorkbenchPhase.Discover,"capability discovery is a distinct typed request");
        var discover=queued;
        void Reply(AdminWorkbenchRequest r, AdminWorkbenchCode code, AdminWorkbenchRole role=AdminWorkbenchRole.None, string[] actions=null,
            Guid otherRun=default(Guid))
        {
            client.Receive(AdminWorkbenchWire.PackReply(new AdminWorkbenchReply(code) {
                RequestId=r.RequestId, OperationId=r.OperationId, ActionId=r.ActionId, PreviewId=r.PreviewId,
                RunId=otherRun==Guid.Empty?run:otherRun, Role=role, Actions=actions??Array.Empty<string>() }));
        }
        Reply(new AdminWorkbenchRequest { RequestId=Guid.NewGuid() }, AdminWorkbenchCode.Ok, AdminWorkbenchRole.Owner,new[]{"test.write"});
        Assert(!client.CanOpen,"unsolicited grant never opens the menu");
        Reply(discover,AdminWorkbenchCode.Ok,AdminWorkbenchRole.Operator,new[]{"test.write"});
        Assert(client.CanOpen && client.HasAction("test.write"),"matching grant opens allowed actions");
        var apply=new AdminWorkbenchRequest { Phase=AdminWorkbenchPhase.Apply, ActionId="test.write",
            OperationId=Guid.NewGuid(), PreviewId=Guid.NewGuid() };
        Assert(client.Send(apply) && queued.RunId==run && queued.RequestId==apply.RequestId,"apply is correlated and run-bound");
        Reply(apply,AdminWorkbenchCode.Applied,otherRun:Guid.NewGuid());
        Assert(!client.TryTake(apply.RequestId,out _),"reply from another run is dropped");
        now=10.1f;
        Assert(!client.CanOpen,"grant lifetime bounded even without a receive");
        now=12.1f;
        Assert(client.TryTake(apply.RequestId,out var uncertain) && uncertain.Code==AdminWorkbenchCode.Unknown &&
            uncertain.OperationId==apply.OperationId,"lost ACK is a terminal uncertain result, never silent success");
        Assert(!client.TryTake(apply.RequestId,out _),"request outcome consumed only once");
        client.RefreshCapabilities();
        var refresh=queued;
        now=15f;
        Reply(refresh,AdminWorkbenchCode.Denied);
        Assert(!client.CanOpen,"denied refresh clears cached grant and requests");
        now=18f;
        client.RefreshCapabilities();
        var delayed=queued;
        now=28.1f;
        Reply(delayed,AdminWorkbenchCode.Ok,AdminWorkbenchRole.Owner,new[]{"test.write"});
        Assert(!client.CanOpen,"a delayed reply cannot renew an expired grant from its receive time");
        client.RefreshCapabilities();
        Reply(queued,AdminWorkbenchCode.Ok,AdminWorkbenchRole.Operator,new[]{"test.write"});
        Assert(client.CanOpen,"fresh grant recovered");
        var revocationRace = new AdminWorkbenchRequest { Phase=AdminWorkbenchPhase.Apply, ActionId="test.write",
            OperationId=Guid.NewGuid(), PreviewId=Guid.NewGuid() };
        Assert(client.Send(revocationRace), "second mutation has a correlated operation ID");
        now=31.2f;
        client.RefreshCapabilities();
        Reply(queued, AdminWorkbenchCode.Denied);
        Assert(!client.CanOpen && client.TryTake(revocationRace.RequestId, out var revokedUncertain) &&
            revokedUncertain.Code==AdminWorkbenchCode.Unknown && revokedUncertain.OperationId==revocationRace.OperationId,
            "revoked grant invalidates controls but does not erase the unresolved mutation identity");
        now=35f;
        client.RefreshCapabilities();
        Reply(queued,AdminWorkbenchCode.Ok,AdminWorkbenchRole.Operator,new[]{"test.write"});
        Assert(client.CanOpen,"grant restored before testing reconnect");
        ticket++;
        Assert(!client.CanOpen,"reconnect generation clears grant");
        live=false;
        queued=null;
        client.RefreshCapabilities();
        Assert(queued==null && !client.Send(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Discover}),"unpublished or unsupported session sends nothing");
    }
}
