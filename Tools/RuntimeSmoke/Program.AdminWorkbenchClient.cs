using System;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static void TestAdminFreeFlightRejectedApply()
    {
        var connection=new object();long ticket=1;float now=0;
        var run=Guid.NewGuid();const string action="body.live.free";
        AdminWorkbenchRequest queued=null;
        var client=new AdminWorkbenchClient(()=>true,()=>ticket,()=>now,p=>AdminWorkbenchWire.TryReadRequest(p,out queued));
        client.RefreshCapabilities();
        client.Receive(AdminWorkbenchWire.PackReply(new AdminWorkbenchReply(AdminWorkbenchCode.Ok){
            RequestId=queued.RequestId,RunId=run,Role=AdminWorkbenchRole.Owner,Actions=new[]{action}}));
        var op=AdminWorkbenchWire.NewOperationId(run);
        var apply=new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,RunId=run,ActionId=action,OperationId=op,PreviewId=Guid.NewGuid()};
        Assert(client.Send(apply),"real correlated Apply attempt");
        var first=new AdminFreeFlightAttempt<object>();
        client.Receive(AdminWorkbenchWire.PackReply(new AdminWorkbenchReply(AdminWorkbenchCode.Expired){
            RequestId=apply.RequestId,OperationId=op,ActionId=action,RunId=run,PreviewId=apply.PreviewId}));
        Assert(client.TryTake(apply.RequestId,out var reply,out bool server)&&first.TryRejected(reply,server,op,action,out var cleared)&&
            cleared.SettlingSession==null&&cleared.UsedSession==null,"expired first-ever attempt has no touchdown/teleport block or exact save requirement");
        var priorToken=Guid.NewGuid();
        var previous=new AdminFreeFlightAttempt<object>{SettlingSession=connection,UsedSession=connection,
            SettlingToken=priorToken,UsedJoin=ticket,Join=ticket,World=123,Epoch=3,Action=action,Noclip=true,Recalled=true};
        // A second Apply is queued while the previous grant is still
        // settling; Stop/Home comes before the exact expired response.
        var restart=new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,RunId=run,ActionId=action,
            OperationId=AdminWorkbenchWire.NewOperationId(run),PreviewId=Guid.NewGuid()};
        Assert(client.Send(restart),"new correlated restart while previous lease settles");
        previous.RequestCancel();
        client.Receive(AdminWorkbenchWire.PackReply(new AdminWorkbenchReply(AdminWorkbenchCode.Expired){
            RequestId=restart.RequestId,OperationId=restart.OperationId,ActionId=action,RunId=run,PreviewId=restart.PreviewId}));
        Assert(client.TryTake(restart.RequestId,out reply,out server),"cancel preserves late exact server reply");
        op=restart.OperationId;
        Assert(previous.TryRejected(reply,server,op,action,out var restored)&&ReferenceEquals(restored.SettlingSession,connection)&&
            ReferenceEquals(restored.UsedSession,connection)&&restored.SettlingToken==priorToken&&restored.UsedJoin==ticket&&restored.Epoch==3&&restored.Recalled,
            "canceled rejected restart retains previous exact landing and same-owner final-pose obligation");
        var accepted=new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,RunId=run,ActionId=action,
            OperationId=AdminWorkbenchWire.NewOperationId(run),PreviewId=Guid.NewGuid()};
        Assert(client.Send(accepted),"new correlated Apply");
        var canceled=new AdminFreeFlightAttempt<object>();
        canceled.RequestCancel();
        client.Receive(AdminWorkbenchWire.PackReply(new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"",accepted.OperationId.ToByteArray()){
            RequestId=accepted.RequestId,OperationId=accepted.OperationId,ActionId=action,RunId=run,PreviewId=accepted.PreviewId}));
        Assert(client.TryTake(accepted.RequestId,out var appliedReply,out var appliedFromServer)&&
            canceled.TryApplied(appliedReply,appliedFromServer,accepted.OperationId,action,out bool capture)&&!capture&&
            !canceled.TryRejected(appliedReply,appliedFromServer,accepted.OperationId,action,out _),
            "successful late Apply after Stop retains its new token for ordinary touchdown, never native capture");
        Assert(new AdminFreeFlightAttempt<object>().TryApplied(appliedReply,appliedFromServer,accepted.OperationId,action,out capture)&&capture,
            "a normal confirmed uncanceled flight still starts");
        Assert(!canceled.TryApplied(appliedReply,false,accepted.OperationId,action,out capture)&&!capture,
            "unknown/unverified late success never starts native movement");
        foreach(var code in new[]{AdminWorkbenchCode.Unknown,AdminWorkbenchCode.Pending,AdminWorkbenchCode.Partial,AdminWorkbenchCode.Applied,AdminWorkbenchCode.Failed})
        {
            reply.Code=code;
            Assert(!previous.TryRejected(reply,true,op,action,out _),"ambiguous or successful result cannot retire the new token "+code);
        }
        reply.Code=AdminWorkbenchCode.Expired;
        Assert(!previous.TryRejected(reply,false,op,action,out _)&&!previous.TryRejected(reply,true,Guid.NewGuid(),action,out _)&&
            !previous.TryRejected(reply,true,op,"different.action",out _),"synthetic or wrong exact receipt cannot clear flight state");
    }

    private static void TestAdminWorkbenchClientLifecycle()
    {
        Guid world=Guid.NewGuid(), owner=Guid.NewGuid();
        var key=new byte[32]; key[0]=1;
        string scope=AdminReceiptScope.Create(world.ToString("N"),1,owner,key);
        Assert(scope!="" && scope==AdminReceiptScope.Create(world.ToString("D"),1,owner,(byte[])key.Clone()),
            "same authenticated world generation reconnect resumes the same receipt scope");
        var otherKey=(byte[])key.Clone();otherKey[0]=2;
        Assert(scope!=AdminReceiptScope.Create(world.ToString("N"),2,owner,key) &&
            scope!=AdminReceiptScope.Create(world.ToString("N"),1,owner,otherKey) &&
            scope!=AdminReceiptScope.Create(world.ToString("N"),1,Guid.NewGuid(),key) &&
            scope!=AdminReceiptScope.Create(Guid.NewGuid().ToString("N"),1,owner,key),
            "different epoch, server identity, player or world never alias receipt guards");
        Assert(AdminReceiptScope.Create(world.ToString("N"),0,owner,key)=="" &&
            AdminReceiptScope.Create(world.ToString("N"),1,owner,null)=="" &&
            AdminReceiptScope.Create(world.ToString("N"),1,owner,new byte[32])=="" &&
            AdminReceiptScope.Create("not-a-world-id",1,owner,key)=="",
            "unverified or zero world/host identity fails closed");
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
            OperationId=AdminWorkbenchWire.NewOperationId(run), PreviewId=Guid.NewGuid() };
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
            OperationId=AdminWorkbenchWire.NewOperationId(run), PreviewId=Guid.NewGuid() };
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
        var originalRun=run;
        var rotationRace=new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,ActionId="test.write",
            RunId=originalRun,OperationId=AdminWorkbenchWire.NewOperationId(originalRun),PreviewId=Guid.NewGuid()};
        Assert(client.Send(rotationRace),"apply sent under prior epoch");
        var rotatedRun=Guid.NewGuid();
        Reply(rotationRace,AdminWorkbenchCode.Conflict,otherRun:rotatedRun);
        Assert(!client.CanOpen && client.TryTake(rotationRace.RequestId,out var rotatedUncertain) &&
            rotatedUncertain.Code==AdminWorkbenchCode.Unknown && rotatedUncertain.RunId==originalRun &&
            rotatedUncertain.OperationId==rotationRace.OperationId,"explicit rotation conflict clears stale grant but preserves original uncertain identity");
        client.RefreshCapabilities();
        run=rotatedRun;
        Reply(queued,AdminWorkbenchCode.Ok,AdminWorkbenchRole.Operator,new[]{"test.write"});
        Assert(client.CanOpen && client.Grant.RunId==rotatedRun,"fresh epoch grant acquired explicitly");
        Assert(!client.Send(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Prepare,ActionId="test.write",
            RunId=rotatedRun,OperationId=rotationRace.OperationId}),"client refuses relabelled old operation ID");
        var oldStatus=new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Status,ActionId="test.write",
            RunId=originalRun,OperationId=rotationRace.OperationId};
        Assert(client.Send(oldStatus)&&queued.RunId==originalRun,"old receipt query retains original epoch");
        Reply(oldStatus,AdminWorkbenchCode.Applied);
        Assert(client.TryTake(oldStatus.RequestId,out var reconciled)&&reconciled.Code==AdminWorkbenchCode.Applied,
            "durable old-run status survives grant rotation");
        var freshPrepare = new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Prepare,ActionId="test.write"};
        Assert(client.Send(freshPrepare)&&AdminWorkbenchWire.IsOperationForRun(freshPrepare.OperationId,rotatedRun),
            "fresh Prepare gets a run-bound ID without caller boilerplate");
        ticket++;
        Assert(!client.CanOpen,"reconnect generation clears grant");
        live=false;
        queued=null;
        client.RefreshCapabilities();
        Assert(queued==null && !client.Send(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Discover}),"unpublished or unsupported session sends nothing");
    }
}
