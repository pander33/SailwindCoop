using System;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using K=SailwindCoop.Net.AdminSupportWire.Kind;

internal static partial class Program
{
    private static void TestAdminSupportPresentation()
    {
        var state=new AdminSupportPresentation();
        Guid invite=Guid.NewGuid(), wrong=Guid.NewGuid();
        AdminSupportWire.Frame Frame(K type,Guid token,string text)=>new AdminSupportWire.Frame{Type=type,Token=token,Text=text};
        state.Observe(Frame(K.Invite,invite,"Ada #2 invites you to Aestrin pier #4."),1);
        Assert(state.Invitation(1)==invite&&state.InvitationText(1).Contains("Aestrin"),"invite identity and destination are bound");
        state.Observe(Frame(K.Notice,Guid.Empty,"Another message"),2);
        state.Observe(Frame(K.HelpOpen,Guid.Empty,"Help requested"),3);
        state.Observe(Frame(K.Warning,Guid.Empty,"Unrelated warning"),4);
        state.Observe(Frame(K.Result,Guid.Empty,"Unrelated result"),5);
        Assert(state.Invitation(5)==invite&&state.InvitationText(5).Contains("Ada #2")&&state.InvitationText(5).Contains("Aestrin")&&
            state.LastMessage=="Unrelated result"&&state.HelpOpen,"ordinary notices do not overwrite consent context");
        Assert(state.MarkChoiceSent(invite,5)&&state.WaitingForChoice(5)&&state.Invitation(5)==invite&&
            state.InvitationText(5).Contains("Aestrin"),"keep exact consent visible while awaiting token-bound reply");
        Assert(!state.MarkChoiceSent(invite,6)&&!state.MarkChoiceSent(wrong,6),"no repeated or foreign choices");
        state.Observe(Frame(K.Result,wrong,"Wrong result"),6);
        Assert(state.Invitation(6)==invite&&state.WaitingForChoice(6),"unrelated token cannot resolve a consent");
        state.Observe(Frame(K.Result,invite,"Player relocation committed; arrival not yet confirmed."),7);
        Assert(state.Invitation(7)==Guid.Empty&&!state.WaitingForChoice(7)&&state.LastMessage.Contains("committed"),"matching result resolves only current consent");
        state.Observe(Frame(K.Invite,wrong,"Different invitation to another pier"),8);
        state.Observe(Frame(K.Result,invite,"Old delayed response"),9);
        Assert(state.Invitation(9)==wrong&&state.LastMessage.Contains("Different invitation"),"old consent result ignored after new invite");
        state.Expire(69);
        Assert(state.Invitation(69)==Guid.Empty&&state.LastMessage.Contains("expired"),"expired context cleared");
        state.Observe(Frame(K.Invite,invite,"Last moment invitation"),70);
        Assert(state.MarkChoiceSent(invite,129),"consent before expiry");
        state.Expire(131);
        Assert(state.Invitation(131)==invite&&state.InvitationText(131).Contains("Last moment"),"keep pending token through ACK window");
        state.Observe(Frame(K.Result,invite,"Arrival not confirmed"),132);
        Assert(state.Invitation(132)==Guid.Empty&&state.LastMessage=="Arrival not confirmed","late matching result before ACK deadline resolves");
        state.Observe(Frame(K.Invite,wrong,"New test"),140);
        Assert(state.MarkChoiceSent(wrong,141),"new pending choice");
        state.Expire(201);
        Assert(state.Invitation(201)==Guid.Empty&&state.LastMessage.Contains("not confirmed"),"pending outcome timeout is not a false decline/expiry");
        state.Reset();
        Assert(!state.HelpOpen&&state.LastMessage==""&&state.Invitation(70)==Guid.Empty,"reset connection scope");

        var preview=Guid.NewGuid();
        var submission=new AdminSupportSubmission(Guid.NewGuid(),Guid.NewGuid(),preview,"support.visit");
        Assert(!submission.MayDismiss,"cannot dismiss before querying status");
        Assert(!submission.Observe(AdminWorkbenchPhase.Apply,AdminWorkbenchCode.Unknown,false,preview)&&!submission.MayDismiss,"lost apply ACK retains guard");
        foreach(var code in new[]{AdminWorkbenchCode.Denied,AdminWorkbenchCode.Conflict,AdminWorkbenchCode.Unsupported,AdminWorkbenchCode.Failed,AdminWorkbenchCode.Expired}){
            submission.BeginStatus();
            Assert(!submission.Observe(AdminWorkbenchPhase.Status,code,true,Guid.Empty)&&!submission.MayDismiss,"role/scope error before receipt lookup retains guard: "+code);
        }
        Assert(!submission.Observe(AdminWorkbenchPhase.Status,AdminWorkbenchCode.Pending,true,preview)&&!submission.MayDismiss,"pending operation is not dismissible");
        Assert(!submission.Observe(AdminWorkbenchPhase.Status,AdminWorkbenchCode.Unknown,false,Guid.Empty)&&!submission.MayDismiss,"synthetic timeout is not explicit unknown");
        Assert(!submission.Observe(AdminWorkbenchPhase.Status,AdminWorkbenchCode.Unknown,true,Guid.Empty)&&submission.MayDismiss,"authentic Unknown status allows reviewed discard only");
        submission.BeginStatus();
        Assert(!submission.MayDismiss,"new status clears earlier proof");
        Assert(submission.Observe(AdminWorkbenchPhase.Status,AdminWorkbenchCode.Applied,true,Guid.Empty),"after regrant durable matching Applied resolves original operation");
        Assert(submission.Observe(AdminWorkbenchPhase.Status,AdminWorkbenchCode.Conflict,true,preview),"exact cached terminal with original preview can resolve no-change outcome");

        // Synthetic timeout and grant invalidation cannot masquerade as received
        // server replies, even though both already use Unknown for UI messaging.
        long join=1;float clock=0;AdminWorkbenchRequest queued=null;
        var client=new AdminWorkbenchClient(()=>true,()=>join,()=>clock,p=>AdminWorkbenchWire.TryReadRequest(p,out queued));
        var run=Guid.NewGuid();client.RefreshCapabilities();
        void Reply(AdminWorkbenchRequest req,AdminWorkbenchCode code,AdminWorkbenchRole role=AdminWorkbenchRole.None){
            client.Receive(AdminWorkbenchWire.PackReply(new AdminWorkbenchReply(code){
                RequestId=req.RequestId,OperationId=req.OperationId,PreviewId=req.PreviewId,ActionId=req.ActionId,RunId=run,Role=role,
                Actions=role==AdminWorkbenchRole.None?Array.Empty<string>():new[]{"support.visit"}}));
        }
        Reply(queued,AdminWorkbenchCode.Ok,AdminWorkbenchRole.Operator);
        var apply=new AdminWorkbenchRequest{ActionId="support.visit",Phase=AdminWorkbenchPhase.Apply,OperationId=AdminWorkbenchWire.NewOperationId(run),PreviewId=preview};
        Assert(client.Send(apply),"apply dispatched");
        clock=13;Assert(client.TryTake(apply.RequestId,out var lost,out bool fromServer)&&lost.Code==AdminWorkbenchCode.Unknown&&!fromServer,"lost ACK marked local, not server");
        clock=14;client.RefreshCapabilities();Reply(queued,AdminWorkbenchCode.Ok,AdminWorkbenchRole.Operator);
        var status=new AdminWorkbenchRequest{ActionId="support.visit",Phase=AdminWorkbenchPhase.Status,OperationId=apply.OperationId,RunId=run};
        Assert(client.Send(status),"status on regrant dispatched");Reply(status,AdminWorkbenchCode.Denied);
        Assert(client.TryTake(status.RequestId,out var denied,out fromServer)&&denied.Code==AdminWorkbenchCode.Denied&&fromServer,"authentic denied status recorded without proof of no mutation");
        Assert(!submission.Observe(AdminWorkbenchPhase.Status,denied.Code,fromServer,denied.PreviewId),"denied status cannot unlock blind repeat");
    }
}
