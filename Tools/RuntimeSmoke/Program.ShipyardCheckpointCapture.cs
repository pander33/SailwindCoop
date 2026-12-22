using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    // The periodic and Embedded final checkpoints share one per-vessel loop.
    // Finding a call to Suspended is not enough: its true edge must skip the
    // body AND its deck/retention rows, but must not end the fleet sample.
    private static void VerifyShipyardCheckpointCapture(TypeDefinition bubbles, TypeDefinition yard)
    {
        var core = bubbles.Methods.Single(m => m.Name == "CaptureCheckpoint");
        foreach (string entry in new[] { "CaptureCurrentCheckpoint", "CaptureEmbeddedOwnerCheckpoint" })
            Assert(bubbles.Methods.Single(m => m.Name == entry).Body.Instructions.Any(i =>
                i.OpCode == OpCodes.Call && i.Operand is MethodReference called && called.FullName == core.FullName),
                entry + " must use the common per-vessel checkpoint capture");

        var code = core.Body.Instructions;
        Instruction Call(string method, string type) => code.Single(i => i.Operand is MethodReference m &&
            m.Name == method && m.DeclaringType.FullName == type);
        var hull = Call("CaptureVesselCheckpoint", bubbles.FullName);
        var deck = Call("CaptureSettledItems", bubbles.FullName);
        var yardGate = Call("Suspended", yard.FullName);
        var leaseGate = Call("IsScopedLeasePending", "SailwindCoop.Sync.CoopSessionContext");
        var wakeGate = code.Single(i => i.Operand is MethodReference m && m.Name == "ContainsKey" &&
            m.DeclaringType.Name == "Dictionary`2" && i.Previous?.Previous?.Operand is FieldReference f &&
            f.Name == "_pendingColdWakeupDeadlines");
        var firstLookup = code.First(i => i.Operand is MethodReference m &&
            (m.Name == "GetBoatByIndex" || m.Name == "FindByIndex"));

        foreach (var gate in new[] { wakeGate, yardGate, leaseGate })
        {
            var branch = gate.Next;
            var skip = branch.OpCode == OpCodes.Brtrue || branch.OpCode == OpCodes.Brtrue_S
                ? branch.Operand as Instruction
                : branch.OpCode == OpCodes.Brfalse || branch.OpCode == OpCodes.Brfalse_S ? branch.Next : null;
            Assert(gate.Previous.OpCode == yardGate.Previous.OpCode && Equals(gate.Previous.Operand, yardGate.Previous.Operand) &&
                gate.Offset < firstLookup.Offset && firstLookup.Offset < hull.Offset && hull.Offset < deck.Offset &&
                skip != null && skip.Offset > deck.Offset, gate.Operand + " must skip lookup, hull and deck for the same boat");
            var loopTest = code.Skip(code.IndexOf(skip)).First(i => i.OpCode.FlowControl != FlowControl.Next &&
                i.OpCode.FlowControl != FlowControl.Call);
            Assert(loopTest.OpCode.FlowControl == FlowControl.Cond_Branch && loopTest.Operand is Instruction next &&
                next.Offset < wakeGate.Offset && code.Skip(code.IndexOf(skip)).TakeWhile(i => i != loopTest)
                    .Any(i => i.OpCode == OpCodes.Add),
                gate.Operand + " must advance to the next simulated boat, not end the checkpoint");
        }
    }
}
