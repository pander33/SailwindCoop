using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

internal static partial class Program
{
    // Both interfaces live in the loaded plugin; let the smoke supply the optional native body observer.
    private sealed class BindingBodyPort : V5Port, System.Runtime.Remoting.IRemotingTypeInfo
    {
        private readonly Type _port, _body;
        internal BindingBodyPort(Assembly asm, Func<string, object[], object> reply)
            : base(asm.GetType("SailwindCoop.ModApi.IModStateBindingPort", true), reply)
        {
            _port = asm.GetType("SailwindCoop.ModApi.IModStateBindingPort", true);
            _body = asm.GetType("SailwindCoop.ModApi.IModStateBindingBodyPort", true);
        }
        public string TypeName { get => _port.AssemblyQualifiedName; set {} }
        public bool CanCastTo(Type t, object obj) => t.IsAssignableFrom(_port) || t == _body;
    }

    private static void WithBindingRecorder(Action<Assembly, object, List<byte>> test) => WithRuntimeAssembly(asm =>
    {
        var submitted = new List<byte>();
        object Answer(string method, object[] args)
        {
            if (method == "IsAuthorityFor" || method == "IsLoaded") return true;
            if (method != "Submit") throw new Exception("Unexpected binding port method: " + method);
            foreach (object write in (System.Collections.IEnumerable)args[0])
                submitted.Add(((byte[])write.GetType().GetField("Value", V5Instance).GetValue(write)).Last());
            return Guid.NewGuid();
        }
        var port = new V5Port(asm.GetType("SailwindCoop.ModApi.IModStateBindingPort", true), Answer);
        object core = Activator.CreateInstance(asm.GetType("SailwindCoop.ModApi.ModStateBindingCore", true),
            V5Instance, null, new[] { port.GetTransparentProxy() }, null);
        test(asm, core, submitted);
    });

    private static void VerifyOrdinaryBindingRebind() => WithBindingRecorder((asm, core, sent) =>
    {
        object scope = Enum.Parse(asm.GetType("SailwindCoop.Net.ModStateScope", true), "Item");
        object key = V5Key(asm, "Item", 10u);
        const ushort id = 4;
        var applied = new List<byte>();
        var replacement = V5Binding(asm, _ => null, (_, data, _) => applied.Add(data[0]));
        var old = V5Binding(asm, _ => null, (_, data, _) => applied.Add(data[0]),
            _ => { V5Call(core, "Bind", scope, id, replacement); return true; });
        V5Call(core, "Bind", scope, id, old);
        V5Call(core, "OnStored", key, id, V5Stored(2d, 41), 1u, false);
        V5Call(core, "Tick", 4d, 1f);
        V5Call(core, "OnStored", key, id, V5Stored(2d, 42), 1u, false);
        V5Call(core, "Tick", 4d, 2f);
        Assert(applied.SequenceEqual(new byte[] { 42 }),
            "CanApply rebound the ordinary key: only the replacement may project its own baseline");
    });

    private static void VerifyBindingBatchTeardown() => WithBindingRecorder((asm, core, sent) =>
    {
        object scope = Enum.Parse(asm.GetType("SailwindCoop.Net.ModStateScope", true), "Item");
        object key = V5Key(asm, "Item", 10u);
        const ushort first = 5, second = 6;
        int captures = 0;
        V5Call(core, "Bind", scope, first, V5Binding(asm, _ => { captures++; return new byte[] { 51 }; }, (_, _, _) => {}));
        V5Call(core, "Bind", scope, second, V5Binding(asm, _ => {
            captures++; V5Call(core, "EndSession"); return new byte[] { 61 };
        }, (_, _, _) => {}));
        Assert((bool)V5Call(core, "MarkChanged", key, first), "First key is dirty");
        V5Call(core, "Tick", 2d, 0.25f);
        Assert((bool)V5Call(core, "MarkChanged", key, second), "Second key is dirty");
        V5Call(core, "Tick", 4d, 2f);
        Assert(captures == 2 && sent.Count == 0, "Session closed inside second Capture: neither old value may be submitted");
        Assert((bool)V5Call(core, "MarkChanged", key, first), "Registrations survive a session change");
        V5Call(core, "Tick", 4d, 4f);
        Assert(sent.SequenceEqual(new byte[] { 51 }), "A fresh capture in the new session still works");
    });

