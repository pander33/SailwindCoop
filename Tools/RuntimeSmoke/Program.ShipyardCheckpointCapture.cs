using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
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

        // Periodic shipyard preview presence must run in BubbleClientController.Tick (for both leaders and followers)
        // without altering CaptureCheckpoint's unpaid-preview exclusion invariant above.
        var tick = bubbles.Methods.Single(m => m.Name == "Tick");
        Assert(tick.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                mr.DeclaringType.FullName == bubbles.FullName && mr.Name == "SyncShipyardPreviewPresence"),
            "BubbleClientController.Tick must emit shipyard preview presence keepalives");
        var previewSync = bubbles.Methods.Single(m => m.Name == "SyncShipyardPreviewPresence");
        Assert(previewSync.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                mr.DeclaringType.FullName == "SailwindCoop.Net.ShipyardPreviewWire" && mr.Name == "Encode"),
            "SyncShipyardPreviewPresence must encode ShipyardPreviewWire envelopes");

        VerifyShipyardPierPreviewHoldAndRefitInvariants(bubbles, yard);
    }

    private static void VerifyShipyardPierPreviewHoldAndRefitInvariants(TypeDefinition bubbles, TypeDefinition yard)
    {
        var module = yard.Module;
        var holdTable = module.GetType("SailwindCoop.Sync.VesselBodyHoldTable");
        var boatSync = module.GetType("SailwindCoop.Sync.BoatSync");

        bool Calls(MethodDefinition m, string declaringName, string methodName) =>
            m.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                mr.DeclaringType.Name == declaringName && mr.Name == methodName);

        // 1. VesselBodyHoldTable.AcquireOrTransfer + ShipyardSync.ReleasePier must never poison OriginalKinematic=true
        //    from a temporary pier preview hold.
        var acquire = holdTable.Methods.Single(m => m.Name == "AcquireOrTransfer");
        Assert(Calls(acquire, "ShipyardSync", "HoldsPierBody") &&
               Calls(acquire, "VesselBodyHoldTable", "ResolveOriginalKinematic"),
            "VesselBodyHoldTable.AcquireOrTransfer must exclude ShipyardSync's temporary pier hold from OriginalKinematic");

        var releasePier = yard.Methods.Single(m => m.Name == "ReleasePier");
        Assert(Calls(releasePier, "VesselBodyHoldTable", "ClearTemporaryPierHoldKinematic") &&
               Calls(releasePier, "VesselBodyHoldTable", "IsHeld") &&
               Calls(releasePier, "BoatSync", "DrivesBody"),
            "ShipyardSync.ReleasePier must clear temporary pier-hold kinematic ownership when handing off to BoatSync/VesselBodyHoldTable");

        var claimBody = boatSync.Methods.Single(m => m.Name == "TryClaimBody");
        Assert(Calls(claimBody, "ShipyardSync", "HoldsPierBody") &&
               Calls(claimBody, "VesselBodyHoldTable", "ResolveOriginalKinematic"),
            "BoatSync.TryClaimBody must exclude temporary pier hold from PrevKinematic");

        // 2. CommitLocal must advance DynamicBoatCloneManager applied generation and never call CaptureRopeLengths
        //    synchronously while detached sails are awaiting end-of-frame Destroy().
        var commit = yard.Methods.Single(m => m.Name == "CommitLocal");
        Assert(Calls(commit, "DynamicBoatCloneManager", "AdvanceAppliedGeneration") &&
               Calls(commit, "ShipyardSync", "UpdateCommittedRopeLengthsAfterCommit") &&
               !Calls(commit, "ShipyardSync", "CaptureRopeLengths"),
            "ShipyardSync.CommitLocal must advance clone AppliedGeneration and defer structural rope recapture past Destroy()");
        var yardTick = yard.Methods.Single(m => m.Name == "Tick");
        var recapture = yard.Methods.Single(m => m.Name == "TryRecaptureCommittedRopes");
        Assert(Calls(yardTick, "ShipyardSync", "TryRecaptureCommittedRopes") &&
               Calls(recapture, "ShipyardSync", "MatchesCommittedLayout") &&
               Calls(recapture, "ShipyardSync", "CaptureRopeLengths"),
            "ShipyardSync.Tick must recapture committed ropes after ReadyFrame only when layout matches committed");

        // 3. BubbleClientController.OnBubbleAssign must close local pier preview on Leader -> Follower demotion
        //    and clear continuing pier preview entries in both pending and non-pending branches.
        var onAssign = bubbles.Methods.Single(m => m.Name == "OnBubbleAssign");
        Assert(Calls(onAssign, "ShipyardSync", "IsLocalPierPreview") &&
               Calls(onAssign, "ShipyardSync", "CloseForHandover") &&
               onAssign.Body.Instructions.Count(i => i.Operand is MethodReference mr &&
                   mr.DeclaringType.Name == "VesselHandoverClient" && mr.Name == "ClearContinuingPierPreview") >= 3,
            "BubbleClientController.OnBubbleAssign must close pier preview on demotion and clear continuing pier preview markers");

        // 4. Runtime check of VesselBodyHoldTable.OriginalKinematic preservation during pier preview ->
        //    FreezeForHandover -> ReleasePier() -> ReleaseToNative().
        WithRuntimeAssembly(asm =>
        {
            const BindingFlags any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var yardRt = asm.GetType("SailwindCoop.Sync.ShipyardSync", true);
            var holdRt = asm.GetType("SailwindCoop.Sync.VesselBodyHoldTable", true);
            var rbType = Type.GetType("UnityEngine.Rigidbody, UnityEngine.PhysicsModule", true);

            var holdsPierBody = yardRt.GetMethod("HoldsPierBody", any);
            var resolveOrig = holdRt.GetMethod("ResolveOriginalKinematic", any);
            var instanceField = yardRt.GetField("<Instance>k__BackingField", any) ?? yardRt.GetField("Instance", any);
            var heldBodyField = yardRt.GetField("_heldBody", any);
            Assert(holdsPierBody != null && resolveOrig != null && instanceField != null && heldBodyField != null,
                "ShipyardSync/VesselBodyHoldTable pier-hold reflection members missing");

            object savedInstance = instanceField.GetValue(null);
            try
            {
                object fakeYard = FormatterServices.GetUninitializedObject(yardRt);
                object pierHeldBody = FormatterServices.GetUninitializedObject(rbType);
                object alreadyKinematicBody = FormatterServices.GetUninitializedObject(rbType);

                instanceField.SetValue(null, fakeYard);
                heldBodyField.SetValue(fakeYard, pierHeldBody);

                // Pier-held body: was dynamic before BeginPreview, so FreezeForHandover must capture OriginalKinematic=false.
                bool heldA = (bool)holdsPierBody.Invoke(null, new[] { pierHeldBody });
                bool origA = (bool)resolveOrig.Invoke(null, new object[] { true, heldA });
                Assert(heldA && !origA,
                    "pier-held body acquired by VesselBodyHoldTable during FreezeForHandover must record OriginalKinematic=false");

                // Pre-existing kinematic body (not held by BeginPreview): _heldBody != body, so OriginalKinematic=true is preserved.
                bool heldB = (bool)holdsPierBody.Invoke(null, new[] { alreadyKinematicBody });
                bool origB = (bool)resolveOrig.Invoke(null, new object[] { true, heldB });
                Assert(!heldB && origB,
                    "body that was already kinematic before BeginPreview must preserve OriginalKinematic=true");

                // After ReleasePier() clears _heldBody, HoldsPierBody returns false while the recorded OriginalKinematic=false
                // remains intact for ReleaseToNative().
                heldBodyField.SetValue(fakeYard, null);
                Assert(!(bool)holdsPierBody.Invoke(null, new[] { pierHeldBody }),
                    "HoldsPierBody must return false after ReleasePier clears _heldBody");
                Assert(!(bool)resolveOrig.Invoke(null, new object[] { false, false }),
                    "dynamic body without pier hold must record OriginalKinematic=false");
            }
            finally
            {
                instanceField.SetValue(null, savedInstance);
            }
        });
    }
}
