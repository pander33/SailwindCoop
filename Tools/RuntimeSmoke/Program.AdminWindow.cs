using System.Linq;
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
        }
    }
}
