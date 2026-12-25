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
            Require(step.Body.Instructions.Count(i => (i.Operand as MethodReference)?.Name == clamp.Name) == 2,
                "world and boat-frame member prediction must use the same checked contact");
        });
        test("pending drop contact: skip ignore-raycast hand geometry while accepting physical supports", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                var policy = asm.GetType("SailwindCoop.Sync.PendingDropContact");
                var check = policy?.GetMethod("SupportsIgnoreRaycastHit", BindingFlags.Static | BindingFlags.NonPublic);
                Require(check != null, "no explicit self/item/physics-pair filter for ignore-raycast geometry");
                bool Accept(bool pairIgnored, bool itemBody, bool heldVisual) =>
                    (bool)check.Invoke(null, new object[] {pairIgnored, itemBody, heldVisual});
                Require(Accept(false, false, false) && !Accept(true, false, false) &&
                    !Accept(false, true, false) && !Accept(false, false, true),
                    "solid dock/walk deck should support prediction, not pickup proxies or a disabled layer pair");
            }));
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
    }

    private delegate bool Sweep(float above, float approach, float clearance, out float fraction);

    private static void Require(bool ok, string error)
    {
        if (!ok) throw new InvalidOperationException(error);
    }
}
