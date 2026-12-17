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
        Assert(direct == 2 && unrelated == 6 && NativeMooringThrowFence.AllowsMoor(rope, dock),
            "current owner commits; other or non-callback mooring is untouched");
    }

    private static void VerifyNativeMooringThrowWiring()
    {
        using var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath());
        if (game.MainModule.Mvid != new Guid("4faf6eb3-f8f7-4713-af9c-79463d20a494")) return;
        var rope = game.MainModule.GetType("PickupableBoatMooringRope");
        Assert(rope.Methods.Any(m => m.Name == "ThrowRopeSequence" &&
            m.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(new[] { "Vector3", "GPButtonDockMooring" })),
            "the exact verified two-argument iterator factory still exists");
        var state = rope.NestedTypes.Single(t => t.Name.StartsWith("<ThrowRopeSequence>"));
        bool Calls(MethodDefinition m, string target) => m.Body.Instructions.Any(
            i => i.Operand is MethodReference call && call.Name == target);
        Assert(Calls(state.Methods.Single(m => m.Name == "MoveNext"), "MoorTo"),
            "stock 1.0.3 finalizes the exact coroutine directly, not through the guarded legacy trigger");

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
    }
}
