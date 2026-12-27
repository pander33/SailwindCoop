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

        var submission=new AdminSupportSubmission(Guid.NewGuid(),Guid.NewGuid(),"support.visit");
        Assert(!submission.MayDismiss,"cannot dismiss before querying status");
        submission.Observe(AdminWorkbenchPhase.Apply,AdminWorkbenchCode.Unknown);
        Assert(!submission.MayDismiss,"uncertain apply alone cannot authorize dismiss");
        submission.Observe(AdminWorkbenchPhase.Status,AdminWorkbenchCode.Pending);
        Assert(!submission.MayDismiss,"pending operation is not dismissible");
        submission.Observe(AdminWorkbenchPhase.Status,AdminWorkbenchCode.Unknown);
        Assert(submission.MayDismiss,"explicit Unknown status allows reviewed discard only");
        submission.BeginStatus();
        Assert(!submission.MayDismiss,"new status clears earlier proof");
    }
}
