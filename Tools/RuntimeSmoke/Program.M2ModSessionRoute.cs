using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2ModSessionRoute()
    {
        string path = ItemReliabilityTests.PluginPath();
        using var plugin = AssemblyDefinition.ReadAssembly(path);
        var coop = plugin.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
        var awake = coop.Methods.Single(m => m.Name == "Awake");
        var teardown = coop.Methods.Single(m => m.Name == "TeardownSession");
        var modCtor = awake.Body.Instructions.Select(i => i.Operand as MethodReference)
            .Single(m => m?.Name == ".ctor" && m.DeclaringType.Name == "ModSync");
        Assert(modCtor.Parameters.Count == 0, "the running mod check must not receive the Classic transport");

        var teardownCalls = teardown.Body.Instructions.Select(i => i.Operand as MethodReference)
            .Where(m => m != null).ToList();
        int modReset = teardownCalls.FindIndex(m => m.Name == "Reset" && m.DeclaringType.Name == "ModSync");
        int mirrorClear = teardownCalls.FindIndex(m => m.Name == "set_HostModFeatures");
        int stop = teardownCalls.FindIndex(m => m.Name == "Stop" && m.DeclaringType.Name == "DedicatedClientSession");
        Assert(modReset >= 0 && mirrorClear > modReset && stop > mirrorClear,
            "clear the compatibility feature mirror at session teardown, before Dedicated.Stop");

        var mod = plugin.MainModule.Types.Single(t => t.Name == "ModSync");
        Assert(!mod.Fields.Any(f => f.FieldType.Name == "CoopNet") && !mod.Methods.Any(m =>
                m.Parameters.Any(p => p.ParameterType.Name == "CoopNet") ||
                m.HasBody && m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.DeclaringType.Name == "CoopNet")),
            "the mod check knows only the WorldServer session");
        Assert(!coop.Methods.Single(m => m.Name == "OnGameMessage").Body.Instructions.Any(i => i.Operand is MethodReference call &&
                call.DeclaringType.Name == "ModSync"),
            "the mod check gets its messages only from the admission stage of the session");
        var tickCalls = mod.Methods.Single(m => m.Name == "Tick").Body.Instructions
            .Select(i => (i.Operand as MethodReference)?.Name).ToList();
        int tickCheck = tickCalls.IndexOf("TickPendingCheck");
        Assert(tickCheck >= 0 &&
            (!mod.Methods.Any(m => m.Name == "CheckStall")
                ? !tickCalls.Contains("TickTransfers")
                : tickCalls.IndexOf("TickTransfers") >= 0 && tickCalls.IndexOf("TickTransfers") < tickCheck &&
                  tickCalls.IndexOf("CheckStall") > tickCheck),
            "Full keeps transfer processing before the check and stall processing after it; Thunderstore has neither");
        // The feature list needs Unity, so the sending itself is checked in the code.
        var reply = mod.Methods.Single(m => m.Name == "SendResult").Body.Instructions.ToList();
        int route = reply.FindIndex(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldfld && i.Operand is FieldReference f && f.Name == "_dedicatedSendResult");
        Assert(route >= 0 && reply.Skip(route).Any(i => i.Operand is MethodReference call && call.Name == "Invoke"),
            "the player's answer must reach the server, or the join hangs");
        Assert(mod.Methods.Single(m => m.Name == "SendResult").Body.Instructions
            .Any(i => i.Operand is MethodReference call && call.Name == "DedicatedAdmissionFeatures"),
            "the real mod reply uses the transport-independent feature selection");

        Type type = Assembly.LoadFrom(path).GetType("SailwindCoop.Sync.ModSync", throwOnError: true);
        var featureMask = type.GetMethod("DedicatedAdmissionFeatures", BindingFlags.Static | BindingFlags.NonPublic);
        Type featureType = featureMask.GetParameters().Single().ParameterType;
        ulong postal = Convert.ToUInt64(Enum.Parse(featureType, "PostalExpansion"));
        ulong clothesline = Convert.ToUInt64(Enum.Parse(featureType, "Clothesline"));
        Assert(Convert.ToUInt64(featureMask.Invoke(null, new[] { Enum.ToObject(featureType, postal | clothesline) })) == clothesline,
            "the pre-admission reply preserves local adapters but does not invent an acknowledged Postal host feature");
        object sync = Activator.CreateInstance(type, nonPublic: true);
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        var phase = type.GetField("_phase", privateInstance);
        var active = type.GetField("_dedicatedClientActive", privateInstance);
        var connection = type.GetField("_dedicatedIsConnected", privateInstance);
        var tick = type.GetMethod("TickPendingCheck", privateInstance);
        var reset = type.GetMethod("Reset");
        var message = type.GetField("_message", privateInstance);
        bool connected = true;
        int reads = 0;
        Action setWaiting = () =>
        {
            phase.SetValue(sync, Enum.Parse(phase.FieldType, "Deciding"));
            active.SetValue(sync, true);
            connection.SetValue(sync, new Func<bool>(() => { ++reads; return connected; }));
        };
        setWaiting();
        tick.Invoke(sync, null);
        Assert(reads == 1 && phase.GetValue(sync).ToString() == "Deciding",
            "the Dedicated route keeps its prompt while the authorized session is checking mods");
        connected = false;
        tick.Invoke(sync, null);
        Assert(reads == 2 && !(bool)active.GetValue(sync) && connection.GetValue(sync) == null &&
            (string)message.GetValue(sync) == "The connection ended before the mod check finished.",
            "route end clears the old callback and shows the normal check failure");
        var view = type.GetMethod("BuildView").Invoke(sync, null);
        Assert((string)view.GetType().GetField("Text").GetValue(view) == (string)message.GetValue(sync),
            "view must not attempt to obtain a Classic host on Dedicated disconnect");
        var problem = type.GetField("_clientSimulationProblem", privateInstance);
        var sent = new System.Collections.Generic.List<object>();
        connected = true;
        setWaiting();
        reads = 2;
        type.GetField("_dedicatedSendResult", privateInstance).SetValue(sync, new Action<object>(sent.Add));
        problem.SetValue(sync, "a required mod is missing");
        type.GetMethod("JoinAnyway").Invoke(sync, null);
        Assert(sent.Count == 0 && phase.GetValue(sync).ToString() == "Deciding" &&
            (string)type.GetMethod("WorldSettingsProblem", privateInstance).Invoke(sync, new object[] { false, false }) == "a required mod is missing",
            "a required difference cannot be skipped");
        problem.SetValue(sync, null);
        var files = type.GetField("_dedicatedSendFileRequest", privateInstance);
        if (files != null)
        {
            var asked = new System.Collections.Generic.List<object>();
            files.SetValue(sync, new Action<object>(asked.Add));
            var request = type.GetMethod("SendFileRequest", privateInstance);
            request.Invoke(sync, new[] { Activator.CreateInstance(request.GetParameters().Single().ParameterType) });
            Assert(asked.Count == 1, "a file request reaches the server");
        }
        setWaiting();
        reset.Invoke(sync, null);
        tick.Invoke(sync, null);
        Assert(reads == 2 && phase.GetValue(sync).ToString() == "Idle" &&
            connection.GetValue(sync) == null, "reset must not keep or invoke the old route on the next session");
    }
}
