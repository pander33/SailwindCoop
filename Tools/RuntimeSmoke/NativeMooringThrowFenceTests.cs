using System;
using System.Collections;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void VerifyNativeMooringThrowFence()
    {
        var rope = new object();
        var dock = new object();
        var otherDock = new object();
        var frame = new object();
        int direct = 0, unrelated = 0, refused = 0;
        bool current = true, permitted = true;
        IEnumerator Native(bool loseScope = false, bool loseAccess = false)
        {
            yield return frame;
            if (loseScope) current = false;
            if (loseAccess) permitted = false;
            if (NativeMooringThrowFence.AllowsMoor(rope, otherDock)) unrelated++;
            if (NativeMooringThrowFence.AllowsMoor(rope, dock)) direct++;
        }
        void Drive(IEnumerator continuation)
        {
            Assert(continuation.MoveNext() && ReferenceEquals(continuation.Current, frame),
                "the original visual yield is not shortened or replaced");
            Assert(!continuation.MoveNext(), "the original iterator completes");
        }
        NativeMooringThrowFence Scoped(bool remote = false, bool loseScope = false, bool loseAccess = false)
            => new NativeMooringThrowFence(Native(loseScope, loseAccess), rope, dock, () => current, () => permitted,
                () => refused++, remote);

        // Negative control: exactly the unguarded source ordering, role loss
        // between yields, writes the spring because vanilla commits directly.
        Drive(Native(loseScope: true));
        Assert(direct == 1, "negative control must reproduce the old direct write after authority changed");
        current = true;
        Drive(Scoped(loseScope: true));
        Assert(direct == 1 && refused == 1, "a former scope may not commit a native spring");
        current = true;
        Drive(Scoped(loseAccess: true));
        Assert(direct == 1 && refused == 2, "permission must be rechecked at the delayed callback");
        permitted = true;
        int lifecycle = 7, captured = lifecycle;
        var discarded = new NativeMooringThrowFence(Native(), rope, dock, () => lifecycle == captured,
            () => permitted, () => refused++, false);
        Assert(discarded.MoveNext() && discarded.ScopeCurrent, "current local lifecycle stages the throw");
        lifecycle++;
        Assert(!discarded.ScopeCurrent && !discarded.MoveNext() && direct == 1 && refused == 3,
            "a same-route resync invalidates both the deferred request and the native callback");
        Drive(Scoped(remote: true));
        Assert(direct == 1 && refused == 3, "a current follower defers, rather than committing or refusing");
        Drive(Scoped());
        Assert(direct == 2 && unrelated == 5 && NativeMooringThrowFence.AllowsMoor(rope, dock),
            "current owner commits; other or non-callback mooring is untouched");
    }

    private static void VerifyNativeMooringRecovery()
    {
        const uint actor = 21, other = 22, pickup = 919, newer = 920, senderLayout = 231, distinctLocalLayout = 551;
        var ledger = new NativeMooringCancelLedger();
        Assert(!ledger.Record(0, 0, 0, actor, pickup, senderLayout, false) && ledger.IsRetired(actor, pickup, senderLayout),
            "cancel-before-pickup retires exactly that earlier pickup without creating a holder");
        Assert(!ledger.IsRetired(actor, newer, senderLayout) && !ledger.IsRetired(other, pickup, senderLayout) &&
            !ledger.IsRetired(actor, pickup, distinctLocalLayout), "no different holder, pickup, or layout is fenced");
        Assert(!ledger.Record(other, pickup, senderLayout, actor, pickup, senderLayout, false) &&
            !ledger.Record(actor, newer, senderLayout, actor, pickup, senderLayout, false),
            "same-scope stale cancel leaves another participant or the same actor's newer hold intact");
        Assert(!ledger.Record(actor, pickup, senderLayout, actor, pickup, distinctLocalLayout, false),
            "the comparison uses the original sender layout, not our native hierarchy names");
        Assert(ledger.Record(actor, pickup, senderLayout, actor, pickup, senderLayout, false),
            "an exact previous accepted hold still releases after a roster-only epoch change");
        Assert(!ledger.Record(actor, pickup, senderLayout, actor, pickup, senderLayout, true) &&
            !NativeMooringCarryAuthority.MatchesHold(actor, 0, actor, pickup),
            "actual native hand, spring attachment and pose-only records are not a releasable hold");
        Assert(NativeMooringCarryAuthority.CanAcceptPickup(0, actor, false) &&
            NativeMooringCarryAuthority.CanAcceptPickup(actor, actor, false) &&
            !NativeMooringCarryAuthority.CanAcceptPickup(other, actor, false) &&
            !NativeMooringCarryAuthority.CanAcceptPickup(0, actor, true),
            "a member's real-hand reassertion can recover a vacant or their own hold, never another participant's");
        Assert(NativeMooringCarryAuthority.RejectsPredictedPickup(actor, pickup, actor, pickup, other) &&
            !NativeMooringCarryAuthority.RejectsPredictedPickup(actor, newer, actor, pickup, other) &&
            !NativeMooringCarryAuthority.RejectsPredictedPickup(actor, pickup, other, pickup, other) &&
            !NativeMooringCarryAuthority.RejectsPredictedPickup(actor, pickup, actor, pickup, actor),
            "only an explicit reply to the current predicted hand triggers its release");
        Assert(NativeMooringCarryAuthority.IsAfterPickup(newer, pickup) &&
            NativeMooringCarryAuthority.IsAfterPickup(1, uint.MaxValue - 1) &&
            !NativeMooringCarryAuthority.IsAfterPickup(pickup, newer) &&
            !NativeMooringCarryAuthority.IsAfterPickup(pickup, pickup) &&
            !NativeMooringCarryAuthority.IsAfterPickup(0, pickup),
            "an older Moor must not target a new pickup after a refit or input race");

        Assert(NativeMooringCarryAuthority.DockAvailable(true, false, false, false), "a free spring allows mooring");
        Assert(NativeMooringCarryAuthority.DockAvailable(true, true, true, true), "exact committed spring is idempotent");
        Assert(!NativeMooringCarryAuthority.DockAvailable(true, true, false, true) &&
            !NativeMooringCarryAuthority.DockAvailable(true, true, false, false) &&
            !NativeMooringCarryAuthority.DockAvailable(false, false, false, false),
            "neither a second rope from the same boat nor another boat may take an already claimed spring");
        Assert(NativeMooringCarryAuthority.CanRestoreVisual(true, false, false, false) &&
            !NativeMooringCarryAuthority.CanRestoreVisual(false, false, false, false) &&
            !NativeMooringCarryAuthority.CanRestoreVisual(true, true, false, false) &&
            !NativeMooringCarryAuthority.CanRestoreVisual(true, false, true, false) &&
            !NativeMooringCarryAuthority.CanRestoreVisual(true, false, false, true),
            "visual cancellation cannot reset a newer wrapper, hand, joint, or holder");

        bool scope = true, dockFree = true, collider = true;
        int position = 0, nativeTail = 0, repairs = 0;
        IEnumerator Move()
        {
            position = 1; collider = false; yield return null;
            nativeTail++; position = 2; collider = true;
        }
        NativeMooringThrowFence Start() => new NativeMooringThrowFence(Move(), new object(), new object(),
            () => scope, () => dockFree, () => { repairs++; position = 0; collider = true; }, false);
        var lost = Start();
        Assert(lost.MoveNext() && !collider && !lost.CompletedVisual, "native visually launched");
        scope = false;
        Assert(!lost.MoveNext() && lost.Cancelled && collider && position == 0 && nativeTail == 0 && repairs == 1,
            "stale scope repairs before another native position/collider write");
        lost.Dispose();
        Assert(repairs == 1, "late dispose does not overwrite restoration");
        scope = true;
        var occupied = Start();
        Assert(occupied.MoveNext(), "two launches can see the same empty bollard initially");
        dockFree = false;
        Assert(!occupied.MoveNext() && occupied.Cancelled && !occupied.CompletedVisual && nativeTail == 0 && repairs == 2,
            "the second throw stops when the first consumes its bollard");
        dockFree = true;
        var timedOut = Start();
        Assert(timedOut.MoveNext(), "deadline will be reached before native animation completed");
        timedOut.Cancel();
        Assert(!timedOut.MoveNext() && !timedOut.CompletedVisual && repairs == 3 && collider,
            "deadline cleanup cannot be treated as a finished throw");

        var rope = new object(); var dock = new object();
        bool renewedHold = false, committed = false;
        IEnumerator LateCommit()
        {
            yield return null;
            committed = NativeMooringThrowFence.AllowsMoor(rope, dock);
        }
        var heldAgain = new NativeMooringThrowFence(LateCommit(), rope, dock, () => true, () => true,
            () => repairs++, false, commitAllowed: () => !renewedHold);
        Assert(heldAgain.MoveNext(), "starting a throw from a genuine hand is allowed");
        renewedHold = true;
        Assert(!heldAgain.MoveNext() && heldAgain.Cancelled && !committed && repairs == 4,
            "a newly held endpoint cannot be overwritten by the old native finalizer");
    }

    private static void VerifyNativeMooringThrowWiring()
    {
        using var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath());
        var supportedModules = new[] { new Guid("4faf6eb3-f8f7-4713-af9c-79463d20a494"),
            new Guid("49688f5d-3fcb-4006-adf8-11d16422a6c2") };
        // Exercise the runtime gate, not only the wrapper's existence in the DLL.
        if (!supportedModules.Contains(game.MainModule.Mvid)) return;
        WithRuntimeAssembly(asm =>
        {
            var patch = asm.GetType("SailwindCoop.Sync.MooringCarryPatches", true);
            var active = patch.GetProperty("UsesVerifiedNativeThrow",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Assert((bool)active.GetValue(null), "known direct-commit native iterator must select the scoped throw fence");
            var qualifies = patch.GetMethod("IsVerifiedDirectThrowModule",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            bool Qualifies(Guid id) => (bool)qualifies.Invoke(null, new object[] { id });
            Assert(supportedModules.All(Qualifies), "both verified exact modules must use the fence");
            Assert(!Qualifies(Guid.Empty) && !Qualifies(new Guid("13f021ee-fed6-4005-b1a5-d0f7dbe59990")) &&
                !Qualifies(new Guid("d0072d93-2cdf-400d-b2f6-6a194a0bc024")),
                "unknown or unqualified adjacent modules must not be granted an unverified ABI");
        });
        var rope = game.MainModule.GetType("PickupableBoatMooringRope");
        Assert(rope.Methods.Any(m => m.Name == "ThrowRopeSequence" &&
            m.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(new[] { "Vector3", "GPButtonDockMooring" })),
            "the exact verified two-argument iterator factory still exists");
        var state = rope.NestedTypes.Single(t => t.Name.StartsWith("<ThrowRopeSequence>"));
        bool Calls(MethodDefinition m, string target) => m.Body.Instructions.Any(
            i => i.Operand is MethodReference call && call.Name == target);
        Assert(Calls(state.Methods.Single(m => m.Name == "MoveNext"), "MoorTo"),
            "the native iterator finalizes directly, not through the guarded legacy trigger");
        var throwTo = rope.Methods.Single(m => m.Name == "ThrowRopeTo");
        Assert(Calls(throwTo, "ThrowRopeSequence") && Calls(throwTo, "StartCoroutine"),
            "the native click launches this exact deferred iterator");
        var moorTo = rope.Methods.Single(m => m.Name == "MoorTo");
        Assert(Calls(moorTo, "set_connectedBody") &&
            moorTo.Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld &&
                i.Operand is FieldReference f && f.DeclaringType.Name == "SaveableObject" && f.Name == "extraSetting"),
            "deferred MoorTo mutates both the physical spring and the save flag");

        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        MethodDefinition Find(string type, string method) => plugin.MainModule.Types.Single(t => t.Name == type)
            .Methods.Single(m => m.Name == method);
        Assert(Calls(Find("MooringPatches", "PreMoorTo"), "AllowsMoor") &&
            Calls(Find("MooringCarryPatches", "PostNativeThrowSequence"), "CaptureNativeThrowScope") &&
            Calls(Find("MooringSync", "TickPendingThrows"), "get_ScopeCurrent") &&
            Calls(Find("MooringSync", "ResetClientResync"), "InvalidateNativeThrowScope") &&
            Calls(Find("MooringSync", "Clear"), "InvalidateNativeThrowScope") &&
            !Calls(Find("MooringSync", "ClearPendingThrows"), "InvalidateNativeThrowScope"),
            "the real native callback and deferred fallback both fence the captured scope");
        Assert(Calls(Find("MooringSync", "OnCarryCancel"), "Record") &&
            Calls(Find("MooringSync", "OnCarryCancel"), "ResetUnheldNativeRopeVisual") &&
            !Calls(Find("MooringSync", "OnCarryCancel"), "ReturnRope") &&
            Calls(Find("MooringSync", "OnCarryRequest"), "MatchesHold") &&
            Calls(Find("MooringSync", "OnCarryRequest"), "CanAcceptPickup") &&
            Calls(Find("MooringSync", "OnCarryState"), "RejectsPredictedPickup") &&
            Calls(Find("MooringSync", "OnCarryState"), "DiscardRejectedNativeThrow") &&
            !Calls(Find("MooringSync", "DiscardRejectedNativeThrow"), "FlushDeferredThrowDrop") &&
            Calls(Find("MooringSync", "OnMooringRequest"), "IsAfterPickup") &&
            Calls(Find("MooringSync", "OnCarryRequest"), "IsRetired"),
            "the real incoming paths require a matching pickup and cannot start a stale return tween");
        Assert(Calls(Find("MooringSync", "TickPendingThrows"), "get_CompletedVisual") &&
            Calls(Find("MooringSync", "Apply"), "DockAvailable") &&
            Calls(Find("MooringSync", "ApplyHandoverLink"), "DockAvailable") &&
            Calls(Find("MooringPatches", "PreMoorTo"), "DockAvailable"),
            "the deadline cannot complete an unfinished throw, and all actual commit paths check occupancy");
    }
}
