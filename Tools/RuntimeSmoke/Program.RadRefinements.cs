using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Mono.Cecil;

internal static partial class Program
{
    private sealed class RadHookFixture
    {
        internal int Count;
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public void Cut() => Count++;
    }

    private static bool RadOtherGuard() => true;
    private static bool RadCutGuard() => false;

    internal static void RunRadRefinementsTests()
    {
        Test("native hatchet rejects a stale registration even while the native instanceId remains assigned", () =>
            WithVanillaSaveTypes((plugin, save) =>
            {
                var unregister = PatchProcessor.GetOriginalInstructions(save.Assembly.GetType("SaveablePrefab", true).GetMethod("Unregister", AnyMember));
                Assert(unregister.Any(i => i.operand is MethodInfo m && m.Name == "RemovePrefab") &&
                    unregister.Any(i => i.operand is MethodInfo m && m.Name == "Remove") &&
                    !unregister.Any(i => i.opcode == System.Reflection.Emit.OpCodes.Stfld &&
                        i.operand is FieldInfo f && (f.Name == "instanceId" || f.Name == "registered")),
                    "native Unregister must remove both memberships without resetting identity fields");
                using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
                var method = dll.MainModule.GetType("SailwindCoop.Sync.ItemSync").Methods.Single(m => m.Name == "ChopProductId");
                bool Reads(string name) => method.Body.Instructions.Any(i => i.Operand is MemberReference r && r.Name == name);
                Assert(Reads("GetCurrentPrefabs") && Reads("existingInstanceIds") && Reads("HasLiveRegistration"),
                    "the chop witness accepts stale id/registration fields instead of live native save memberships");
            }));
        Test("native hatchet does not confuse a stale or partially registered product with current wood", () =>
        {
            var a = new string(new[] { 'a' });
            var other = new string(new[] { 'a' });
            var b = new string(new[] { 'b' });
            var ids = new List<int> { 1, 2 };
            var saves = new List<string> { a, b };
            int Id(string row) => row == a ? 1 : 2;
            int Witness(string row) => SailwindCoop.Sync.NativeChopRegistration.HasLiveRegistration(row, Id(row), saves, ids) ? Id(row) : 0;
            var chop = new SailwindCoop.Sync.NativeChopBatch<string>();
            chop.Track(a); chop.Track(b);
            Assert(chop.AllAddressable(Witness), "the successful path needs two distinct live native rows and ids");
            saves[0] = other; // unrelated wrapper may retain the same value/id
            Assert(!chop.AllAddressable(Witness), "an equal but different reference cannot attest the original product");
            saves[0] = a; ids.Remove(1);
            Assert(!chop.AllAddressable(Witness), "a prefab without a reserved native id is incomplete");
            ids.Add(1); saves.RemoveAt(0);
            int queued = 0;
            var discarded = new List<string>();
            Assert(!chop.TryQueueLocalRemoval(Witness, () => queued++) &&
                !chop.CanPublish(chop.LocalRemovalQueued, discarded.Add) && queued == 0 &&
                discarded.Count == 2 && ReferenceEquals(discarded[0], a) && ReferenceEquals(discarded[1], b),
                "a later removal must prevent destruction even though the provisional id still exists");
        });
        Test("native hatchet local leader uses original-body confirmation before publishing source removal", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var capture = dll.MainModule.GetType("SailwindCoop.Sync.ItemOperationCapture");
            var sync = dll.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            var scope = capture.NestedTypes.Single(t => t.Name == "Scope");
            bool Calls(MethodDefinition m, string name) =>
                m.Body.Instructions.Any(i => i.Operand is MethodReference r && r.Name == name);
            Assert(Calls(capture.Methods.Single(m => m.Name == "Consume"), "ArmLocalChopRemoval") &&
                Calls(sync.Methods.Single(m => m.Name == "BeginNativeChopRemoval"), "QueueLocalChopRemoval") &&
                Calls(scope.Methods.Single(m => m.Name == "Dispose"), "SettleLocalChopRemoval") &&
                sync.Methods.Where(m => m.Name == "RefreshItems").Any(m => Calls(m, "IsProvisionalChopProduct")) &&
                Calls(sync.Methods.Single(m => m.Name == "BroadcastDespawn"), "IsQueuedLocalChopSource") &&
                Calls(dll.MainModule.GetType("SailwindCoop.Sync.ItemPatches").Methods.Single(m => m.Name == "PostWarehouseDestroy"),
                    "IsUncommittedLocalChopSource"),
                "leader must not publish the source as consumed merely because a prefix ran");
        });
        Test("RadRefinements knife capability and session preflight depend on the actual installed cut hook", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var rad = dll.MainModule.GetType("SailwindCoop.Sync.RadRefinementsCompat");
            var registration = dll.MainModule.GetType("SailwindCoop.ModApi.ModApiRuntime").Methods.Single(m => m.Name == "BuildRegistrationRecords");
            bool Calls(MethodDefinition m, string name) =>
                m.Body.Instructions.Any(i => i.Operand is MethodReference r && r.Name == name);
            Assert(Calls(registration, "get_KnifeCutReady") &&
                rad.Methods.Any(m => m.Name == "TryPrepareCoop" && Calls(m, "get_KnifeCutReady")) &&
                rad.Methods.Any(m => m.Name == "get_KnifeCutReady" && Calls(m, "HasInstalledCutGuard")) &&
                rad.Methods.Any(m => m.Name == "HasInstalledCutGuard" && Calls(m, "GetPatchInfo")),
                "failed cut installation still advertises the atomic knife route");
        });
        Test("RadRefinements actual Harmony cut hook readiness is independent of another installed hook", () =>
            WithVanillaSaveTypes((plugin, save) =>
            {
                var rad = plugin.GetType("SailwindCoop.Sync.RadRefinementsCompat",true);
                var proof = rad.GetMethod("HasInstalledCutGuard", AnyMember);
                var target = typeof(RadHookFixture).GetMethod(nameof(RadHookFixture.Cut));
                var unrelated = typeof(Program).GetMethod(nameof(RadOtherGuard), AnyMember);
                var expected = typeof(Program).GetMethod(nameof(RadCutGuard), AnyMember);
                var harmony = new Harmony("sailwindcoop.smoke.rad.cut");
                bool Ready() => (bool)proof.Invoke(null,new object[]{target, expected});
                try
                {
                    Assert(!Ready(), "detection does not establish readiness");
                    harmony.Patch(target, prefix:new HarmonyMethod(unrelated));
                    Assert(!Ready(), "another installed prefix does not establish readiness");
                    harmony.Patch(target, prefix:new HarmonyMethod(expected));
                    Assert(Ready(), "the exact installed prefix establishes readiness");
                    var fixture = new RadHookFixture();
                    fixture.Cut();
                    Assert(fixture.Count == 0, "the verified prefix actually intercepts the call");
                    harmony.Unpatch(target, expected);
                    Assert(!Ready(), "removal must revoke readiness while unrelated hooks remain");
                }
                finally { harmony.UnpatchSelf(); }
            }));
        Test("native hatchet local leader cancellation retains the source and discards only its provisional products", () =>
        {
            var removed = new List<string>();
            var batch = new SailwindCoop.Sync.NativeChopBatch<string>();
            batch.Track("wood1"); batch.Track("wood2");
            int queues = 0;
            Assert(!batch.LocalRemovalQueued && !batch.CanPublish(batch.LocalRemovalQueued, removed.Add) &&
                removed.SequenceEqual(new[]{"wood1","wood2"}) && queues == 0, "a veto cannot publish a cut");
            removed.Clear();
            batch = new SailwindCoop.Sync.NativeChopBatch<string>();
            batch.Track("wood1"); batch.Track("wood2");
            Assert(!batch.TryQueueLocalRemoval(w => w == "wood1" ? 1 : 0, () => queues++) &&
                !batch.CanPublish(batch.LocalRemovalQueued, removed.Add) && queues == 0, "a product invalidated by a later prefix prevents destruction");
            removed.Clear();
            Assert(batch.TryQueueLocalRemoval(w => w == "wood1" ? 1 : 2, () => queues++) &&
                batch.TryQueueLocalRemoval(w => 0, () => queues++) && queues == 1 &&
                batch.CanPublish(batch.LocalRemovalQueued, removed.Add) && removed.Count == 0,
                "only actual original-body queueing commits the exact batch, including after a later native exception");
        });
        Test("installed native hatchet receiver retirement is gated on entry to the original DestroyItem body", () =>
            WithVanillaSaveTypes((plugin, save) =>
            {
                var native = save.Assembly.GetType("ShipItem", true).GetMethod("DestroyItem", AnyMember);
                var input = PatchProcessor.GetOriginalInstructions(native);
                var patch = plugin.GetType("SailwindCoop.Sync.ItemOperationPatches", true)
                    .GetMethod("CaptureNativeChopRemoval", AnyMember);
                var generator = new System.Reflection.Emit.DynamicMethod("chopWitness", typeof(void), Type.EmptyTypes).GetILGenerator();
                var output = ((IEnumerable<CodeInstruction>)patch.Invoke(null, new object[] { input, generator })).ToList();
                bool Call(CodeInstruction i, string name) => i.operand is MethodInfo m && m.Name == name;
                Assert(output.Count == input.Count + 4 && Call(output[1], "BeginNativeChopRemoval") &&
                    output[2].opcode == System.Reflection.Emit.OpCodes.Brtrue && output[3].opcode == System.Reflection.Emit.OpCodes.Ret &&
                    output[4].labels.Contains((System.Reflection.Emit.Label)output[2].operand) &&
                    output.FindIndex(i => Call(i, "Unregister")) > 3 &&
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
