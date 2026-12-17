using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunNativeWallWitnessTests(string gameDirectory)
    {
        Test("Wall witness requires the exact native same-frame write and hand release", TestNativeWallWitness);
        Test("Wall inputs stay gated, pinned and separated from legacy pose and native saves", () => TestNativeWallWitnessAbi(gameDirectory));
    }

    private static void TestNativeWallWitness()
    {
        Guid vessel = Guid.Parse("a51bf7e0-b13e-4568-9d8b-96669a80382f");
        var basis = new NativeWallBasis(7, 4, vessel, 32, 3, 5, 6, 94, 79, 10, 11);
        Assert(basis.IsValid && Enumerable.Range(1, 400).Count(NativeWallPrefabs.Supports) == 48 &&
            !NativeWallPrefabs.Supports(260) && !NativeWallPrefabs.Supports(370) &&
            !NativeWallPrefabs.Supports(371) && !NativeWallPrefabs.Supports(372) &&
            !NativeWallPrefabs.Supports(110), "only exact serialized stock wall roles, not knife or lamp occupants");
        NativeWallWitnessGate Start(bool witness = true) => new NativeWallWitnessGate(basis, NativeWallAction.Place, 31, witness);
        Assert(!Start(witness: false).ArmRelease(basis, 31, true) &&
            !Start().ObserveNativeAttach(basis, 31, true) && !Start().CompleteDrop(basis, 31, true),
            "legacy attached bit or unarmed preview cannot author a mount");

        var place = Start();
        Assert(place.ArmRelease(basis, 31, true) && place.ObserveNativeAttach(basis, 31, true) &&
            place.CompleteDrop(basis, 31, true) && !place.CompleteDrop(basis, 31, true),
            "only one precise held-to-mounted result is emitted");
        place = Start();
        Assert(place.ArmRelease(basis, 31, true) && !place.ObserveNativeAttach(basis, 31, false) &&
            !place.ObserveNativeAttach(basis, 31, true), "aborted original cannot be retried from unrelated pose data");
        place = Start();
        Assert(place.ArmRelease(basis, 31, true) && place.ObserveNativeAttach(basis, 31, true) &&
            !place.CompleteDrop(basis, 31, false),
            "an exact native write with a different or still-held hand does not suffice");
        Assert(!Start().ArmRelease(basis, 32, true), "a saved preview from another frame cannot be replayed");

        foreach (var stale in new[] {
            new NativeWallBasis(8, 4, vessel, 32, 3, 5, 6, 94, 79, 10, 11),
            new NativeWallBasis(7, 5, vessel, 32, 3, 5, 6, 94, 79, 10, 11),
            new NativeWallBasis(7, 4, vessel, 32, 4, 5, 6, 94, 79, 10, 11),
            new NativeWallBasis(7, 4, vessel, 32, 3, 5, 7, 94, 79, 10, 11),
            new NativeWallBasis(7, 4, vessel, 32, 3, 5, 6, 95, 79, 10, 11),
            new NativeWallBasis(7, 4, vessel, 32, 3, 5, 6, 94, 79, 11, 11),
            new NativeWallBasis(7, 4, vessel, 32, 3, 5, 6, 94, 79, 10, 12),
        })
        {
            place = Start();
            Assert(place.ArmRelease(basis, 31, true) && !place.ObserveNativeAttach(stale, 31, true),
                "reconnect, refit, new epoch and item revisions invalidate the observed hold");
        }

        var unknown = new NativeWallWitnessGate(basis, NativeWallAction.Detach, 31, initialEvidence: false);
        var pickup = new NativeWallWitnessGate(basis, NativeWallAction.Detach, 31, initialEvidence: true);
        Assert(!unknown.CompletePickup(basis, 31, true) && pickup.CompletePickup(basis, 31, true) &&
            !pickup.CompletePickup(basis, 31, true), "only existing confirmed typed placement can detach once");
    }

    private static void TestNativeWallWitnessAbi(string gameDirectory)
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var itemSync = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
        string[] observers =
        {
            "ObserveNativeWallPreview", "ArmNativeWallRelease", "ObserveNativeWallDropWrite",
            "CompleteNativeWallDrop", "ArmNativeWallPickup", "CompleteNativeWallPickup",
        };
        bool Calls(MethodDefinition method, string target) => method.HasBody &&
            method.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == target);
        System.Collections.Generic.IEnumerable<TypeDefinition> AllTypes(TypeDefinition root)
        {
            yield return root;
            foreach (var type in root.NestedTypes.SelectMany(AllTypes)) yield return type;
        }
        var patches = plugin.MainModule.Types.Single(t => t.Name == "ItemPatches");
        var session = plugin.MainModule.Types.Single(t => t.Name == "DedicatedClientSession");
        var install = patches.Methods.Single(m => m.Name == "InstallNativeWallInputs");
        bool GateRead(MethodDefinition method) => method.Body.Instructions.Any(i => i.Operand is FieldReference field &&
            field.Name == "NativeWallUnityQualified" && i.OpCode.Code == Mono.Cecil.Cil.Code.Ldsfld);
        Assert(GateRead(install) && Calls(install, "MatchesPinnedAssembly") &&
            Calls(install, "TryPatch") && GateRead(session.Methods.Single(m => m.Name == "get_NativeWallAdapterReady")) &&
            Calls(session.Methods.Single(m => m.Name == "get_NativeWallAdapterReady"), "get_NativeWallHooksInstalled"),
            "both exact hooks and a separate native qualification are required before advertising wall inputs");
        var all = plugin.MainModule.Types.SelectMany(AllTypes).SelectMany(t => t.Methods).ToArray();
        foreach (var name in observers)
        {
            var method = itemSync.Methods.Single(m => m.Name == name);
            var callers = all.Where(m => Calls(m, name)).ToArray();
            string expected = name == "ObserveNativeWallPreview" ? "CaptureNativeWallPreview" :
                name == "ArmNativeWallRelease" ? "TakeNativeWallRelease" :
                name == "ArmNativeWallPickup" ? "RequestWallPickup" : null;
            Assert(!method.IsPublic && (expected == null ? callers.Length == 0 :
                callers.Length == 1 && callers[0].DeclaringType == itemSync && callers[0].Name == expected),
                name + " cannot be authored by a packet, save, legacy pose or an unrelated actor");
            Assert(!Calls(method, "Send") && !Calls(method, "Raycast") && !Calls(method, "set_position") &&
                !Calls(method, "SetParent"), name + " observes only and cannot invent a new native hit");
        }

        var writers = all.Where(m => Calls(m, "RequestNativeWall")).ToArray();
        Assert(writers.Length == 2 && writers.All(m => m.DeclaringType == itemSync &&
            (m.Name == "TakeNativeWallRelease" || m.Name == "RequestWallPickup") &&
            !Calls(m, "OnDrop") && !Calls(m, "DropItem") && !Calls(m, "PickUpItem") &&
            !Calls(m, "ApplyWirePose") && !Calls(m, "SetProxyAttached")),
            "local clicks may only request, never pre-apply, a native placement or detach");

        string path = new[]
        {
            Path.Combine(gameDirectory, "Assembly-CSharp.dll"),
            Path.Combine(gameDirectory, "Sailwind_Data", "Managed", "Assembly-CSharp.dll"),
        }.FirstOrDefault(File.Exists);
        Assert(path != null, "wall ABI audit requires the configured game reference assembly");
        using var native = AssemblyDefinition.ReadAssembly(path);
        if (native.MainModule.Mvid != Guid.Parse("4faf6eb3-f8f7-4713-af9c-79463d20a494"))
        {
            Console.WriteLine("INFO native wall capture deliberately disabled for installed module " + native.MainModule.Mvid);
            return;
        }
        var ship = native.MainModule.Types.Single(t => t.Name == "ShipItem");
        var pointer = native.MainModule.Types.Single(t => t.Name == "GoPointer");
        var preview = ship.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
        var drop = ship.Methods.Single(m => m.Name == "OnDrop" && !m.HasParameters);
        Assert(ship.Fields.Any(f => f.Name == "currentBoatCollider" && f.FieldType.Name == "Collider") &&
            ship.Fields.Any(f => f.Name == "attachPos" && f.FieldType.Name == "Vector3") &&
            ship.Fields.Any(f => f.Name == "attachRot" && f.FieldType.Name == "Quaternion") &&
            ship.Fields.Any(f => f.Name == "inRangeOfWall" && f.FieldType.Name == "Boolean") &&
            Calls(preview, "Raycast") && Calls(preview, "SetUpTargeter") &&
            Calls(drop, "set_position") && Calls(drop, "set_rotation"), "pinned native preview/write ABI");
        Assert(pointer.Methods.Single(m => m.Name == "LateUpdate").Body.Instructions.Count(i =>
            i.Operand is MethodReference call && call.Name == "OnDrop") == 3 &&
            !Calls(pointer.Methods.Single(m => m.Name == "DropItem"), "OnDrop"),
            "only the known native release branch is eligible, not a generic drop or lamp click");
        var a = preview.Body.Instructions;
        int target = a.IndexOf(a.Single(i => i.Operand is MethodReference call && call.Name == "SetUpTargeter"));
        var releases = pointer.Methods.Single(m => m.Name == "LateUpdate").Body.Instructions;
        int first = releases.IndexOf(releases.First(i => i.Operand is MethodReference m && m.Name == "OnDrop"));
        bool Field(Mono.Cecil.Cil.Instruction i, string name) => i.Operand is FieldReference f && f.Name == name;
        Assert(preview.Body.Variables[1].VariableType.Name == "RaycastHit" &&
            a[target - 10].OpCode.Code == Mono.Cecil.Cil.Code.Ldc_I4_1 && Field(a[target - 9], "inRangeOfWall") &&
            Field(releases[first - 1], "heldItem") &&
            releases[first + 2].Operand is MethodReference clear && clear.Name == "DropItem" &&
            Field(releases[first + 4], "currentThrowPower") && Field(releases[first + 6], "throwDelay") &&
            releases[first + 7].Operand is Mono.Cecil.Cil.Instruction reset && Field(reset.Next.Next, "currentThrowPower"),
            "exact preview hit local and release/skip-throw target must match 1.0.3 input adapter");
        Console.WriteLine("INFO native wall preview and release ABI verified against Steam 27456040");
    }
}
