using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Mono.Cecil;

internal static partial class Program
{
    internal static void RunRadRefinementsTests()
    {
        Test("installed native hatchet receiver retirement is gated on entry to the original DestroyItem body", () =>
            WithVanillaSaveTypes((plugin, save) =>
            {
                var native = save.Assembly.GetType("ShipItem", true).GetMethod("DestroyItem", AnyMember);
                var input = PatchProcessor.GetOriginalInstructions(native);
                var patch = plugin.GetType("SailwindCoop.Sync.ItemOperationPatches", true)
                    .GetMethod("CaptureNativeChopRemoval", AnyMember);
                var output = ((IEnumerable<CodeInstruction>)patch.Invoke(null, new object[] { input })).ToList();
                bool Call(CodeInstruction i, string name) => i.operand is MethodInfo m && m.Name == name;
                Assert(output.Count == input.Count + 2 && Call(output[1], "BeginNativeChopRemoval") &&
                    output.FindIndex(i => Call(i, "Unregister")) > 1 &&
                    output.FindIndex(i => Call(i, "FinishNativeChopRemoval")) > output.FindIndex(i => Call(i, "Unregister")),
                    "source was mutated before irreversible removal, or normal native cleanup was lost");
                var patchType = patch.DeclaringType;
                var installed = patchType.GetField("_nativeChopRemovalInstalled", AnyMember);
                var isBound = patchType.GetProperty("NativeChopRemovalBound", AnyMember);
                // A transpiler can match its instructions ahead of a patch installer that
                // subsequently throws or returns false. Never arm source removal on match alone.
                Assert(!(bool)installed.GetValue(null) && !(bool)isBound.GetValue(null), "qualified IL alone armed destruction");
                installed.SetValue(null, true);
                try { Assert((bool)isBound.GetValue(null), "successfully installed, qualified body not armed"); }
                finally { installed.SetValue(null, false); }
            }));
        Test("installed native hatchet tracks the exact return values of its own Instantiate call", () =>
            WithVanillaSaveTypes((plugin, save) =>
            {
                var native = save.Assembly.GetType("ShipItemAxe", true).GetMethod("ChopItem", AnyMember);
                var input = PatchProcessor.GetOriginalInstructions(native);
                var patch = plugin.GetType("SailwindCoop.Sync.ItemOperationPatches", true)
                    .GetMethod("CaptureNativeChopCreations", AnyMember);
                var output = ((IEnumerable<CodeInstruction>)patch.Invoke(null, new object[] { input })).ToList();
                bool Call(CodeInstruction i, string name) => i.operand is MethodInfo m && m.Name == name;
                int clone = output.FindIndex(i => Call(i, "Instantiate"));
                Assert(output.Count == input.Count + 1 && clone >= 0 && Call(output[clone + 1], "TrackChopProduct") &&
                    output.FindIndex(i => Call(i, "RegisterToSave")) > clone + 1 &&
                    output.FindIndex(i => Call(i, "DestroyItem")) > clone + 1, "wrong or missing native clone witness");
            }));
        Test("Better Fishing stock hook witness rejects unknown, stale or unpaid native save rows", () => WithVanillaSaveTypes((plugin,save)=>
        {
            var contract=plugin.GetType("SailwindCoop.Sync.BetterFishingLureContract",true).GetMethod("MatchesStockHook",AnyMember);
            bool Match(float tag=0f,float sh=1f,float lh=1f,float sa=0f,float la=0f,string visual="hook",bool ss=true,bool ls=true)
                => (bool)contract.Invoke(null,new object[]{tag,sh,lh,sa,la,visual,ss,ls});
            Assert(Match()&&Match(sh:.3f,lh:.3f)&&!Match(tag:1)&&!Match(visual:"unknown")&&!Match(visual:"Hook")&&
                !Match(sh:0,lh:0)&&!Match(sh:1,lh:.75f)&&!Match(sa:0,la:1)&&!Match(ss:false)&&!Match(ls:false)&&
                !Match(sh:float.PositiveInfinity,lh:float.PositiveInfinity)&&!Match(sa:float.NaN,la:float.NaN),
                "stock tag zero is not sufficient; the native visual and exact sold/scalars must agree");
            using var dll=AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var type=dll.MainModule.GetType("SailwindCoop.Sync.BetterFishingSwapLureClient");
            var capture=type.Methods.Single(m=>m.Name=="CaptureNativeStockHooksCore");
            bool Calls(MethodDefinition m,string name)=>m.Body.Instructions.Any(i=>i.Operand is MethodReference r&&r.Name==name);
            Assert(new[]{"get_NativeSaveReturnQualified","GetCurrentPrefabs","ToLookup","MatchesStockHook"}.All(n=>Calls(capture,n)),
                "stock proof is tied to exact adapter, live registry and save rows");
            var exporter=dll.MainModule.GetType("SailwindCoop.Sync.WorldPackExporter");
            Assert(exporter.Methods.Where(m=>m.Name=="StageVerifiedPrivateSoloCore").Any(m=>Calls(m,"SeedNativeHostedSlots")),
                "only private fresh Solo staging seeds the canonical slots");
        }));
        var bf=Environment.GetEnvironmentVariable("SAILWINDCOOP_SMOKE_BF_172_DLL");
        var bundle=Environment.GetEnvironmentVariable("SAILWINDCOOP_SMOKE_BF_172_BUNDLE");
        if (!string.IsNullOrEmpty(bf) && !string.IsNullOrEmpty(bundle))
            Test("Better Fishing released 1.7.2 native tagged save returns the pristine hook prefab", () => WithVanillaSaveTypes((plugin,save)=>
            {
                var qualified=plugin.GetType("SailwindCoop.Sync.BetterFishingLureContract",true).GetMethod("ExactNativeReturn",AnyMember);
                Assert((bool)qualified.Invoke(null,new object[]{bf,bundle}) && !(bool)qualified.Invoke(null,new object[]{bf,bf}),"wrong release or asset bundle accepted");
                using var vendor=AssemblyDefinition.ReadAssembly(bf);
                var patches=vendor.MainModule.GetType("BetterFishing.LurePatches");
                var move=patches.NestedTypes.Single(t=>t.Name.StartsWith("<SwappingLures>")).Methods.Single(m=>m.Name=="MoveNext").Body.Instructions;
                var nativeSave=patches.NestedTypes.SelectMany(t=>t.Methods).Single(m=>m.Name=="SaveLure").Body.Instructions;
                var itemWrites=move.Where(i=>i.OpCode.Code==Mono.Cecil.Cil.Code.Stfld && i.Operand is FieldReference f && f.DeclaringType.Name.StartsWith("ShipItem"))
                    .Select(i=>((FieldReference)i.Operand).Name).Distinct().ToArray();
                Assert(vendor.MainModule.Mvid.ToString("D")=="1158c116-ff6f-4aeb-9ac4-af57afcecc8f" &&
                    nativeSave.Any(i=>i.Operand is FieldReference f && f.Name=="extraValue0") &&
                    new[]{"Instantiate","RegisterToSave","PickUpItem"}.All(name=>move.Any(i=>i.Operand is MethodReference m && m.Name==name)) &&
                    itemWrites.SequenceEqual(new[]{"sold"}),"vanilla-equivalent return must not reconstruct wear discarded by the native save");
            }));
        string modernRad = Environment.GetEnvironmentVariable("SAILWINDCOOP_SMOKE_RAD_111_DLL");
        string olderRad = Environment.GetEnvironmentVariable("SAILWINDCOOP_SMOKE_RAD_110_DLL");
        if (!string.IsNullOrEmpty(modernRad) && !string.IsNullOrEmpty(olderRad))
            Test("released RadRefinements 1.11.0 leaves chopping to the native hatchet; 1.10.0 has a separate knife", () =>
            {
                using var modern = AssemblyDefinition.ReadAssembly(modernRad);
                using var older = AssemblyDefinition.ReadAssembly(olderRad);
                Assert(modern.MainModule.GetType("RadRefinements.KnifeWood") == null, "unexpected knife override in 1.11.0");
                var body = older.MainModule.GetType("RadRefinements.KnifeWood").Methods.Single(m => m.Name == "CutContainer").Body.Instructions;
                Assert(older.MainModule.Mvid.ToString("D")=="291a3243-3939-4790-8d78-0fe43e70203a" &&
                    new[]{"containedItems","health","amount","sizeDescription","get_WoodPiecesPerContainer","Instantiate","RegisterToSave","DestroyItem"}
                        .All(name=>body.Any(i=>i.Operand is MemberReference r && r.Name==name)) &&
                    body.ToList().FindIndex(i=>i.Operand is MethodReference m && m.Name=="DestroyItem") >
                    body.ToList().FindIndex(i=>i.Operand is MethodReference m && m.Name=="RegisterToSave"),"legacy target/count/atomic output order differs");
                Assert(body.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldc_I4_S && Convert.ToInt32(i.Operand) == 71) &&
                    body.Any(i => i.Operand is MethodReference m && m.Name == "RegisterToSave") &&
                    body.Any(i => i.Operand is MethodReference m && m.Name == "DestroyItem"), "1.10.0 knife contract changed");
            });
    }
}
