using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using LiteNetLib;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyWorldDispatchProjections() => WithRuntimeAssembly(asm =>
    {
        Type T(string name) => asm.GetType("SailwindCoop." + name, true);
        object New(string name) => Activator.CreateInstance(T(name), nonPublic: true);
        void Set(object o, string property, object value) => o.GetType().GetProperty(property, V5Instance).SetValue(o, value);
        void Phase(object o, string name, string phase)
        {
            var p = o.GetType().GetProperty(name, V5Instance);
            p.SetValue(o, Enum.Parse(p.PropertyType, phase));
        }
        var coop = FormatterServices.GetUninitializedObject(T("Runtime.CoopBehaviour"));
        var client = Activator.CreateInstance(T("Runtime.DedicatedClientSession"), New("Sync.CoopSessionContext"), null, null, null);
        var previousPeer = (NetPeer)FormatterServices.GetUninitializedObject(typeof(NetPeer));
        var currentPeer = (NetPeer)FormatterServices.GetUninitializedObject(typeof(NetPeer));
        var replay = coop.GetType().GetMethod("OnGameMessage", V5Instance); // Shipyard.Dispatch target
        var live = client.GetType().GetField("OnGameMessage");
        live.SetValue(client, Delegate.CreateDelegate(live.FieldType, coop, coop.GetType().GetMethod("DispatchDedicatedMessage", V5Instance)));
        var apply = client.GetType().GetMethod("HandleMessage", V5Instance);
        var stateHandle = V5Register(asm, "smoke.dispatch.world");
        var api = stateHandle.GetType().GetProperty("State").GetValue(stateHandle);
        var modId = (uint)stateHandle.GetType().GetProperty("ModId").GetValue(stateHandle);
        var entry = T("Net.ModStateDeltaEntry");
        var type = Enum.Parse(T("Net.MsgType"), "ModStateDelta");
        object Packet(uint revision) => V5New(T("Net.ModStateDeltaMsg"), "ModId", modId, "Entries",
            V5Array(entry, V5New(entry, "KeyId", (ushort)7, "Revision", revision, "Value", new[] { (byte)revision })));
        void Deliver(NetPeer peer, uint revision, bool queued = false) =>
            (queued ? replay : apply).Invoke(queued ? coop : client, new[] { type, Packet(revision), peer });
        uint Read()
        {
            object[] args = { (ushort)7, null, 0u };
            if (!(bool)V5Call(api, "TryGetGlobal", args)) return 0u;
            uint revision = (uint)args[2];
            Assert(((byte[])args[1]).SequenceEqual(new[] { (byte)revision }), "projected value differs from its revision");
            return revision;
        }

        // A retained legacy carrier is data, not an admission. Even its previously Ready
        // host roster must not authorize a queued callback once the WorldServer link is gone.
        var classic = Activator.CreateInstance(T("Net.CoopNet"), new object[] { null });
        Phase(classic, "Role", "Host");
        Phase(classic, "State", "Connected");
        var ready = V5New(T("Net.PeerSession"), "Peer", previousPeer, "HandshakeDone", true,
            "JoinState", Enum.Parse(T("Net.MemberJoinState"), "Ready"));
        ((IDictionary)classic.GetType().GetField("_sessions", V5Instance).GetValue(classic)).Add(previousPeer.Id, ready);
        Set(coop, "Net", classic);
        Set(coop, "Dedicated", client);
        Deliver(previousPeer, 90u, queued: true);
        Assert(Read() == 0u, "old host's Ready peer projected mod state without a current WorldServer");
        Phase(classic, "Role", "Client");
        Deliver(previousPeer, 91u, queued: true);
        Assert(Read() == 0u, "retired Classic client authorized a queued callback");
        Set(coop, "Net", null);
        Deliver(previousPeer, 92u, queued: true);
        Assert(Read() == 0u, "Solo admitted a network projection");

        var sessionType = client.GetType();
        sessionType.GetField("_serverPeer", V5Instance).SetValue(client, currentPeer);
        Set(client, "SupportsScopedAuthorityV1", true);
        Phase(client, "State", "WaitingCatchUp");
        Deliver(previousPeer, 93u, queued: true);
        Deliver(currentPeer, 1u);
        var waiting = (IList)sessionType.GetField("_pendingModBaselines", V5Instance).GetValue(client);
        Assert(Read() == 0u && waiting.Count == 1, "a provisional server delta must wait, not be lost or projected");
        var buffered = waiting[0];
        object Original(string field) => buffered.GetType().GetField(field, V5Instance).GetValue(buffered);
        Assert(ReferenceEquals(Original("Peer"), currentPeer), "queued projection must keep its source");
        var attempt = sessionType.GetField("_joinAttempt", V5Instance).GetValue(client);
        attempt.GetType().GetField("_now", V5Instance).SetValue(attempt, new Func<double>(() => 0));
        long ticket = (long)V5Call(attempt, "Begin");
        Assert((bool)V5Call(attempt, "TryRequestScene") && (bool)V5Call(attempt, "SceneLoaded", ticket) &&
            (bool)V5Call(attempt, "TryApplyCatchUp", ticket, null, null), "the test must enter verified catch-up");
        Phase(client, "State", "Playing");
        sessionType.GetField("_projectingScopedJoin", V5Instance).SetValue(client, true);
        ((Delegate)live.GetValue(client)).DynamicInvoke(Original("Type"), Original("Message"), Original("Peer"));
        Assert(Read() == 1u, "accepted catch-up failed to project the delta from the real loading queue");
        Deliver(currentPeer, 2u, queued: true);
        Assert(Read() == 2u, "refit replay lost the original WorldServer route");
        sessionType.GetField("_projectingScopedJoin", V5Instance).SetValue(client, false);
        sessionType.GetField("_scopedLiveReceived", V5Instance).SetValue(client, true);
        sessionType.GetField("_joinCommitted", V5Instance).SetValue(client, true);
        Deliver(previousPeer, 94u); Deliver(previousPeer, 95u, queued: true);
        Deliver(currentPeer, 3u);
        Assert(Read() == 3u, "old session shadowed the admitted server's post-rejoin delta");
        Phase(client, "State", "Failed");
        Deliver(currentPeer, 96u, queued: true);
        Assert(Read() == 3u, "an ended session still projected a queued delta");

        // Optional state contracts belong to WorldServer, not to an alternate client admission path.
        var required = T("WorldServer.WorldServerHost").GetMethod("RequiredModFeatureForPacket", V5Static);
        void Requires(string message, string feature) =>
            Assert(required.Invoke(null, new[] { Enum.Parse(T("Net.MsgType"), message) }).ToString() == feature,
                "missing WorldServer feature: " + message);
        Requires("BoatColorState", "BoatColors"); Requires("TarpState", "TentandPlank");
        Requires("KeepsakeState", "SailorsKeepsakes"); Requires("PlayerHomeState", "PlayerHome");
        Requires("LeopardState", "Leopard");
    });

    private static void TestDedicatedWorldDispatchGuards()
    {
        VerifyWorldDispatchProjections();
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
        Assert(direct.Body.Instructions.Where(i => i.Operand is MethodReference).All(i => Called(i, "OnGameMessage")) &&
            CallIndex(direct, "OnGameMessage") >= 0 && CallIndex(active, "get_IsActive") >= 0 &&
            CallIndex(active, "IsServerPeer") > CallIndex(active, "get_IsActive") &&
            (CallIndex(peer, "ReferenceEquals") >= 0 || peer.Body.Instructions.Any(i => i.OpCode == OpCodes.Ceq)) && peer.Body.Instructions.Any(i => i.Operand is FieldReference field && field.Name == "_serverPeer"),
            "only the active session's exact original peer may authorize a Dedicated callback");

        var dispatch = Find("CoopBehaviour", "OnGameMessage");
        Assert(dispatch.Body.Instructions.First(i => i.Operand is MethodReference).Operand is MethodReference first &&
            first.Name == "IsCurrentDedicatedDispatch" && GuardPrecedes(dispatch, first.Name, "TryReceiveWorldPause") &&
            CallIndex(dispatch, "get_Net") < 0 && CallIndex(dispatch, "CanPeerExchangeItems") < 0 &&
            CallIndex(dispatch, "HasPeerModFeature") < 0,
            "direct and deferred messages must share one early WorldServer gate, without a Classic peer or feature fallback");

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
