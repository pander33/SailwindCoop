using System;
using System.Collections.Generic;
using System.Reflection;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using System.Runtime.Serialization;

internal static class HandoverSessionCleanupTests
{
    internal static void Run(Action<string, Action> test, Action<Action<Assembly>> withRuntime)
    {
        test("Handover session cleanup: demotion clears only the retiring client's pier previews", () =>
            withRuntime(assembly => InTwoSessions(assembly, f =>
            {
                f.MarkPreview(f.First);
                f.MarkPreview(f.Next);
                f.AssignFollower(f.First);
                Require(!f.HasPreview(f.First) && f.HasPreview(f.Next), "demotion cleared the wrong session's pier preview");
                f.Unpublish();
                f.AssignFollower(f.Next);
                Require(!f.HasPreview(f.Next), "detached session could not clear its own preview");
            })));
        test("Handover session cleanup: removing the same slot leaves the new client's freeze untouched", () =>
            withRuntime(assembly => InTwoSessions(assembly, f =>
            {
                f.Frozen(f.First)[Slot] = f.Frozen(f.Next)[Slot] = 1f;
                f.Bubbles(f.First).GetType().GetMethod("RemoveVessel").Invoke(f.Bubbles(f.First), new object[] { Slot });
                Require(!f.Frozen(f.First).ContainsKey(Slot) && f.Frozen(f.Next).ContainsKey(Slot),
                    "vessel removal cleared a freeze belonging to the other session");
            })));
        test("Handover session cleanup: a replacement login cannot change the legacy release deadline", () =>
            withRuntime(_ => InTwoSessions(WithSceneClock(), f =>
            {
                var oldHold = f.Pending(f.First);
                f.Frozen(f.First)[Slot] = f.Frozen(f.Next)[Slot] = 1f;
                oldHold[Slot] = -100f;
                f.Fence(f.First, true);
                f.Fence(f.Next, false);
                f.Tick(f.First);
                Require(oldHold.ContainsKey(Slot) && f.Frozen(f.First).ContainsKey(Slot) && f.Frozen(f.Next).ContainsKey(Slot),
                    "replacement without the fence released the owning session's protected slot");
                f.Fence(f.First, false);
                f.Fence(f.Next, true);
                f.Tick(f.First);
                Require(!oldHold.ContainsKey(Slot) && !f.Frozen(f.First).ContainsKey(Slot) && f.Frozen(f.Next).ContainsKey(Slot),
                    "legacy timeout must release only the owning session's expired hold");
            })));
    }

    // Substitute only the two native Unity time reads, unavailable on the desktop CLR.
    // The production Tick, snapshot/fence predicates and release logic run unchanged.
    private static Assembly WithSceneClock()
    {
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(AppDomain.CurrentDomain.BaseDirectory);
        resolver.AddSearchDirectory(Path.GetDirectoryName(Assembly.Load("Assembly-CSharp").Location));
        using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath(), new ReaderParameters { AssemblyResolver = resolver });
        foreach (var t in new[] { "SailwindCoop.Sync.BubbleClientController", "SailwindCoop.Sync.ShipyardSync" })
        foreach (var m in dll.MainModule.GetType(t).Methods.Where(m => m.Name == "SafeUnscaledTime" || m.Name == "Suspended"))
        foreach (var i in m.Body.Instructions)
        {
            if (!(i.Operand is MethodReference time) || time.DeclaringType.FullName != "UnityEngine.Time") continue;
            if (time.Name == "get_unscaledTime") { i.OpCode = OpCodes.Ldc_R4; i.Operand = 0f; }
            if (time.Name == "get_frameCount") { i.OpCode = OpCodes.Ldc_I4_0; i.Operand = null; }
        }
        using var bytes = new MemoryStream();
        dll.Write(bytes);
        return Assembly.Load(bytes.ToArray());
    }

    private const ushort Slot = 7;
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    // Real Dedicated sessions share a Unity singleton but have independent handover state.
    private sealed class Fixture
    {
        private readonly Type _owner, _session, _message;
        private readonly object _previous;
        public readonly object First, Next;
        public Fixture(Assembly a)
        {
            _owner = a.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            _session = a.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            _message = a.GetType("SailwindCoop.Net.BubbleAssignMsg", true);
            var authority = a.GetType("SailwindCoop.Sync.CoopSessionContext", true);
            object NewSession() => Activator.CreateInstance(_session, Activator.CreateInstance(authority), null, null, null);
            First = NewSession();
            Next = NewSession();
            _previous = _owner.GetProperty("Instance", Members).GetValue(null);
        }
        public void PublishNext()
        {
            var owner = FormatterServices.GetUninitializedObject(_owner);
            _owner.GetProperty("Dedicated", Members).SetValue(owner, Next);
            _owner.GetProperty("Instance", Members).SetValue(null, owner);
        }
        public void Unpublish() => _owner.GetProperty("Instance", Members).SetValue(null, null);
        public void Restore() => _owner.GetProperty("Instance", Members).SetValue(null, _previous);
        public object Bubbles(object s) => _session.GetProperty("Bubbles", Members).GetValue(s);
        private object Handovers(object s) => _session.GetProperty("Handovers", Members).GetValue(s);
        public void Fence(object s, bool value) => _session.GetProperty("SupportsDeckHandoverFence", Members).SetValue(s, value);
        private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, Members).GetValue(target);
        public Dictionary<ushort, float> Frozen(object s) => Field<Dictionary<ushort, float>>(Handovers(s), "_frozenAtByBoat");
        public Dictionary<ushort, float> Pending(object s) => Field<Dictionary<ushort, float>>(Bubbles(s), "_pendingHandoverReleaseAt");
        public void MarkPreview(object s) => Handovers(s).GetType().GetMethod("MarkContinuingPierPreview", Members)
            .Invoke(Handovers(s), new object[] { Slot });
        public bool HasPreview(object s) => Field<HashSet<ushort>>(Handovers(s), "_continuingPierPreviewBoats").Contains(Slot);
        public void Tick(object s) => Bubbles(s).GetType().GetMethod("Tick").Invoke(Bubbles(s), new object[] { 0f, 0L, null });
        public void AssignFollower(object s)
        {
            var msg = Activator.CreateInstance(_message);
            _message.GetField("BubbleId").SetValue(msg, 5u);
            _message.GetField("BubbleEpoch").SetValue(msg, 1u);
            _message.GetField("LeaderNetId").SetValue(msg, 8u);
            Require((bool)Bubbles(s).GetType().GetMethod("OnBubbleAssign")
                .Invoke(Bubbles(s), new object[] { msg, 7u, true }), "follower assignment was not accepted");
        }
    }

    private static void InTwoSessions(Assembly a, Action<Fixture> check)
    {
        var f = new Fixture(a);
        try { f.PublishNext(); check(f); }
        finally { f.Restore(); }
    }
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
