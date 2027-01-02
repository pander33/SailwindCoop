using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void VerifyAnchorTensionEntryPoints()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
        {
            MethodDefinition Find(AssemblyDefinition asm, string type, string name) =>
                asm.MainModule.Types.Single(t => t.Name == type).Methods.Single(m => m.Name == name);
            bool Calls(MethodDefinition m, string name) =>
                m.Body.Instructions.Any(i => i.Operand is MethodReference member && member.Name == name);
            bool Field(MethodDefinition m, OpCode opcode, string name) => m.Body.Instructions.Any(
                i => i.OpCode == opcode && i.Operand is FieldReference member && member.Name == name);
            var pre = Find(plugin, "AnchorPatches", "PrePhysics");
            var step = plugin.MainModule.Types.Single(t => t.Name == "AnchorSync").Methods.Single(m =>
                m.Name == "SuppressPhysics" && m.Parameters.Count == 2);
            Assert(Calls(pre, "SuppressPhysics") && Calls(step, "ClearReleasedOutline") && Calls(step, "Observe"),
                "the actual native fixed-step prefix clears a suppressed anchor and observes native samples");
            Assert(Calls(Find(plugin, "AnchorSync", "NotifyDropCore"), "ClearReleasedOutline") &&
                   Calls(Find(plugin, "AnchorSync", "CancelDeniedPickup"), "ClearReleasedOutline") &&
                   Field(Find(plugin, "AnchorSync", "ClearReleasedOutline"), OpCodes.Stfld, "enableRedOutline"),
                "drop (manual/auto) and denied prediction release only the red tension flag");
            var clear = Find(plugin, "AnchorSync", "ClearReleasedOutline");
            Assert(Calls(clear, "get_LocalHeld") && clear.Body.Instructions.Count(i => i.OpCode == OpCodes.Stfld) == 1 &&
                   Calls(Find(game, "Anchor", "ExtraFixedUpdate"), "DropItem") &&
                   Find(plugin, "AnchorPatches", "PostDrop").Body.Instructions.Any(i => i.OpCode == OpCodes.Ldftn &&
                       i.Operand is MethodReference callback && Calls(callback.Resolve(), "NotifyDrop")) &&
                   Calls(Find(plugin, "AnchorSync", "ResetForSlaveTransition"), "ResetLoad") &&
                   Calls(Find(plugin, "AnchorSync", "InvalidateHull"), "ResetLoad") &&
                   Calls(Find(plugin, "AnchorSync", "Clear"), "ResetLoad"),
                "manual/vanilla auto-drop share cleanup; local hands, hover and fresh authority are separate");
            var receive = Find(plugin, "AnchorSync", "OnAnchorState");
            int At(Func<Instruction, bool> predicate) => receive.Body.Instructions.ToList().FindIndex(i => predicate(i));
            int apply = At(i => i.OpCode == OpCodes.Stfld && ((FieldReference)i.Operand).Name == "currentResistance");
            Assert(apply > At(i => i.Operand is MethodReference m && m.Name == "Receive") &&
                   apply > At(i => i.Operand is MethodReference m && m.Name == "CancelDeniedPickup") &&
                   Field(receive, OpCodes.Stfld, "canPull") && Calls(receive, "DrivesRemoteBoat") &&
                   Calls(Find(plugin, "AnchorSync", "CaptureStateInto"), "Snapshot") &&
                   Calls(Find(plugin, "AnchorSync", "Changed"), "LoadChanged"),
                "only accepted passive snapshots write native load; capture and dirtiness use the sample");
            var winch = Find(game, "GPButtonRopeWinch", "ApplyWindResistance");
            Assert(Field(winch, OpCodes.Ldfld, "currentResistance") && Field(winch, OpCodes.Ldfld, "reverseWindResistance") &&
                   Field(winch, OpCodes.Ldfld, "rotHandle") && Field(winch, OpCodes.Stfld, "currentInput") &&
                   Calls(Find(game, "GPButtonRopeWinch", "Update"), "ApplyWindResistance"),
                "the installed native winch reads that exact field for input and rotHandle/reverse resistance");
        }
    }

    private static void VerifyNativeAnchorWinchInput() => WithRuntimeAssembly(_ =>
    {
        // Exercise the shipped method itself without a Unity player or a mocked input formula.
        // Leave rotHandle null: its live Unity object, hand position and reverse direction are an in-game check.
        const BindingFlags members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var game = Assembly.LoadFrom(GameAssemblyPath());
        var winchType = game.GetType("GPButtonRopeWinch", true);
        var ropeType = game.GetType("RopeControllerAnchor", true);
        object Stub(Type type) => System.Runtime.Serialization.FormatterServices.GetUninitializedObject(type);
        object winch = Stub(winchType), rope = Stub(ropeType);
        winchType.GetField("rope", members).SetValue(winch, rope);
        var load = ropeType.GetField("currentResistance", members);
        var input = winchType.GetField("currentInput", members);
        var apply = winchType.GetMethod("ApplyWindResistance", members);
        void Check(float resistance, float before, float expected)
        {
            load.SetValue(rope, resistance);
            input.SetValue(winch, before);
            apply.Invoke(winch, null);
            Assert(Math.Abs((float)input.GetValue(winch) - expected) < 0.0001f,
                "shipped winch input changed at native load " + resistance);
        }
        Check(0f, 80f, 50f);
        Check(32f, 80f, 18f);
        Check(49f, 80f, 9.44f);
        Check(49f, 0.5f, 0.5f);
        Check(49f, -20f, -20f);
    });

    private static void VerifyAnchorTensionSamples()
    {
        WithRuntimeAssembly(plugin =>
        {
            var type = plugin.GetType("SailwindCoop.Sync.AnchorLoadWindow", true);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;
            var observe = type.GetMethod("Observe", flags);
            var snapshot = type.GetMethod("Snapshot", flags);
            var changed = type.GetMethod("LoadChanged", flags);
            object window = Activator.CreateInstance(type);
            void Step(float force, bool canPull) => observe.Invoke(window, new object[] { force, canPull });
            float Take(float native, bool nativePull, float published, bool periodic, out bool gate)
            {
                object[] values = { native, nativePull, published, periodic, false };
                float value = (float)snapshot.Invoke(window, values);
                gate = (bool)values[4];
                return value;
            }
            bool Dirty(float a, float b) => (bool)changed.Invoke(null, new object[] { a, b });
            Assert(!Dirty(24f,24f) && Dirty(0f,0.00001f) && Dirty(0.00001f,0f) &&
                   Dirty(30f,34f) && !Dirty(20f,20.000001f), "load change and explicit zero edges");
            // Two or more native updates per 18 Hz snapshot, always sampled in the zero phase.
            int loaded = 0, unloaded = 0;
            float last = 0f;
            Step(32f,false); // preceding step before the first sampled 36 Hz two-step interval
            for (int i=0; i<10; i++)
            {
                Step(0f,true); Step(32f,false); // current native value is zero at every 18 Hz tick
                last = Take(0f,true,last,true,out bool gate);
                Assert((last == 32f && !gate) || (last == 0f && gate), "sampled pair is native");
                if (last == 0f) unloaded++; else loaded++;
            }
            Assert(loaded == 5 && unloaded == 5, "phase-locked snapshot lost a real native load phase");
            Step(32f,false); Step(0f,true); Step(32f,false);
            Assert(Take(0f,true,float.NaN,true,out bool baselineGate) == 0f && baselineGate,
                   "first baseline uses the latest actual sample");
            Assert(Take(0f,true,0f,false,out bool replyGate) == 0f && replyGate,
                   "an immediate acknowledgement is not resampled");
            Step(0f,true); Step(0f,true);
            Assert(Take(0f,true,0f,true,out _) == 0f && Take(float.PositiveInfinity,false,32f,true,out _) == 0f,
                   "terminal zero or invalid fixture does not revive a stale force");
            var stream = new ChangeStream();
            float previous = 30f, receiver = 30f;
            Assert(stream.Next(false) == StreamSend.Reliable, "baseline");
            foreach (float sample in new[] { 45f, 0f, 0f })
            {
                var mode = stream.Next(Dirty(previous,sample));
                if (mode == StreamSend.Reliable) receiver = sample; // drop all unreliable frames
                previous = sample;
            }
            Assert(receiver == 0f && stream.Next(false) == StreamSend.None,
                "after lost intermediate packets the steady zero arrives reliably, then the stream rests");
        });
    }
}
