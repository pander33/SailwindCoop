using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CSharp;
using Mono.Cecil;
using SailwindCoop.ModApi;

internal static class ModApiSmokeTests
{
    private static void Assert(bool cond, string reason)
    {
        if (!cond) throw new Exception(reason);
    }

    public static void Run(Action<string, Action> test, string tempRoot, Func<string> findRepoRoot, Func<string, string> resolveGameRoot)
    {
        test("ModFaultTracker circuit breaker trips >50 faults/5s, decays across windows, and resets cleanly", TestModFaultTracker);
        test("Mono.Cecil ModApi audit: MsgType 223..228, zero ServerPluginLoader, Full/Thunderstore API parity", () => TestCecilModApiParityAndIsolation(findRepoRoot));
        test("Mono.Cecil architecture guards: WorldServer Unity-free, ServerContracts zero external deps, Pure Core policies clean", () => TestArchitectureFitnessGuards(findRepoRoot));
        test("Boat slot ownership and canonical network frames", TestBoatSlotRouting);
        test("Dedicated Pure Core: BoatClonePolicy slot/generation/showcase rules and ClientItemLedger monotonic/tombstone/restore rules", TestDedicatedPureCorePolicies);
        test("DedicatedModuleRegistry: duplicate guard, packet router, fault isolation, and reverse teardown", () => TestDedicatedModuleRegistryLifecycleAndIsolation(tempRoot, findRepoRoot, resolveGameRoot));
        test("CoopModBridge.cs compiles with zero SailwindCoop ref via CSharpCodeProvider and runs Solo + Bound", () => TestZeroDependencyBridgeCompilationAndModes(tempRoot, findRepoRoot, resolveGameRoot));
    }

    private static void TestModFaultTracker()
    {
        int notices = 0;
        string lastNotice = "";
        var tracker = new ModFaultTracker("SmokeFaultMod", onTrippedNotice: msg => { notices++; lastNotice = msg; });

        // 50 errors inside 5000ms window keep circuit open/healthy; 51st trips breaker
        long t0 = 10000L;
        for (int i = 0; i < ModFaultTracker.DefaultMaxErrorsPerWindow; i++)
        {
            bool ran = tracker.ExecuteGuarded("TestTick", t0 + i * 10L, () => throw new InvalidOperationException("boom"));
            Assert(!ran && !tracker.IsTripped, "Expected fault #" + (i + 1) + " not to trip yet");
        }

        // Window expiry resets counter and prevents tripping on spaced errors
        bool ranSpaced = tracker.ExecuteGuarded("TestTick", t0 + ModFaultTracker.DefaultWindowDurationMs + 500L, () => throw new InvalidOperationException("spaced"));
        Assert(!ranSpaced && !tracker.IsTripped && tracker.WindowErrors == 1, "Expected expired window to reset WindowErrors to 1");

        // Now exceed 50 within one fresh window
        long t1 = t0 + ModFaultTracker.DefaultWindowDurationMs + 600L;
        for (int i = 1; i <= ModFaultTracker.DefaultMaxErrorsPerWindow; i++)
            tracker.ExecuteGuarded("TestTick", t1 + i, () => throw new InvalidOperationException("flood"));

        Assert(tracker.IsTripped && notices == 1 && lastNotice.Contains("SmokeFaultMod"),
            "Expected >50 errors within 5s to trip circuit breaker once");

        bool invokedAfterTrip = false;
        bool executedAfterTrip = tracker.ExecuteGuarded("TestTick", t1 + 1000L, () => { invokedAfterTrip = true; });
        Assert(!executedAfterTrip && !invokedAfterTrip, "Tripped ModFaultTracker must suppress subsequent callbacks");

        tracker.ResetForNewSession();
        Assert(!tracker.IsTripped && tracker.TotalErrors == 0 && tracker.WindowErrors == 0,
            "ResetForNewSession must restore ModFaultTracker");
        bool healthyAgain = tracker.ExecuteGuarded("TestTick", t1 + 2000L, () => { invokedAfterTrip = true; });
        Assert(healthyAgain && invokedAfterTrip, "Reset tracker must execute callbacks normally");
    }

    private static void TestCecilModApiParityAndIsolation(Func<string> findRepoRoot)
    {
        string activePath = ItemReliabilityTests.PluginPath();
        Assert(File.Exists(activePath), "Active SailwindCoop.dll missing: " + activePath);
        AuditSingleAssembly(activePath);

        string repoRoot = findRepoRoot();
        string tsDll = Environment.GetEnvironmentVariable("SAILWINDCOOP_SMOKE_THUNDERSTORE");
        if (string.IsNullOrWhiteSpace(tsDll)) tsDll = Path.Combine(repoRoot, "bin", "Thunderstore", "SailwindCoop.dll");
        else Assert(File.Exists(tsDll), "Explicit Thunderstore DLL missing: " + tsDll);
        if (File.Exists(tsDll))
        {
            AuditSingleAssembly(tsDll);

            using (var fullAsm = AssemblyDefinition.ReadAssembly(activePath))
            using (var tsAsm = AssemblyDefinition.ReadAssembly(tsDll))
            {
                Dictionary<string, List<string>> fullSigs = CollectModApiSignatures(fullAsm);
                Dictionary<string, List<string>> tsSigs = CollectModApiSignatures(tsAsm);
                Assert(fullSigs.Count > 0 && fullSigs.Count == tsSigs.Count,
                    $"ModApi public type count mismatch between Full ({fullSigs.Count}) and Thunderstore ({tsSigs.Count})");
                foreach (var kv in fullSigs)
                {
                    Assert(tsSigs.TryGetValue(kv.Key, out List<string> other), "Thunderstore missing ModApi type " + kv.Key);
                    Assert(kv.Value.SequenceEqual(other),
                        "ModApi public surface differs on " + kv.Key + ":\nFULL: " + string.Join("; ", kv.Value) +
                        "\nTS: " + string.Join("; ", other));
                }
            }
        }
    }

    private static void AuditSingleAssembly(string dllPath)
    {
        using (var asm = AssemblyDefinition.ReadAssembly(dllPath))
        {
            TypeDefinition msgTypeEnum = asm.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Net.MsgType");
            foreach (int code in new[] { 223, 224, 225, 226, 227, 228 })
            {
                Assert(msgTypeEnum.Fields.Any(f => f.HasConstant && Convert.ToInt32(f.Constant) == code),
                    dllPath + " missing MsgType " + code);
            }
            Assert(!msgTypeEnum.Fields.Any(f => f.HasConstant && Convert.ToInt32(f.Constant) == 250),
                dllPath + " must keep MsgType 250 unassigned");

            // Forbidden server loader & AssemblyLoadContext leakage check
            foreach (TypeDefinition t in asm.MainModule.GetTypes())
            {
                Assert(!t.FullName.Contains("ServerPluginLoader"), dllPath + " must not contain ServerPluginLoader");
                foreach (MethodDefinition m in t.Methods)
                {
                    if (!m.HasBody) continue;
                    foreach (var ins in m.Body.Instructions)
                    {
                        if (ins.Operand is MemberReference mr)
                        {
                            string decl = mr.DeclaringType != null ? mr.DeclaringType.FullName : "";
                            Assert(!decl.Contains("AssemblyLoadContext") && !decl.Contains("ServerPluginLoader"),
                                dllPath + " method " + t.FullName + "." + m.Name + " references forbidden server loader type " + decl);
                        }
                    }

                    if (t.Namespace == "SailwindCoop.ModApi")
                    {
                        var instrs = m.Body.Instructions;
                        for (int i = 0; i < instrs.Count; i++)
                        {
                            if (instrs[i].Operand is MethodReference gm && gm.Name == "get_Instance" &&
                                gm.DeclaringType != null && gm.DeclaringType.FullName == "SailwindCoop.Runtime.CoopBehaviour")
                            {
                                bool checkedWithUnityOp = false;
                                for (int j = i + 1; j < Math.Min(instrs.Count, i + 14); j++)
                                {
                                    if (instrs[j].Operand is MethodReference ur &&
                                        ur.DeclaringType != null &&
                                        ur.DeclaringType.FullName == "UnityEngine.Object" &&
                                        (ur.Name == "op_Equality" || ur.Name == "op_Inequality" || ur.Name == "op_Implicit"))
                                    {
                                        checkedWithUnityOp = true;
                                        break;
                                    }
                                }
                                Assert(checkedWithUnityOp, dllPath + " " + t.FullName + "." + m.Name + " uses CoopBehaviour.Instance without UnityEngine.Object null check");
                            }
                        }
                    }
                }
            }
        }
    }

    private static void TestArchitectureFitnessGuards(Func<string> findRepoRoot)
    {
        string activePath = ItemReliabilityTests.PluginPath();
        Assert(File.Exists(activePath), "Active SailwindCoop.dll missing: " + activePath);
        string repoRoot = findRepoRoot();

        // 1. WorldServer types inside SailwindCoop.dll must never reference Unity scene/runtime, BepInEx, or Harmony
        using (var asm = AssemblyDefinition.ReadAssembly(activePath))
        {
            foreach (TypeDefinition t in asm.MainModule.GetTypes())
            {
                if (t.Namespace == "SailwindCoop.WorldServer" ||
                    (t.Namespace != null && t.Namespace.StartsWith("SailwindCoop.WorldServer.", StringComparison.Ordinal)))
                {
                    foreach (MethodDefinition m in t.Methods)
                    {
                        if (!m.HasBody) continue;
                        foreach (var ins in m.Body.Instructions)
                        {
                            if (ins.Operand is MemberReference mr && mr.DeclaringType != null)
                            {
                                string decl = mr.DeclaringType.FullName;
                                Assert(!decl.StartsWith("BepInEx.", StringComparison.Ordinal) &&
                                       !decl.StartsWith("HarmonyLib.", StringComparison.Ordinal),
                                    "WorldServer type " + t.FullName + "." + m.Name + " must not reference " + decl);
                                if (decl.StartsWith("UnityEngine.", StringComparison.Ordinal))
                                {
                                    bool allowedMath =
                                        decl == "UnityEngine.Vector2" ||
                                        decl == "UnityEngine.Vector3" ||
                                        decl == "UnityEngine.Quaternion" ||
                                        decl == "UnityEngine.Mathf" ||
                                        decl == "UnityEngine.Color" ||
                                        decl == "UnityEngine.Color32";
                                    Assert(allowedMath,
                                        "WorldServer type " + t.FullName + "." + m.Name + " references forbidden UnityEngine type " + decl);
                                }
                            }
                        }
                    }
                }

                // Pure Core client classes must remain strictly Unity-free
                if (t.FullName == "SailwindCoop.Sync.BoatClonePolicy" ||
                    t.FullName == "SailwindCoop.Sync.ClientItemLedger" ||
                    t.FullName == "SailwindCoop.Runtime.DedicatedModuleRegistry" ||
                    t.FullName == "SailwindCoop.Runtime.DedicatedPacketRouter")
                {
                    foreach (MethodDefinition m in t.Methods)
                    {
                        if (!m.HasBody) continue;
                        foreach (var ins in m.Body.Instructions)
                        {
                            if (ins.Operand is MemberReference mr && mr.DeclaringType != null)
                            {
                                string decl = mr.DeclaringType.FullName;
                                Assert(!decl.StartsWith("UnityEngine.", StringComparison.Ordinal) &&
                                       !decl.StartsWith("BepInEx.", StringComparison.Ordinal) &&
                                       !decl.StartsWith("HarmonyLib.", StringComparison.Ordinal),
                                    "Pure Core type " + t.FullName + "." + m.Name + " must not reference " + decl);
                            }
                        }
                    }
                }
            }
        }

        Program.AssertAdaptersYieldToSelfSyncedMods(activePath, repoRoot);

        // 2. ServerContracts assembly must have zero external runtime/host dependencies
        string contractsDll = Path.Combine(repoRoot, "ServerContracts", "bin", "Release", "net10.0", "SailwindCoop.Server.Contracts.dll");
        if (File.Exists(contractsDll))
        {
            using (var contractsAsm = AssemblyDefinition.ReadAssembly(contractsDll))
            {
                foreach (AssemblyNameReference dep in contractsAsm.MainModule.AssemblyReferences)
                {
                    Assert(!dep.Name.Contains("SailwindCoop") &&
                           !dep.Name.Contains("LiteNetLib") &&
                           !dep.Name.Contains("UnityEngine") &&
                           !dep.Name.Contains("BepInEx") &&
                           !dep.Name.Contains("Harmony"),
                        "SailwindCoop.Server.Contracts.dll must not reference external assembly " + dep.Name);
                }
            }
        }
    }