    private static void VerifyBindingBodyReplacement() => WithBindingRecorder((asm, core, sent) =>
    {
        const ushort slot = 1000, id = 2;
        Guid vessel = Guid.NewGuid();
        object scope = Enum.Parse(asm.GetType("SailwindCoop.Net.ModStateScope", true), "Vessel");
        object key = V5Key(asm, "Vessel", slot);
        int captures = 0;
        V5Call(core, "MapVessel", slot, vessel, false);
        V5Call(core, "Bind", scope, id, V5Binding(asm, _ => {
            if (++captures == 1)
            {
                V5Call(core, "OnVesselBodyUnloaded", key, vessel);
                V5Call(core, "OnVesselBodyLoaded", key, true);
                return new byte[] { 71 };
            }
            return new byte[] { 72 };
        }, (_, _, _) => {}));
        Assert((bool)V5Call(core, "MarkChanged", key, id), "Original body is dirty");
        V5Call(core, "Tick", 4d, 2f);
        Assert(captures == 1 && sent.Count == 0,
            "Body was replaced inside first Capture: matching slot, GUID and revision zero do not validate the old bytes");
        Assert((bool)V5Call(core, "MarkChanged", key, id), "New body can report its own change");
        V5Call(core, "Tick", 4d, 4f);
        Assert(sent.SequenceEqual(new byte[] { 72 }), "After re-marking, only the replacement body's bytes are submitted");
    });

    private static void VerifyBindingBodyProjection() => WithRuntimeAssembly(asm =>
    {
        const ushort slot = 1000, id = 4;
        Guid vessel = Guid.NewGuid();
        object core = null, key = V5Key(asm, "Vessel", slot);
        int native = 1, observed = 0;
        var applied = new List<int>();
        var port = new BindingBodyPort(asm, (name, args) => {
            if (name != "RefreshVesselBody") throw new Exception("Unexpected binding port method: " + name);
            Assert((ushort)args[0] == slot, "Refresh must be local to the tracked vessel");
            if (observed != native)
            {
                bool replacement = observed != 0;
                observed = native;
                if (replacement) V5Call(core, "OnVesselBodyUnloaded", key, vessel);
                V5Call(core, "OnVesselBodyLoaded", key, replacement);
            }
            return null;
        });
        core = Activator.CreateInstance(asm.GetType("SailwindCoop.ModApi.ModStateBindingCore", true),
            V5Instance, null, new[] { port.GetTransparentProxy() }, null);
        V5Call(core, "MapVessel", slot, vessel, false);
        V5Call(core, "Bind", Enum.Parse(asm.GetType("SailwindCoop.Net.ModStateScope", true), "Vessel"), id,
            V5Binding(asm, _ => null, (_, data, _) => {
                applied.Add(native);
                if (native == 2) native = 3; // Apply completed on body 2 only.
            }, _ => { if (native == 1) native = 2; return true; })); // Readiness was checked on body 1.
        V5Call(core, "OnStored", key, id, V5Stored(2d, 70), 1u, false);
        V5Call(core, "Tick", 4d, 2f);
        Assert(applied.Count == 0, "An old body's CanApply must not authorize its replacement before the next body poll");
        V5Call(core, "Tick", 4d, 3f);
        V5Call(core, "Tick", 4d, 4f);
        V5Call(core, "Tick", 4d, 5f);
        Assert(applied.SequenceEqual(new[] { 2, 3 }),
            "Apply on a replaced body must not consume the replacement body's pending projection");
    });

    private static void VerifyBindingFirstBodyChange() => WithRuntimeAssembly(asm =>
    {
        const ushort slot = 1000, id = 4;
        var vessel = Guid.NewGuid();
        object core = null, key = V5Key(asm, "Vessel", slot);
        int native = 1, observed = 0, submittedBody = 0, captures = 0;
        var port = new BindingBodyPort(asm, (name, args) => {
            if (name == "IsAuthorityFor") return true;
            if (name == "Submit") { submittedBody = native; return Guid.NewGuid(); }
            if (name != "RefreshVesselBody") throw new Exception("Unexpected binding port method: " + name);
            if (observed != native)
            {
                bool replacement = observed != 0;
                observed = native;
                if (replacement) V5Call(core, "OnVesselBodyUnloaded", key, vessel);
                V5Call(core, "OnVesselBodyLoaded", key, replacement);
            }
            return null;
        });
        core = Activator.CreateInstance(asm.GetType("SailwindCoop.ModApi.ModStateBindingCore", true),
            V5Instance, null, new[] { port.GetTransparentProxy() }, null);
        V5Call(core, "MapVessel", slot, vessel, false);
        V5Call(core, "Bind", Enum.Parse(asm.GetType("SailwindCoop.Net.ModStateScope", true), "Vessel"), id,
            V5Binding(asm, _ => { ++captures; return new[] { (byte)native }; }, (_, _, _) => {}));
        Assert((bool)V5Call(core, "MarkChanged", key, id), "Original native body is dirty");
        native = 2; // The first periodic observation has not run yet.
        V5Call(core, "Tick", 4d, 2f);
        Assert(captures == 0 && submittedBody == 0, "A new body must not service the previous body's dirty mark");
        Assert((bool)V5Call(core, "MarkChanged", key, id), "Replacement may mark its own state");
        V5Call(core, "Tick", 4d, 4f);
        Assert(captures == 1 && submittedBody == 2, "A fresh mark on the replacement captures normally");
    });
}
