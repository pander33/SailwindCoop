using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using SailwindCoop.Runtime;

internal static partial class Program
{
    // Exact shape emitted by the A4 server for a transfer displacing offline crew.
    private const string LongRosterTransferPreview=
        "transfer vessel #1000\nID 00000001000000010000000100000001"+
        "\nCrew 00000002000000020000000200000002\nOwner 00000003000000030000000300000003"+
        "\nDisplaced offline: 3\nFallback hull 00000004000000040000000400000004"+
        "\nBoat #3000 deck anchor (0, 1.8, 0)"+
        "\nItems: 25, foreign: 2, mission: 4\nMoorings in/out: 2/3\nOffline anchors: 3";

    private static void TestAdminRosterPreviewNativePaging()
    {
        using(var plugin=AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var menu=plugin.MainModule.Types.Single(t=>t.Name=="GameMenuUI");
            var build=menu.Methods.Single(m=>m.Name=="BuildAdminPlayersVessels");
            bool Calls(string name)=>build.Body.Instructions.Any(i=>i.Operand is MethodReference call && call.Name==name);
            Assert(Calls("SetPager") && Calls("RenderPage") && Calls("CanConfirm"),
                "A4 long transfer preview must explicitly use native pager, not truncate before Apply");
        }
        WithRuntimeAssembly(asm=>
        {
            const BindingFlags flags=BindingFlags.Static|BindingFlags.NonPublic;
            var menu=asm.GetType("SailwindCoop.Runtime.GameMenuUI",true);
            int width=(int)menu.GetField("LegacyPromptBodyWidth",flags).GetRawConstantValue();
            int lines=(int)menu.GetField("LegacyPromptBodyLines",flags).GetRawConstantValue();
            var wrap=menu.GetMethod("Wrap",flags);
            const BindingFlags instance=BindingFlags.Instance|BindingFlags.NonPublic;
            object nativeMenu=System.Runtime.Serialization.FormatterServices.GetUninitializedObject(menu);
            var withPageNumber=menu.GetMethod("WithPageNumber",instance);
            var nativePage=menu.GetField("_pageIndex",instance);
            var nativeCount=menu.GetField("_pageCount",instance);
            string Native(string text)=>(string)wrap.Invoke(null,new object[]{text,width,lines});
            string original=Native("LIVE | Operator\n"+LongRosterTransferPreview);
            Assert(!original.Contains("Moorings in/out:"),"fixture must really overflow native compact body");
            var review=new AdminRosterPreviewReview(LongRosterTransferPreview);
            Assert(review.PageCount>=2 && !review.CanConfirm(0) && !review.Move(0,1),
                "long transfer needs multiple pages; cannot advance until the first is rendered");
            string Compact(string text)=>new string(text.Where(c=>!char.IsWhiteSpace(c)).ToArray());
            var seen=new System.Collections.Generic.List<string>();
            for(int i=0;i<review.PageCount;i++)
            {
                Assert(review.PageIndex==i && !review.CanConfirm(i),"newly selected page has not been reviewed");
                string page=review.RenderPage();
                seen.Add(page);
                nativePage.SetValue(nativeMenu,i); nativeCount.SetValue(nativeMenu,review.PageCount);
                string body="LIVE | Operator\n"+page+
                    (i<review.PageCount-1?"\nNext: review remaining effects.":"");
                string caption=(string)withPageNumber.Invoke(nativeMenu,new object[]{body});
                Assert(caption.Contains("(page "+(i+1)+"/"+review.PageCount+")"),"real native page number displayed");
                Assert(Compact(Native(caption))==Compact(caption),"native page drops or clips a preview effect");
                Assert(Native(caption).Split('\n').Length<=lines,"caption exceeds exact native line budget");
                Assert(review.CanConfirm(i)==(i==review.PageCount-1),"Apply exists only on the rendered final page");
                Assert(!review.Move(i,2) && !review.Move(i+1,1),"cannot skip or reuse stale page navigation");
                if(i<review.PageCount-1)Assert(review.Move(i,1),"native Next shows the next page");
            }
            Assert(Compact(string.Join("\n",seen))==Compact(review.FullText),
                "every exact ID, displacement, fallback, item/mission/foreign/mooring effect remains visible");
            int final=review.PageCount-1;
            Assert(review.CanConfirm(final) && review.Move(final,-1) && !review.CanConfirm(final),
                "old Apply callback becomes invalid when the user leaves the last page");
            var newer=new AdminRosterPreviewReview("Repair vessel #1");
            Assert(!newer.CanConfirm(0),"review consent never carries to a new preview");
        });
    }
}