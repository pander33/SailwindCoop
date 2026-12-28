using System;
using System.Linq;
using SailwindCoop.Runtime;
using SailwindCoop.Net;
using Mono.Cecil;

internal static partial class Program
{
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
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var menu=plugin.MainModule.Types.Single(t=>t.FullName=="SailwindCoop.Runtime.GameMenuUI");
            MethodDefinition Find(string name)=>menu.Methods.Single(m=>m.Name==name);
            bool Calls(MethodDefinition m,string name)=>m.Body.Instructions.Any(i=>i.Operand is MethodReference r && r.DeclaringType.Name=="GameMenuUI" && r.Name==name);
            Assert(Calls(Find("BuildAdminPlayersVessels"),"BuildPlayerHelpCard"),"real selected player card must render negotiated quick-help actions");
            Assert(Calls(Find("RosterPoll"),"ConsumePlayerCardQuery"),"target-bound detail replies must be consumed by the actual roster request path");
            Assert(Calls(Find("TickAdminWindow"),"BuildPlayerCardNavigation")&&Calls(Find("PreparePlayerCardAction"),"RosterSend"),"persistent selected card and exact prep use actual window and roster dispatch");
            Assert(Calls(Find("BuildPlayerHelpCard"),"CardGranted")&&Calls(Find("BuildPlayerHelpCard"),"AddCardMoveEntry")&&Calls(Find("BuildPlayerHelpCard"),"AddCardFleetEntry"),"quick actions and explicit move/fleet are capability-gated");
            var send=Find("RosterSend").Body.Instructions;
            int remember=send.ToList().FindIndex(i=>i.Operand is MethodReference r&&r.DeclaringType.Name.StartsWith("Dictionary")&&r.Name=="Add");
            int transport=send.ToList().FindIndex(i=>i.Operand is MethodReference r&&r.DeclaringType.Name=="AdminWorkbenchClient"&&r.Name=="Send");
            Assert(remember>=0&&transport>remember,"submitted receipt installed before any Apply transport");
            Assert(Find("RosterPoll").Body.Instructions.Any(i=>i.Operand is MethodReference r&&r.DeclaringType.Name=="AdminSupportSubmission"&&r.Name=="Observe"),"actual roster consumes exact authenticated receipt outcome");
            System.Collections.Generic.IEnumerable<TypeDefinition> Flatten(TypeDefinition t){yield return t;foreach(var n in t.NestedTypes)foreach(var x in Flatten(n))yield return x;}
            var instructions=Flatten(menu).SelectMany(t=>t.Methods).Where(m=>m.HasBody).SelectMany(m=>m.Body.Instructions).ToArray();
            bool Uses(string type,string method)=>instructions.Any(i=>i.Operand is MethodReference r&&r.DeclaringType.Name==type&&r.Name==method);
            Assert(Uses("AdminPlayerGiftWire","EncodeWallet")&&Uses("AdminPlayerGiftWire","EncodeItem")&&Uses("AdminGiveVesselWire","EncodeTarget")&&Uses("AdminPlayerMoveWire","Encode"),"each selected-player operation uses its real typed request, not fake commands");
        }
    }
}
