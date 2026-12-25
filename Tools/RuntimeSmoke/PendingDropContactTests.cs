using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class PendingDropContactTests
{
    internal static void Run(Action<string, Action> test)
    {
        test("pending drop contact: predictive ray sees the live layer-2 pier but not water", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync = dll.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            var clamp = sync.Methods.Single(m => m.Name == "TryClampPendingDropRay");
            var ray = clamp.Body.Instructions.Single(i => (i.Operand as MethodReference)?.Name == "RaycastNonAlloc");
            // Unity calls take mask, QueryTriggerInteraction.Ignore as their last two arguments.
            Require(ray.Previous.OpCode.Code == Code.Ldc_I4_1, "drop prediction must ignore trigger volumes");
            int mask = Convert.ToInt32(ray.Previous.Previous.Operand);
            // These are actual hits on the tested dock: normal collision pair 2 ↔ 2, terrain below it.
            float surface = (mask & (1 << 2)) != 0 ? 1.144f : -4.358f;
            Require(surface > 1f && (mask & (1 << 4)) == 0 && (mask & 1) != 0,
                "dock at Y=1.144 was skipped for seabed at -4.358 (physics mask " + mask + ")");
            var step = sync.Methods.Single(m => m.Name == "StepPendingDropPose");
            Require(step.Body.Instructions.Count(i => (i.Operand as MethodReference)?.Name == clamp.Name) == 3 &&
                step.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "currentWalkCol") &&
                step.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "SelectNearestContact") &&
                clamp.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "IsCloserContact") &&
                clamp.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "IsChildOf"),
                "world, boat-hull, and boat walkCol prediction must use IsCloserContact, walkCol containment, and nearest selection");
        });
        test("pending drop contact: skip ignore-raycast hand geometry while accepting physical and solid cargo supports", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                var policy = asm.GetType("SailwindCoop.Sync.PendingDropContact");
                var check = policy?.GetMethod("SupportsIgnoreRaycastHit", BindingFlags.Static | BindingFlags.NonPublic);
                Require(check != null, "no explicit self/item/physics-pair filter for ignore-raycast geometry");
                bool Accept(bool pairIgnored, bool itemBody, bool heldVisual, bool solidCargoSupport = false) =>
                    (bool)check.Invoke(null, new object[] {pairIgnored, itemBody, heldVisual, solidCargoSupport});
                Require(Accept(false, false, false) && !Accept(true, false, false) &&
                    !Accept(false, true, false) && !Accept(false, false, true),
                    "solid dock/walk deck should support prediction, not pickup proxies or a disabled layer pair");
                Require(!Accept(false, true, false, false) &&
                    Accept(false, true, false, true) &&
                    !Accept(false, true, true, true) &&
                    !Accept(true, true, false, true),
                    "free solid cargo proxies should support stacked drops, while non-solid bodies, held visuals, and ignored pairs stay excluded");
            }));
        test("client crest float support: settled non-floating item supports stacked cargo and unchecked item defers", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                var policy = asm.GetType("SailwindCoop.Sync.PendingDropContact");
                var check = policy?.GetMethod("IsSettledItemSupport", BindingFlags.Static | BindingFlags.NonPublic);
                var classify = policy?.GetMethod("ClassifyItemSupport", BindingFlags.Static | BindingFlags.NonPublic);
                Require(check != null && classify != null, "no explicit settled/pending item support classifier for client Crest float");
                bool Supports(uint holderNetId, int inventorySlot, bool floatingOnCrest, bool floatChecked, bool onBoat) =>
                    (bool)check.Invoke(null, new object[] {holderNetId, inventorySlot, floatingOnCrest, floatChecked, onBoat});
                byte Classify(uint holderNetId, int inventorySlot, bool floatingOnCrest, bool floatChecked, bool onBoat) =>
                    Convert.ToByte(classify.Invoke(null, new object[] {holderNetId, inventorySlot, floatingOnCrest, floatChecked, onBoat}));
                // ItemSupportState: None = 0, Solid = 1, PendingCheck = 2
                Require(Supports(0, -1, false, true, false) &&
                    Supports(0, -1, false, false, true) &&
                    !Supports(0, -1, false, false, false) &&
                    !Supports(0, -1, true, true, false) &&
                    !Supports(7, -1, false, true, false) &&
                    !Supports(0, 2, false, true, false),
                    "only free, unslotted, non-floating, settled (or boat-borne) items may count as solid support below");
                Require(Classify(0, -1, false, true, false) == 1 &&
                    Classify(0, -1, false, false, true) == 1 &&
                    Classify(0, -1, false, false, false) == 2 &&
                    Classify(0, -1, true, true, false) == 0 &&
                    Classify(0, -1, true, false, false) == 0 &&
                    Classify(7, -1, false, false, false) == 0 &&
                    Classify(0, 2, false, false, false) == 0,
                    "unchecked free world support items must classify as PendingCheck (2) so upper crates defer instead of bobbing");
            }));
        test("leader promotion resets host stream baseline, clears solid cargo, and preserves wall attachments on un-puppet", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync = dll.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            var promote = sync.Methods.Single(m => m.Name == "OnBubbleAuthorityChanged");
            var ops = promote.Body.Instructions;
            bool ResetsBoolField(string fieldName) => ops.Any(i =>
                i.OpCode.Code == Code.Stfld &&
                i.Operand is FieldReference f && f.Name == fieldName &&
                i.Previous != null && i.Previous.OpCode.Code == Code.Ldc_I4_0);
            Require(ResetsBoolField("HasHostSentPose") &&
                ResetsBoolField("HaveLast") &&
                ResetsBoolField("DeferredFarSync") &&
                ResetsBoolField("WasActive") &&
                ResetsBoolField("ClientFloatingOnCrest") &&
                ResetsBoolField("ClientFloatChecked") &&
                ops.Any(i => i.OpCode.Code == Code.Stfld &&
                    i.Operand is FieldReference f && f.Name == "FarQuietSeconds" &&
                    i.Previous != null && i.Previous.OpCode.Code == Code.Ldc_R4 &&
                    Convert.ToSingle(i.Previous.Operand) == 0f),
                "OnBubbleAuthorityChanged must reset host baseline and member Crest float state on promotion");

            int clearSolidCargo = -1;
            for (int i = 0; i + 1 < ops.Count; i++)
            {
                if (ops[i].OpCode.Code == Code.Ldsfld &&
                    ops[i].Operand is FieldReference f && f.Name == "_solidCargo" &&
                    ops[i + 1].Operand is MethodReference m && m.Name == "Clear")
                {
                    clearSolidCargo = i;
                    break;
                }
            }
            int firstSetPuppet = ops.ToList().FindIndex(i => (i.Operand as MethodReference)?.Name == "SetPuppet");
            Require(clearSolidCargo >= 0 && firstSetPuppet > clearSolidCargo,
                "OnBubbleAuthorityChanged must clear _solidCargo before SetPuppet so promoted leaders never keep remote-held cargo solid");

            var preserveUnpuppetCalls = ops.Where(i =>
                i.Operand is MethodReference mr &&
                mr.Name == "SetPuppet" &&
                mr.Parameters.Count == 3 &&
                mr.Parameters[0].ParameterType.Name == "ShipItem" &&
                mr.Parameters[1].ParameterType.Name == "Boolean" &&
                mr.Parameters[2].ParameterType.Name == "Boolean").ToList();
            Require(preserveUnpuppetCalls.Count == 1 &&
                preserveUnpuppetCalls[0].Previous != null &&
                preserveUnpuppetCalls[0].Previous.OpCode.Code == Code.Ldc_I4_1 &&
                preserveUnpuppetCalls[0].Previous.Previous != null &&
                preserveUnpuppetCalls[0].Previous.Previous.OpCode.Code == Code.Ldc_I4_0,
                "OnBubbleAuthorityChanged must call 3-arg SetPuppet(ShipItem, false, preserveAttachment: true)");

            var clamp = sync.Methods.Single(m => m.Name == "TryClampPendingDropRay");
            Require(clamp.Body.Instructions.Any(i => (i.Operand as MethodReference)?.Name == "SolidCargo"),
                "TryClampPendingDropRay must check SolidCargo for stacked cargo support");
            var support = sync.Methods.Single(m => m.Name == "HasSolidSupportBelow");
            Require(support.Body.Instructions.Any(i => (i.Operand as MethodReference)?.Name == "ClassifyItemSupport"),
                "HasSolidSupportBelow must classify item hits through PendingDropContact.ClassifyItemSupport");
            foreach (var floatMethodName in new[] { "EvaluateClientCrestFloat", "RevalidateClientCrestFloat" })
            {
                var m = sync.Methods.Single(x => x.Name == floatMethodName);
                var mOps = m.Body.Instructions.ToList();
                int supportIdx = mOps.FindIndex(i => (i.Operand as MethodReference)?.Name == "HasSolidSupportBelow");
                int deferTriesIdx = mOps.FindIndex(supportIdx + 1, i =>
                    i.OpCode.Code == Code.Ldfld && i.Operand is FieldReference f && f.Name == "ClientFloatProbeTries");
                int failClosedFloatIdx = mOps.FindIndex(deferTriesIdx + 1, i =>
                    i.OpCode.Code == Code.Stfld && i.Operand is FieldReference f && f.Name == "ClientFloatingOnCrest" &&
                    i.Previous != null && i.Previous.OpCode.Code == Code.Ldc_I4_0);
                int failClosedReturnIdx = failClosedFloatIdx >= 0
                    ? mOps.FindIndex(failClosedFloatIdx + 1, i => i.OpCode.Code == Code.Ret)
                    : -1;
                Require(supportIdx >= 0 && deferTriesIdx > supportIdx &&
                    failClosedFloatIdx > deferTriesIdx && failClosedReturnIdx > failClosedFloatIdx,
                    floatMethodName + " must defer via ClientFloatProbeTries and fail closed (ClientFloatingOnCrest = false) at retry cap");
            }
        });
        test("pending drop contact: ordinary owner and guest releases use the same pier without false water or early contact", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                var policy = asm.GetType("SailwindCoop.Sync.PendingDropContact");
                var check = policy?.GetMethod("TryContact", BindingFlags.Static | BindingFlags.NonPublic);
                Require(check != null, "prediction should stop at the swept physical surface");
                var sweep = (Sweep)Delegate.CreateDelegate(typeof(Sweep), check);
                float y = 2.62f, vy = 0f, floor = 1.144f, clearance = 0.105f, dt = 0.02f;
                int contacts = 0;
                for (int i = 0; i < 32; i++)
                {
                    vy -= 9.81f * dt;
                    float downward = -vy * dt;
                    if (sweep(y - floor, downward, clearance, out var t))
                    {
                        Require(t >= 0f && t <= 1f, "contact belongs to this step");
                        y = Math.Max(y - t * downward, floor + clearance);
                        vy = 0f;
                        contacts++;
                    }
                    else y -= downward;
                    Require(y >= floor + clearance - 0.0001f, "predicted lower face passed through the pier");
                }
                Require(contacts > 0 && Math.Abs(y - floor - clearance) < 0.001f &&
                    !sweep(1f, 0.1f, clearance, out _) && !sweep(clearance, -0.02f, clearance, out _),
                    "neither a distant deck nor a launch away from it should clamp the item early");
            }));
        test("pending drop contact: retired prediction releases its capture during reset and handover", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                var sync = asm.GetType("SailwindCoop.Sync.ItemSync");
                var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var entryClass = sync.GetNestedType("ItemEntry", BindingFlags.NonPublic);
                var shapeClass = sync.GetNestedType("DropProxyFootprint", BindingFlags.NonPublic);
                var entry = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(entryClass);
                var shape = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(shapeClass);
                var field = entryClass.GetField("DropShape", flags);
                var pending = entryClass.GetProperty("PendingDrop", flags);
                pending.SetValue(entry, true);
                field.SetValue(entry, shape);
                pending.SetValue(entry, false);
                Require(field.GetValue(entry) == null, "finished/cancelled item retained its physical shapes");
            }));
        test("pending drop contact: scroll and stock belt item clear the observed deck by their physical thickness", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                var policy = asm.GetType("SailwindCoop.Sync.PendingDropContact");
                var clearance = policy?.GetMethod("Clearance", BindingFlags.Static | BindingFlags.NonPublic);
                Require(clearance != null, "center-only ray cannot clear an item thicker than two centimetres");
                float Offset(float center, float x, float y, float z) =>
                    (float)clearance.Invoke(null, new object[] {center, x, y, z});
                Require(Offset(0, 0, 0.085f, 0) >= 0.085f && Offset(0.10f, 0, -0.5f, 0) >= 0.40f &&
                    Offset(0.10f, 0, -0.5f, 0) <= 0.421f && Offset(0, 0, 0, 0) == 0.02f,
                    "both starter scroll and offset stock cargo must stop above the pier without lifting thin items excessively");
            }));
        test("pending drop contact: nearest contact selects boat walkCol cargo above deck without grazing-normal blowup", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                var policy = asm.GetType("SailwindCoop.Sync.PendingDropContact");
                var select = policy?.GetMethod("SelectNearestContact", BindingFlags.Static | BindingFlags.NonPublic);
                var closer = policy?.GetMethod("IsCloserContact", BindingFlags.Static | BindingFlags.NonPublic);
                Require(select != null && closer != null, "PendingDropContact.SelectNearestContact / IsCloserContact missing");
                int Pick(bool hasA, float fracA, float distA, bool hasB, float fracB, float distB) =>
                    (int)select.Invoke(null, new object[] {hasA, fracA, distA, hasB, fracB, distB});
                bool Closer(float f, float d, float bf, float bd) =>
                    (bool)closer.Invoke(null, new object[] {f, d, bf, bd});
                Require(Pick(false, 1f, 1f, false, 1f, 1f) == 0 &&
                    Pick(true, 0.6f, 0.5f, false, 1f, 1f) == 1 &&
                    Pick(false, 1f, 1f, true, 0.4f, 0.2f) == 2 &&
                    Pick(true, 0.8f, 0.5f, true, 0.3f, 0.2f) == 2 &&
                    Pick(true, 0.2f, 0.2f, true, 0.7f, 0.5f) == 1 &&
                    Pick(true, 0.5f, 0.3f, true, 0.5f, 0.3f) == 2,
                    "nearest contact selection must pick earliest clamped fraction and prefer walkCol on exact ties");
                // Overlapping deck (dist 0.28) vs higher stacked cargo (dist 0.13) -> cargo wins despite both clamping to 0f.
                Require(Pick(true, 0f, 0.28f, true, 0f, 0.13f) == 2,
                    "overlapping stacked cargo (shorter ray distance) must beat boat deck below");
                // Flat cargo top (dist 0.13) vs grazing steep bulkhead below (dist 0.29) -> flat cargo top wins (no cosTheta blowup).
                Require(Closer(0f, 0.13f, 0f, 0.29f) && !Closer(0f, 0.29f, 0f, 0.13f) &&
                    Pick(true, 0f, 0.29f, true, 0f, 0.13f) == 2,
                    "closer flat cargo top must beat deeper grazing bulkhead when both clamp to 0f");
            }));
    }

    private delegate bool Sweep(float above, float approach, float clearance, out float fraction);

    private static void Require(bool ok, string error)
    {
        if (!ok) throw new InvalidOperationException(error);
    }
}
