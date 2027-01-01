using System;
using System.Linq;
using SailwindCoop.Runtime;
using SailwindCoop.Net;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyRosterMoveHandoff(string action)
    {
        var run=Guid.NewGuid();var op=AdminWorkbenchWire.NewOperationId(run);
        var request=new AdminWorkbenchRequest{ActionId=action,Phase=AdminWorkbenchPhase.Apply,RequestId=Guid.NewGuid(),
            RunId=run,OperationId=op,PreviewId=Guid.NewGuid(),Payload=Array.Empty<byte>()};
        AdminSupportSubmission submitted=null;int sends=0;bool transportOk=true;
        AdminRosterMoveDispatchResult Send(bool nativeMenuClosed,bool sameScope=true)=>AdminRosterMoveHandoff.Dispatch(request,action,
            nativeMenuClosed&&sameScope&&submitted==null,r=>submitted=r,r=>{
                Assert(ReferenceEquals(request,r)&&submitted!=null&&submitted.Operation==r.OperationId&&submitted.Run==r.RunId&&
                    submitted.Preview==r.PreviewId&&submitted.Action==r.ActionId,"same reviewed Apply and receipt installed before native move transport");
                sends++;return transportOk;});
        Assert(Send(false)==AdminRosterMoveDispatchResult.Unavailable&&submitted==null&&sends==0,"open modal sends nothing");
        Assert(Send(true,false)==AdminRosterMoveDispatchResult.Unavailable&&submitted==null&&sends==0,"changed grant or authenticated context sends nothing");
        request.ActionId="players.evacuate";Assert(Send(true)==AdminRosterMoveDispatchResult.Unavailable&&sends==0,"ordinary player-only movement cannot enter this handoff");
        request.ActionId=action;request.Phase=AdminWorkbenchPhase.Prepare;Assert(Send(true)==AdminRosterMoveDispatchResult.Unavailable&&sends==0,"preview does not move or close through apply handoff");
        request.Phase=AdminWorkbenchPhase.Apply;Guid saved= request.PreviewId;request.PreviewId=Guid.Empty;
        Assert(Send(true)==AdminRosterMoveDispatchResult.Unavailable&&sends==0,"missing reviewed preview cannot dispatch");request.PreviewId=saved;
        Assert(Send(true)==AdminRosterMoveDispatchResult.Sent&&sends==1&&submitted!=null,"same grant and released native modal sends one exact Apply");
        Assert(Send(true)==AdminRosterMoveDispatchResult.Unavailable&&sends==1,"retained receipt prevents repeat");
        submitted=null;transportOk=false;Assert(Send(true)==AdminRosterMoveDispatchResult.Uncertain&&submitted!=null&&sends==2,"uncertain send keeps original receipt");
        Assert(Send(true)==AdminRosterMoveDispatchResult.Unavailable&&sends==2,"no blind repeated move after lost ACK");
    }
    private static void VerifyRosterReceiptAfterRunRotation()
    {
        const string action="players.gift.item",scope="same-world-epoch-and-authenticated-actor";
        Guid oldRun=Guid.NewGuid(),currentRun=Guid.NewGuid(),restartRun=Guid.NewGuid();
        Guid op=AdminWorkbenchWire.NewOperationId(oldRun),preview=Guid.NewGuid();
        var retained=new AdminSupportSubmission(op,oldRun,preview,action);
        float now=0f;long join=1;AdminWorkbenchRequest queued=null;
        var client=new AdminWorkbenchClient(()=>true,()=>join,()=>now,packet=>AdminWorkbenchWire.TryReadRequest(packet,out queued));
        void Grant(Guid run)
        {
            client.RefreshCapabilities();Assert(queued.Phase==AdminWorkbenchPhase.Discover,"discover exact current grant");
            client.Receive(AdminWorkbenchWire.PackReply(new AdminWorkbenchReply(AdminWorkbenchCode.Ok){RequestId=queued.RequestId,
                RunId=run,Role=AdminWorkbenchRole.Operator,Actions=new[]{action}}));
            Assert(client.Grant?.RunId==run,"authenticated grant current");
        }
        AdminWorkbenchRequest Check()
        {
            retained.BeginStatus();var request=new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),OperationId=retained.Operation,
                RunId=retained.Run,ActionId=retained.Action,Phase=AdminWorkbenchPhase.Status};
            Assert(client.Send(request)&&queued.RunId==oldRun&&queued.OperationId==op&&queued.ActionId==action&&queued.PreviewId==Guid.Empty,
                "Status retains original run and op with no Apply replay");return request;
        }
        void Reply(AdminWorkbenchRequest request,Guid run,AdminWorkbenchCode code,Guid operation)
        {
            client.Receive(AdminWorkbenchWire.PackReply(new AdminWorkbenchReply(code){RequestId=request.RequestId,
                RunId=run,OperationId=operation,ActionId=action}));
        }
        bool Matched(AdminWorkbenchRequest req,Guid grant,AdminWorkbenchReply response,bool authenticated,string currentScope=scope)=>
            AdminRosterReceiptReply.Correlates(retained,AdminWorkbenchPhase.Status,req.RequestId,grant,client.Grant?.RunId??Guid.Empty,
                scope,currentScope,response,authenticated);
        Grant(oldRun);now=4f;Grant(currentRun);
        var check=Check();
        Reply(check,oldRun,AdminWorkbenchCode.Applied,op);
        Assert(!client.TryTake(check.RequestId,out _,out _),"late reply from originating run ignored after rotation");
        Reply(check,currentRun,AdminWorkbenchCode.Applied,Guid.NewGuid());
        Assert(!client.TryTake(check.RequestId,out _,out _),"wrong operation cannot consume receipt");
        Reply(check,currentRun,AdminWorkbenchCode.Applied,op);
        Assert(client.TryTake(check.RequestId,out var applied,out bool fromServer)&&fromServer,"current server confirms durable old-run receipt");
        Assert(!Matched(check,currentRun,applied,fromServer,"different-world-or-actor")&&!Matched(check,oldRun,applied,fromServer)&&
            !AdminRosterReceiptReply.Correlates(retained,AdminWorkbenchPhase.Status,Guid.NewGuid(),currentRun,currentRun,scope,scope,applied,true),
            "same actor/world scope, current grant and exact request are all necessary");
        Assert(Matched(check,currentRun,applied,fromServer)&&retained.Observe(AdminWorkbenchPhase.Status,applied.Code,fromServer,applied.PreviewId),
            "authentic Applied from current run resolves original durable receipt");
        // Reconnect/restart: the old receipt remains scoped to the same authenticated world/player.
        join++;now=5f;Grant(restartRun);check=Check();Reply(check,restartRun,AdminWorkbenchCode.Unknown,op);
        Assert(client.TryTake(check.RequestId,out var unknown,out fromServer)&&Matched(check,restartRun,unknown,fromServer)&&
            !retained.Observe(AdminWorkbenchPhase.Status,unknown.Code,fromServer,unknown.PreviewId)&&retained.MayDismiss,
            "only authentic current-run Unknown permits an explicit reviewed discard, never automatic repeat");
        check=Check();now+=13f;
        Assert(client.TryTake(check.RequestId,out var timeout,out fromServer)&&!fromServer&&
            !Matched(check,restartRun,timeout,fromServer)&&!retained.MayDismiss,"synthetic timeout preserves original unresolved receipt");
        Assert(!AdminRosterReceiptReply.Correlates(retained,AdminWorkbenchPhase.Apply,applied.RequestId,currentRun,currentRun,scope,scope,applied,true),
            "old receipt cannot reinterpret a current-run status reply as Apply");
    }
    private static void TestAdminPlayerCardUI()
    {
        foreach(var size in new[]{new[]{1280,720},new[]{1920,1080},new[]{2560,1440},new[]{3440,1440},new[]{3840,2160}})
        {
            var layout=AdminWindowLayout.Resolve(size[0],size[1]);
            if(layout.Compact)continue;
            float w=layout.LogicalWidth-36,h=layout.LogicalHeight-240;
            AdminWindowLayout.PlayerCardSplit(w,h,8,out float left,out float summary);
            Assert(left>=200&&w-left-8>=450&&summary>=120&&h-summary-8>=170,"desktop card keeps usable roster, summary and action panes");
        }
        var run=Guid.NewGuid();var op=AdminWorkbenchWire.NewOperationId(run);var preview=Guid.NewGuid();
        foreach(string action in new[]{"players.wallet","players.gift.item","players.gift.boat","players.move.with.vessel"})
        {
            var receipt=new AdminSupportSubmission(op,run,preview,action);
            Assert(!receipt.Observe(AdminWorkbenchPhase.Apply,AdminWorkbenchCode.Unknown,false,preview)&&!receipt.MayDismiss,"uncertain send keeps same technical receipt "+action);
            Assert(!receipt.Observe(AdminWorkbenchPhase.Status,AdminWorkbenchCode.Denied,true,Guid.Empty)&&!receipt.MayDismiss,"scope/ACL error does not unlock blind repeat "+action);
            Assert(!receipt.Observe(AdminWorkbenchPhase.Status,AdminWorkbenchCode.Unknown,true,Guid.Empty)&&receipt.MayDismiss,"explicit Unknown status permits reviewed discard "+action);
            receipt.BeginStatus();Assert(receipt.Observe(AdminWorkbenchPhase.Status,AdminWorkbenchCode.Applied,true,Guid.Empty),"durable original applied receipt resolves "+action);
        }
        VerifyRosterReceiptAfterRunRotation();
        VerifyRosterMoveHandoff("players.move.with.vessel");
        VerifyRosterMoveHandoff("vessels.board");
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var menu=plugin.MainModule.Types.Single(t=>t.FullName=="SailwindCoop.Runtime.GameMenuUI");
            MethodDefinition Find(string name)=>menu.Methods.Single(m=>m.Name==name);
            bool Calls(MethodDefinition m,string name)=>m.Body.Instructions.Any(i=>i.Operand is MethodReference r && r.DeclaringType.Name=="GameMenuUI" && r.Name==name);
            Assert(Calls(Find("BuildAdminPlayersVessels"),"BuildPlayerHelpCard"),"real selected player card must render negotiated quick-help actions");
            Assert(Calls(Find("RosterPoll"),"ConsumePlayerCardQuery"),"target-bound detail replies must be consumed by the actual roster request path");
            Assert(Calls(Find("TickAdminWindow"),"BuildPlayerCardNavigation")&&Calls(Find("PreparePlayerCardAction"),"RosterSend"),"persistent selected card and exact prep use actual window and roster dispatch");
            Assert(Calls(Find("BuildPlayerHelpCard"),"CardGranted")&&Calls(Find("BuildPlayerHelpCard"),"AddCardMoveEntry")&&Calls(Find("BuildPlayerHelpCard"),"AddCardFleetEntry"),"quick actions and explicit move/fleet are capability-gated");
            Assert(Calls(Find("RosterSend"),"CloseAdminMenuToGame"),"confirmed combined move must release its own native modal before native participant staging");
            Assert(Find("RosterSend").Body.Instructions.Any(i=>i.Operand is string text&&text=="players.move.with.vessel"),"combined action selects the modal handoff");
            Assert(Calls(Find("BuildAdminPlayersVessels"),"AddBoardVesselEntry")&&Calls(Find("BuildCardFleet"),"AddBoardVesselEntry")&&
                Calls(Find("AddBoardVesselEntry"),"CardGranted")&&Find("RosterSend").Body.Instructions.Any(i=>i.Operand is string text&&text=="vessels.board")&&
                Find("DispatchRosterMoveAfterClose").Body.Instructions.Any(i=>i.Operand is MethodReference r&&r.Name=="DeckTravelReady"),
                "both vessel cards offer negotiated boarding with modal release and native travel checks");
            Assert(Find("DispatchRosterMoveAfterClose").Body.Instructions.Any(i=>i.Operand is MethodReference r&&r.DeclaringType.Name=="AdminRosterMoveHandoff"&&r.Name=="Dispatch")&&
                Find("DispatchRosterMoveAfterClose").Body.Instructions.Any(i=>i.Operand is MethodReference r&&r.DeclaringType.Name=="CoopBehaviour"&&r.Name=="get_ModalOverlayOpen")&&
                Calls(Find("Tick"),"TickDetachedRosterMove"),"actual combined move route revalidates modal context and consumes only its detached receipt");
            var send=Find("RosterSend").Body.Instructions;
            int remember=send.ToList().FindIndex(i=>i.Operand is MethodReference r&&r.DeclaringType.Name.StartsWith("Dictionary")&&r.Name=="Add");
            int transport=send.ToList().FindIndex(i=>i.Operand is MethodReference r&&r.DeclaringType.Name=="AdminWorkbenchClient"&&r.Name=="Send");
            Assert(remember>=0&&transport>remember,"submitted receipt installed before any Apply transport");
            Assert(Find("RosterPoll").Body.Instructions.Any(i=>i.Operand is MethodReference r&&r.DeclaringType.Name=="AdminRosterReceiptReply"&&r.Name=="Correlates"),"Status must match current authenticated run and exact original receipt, not require originating reply run");
            Assert(Find("RosterPoll").Body.Instructions.Any(i=>i.Operand is MethodReference r&&r.DeclaringType.Name=="AdminSupportSubmission"&&r.Name=="Observe"),"actual roster consumes exact authenticated receipt outcome");
            System.Collections.Generic.IEnumerable<TypeDefinition> Flatten(TypeDefinition t){yield return t;foreach(var n in t.NestedTypes)foreach(var x in Flatten(n))yield return x;}
            var instructions=Flatten(menu).SelectMany(t=>t.Methods).Where(m=>m.HasBody).SelectMany(m=>m.Body.Instructions).ToArray();
            bool Uses(string type,string method)=>instructions.Any(i=>i.Operand is MethodReference r&&r.DeclaringType.Name==type&&r.Name==method);
            Assert(Uses("AdminPlayerGiftWire","EncodeWallet")&&Uses("AdminPlayerGiftWire","EncodeItem")&&Uses("AdminGiveVesselWire","EncodeTarget")&&Uses("AdminPlayerMoveWire","Encode"),"each selected-player operation uses its real typed request, not fake commands");
        }
    }
}
