using System;
using System.Reflection;

internal static partial class Program
{
    // Reflection over the private QA artifact; simulated clock and object tokens
    // only. No Unity, host/database, save, ACL, socket, or process is created.
    private static void VerifyEmbeddedUnityWholeAttempt() => WithRuntimeAssembly(assembly =>
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = assembly.GetType("SailwindCoop.Runtime.EmbeddedUnityWholeAttempt");
        Assert(type != null, "select the private EmbeddedOwnerFixture=true SailwindCoop.dll");
        object Start(object owner, Action teardown, Func<long> clock, long window = 10L) =>
            Activator.CreateInstance(type, hidden, null, new object[] { owner, teardown, clock, window }, null);
        bool Call(object attempt, string method, object owner) =>
            (bool)type.GetMethod(method, hidden).Invoke(attempt, new[] { owner });
        string Result(object attempt) => type.GetProperty("Result", hidden).GetValue(attempt).ToString();

        long now = 100L;
        int retired = 0;
        var original = new object();
        var replacement = new object();
        object first = null;
        first = Start(original, () =>
        {
            retired++;
            Assert(!Call(first, "TryCancel", original), "reentrant teardown cannot retire twice");
        }, () => now);
        Assert(!Call(first, "TryCancel", replacement) && retired == 0, "wrong preparation cannot cancel");
        now = 109L;
        Assert(Call(first, "CanAdvance", original), "deadline not reached");
        now = 110L;
        Assert(!Call(first, "TryComplete", original) && Result(first) == "TimedOut" && retired == 1,
            "exact deadline wins over completion and retires once");
        Assert(!Call(first, "CanAdvance", original) && !Call(first, "TryCancel", original) && retired == 1,
            "timeout is sticky");

        int stepRetired = 0;
        object acrossStep = Start(original, () => { stepRetired++; }, () => now);
        Assert(Call(acrossStep, "CanAdvance", original), "exact lease permits a synchronous step");
        now += 10;
        Assert(!Call(acrossStep, "CanAdvance", replacement) && Result(acrossStep) == "Pending" && stepRetired == 0,
            "stale synchronous callback cannot consume a live-at-expiry lease");
        Assert(!Call(acrossStep, "CanAdvance", original) && Result(acrossStep) == "TimedOut" && stepRetired == 1,
            "post-step cutoff cannot publish retention after expiry");

        object second = Start(replacement, () => { retired++; }, () => now);
        Assert(!Call(second, "TryCancel", original) && Call(second, "TryComplete", replacement) &&
            Result(second) == "Completed" && retired == 2, "stale cancellation cannot retire replacement");
        Assert(!Call(second, "TryComplete", replacement) && retired == 2, "completion remains one-shot");

        object regressed = Start(original, () => { retired++; }, () => now);
        now--;
        Assert(!Call(regressed, "CanAdvance", original) && Result(regressed) == "ClockFault" && retired == 3,
            "clock regression fails closed");
        object unreadable = Start(original, () => { retired++; }, () => throw new InvalidOperationException());
        Assert(!Call(unreadable, "CanAdvance", original) && Result(unreadable) == "ClockFault" && retired == 4,
            "initial clock failure has one terminal retirement");

        object stopped = Start(original, () => { retired++; }, () => now);
        type.GetMethod("DetachForOwnerRetirement", hidden).Invoke(stopped, new[] { original });
        Assert(Result(stopped) == "Cancelled" && !Call(stopped, "TryCancel", original) && retired == 4,
            "external exact owner stop remains sole teardown");
        object throwing = Start(original, () => { retired++; throw new InvalidOperationException("test cleanup"); }, () => now);
        try { Call(throwing, "TryCancel", original); throw new Exception("expected teardown fault"); }
        catch (TargetInvocationException e) when (e.InnerException is InvalidOperationException) { }
        Assert(Result(throwing) == "Cancelled" && !Call(throwing, "TryCancel", original) && retired == 5,
            "teardown failure must not un-latch or repeat");
    });
}
