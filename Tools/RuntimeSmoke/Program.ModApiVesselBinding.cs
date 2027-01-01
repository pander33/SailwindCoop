using System;
using System.Collections.Generic;
using System.Linq;

internal static partial class Program
{
    private static void VerifyVesselBindingIdentity() => WithRuntimeAssembly(asm =>
    {
        var runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
        var rowType = asm.GetType("SailwindCoop.Net.ModStateDeltaEntry", true);
        object handle = V5Register(asm, "com.smoke.vesselbinding");
        object state = handle.GetType().GetProperty("State").GetValue(handle);
        object core = handle.GetType().GetField("StateBindings", V5Instance).GetValue(handle);
        uint mod = (uint)handle.GetType().GetProperty("ModId").GetValue(handle);
        object scope = Enum.Parse(asm.GetType("SailwindCoop.Net.ModStateScope", true), "Vessel");
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var applied = new List<string>();
        V5Call(state, "Bind", scope, (ushort)4, V5Binding(asm, _ => null,
            (key, data, _) => applied.Add(key + "=" + data[0]), _ => true));
        void Register(ushort slot, Guid id) => runtime.GetMethod("OnDedicatedVesselRegistered", V5Static)
            .Invoke(null, new object[] { slot, id, 300 });
        void Delta(ushort slot, Guid id, uint revision, byte data) => runtime.GetMethod("ApplyDeltaEntryLocked", V5Static)
            .Invoke(null, new[] { V5New(rowType, "ModId", mod, "Scope", V5Scope(asm, "Vessel"), "KeyId", (ushort)4,
                "EntityGuid", id, "EntityUInt", (uint)slot, "Revision", revision, "Value", V5Stored(1.0, data)), false, true });
        float now = 0;
        void Tick() => V5Call(core, "Tick", 5.0, ++now);
        try
        {
            Register(1000, a);
            Delta(1000, a, 99, 42);
            Tick();
            Assert(applied.SequenceEqual(new[] { "Vessel:1000=42" }), "The first vessel applies once");
            applied.Clear();
            Register(1000, b);
            Delta(1000, b, 1, 77);
            Tick();
            Assert(applied.SequenceEqual(new[] { "Vessel:1000=77" }), "A new GUID in a reused slot must apply its lower revision: " + string.Join(";", applied));
            applied.Clear();
            Register(1001, b);
            // Same persistent state can appear at a different index with no new delta.
            Tick();
            Assert(applied.SequenceEqual(new[] { "Vessel:1001=77" }), "Moving the same vessel preserves its value at the new slot");
            applied.Clear();
            V5Call(core, "OnObjectLoaded", V5Key(asm, "Vessel", (ushort)1001));
            Tick();
            Assert(applied.SequenceEqual(new[] { "Vessel:1001=77" }), "Reload reapplies the confirmed state without a higher revision");
        }
        finally { runtime.GetMethod("OnSessionTeardown", V5Static).Invoke(null, new object[] { "test" }); }
        VerifyVesselBindingReceipts(asm);
    });

