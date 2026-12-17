using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyNativeRescueClientAttempt()
    {
        Assembly plugin = Assembly.LoadFrom(ItemReliabilityTests.PluginPath());
        Type attemptType = plugin.GetType("SailwindCoop.Runtime.NativeRescueClientAttempt", throwOnError: true);
        Type replyType = plugin.GetType("SailwindCoop.Net.NativeRescueWire+ReplyBody", throwOnError: true);
        const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var player = Guid.NewGuid();
        var ticket = Guid.NewGuid();
        var nonce = Guid.NewGuid();
        const ulong epoch = 5, session = 6;
        object attempt = Activator.CreateInstance(attemptType, Instance, null, new object[] { epoch, session, player, nonce }, null);
        object reply = Activator.CreateInstance(replyType, nonPublic: true);
        void Field(object instance, string name, object value)
        {
            FieldInfo field = instance.GetType().GetField(name, Instance);
            field.SetValue(instance, field.FieldType.IsEnum ? Enum.Parse(field.FieldType, (string)value) : value);
        }
        bool Call(string name, params object[] args) =>
            (bool)attemptType.GetMethod(name, Instance).Invoke(attempt, args);

        Field(reply, "Epoch", epoch); Field(reply, "Id", nonce);
        Field(reply, "Kind", "Prepare"); Field(reply, "Status", "Prepared"); Field(reply, "CanProject", true);
        Assert(Call("CanUse", reply, session, player) && !Call("CanProject", reply, session, player),
            "prepare never authorizes native mutation");
        Field(attempt, "Phase", "Confirming"); Field(attempt, "Ticket", ticket);
        object result = Activator.CreateInstance(plugin.GetType("SailwindCoop.Net.NativeRescueWire+ResultBody", true), nonPublic: true);
        Field(result, "Outcome", "ShoreOnly");
        Field(reply, "Result", result);
        Field(reply, "Kind", "Confirm"); Field(reply, "Status", "Committed"); Field(reply, "Id", ticket);
        Assert(Call("CanProject", reply, session, player) &&
            !Call("CanProject", reply, session + 1, player) && !Call("CanProject", reply, session, Guid.NewGuid()),
            "only the exact active authenticated attempt projects");
        var vessel = Guid.NewGuid();
        Field(result, "Outcome", "VesselAndShore"); Field(result, "Vessel", vessel);
        Field(result, "Boat", (ushort)11); Field(result, "Generation", 6u);
        Assert(!Call("CanProject", reply, session, player), "player-only recovery rejects an unexpected hull move");
        Field(attempt, "Vessel", vessel); Field(attempt, "Boat", (ushort)11); Field(attempt, "Generation", 5u);
        Assert(Call("CanProject", reply, session, player), "the exact recovered hull advances once");
        Field(result, "Generation", 7u);
        Assert(!Call("CanProject", reply, session, player), "a different generation cannot project");
        Field(result, "Generation", 6u);
        Field(reply, "Epoch", epoch + 1);
        Assert(!Call("CanProject", reply, session, player), "a different world incarnation is not a match");
        Field(reply, "Epoch", epoch); Field(reply, "CanProject", false);
        Assert(!Call("CanProject", reply, session, player) && Call("RequireExplicitRetryAfter", false, false, false) &&
            !Call("RequireExplicitRetryAfter", true, true, true),
            "ambiguous result requires a new deliberate attempt but a clean completed rescue does not block the next incident");
        Field(attempt, "Phase", "Historical"); Field(reply, "Kind", "Status"); Field(reply, "CanProject", true);
        Assert(Call("CanUse", reply, session, player) && !Call("CanProject", reply, session, player) &&
            !Call("RequireExplicitRetryAfter", false, false, true) && Call("RequireExplicitRetryAfter", false, false, false),
            "a previous connection's receipt can only be reported; it neither moves nor prevents new automatic recoveries");
    }

    private static void VerifyNativeRescueEntry()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        using var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath());
        MethodDefinition Find(AssemblyDefinition asm, string type, string name) =>
            asm.MainModule.Types.Single(t => t.Name == type).Methods.Single(m => m.Name == name);
        bool Calls(MethodDefinition m, string name) =>
            m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);

        var proof = Find(plugin, "DedicatedClientSession", "TryGetNativeRescueGameIdentity");
        Assert(Calls(proof, "TryRecoveryIdentity") && !Calls(proof, "OpenRead") &&
            Calls(Find(plugin, "NativeSailwindBuild", "Initialize"), "VerifyRecoveryScene") &&
            Calls(Find(plugin, "NativeSailwindBuild", "VerifyRecoveryScene"), "MatchFile"),
            "native recovery relies on the loaded MVID and pinned scene, not a replacement DLL during handshake");
        var entry = Find(game, "Recovery", "RecoverPlayer");
        Assert(Calls(entry, "DoRecoverPlayer") && Calls(entry, "StartCoroutine"),
            "the surveyed native entry starts the normal recovery coroutine");
        var prefix = Find(plugin, "RecoveryPatches", "PreRecover");
        var prefixInstructions = prefix.Body.Instructions.ToList();
        int begin = prefixInstructions.FindIndex(i => i.Operand is MethodReference call && call.Name == "BeginNativeRescue");
        int stop = begin < 0 ? -1 : prefixInstructions.FindIndex(begin + 1, i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ret);
        Assert(prefix.ReturnType.MetadataType == MetadataType.Boolean && Calls(prefix, "get_NativeRecoverySession") &&
            begin >= 0 && stop > begin && prefixInstructions[stop - 1].OpCode.Code == Mono.Cecil.Cil.Code.Ldc_I4_0 &&
            Calls(prefix, "ReleaseNativeRescueControls") && !Calls(prefix, "TryProjectNativeRescue"),
            "negotiated prefix returns false before native effects and clears its unowned Recover flag");
        var receipt = Find(plugin, "DedicatedClientSession", "HandleNativeRescuePacket");
        var rejoin = Find(plugin, "DedicatedClientSession", "RequireNativeRescueRejoin");
        var native = Find(plugin, "RecoveryPatches", "TryProjectNativeRescue");
        var wallet = Find(plugin, "WalletSync", "ApplyNativeRescueWallet");
        Assert(Calls(receipt, "IsServerPeer") && Calls(receipt, "CanProject") &&
            Calls(receipt, "TryProjectNativeRescue") && Calls(receipt, "ApplyNativeRescueWallet") &&
            Calls(rejoin, "InvalidateLoadedHostWorld") &&
            Calls(Find(plugin, "DedicatedClientSession", "StopCore"), "InvalidateLoadedHostWorld") &&
            Calls(native, "ProjectNativeRescueShore") && Calls(native, "ReleaseControls") &&
            Calls(native, "LogRecovery") && !Calls(native, "RecoverPlayer") &&
            !Calls(native, "DoRecoverPlayer") && !Calls(wallet, "FlushDedicatedDelta"),
            "current server receipt projects once without starting the native fee coroutine or echoing the balance");
    }
}
