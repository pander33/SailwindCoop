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