    private static void VerifyVesselBindingReceipts(System.Reflection.Assembly asm)
    {
        Type coreType = asm.GetType("SailwindCoop.ModApi.ModStateBindingCore", true);
        Type portType = asm.GetType("SailwindCoop.ModApi.IModStateBindingPort", true);
        Type statusType = asm.GetType("SailwindCoop.Net.OperationReceiptStatus", true);
        var requests = new List<Guid>();
        var writes = new List<string>();
        var locals = new Dictionary<object, byte[]>();
        var applied = new List<string>();
        object Answer(string method, object[] args)
        {
            switch (method)
            {
                case "IsAuthorityFor":
                case "IsLoaded": return true;
                case "Fault": throw new Exception("Unexpected binding fault");
                case "Warn": throw new Exception("Unexpected binding warning");
                case "Submit":
                    foreach (object write in (System.Collections.IEnumerable)args[0])
                    {
                        object Read(string name) => write.GetType().GetField(name, V5Instance).GetValue(write);
                        writes.Add(Read("Key") + "?" + Read("ExpectedRevision"));
                    }
                    requests.Add(Guid.NewGuid());
                    return requests.Last();
                default: throw new Exception("Unexpected call " + method);
            }
        }
        object core = Activator.CreateInstance(coreType, V5Instance, null,
            new[] { new V5Port(portType, Answer).GetTransparentProxy() }, null);
        object scope = Enum.Parse(asm.GetType("SailwindCoop.Net.ModStateScope", true), "Vessel");
        V5Call(core, "Bind", scope, (ushort)4, V5Binding(asm, key => locals[key],
            (key, data, _) => { applied.Add(key + "=" + data[0]); locals[key] = data; }, _ => true));
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        object Key(ushort slot) => V5Key(asm, "Vessel", slot);
        void Map(ushort slot, Guid id, bool retire = true) => V5Call(core, "MapVessel", slot, id, retire);
        void Store(ushort slot, uint rev, byte value) => V5Call(core, "OnStored", Key(slot), (ushort)4, V5Stored(1.0, value), rev, false);
        void Mark(ushort slot, byte value)
        {
            locals[Key(slot)] = new[] { value };
            Assert((bool)V5Call(core, "MarkChanged", Key(slot), (ushort)4), "The current vessel may mark new state");
        }
        void Receipt(int index, uint rev) => V5Call(core, "OnReceipt", requests[index], Enum.Parse(statusType, "Applied"), new[] { rev });
        float now = 0;
        void Tick() => V5Call(core, "Tick", 5.0, now += 2);
        Map(1000, a);
        Store(1000, 20, 42);
        Tick();
        Mark(1000, 43);
        Tick();
        Assert(writes.SequenceEqual(new[] { "Vessel:1000?20" }), "The first write was submitted against its own revision");
        Map(1000, b);
        Store(1000, 1, 77);
        Tick();
        Receipt(0, 21);
        Mark(1000, 78);
        Tick();
        Assert(writes.SequenceEqual(new[] { "Vessel:1000?20", "Vessel:1000?1" }), "A late receipt cannot raise a replacement vessel's revision");
        Map(1001, b);
        Tick();
        Assert(applied.Last() == "Vessel:1000=77", "A moved vessel waits for its outstanding receipt");
        Receipt(1, 2);
        Tick();
        Assert(applied.Last() == "Vessel:1001=78", "A receipt follows its GUID and reprojects at the current slot");
        Mark(1001, 79);
        Map(1001, a);
        Tick();
        Assert(writes.Count == 2, "A queued capture cannot target a replacement vessel");
        Store(1001, 3, 80);
        Tick();
        Mark(1001, 81);
        Tick();
        Assert(writes.Last() == "Vessel:1001?3", "The replacement keeps its own revision");
        Receipt(2, 4);
        Mark(1001, 82);
        V5Call(core, "OnVesselBodyLoaded", Key(1001), false);
        Tick();
        Assert(writes.Count == 4 && writes.Last() == "Vessel:1001?4",
            "The first observed body must retain its legitimate queued change");
        Receipt(3, 5);
        Mark(1001, 83);
        locals[Key(1001)] = new byte[] { 0 }; // The previous body disappeared before Capture.
        V5Call(core, "OnVesselBodyLoaded", Key(1001), true);
        Tick();
        Assert(writes.Count == 4 && applied.Last() == "Vessel:1001=82",
            "Recreated body must be restored, never capture its defaults under the previous body's dirty mark");
        Mark(1001, 84);
        Tick(); // Submitted, now a body recreation must wait for this receipt.
        Assert(writes.Count == 5 && writes.Last() == "Vessel:1001?5", "The next write uses confirmed revision");
        locals[Key(1001)] = new byte[] { 0 };
        V5Call(core, "OnVesselBodyLoaded", Key(1001), true);
        Tick();
        Assert(applied.Last() == "Vessel:1001=82" && writes.Count == 5, "Do not project an older version while the receipt is pending");
        Receipt(4, 6);
        Tick();
        Assert(applied.Last() == "Vessel:1001=84", "Pending receipt reprojects the replacement body");
        Mark(1001, 85);
        V5Call(core, "OnVesselBodyUnloaded", Key(1001), a);
        Tick();
        Assert(writes.Count == 5, "An unloaded body cannot leave its dirty capture scheduled");
        V5Call(core, "OnVesselBodyLoaded", Key(1001), true);
        Tick();
        Assert(applied.Last() == "Vessel:1001=84", "Returning body restores the confirmed value");
    }
}