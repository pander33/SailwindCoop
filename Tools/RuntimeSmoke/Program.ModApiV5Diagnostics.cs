using System;
using System.Text;

internal static partial class Program
{
    private static void VerifyModApiV5DiagnosticOwnership() => WithRuntimeAssembly(asm =>
    {
        Type runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
        Type policy = asm.GetType("SailwindCoop.Net.ModWorldStatus", true);
        V5Register(asm, "com.smoke.diag-self");
        V5Register(asm, "com.smoke.diag-adapter", self: false);
        string view = (string)runtime.GetMethod("DescribeSession", V5Static).Invoke(null, null);
        const string pending = " schema 1 (SessionSymmetric): Pending / AwaitSessionStart | World policy: not joined | Sync: ";
        Assert(view.Contains("com.smoke.diag-self" + pending + "self-managed"),
            "F8 shows the registration's actual self-sync owner without implying that a bare test runtime is Solo or joined");
        Assert(view.Contains("com.smoke.diag-adapter" + pending + "adapter allowed if installed"),
            "F8 does not claim that every mod uses an installed built-in adapter");
        Assert(view.Contains("State bindings: none"), "F8 distinguishes no state bindings from cached keys");

        string Format(string status, bool selfSynced)
        {
            var text = new StringBuilder();
            runtime.GetMethod("AppendModSynchronization", V5Static).Invoke(null,
                new object[] { text, true, Enum.Parse(policy, status), selfSynced });
            return text.ToString();
        }
        Assert(Format("Required", true).Contains("World policy: Required | Sync: self-managed") &&
               Format("Optional", false).Contains("World policy: Optional | Sync: adapter allowed if installed") &&
               Format("Inactive", true).Contains("World policy: Inactive | Sync: inactive") &&
               Format("Inactive", false).Contains("World policy: Inactive | Sync: inactive"),
            "World policy is independent of the client's requirement and inactive trumps either sync owner");
    });

    private static void VerifyModApiV5DiagnosticBindings() => WithRuntimeAssembly(asm =>
    {
        const string privatePlace = "private-diag-place";
        const uint itemId = 4182712;
        Guid request = Guid.NewGuid(), player = Guid.NewGuid();
        int portCalls = 0, modCallbacks = 0;
        var runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
        Type portType = asm.GetType("SailwindCoop.ModApi.IModStateBindingPort", true);
        Type coreType = asm.GetType("SailwindCoop.ModApi.ModStateBindingCore", true);
        Type scopeType = asm.GetType("SailwindCoop.Net.ModStateScope", true);
        object Answer(string method, object[] args)
        {
            portCalls++;
            switch (method)
            {
                case "IsAuthorityFor":
                case "IsLoaded":
                    return true;
                case "Submit":
                    return request;
                default:
                    throw new Exception("Unexpected binding port call " + method);
            }
        }
        var core = Activator.CreateInstance(coreType, V5Instance, null,
            new[] { new V5Port(portType, Answer).GetTransparentProxy() }, null);
        object binding = V5Binding(asm, key => { modCallbacks++; return new byte[] { 70, 89 }; },
            (key, bytes, hours) => modCallbacks++, reset: () => modCallbacks++);
        void Bind(string scope, ushort keyId, object value) => V5Call(core, "Bind", Enum.Parse(scopeType, scope), keyId, value);
        Bind("Global", 1, binding);
        Bind("Vessel", 1, binding);
        Bind("Item", 1, binding);
        Bind("Item", 2, binding);
        Bind("Player", 1, binding);
        Bind("Scene", 1, binding);
        object place = V5Key(asm, "Scene", privatePlace);
        object item = V5Key(asm, "Item", itemId);
        V5Call(core, "OnStored", V5Key(asm, "Player", player), (ushort)1, V5Stored(0.0, 2), 1u, false);
        Assert((bool)V5Call(core, "MarkChanged", place, (ushort)1) && (bool)V5Call(core, "MarkChanged", item, (ushort)2),
            "real binding queue contains two changes");

        string Format()
        {
            int beforePort = portCalls, beforeCallbacks = modCallbacks;
            var text = new StringBuilder();
            runtime.GetMethod("AppendModBindingDiagnostics", V5Static).Invoke(null,
                new[] { text, V5Call(core, "ReadDiagnostics") });
            string line = text.ToString();
            Assert(portCalls == beforePort && modCallbacks == beforeCallbacks && !line.Contains(privatePlace) &&
                !line.Contains(itemId.ToString()) && !line.Contains(player.ToString()) && !line.Contains(request.ToString()),
                "reading F8 details invokes neither port nor mod callbacks and exposes no entity/receipt ids");
            return line;
        }
        Assert(Format().Contains("State bindings: world=1, vessel=1, item=2, player=1, place=1 | Queued changes: 2 | Awaiting receipts: 0"),
            "actual registered categories and queued keys are read without applying stored data");
        V5Call(core, "Tick", 12d, 3f);
        Assert(Format().Contains("Queued changes: 0 | Awaiting receipts: 1"),
            "one in-flight batch is not counted as two more queued changes");
        Bind("Item", 2, null);
        Assert(Format().Contains("item=1") && Format().Contains("Awaiting receipts: 1"),
            "unbinding removes the category count, not the already-sent receipt");
        V5Call(core, "EndSession");
        Assert(Format().Contains("State bindings: world=1, vessel=1, item=1, player=1, place=1 | Queued changes: 0 | Awaiting receipts: 0"),
            "world teardown clears this queue without losing next-world registrations");
    });
}
