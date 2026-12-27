using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestAdminWorkbenchOperationRotation()
    {
        var registry = new AdminWorkbenchRegistry();
        var durable = new Dictionary<Guid, Guid>();
        int commits = 0;
        registry.AddWrite("test.rotate", false,
            (s,r) => new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared)),
            (s,r,state) => {
                commits++;
                durable.Add(r.OperationId,r.RunId);
                return new AdminWorkbenchReply(AdminWorkbenchCode.Applied);
            },
            (s,r) => new AdminWorkbenchReply(
                durable.TryGetValue(r.OperationId,out var original) && original == r.RunId
                    ? AdminWorkbenchCode.Applied : AdminWorkbenchCode.Unknown));
        var controller = new AdminWorkbenchController(registry);
        var actor = new WorldClientSession { PlayerId=Guid.NewGuid(), IdentityPubKeyHex=new string('a',64), SessionId=1 };
        long now = 0;
        AdminWorkbenchReply Do(AdminWorkbenchRequest r) =>
            controller.Handle(actor,AdminWorkbenchRole.Operator,false,1,now,r);
        AdminWorkbenchReply Grant() => Do(new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=AdminWorkbenchPhase.Discover});
        AdminWorkbenchRequest Request(AdminWorkbenchPhase phase,Guid run,Guid op,Guid preview=default) =>
            new AdminWorkbenchRequest { RequestId=Guid.NewGuid(), RunId=run, OperationId=op, PreviewId=preview,
                Phase=phase, ActionId="test.rotate" };
        Guid Op(Guid run) => AdminWorkbenchWire.NewOperationId(run);
        var originalRun=Grant().RunId;
        var completedOp=Op(originalRun);
        var completed=Do(Request(AdminWorkbenchPhase.Prepare,originalRun,completedOp));
        Assert(completed.Code==AdminWorkbenchCode.Prepared,"first preview");
        var submitted=Request(AdminWorkbenchPhase.Apply,originalRun,completedOp,completed.PreviewId);
        Assert(Do(submitted).Code==AdminWorkbenchCode.Applied && commits==1,"one committed operation before saturation");
        Guid lastOp=default, lastPreview=default;
        for(int i=1;i<2048;i++)
        {
            now+=AdminWorkbenchController.PreviewLifetimeMs+1;
            lastOp=Op(originalRun);
            var p=Do(Request(AdminWorkbenchPhase.Prepare,originalRun,lastOp));
            Assert(p.Code==AdminWorkbenchCode.Prepared,"remaining epoch capacity");
            lastPreview=p.PreviewId;
        }
        Assert(Grant().RunId==originalRun,"must not invalidate a still-active preview merely to rotate");
        Assert(Do(Request(AdminWorkbenchPhase.Prepare,originalRun,Op(originalRun))).Code==AdminWorkbenchCode.Expired,
            "full epoch waits for its bounded active preview");
        now+=AdminWorkbenchController.PreviewLifetimeMs+1;
        var newRun=Grant().RunId;
        Assert(newRun!=originalRun,"after 2048 retained operation fences and expiry, bounded ledger must rotate instead of exhausting forever");
        var oldCaptured=Request(AdminWorkbenchPhase.Apply,originalRun,lastOp,lastPreview);
        Assert(Do(oldCaptured).Code==AdminWorkbenchCode.Conflict && commits==1,"captured apply from old epoch never runs");
        Assert(Do(Request(AdminWorkbenchPhase.Prepare,newRun,completedOp)).Code==AdminWorkbenchCode.Conflict && commits==1,
            "rewriting a completed operation's run ID cannot obtain a second preview");
        Assert(Do(Request(AdminWorkbenchPhase.Apply,newRun,completedOp,completed.PreviewId)).Code==AdminWorkbenchCode.Conflict && commits==1,
            "rewriting a completed apply run ID cannot re-execute");
        Assert(Do(Request(AdminWorkbenchPhase.Status,newRun,completedOp)).Code==AdminWorkbenchCode.Conflict,
            "old receipt identity must not be relabelled to current epoch");
        Assert(Do(Request(AdminWorkbenchPhase.Status,originalRun,completedOp)).Code==AdminWorkbenchCode.Applied && commits==1,
            "old run status uses durable receipt after rotation/lost ACK");
        Assert(Do(Request(AdminWorkbenchPhase.Status,originalRun,lastOp)).Code==AdminWorkbenchCode.Unknown,
            "expired preview from old run has no durable mutation receipt");
        var nextOp=Op(newRun);
        var next=Do(Request(AdminWorkbenchPhase.Prepare,newRun,nextOp));
        Assert(next.Code==AdminWorkbenchCode.Prepared && Do(Request(AdminWorkbenchPhase.Apply,newRun,nextOp,next.PreviewId)).Code==AdminWorkbenchCode.Applied && commits==2,
            "new valid operation succeeds after bounded rotation");
    }
}
