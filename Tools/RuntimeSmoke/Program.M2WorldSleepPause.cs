using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void TestWorldServerSleepAndPause()
    {
        WithRuntimeAssembly(VerifyWorldServerSleepAndPause);
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        MethodDefinition Find(string type, string name) =>
            plugin.MainModule.Types.Single(t => t.Name == type).Methods.Single(m => m.Name == name);
        bool Calls(MethodDefinition m, string type, string method) => m.Body.Instructions.Any(i =>
            i.Operand is MethodReference r && r.DeclaringType.Name == type && r.Name == method);

        var awake = Find("CoopBehaviour", "Awake");
        foreach (string type in new[] { "SleepSync", "HostPauseSync" })
            Assert(awake.Body.Instructions.Any(i => i.Operand is MethodReference r &&
                r.DeclaringType.Name == type && r.Name == ".ctor" && r.Parameters.Count == 0),
                type + " must be composed without a Classic transport");
        var pause = Find("HostPauseSync", "Tick");
        Assert(Calls(Find("HostPauseSync", "RefreshFreeze"), "SessionGateway", "IsGameplayConnected") &&
            Calls(pause, "HostPauseSync", "RefreshFreeze") &&
            Calls(pause, "HostPauseSync", "UpdateControl"), "pause lock must follow a confirmed client and still restore");
        Assert(Calls(Find("HostPauseSync", "Clear"), "HostPauseSync", "UpdateControl"), "teardown still updates movement");
        Assert(Calls(Find("CoopBehaviour", "TeardownSession"), "HostPauseSync", "Clear") &&
            Calls(Find("CoopBehaviour", "TeardownSession"), "SleepSync", "Clear"),
            "session teardown must restore input/clock and retire sleep state");
    }

    private static void VerifyWorldServerSleepAndPause(Assembly asm)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        const BindingFlags gameStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type Runtime(string s) => asm.GetType("SailwindCoop.Runtime." + s, true);
        Type Sync(string s) => asm.GetType("SailwindCoop.Sync." + s, true);
        Type Wire(string s) => asm.GetType("SailwindCoop.Net." + s, true);

        var coopType = Runtime("CoopBehaviour");
        var activeInstance = coopType.GetProperty("Instance");
        var oldCoop = activeInstance.GetValue(null);
        var coop = FormatterServices.GetUninitializedObject(coopType);
        var authority = Activator.CreateInstance(Sync("CoopSessionContext"));
        var clientType = Runtime("DedicatedClientSession");
        var client = Activator.CreateInstance(clientType, authority, null, null, null);
        coopType.GetProperty("Dedicated").SetValue(coop, client);

        // Managed-only stand-ins: reference equality identifies the selected
        // server route, without opening a socket or invoking game code.
        var peerType = Type.GetType("LiteNetLib.NetPeer, LiteNetLib", true);
        var currentPeer = FormatterServices.GetUninitializedObject(peerType);
        var replacedPeer = FormatterServices.GetUninitializedObject(peerType);
        var connectionState = peerType.GetProperty("ConnectionState").PropertyType;
        var peerConnection = peerType.GetFields(hidden | BindingFlags.Public).Single(f => f.FieldType == connectionState);
        peerConnection.SetValue(currentPeer, Enum.Parse(connectionState, "Connected"));
        clientType.GetField("_serverPeer", hidden).SetValue(client, currentPeer);
        clientType.GetProperty("AssignedNetId").SetValue(client, 17u);
        var state = clientType.GetProperty("State");
        void Phase(string name) => state.SetValue(client, Enum.Parse(state.PropertyType, name));
        void SetCoopFlag(string name, bool value) => coopType.GetField(name, hidden).SetValue(coop, value);

        var gameType = Type.GetType("GameState, Assembly-CSharp", true);
        var playing = gameType.GetField("playing", gameStatic);
        var loading = gameType.GetField("currentlyLoading", gameStatic);
        object previousPlaying = playing.GetValue(null);
        object previousLoading = loading.GetValue(null);
        var sleepType = Sync("SleepSync");
        var sleepInstance = sleepType.GetProperty("Instance");
        var previousSleep = sleepInstance.GetValue(null);
        try
        {
            activeInstance.SetValue(null, coop);
            playing.SetValue(null, true);
            loading.SetValue(null, false);
            var sleep = Activator.CreateInstance(sleepType);
            var order = sleepType.GetField("_order", hidden).GetValue(sleep);
            order.GetType().GetMethod("BeginEntrance", hidden).Invoke(order, new object[] { 81u });
            uint Pending() => (uint)order.GetType().GetProperty("PendingEntrance", hidden).GetValue(order);
            var ackType = Wire("SleepStateMsg");
            var ack = Activator.CreateInstance(ackType);
            ackType.GetField("RequestId").SetValue(ack, 81u);
            void Receive(uint actor, object peer)
            {
                ackType.GetField("Requester").SetValue(ack, actor);
                sleepType.GetMethod("OnSleepState").Invoke(sleep, new[] { ack, peer });
            }

            var pauseType = Sync("HostPauseSync");
            var pause = Activator.CreateInstance(pauseType);
            var pauseMsgType = Wire("PauseStateMsg");
            var pauseState = Activator.CreateInstance(pauseMsgType);
            pauseMsgType.GetField("Reasons").SetValue(pauseState, Enum.Parse(Wire("WorldPauseReason"), "Manual"));
            pauseMsgType.GetField("Revision").SetValue(pauseState, 3u);
            pauseType.GetMethod("OnState", hidden).Invoke(pause, new[] { pauseState });
            pauseType.GetMethod("RestoreControlWhenReady", hidden).Invoke(pause, Array.Empty<object>());
            bool Frozen() => (bool)pauseType.GetProperty("Frozen").GetValue(pause);
            bool PendingRestore() => (bool)pauseType.GetProperty("HasPendingRestore", hidden).GetValue(pause);
            void TickPause(bool hold = false) => pauseType.GetMethod("RefreshFreeze", hidden).Invoke(pause, new object[] { hold });

            Phase("LoadingBootstrap");
            Receive(17, currentPeer);
            TickPause();
            Assert(Pending() == 81u && !Frozen() && PendingRestore(),
                "loading must not claim sleep acknowledgement or freeze movement; pending restore survives");

            Phase("Playing");
            clientType.GetProperty("SupportsScopedAuthorityV1", hidden).SetValue(client, true);
            Receive(17, currentPeer);
            TickPause();
            Assert(Pending() == 81u && !Frozen(),
                "temporary compatibility Playing is not a published scoped session");
            var attemptType = Runtime("DedicatedJoinAttempt");
            var attempt = Activator.CreateInstance(attemptType, hidden, null, new object[] { (Func<double>)(() => 100) }, null);
            clientType.GetField("_joinAttempt", hidden).SetValue(client, attempt);
            object InvokeJoin(string method, params object[] args) => attemptType.GetMethod(method, hidden).Invoke(attempt, args);
            var ticket = InvokeJoin("Begin");
            Assert((bool)InvokeJoin("TryRequestScene") && (bool)InvokeJoin("SceneLoaded", ticket) &&
                (bool)InvokeJoin("TryApplyCatchUp", ticket, null, null), "the fixture reached authenticated scoped projection");
            clientType.GetField("_projectingScopedJoin", hidden).SetValue(client, true);
            Receive(17, currentPeer);
            TickPause();
            Assert(Pending() == 0u && !Frozen(),
                "accepted onsen projection may reconcile its acknowledgement without starting a local lock");
            Assert((bool)InvokeJoin("RequestLiveGrant", ticket), "projection now waits for its live grant");
            clientType.GetField("_projectingScopedJoin", hidden).SetValue(client, false);
            order.GetType().GetMethod("BeginEntrance", hidden).Invoke(order, new object[] { 81u });
            clientType.GetField("_joinCommitted", hidden).SetValue(client, true);
            TickPause();
            Assert(!Frozen(), "commit without a scoped live grant cannot lock movement");
            clientType.GetField("_scopedLiveReceived", hidden).SetValue(client, true);
            Receive(17, replacedPeer);
            Receive(18, currentPeer);
            var bubbles = clientType.GetProperty("Bubbles").GetValue(client);
            bubbles.GetType().GetMethod("RunWithEnvelopeSender", hidden)
                .Invoke(bubbles, new object[] { 22u, (Action)(() => Receive(17, currentPeer)) });
            Assert(Pending() == 81u, "old source, another actor, or relay envelope cannot settle the local onsen request");
            SetCoopFlag("_fastReconnectInFlight", true);
            Receive(17, currentPeer);
            TickPause();
            Assert(Pending() == 81u && !Frozen(), "an unconfirmed replay must not settle or lock");
            SetCoopFlag("_fastReconnectInFlight", false);
            Receive(17, currentPeer);
            TickPause();
            Assert(Pending() == 0u && Frozen(), "the exact active server settles the assigned actor and applies its pause");
            pauseMsgType.GetField("Reasons").SetValue(pauseState, Enum.Parse(Wire("WorldPauseReason"), "None"));
            pauseMsgType.GetField("Revision").SetValue(pauseState, 2u);
            pauseType.GetMethod("OnState", hidden).Invoke(pause, new[] { pauseState });
            TickPause();
            Assert(Frozen(), "a stale revision cannot release the current server pause");

            Phase("Failed");
            SetCoopFlag("_loadedDedicatedWorldCopy", true);
            order.GetType().GetMethod("BeginEntrance", hidden).Invoke(order, new object[] { 81u });
            Receive(17, currentPeer);
            TickPause(hold: true);
            Assert(Pending() == 81u && !Frozen() && PendingRestore(),
                "failed/detached Dedicated copy cannot claim old state or retain the movement lock");
            pauseType.GetMethod("ResetState", hidden).Invoke(pause, Array.Empty<object>());
            Assert(!Frozen() && (uint)pauseType.GetProperty("Revision", hidden).GetValue(pause) == 0u,
                "teardown clears accepted pause and returns to a new session revision");
        }
        finally
        {
            sleepInstance.SetValue(null, previousSleep);
            activeInstance.SetValue(null, oldCoop);
            playing.SetValue(null, previousPlaying);
            loading.SetValue(null, previousLoading);
        }
    }
}
