using System;
using System.Linq;
using SailwindCoop.Net;
using Mono.Cecil;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static void TestAdminWindowSurface()
    {
        foreach(var size in new[]{new[]{640,480},new[]{800,600},new[]{1280,720},new[]{1920,1080},new[]{2560,1440},new[]{3440,1440},new[]{3840,2160}})
        {
            var layout=AdminWindowLayout.Resolve(size[0],size[1]);
            Assert(layout.X>=0 && layout.Y>=0 && layout.Width+layout.X<=size[0] && layout.Height+layout.Y<=size[1],
                "admin window must fit inside "+size[0]+"x"+size[1]);
            Assert(layout.LogicalWidth>=799 && layout.LogicalHeight>=599,
                "minimum useful logical scroll extent at "+size[0]+"x"+size[1]);
            Assert(layout.Width>=size[0]*.5f && layout.Height>=size[1]*.57f,"window should be large at "+size[0]+"x"+size[1]);
            if(size[0]<=800)Assert(layout.Compact,"small screens need stacked panes");
        }
        // Both actual action IDs must follow the same released-menu, exact-intent and one-receipt dispatch.
        foreach(string action in new[]{ "support.teleport", "support.teleport.deck" })
        {
            Guid run=Guid.NewGuid();var req=new AdminWorkbenchRequest{ActionId=action,Phase=AdminWorkbenchPhase.Apply,
                RequestId=Guid.NewGuid(),RunId=run,OperationId=AdminWorkbenchWire.NewOperationId(run),PreviewId=Guid.NewGuid()};
            int expects=0,sends=0,forgets=0;bool nativeReady=true,transportOk=true;
            AdminSupportSubmission receipt=null;
            bool Expect(Guid op,Guid r){expects++;Assert(op==req.OperationId&&r==req.RunId,"expect exact prepared operation/run");return nativeReady;}
            void Remember(AdminSupportSubmission s){Assert(receipt==null,"only one submitted receipt");receipt=s;}
            bool Send(AdminWorkbenchRequest r){sends++;Assert(ReferenceEquals(r,req)&&receipt!=null&&receipt.Operation==r.OperationId&&receipt.Run==r.RunId&&
                receipt.Preview==r.PreviewId&&receipt.Action==r.ActionId,"unchanged reviewed request, receipt before transport");return transportOk;}
            void Forget(Guid op){forgets++;Assert(op==req.OperationId,"only exact expected operation is cancelled");}
            AdminTeleportHandoffResult Dispatch(bool menuClosed,bool sameScope=true)=>AdminTeleportHandoff.Dispatch(req,action,menuClosed&&sameScope&&receipt==null,Expect,Remember,Send,Forget);
            Assert(Dispatch(false)==AdminTeleportHandoffResult.Unavailable&&expects==0&&sends==0,"open modal never registers or applies "+action);
            Assert(Dispatch(true,false)==AdminTeleportHandoffResult.Unavailable&&expects==0,"changed grant or scope blocks post-close dispatch "+action);
            nativeReady=false;Assert(Dispatch(true)==AdminTeleportHandoffResult.NativeNotReady&&expects==1&&sends==0&&receipt==null,"native readiness rejection sends nothing");
            nativeReady=true;Assert(Dispatch(true)==AdminTeleportHandoffResult.Sent&&expects==2&&sends==1&&receipt!=null,"same granted request after successful close sends exactly once");
            Assert(Dispatch(true)==AdminTeleportHandoffResult.Unavailable&&expects==2&&sends==1,"receipt prevents second apply");
            receipt=null;transportOk=false;Assert(Dispatch(true)==AdminTeleportHandoffResult.Uncertain&&forgets==1&&receipt!=null&&sends==2,"uncertain send keeps original receipt and releases unstarted expectation");
            Assert(Dispatch(true)==AdminTeleportHandoffResult.Unavailable&&sends==2,"uncertain handoff cannot repeat with fresh request");
        }
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            MethodDefinition Find(string type,string name) => plugin.MainModule.Types.Single(t=>t.FullName=="SailwindCoop.Runtime."+type).Methods.Single(m=>m.Name==name);
            bool Calls(MethodDefinition m,string type,string name)=>m.Body.Instructions.Any(i=>i.Operand is MethodReference r && r.DeclaringType.Name==type && r.Name==name);
            Assert(Calls(Find("GameMenuUI","OpenAdminTools"),"GameMenuUI","OpenAdminWindowSurface"),"single authorized native entry must launch large independent window");
            Assert(Calls(Find("GameMenuUI","Tick"),"GameMenuUI","TickAdminWindow") && Calls(Find("CoopBehaviour","OnGUI"),"GameMenuUI","DrawAdminWindow"),"admin window must use the actual game update/render path");
            Assert(Calls(Find("GameMenuUI","TakeMenuKey"),"GameMenuUI","HandleAdminWindowEscape") && Calls(Find("GameMenuUI","CloseAdminTools"),"GameMenuUI","HideAdminWindowSurface"),"native ESC/focus/lifecycle must release the admin window");
            Assert(Calls(Find("GameMenuUI","CanOpenAdminTools"),"AdminWorkbenchClient","HasAction") &&
                Calls(Find("GameMenuUI","TickAdminWindow"),"GameMenuUI","CheckAdminScope") &&
                Calls(Find("GameMenuUI","TickAdminWindow"),"GameMenuUI","GuardAdminEntries"),"server grant and exact displayed scope protect every surface and command");
            Assert(Calls(Find("CoopBehaviour","get_ModalOverlayOpen"),"CoopBehaviour","get_AdminWindowOpen") &&
                Calls(Find("GameMenuUI","KeyPrefix"),"CoopBehaviour","get_ModalOverlayOpen") &&
                Calls(Find("GameMenuUI","RestoreNativeAfterAdminWindow"),"GameMenuPause","HasOpenWorldMenu"),"native pause and gameplay input ownership retained");
            Assert(Calls(Find("GameMenuUI","HandleAdminWindowEscape"),"GameMenuUI","EndAdminTyping") &&
                Calls(Find("GameMenuUI","HandleAdminWindowEscape"),"GameMenuUI","CloseAdminMenuToGame"),"Escape cancels typing or resumes through native settings close");
            Assert(Calls(Find("GameMenuUI","CloseAdminMenuToGame"),"GameMenuUI","MatchesAdminScope"),"self camera/flight only starts after native settings close and same authenticated scope");
            Assert(!Find("GameMenuUI","get_AdminPages").Body.Instructions.Any(i=>i.Operand is string text && text=="Activity log"),"no operation-history page in admin window");
            Assert(Find("GameMenuUI","RegisterAdminBodyPages").Body.Instructions.Any(i=>i.Operand is string text && text=="body.live.free"),"LIVE Character flight must have its own authorized page");
            Assert(Calls(Find("GameMenuUI","BuildBodyPage"),"GameMenuUI","ConfirmBody") &&
                Calls(Find("GameMenuUI","BuildBodyPage"),"GameMenuUI","CheckAdminScope"),"only correlated explicit live flight intent can continue through native close");
            Assert(Calls(Find("GameMenuUI","OpenRosterPlayerSupport"),"GameMenuUI","OpenAdminLeaf"),"player card uses the same server-backed support presenter rather than creating duplicate action logic");
            Assert(Calls(Find("GameMenuUI","SupportRequest"),"GameMenuUI","CloseAdminMenuToGame"),"self direct/deck teleport must close the modal before registering its native expectation");
            Assert(Calls(Find("GameMenuUI","DispatchSupportTeleportAfterClose"),"AdminTeleportHandoff","Dispatch") &&
                Calls(Find("GameMenuUI","DispatchSupportTeleportAfterClose"),"CoopBehaviour","get_ModalOverlayOpen") &&
                Calls(Find("GameMenuUI","Tick"),"GameMenuUI","TickDetachedSupportTeleport"),"both actual self-teleports use native post-close readiness and recover the same receipt when the window is closed");
            Assert(Calls(Find("GameMenuUI","ConfirmBody"),"GameMenuUI","CloseAdminMenuToGame"),"one-click Character flight must use the same native close and original-grant gate");
        }
    }
}