    internal static void TestBoatSlotRouting()
    {
        Program.WithRuntimeAssembly(asm =>
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var manager = asm.GetType("SailwindCoop.Sync.DynamicBoatCloneManager", true);
            var expect = manager.GetMethod("ExpectClone", flags);
            var foreign = manager.GetMethod("IsForeignRoot", flags);
            var roots = (System.Collections.IDictionary)manager.GetField("_clones", flags).GetValue(null);
            var entry = Activator.CreateInstance(manager.GetNestedType("CloneEntry", BindingFlags.NonPublic), true);
            var field = entry.GetType().GetField("Registered");
            var registrations = (System.Collections.IDictionary)Activator.CreateInstance(field.FieldType);
            field.SetValue(entry, registrations);
            object Stub() => System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
                foreign.GetParameters()[1].ParameterType);
            foreach (int slot in new[] { 1000, 10000 })
            {
                object local = Stub(), registered = Stub();
                bool Foreign(object obj) => (bool)foreign.Invoke(null, new object[] { slot, obj });
                expect.Invoke(null, new object[] { slot, true });
                Assert(Foreign(local), "a failed clone must not expose a native object");
                registrations.Add(slot, registered);
                roots.Add(slot, entry);
                Assert(!Foreign(registered) && Foreign(local), "a replacement object must not inherit clone state");
                roots.Remove(slot);
                expect.Invoke(null, new object[] { slot, false });
                Assert(!Foreign(local), "a removed clone must release its native slot");
            }
        });

        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var locator = plugin.MainModule.Types.Single(t => t.Name == "BoatLocator");
            var index = locator.Methods.Single(m => m.Name == "IndexOf");
            Assert(index.Body.Instructions.Any(i => i.Operand is FieldReference field && field.Name == "Root") &&
                locator.Methods.Where(m => m.Name == "FindByIndex").All(m => m.Body.Instructions.Any(i =>
                    i.Operand is FieldReference field && field.Name == "Root")),
                "API and packet lookups must use the save slot even when local frame IDs change");
            var controls = plugin.MainModule.Types.Single(t => t.Name == "ControlsSync");
            var rig = controls.Methods.Single(m => m.Name == "RefreshNodes").Body.Instructions
                .Select(i => i.Operand).OfType<GenericInstanceMethod>().Where(m => m.Name == "RigComponents")
                .Select(m => m.GenericArguments[0].Name).ToArray();
            Assert(new[] { "RopeController", "GPButtonRopeWinch", "GPButtonSteeringWheel", "HingeJoint" }.All(rig.Contains),
                "all control arrays must include sibling hulls");
            bool Uses(string type, string method, string callee) => plugin.MainModule.Types.Single(t => t.Name == type)
                .Methods.Where(m => m.Name == method && m.HasBody).SelectMany(m => m.Body.Instructions)
                .Any(i => i.Operand is MethodReference call && call.Name == callee);
            Assert(Uses("InteractionSync", "SharedButtons", "RigComponents") && Uses("InteractionSync", "SharedButtonsStamp", "RigComponents") &&
                Uses("BoatDamageSync", "RefreshBoat", "RigComponents") && Uses("KemyPortableBilgePump", "FixedHandles", "RigComponents"),
                "hatches and pumps on a sibling hull need the same index on every peer");
            Assert(Uses("ItemSync", "CaptureOarStroke", "NetworkFrame"),
                "an oar stroke must be recorded in the hull axes the leader applies it in");
        }
    }

    private static void TestBoatHullIds()
    {
        var ids = new SailwindCoop.Sync.BoatHullIds();
        var used = new System.Collections.Generic.HashSet<ushort> { 44, 255, 256, 999, 1000, 9999, 10000, 10010 };
        for (ushort scene = 300; scene <= 322; scene++) used.Add(scene);
        foreach (ushort scene in used) ids.ReserveRoot(scene);
        foreach (ushort scene in new System.Collections.Generic.List<ushort>(used))
        {
            for (int sub = 1; sub <= 300; sub++)
            {
                ushort frame = ids.AllocateSecondary(scene, sub, scene >= 10000);
                Assert(frame != ushort.MaxValue && frame >= 10000 && frame % 10 != 0 && used.Add(frame),
                    "Secondary hull collides with a vessel, another frame, or the sentinel");
            }
        }
        Assert(!SailwindCoop.Net.BoatSlots.IsClone(1000, 1000) && !SailwindCoop.Net.BoatSlots.IsClone(9999, 9999)
            && SailwindCoop.Net.BoatSlots.IsClone(1000, 10) && SailwindCoop.Net.BoatSlots.IsClone(10000, 300),
            "Native slots and legacy and current clones must remain distinguishable");
    }

    internal static void TestDedicatedPureCorePolicies()
    {
        TestBoatHullIds();
        int overflow = SailwindCoop.Sync.BoatClonePolicy.OverflowChildSlotStart;
        var occupied = new HashSet<int> { 1000, 1002, 1010, 70000 };
        int Slot(int root, int offset, bool anchor = false) =>
            SailwindCoop.Sync.BoatClonePolicy.AttachmentSlot(root, offset, anchor, occupied.Contains, ref overflow);
        Assert(Slot(0, 1) == 0 && overflow == 70000, "inactive prototypes cannot consume registry slots");
        for (int i = 1; i <= 32; i++)
        {
            int idx = Slot(1000, i);
            Assert(occupied.Add(idx) && (i <= 8 && i != 2 ? idx == 1000 + i : idx > 70000),
                "extra ropes and occupied native slots must spill outside clone blocks");
        }
        Assert(Slot(1000, 9, true) == 1009 && occupied.Add(1009) && Slot(1000, 9, true) > 70000,
            "anchor must retain +9 unless that slot already belongs to another object");
        Assert(Slot(10000, 9) > 70000 && Slot(10000, 10) > 70000 && Slot(10000, 9, true) == 10009,
            "rope nine and ten cannot reuse the anchor or next clone root");
        Assert(SailwindCoop.Sync.BoatClonePolicy.WalkColliderOrdinal(9990) < 0 &&
               SailwindCoop.Sync.BoatClonePolicy.WalkColliderOrdinal(10000) == 1 &&
               SailwindCoop.Sync.BoatClonePolicy.WalkColliderOrdinal(10010) == 2,
            "Legacy and current walk colliders must not overlap the template or each other");
        // BoatClonePolicy invariants
        Assert(!SailwindCoop.Sync.BoatClonePolicy.IsClonedSceneIndex(9999) &&
               SailwindCoop.Sync.BoatClonePolicy.IsClonedSceneIndex(10000),
            "BoatClonePolicy.IsClonedSceneIndex boundary failed");
        Assert(SailwindCoop.Sync.BoatClonePolicy.IsValidClonedSceneIndex(10000) &&
               SailwindCoop.Sync.BoatClonePolicy.IsValidClonedSceneIndex(10010) &&
               !SailwindCoop.Sync.BoatClonePolicy.IsValidClonedSceneIndex(10005) &&
               !SailwindCoop.Sync.BoatClonePolicy.IsValidClonedSceneIndex(9990),
            "BoatClonePolicy.IsValidClonedSceneIndex stride validation failed");
        Assert(SailwindCoop.Sync.BoatClonePolicy.ComputeAnchorSlotIndex(10020) == 10029,
            "BoatClonePolicy anchor slot mismatch");
        SailwindCoop.Sync.BoatClonePolicy.ComputeChildSlotRange(10020, out int cFirst, out int cLast);
        Assert(cFirst == 10021 && cLast == 10028, "BoatClonePolicy child slot range mismatch");
        Assert(SailwindCoop.Sync.BoatClonePolicy.ShouldReapplyGeneration(2u, 3u) &&
               !SailwindCoop.Sync.BoatClonePolicy.ShouldReapplyGeneration(2u, 2u) &&
               SailwindCoop.Sync.BoatClonePolicy.ShouldReapplyGeneration(2u, 0u),
            "BoatClonePolicy generation check failed");
        Assert(SailwindCoop.Sync.BoatClonePolicy.IsShowcaseConflictHorizontal(100f, 200f, 104f, 203f) &&
               !SailwindCoop.Sync.BoatClonePolicy.IsShowcaseConflictHorizontal(100f, 200f, 108.1f, 200f),
            "BoatClonePolicy showcase conflict radius failed (8.1m adjacent berth must remain clear)");

        // ClientItemLedger invariants
        var ledger = new SailwindCoop.Sync.ClientItemLedger();
        Assert(ledger.TryAcceptSnapshot(50u, 3u, 1000, 0u, isBaseline: true), "Initial item snapshot rejected");
        Assert(!ledger.TryAcceptSnapshot(50u, 2u, 1000, 0u, isBaseline: false), "Stale older revision must be rejected");
        Assert(ledger.TryAcceptSnapshot(50u, 4u, 1000, 0u, isBaseline: false), "Newer revision must be accepted");
        Assert(ledger.CountActiveOnBoat(1000) == 1, "CountActiveOnBoat mismatch");

        Guid owner = Guid.NewGuid();
        Assert(ledger.TryUpdateOwnership(50u, owner, 2) && ledger.TryGet(50u, out var entry) && entry.OwnerId == owner && entry.AccessMode == 2,
            "ClientItemLedger ownership update failed");

        Assert(ledger.MarkTombstone(50u, 5u) && ledger.IsTombstoned(50u) && ledger.CountActiveOnBoat(1000) == 0,
            "ClientItemLedger tombstone failed");
        Assert(!ledger.TryAcceptSnapshot(50u, 6u, 1000, 0u, isBaseline: false, explicitRestore: false),
            "Normal snapshot must not resurrect tombstoned item");
        Assert(!ledger.TryAcceptSnapshot(50u, 4u, 1010, 0u, isBaseline: true, explicitRestore: true),
            "Stale older-revision explicit restore must still be rejected");
        Assert(ledger.TryAcceptSnapshot(50u, 6u, 1010, 0u, isBaseline: true, explicitRestore: true) &&
               !ledger.IsTombstoned(50u) && ledger.CountActiveOnBoat(1010) == 1,
            "Explicit server restore must clear tombstone and move item to restored boat");
        ledger.Clear();
        Assert(ledger.Count == 0, "ClientItemLedger.Clear failed");
    }

    private static void TestDedicatedModuleRegistryLifecycleAndIsolation(string tempRoot, Func<string> findRepoRoot, Func<string, string> resolveGameRoot)
    {
        string repoRoot = findRepoRoot();
        string pluginPath = ItemReliabilityTests.PluginPath();
        Assert(File.Exists(pluginPath), "Missing SailwindCoop.dll: " + pluginPath);
        string isoRoot = resolveGameRoot(repoRoot);
        string managedDir = Path.Combine(isoRoot, "Sailwind_Data", "Managed");
        string bepDir = Path.Combine(isoRoot, "BepInEx", "core");
        string libsDir = Path.Combine(repoRoot, "libs");
        string liteNetDll = Path.Combine(libsDir, "LiteNetLib.dll");

        string src = @"using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

public static class DedicatedModuleRegistryProbe
{
    private sealed class TraceModule : DedicatedSyncModuleBase
    {
        private readonly string _id;
        private readonly List<string> _log;
        private readonly bool _throwOnHooks;
        public int PacketsReceived;

        public TraceModule(string id, List<string> log, bool throwOnHooks = false)
        {
            _id = id;
            _log = log;
            _throwOnHooks = throwOnHooks;
        }

        public override string ModuleId { get { return _id; } }

        public override void RegisterPackets(DedicatedPacketRouter router)
        {
            if (_id == ""mod.a"")
                router.Register(MsgType.FarBoatState, (m, p) => { PacketsReceived++; _log.Add(""pkt:"" + _id + "":"" + m.Type); });
        }

        public override void OnConnected() { _log.Add(""conn:"" + _id); if (_throwOnHooks) throw new InvalidOperationException(""boom-conn""); }
        public override void OnWorldLoaded() { _log.Add(""load:"" + _id); if (_throwOnHooks) throw new InvalidOperationException(""boom-load""); }
        public override void OnBubbleRoleChanged(uint b, bool l) { _log.Add(""role:"" + _id + "":"" + b + "":"" + l); if (_throwOnHooks) throw new InvalidOperationException(""boom-role""); }
        public override void OnFrameTick(float dt) { _log.Add(""frame:"" + _id); if (_throwOnHooks) throw new InvalidOperationException(""boom-frame""); }
        public override void OnFixedTick(float dt) { _log.Add(""fixed:"" + _id); if (_throwOnHooks) throw new InvalidOperationException(""boom-fixed""); }
        public override void OnTeardown() { _log.Add(""down:"" + _id); if (_throwOnHooks) throw new InvalidOperationException(""boom-down""); }
    }

    public static int Main()
    {
        var log = new List<string>();
        var errors = new List<string>();
        var reg = new DedicatedModuleRegistry(err => errors.Add(err));
        var mA = new TraceModule(""mod.a"", log, throwOnHooks: false);
        var mFault = new TraceModule(""mod.fault"", log, throwOnHooks: true);
        var mB = new TraceModule(""mod.b"", log, throwOnHooks: false);

        reg.Register(mA);
        reg.Register(mFault);
        reg.Register(mB);
        if (reg.Count != 3) throw new Exception(""Expected 3 modules"");

        bool dupBlocked = false;
        try { reg.Register(new TraceModule(""MOD.A"", log)); }
        catch (InvalidOperationException) { dupBlocked = true; }
        if (!dupBlocked) throw new Exception(""Duplicate ModuleId (case-insensitive) must throw"");

        if (!reg.Router.IsRegistered(MsgType.FarBoatState)) throw new Exception(""Packet handler not registered"");
        var fb = new FarBoatStateMsg { BoatIndex = 10 };
        if (!reg.TryDispatchPacket(MsgType.FarBoatState, fb, null) || mA.PacketsReceived != 1)
            throw new Exception(""TryDispatchPacket failed for registered type"");
        if (reg.TryDispatchPacket(MsgType.TimeSync, new TimeSyncMsg(), null))
            throw new Exception(""TryDispatchPacket returned true for unregistered type"");

        reg.NotifyConnected();
        reg.NotifyWorldLoaded();
        reg.NotifyBubbleRoleChanged(42u, true);
        reg.TickFrame(0.016f);
        reg.TickFixed(0.02f);
        reg.TeardownAll();

        // Faulting middle module must not block mB on forward hooks or mA on reverse teardown
        if (errors.Count != 6) throw new Exception(""Expected 6 isolated fault logs, got "" + errors.Count);
        if (!log.Contains(""conn:mod.b"") || !log.Contains(""load:mod.b"") || !log.Contains(""role:mod.b:42:True"") ||
            !log.Contains(""frame:mod.b"") || !log.Contains(""fixed:mod.b""))
            throw new Exception(""Faulting module interrupted forward notification"");

        int downB = log.IndexOf(""down:mod.b"");
        int downFault = log.IndexOf(""down:mod.fault"");
        int downA = log.IndexOf(""down:mod.a"");
        if (!(downB >= 0 && downFault > downB && downA > downFault))
            throw new Exception(""TeardownAll must run in reverse registration order even across faults"");
        return 0;
    }
}";

        string runDir = Path.Combine(tempRoot, "ded-mod-reg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runDir);
        string outExe = Path.Combine(runDir, "DedicatedModuleRegistryProbe.exe");
        File.Copy(pluginPath, Path.Combine(runDir, "SailwindCoop.dll"), true);
        File.Copy(liteNetDll, Path.Combine(runDir, "LiteNetLib.dll"), true);
        string netstandard = Path.Combine(managedDir, "netstandard.dll");
        if (File.Exists(netstandard)) File.Copy(netstandard, Path.Combine(runDir, "netstandard.dll"), true);
        string unityCore = Path.Combine(managedDir, "UnityEngine.CoreModule.dll");
        if (File.Exists(unityCore)) File.Copy(unityCore, Path.Combine(runDir, "UnityEngine.CoreModule.dll"), true);

        using (var provider = new CSharpCodeProvider())
        {
            var cp = new CompilerParameters
            {
                GenerateExecutable = true,
                GenerateInMemory = false,
                OutputAssembly = outExe,
                TreatWarningsAsErrors = true,
            };
            cp.ReferencedAssemblies.Add("System.dll");
            cp.ReferencedAssemblies.Add("System.Core.dll");
            cp.ReferencedAssemblies.Add(pluginPath);
            cp.ReferencedAssemblies.Add(liteNetDll);
            if (File.Exists(netstandard)) cp.ReferencedAssemblies.Add(netstandard);

            CompilerResults res = provider.CompileAssemblyFromSource(cp, src);
            if (res.Errors.HasErrors)
                throw new Exception("DedicatedModuleRegistryProbe compile failed:\n" + string.Join("\n", res.Errors.Cast<CompilerError>().Select(e => e.ToString())));
        }

        var setup = new AppDomainSetup { ApplicationBase = runDir };
        AppDomain dom = AppDomain.CreateDomain("DedicatedModuleRegistryDomain", null, setup);
        try
        {
            int rc = dom.ExecuteAssembly(outExe);
            Assert(rc == 0, "DedicatedModuleRegistryProbe exited with " + rc);
        }
        finally
        {
            AppDomain.Unload(dom);
        }
    }

    private static Dictionary<string, List<string>> CollectModApiSignatures(AssemblyDefinition asm)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (TypeDefinition t in asm.MainModule.Types.Where(t => t.IsPublic && t.Namespace == "SailwindCoop.ModApi").OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            var members = new List<string>();
            members.Add("kind:" + (t.IsInterface ? "iface" : t.IsEnum ? "enum" : t.IsValueType ? "struct" : "class"));
            foreach (var f in t.Fields.Where(f => f.IsPublic).OrderBy(f => f.Name, StringComparer.Ordinal))
                members.Add("F:" + f.FieldType.FullName + " " + f.Name);
            foreach (var p in t.Properties.OrderBy(p => p.Name, StringComparer.Ordinal))
                members.Add("P:" + p.PropertyType.FullName + " " + p.Name);
            foreach (var e in t.Events.OrderBy(e => e.Name, StringComparer.Ordinal))
                members.Add("E:" + e.EventType.FullName + " " + e.Name);
            foreach (var m in t.Methods.Where(m => m.IsPublic).OrderBy(m => m.Name + ":" + m.Parameters.Count, StringComparer.Ordinal))
                members.Add("M:" + m.ReturnType.FullName + " " + m.Name + "(" + string.Join(",", m.Parameters.Select(pa => pa.ParameterType.FullName)) + ")");
            map[t.FullName] = members;
        }
        return map;
    }

    private static void TestZeroDependencyBridgeCompilationAndModes(string tempRoot, Func<string> findRepoRoot, Func<string, string> resolveGameRoot)
    {
        string repoRoot = findRepoRoot();
        string bridgePath = Path.Combine(repoRoot, "Tools", "ModApiSdk", "CoopModBridge.cs");
        Assert(File.Exists(bridgePath), "Missing zero-dep bridge file: " + bridgePath);

        string isoRoot = resolveGameRoot(repoRoot);
        string managedDir = Path.Combine(isoRoot, "Sailwind_Data", "Managed");
        string unityCoreDll = Path.Combine(managedDir, "UnityEngine.CoreModule.dll");
        string netstandardDll = Path.Combine(managedDir, "netstandard.dll");
        Assert(File.Exists(unityCoreDll), "Missing UnityEngine.CoreModule.dll at " + unityCoreDll);

        string runnerSource = @"using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using SailwindCoop.ModBridge;
using UnityEngine;

public static class BridgeSmokeProgram
{
    public static int Main(string[] args)
    {
        if (args.Length >= 1 && args[0] == ""solo"")
        {
            VerifySoloOffline();
            return 0;
        }
        if (args.Length == 1 && (args[0] == ""AbiTooOld"" || args[0] == ""MissingCapability""))
        {
            var asm = AppDomain.CurrentDomain.DefineDynamicAssembly(new AssemblyName(""TestBridge""),
                System.Reflection.Emit.AssemblyBuilderAccess.Run);
            var entry = asm.DefineDynamicModule(""TestBridge"").DefineType(
                ""SailwindCoop.ModApi.CoopModApiBridgeEntry"", TypeAttributes.Public);
            var getVer = entry.DefineMethod(""GetApiVersion"", MethodAttributes.Static | MethodAttributes.Public,
                typeof(int), Type.EmptyTypes).GetILGenerator();
            getVer.Emit(System.Reflection.Emit.OpCodes.Ldc_I4, args[0] == ""AbiTooOld"" ? 0 : 3);
            getVer.Emit(System.Reflection.Emit.OpCodes.Ret);
            entry.CreateType();
            var blocked = new CoopModBridge(""com.smoke.incomplete"", ""Incomplete"", ""1.0"");
            if (blocked.GetSessionCapabilities().Status != args[0] || blocked.GetSessionCapabilities().CanRunSolo ||
                !blocked.IsNetworkWorld || blocked.IsWorldAuthority() || blocked.SetState(0, 1, new byte[] { 1 }))
                throw new Exception(""An incompatible bridge must not enable Solo: "" + args[0]);
            return 0;
        }
        if (args.Length >= 5 && args[0] == ""bound"")
        {
            VerifyBoundToSailwindCoop(args[1], args[2], args[3], args[4]);
            return 0;
        }
        throw new ArgumentException(""Unexpected BridgeSmokeProgram args"");
    }

    private static void VerifySoloOffline()
    {
        if (CoopModBridge.IsCoopLoaded) throw new Exception(""Expected IsCoopLoaded=false without SailwindCoop"");
        if (CoopModBridge.IsInSession) throw new Exception(""Expected IsInSession=false offline"");
        long soloTick = 42L;
        if (CoopModBridge.TryGetNetworkTimeMs(out soloTick) || soloTick != 0L)
            throw new Exception(""Missing Co-op must not supply a clock"");
        if (CoopModBridge.Topology != CoopModBridge.TopologyOffline) throw new Exception(""Expected TopologyOffline=0"");
        if (CoopModBridge.TopologyEmbeddedBubble != 2 || CoopModBridge.TopologyDedicated != 3)
            throw new Exception(""Topology constants swapped in CoopModBridge"");

        var bridge = new CoopModBridge(""com.smoke.solobridge"", ""SoloBridge"", ""1.0.0"");
        if (bridge.GetSessionCapabilities().Status != ""MissingCoop"" || !bridge.GetSessionCapabilities().CanRunSolo ||
            bridge.GetSessionCapabilities().IsReady || bridge.IsNetworkWorld)
            throw new Exception(""MissingCoop must remain distinguishable from an incompatible runtime"");
        Guid fixtureVessel;
        ulong fixtureWorld;
        uint fixtureBubble, fixtureEpoch, fixtureGeneration;
        if (bridge.TryGetVesselItemIntentScope(1, out fixtureVessel, out fixtureWorld,
                out fixtureBubble, out fixtureEpoch, out fixtureGeneration) || fixtureVessel != Guid.Empty ||
                fixtureWorld != 0 || fixtureBubble != 0 || fixtureEpoch != 0 || fixtureGeneration != 0)
            throw new Exception(""Solo must not supply a Dedicated vessel fixture scope"");
        if (!bridge.SimulatesBoat(1)) throw new Exception(""Solo SimulatesBoat(1) must return true"");
        if (!bridge.CanControlItem(55u)) throw new Exception(""Solo CanControlItem(55) must return true"");

        bridge.SendPacket(CoopModBridge.RouteToBubbleMembers, 1, new byte[] { 1, 2 });
        if (!bridge.SetState(CoopModBridge.ScopeVessel, 9, new byte[] { 42, 43 }, boatIndex: 1))
            throw new Exception(""Solo SetState failed"");
        byte[] got;
        uint rev;
        if (!bridge.TryGetState(CoopModBridge.ScopeVessel, 9, out got, out rev, boatIndex: 1) ||
            got == null || got.Length != 2 || got[0] != 42 || rev == 0u)
            throw new Exception(""Solo TryGetState mismatch"");

        byte casStatus = 255;
        bridge.SubmitSingleCas(CoopModBridge.ScopeVessel, 9, new byte[] { 99 }, rev,
            (req, opId, st, revs, err) => { casStatus = st; }, boatIndex: 1);
        if (casStatus != CoopModBridge.ReceiptApplied) throw new Exception(""Expected solo CAS Applied=0, got "" + casStatus);

        byte conflictStatus = 255;
        bridge.SubmitSingleCas(CoopModBridge.ScopeVessel, 9, new byte[] { 100 }, rev,
            (req, opId, st, revs, err) => { conflictStatus = st; }, boatIndex: 1);
        if (conflictStatus != CoopModBridge.ReceiptConflict) throw new Exception(""Expected stale solo CAS Conflict=3, got "" + conflictStatus);

        byte zeroConflictStatus = 255;
        bridge.SubmitSingleCas(CoopModBridge.ScopeVessel, 9, new byte[] { 101 }, 0u,
            (req, opId, st, revs, err) => { zeroConflictStatus = st; }, boatIndex: 1);
        if (zeroConflictStatus != CoopModBridge.ReceiptConflict) throw new Exception(""Expected solo expectedRevision=0 on existing key to return Conflict=3, got "" + zeroConflictStatus);

        if (!bridge.SetState(CoopModBridge.ScopeVessel, 9, null, boatIndex: 1))
            throw new Exception(""Solo delete via SetState(null) failed"");
        byte[] afterDelVal;
        uint afterDelRev;
        if (bridge.TryGetState(CoopModBridge.ScopeVessel, 9, out afterDelVal, out afterDelRev, boatIndex: 1))
            throw new Exception(""Solo TryGetState must return false after SetState(null)"");

        byte createAfterDelStatus = 255;
        bridge.SubmitSingleCas(CoopModBridge.ScopeVessel, 9, new byte[] { 77 }, 0u,
            (req, opId, st, revs, err) => { createAfterDelStatus = st; }, boatIndex: 1);
        if (createAfterDelStatus != CoopModBridge.ReceiptApplied)
            throw new Exception(""Expected solo CAS create with expectedRevision=0 after delete to return Applied=0, got "" + createAfterDelStatus);

        bool guardedCalled = false;
        bridge.RunGuarded(() => { guardedCalled = true; });
        bridge.RunGuarded(() => { throw new InvalidOperationException(""contained""); });
        if (!guardedCalled) throw new Exception(""RunGuarded failed offline"");

        if (CoopModBridge.HasBridgeV2) throw new Exception(""Expected HasBridgeV2=false offline"");
        if (CoopModBridge.HasBridgeV3) throw new Exception(""Expected HasBridgeV3=false offline"");
        if (CoopModBridge.HasBridgeV4) throw new Exception(""Expected HasBridgeV4=false offline"");
        if (CoopModBridge.HasSavedKeyTransactions) throw new Exception(""Expected HasSavedKeyTransactions=false offline"");

        // Standalone Solo (MissingCoop): SubmitMultiCasWithKey idempotency, conflict, and QueryTransactionStatus parity.
        Guid soloSavedKey = Guid.NewGuid();
        byte soloSt = 255; ulong soloOp = 0UL; uint[] soloRevs = null;
        if (bridge.SubmitMultiCasWithKey(soloSavedKey,
            new byte[] { CoopModBridge.ScopeGlobal, CoopModBridge.ScopeGlobal },
            new ushort[] { 771, 771 },
            new byte[][] { new byte[] { 1 }, new byte[] { 2 } },
            new uint[] { 0u, 0u },
            new bool[] { false, false },
            delegate(Guid r, ulong op, byte st, uint[] rv, string e) { soloSt = st; soloOp = op; soloRevs = rv; }) != soloSavedKey ||
            soloSt != CoopModBridge.ReceiptApplied || soloOp == 0UL || soloRevs == null || soloRevs.Length != 2)
            throw new Exception(""Standalone Solo SubmitMultiCasWithKey failed (status="" + soloSt + "")"");
        soloRevs[0] = 99999u; // Mutating caller array must not corrupt stored receipt
        soloSt = 255; ulong soloDupOp = 0UL; uint[] soloDupRevs = null;
        bridge.SubmitMultiCasWithKey(soloSavedKey,
            new byte[] { CoopModBridge.ScopeGlobal, CoopModBridge.ScopeGlobal },
            new ushort[] { 771, 771 },
            new byte[][] { new byte[] { 1 }, new byte[] { 2 } },
            new uint[] { 0u, 0u },
            new bool[] { false, false },
            delegate(Guid r, ulong op, byte st, uint[] rv, string e) { soloSt = st; soloDupOp = op; soloDupRevs = rv; });
        if (soloSt != CoopModBridge.ReceiptDuplicateCached || soloDupOp != soloOp || soloDupRevs == null || soloDupRevs[0] == 99999u)
            throw new Exception(""Standalone Solo replay must return cloned DuplicateCached (status="" + soloSt + "")"");
        soloSt = 255;
        bridge.SubmitMultiCasWithKey(soloSavedKey,
            new byte[] { CoopModBridge.ScopeGlobal, CoopModBridge.ScopeGlobal },
            new ushort[] { 771, 771 },
            new byte[][] { new byte[] { 9 }, new byte[] { 2 } },
            new uint[] { 0u, 0u },
            new bool[] { false, false },
            delegate(Guid r, ulong op, byte st, uint[] rv, string e) { soloSt = st; });
        if (soloSt != CoopModBridge.ReceiptConflict)
            throw new Exception(""Standalone Solo parameter mismatch must return Conflict (status="" + soloSt + "")"");
        soloSt = 255; soloDupOp = 0UL;
        if (!bridge.QueryTransactionStatus(soloSavedKey, delegate(Guid r, ulong op, byte st, uint[] rv, string e) { soloSt = st; soloDupOp = op; }) ||
            soloSt != CoopModBridge.ReceiptDuplicateCached || soloDupOp != soloOp)
            throw new Exception(""Standalone Solo QueryTransactionStatus hit failed (status="" + soloSt + "")"");
        soloSt = 255;
        if (!bridge.QueryTransactionStatus(Guid.NewGuid(), delegate(Guid r, ulong op, byte st, uint[] rv, string e) { soloSt = st; }) ||
            soloSt != CoopModBridge.ReceiptUnknownOrArchived)
            throw new Exception(""Standalone Solo QueryTransactionStatus miss failed (status="" + soloSt + "")"");

        // Exercise zero-dep SavedKeyLedgerController sample in standalone Solo mode (including empty/CRLF AuditTag,
        // restart InFlight->Uncertain normalization, ArchivedRequiresReconcile blocking, CAS conflict, and corrupt file fail-closed).
        string soloIntentPath = Path.Combine(Path.GetTempPath(), ""sw-sample-solo-"" + Guid.NewGuid().ToString(""N"") + "".intent"");
        try
        {
            var sampleCtrl = new SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController(bridge, soloIntentPath);
            var samplePhase = SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController.PendingPhase.Idle;
            ulong sampleOp = 0UL;
            // 1. Happy path with empty AuditTag
            if (!sampleCtrl.TryBeginIncrement(1, """", delegate(SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController.PendingPhase ph, ulong op, string err) { samplePhase = ph; sampleOp = op; }) ||
                samplePhase != SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController.PendingPhase.ConfirmedApplied ||
                sampleOp == 0UL || sampleCtrl.ActiveIntent != null || File.Exists(soloIntentPath))
                throw new Exception(""SavedKeyLedgerController standalone Solo apply (empty tag) failed (phase="" + samplePhase + "")"");

            // 2. Round-trip CRLF AuditTag + simulated restart of persisted InFlight -> normalized Uncertain -> ArchivedRequiresReconcile -> blocked TryBeginIncrement -> Acknowledge
            Guid syntheticKey = Guid.NewGuid();
            string tagWithCrlf = ""line1\r\nline2|pipe"";
            string rawPersisted = ""SKS1|"" + syntheticKey.ToString(""N"") + ""|1|2|1|0|"" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(tagWithCrlf));
            File.WriteAllText(soloIntentPath, rawPersisted, System.Text.Encoding.UTF8);
            var reloadedCtrl = new SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController(bridge, soloIntentPath);
            if (reloadedCtrl.ActiveIntent == null ||
                reloadedCtrl.ActiveIntent.ClientRequestKey != syntheticKey ||
                reloadedCtrl.ActiveIntent.AuditTag != tagWithCrlf ||
                reloadedCtrl.ActiveIntent.Phase != SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController.PendingPhase.Uncertain)
                throw new Exception(""SavedKeyLedgerController reload must preserve CRLF/pipe AuditTag and normalize InFlight to Uncertain"");

            // Empty AuditTag persisted directly must NOT be silently dropped on reload (P0-1)
            string emptyTagPath = soloIntentPath + "".empty"";
            try
            {
                File.WriteAllText(emptyTagPath, ""SKS1|"" + syntheticKey.ToString(""N"") + ""|1|2|2|0|"", System.Text.Encoding.UTF8);
                var emptyReload = new SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController(bridge, emptyTagPath);
                if (emptyReload.ActiveIntent == null || emptyReload.ActiveIntent.AuditTag != """")
                    throw new Exception(""SavedKeyLedgerController reload dropped empty AuditTag"");
            }
            finally { if (File.Exists(emptyTagPath)) File.Delete(emptyTagPath); }

            // Query missing key -> ArchivedRequiresReconcile -> MUST block TryBeginIncrement until acknowledged (P0-2)
            samplePhase = SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController.PendingPhase.Idle;
            if (!reloadedCtrl.TryRecoverUncertainIntent(delegate(SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController.PendingPhase ph, ulong op, string err) { samplePhase = ph; }) ||
                samplePhase != SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController.PendingPhase.ArchivedRequiresReconcile)
                throw new Exception(""Recovering missing key must enter ArchivedRequiresReconcile (got "" + samplePhase + "")"");

            if (reloadedCtrl.TryBeginIncrement(3, ""blocked"", null))
                throw new Exception(""TryBeginIncrement MUST fail closed while ArchivedRequiresReconcile is active"");
            if (!reloadedCtrl.AcknowledgeAndRetireArchivedIntent() || reloadedCtrl.ActiveIntent != null || File.Exists(soloIntentPath))
                throw new Exception(""AcknowledgeAndRetireArchivedIntent must clear archived intent and file"");

            // Corrupt intent file must fail closed (throw InvalidDataException) instead of returning null
            File.WriteAllText(soloIntentPath, ""CORRUPT_DATA"", System.Text.Encoding.UTF8);
            bool threwOnCorrupt = false;
            try { new SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController(bridge, soloIntentPath); }
            catch (InvalidDataException) { threwOnCorrupt = true; }
            if (!threwOnCorrupt)
                throw new Exception(""SavedKeyLedgerController must fail closed on corrupt intent file"");
        }
        finally
        {
            if (File.Exists(soloIntentPath)) File.Delete(soloIntentPath);
        }
        if (!bridge.IsBubbleLeader()) throw new Exception(""Expected IsBubbleLeader=true offline"");
        if (bridge.GetBubbleId() != 0u || bridge.GetBubbleEpoch() != 0u) throw new Exception(""Expected bubble 0 offline"");
        uint soloCfgFp = CoopModBridge.ComputeConfigFingerprint(""a=1"", ""b=2"");
        if (soloCfgFp == 0u || soloCfgFp != CoopModBridge.ComputeConfigFingerprint(""a=1"", ""b=2""))
            throw new Exception(""Offline ComputeConfigFingerprint must be non-zero and deterministic"");
        bool offlineRpcDone = false;
        byte[] offlineRpcResp = new byte[] { 1 };
        bridge.SendRpcToServer(10, new byte[] { 1 }, resp => { offlineRpcDone = true; offlineRpcResp = resp; });
        if (!offlineRpcDone || offlineRpcResp != null) throw new Exception(""Offline RPC must complete with null"");
        if (bridge.RegisterKeybind(""test_key"", ""Test Key"", UnityEngine.KeyCode.U, true, () => UnityEngine.KeyCode.U, k => { }))
            throw new Exception(""Expected RegisterKeybind=false offline"");
        if (bridge.UnregisterKeybind(""test_key""))
            throw new Exception(""Expected UnregisterKeybind=false offline"");
        bridge.NotifyKeybindChanged();
        if (!bridge.IsWorldAuthority()) throw new Exception(""Expected IsWorldAuthority=true offline"");
        if (bridge.GetLocalNetId() != 0u) throw new Exception(""Expected GetLocalNetId=0 offline"");
        if (bridge.GetExternalUiBlocks() != CoopModBridge.UiBlockNone) throw new Exception(""Expected UiBlockNone offline"");
        if (bridge.GetSessionPeerNetIds().Length != 0) throw new Exception(""Expected empty peers offline"");
        Guid offlinePlayer;
        if (CoopModBridge.HasEntityDiscovery || bridge.GetBubblePeerNetIds().Length != 0 ||
            bridge.GetTrackedItemIds().Length != 0 || bridge.TryGetPlayerId(2, out offlinePlayer) || offlinePlayer != Guid.Empty)
            throw new Exception(""Discovery must be unavailable without Co-op"");
        bridge.SetInputCapture(CoopModBridge.CaptureTypingText);
        bridge.SetInputCapture(CoopModBridge.CaptureNone);
    }

    // The real runtime is loaded but has no Unity world. A modeled delegate verifies C# 5
    // SDK forwarding independently; native publication is guarded by separate clock tests.
    private static void VerifyNetworkTimeBridge()
    {
        long tick = 42L;
        if (CoopModBridge.TryGetNetworkTimeMs(out tick) || tick != 0L)
            throw new Exception(""Loaded runtime without a published, sampled world must not supply a clock"");
        var binding = typeof(CoopModBridge).GetField(""_tryGetNetworkTimeMs"",
            BindingFlags.Static | BindingFlags.NonPublic);
        object actual = binding.GetValue(null);
        if (actual == null)
            throw new Exception(""SDK did not bind the optional production clock entry"");
        try
        {
            binding.SetValue(null, null);
            if (CoopModBridge.TryGetNetworkTimeMs(out tick) || tick != 0L)
                throw new Exception(""Legacy runtimes without the optional method must not supply a clock"");

            binding.SetValue(null, Delegate.CreateDelegate(binding.FieldType,
                typeof(BridgeSmokeProgram).GetMethod(""ModeledClock"", BindingFlags.Static | BindingFlags.NonPublic)));
            if (!CoopModBridge.TryGetNetworkTimeMs(out tick) || tick != 123456L)
                throw new Exception(""The bridge must return the exact timestamp sent by the clock entry"");
        }
        finally { binding.SetValue(null, actual); }
    }

    private static bool ModeledClock(out long tick) { tick = 123456L; return true; }

    private static uint[] ModeledItems(string modGuid, int prefab)
    {
        return modGuid == ""com.smoke.lifecycle"" && prefab == 24570 ? new uint[] { 70, 71 } : new uint[0];
    }

    private static void VerifyDiscoveryBridge(CoopModBridge bridge)
    {
        if (!CoopModBridge.HasEntityDiscovery || bridge.GetTrackedItemIds().Length != 0)
            throw new Exception(""A loaded runtime with no world must expose discovery but no items"");
        FieldInfo binding = typeof(CoopModBridge).GetField(""_getTrackedItemIds"", BindingFlags.Static | BindingFlags.NonPublic);
        object original = binding.GetValue(null);
        try
        {
            binding.SetValue(null, null);
            Guid missing;
            if (CoopModBridge.HasEntityDiscovery || bridge.GetTrackedItemIds().Length != 0 ||
                bridge.GetBubblePeerNetIds().Length != 0 || bridge.TryGetPlayerId(2, out missing) || missing != Guid.Empty)
                throw new Exception(""An older ABI 1 runtime must degrade cleanly"");
            binding.SetValue(null, Delegate.CreateDelegate(binding.FieldType,
                typeof(BridgeSmokeProgram).GetMethod(""ModeledItems"", BindingFlags.NonPublic | BindingFlags.Static)));
            uint[] ids = bridge.GetTrackedItemIds(24570);
            if (ids.Length != 2 || ids[0] != 70 || ids[1] != 71 || bridge.GetTrackedItemIds(-1).Length != 0)
                throw new Exception(""Item queries must forward the mod and prefab unchanged"");
        }
        finally { binding.SetValue(null, original); }
    }

    private static void VerifyBoundToSailwindCoop(string pluginPath, string managedDir, string bepDir, string libsDir)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (s, args) =>
        {
            string name = new AssemblyName(args.Name).Name + "".dll"";
            string pDir = Path.GetDirectoryName(pluginPath);
            string[] dirs = new[] { pDir, managedDir, bepDir, libsDir };
            for (int i = 0; i < dirs.Length; i++)
            {
                string cand = Path.Combine(dirs[i], name);
                if (!File.Exists(cand)) continue;
                // The installed loader can carry a Windows download marker. Only load
                // bytes for the exact BepInEx.dll shipped in the pinned 5.4.23.5 ZIP.
                if (name == ""BepInEx.dll"")
                {
                    byte[] bytes = File.ReadAllBytes(cand);
                    using (var sha = System.Security.Cryptography.SHA256.Create())
                        if (BitConverter.ToString(sha.ComputeHash(bytes)).Replace(""-"", """") ==
                            ""8255B28902886085C578B9E427D3073C97002DB85176D2090CDEDA90EF14CE70"")
                            return Assembly.Load(bytes);
                }
                return Assembly.LoadFrom(cand);
            }
            return null;
        };

        Assembly pluginAsm = Assembly.LoadFrom(pluginPath);
        VerifyNetworkTimeBridge();

        if (!CoopModBridge.IsCoopLoaded) throw new Exception(""Expected IsCoopLoaded=true with SailwindCoop loaded"");
        if (CoopModBridge.BridgeApiVersion != 1) throw new Exception(""Expected BridgeApiVersion=1, got "" + CoopModBridge.BridgeApiVersion);
        if (!CoopModBridge.HasBridgeV2) throw new Exception(""Expected HasBridgeV2=true with SailwindCoop loaded"");
        if (!CoopModBridge.HasBridgeV3) throw new Exception(""Expected HasBridgeV3=true with SailwindCoop loaded"");
        if (!CoopModBridge.HasBridgeV4) throw new Exception(""Expected HasBridgeV4=true with SailwindCoop loaded"");
        if (CoopModBridge.IsInSession) throw new Exception(""Expected IsInSession=false before session"");

        if (CoopModBridge.GetSessionCapabilities(""com.smoke.boundbridge"").Status != ""NotRegistered"")
            throw new Exception(""Lookup must not register the mod"");
        CoopModBridge invalid;
        CoopModBridge.SessionCapabilities rejected;
        if (CoopModBridge.TryCreate(""invalid guid"", ""bad"", ""1"", out invalid, out rejected) ||
            rejected.Status != ""RegistrationRejected"" || rejected.CanRunSolo)
            throw new Exception(""Invalid registration must fail closed"");
        CoopModBridge malformed;
        CoopModBridge.SessionCapabilities malformedStatus;
        if (CoopModBridge.TryCreate(""com.smoke.badbyte"", ""Bad policy"", ""1"", out malformed,
            out malformedStatus, 1, 255) || malformed != null || malformedStatus.Status != ""RegistrationRejected"" ||
            CoopModBridge.GetSessionCapabilities(""com.smoke.badbyte"").Status != ""NotRegistered"")
            throw new Exception(""Undefined SDK requirement must be rejected before registry mutation"");
        // Pre-existing ABI1 consumers must retain their fallback semantics.
        Type legacyEntry = pluginAsm.GetType(""SailwindCoop.ModApi.CoopModApiBridgeEntry"");
        if ((uint)legacyEntry.GetMethod(""RegisterMod"").Invoke(null, new object[]
            { ""com.smoke.legacybyte"", ""Legacy"", ""1"", (ushort)1, (byte)255, 0u }) == 0u)
            throw new Exception(""Legacy entry registration changed"");
        // Validate the typed registration path before it mutates the registry.
        Type runtimeType = pluginAsm.GetType(""SailwindCoop.ModApi.ModApiRuntime"", true);
        Type specType = pluginAsm.GetType(""SailwindCoop.ModApi.ModRegistrationSpec"", true);
        object invalidSpec = Activator.CreateInstance(specType);
        specType.GetProperty(""ModGuid"").SetValue(invalidSpec, ""com.smoke.badpolicy"", null);
        var requirement = specType.GetProperty(""Requirement"");
        requirement.SetValue(invalidSpec, Enum.ToObject(requirement.PropertyType, 255), null);
        try
        {
            runtimeType.GetMethod(""RegisterMod"").Invoke(null, new[] { invalidSpec });
            throw new Exception(""Undefined typed requirement must be rejected"");
        }
        catch (TargetInvocationException ex)
        {
            if (!(ex.InnerException is ArgumentOutOfRangeException)) throw;
        }
        if (CoopModBridge.GetSessionCapabilities(""com.smoke.badpolicy"").Status != ""NotRegistered"")
            throw new Exception(""Invalid policy mutated registry"");
        // Exercise the runtime's actual emitters across a disposed/recreated bridge.
        var oldBridge = new CoopModBridge(""com.smoke.lifecycle"", ""Lifecycle"", ""1"");
        int oldTicks = 0, newTicks = 0;
        oldBridge.NetworkTick += dt => oldTicks++;
        object[] lookup = { ""com.smoke.lifecycle"", null };
        runtimeType.GetMethod(""TryGetModHandle"").Invoke(null, lookup);
        object handle = lookup[1];
        MethodInfo emitTick = handle.GetType().GetMethod(""EmitNetworkTick"", BindingFlags.NonPublic | BindingFlags.Instance);
        FieldInfo tickSubscribers = handle.GetType().GetField(""NetworkTick"", BindingFlags.NonPublic | BindingFlags.Instance);
        if (((Delegate)tickSubscribers.GetValue(handle)).GetInvocationList().Length != 1)
            throw new Exception(""Expected exactly one bound callback relay"");
        emitTick.Invoke(handle, new object[] { 0.1f });
        MethodInfo dispose = typeof(CoopModBridge).GetMethod(""Dispose"");
        if (dispose == null) throw new Exception(""Bridge subscriptions must be disposable"");
        dispose.Invoke(oldBridge, null);
        dispose.Invoke(oldBridge, null);
        if (tickSubscribers.GetValue(handle) != null)
            throw new Exception(""Disposed runtime callback relay retained the bridge"");
        var newBridge = new CoopModBridge(""com.smoke.lifecycle"", ""Lifecycle"", ""1"");
        newBridge.NetworkTick += dt => newTicks++;
        emitTick.Invoke(handle, new object[] { 0.1f });
        if (oldTicks != 1 || newTicks != 1) throw new Exception(""Disposed bridge received duplicate callbacks"");
        dispose.Invoke(newBridge, null);
        emitTick.Invoke(handle, new object[] { 0.1f });
        if (newTicks != 1) throw new Exception(""Disposed replacement received callbacks"");
        if (tickSubscribers.GetValue(handle) != null)
            throw new Exception(""Replacement left a runtime callback relay"");
        // Two intentional simultaneous subscribers can coexist; disposing one preserves the other.
        var first = new CoopModBridge(""com.smoke.lifecycle"", ""Lifecycle"", ""1"");
        var second = new CoopModBridge(""com.smoke.lifecycle"", ""Lifecycle"", ""1"");
        int firstTicks = 0, secondTicks = 0;
        first.NetworkTick += dt => firstTicks++;
        second.NetworkTick += dt => secondTicks++;
        if (((Delegate)tickSubscribers.GetValue(handle)).GetInvocationList().Length != 2)
            throw new Exception(""Simultaneous subscriptions failed"");
        emitTick.Invoke(handle, new object[] { 0.1f });
        first.Dispose();
        if (((Delegate)tickSubscribers.GetValue(handle)).GetInvocationList().Length != 1)
            throw new Exception(""Disposal removed another subscriber"");
        emitTick.Invoke(handle, new object[] { 0.1f });
        second.Dispose();
        if (firstTicks != 1 || secondTicks != 2 || tickSubscribers.GetValue(handle) != null)
            throw new Exception(""Independent subscriptions did not release in isolation"");
        // Re-registering an existing handle must also reject the malformed enum.
        specType.GetProperty(""ModGuid"").SetValue(invalidSpec, ""com.smoke.lifecycle"", null);
        try
        {
            runtimeType.GetMethod(""RegisterMod"").Invoke(null, new[] { invalidSpec });
            throw new Exception(""Undefined policy overwrote an existing registration"");
        }
        catch (TargetInvocationException ex)
        {
            if (!(ex.InnerException is ArgumentOutOfRangeException)) throw;
        }
        var entryMethods = pluginAsm.GetType(""SailwindCoop.ModApi.CoopModApiBridgeEntry"").GetMethods(BindingFlags.Public | BindingFlags.Static);
        var entryNames = new HashSet<string>();
        foreach (MethodInfo method in entryMethods)
            if (!entryNames.Add(method.Name)) throw new Exception(""Legacy bridge cannot bind overloaded entry: "" + method.Name);
        var bridge = new CoopModBridge(""com.smoke.boundbridge"", ""BoundBridge"", ""1.0.0"");
        var beforeStartup = bridge.GetSessionCapabilities();
        if (beforeStartup.Status != ""Pending"" || beforeStartup.CanRunSolo || beforeStartup.BridgeVersion != 1 ||
            beforeStartup.SchemaVersion != 1 || string.IsNullOrEmpty(beforeStartup.CoopVersion) ||
            beforeStartup.ProtocolVersion != 0 || beforeStartup.WorldContentReady)
            throw new Exception(""Unexpected pre-start bridge capabilities: "" + beforeStartup.Status);
        if (bridge.ModId == 0u) throw new Exception(""Bound bridge RegisterMod returned ModId=0"");

        // Bridge v4 parity checks: config fingerprint, interpolator lifecycle, auto world content, RPC handler registration
        uint boundCfgFp = CoopModBridge.ComputeConfigFingerprint(""a=1"", ""b=2"");
        if (boundCfgFp == 0u) throw new Exception(""Bound ComputeConfigFingerprint must be non-zero"");
        uint interpId = CoopModBridge.CreateInterpolator(0, 0.10f);
        if (interpId == 0u) throw new Exception(""CreateInterpolator returned 0"");
        CoopModBridge.BindInterpolatorBoat(interpId, 0);
        CoopModBridge.PushInterpolatorSnapshot(interpId, 1000L, Vector3.zero, Quaternion.identity, Vector3.zero);
        CoopModBridge.DisposeInterpolator(interpId);
        if (!bridge.RegisterRpcHandler(500, (sender, mid, req) => new byte[] { 0x42 }))
            throw new Exception(""RegisterRpcHandler failed on bound bridge"");
        var autoMod = new CoopModBridge(""examples.sailwind.autocontent"", ""Auto Content"", ""1.0.0"",
            1, CoopModBridge.PolicyWorldCritical, boundCfgFp);
        uint autoFp;
        if (!autoMod.DeclareWorldContentAuto(new[] { ""auto-crate"" }, new[] { 24572 }, new[] { 24573 }, new[] { 4 }, out autoFp) || autoFp == 0u)
            throw new Exception(""DeclareWorldContentAuto must compute and register valid world content"");
        string diagText = (string)pluginAsm.GetType(""SailwindCoop.ModApi.ModApiRuntime"")
            .GetMethod(""DescribeSession"", BindingFlags.NonPublic | BindingFlags.Static)
            .Invoke(null, null);
        if (string.IsNullOrEmpty(diagText) || diagText.IndexOf(""keys="", StringComparison.Ordinal) < 0)
            throw new Exception(""DescribeSession must include state key count diagnostics"");

        // No scene and no server: allow declaration, but never a transaction or synthetic grant.
        var keys = new[] { ""lantern-crate"" };
        var boxes = new[] { 24570 };
        var units = new[] { 24571 };
        var capacities = new[] { 8 };
        const uint lanternLayout = 0xa699734bu;
        var lanterns = new CoopModBridge(""examples.sailwind.lanterncrate"", ""Lantern Crate"", ""1.0.0"",
            1, CoopModBridge.PolicyWorldCritical, 0xebd35d16u);
        if (bridge.DeclareWorldContent(lanternLayout, keys, boxes, units, capacities) ||
            lanterns.DeclareWorldContent(lanternLayout, keys, boxes, units, new[] { 0 }) ||
            lanterns.DeclareWorldContent(lanternLayout, keys, boxes, new[] { 1 }, capacities) ||
            !lanterns.DeclareWorldContent(lanternLayout + 1, keys, boxes, units, capacities))
            throw new Exception(""World content declarations require WorldCritical and valid slots regardless of layout fingerprint"");
        var duplicate = new CoopModBridge(""com.smoke.anothercrate"", ""Other Crate"", ""1.0.0"",
            1, CoopModBridge.PolicyWorldCritical, 0xebd35d16u);
        if (duplicate.DeclareWorldContent(lanternLayout, keys, boxes, units, capacities) ||
            lanterns.ConsumablesReady || lanterns.GetSessionCapabilities().WorldContentReady ||
            lanterns.RequestConsumable(Guid.NewGuid().ToString(""N""), 1, 0, 24570, 8, ""lantern-crate-gold-rock"",
                delegate { throw new Exception(""Unexpected receipt""); }))
            throw new Exception(""Reserved slots and pre-session grants must fail closed"");
        Guid fixtureVessel;
        ulong fixtureWorld;
        uint fixtureBubble, fixtureEpoch, fixtureGeneration;
        if (lanterns.TryGetVesselItemIntentScope(1, out fixtureVessel, out fixtureWorld, out fixtureBubble, out fixtureEpoch, out fixtureGeneration))
            throw new Exception(""WorldCritical declaration without a live baseline and endpoint cannot send fixture intents"");
        // Value 1 belonged to Classic P2P. It stays free, and mods built with the old SDK find no fixture entry points.
        Type topologyEnum = pluginAsm.GetType(""SailwindCoop.ModApi.SessionTopology"");
        if (string.Join("","", Enum.GetNames(topologyEnum)) != ""Offline,EmbeddedBubble,Dedicated"" ||
            Enum.IsDefined(topologyEnum, (byte)1) || CoopModBridge.TopologyEmbeddedBubble != 2 || CoopModBridge.TopologyDedicated != 3)
            throw new Exception(""Session topology values changed"");
        foreach (MethodInfo entry in pluginAsm.GetType(""SailwindCoop.ModApi.CoopModApiBridgeEntry"").GetMethods())
            if (entry.Name.Contains(""Classic"")) throw new Exception(""Retired bridge entry: "" + entry.Name);
        if (!bridge.SimulatesBoat(1)) throw new Exception(""Idle SimulatesBoat must return true"");
        if (!bridge.CanControlItem(55u)) throw new Exception(""Idle CanControlItem must return true"");
        if (!bridge.IsWorldAuthority()) throw new Exception(""Idle IsWorldAuthority must return true"");
        var bindingFlags = BindingFlags.Static | BindingFlags.NonPublic;
        var authorityQuery = typeof(CoopModBridge).GetField(""_isWorldAuthority"", bindingFlags);
        var topologyQuery = typeof(CoopModBridge).GetField(""_getTopology"", bindingFlags);
        var previousAuthority = authorityQuery.GetValue(null);
        var previousTopology = topologyQuery.GetValue(null);
        try
        {
            authorityQuery.SetValue(null, null);
            topologyQuery.SetValue(null, new Func<byte>(() => CoopModBridge.TopologyEmbeddedBubble));
            if (bridge.IsWorldAuthority()) throw new Exception(""An Embedded owner must not inherit server authority"");
        }
        finally
        {
            topologyQuery.SetValue(null, previousTopology);
            authorityQuery.SetValue(null, previousAuthority);
        }

        // Verify Bridge v2 input capture: self-exclusion, cross-mod visibility, Escape frame expiry, and teardown reset
        var otherBridge = new CoopModBridge(""com.smoke.otherbridge"", ""OtherBridge"", ""1.0.0"");
        Type rtCheck = pluginAsm.GetType(""SailwindCoop.ModApi.ModApiRuntime"");
        var declarations = (Array)rtCheck.GetMethod(""BuildHandshakeRecords"", BindingFlags.Public | BindingFlags.Static)
            .Invoke(null, null);
        int markedPackages = 0;
        foreach (object declaration in declarations)
        {
            uint flags = (uint)declaration.GetType().GetField(""Flags"").GetValue(declaration);
            if ((flags & 0x80u) == 0) continue;
            uint id = (uint)declaration.GetType().GetField(""ModId"").GetValue(declaration);
            if (id != lanterns.ModId && id != autoMod.ModId) throw new Exception(""Only declared packages may advertise world content"");
            markedPackages++;
        }
        if (markedPackages != 2) throw new Exception(""World content package marker missing"");
        PropertyInfo anyTypingProp = rtCheck.GetProperty(""AnyModTypingText"", BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo anySuppressMi = rtCheck.GetMethod(""AnyModSuppressingGameplayInput"", BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo safeFrameMi = rtCheck.GetMethod(""SafeFrameCount"", BindingFlags.NonPublic | BindingFlags.Static);
        int curFrame = (int)safeFrameMi.Invoke(null, null);

        bridge.SetInputCapture(CoopModBridge.CaptureTypingText);
        if (!(bool)anyTypingProp.GetValue(null, null))
            throw new Exception(""Expected AnyModTypingText=true while bridge captures typing"");
        if (!(bool)anySuppressMi.Invoke(null, new object[] { curFrame }))
            throw new Exception(""TypingText alone must imply gameplay input suppression"");
        if (bridge.GetExternalUiBlocks() != CoopModBridge.UiBlockNone)
            throw new Exception(""Mod must NOT self-block in GetExternalUiBlocks()"");
        uint otherBlocks = otherBridge.GetExternalUiBlocks();
        if ((otherBlocks & CoopModBridge.UiBlockTypingText) == 0u)
            throw new Exception(""Other mod must observe bridge typing block, got "" + otherBlocks);

        bridge.SetInputCapture(CoopModBridge.CaptureTypingText | CoopModBridge.CaptureSuppressGameplayInput);
        otherBlocks = otherBridge.GetExternalUiBlocks();
        if ((otherBlocks & CoopModBridge.UiBlockTypingText) == 0u ||
            (otherBlocks & CoopModBridge.UiBlockOtherModSuppressingInput) == 0u)
            throw new Exception(""Other mod must observe bridge typing+suppress blocks, got "" + otherBlocks);

        // ConsumedEscape followed by None on the SAME frame preserves same-frame Escape suppression and expires next frame
        bridge.SetInputCapture(CoopModBridge.CaptureConsumedEscape);
        bridge.SetInputCapture(CoopModBridge.CaptureNone);
        if ((bool)anyTypingProp.GetValue(null, null))
            throw new Exception(""Clearing TypingText while consuming Escape must drop AnyModTypingText"");
        if (!(bool)anySuppressMi.Invoke(null, new object[] { curFrame }))
            throw new Exception(""ConsumedEscape must stay active on the same frame even after SetInputCapture(None)"");
        if ((bool)anySuppressMi.Invoke(null, new object[] { curFrame + 1 }))
            throw new Exception(""ConsumedEscape must auto-expire on the next frame"");

        // OnSessionTeardown must clear sticky capture flags and Escape frame
        MethodInfo teardownCheck = rtCheck.GetMethod(""OnSessionTeardown"", BindingFlags.NonPublic | BindingFlags.Static);
        bridge.SetInputCapture(CoopModBridge.CaptureTypingText | CoopModBridge.CaptureSuppressGameplayInput | CoopModBridge.CaptureConsumedEscape);
        teardownCheck.Invoke(null, new object[] { ""smoke-capture-reset"" });
        if ((bool)anyTypingProp.GetValue(null, null) || (bool)anySuppressMi.Invoke(null, new object[] { curFrame }))
            throw new Exception(""OnSessionTeardown must clear mod input capture flags and ConsumedEscapeFrame"");

        // Verify Bridge v3 mod keybind registration, conflict detection, reset, per-mod cap & cleanup
        UnityEngine.KeyCode boundKeyA = UnityEngine.KeyCode.U;
        UnityEngine.KeyCode boundKeyB = UnityEngine.KeyCode.U;
        if (!bridge.RegisterKeybind(""launch"", ""Smoke Launch"", UnityEngine.KeyCode.U, true, () => boundKeyA, k => boundKeyA = k))
            throw new Exception(""Bridge v3 RegisterKeybind launch failed"");
        if (!otherBridge.RegisterKeybind(""clash"", ""Smoke Clash"", UnityEngine.KeyCode.J, true, () => boundKeyB, k => boundKeyB = k))
            throw new Exception(""Bridge v3 RegisterKeybind clash failed"");

        // Updating an existing keybind id in-place must not duplicate
        if (!bridge.RegisterKeybind(""launch"", ""Smoke Launch Updated"", UnityEngine.KeyCode.U, true, () => boundKeyA, k => boundKeyA = k))
            throw new Exception(""Bridge v3 RegisterKeybind in-place update failed"");

        Type kbType = pluginAsm.GetType(""SailwindCoop.Runtime.CoopKeybinds"");
        int modCount = (int)kbType.GetProperty(""ModCount"", BindingFlags.Public | BindingFlags.Static).GetValue(null, null);
        if (modCount != 2) throw new Exception(""Expected ModCount=2 after 2 unique mod keybinds, got "" + modCount);

        string[] kbLabels = new string[2];
        string[] kbConflicts = new string[2];
        kbType.GetMethod(""FillConflicts"", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { kbLabels, kbConflicts });
        if (kbLabels[0] != ""U"" || string.IsNullOrEmpty(kbConflicts[0]) || !kbConflicts[0].Contains(""Smoke Clash""))
            throw new Exception(""Expected cross-mod keybind conflict on U, got label="" + kbLabels[0] + "" conflict="" + kbConflicts[0]);

        // ResetModToDefaults must restore otherBridge's boundKeyB to its default J and clear the conflict
        kbType.GetMethod(""ResetModToDefaults"", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { false });
        if (boundKeyB != UnityEngine.KeyCode.J)
            throw new Exception(""ResetModToDefaults failed to restore boundKeyB to J, got "" + boundKeyB);

        kbType.GetMethod(""FillConflicts"", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { kbLabels, kbConflicts });
        if (!string.IsNullOrEmpty(kbConflicts[0]))
            throw new Exception(""Expected zero conflict after ResetModToDefaults, got "" + kbConflicts[0]);

        int revBefore = (int)kbType.GetProperty(""Revision"", BindingFlags.Public | BindingFlags.Static).GetValue(null, null);
        bridge.NotifyKeybindChanged();
        int revAfter = (int)kbType.GetProperty(""Revision"", BindingFlags.Public | BindingFlags.Static).GetValue(null, null);
        if (revAfter <= revBefore) throw new Exception(""NotifyKeybindChanged must bump CoopKeybinds.Revision"");

        if (!bridge.UnregisterKeybind(""launch"") || !otherBridge.UnregisterKeybind(""clash""))
            throw new Exception(""Bridge v3 UnregisterKeybind cleanup failed"");
        if (bridge.UnregisterKeybind(""launch""))
            throw new Exception(""Double UnregisterKeybind must return false"");
        int modCountAfter = (int)kbType.GetProperty(""ModCount"", BindingFlags.Public | BindingFlags.Static).GetValue(null, null);
        if (modCountAfter != 0) throw new Exception(""Expected ModCount=0 after unregister, got "" + modCountAfter);

        string unknownName;
        if (bridge.TryGetPlayerName(9999u, out unknownName))
            throw new Exception(""TryGetPlayerName must return false for unknown peer, got "" + unknownName);
        if (bridge.GetSessionPeerNetIds().Length != 0)
            throw new Exception(""GetSessionPeerNetIds must be empty after teardown"");

        if (!bridge.SetState(CoopModBridge.ScopeGlobal, 12, new byte[] { 7, 8, 9 }))
            throw new Exception(""Bound offline SetState failed"");
        byte[] got;
        uint rev;
        if (!bridge.TryGetState(CoopModBridge.ScopeGlobal, 12, out got, out rev) ||
            got == null || got.Length != 3 || got[2] != 9 || rev == 0u)
            throw new Exception(""Bound offline TryGetState failed"");

        byte casStatus = 255;
        bridge.SubmitSingleCas(CoopModBridge.ScopeGlobal, 12, new byte[] { 10 }, rev,
            (req, opId, st, revs, err) => { casStatus = st; });
        if (casStatus != CoopModBridge.ReceiptApplied) throw new Exception(""Expected bound offline CAS Applied=0, got "" + casStatus);

        byte conflictStatus = 255;
        bridge.SubmitSingleCas(CoopModBridge.ScopeGlobal, 12, new byte[] { 11 }, rev,
            (req, opId, st, revs, err) => { conflictStatus = st; });
        if (conflictStatus != CoopModBridge.ReceiptConflict) throw new Exception(""Expected stale bound offline CAS Conflict=3, got "" + conflictStatus);

        // Verify bound SetState(null) deletes matching solo behavior, and raw unprefixed bridge packet loopback works!
        if (!bridge.SetState(CoopModBridge.ScopeGlobal, 12, null))
            throw new Exception(""Bound offline delete via SetState(null) failed"");
        if (bridge.TryGetState(CoopModBridge.ScopeGlobal, 12, out got, out rev))
            throw new Exception(""Bound offline TryGetState must return false after SetState(null)"");

        byte[] rawRx = null;
        bridge.RegisterPacketHandler(77, true, (senderNet, msgId, rel, payload) => { rawRx = payload; });
        bridge.SendPacket(CoopModBridge.RouteToBubbleLeader, 77, new byte[] { 0xDE, 0xAD, 0xBE }, reliable: true);
        Type rtType = pluginAsm.GetType(""SailwindCoop.ModApi.ModApiRuntime"");
        if (rtType == null) throw new Exception(""Failed to reflect ModApiRuntime for Tick"");
        rtType.GetMethod(""Tick"", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { 0.016f });
        if (rawRx == null || rawRx.Length != 3 || rawRx[0] != 0xDE || rawRx[1] != 0xAD || rawRx[2] != 0xBE)
            throw new Exception(""Bound bridge raw unprefixed packet loopback mismatch (got len="" + (rawRx != null ? rawRx.Length.ToString() : ""null"") + "")"");

        // Verify ModPayloadWriter.WriteRawBytes + ModPayloadReader.ReadRemainingBytes produce exact unprefixed bytes
        Type wType = pluginAsm.GetType(""SailwindCoop.ModApi.ModPayloadWriter"");
        Type rType = pluginAsm.GetType(""SailwindCoop.ModApi.ModPayloadReader"");
        object pw = Activator.CreateInstance(wType, new object[] { 128 });
        wType.GetMethod(""WriteRawBytes"").Invoke(pw, new object[] { new byte[] { 0x41, 0x42, 0x43 }, 0, 3 });
        byte[] rawWritten = (byte[])wType.GetMethod(""ToArray"").Invoke(pw, null);
        ((IDisposable)pw).Dispose();
        if (rawWritten == null || rawWritten.Length != 3 || rawWritten[0] != 0x41 || rawWritten[2] != 0x43)
            throw new Exception(""ModPayloadWriter.WriteRawBytes prepended unexpected header or mutated bytes"");
        object pr = Activator.CreateInstance(rType, new object[] { rawWritten });
        byte[] rawRead = (byte[])rType.GetMethod(""ReadRemainingBytes"").Invoke(pr, null);
        if (rawRead == null || rawRead.Length != 3 || rawRead[1] != 0x42 || (int)rType.GetProperty(""RemainingBytes"").GetValue(pr, null) != 0)
            throw new Exception(""ModPayloadReader.ReadRemainingBytes mismatch"");

        // Verify CoopModBridge.SetState preserves VisibilityBubbleOnly on Global & Scene scopes (Cycle 2B #3)
        if (!bridge.SetState(CoopModBridge.ScopeGlobal, 501, new byte[] { 1 }, visibility: CoopModBridge.VisibilityBubbleOnly))
            throw new Exception(""Bound SetState Global VisibilityBubbleOnly failed"");
        if (!bridge.SetState(CoopModBridge.ScopeScene, 502, new byte[] { 2 }, sceneKey: ""vis_port"", visibility: CoopModBridge.VisibilityBubbleOnly))
            throw new Exception(""Bound SetState Scene VisibilityBubbleOnly failed"");

        MethodInfo tryGetHandleMi = rtType.GetMethod(""TryGetHandleById"", BindingFlags.NonPublic | BindingFlags.Static);
        object[] thArgs = new object[] { bridge.ModId, null };
        if (tryGetHandleMi == null || !(bool)tryGetHandleMi.Invoke(null, thArgs) || thArgs[1] == null)
            throw new Exception(""Failed to reflect ModHandle via TryGetHandleById"");
        var cacheDict = (IDictionary)thArgs[1].GetType().GetField(""StateCache"").GetValue(thArgs[1]);
        bool sawGlobalVis = false;
        bool sawSceneVis = false;
        foreach (DictionaryEntry de in cacheDict)
        {
            ushort kId = (ushort)de.Key.GetType().GetField(""KeyId"").GetValue(de.Key);
            byte visByte = Convert.ToByte(de.Value.GetType().GetField(""Visibility"").GetValue(de.Value));
            if (kId == 501 && visByte == CoopModBridge.VisibilityBubbleOnly) sawGlobalVis = true;
            if (kId == 502 && visByte == CoopModBridge.VisibilityBubbleOnly) sawSceneVis = true;
        }
        if (!sawGlobalVis || !sawSceneVis)
            throw new Exception(""SetState VisibilityBubbleOnly was not preserved in StateCache for Global/Scene (2B #3)"");
        bridge.SetState(CoopModBridge.ScopeGlobal, 501, null);
        bridge.SetState(CoopModBridge.ScopeScene, 502, null, sceneKey: ""vis_port"");

        // Verify Dedicated WaitingCatchUpAck ordering & 0-entry Failover baseline VesselSimulationAcquired (Cycle 2A #1.1, #1.3)
        var lcBridge = new CoopModBridge(""com.smoke.lifecycle"", ""LifecycleSmoke"", ""1.0.0"");
        VerifyDiscoveryBridge(lcBridge);
        uint[] peersAtStart = null;
        var evLog = new List<string>();
        bool cacheReadyAtStart = false;
        bool? worldAuthorityAtStart = null;
        lcBridge.SessionStarted += delegate(byte topo, uint net, Guid pid, bool isLdr, bool isAuth)
        {
            worldAuthorityAtStart = isAuth;
            peersAtStart = lcBridge.GetBubblePeerNetIds();
            evLog.Add(""SessionStarted"");
            byte[] bVal;
            uint bRev;
            if (lcBridge.TryGetState(CoopModBridge.ScopeGlobal, 88, out bVal, out bRev) && bVal != null && bVal.Length == 1 && bVal[0] == 0x5A)
                cacheReadyAtStart = true;
        };
        lcBridge.SessionEnded += delegate(string rsn) { evLog.Add(""SessionEnded""); };
        lcBridge.VesselSimulationAcquired += delegate(ushort bIdx, Guid vId, byte rsn, double hrs, double secs)
        {
            evLog.Add(""Acq:"" + bIdx + "":"" + rsn + "":"" + hrs.ToString(""0.##"", CultureInfo.InvariantCulture));
        };
        lcBridge.StateChanged += delegate(byte sc, ushort kId, ushort bIdx, Guid vId, uint iId, Guid pId, string sKey, uint r, bool del, bool fromPlg, bool isBase, byte[] val)
        {
            evLog.Add(""State:"" + kId);
        };

        MethodInfo tickMi = rtType.GetMethod(""Tick"", BindingFlags.Public | BindingFlags.Static);
        MethodInfo ackMi = rtType.GetMethod(""OnDedicatedHandshakeAck"", BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo assignMi = rtType.GetMethod(""OnDedicatedBubbleAssign"", BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo catchUpMi = rtType.GetMethod(""OnDedicatedCatchUpComplete"", BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo baseMi = rtType.GetMethod(""OnModStateBaseline"", BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo teardownMi = rtType.GetMethod(""OnSessionTeardown"", BindingFlags.NonPublic | BindingFlags.Static);

        Type assignType = pluginAsm.GetType(""SailwindCoop.Net.BubbleAssignMsg"");
        Type baseType = pluginAsm.GetType(""SailwindCoop.Net.ModStateBaselineMsg"");
        Type entryType = pluginAsm.GetType(""SailwindCoop.Net.ModStateDeltaEntry"");
        Type reasonEnum = pluginAsm.GetType(""SailwindCoop.Net.ModBaselineReason"");
        Type scopeEnum = pluginAsm.GetType(""SailwindCoop.Net.ModStateScope"");

        Guid smokePid = Guid.NewGuid();
        MethodInfo topologyMi = rtType.GetMethod(""WorldServerTopology"", BindingFlags.NonPublic | BindingFlags.Static);
        Type clientState = pluginAsm.GetType(""SailwindCoop.Runtime.DedicatedClientState"");
        Func<string, bool, byte> topologyFor = (state, hosting) =>
            Convert.ToByte(topologyMi.Invoke(null, new object[] { Enum.Parse(clientState, state), hosting }));
        if (lcBridge.AcquireVesselLink(3, 7, ""offline"") != 0u)
            throw new Exception(""Solo must not carry a vessel link into the next network world"");
        ackMi.Invoke(null, new object[] { null, 5u, smokePid });

        if (topologyFor(""Playing"", false) != CoopModBridge.TopologyOffline ||
            topologyFor(""Playing"", true) != CoopModBridge.TopologyOffline ||
            lcBridge.AcquireVesselLink(3, 7, ""bootstrap"") != 0u)
            throw new Exception(""Provisional Playing during scoped replay must not start a Mod API session"");
        if (lcBridge.IsWorldAuthority() || lcBridge.SimulatesBoat(3) || lcBridge.CanControlItem(55u))
            throw new Exception(""A pending WorldServer client must not inherit Solo authority"");
        if (lcBridge.GetSessionCapabilities().Status != ""Pending"" || lcBridge.GetSessionCapabilities().IsReady)
            throw new Exception(""HelloAck alone must never enable gameplay"");
        object assignJoin = Activator.CreateInstance(assignType);
        assignType.GetField(""LeaderNetId"").SetValue(assignJoin, 5u);
        assignType.GetField(""SimulatedBoatIndices"").SetValue(assignJoin, new ushort[] { 3 });
        assignMi.Invoke(null, new object[] { assignJoin, 5u });
        MethodInfo bubbleState = rtType.GetMethod(""OnDedicatedBubbleStateChanged"", BindingFlags.NonPublic | BindingFlags.Static);
        bubbleState.Invoke(null, new object[] { 8u, 3u, 5u, true, new uint[] { 9, 0, 5, 1, 7, 9 }, 5u, ""join"" });
        Guid resolvedPlayer;
        if (lcBridge.GetBubblePeerNetIds().Length != 0 || lcBridge.TryGetPlayerId(5, out resolvedPlayer))
            throw new Exception(""Discovery must wait for catch-up"");

        object entryJoin = Activator.CreateInstance(entryType);
        entryType.GetField(""ModId"").SetValue(entryJoin, lcBridge.ModId);
        entryType.GetField(""Scope"").SetValue(entryJoin, Enum.ToObject(scopeEnum, (byte)0));
        entryType.GetField(""KeyId"").SetValue(entryJoin, (ushort)10);
        entryType.GetField(""Revision"").SetValue(entryJoin, 1u);
        entryType.GetField(""Value"").SetValue(entryJoin, new byte[] { 0x42 });
        Array joinEntries = Array.CreateInstance(entryType, 1);
        joinEntries.SetValue(entryJoin, 0);

        object baseJoin = Activator.CreateInstance(baseType);
        baseType.GetField(""BaselineId"").SetValue(baseJoin, 1u);
        baseType.GetField(""BatchIndex"").SetValue(baseJoin, 0u);
        baseType.GetField(""BatchCount"").SetValue(baseJoin, 1u);
        baseType.GetField(""Reason"").SetValue(baseJoin, Enum.ToObject(reasonEnum, (byte)0));
        baseType.GetField(""ElapsedGameHours"").SetValue(baseJoin, 4.25);
        baseType.GetField(""Entries"").SetValue(baseJoin, joinEntries);
        baseMi.Invoke(null, new object[] { baseJoin });

        // Offline topology also covers the interval after the server baseline but before Playing.
        // A local write here would survive catch-up and shadow the server's state.
        int pendingPackets = 0;
        foreach (bool reliable in new[] { true, false })
        {
            lcBridge.RegisterPacketHandler(78, reliable, (senderNet, msgId, rel, payload) => { pendingPackets++; });
            lcBridge.SendPacket(CoopModBridge.RouteToBubbleLeader, 78, new byte[] { 1 }, reliable: reliable);
        }
        bool pendingWrite = lcBridge.SetState(CoopModBridge.ScopeGlobal, 10, new byte[] { 0x99 });
        int pendingReceipts = 0;
        byte pendingStatus = 255;
        Guid pendingId = Guid.Empty;
        Guid submitted = lcBridge.SubmitSingleCas(CoopModBridge.ScopeGlobal, 11, new byte[] { 0x99 }, 0u,
            (req, opId, st, revs, err) => { pendingReceipts++; pendingId = req; pendingStatus = st; });
        if (pendingWrite || pendingReceipts != 1 || submitted == Guid.Empty || pendingId != submitted ||
            pendingStatus != CoopModBridge.ReceiptRejected ||
            !lcBridge.TryGetState(CoopModBridge.ScopeGlobal, 10, out got, out rev) || rev != 1u || got[0] != 0x42 ||
            lcBridge.TryGetState(CoopModBridge.ScopeGlobal, 11, out got, out rev))
            throw new Exception(""Pending WorldServer writes must reject and preserve the server baseline"");

        catchUpMi.Invoke(null, new object[] { ""w1"", 5u, smokePid, null });
        tickMi.Invoke(null, new object[] { 0.016f });
        if (pendingPackets != 0 || pendingReceipts != 1)
            throw new Exception(""Catch-up must not replay pending Solo loopback or repeat a rejection"");
        if (peersAtStart == null || peersAtStart.Length != 2 || peersAtStart[0] != 7 || peersAtStart[1] != 9 ||
            !lcBridge.TryGetPlayerId(5, out resolvedPlayer) || resolvedPlayer != smokePid ||
            lcBridge.TryGetPlayerId(7, out resolvedPlayer) || resolvedPlayer != Guid.Empty)
            throw new Exception(""SessionStarted must see the current bubble without inventing unknown identities"");
        peersAtStart[0] = 123;
        if (lcBridge.GetBubblePeerNetIds()[0] != 7)
            throw new Exception(""Mod mutated a live roster"");
        if (topologyFor(""Playing"", false) != CoopModBridge.TopologyDedicated ||
            topologyFor(""Playing"", true) != CoopModBridge.TopologyEmbeddedBubble ||
            topologyFor(""WaitingLiveGrant"", false) != CoopModBridge.TopologyOffline)
            throw new Exception(""Only a committed Playing session may expose a WorldServer topology"");
        if (worldAuthorityAtStart != false || lcBridge.IsWorldAuthority())
            throw new Exception(""SessionStarted and the live bridge must agree that WorldServer owns the world"");
        if (evLog.Count != 3 || evLog[0] != ""SessionStarted"" || evLog[1] != ""Acq:3:0:4.25"" || evLog[2] != ""State:10"")
            throw new Exception(""Dedicated WaitingCatchUpAck ordering mismatch: "" + string.Join("","", evLog.ToArray()));

        object assignFailover = Activator.CreateInstance(assignType);
        assignType.GetField(""LeaderNetId"").SetValue(assignFailover, 5u);
        assignType.GetField(""SimulatedBoatIndices"").SetValue(assignFailover, new ushort[] { 3, 7 });
        assignMi.Invoke(null, new object[] { assignFailover, 5u });

        object baseFailover = Activator.CreateInstance(baseType);
        baseType.GetField(""BaselineId"").SetValue(baseFailover, 2u);
        baseType.GetField(""BatchIndex"").SetValue(baseFailover, 0u);
        baseType.GetField(""BatchCount"").SetValue(baseFailover, 1u);
        baseType.GetField(""Reason"").SetValue(baseFailover, Enum.ToObject(reasonEnum, (byte)2));
        baseType.GetField(""ElapsedGameHours"").SetValue(baseFailover, 6.5);
        baseType.GetField(""Entries"").SetValue(baseFailover, Array.CreateInstance(entryType, 0));
        baseMi.Invoke(null, new object[] { baseFailover });
        tickMi.Invoke(null, new object[] { 0.016f });
        if (evLog.Count != 4 || evLog[3] != ""Acq:7:2:6.5"")
            throw new Exception(""Empty Failover baseline did not flush single VesselSimulationAcquired: "" + string.Join("","", evLog.ToArray()));

        teardownMi.Invoke(null, new object[] { ""smoke-ded"" });
        if (lcBridge.GetBubblePeerNetIds().Length != 0 || lcBridge.TryGetPlayerId(5, out resolvedPlayer))
            throw new Exception(""Discovery retained the previous session"");
        if (topologyFor(""Playing"", false) != CoopModBridge.TopologyOffline || pendingReceipts != 1)
            throw new Exception(""Teardown must revoke Mod API readiness without repeating a rejected transaction"");
        if (evLog.Count != 5 || evLog[4] != ""SessionEnded"")
            throw new Exception(""OnSessionTeardown did not emit SessionEnded"");

        // Scoped authority: a provisional local leader/roster must never publish a vessel acquisition.
        evLog.Clear();
        ackMi.Invoke(null, new object[] { null, 5u, smokePid });
        Type authorityType = pluginAsm.GetType(""SailwindCoop.Sync.CoopSessionContext"");
        Type leaseType = pluginAsm.GetType(""SailwindCoop.Sync.LocalScopedVesselLease"");
        object scopedAuthority = Activator.CreateInstance(authorityType);
        MethodInfo setRoute = authorityType.GetMethod(""ApplyBubbleAssign"");
        MethodInfo configure = authorityType.GetMethod(""ConfigureScopedLeases"", BindingFlags.NonPublic | BindingFlags.Instance);
        MethodInfo activate = authorityType.GetMethod(""RecordActivatedScopedLease"", BindingFlags.NonPublic | BindingFlags.Instance);
        MethodInfo announce = rtType.GetMethod(""OnDedicatedScopedVesselActivated"", BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo refresh = rtType.GetMethod(""PruneDedicatedScopedVesselEvents"", BindingFlags.NonPublic | BindingFlags.Static);
        object assignReason = Enum.ToObject(pluginAsm.GetType(""SailwindCoop.Net.BubbleAssignReason""), (byte)5);
        setRoute.Invoke(scopedAuthority, new object[] { 70u, 3u, 5u, 5u, new ushort[] { 13 }, new ushort[0], true });
        configure.Invoke(scopedAuthority, new object[] { true, new ushort[] { 13 } });
        refresh.Invoke(null, new object[] { assignReason });
        Guid scopedVesselId = Guid.NewGuid(), publishedVesselId = Guid.Empty;
        lcBridge.VesselSimulationAcquired += delegate(ushort idx, Guid id, byte reason, double hours, double seconds)
        {
            if (idx == 13) publishedVesselId = id;
        };
        rtType.GetMethod(""OnDedicatedVesselRegistered"", BindingFlags.NonPublic | BindingFlags.Static)
            .Invoke(null, new object[] { (ushort)13, Guid.NewGuid(), 13 });
        object scopedLease = Activator.CreateInstance(leaseType, BindingFlags.NonPublic | BindingFlags.Instance,
            null, new object[] { scopedVesselId, (ushort)13, 1u, 70u, 3u, 6u }, CultureInfo.InvariantCulture);
        announce.Invoke(null, new object[] { scopedAuthority, scopedLease });
        catchUpMi.Invoke(null, new object[] { ""w1"", 5u, smokePid, null });
        announce.Invoke(null, new object[] { scopedAuthority, scopedLease });
        tickMi.Invoke(null, new object[] { 0.016f });
        if (evLog.Count != 1 || evLog[0] != ""SessionStarted"")
            throw new Exception(""Pending scoped hull announced public simulation authority: "" + string.Join("","", evLog.ToArray()));

        activate.Invoke(scopedAuthority, new object[] { scopedLease });
        announce.Invoke(null, new object[] { scopedAuthority, scopedLease });
        announce.Invoke(null, new object[] { scopedAuthority, scopedLease });
        object scopedBaseline = Activator.CreateInstance(baseType);
        baseType.GetField(""BaselineId"").SetValue(scopedBaseline, 5u);
        baseType.GetField(""BatchIndex"").SetValue(scopedBaseline, 0u);
        baseType.GetField(""BatchCount"").SetValue(scopedBaseline, 1u);
        baseType.GetField(""Reason"").SetValue(scopedBaseline, Enum.ToObject(reasonEnum, (byte)2));
        baseType.GetField(""Entries"").SetValue(scopedBaseline, Array.CreateInstance(entryType, 0));
        baseMi.Invoke(null, new object[] { scopedBaseline });
        tickMi.Invoke(null, new object[] { 0.016f });
        if (evLog.Count != 2 || !evLog[1].StartsWith(""Acq:13:"") || publishedVesselId != scopedVesselId)
            throw new Exception(""Current locally activated scoped grant must publish acquisition once: "" + string.Join("","", evLog.ToArray()));

        setRoute.Invoke(scopedAuthority, new object[] { 70u, 4u, 5u, 5u, new ushort[] { 13 }, new ushort[0], true });
        configure.Invoke(scopedAuthority, new object[] { true, new ushort[0] });
        refresh.Invoke(null, new object[] { assignReason });
        activate.Invoke(scopedAuthority, new object[] { scopedLease });
        announce.Invoke(null, new object[] { scopedAuthority, scopedLease });
        tickMi.Invoke(null, new object[] { 0.016f });
        if (evLog.Count != 2)
            throw new Exception(""Earlier scoped grant published after a new epoch: "" + string.Join("","", evLog.ToArray()));
        // A refit may change layout before the next BubbleAssign.
        Type bookType = pluginAsm.GetType(""SailwindCoop.Net.BoatGenerationBook"");
        object generationBook = bookType.GetField(""Session"").GetValue(null);
        MethodInfo setGeneration = bookType.GetMethod(""Set"");
        object nextLease = Activator.CreateInstance(leaseType, BindingFlags.NonPublic | BindingFlags.Instance,
            null, new object[] { scopedVesselId, (ushort)13, 1u, 70u, 4u, 7u }, CultureInfo.InvariantCulture);
        activate.Invoke(scopedAuthority, new object[] { nextLease });
        announce.Invoke(null, new object[] { scopedAuthority, nextLease });
        baseType.GetField(""BaselineId"").SetValue(scopedBaseline, 6u);
        baseMi.Invoke(null, new object[] { scopedBaseline });
        setGeneration.Invoke(generationBook, new object[] { (ushort)13, 2u });
        tickMi.Invoke(null, new object[] { 0.016f });
        if (evLog.Count != 2)
            throw new Exception(""Refit generation must invalidate an old queued simulation event"");
        setGeneration.Invoke(generationBook, new object[] { (ushort)13, 1u });
        teardownMi.Invoke(null, new object[] { ""smoke-scoped"" });

        // Verify OnDedicatedCatchUpComplete merges WorldJoin elapsed time with VesselHandover override in WaitingCatchUp (Iteration 3)
        evLog.Clear();
        ackMi.Invoke(null, new object[] { null, 5u, smokePid });
        object assignMerge = Activator.CreateInstance(assignType);
        assignType.GetField(""LeaderNetId"").SetValue(assignMerge, 5u);
        assignType.GetField(""SimulatedBoatIndices"").SetValue(assignMerge, new ushort[] { 3 });
        assignMi.Invoke(null, new object[] { assignMerge, 5u });

        object baseMergeJoin = Activator.CreateInstance(baseType);
        baseType.GetField(""BaselineId"").SetValue(baseMergeJoin, 10u);
        baseType.GetField(""BatchIndex"").SetValue(baseMergeJoin, 0u);
        baseType.GetField(""BatchCount"").SetValue(baseMergeJoin, 1u);
        baseType.GetField(""Reason"").SetValue(baseMergeJoin, Enum.ToObject(reasonEnum, (byte)0));
        baseType.GetField(""ElapsedGameHours"").SetValue(baseMergeJoin, 12.5);
        baseType.GetField(""Entries"").SetValue(baseMergeJoin, Array.CreateInstance(entryType, 0));
        baseMi.Invoke(null, new object[] { baseMergeJoin });

        object baseMergeHandover = Activator.CreateInstance(baseType);
        baseType.GetField(""BaselineId"").SetValue(baseMergeHandover, 11u);
        baseType.GetField(""BatchIndex"").SetValue(baseMergeHandover, 0u);
        baseType.GetField(""BatchCount"").SetValue(baseMergeHandover, 1u);
        baseType.GetField(""Reason"").SetValue(baseMergeHandover, Enum.ToObject(reasonEnum, (byte)2));
        baseType.GetField(""ElapsedGameHours"").SetValue(baseMergeHandover, 0.0);
        baseType.GetField(""Entries"").SetValue(baseMergeHandover, Array.CreateInstance(entryType, 0));
        baseMi.Invoke(null, new object[] { baseMergeHandover });

        catchUpMi.Invoke(null, new object[] { ""w1"", 5u, smokePid, null });
        tickMi.Invoke(null, new object[] { 0.016f });
        if (evLog.Count != 2 || evLog[0] != ""SessionStarted"" || evLog[1] != ""Acq:3:2:12.5"")
            throw new Exception(""OnDedicatedCatchUpComplete must preserve Reason=2 and WorldJoin ElapsedGameHours=12.5: "" + string.Join("","", evLog.ToArray()));
        teardownMi.Invoke(null, new object[] { ""smoke-merge"" });

        // The state of the world is in the cache before a mod hears SessionStarted.
        evLog.Clear();
        cacheReadyAtStart = false;
        ackMi.Invoke(null, new object[] { null, 5u, smokePid });
        object startEntry = Activator.CreateInstance(entryType);
        entryType.GetField(""ModId"").SetValue(startEntry, lcBridge.ModId);
        entryType.GetField(""Scope"").SetValue(startEntry, Enum.ToObject(scopeEnum, (byte)0));
        entryType.GetField(""KeyId"").SetValue(startEntry, (ushort)88);
        entryType.GetField(""Revision"").SetValue(startEntry, 2u);
        entryType.GetField(""Value"").SetValue(startEntry, new byte[] { 0x5A });
        Array startEntries = Array.CreateInstance(entryType, 1);
        startEntries.SetValue(startEntry, 0);
        object startBaseline = Activator.CreateInstance(baseType);
        baseType.GetField(""BaselineId"").SetValue(startBaseline, 3u);
        baseType.GetField(""BatchIndex"").SetValue(startBaseline, 0u);
        baseType.GetField(""BatchCount"").SetValue(startBaseline, 1u);
        baseType.GetField(""Reason"").SetValue(startBaseline, Enum.ToObject(reasonEnum, (byte)0));
        baseType.GetField(""Entries"").SetValue(startBaseline, startEntries);
        baseMi.Invoke(null, new object[] { startBaseline });
        catchUpMi.Invoke(null, new object[] { ""w1"", 5u, smokePid, null });
        tickMi.Invoke(null, new object[] { 0.016f });
        if (!cacheReadyAtStart || evLog.Count != 2 || evLog[0] != ""SessionStarted"" || evLog[1] != ""State:88"")
            throw new Exception(""WorldJoin baseline must populate StateCache before SessionStarted (ready="" + cacheReadyAtStart + "", ev="" + string.Join("","", evLog.ToArray()) + "")"");
        teardownMi.Invoke(null, new object[] { ""smoke-join"" });

        // Verify client-side ModApi decoding of SystemServerEndpointsModId (0x53574550u, keyId=1) into HasServerEndpoint / ServerEndpointSchemaVersion
        Type apiType = pluginAsm.GetType(""SailwindCoop.ModApi.CoopModApi"");
        MethodInfo tryGetMi = apiType.GetMethod(""TryGetModHandle"", BindingFlags.Public | BindingFlags.Static);
        object[] getArgs = new object[] { ""com.smoke.lifecycle"", null };
        if (!(bool)tryGetMi.Invoke(null, getArgs) || getArgs[1] == null)
            throw new Exception(""TryGetModHandle failed for com.smoke.lifecycle"");
        object lcHandle = getArgs[1];
        PropertyInfo hasEpProp = lcHandle.GetType().GetProperty(""HasServerEndpoint"");
        PropertyInfo epSchemaProp = lcHandle.GetType().GetProperty(""ServerEndpointSchemaVersion"");
        if ((bool)hasEpProp.GetValue(lcHandle, null))
            throw new Exception(""HasServerEndpoint must be false before advertisement"");

        byte[] advPayload;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write((byte)1);
            bw.Write((ushort)1);
            bw.Write(lcBridge.ModId);
            bw.Write((ushort)1);
            advPayload = ms.ToArray();
        }
        object epEntry = Activator.CreateInstance(entryType);
        entryType.GetField(""ModId"").SetValue(epEntry, 0x53574550u);
        entryType.GetField(""Scope"").SetValue(epEntry, Enum.ToObject(scopeEnum, (byte)0));
        entryType.GetField(""KeyId"").SetValue(epEntry, (ushort)1);
        entryType.GetField(""Revision"").SetValue(epEntry, 1u);
        entryType.GetField(""Value"").SetValue(epEntry, advPayload);
        Array epEntries = Array.CreateInstance(entryType, 1);
        epEntries.SetValue(epEntry, 0);
        object epBase = Activator.CreateInstance(baseType);
        baseType.GetField(""BaselineId"").SetValue(epBase, 9u);
        baseType.GetField(""BatchIndex"").SetValue(epBase, 0u);
        baseType.GetField(""BatchCount"").SetValue(epBase, 1u);
        baseType.GetField(""Reason"").SetValue(epBase, Enum.ToObject(reasonEnum, (byte)0));
        baseType.GetField(""Entries"").SetValue(epBase, epEntries);
        baseMi.Invoke(null, new object[] { epBase });
        if (!(bool)hasEpProp.GetValue(lcHandle, null) || (ushort)epSchemaProp.GetValue(lcHandle, null) != 1)
            throw new Exception(""HasServerEndpoint/ServerEndpointSchemaVersion not populated from SystemServerEndpoints advertisement"");

        // Server-only docks are delivered to clients without installing the port plugin.
        using (var buffer = new MemoryStream())
        using (var writer = new BinaryWriter(buffer))
        {
            writer.Write(12365f); writer.Write(-0.5f); writer.Write(-6790f);
            writer.Write(""mod_b1""); writer.Write(""mod_b2"");
            entryType.GetField(""KeyId"").SetValue(epEntry, (ushort)2);
            entryType.GetField(""Value"").SetValue(epEntry, buffer.ToArray());
        }
        baseType.GetField(""BaselineId"").SetValue(epBase, 11u);
        baseMi.Invoke(null, new object[] { epBase });
        MethodInfo resolveDock = rtType.GetMethod(""TryIdentifyServerBerth"", BindingFlags.NonPublic | BindingFlags.Static);
        object[] dockArgs = { Activator.CreateInstance(resolveDock.GetParameters()[0].ParameterType, new object[] { 12365f, -0.5f, -6790f }), null };
        if (!(bool)resolveDock.Invoke(null, dockArgs) ||
            (string)dockArgs[1].GetType().GetField(""FirstBollard"").GetValue(dockArgs[1]) != ""mod_b1"")
            throw new Exception(""Missing custom mooring on client"");

        // Verify live advertisement update (plugin torn down -> count=0) clears HasServerEndpoint mid-session
        byte[] emptyAdvPayload = new byte[] { 1, 0, 0 };
        object epEmptyEntry = Activator.CreateInstance(entryType);
        entryType.GetField(""ModId"").SetValue(epEmptyEntry, 0x53574550u);
        entryType.GetField(""Scope"").SetValue(epEmptyEntry, Enum.ToObject(scopeEnum, (byte)0));
        entryType.GetField(""KeyId"").SetValue(epEmptyEntry, (ushort)1);
        entryType.GetField(""Revision"").SetValue(epEmptyEntry, 2u);
        entryType.GetField(""Value"").SetValue(epEmptyEntry, emptyAdvPayload);
        Array epEmptyEntries = Array.CreateInstance(entryType, 1);
        epEmptyEntries.SetValue(epEmptyEntry, 0);
        object epEmptyBase = Activator.CreateInstance(baseType);
        baseType.GetField(""BaselineId"").SetValue(epEmptyBase, 10u);
        baseType.GetField(""BatchIndex"").SetValue(epEmptyBase, 0u);
        baseType.GetField(""BatchCount"").SetValue(epEmptyBase, 1u);
        baseType.GetField(""Reason"").SetValue(epEmptyBase, Enum.ToObject(reasonEnum, (byte)0));
        baseType.GetField(""Entries"").SetValue(epEmptyBase, epEmptyEntries);
        baseMi.Invoke(null, new object[] { epEmptyBase });
        if ((bool)hasEpProp.GetValue(lcHandle, null) || (ushort)epSchemaProp.GetValue(lcHandle, null) != 0)
            throw new Exception(""Live empty SystemServerEndpoints advertisement must clear HasServerEndpoint mid-session"");

        teardownMi.Invoke(null, new object[] { ""smoke-ep"" });
        if ((bool)resolveDock.Invoke(null, dockArgs))
            throw new Exception(""Custom berths leaked to the next session"");
        if ((bool)hasEpProp.GetValue(lcHandle, null))
            throw new Exception(""HasServerEndpoint must clear on session teardown"");

        // Verify NetworkLateTick event wires through CoopModBridge ABI 4
        int lateTicks = 0;
        lcBridge.NetworkLateTick += delegate(float dt) { if (dt > 0f) lateTicks++; };
        MethodInfo lateTickMi = rtType.GetMethod(""LateTick"", BindingFlags.Public | BindingFlags.Static);
        if (lateTickMi == null) throw new Exception(""Missing ModApiRuntime.LateTick"");
        lateTickMi.Invoke(null, new object[] { 0.016f });
        if (lateTicks != 1) throw new Exception(""CoopModBridge.NetworkLateTick did not fire on LateTick (got "" + lateTicks + "")"");

        // Verify WorldContent v2 single-item (boxPrefab == unitPrefab) declares cleanly via DeclareWorldContentAuto
        CoopModBridge wc2Bridge = new CoopModBridge(""com.smoke.wc2client"", ""WC2 Client"", ""1.0.0"", 1, CoopModBridge.PolicyWorldCritical, 0x12345678u);
        uint wc2Fp;
        if (!wc2Bridge.DeclareWorldContentAuto(new[] { ""brass-sextant"" }, new[] { 25201 }, new[] { 25201 }, new[] { 1 }, out wc2Fp) || wc2Fp == 0u)
            throw new Exception(""DeclareWorldContentAuto must support WorldContent v2 single items (boxPrefab == unitPrefab)"");

        // M7 §7.2.1: Verify saved-key SubmitMultiCasWithKey, QueryTransactionStatus, uncertain blocking, and Solo idempotency/conflict.
        if (!CoopModBridge.HasSavedKeyTransactions)
            throw new Exception(""Expected HasSavedKeyTransactions=true with SailwindCoop loaded"");
        CoopModBridge m7Bridge = new CoopModBridge(""com.smoke.m7savedkey"", ""M7 SavedKey"", ""1.0.0"", 1, CoopModBridge.PolicySessionSymmetric, 0u);
        CoopModBridge m7PeerMod = new CoopModBridge(""com.smoke.m7othermod"", ""M7 OtherMod"", ""1.0.0"", 1, CoopModBridge.PolicySessionSymmetric, 0u);
        Guid savedKey = Guid.NewGuid();
        byte m7Status = 255;
        ulong m7OpId = 0UL;
        uint[] m7Revs = null;
        // 1. Solo mode: first SubmitMultiCasWithKey applies (including multi-op same-key CAS staging!).
        Guid returnedId = m7Bridge.SubmitMultiCasWithKey(
            savedKey,
            new byte[] { CoopModBridge.ScopeGlobal, CoopModBridge.ScopeGlobal },
            new ushort[] { 701, 701 },
            new byte[][] { new byte[] { 0x41 }, new byte[] { 0x42 } },
            new uint[] { 0u, 1u },
            new bool[] { false, true },
            delegate(Guid req, ulong op, byte st, uint[] revs, string err) { m7Status = st; m7OpId = op; m7Revs = revs; });
        if (returnedId != savedKey || m7Status != CoopModBridge.ReceiptApplied || m7OpId == 0UL || m7Revs == null || m7Revs.Length != 2)
            throw new Exception(""Solo SubmitMultiCasWithKey multi-op same-key CAS apply failed (status="" + m7Status + "")"");
        uint origRev0 = m7Revs[0];
        m7Revs[0] = 77777u; // Must not mutate cached SoloSavedReceipts

        // 2. Solo mode: same key + same params -> DuplicateCached with exact OperationId and unmutated Revisions.
        m7Status = 255; ulong m7DupOp = 0UL; uint[] m7DupRevs = null;
        m7Bridge.SubmitMultiCasWithKey(
            savedKey,
            new byte[] { CoopModBridge.ScopeGlobal, CoopModBridge.ScopeGlobal },
            new ushort[] { 701, 701 },
            new byte[][] { new byte[] { 0x41 }, new byte[] { 0x42 } },
            new uint[] { 0u, 1u },
            new bool[] { false, true },
            delegate(Guid req, ulong op, byte st, uint[] revs, string err) { m7Status = st; m7DupOp = op; m7DupRevs = revs; });
        if (m7Status != CoopModBridge.ReceiptDuplicateCached || m7DupOp != m7OpId || m7DupRevs == null || m7DupRevs[0] != origRev0)
            throw new Exception(""Solo SubmitMultiCasWithKey replay must return cloned DuplicateCached (status="" + m7Status + "")"");

        // 3. Solo mode: same key + different params -> Conflict.
        m7Status = 255;
        m7Bridge.SubmitMultiCasWithKey(
            savedKey,
            new byte[] { CoopModBridge.ScopeGlobal, CoopModBridge.ScopeGlobal },
            new ushort[] { 701, 701 },
            new byte[][] { new byte[] { 0x99 }, new byte[] { 0x42 } },
            new uint[] { 0u, 1u },
            new bool[] { false, true },
            delegate(Guid req, ulong op, byte st, uint[] revs, string err) { m7Status = st; });
        if (m7Status != CoopModBridge.ReceiptConflict)
            throw new Exception(""Solo SubmitMultiCasWithKey parameter mismatch must return Conflict (status="" + m7Status + "")"");

        // 3b. Solo mode: CAS conflict returns current revisions (non-empty) and invalid scope byte fails closed with Rejected.
        m7Status = 255; uint[] m7ConflictRevs = null;
        m7Bridge.SubmitMultiCasWithKey(
            Guid.NewGuid(),
            new byte[] { CoopModBridge.ScopeGlobal },
            new ushort[] { 701 },
            new byte[][] { new byte[] { 0x55 } },
            new uint[] { 999u },
            new bool[] { true },
            delegate(Guid req, ulong op, byte st, uint[] revs, string err) { m7Status = st; m7ConflictRevs = revs; });
        if (m7Status != CoopModBridge.ReceiptConflict || m7ConflictRevs == null || m7ConflictRevs.Length != 1 || m7ConflictRevs[0] != m7Revs[1])
            throw new Exception(""Solo CAS conflict must return current revisions (status="" + m7Status + "")"");

        m7Status = 255;
        Guid badScopeRes = m7Bridge.SubmitMultiCasWithKey(
            Guid.NewGuid(),
            new byte[] { 99 },
            new ushort[] { 701 },
            new byte[][] { new byte[] { 0x11 } },
            new uint[] { 0u },
            new bool[] { false },
            delegate(Guid req, ulong op, byte st, uint[] revs, string err) { m7Status = st; });
        if (badScopeRes != Guid.Empty || m7Status != CoopModBridge.ReceiptRejected)
            throw new Exception(""Invalid scope byte must fail closed with Rejected (status="" + m7Status + "")"");

        // 4. Solo mode: QueryTransactionStatus recovers saved key and returns UnknownOrArchived for missing key.
        m7Status = 255; m7DupOp = 0UL;
        if (!m7Bridge.QueryTransactionStatus(savedKey, delegate(Guid req, ulong op, byte st, uint[] revs, string err) { m7Status = st; m7DupOp = op; }) ||
            m7Status != CoopModBridge.ReceiptDuplicateCached || m7DupOp != m7OpId)
            throw new Exception(""Solo QueryTransactionStatus did not recover applied saved key (status="" + m7Status + "")"");
        m7Status = 255;
        if (!m7Bridge.QueryTransactionStatus(Guid.NewGuid(), delegate(Guid req, ulong op, byte st, uint[] revs, string err) { m7Status = st; }) ||
            m7Status != CoopModBridge.ReceiptUnknownOrArchived)
            throw new Exception(""Solo QueryTransactionStatus missing key must return UnknownOrArchived (status="" + m7Status + "")"");

        // 4b. OnSessionTeardown clears SoloSavedReceipts so stale ghost receipts cannot survive across StateCache clear (P0-4).
        teardownMi.Invoke(null, new object[] { ""smoke-solo-clear"" });
        m7Status = 255;
        if (!m7Bridge.QueryTransactionStatus(savedKey, delegate(Guid req, ulong op, byte st, uint[] revs, string err) { m7Status = st; }) ||
            m7Status != CoopModBridge.ReceiptUnknownOrArchived)
            throw new Exception(""OnSessionTeardown must clear SoloSavedReceipts (status="" + m7Status + "")"");

        // 5. Network uncertain fencing, per-mod PendingTransactions isolation, OnOperationReceipt handling, WorldId scoping, and LRU eviction.
        // Assert every reflected runtime member is non-null so this test can NEVER silently skip!
        FieldInfo pendingTxField = rtType.GetField(""PendingTransactions"", BindingFlags.NonPublic | BindingFlags.Static);
        FieldInfo handlesByIdField = rtType.GetField(""HandlesById"", BindingFlags.NonPublic | BindingFlags.Static);
        Type pendingEntryType = rtType.GetNestedType(""PendingTxEntry"", BindingFlags.NonPublic);
        MethodInfo onOpReceiptMi = rtType.GetMethod(""OnOperationReceipt"", BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo markUncertainMi = rtType.GetMethod(""MarkUncertainSavedKeyLocked"", BindingFlags.NonPublic | BindingFlags.Static);
        Type opReceiptType = pluginAsm.GetType(""SailwindCoop.Net.OperationReceiptMsg"");
        if (pendingTxField == null || handlesByIdField == null || pendingEntryType == null ||
            onOpReceiptMi == null || markUncertainMi == null || opReceiptType == null)
            throw new Exception(""Missing ModApiRuntime reflection seams for Wave 3 network fencing test"");

        object pendingTxObj = pendingTxField.GetValue(null);
        IDictionary handlesDict = (IDictionary)handlesByIdField.GetValue(null);
        object m7HandleObj = handlesDict[m7Bridge.ModId];
        object m7PeerHandleObj = handlesDict[m7PeerMod.ModId];
        if (m7HandleObj == null || m7PeerHandleObj == null)
            throw new Exception(""Failed to resolve ModHandle instances for Wave 3 test"");

        MethodInfo pendingContainsMi = pendingTxObj.GetType().GetMethod(""Contains"", new Type[] { typeof(uint), typeof(Guid) });
        MethodInfo pendingRegisterMi = pendingTxObj.GetType().GetMethod(""Register"", new Type[] { typeof(uint), typeof(Guid), pendingEntryType, typeof(float) });
        if (pendingContainsMi == null || pendingRegisterMi == null)
            throw new Exception(""Missing per-mod PendingModTransactions<T> overloads"");

        Type txResType = pluginAsm.GetType(""SailwindCoop.ModApi.ModTransactionResult"");
        Type txCbType = typeof(Action<>).MakeGenericType(txResType);

        // Start dedicated session on world-A
        ackMi.Invoke(null, new object[] { null, 5u, smokePid });
        catchUpMi.Invoke(null, new object[] { ""world-A"", 5u, smokePid, null });
        tickMi.Invoke(null, new object[] { 0.016f });

        // 5a. Per-mod PendingTransactions isolation: Mod A and Mod B sharing a Guid do not collide.
        Guid sharedNetKey = Guid.NewGuid();
        byte m7TeardownStatus = 255;
        MethodInfo captureStatusHelper = typeof(BridgeSmokeProgram).GetMethod(""CaptureTxStatusHelper"", BindingFlags.NonPublic | BindingFlags.Static);
        _capturedTxStatus = 255;
        object statusCb = Delegate.CreateDelegate(txCbType, captureStatusHelper.MakeGenericMethod(txResType));
        object pendingEntryA = Activator.CreateInstance(pendingEntryType);
        pendingEntryType.GetField(""Mod"").SetValue(pendingEntryA, m7HandleObj);
        pendingEntryType.GetField(""Callback"").SetValue(pendingEntryA, statusCb);
        pendingEntryType.GetField(""IsSavedKey"").SetValue(pendingEntryA, true);
        pendingEntryType.GetField(""IsStatusQuery"").SetValue(pendingEntryA, false);
        pendingRegisterMi.Invoke(pendingTxObj, new object[] { m7Bridge.ModId, sharedNetKey, pendingEntryA, 999999f });

        if (!(bool)pendingContainsMi.Invoke(pendingTxObj, new object[] { m7Bridge.ModId, sharedNetKey }) ||
            (bool)pendingContainsMi.Invoke(pendingTxObj, new object[] { m7PeerMod.ModId, sharedNetKey }))
            throw new Exception(""PendingTransactions must isolate entries by (ModId, ClientRequestGuid)"");

        // 5b. Disconnect without receipt -> reports UnknownOrArchived and marks sharedNetKey uncertain on world-A.
        teardownMi.Invoke(null, new object[] { ""smoke-disconnect-lost-reply"" });
        m7TeardownStatus = _capturedTxStatus;
        if (m7TeardownStatus != CoopModBridge.ReceiptUnknownOrArchived || !m7Bridge.IsTransactionUncertain(sharedNetKey))
            throw new Exception(""Teardown with in-flight saved key must report UnknownOrArchived and mark uncertain (status="" + m7TeardownStatus + "")"");
        if (m7PeerMod.IsTransactionUncertain(sharedNetKey))
            throw new Exception(""Uncertain fence must stay scoped to the owning mod"");

        // 5c. Reconnect to SAME world-A preserves uncertain fence; status query getting Rejected (rate limit) MUST NOT clear fence (P0-1)!
        ackMi.Invoke(null, new object[] { null, 6u, smokePid });
        catchUpMi.Invoke(null, new object[] { ""world-A"", 6u, smokePid, null });
        tickMi.Invoke(null, new object[] { 0.016f });
        if (!m7Bridge.IsTransactionUncertain(sharedNetKey))
            throw new Exception(""Reconnect to the same world must preserve UncertainSavedKeys"");

        object queryEntry = Activator.CreateInstance(pendingEntryType);
        pendingEntryType.GetField(""Mod"").SetValue(queryEntry, m7HandleObj);
        pendingEntryType.GetField(""Callback"").SetValue(queryEntry, statusCb);
        pendingEntryType.GetField(""IsSavedKey"").SetValue(queryEntry, true);
        pendingEntryType.GetField(""IsStatusQuery"").SetValue(queryEntry, true);
        pendingRegisterMi.Invoke(pendingTxObj, new object[] { m7Bridge.ModId, sharedNetKey, queryEntry, 999999f });

        object rateLimitedReceipt = Activator.CreateInstance(opReceiptType);
        opReceiptType.GetField(""ClientRequestGuid"").SetValue(rateLimitedReceipt, sharedNetKey);
        opReceiptType.GetField(""Status"").SetValue(rateLimitedReceipt, CoopModBridge.ReceiptRejected);
        opReceiptType.GetField(""ResultPayload"").SetValue(rateLimitedReceipt, System.Text.Encoding.UTF8.GetBytes(""rate limit""));
        onOpReceiptMi.Invoke(null, new object[] { rateLimitedReceipt });
        tickMi.Invoke(null, new object[] { 0.016f });
        if (!m7Bridge.IsTransactionUncertain(sharedNetKey))
            throw new Exception(""Status query receiving Rejected (rate limit) must NOT clear UncertainSavedKeys"");

        // 5d. Status query receiving DuplicateCached DOES clear uncertain fence!
        pendingRegisterMi.Invoke(pendingTxObj, new object[] { m7Bridge.ModId, sharedNetKey, queryEntry, 999999f });
        object resolvedReceipt = Activator.CreateInstance(opReceiptType);
        opReceiptType.GetField(""ClientRequestGuid"").SetValue(resolvedReceipt, sharedNetKey);
        opReceiptType.GetField(""OperationId"").SetValue(resolvedReceipt, 42UL);
        opReceiptType.GetField(""Status"").SetValue(resolvedReceipt, CoopModBridge.ReceiptDuplicateCached);
        opReceiptType.GetField(""ResultPayload"").SetValue(resolvedReceipt, new byte[0]);
        onOpReceiptMi.Invoke(null, new object[] { resolvedReceipt });
        tickMi.Invoke(null, new object[] { 0.016f });
        if (m7Bridge.IsTransactionUncertain(sharedNetKey))
            throw new Exception(""Status query receiving DuplicateCached must clear UncertainSavedKeys"");

        // 5e. LRU eviction at > 256 must NOT leak or prematurely evict a re-marked active key (P0-2).
        Guid activeKey = Guid.NewGuid();
        markUncertainMi.Invoke(null, new object[] { m7HandleObj, activeKey });
        if (!m7Bridge.AcknowledgeUncertainTransaction(activeKey) || m7Bridge.IsTransactionUncertain(activeKey))
            throw new Exception(""AcknowledgeUncertainTransaction must clear uncertain key"");
        markUncertainMi.Invoke(null, new object[] { m7HandleObj, activeKey });
        for (int ui = 0; ui < 255; ui++)
            markUncertainMi.Invoke(null, new object[] { m7HandleObj, Guid.NewGuid() });
        if (!m7Bridge.IsTransactionUncertain(activeKey))
            throw new Exception(""Re-added active uncertain key was prematurely evicted by stale queue entry"");

        // 5f. Connecting to a DIFFERENT world-B clears world-A's uncertain keys (P0-4).
        teardownMi.Invoke(null, new object[] { ""smoke-switch-world"" });
        ackMi.Invoke(null, new object[] { null, 7u, smokePid });
        catchUpMi.Invoke(null, new object[] { ""world-B"", 7u, smokePid, null });
        tickMi.Invoke(null, new object[] { 0.016f });
        if (m7Bridge.IsTransactionUncertain(activeKey))
            throw new Exception(""UncertainSavedKeys from world-A leaked into world-B"");
        teardownMi.Invoke(null, new object[] { ""smoke-m7-done"" });

        // 5g. Exercise SavedKeyLedgerController in bound mode: Solo apply, restart recovery, and uncertain-while-disconnected guard!
        string boundIntentPath = Path.Combine(Path.GetTempPath(), ""sw-sample-bound-"" + Guid.NewGuid().ToString(""N"") + "".intent"");
        try
        {
            var boundCtrl = new SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController(m7Bridge, boundIntentPath);
            var bPhase = SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController.PendingPhase.Idle;
            ulong bOp = 0UL;
            if (!boundCtrl.TryBeginIncrement(10, ""bound-tag"", delegate(SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController.PendingPhase ph, ulong op, string err) { bPhase = ph; bOp = op; }) ||
                bPhase != SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController.PendingPhase.ConfirmedApplied || bOp == 0UL)
                throw new Exception(""Bound SavedKeyLedgerController Solo apply failed (phase="" + bPhase + "")"");

            // Simulate an uncertain network key persisted across disconnect -> TryRecoverUncertainIntent must refuse while !IsInSession
            Guid netUncertainKey = Guid.NewGuid();
            markUncertainMi.Invoke(null, new object[] { m7HandleObj, netUncertainKey });
            File.WriteAllText(boundIntentPath, ""SKS1|"" + netUncertainKey.ToString(""N"") + ""|1|11|2|0|"" +
                Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(""net-tag"")), System.Text.Encoding.UTF8);
            var netCtrl = new SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController(m7Bridge, boundIntentPath);
            bPhase = SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController.PendingPhase.Idle;
            if (netCtrl.TryRecoverUncertainIntent(delegate(SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController.PendingPhase ph, ulong op, string err) { bPhase = ph; }))
                throw new Exception(""TryRecoverUncertainIntent must refuse while network key is uncertain and !IsInSession"");
            if (bPhase != SailwindCoop.Samples.SavedKeyTransaction.SavedKeyLedgerController.PendingPhase.Uncertain)
                throw new Exception(""Refused disconnected recovery must keep Uncertain phase (got "" + bPhase + "")"");

            // Acknowledge clears uncertain key cleanly after manual archive reconciliation
            m7Bridge.AcknowledgeUncertainTransaction(netUncertainKey);
            if (m7Bridge.IsTransactionUncertain(netUncertainKey))
                throw new Exception(""AcknowledgeUncertainTransaction failed in bound sample test"");
        }
        finally
        {
            if (File.Exists(boundIntentPath)) File.Delete(boundIntentPath);
        }
    }

    private static byte _capturedTxStatus;
    private static void CaptureTxStatusHelper<TRes>(TRes res)
    {
        FieldInfo stField = typeof(TRes).GetField(""Status"");
        if (stField != null)
            _capturedTxStatus = Convert.ToByte(stField.GetValue(res));
        else
            _capturedTxStatus = Convert.ToByte(typeof(TRes).GetProperty(""Status"").GetValue(res, null));
    }
}";

        string compileDir = Path.Combine(tempRoot, "bridge-compile-" + Guid.NewGuid().ToString("N"));
        string soloAppBase = Path.Combine(compileDir, "solo-domain");
        Directory.CreateDirectory(soloAppBase);
        File.Copy(unityCoreDll, Path.Combine(soloAppBase, "UnityEngine.CoreModule.dll"), true);
        if (File.Exists(netstandardDll)) File.Copy(netstandardDll, Path.Combine(soloAppBase, "netstandard.dll"), true);

        string outExe = Path.Combine(soloAppBase, "ZeroDepBridgeMod.exe");

        using (var provider = new CSharpCodeProvider())
        {
            var cp = new CompilerParameters
            {
                GenerateExecutable = true,
                GenerateInMemory = false,
                OutputAssembly = outExe,
                TreatWarningsAsErrors = true,
            };
            cp.ReferencedAssemblies.Add("System.dll");
            cp.ReferencedAssemblies.Add("System.Core.dll");
            cp.ReferencedAssemblies.Add(unityCoreDll);
            if (File.Exists(netstandardDll)) cp.ReferencedAssemblies.Add(netstandardDll);

            string bridgeSrc = File.ReadAllText(bridgePath);
            string samplePath = Path.Combine(repoRoot, "Tools", "ModApiSamples", "SavedKeyTransactionSample", "SavedKeyTransactionSample.cs");
            Assert(File.Exists(samplePath), "Missing SavedKeyTransactionSample.cs at " + samplePath);
            string sampleSrc = File.ReadAllText(samplePath);
            CompilerResults res = provider.CompileAssemblyFromSource(cp, bridgeSrc, sampleSrc, runnerSource);
            if (res.Errors.HasErrors)
            {
                var errs = string.Join("\n", res.Errors.Cast<CompilerError>().Select(e => e.ToString()));
                throw new Exception("CoopModBridge.cs CSharpCodeProvider compile failed (zero SailwindCoop ref):\n" + errs);
            }
        }

        // Verify ZeroDepBridgeMod.exe genuinely has NO reference to SailwindCoop!
        using (var compiledDef = AssemblyDefinition.ReadAssembly(outExe))
        {
            Assert(!compiledDef.MainModule.AssemblyReferences.Any(r => r.Name.IndexOf("SailwindCoop", StringComparison.OrdinalIgnoreCase) >= 0),
                "CoopModBridge.cs must compile with zero reference to SailwindCoop");
        }

        // Run Solo/Uninstalled domain
        var soloSetup = new AppDomainSetup { ApplicationBase = soloAppBase };
        AppDomain soloDomain = AppDomain.CreateDomain("ModBridgeSoloDomain", null, soloSetup);
        try
        {
            int soloRc = soloDomain.ExecuteAssembly(outExe, new[] { "solo" });
            Assert(soloRc == 0, "ModBridgeSoloDomain returned non-zero exit code: " + soloRc);
        }
        finally
        {
            AppDomain.Unload(soloDomain);
        }

        foreach (string status in new[] { "AbiTooOld", "MissingCapability" })
        {
            var partialDomain = AppDomain.CreateDomain("ModBridge" + status, null, soloSetup);
            try { Assert(partialDomain.ExecuteAssembly(outExe, new[] { status }) == 0, "Failed " + status); }
            finally { AppDomain.Unload(partialDomain); }
        }

        // Run Bound domain with active SailwindCoop.dll
        string pluginPath = ItemReliabilityTests.PluginPath();
        string bepDir = Path.Combine(isoRoot, "BepInEx", "core");
        string libsDir = Path.Combine(repoRoot, "libs");
        var boundSetup = new AppDomainSetup { ApplicationBase = soloAppBase };
        AppDomain boundDomain = AppDomain.CreateDomain("ModBridgeBoundDomain", null, boundSetup);
        try
        {
            int boundRc = boundDomain.ExecuteAssembly(outExe, new[] { "bound", pluginPath, managedDir, bepDir, libsDir });
            Assert(boundRc == 0, "ModBridgeBoundDomain returned non-zero exit code: " + boundRc);
        }
        finally
        {
            AppDomain.Unload(boundDomain);
        }
    }
}
