using System;
using System.Reflection;
using System.Linq;
using Mono.Cecil;

internal static partial class Program
{
    // Private adapter checks and the shared simulated lifetime. Object tokens
    // only. No Unity, host/database, save, ACL, socket, or process is created.
    private static void VerifyEmbeddedUnityWholeAttempt()
    {
        VerifyEmbeddedOwnerAttempt();
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var coop = plugin.MainModule.GetType("SailwindCoop.Runtime.CoopBehaviour");
            var host = plugin.MainModule.GetType("SailwindCoop.Runtime.EmbeddedHostController");
            MethodDefinition Find(TypeDefinition type, string name) => type.Methods.Single(m => m.Name == name);
            bool Calls(MethodDefinition method, string target) => method.Body.Instructions.Any(
                i => i.Operand is MethodReference call && call.Name == target);
            var entry = Find(coop, "TryConnectEmbeddedOwner");
            var common = Find(coop, "StartDedicatedClientSessionCore");
            var reset = Find(coop, "TeardownSession");
            var exit = Find(host, "TryStopPublishedOwner");
            Assert(Calls(Find(host, "TrySaveConnectedOwner"), "TryStopPublishedOwner") && Calls(exit, "GetMenuStopTarget") && Calls(exit, "TryRunMenuStop") &&
                !Calls(exit, "TryBeginMenuStopScope") && !Calls(exit, "EndMenuStopScope"),
                "the private adapter lends its exact candidate to the normal stop controller");
            Assert(Calls(entry, "StartDedicatedClientSessionCore") && !Calls(entry, "Connect") &&
                Calls(common, "CanInvokeOwnerConnect") && Calls(common, "Connect") &&
                Calls(reset, "TryHoldOwnerDuringReset") && Calls(reset, "Stop") &&
                Calls(reset, "TryCancelOwnerPreparation") &&
                !Calls(Find(host, "Stop"), "TryHoldOwnerDuringReset"),
                "only the private ordinary entry can pass one exact reset hold; public Stop is never held");
            var commonAttempt = plugin.MainModule.GetType("SailwindCoop.WorldServer.EmbeddedOwnerAttempt");
            var begin = Find(host, "TryBeginOwnerAttempt");
            Assert(commonAttempt != null && !commonAttempt.IsPublic &&
                begin.Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Newobj &&
                    i.Operand is MethodReference ctor && ctor.DeclaringType.FullName == commonAttempt.FullName) &&
                Calls(Find(host, "CanAdvanceOwnerAttempt"), "CanAdvance") &&
                Calls(Find(coop, "TryPublishOwnerJoin"), "TryPublishOwner") &&
                Calls(Find(host, "TryPublishOwner"), "TryRetainPublished") &&
                Calls(Find(host, "TryPublishOwner"), "MatchesOwnerRoute") &&
                Calls(Find(host, "DetachOwnerAttempt"), "DetachForOwnerRetirement"),
                "the actual private start, owner acceptance and teardown use the shared attempt; the runner does not admit a player");
            var driver = Find(coop, "TryStartPrivateOwnerSession");
            var standard = Find(coop, "TryStartStandardEmbeddedOwnerSession");
            var create = Find(coop, "TryStartNewStandardEmbeddedOwnerWithAudience");
            var resume = Find(coop, "TryStartContinueStandardEmbeddedOwnerWithAudience");
            var localGuests = Find(coop, "TryStartStandardEmbeddedOwnerWithLocalGuests");
            var start = Find(coop, "TryStartPreparedOwner");
            var explicitAction = Find(coop, "StartPrivateOwnerFromActions");
            var listener = Find(host, "TryStartOwnerListener");
            var adapter = host.NestedTypes.Single(t => t.Name == "UnityOwnerPreparation");
            Assert(Calls(listener, "TryBeginOwnerAttempt") && Calls(listener, "PrepareAccess") &&
                Calls(listener, "TryOpenOwnerAttempt") && Calls(listener, "Preflight") && Calls(listener, "TryBind") &&
                Calls(listener, "TryCancelOwnerPreparation") &&
                Calls(Find(adapter, "PrepareAccess"), "TryPreparePrivateUnityQaAccess") &&
                Calls(Find(adapter, "Preflight"), "TryPreflightPrivateUnityQaOrdinary") &&
                Calls(Find(adapter, "TryBind"), "TryBindPrivateUnityQaOrdinary") &&
                Calls(Find(host, "DetachOwnerAttempt"), "OnOwnerDetached"),
                "common listener lifecycle retains the private profile, manifest and bind checks");
            Assert(Calls(explicitAction, "TryStartPrivateOwnerSession") &&
                Calls(driver, "TryStartPreparedOwner") && Calls(driver, "TryCancelOwnerPreparation") &&
                Calls(start, "TryStartOwnerListener") && Calls(start, "StageLink") &&
                Calls(start, "TryConnectEmbeddedOwner") && Calls(start, "TryCancelOwnerPreparation") &&
                Calls(Find(adapter, "StageLink"), "StagePrivateUnityQaOwnerLink") &&
                Calls(entry, "RollbackOwnerConnect") && Calls(reset, "ForgetOwnerJoin") &&
                Calls(Find(coop, "TryPublishOwnerJoin"), "MatchesApproval") &&
                Calls(Find(host.NestedTypes.Single(t => t.Name == "PrivateQaOwnerLink"), "MatchesApproval"),
                    "HasPrivateUnityQaMatchingCanonicalOffers") &&
                !localGuests.IsPublic && Calls(localGuests, "TryStartPreparedOwner") &&
                !plugin.MainModule.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).Any(
                    m => Calls(m, localGuests.Name) ||
                        (m != explicitAction && Calls(m, "TryStartPrivateOwnerSession")) ||
                        (m != driver && m != standard && m != localGuests && m != create && m != resume &&
                            Calls(m, "TryStartPreparedOwner")) ||
                        (m != start && Calls(m, "TryConnectEmbeddedOwner"))),
                "the private action and ordinary commands reuse one staged driver and one canonical connect");
        }

        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            var original = new object();
            var replacement = new object();
            var gateType = assembly.GetType("SailwindCoop.Runtime.EmbeddedOwnerConnectOnce", true);
            object gate = Activator.CreateInstance(gateType, hidden, null, new object[] { original, 71L }, null);
            bool Gate(string method, object owner, long ticket) =>
                (bool)gateType.GetMethod(method, hidden).Invoke(gate, new[] { owner, (object)ticket });
            Assert(!Gate("TryBegin", replacement, 70L) && !Gate("TryBegin", original, 69L) &&
                Gate("TryBegin", original, 70L) && !Gate("CanInvoke", original, 70L),
                "no wrong link or previous ticket, and no connect until actual exact reset hold");
            Assert(!Gate("TryHoldReset", replacement, 70L) && Gate("TryHoldReset", original, 70L) &&
                !Gate("TryHoldReset", original, 70L) && Gate("CanInvoke", original, 70L) &&
                !Gate("CanInvoke", original, 71L),
                "the hold is one-shot and only the single expected next ordinary attempt may be invoked");
            gateType.GetMethod("End", hidden).Invoke(gate, new[] { replacement });
            Assert(Gate("CanInvoke", original, 70L), "stale exit cannot clear the retained attempt");
            gateType.GetMethod("End", hidden).Invoke(gate, new[] { original });
            Assert(!Gate("CanInvoke", original, 70L) && !Gate("TryBegin", original, 70L),
                "exact exit removes the hold and forbids duplicate ordinary invocation");
        });
    }

    // Test the same runtime type in QA and in ordinary artifacts, without a Unity player.
    private static void VerifyEmbeddedOwnerAttempt()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var module = plugin.MainModule;
            var coop = module.GetType("SailwindCoop.Runtime.CoopBehaviour");
            var host = module.GetType("SailwindCoop.Runtime.EmbeddedHostController");
            var start = coop.Methods.Single(m => m.Name == "TryStartPreparedOwner");
            var connect = coop.Methods.Single(m => m.Name == "TryConnectEmbeddedOwner");
            var listener = host.Methods.Single(m => m.Name == "TryStartOwnerListener");
            var stop = host.Methods.Single(m => m.Name == "TryStopPublishedOwner");
            Assert(start.IsPrivate && connect.IsPrivate && !listener.IsPublic && stop.IsPrivate,
                "all editions contain the same internal owner lifecycle");
            if (!host.NestedTypes.Any(t => t.Name == "PrivateQaOwnerLink"))
            {
                var command = coop.Methods.Single(m => m.Name == "TryStartStandardEmbeddedOwnerSession");
                var newCommand = coop.Methods.Single(m => m.Name == "TryStartNewStandardEmbeddedOwnerSession");
                var localGuests = coop.Methods.Single(m => m.Name == "TryStartStandardEmbeddedOwnerWithLocalGuests");
                var create = coop.Methods.Single(m => m.Name == "TryStartNewStandardEmbeddedOwnerWithAudience");
                var resume = coop.Methods.Single(m => m.Name == "TryStartContinueStandardEmbeddedOwnerWithAudience");
                var calls = module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody)
                    .SelectMany(m => m.Body.Instructions.Select(i => new { caller = m, target = i.Operand as MethodReference }));
                Assert(!command.IsPublic && !newCommand.IsPublic && !localGuests.IsPublic && !calls.Any(c =>
                    c.target?.FullName == newCommand.FullName || c.target?.FullName == localGuests.FullName ||
                    (c.caller != newCommand && c.target?.FullName == command.FullName) ||
                    (c.caller != command && c.caller != localGuests && c.caller != create && c.caller != resume &&
                        c.target?.FullName == start.FullName) ||
                    (c.caller != start && (c.target?.FullName == connect.FullName || c.target?.FullName == listener.FullName))),
                    "closed New and M4 have no shipping callers; no caller bypasses the common owner driver");
            }
        }
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = assembly.GetType("SailwindCoop.WorldServer.EmbeddedOwnerAttempt");
            Assert(type != null, "the pure shared runner is built independently of EmbeddedOwnerFixture");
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
            Assert(!Call(first, "IsObservable", original) && Result(first) == "Pending" && retired == 0,
                "read-only observation cannot latch expiry or tear down the candidate");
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
            type.GetMethod("DetachForOwnerRetirement", hidden).Invoke(stopped, new[] { replacement });
            Assert(Result(stopped) == "Pending", "a stale external owner cannot detach the current attempt");
            type.GetMethod("DetachForOwnerRetirement", hidden).Invoke(stopped, new[] { original });
            Assert(Result(stopped) == "Cancelled" && !Call(stopped, "TryCancel", original) && retired == 4,
                "external exact owner stop remains sole teardown");
            object throwing = Start(original, () => { retired++; throw new InvalidOperationException("test cleanup"); }, () => now);
            try { Call(throwing, "TryCancel", original); throw new Exception("expected teardown fault"); }
            catch (TargetInvocationException e) when (e.InnerException is InvalidOperationException) { }
            Assert(Result(throwing) == "Cancelled" && !Call(throwing, "TryCancel", original) && retired == 5,
                "teardown failure must not un-latch or repeat");

            object live = Start(original, () => { retired++; }, () => now);
            Assert(!Call(live, "TryRetainPublished", replacement) && Call(live, "TryRetainPublished", original) &&
                !Call(live, "TryRetainPublished", original), "only the exact attempt can publish once");
            now += 100;
            Assert(Call(live, "CanAdvance", original) && Call(live, "TryCancel", original) && retired == 6,
                "published owner survives the startup deadline and retires once");
            object late = Start(original, () => { retired++; }, () => now);
            now += 10;
            Assert(!Call(late, "TryRetainPublished", original) && Result(late) == "TimedOut" && retired == 7,
                "late Playing never revives a timed-out owner");

            bool reenter = false, innerRetained = false;
            int reentrantRetired = 0;
            object reentrant = null;
            reentrant = Start(original, () => reentrantRetired++, () =>
            {
                if (reenter)
                {
                    reenter = false;
                    innerRetained = Call(reentrant, "TryRetainPublished", original);
                }
                return now;
            });
            reenter = true;
            Assert(!Call(reentrant, "TryRetainPublished", original) && innerRetained &&
                !Call(reentrant, "TryRetainPublished", original) && reentrantRetired == 0,
                "same-attempt reentry during clock sampling has exactly one retention result");
            now += 100;
            Assert(Call(reentrant, "CanAdvance", original) &&
                !Call(reentrant, "TryCancel", replacement) && Call(reentrant, "TryCancel", original) &&
                !Call(reentrant, "TryCancel", original) && reentrantRetired == 1,
                "the retained attempt still owns one exact retirement past the startup deadline");
        });
    }
}
