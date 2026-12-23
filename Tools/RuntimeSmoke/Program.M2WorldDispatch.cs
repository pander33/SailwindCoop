using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void TestDedicatedWorldDispatchGuards()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        MethodDefinition Find(string type, string name) =>
            plugin.MainModule.Types.Single(t => t.Name == type).Methods.Single(m => m.Name == name);
        bool Called(Instruction instruction, string name) =>
            instruction.Operand is MethodReference call && call.Name == name;
        int CallIndex(MethodDefinition method, string name) =>
            method.Body.Instructions.ToList().FindIndex(i => Called(i, name));
        bool GuardPrecedes(MethodDefinition method, string check, string action)
        {
            var code = method.Body.Instructions.ToList();
            int gate = CallIndex(method, check), use = CallIndex(method, action);
            return gate >= 0 && use > gate && code.Skip(gate + 1).Take(use - gate - 1).Any(i =>
                i.Operand is Instruction target && i.OpCode.FlowControl == FlowControl.Cond_Branch &&
                (code.IndexOf(target) > use || target.OpCode == OpCodes.Ret || i.Next?.OpCode == OpCodes.Ret ||
                    code.IndexOf(target) < use && code.Skip(code.IndexOf(target)).Take(3).Any(t => t.OpCode == OpCodes.Ret)));
        }

        var direct = Find("CoopBehaviour", "DispatchDedicatedMessage");
        var active = Find("CoopBehaviour", "IsCurrentDedicatedDispatch");
        var peer = Find("DedicatedClientSession", "IsServerPeer");
        Assert(GuardPrecedes(direct, "IsCurrentDedicatedDispatch", "OnGameMessage") &&
            CallIndex(direct, "get_Net") == -1 && CallIndex(active, "get_IsActive") >= 0 &&
            CallIndex(active, "IsServerPeer") > CallIndex(active, "get_IsActive") &&
            (CallIndex(peer, "ReferenceEquals") >= 0 || peer.Body.Instructions.Any(i => i.OpCode == OpCodes.Ceq)) && peer.Body.Instructions.Any(i => i.Operand is FieldReference field && field.Name == "_serverPeer"),
            "only the active session's exact original peer may authorize a Dedicated callback");

        var dispatch = Find("CoopBehaviour", "OnGameMessage");
        int world = CallIndex(dispatch, "get_HasDedicatedSceneOrTransition"), legacy = CallIndex(dispatch, "get_Net");
        Assert(world >= 0 && CallIndex(dispatch, "IsCurrentDedicatedDispatch") > world &&
            GuardPrecedes(dispatch, "IsCurrentDedicatedDispatch", "get_Net") &&
            dispatch.Body.Instructions.Skip(world + 1).Take(legacy - world - 1).Any(i =>
                i.OpCode.FlowControl == FlowControl.Cond_Branch && i.Operand is Instruction target && target.OpCode == OpCodes.Ldnull),
            "deferred replays must validate the supplied peer and not read Classic transport on the Dedicated path");

        var pause = Find("CoopBehaviour", "TryReceiveWorldPause");
        Assert(CallIndex(pause, "get_HasLivePauseWorld") >= 0 && CallIndex(pause, "IsServerPeer") >= 0 &&
            CallIndex(pause, "IsServerPushInDedicated") > CallIndex(pause, "IsServerPeer") &&
            CallIndex(pause, "OnState") > CallIndex(pause, "IsServerPushInDedicated") &&
            CallIndex(dispatch, "TryReceiveWorldPause") >= 0 &&
            CallIndex(dispatch, "OnPauseState") > CallIndex(dispatch, "TryReceiveWorldPause") &&
            CallIndex(dispatch, "IsApplyingJoinCatchUp") >= 0 && CallIndex(dispatch, "IsApplyingJoinCatchUp") < CallIndex(dispatch, "BeforeReceive") &&
            CallIndex(dispatch, "BeforeReceive") < CallIndex(dispatch, "Defer"),
            "pause authority, provisional catch-up and native deferral must keep their independent gates");
        Assert(CallIndex(dispatch, "GetPlayerName") >= 0 && CallIndex(dispatch, "AddWithPlayerNames") >= 0 &&
            CallIndex(dispatch, "OnNotice") >= 0 && CallIndex(dispatch, "SendTradeSaleBaseline") >= 0,
            "WorldServer keeps its notice and resync projections without a Classic name source");

        IEnumerable<MethodDefinition> Methods(TypeDefinition t) => t.Methods.Concat(t.NestedTypes.SelectMany(Methods));
        var refit = plugin.MainModule.Types.Single(t => t.Name == "ShipyardSync");
        var queued = Methods(refit).Single(m => m.HasBody && CallIndex(m, "IsCurrentDedicatedDispatch") >= 0);
        Assert(CallIndex(queued, "get_IsDedicatedPlaying") >= 0 &&
            CallIndex(queued, "get_IsDedicatedPlaying") < CallIndex(queued, "IsCurrentDedicatedDispatch") &&
            GuardPrecedes(queued, "IsCurrentDedicatedDispatch", "RunWithEnvelopeSender") &&
            CallIndex(queued, "OnRefitRequest") == -1,
            "a suspended refit must keep its original peer and sender and never replay outside them during teardown");

        var notices = Find("CoopNotifications", "AddWithPlayerNames");
        Assert(CallIndex(notices, "get_Net") == -1 && notices.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr &&
            (string)i.Operand == "Player "), "notice name fallback stays available without a legacy transport");
    }
}
