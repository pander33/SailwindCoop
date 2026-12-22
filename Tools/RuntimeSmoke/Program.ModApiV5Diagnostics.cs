using System;
using System.Text;

internal static partial class Program
{
    private static void VerifyModApiV5DiagnosticOwnership() => WithRuntimeAssembly(asm =>
    {
        Type runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
        Type policy = asm.GetType("SailwindCoop.WorldServer.ModWorldPolicy", true);
        Type scopeWire = asm.GetType("SailwindCoop.Net.ModScopeWire", true);
        Type entryType = asm.GetType("SailwindCoop.Net.NegotiatedModApiEntry", true);
        uint inactive = (uint)policy.GetField("InactiveFlag", V5Static).GetRawConstantValue(),
            required = (uint)policy.GetField("RequiredFlag", V5Static).GetRawConstantValue(),
            scoped = (uint)scopeWire.GetField("ScopesNegotiated", V5Static).GetRawConstantValue();
        object self = V5Register(asm, "com.smoke.diag-self"), adapter = V5Register(asm, "com.smoke.diag-adapter", self: false);
        string view = (string)runtime.GetMethod("DescribeSession", V5Static).Invoke(null, null);
        const string pending = " schema 1 (SessionSymmetric): Pending / AwaitSessionStart | World policy: not joined | Sync declared: ";
        Assert(view.Contains("com.smoke.diag-self" + pending + "self-managed"),
            "F8 shows the registration's actual self-sync owner without implying that a bare test runtime is Solo or joined");
        Assert(view.Contains("com.smoke.diag-adapter" + pending + "adapter if installed"),
            "F8 does not claim that every mod uses an installed built-in adapter");
        Assert(view.Contains("State bindings: none"), "F8 distinguishes no state bindings from cached keys");
        Assert(view.Contains("Owned scopes: none"), "F8 reports owned scopes summary");

        object endpoints = runtime.GetField("Endpoints", V5Static).GetValue(null);
        void ApplyAck(params object[] entries) => V5Call(endpoints, "ResetForDedicatedHandshake",
            V5Array(entryType, entries), 3u, Guid.Empty);
        object Entry(object mod, uint flags) => V5New(entryType, "ModId",
            mod.GetType().GetProperty("ModId").GetValue(mod), "SchemaVersion", (ushort)1, "NegotiatedFlags", flags);
        string Format(object mod)
        {
            var text = new StringBuilder();
            runtime.GetMethod("AppendModSynchronization", V5Static).Invoke(null, new object[] { text, mod, true });
            return text.ToString();
        }

        // Real endpoint ACK registry; intentionally no status list from the adapter lane.
        ApplyAck(Entry(self, inactive), Entry(adapter, scoped));
        Assert(Format(self).Contains("World policy: Inactive | Sync: inactive"),
            "a known inactive ACK must not appear optional when the separate list has no row");
        Assert(Format(adapter).Contains("World policy: Optional | Sync declared: adapter if installed"),
            "a scoped ACK without Required or Inactive reports Optional");
        ApplyAck(Entry(self, required), Entry(adapter, 1u));
        Assert(Format(self).Contains("World policy: Required | Sync declared: self-managed") &&
               Format(adapter).Contains("World policy: not reported by server | Sync declared: adapter if installed"),
            "honor a required ACK and do not infer Optional from an older endpoint-only ACK");
        ApplyAck(Entry(adapter, inactive));
        Assert(Format(self).Contains("World policy: not negotiated | Sync declared: self-managed") &&
               Format(adapter).Contains("World policy: Inactive | Sync: inactive"),
            "absence of an ACK is not a live sync decision, and inactive supersedes either declaration");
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
                case "Warn":
                    return null;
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
        // Oversized payload must record LastRefusalReason and clear on EndSession.
        object hugeBinding = V5Binding(asm, key => new byte[8184], (key, bytes, hours) => { });
        Bind("Global", 9, hugeBinding);
        Assert((bool)V5Call(core, "MarkChanged", V5Key(asm, "Global"), (ushort)9), "oversized binding marks changed");
        V5Call(core, "Tick", 13d, 10f);
        string refReason = (string)coreType.GetProperty("LastRefusalReason", V5Instance).GetValue(core);
        Assert(!string.IsNullOrEmpty(refReason) && refReason.Contains("8183"),
            "oversized payload records refusal reason for F8 diagnostics: " + refReason);
        V5Call(core, "EndSession");
        Assert(string.IsNullOrEmpty((string)coreType.GetProperty("LastRefusalReason", V5Instance).GetValue(core)),
            "EndSession clears LastRefusalReason");
    });
}
