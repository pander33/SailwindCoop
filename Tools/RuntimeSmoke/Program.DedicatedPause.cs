using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void TestDedicatedPauseParity()
    {
        VerifyPublishedWorldPauseRoute();
        // A leader can enter the server pause during a local origin shift and then resume
        // before the remainder of the unscaled settle window has elapsed.
        var clock = new WorldPauseClock();
        float scale = 1f;
        bool autoSync = true;
        clock.SetReasons(WorldPauseReason.Settling, ref scale, ref autoSync);
        clock.SetReasons(WorldPauseReason.Settling | WorldPauseReason.Manual, ref scale, ref autoSync);
        clock.SetReasons(WorldPauseReason.Settling, ref scale, ref autoSync);
        Assert(scale == 0f && !autoSync, "server resume ended the local hold early");
        clock.SetReasons(WorldPauseReason.None, ref scale, ref autoSync);
        Assert(scale == 1f && autoSync, "leader did not recover its clock after settling");

        var waitingBoat = new BoatPauseSnapshot();
        var leadingBoat = new BoatPauseSnapshot();
        Assert(leadingBoat.ShouldSend(true, 7u, 3u), "first eligible boat needs a stop pose");
        leadingBoat.MarkSent(7u, 3u);
        Assert(!waitingBoat.ShouldSend(false, 7u, 3u), "awaiting-handover hull must not publish");
        Assert(waitingBoat.ShouldSend(true, 7u, 3u) && !leadingBoat.ShouldSend(true, 7u, 3u),
            "an eligible hull must stop exactly once, even if it missed the global edge");
        waitingBoat.MarkSent(7u, 3u);
        Assert(!waitingBoat.ShouldSend(true, 7u, 3u) && !waitingBoat.ShouldSend(false, 7u, 3u) &&
            waitingBoat.ShouldSend(true, 7u, 3u), "hull returning after shipyard suspension needs a new pose");
        Assert(leadingBoat.ShouldSend(true, 7u, 4u) && leadingBoat.ShouldSend(true, 8u, 3u),
            "old stop cannot satisfy a new bubble assignment");
        leadingBoat = default;
        Assert(leadingBoat.ShouldSend(true, 7u, 3u), "resume/reset must clear the published stop");

        // Verify the compiled Unity entry points without running gameplay in the console.
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            MethodDefinition Find(string type, string name) =>
                plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop." + type).Methods.Single(m => m.Name == name);
            bool Calls(MethodDefinition m, string type, string name) =>
                m.Body.Instructions.Any(i => i.Operand is MethodReference r && r.DeclaringType.Name == type && r.Name == name);

            var boat = Find("Sync.BoatSync", "Tick");
            var pausedFlush = Find("Sync.BoatSync", "FlushPausedBoats");
            Assert(Calls(boat, "JoinPause", "get_Active") && Calls(boat, "HostPauseSync", "get_Frozen") &&
                Calls(boat, "BoatSync", "FlushPausedBoats") && Calls(boat, "BoatSync", "ClearPublishedPauseSnapshots") &&
                Calls(pausedFlush, "BoatPauseSnapshot", "ShouldSend") && Calls(pausedFlush, "BoatPauseSnapshot", "MarkSent") &&
                Calls(pausedFlush, "BoatSync", "EmitBoatState") && Calls(pausedFlush, "BoatSync", "NativeBodyVelocity") &&
                pausedFlush.Body.Instructions.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Stfld &&
                    i.Operand is FieldReference f && f.Name == "MotionRate" && i.Previous.OpCode == Mono.Cecil.Cil.OpCodes.Ldc_R4 &&
                    (float)i.Previous.Operand == 0f),
                "pause must publish one stationary pose per eligible vessel, including late arrivals");
            var hold = Find("Runtime.CoopBehaviour", "TickHostPause");
            Assert(Calls(hold, "CoopSessionContext", "get_IsBubbleLeader") && Calls(hold, "JoinPause", "SetManual") &&
                Calls(hold, "HostPauseSync", "Tick"), "leader pause omitted clock or input lock");
            var settle = Find("Sync.OriginCatchUp", "SettleHost");
            Assert(Calls(settle, "BubbleClientController", "SendNoticeToOtherMembers") &&
                Calls(settle, "CrestWaterSync", "OnHostOriginJump") && Calls(settle, "JoinPause", "HoldToSettle"),
                "leader must announce the offset and resend phases while settling");
            Assert(Calls(Find("Sync.CrestWaterSync", "OnWavePhases"), "OriginCatchUp", "TryGetHostOriginSteps"),
                "member must account for phases arriving before its origin shift");

            var toggle = Find("Runtime.CoopBehaviour", "ToggleWorldPause");
            var owner = Find("Runtime.EmbeddedHostController", "HasPublishedOwnerControls");
            var command = Find("Runtime.CoopBehaviour", "TrySendDedicatedAdminCommand");
            var run = Find("Runtime.CoopBehaviour", "TryRunWorldPause");
            Assert(Calls(command, "WorldPauseCommand", "TryGetArgument") && Calls(command, "CoopBehaviour", "TryRunWorldPause") &&
                Calls(run, "EmbeddedHostActionGateway", "TrySetWorldPaused") && Calls(run, "DedicatedClientSession", "SendAdminCommand") &&
                !Calls(run, "EmbeddedHostController", "get_AdminToken") &&
                Calls(owner, "EmbeddedHostController", "HasVerifiedPublishedCanonicalOwner") &&
                Calls(toggle, "CoopBehaviour", "SendDedicatedAdminCommand") && !Calls(toggle, "JoinPause", "SetManual") &&
                !Calls(toggle, "EmbeddedHostController", "get_AdminToken") && !Calls(toggle, "CoopNet", "Broadcast"),
                "pause must revalidate the canonical Embedded owner or use the remote operator, without forwarding a host token");
            var join = Find("Runtime.CoopMenuUI", "DrawSessionJoined");
            Assert(join.Body.Instructions.Any(i => i.Operand as string == "Admin token...") &&
                Calls(join, "CoopMenuUI", "DrawDedicatedAdminSection"), "joined operator has no admin token entry point");
            Assert(Calls(Find("Runtime.CoopMenuUI", "DrawDedicatedAdminSection"), "DedicatedClientSession", "set_EnteredAdminToken") &&
                Calls(Find("Runtime.CoopBehaviour", "get_CanUseWorldPause"), "DedicatedClientSession", "get_EnteredAdminToken") &&
                Calls(Find("Runtime.CoopBehaviour", "ToggleWorldPause"), "DedicatedClientSession", "get_EnteredAdminToken") &&
                Calls(Find("Runtime.DedicatedClientSession", "Stop"), "DedicatedClientSession", "StopCore") &&
                Calls(Find("Runtime.DedicatedClientSession", "EndLink"), "DedicatedClientSession", "StopCore") &&
                Calls(Find("Runtime.DedicatedClientSession", "StopCore"), "DedicatedClientSession", "set_EnteredAdminToken"),
                "F8 and Escape must share the session token and clear it on disconnect");
        }
    }
    private static void VerifyPublishedWorldPauseRoute()
    {
        WithRuntimeAssembly(plugin =>
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type R(string type) => plugin.GetType("SailwindCoop." + type, true);
            object Blank(Type type) => FormatterServices.GetUninitializedObject(type);
            object New(string name) => Activator.CreateInstance(R(name), nonPublic: true);
            object Get(object obj, string prop) => obj.GetType().GetProperty(prop, all).GetValue(obj);
            void Set(object obj, string prop, object value) => obj.GetType().GetProperty(prop, all).SetValue(obj, value);
            void Field(object obj, string name, object value) => obj.GetType().GetField(name, all).SetValue(obj, value);
            var coop = Blank(R("Runtime.CoopBehaviour"));
            var session = Activator.CreateInstance(R("Runtime.DedicatedClientSession"),
                New("Sync.CoopSessionContext"), null, null, null);
            var local = New("Sync.JoinPause");
            var remote = New("Sync.HostPauseSync");
            var reason = R("Net.WorldPauseReason");
            var packet = New("Net.PauseStateMsg");
            Field(packet, "Revision", 1u);
            Field(packet, "Reasons", Enum.Parse(reason, "Manual"));
            remote.GetType().GetMethod("OnState", all).Invoke(remote, new[] { packet });
            var clock = local.GetType().GetField("_clock", all).GetValue(local);
            clock.GetType().GetMethod("SetReasons", all).Invoke(clock, new object[] { Enum.Parse(reason, "Loading, Settling"), 1f, true });
            Set(coop, "HostPause", remote);
            Set(coop, "Pause", local);
            bool Can() => (bool)Get(coop, "CanUseWorldPause");
            bool Manual() => (bool)Get(coop, "ManualWorldPaused");
            int Reasons() => Convert.ToInt32(Get(coop, "WorldPauseReasons"));
            var game = Type.GetType("GameState, Assembly-CSharp", true);
            var playing = game.GetField("playing");
            var loading = game.GetField("currentlyLoading");
            var active = coop.GetType().GetProperty("Instance");
            var wasCoop = active.GetValue(null);
            var wasPlaying = playing.GetValue(null);
            var wasLoading = loading.GetValue(null);
            try
            {
                active.SetValue(null, coop);
                playing.SetValue(null, true);
                loading.SetValue(null, false);
                Assert(!Manual() && !Can() && Reasons() == 0, "Solo must not inherit pause from the departed world");
                Set(coop, "Dedicated", session);
                var phase = session.GetType().GetProperty("State");
                phase.SetValue(session, Enum.Parse(phase.PropertyType, "Playing"));
                Set(session, "SupportsScopedAuthorityV1", true);
                Set(session, "EnteredAdminToken", "test-token");
                var peer = Blank(typeof(LiteNetLib.NetPeer));
                var connection = typeof(LiteNetLib.ConnectionState);
                typeof(LiteNetLib.NetPeer).GetFields(all).Single(f => f.FieldType == connection)
                    .SetValue(peer, Enum.Parse(connection, "Connected"));
                Field(session, "_serverPeer", peer);
                Field(session, "_joinCommitted", true);
                Assert(!Manual() && !Can() && Reasons() == 0, "provisional scoped join exposed the old world pause");
                Field(session, "_scopedLiveReceived", true);
                Assert(Manual() && Can() && Reasons() == (int)(WorldPauseReason.Settling | WorldPauseReason.Manual),
                    "published token operator needs the server pause plus only its own settle reason");
                foreach (string pending in new[] { "_fastReconnectInFlight", "_fastReconnectFallbackPending" })
                {
                    Field(coop, pending, true);
                    Assert(!Can() && !Manual() && Reasons() == 0, "a queued reconnect cannot control the old world");
                    Field(coop, pending, false);
                }
                Set(session, "EnteredAdminToken", "");
                Assert(!Can(), "ordinary published guest cannot pause by default");
                var host = New("Runtime.EmbeddedHostController");
                foreach (string field in new[] { "_transport", "_host" })
                    Field(host, field, Blank(host.GetType().GetField(field, all).FieldType));
                Field(host, "_running", true);
                Set(coop, "EmbeddedHost", host);
                Assert(!Can(), "a different local Embedded host cannot authorize this remote guest");
                Set(session, "IsLocalEmbeddedOwner", true);
                Assert(!Can(), "a raw owner flag cannot replace the verified published owner link");
                coop.GetType().GetMethod("ToggleWorldPause", all).Invoke(coop, Array.Empty<object>());
                // Exercise both public UI routes, not just the command classifier. No editor token
                // or verified operator; a raw owner flag cannot supply its co-resident credential.
                Set(host, "AdminToken", "co-resident-only");
                bool TryAdmin(string subtype, string arg) => (bool)coop.GetType().GetMethod("TrySendDedicatedAdminCommand", all)
                    .Invoke(coop, new[] { Enum.Parse(R("Net.WorldAdminSubType"), subtype), arg, "" });
                var grammar = R("WorldServer.WorldPauseCommand");
                var classify = grammar.GetMethod("TryGetArgument", BindingFlags.Static | BindingFlags.NonPublic);
                var parse = grammar.GetMethod("TryGetIntent", BindingFlags.Static | BindingFlags.NonPublic);
                void CheckForm(string subtype, string text, string expected, bool valid, bool? target)
                {
                    object[] args = { Enum.Parse(R("Net.WorldAdminSubType"), subtype), text, null };
                    Assert((bool)classify.Invoke(null, args) == (expected != null), "pause classification: " + text);
                    if (expected == null) return;
                    Assert((string)args[2] == expected, "pause argument: " + text);
                    object[] intent = { args[2], null };
                    Assert((bool)parse.Invoke(null, intent) == valid && (bool?)intent[1] == target, "pause semantics: " + text);
                }
                foreach (string subtype in new[] { "None", "PauseToggle" })
                {
                    string Prefix(string arg) => subtype == "None" ? " PAuSe  " + arg : arg;
                    CheckForm(subtype, Prefix(""), "", true, null);
                    CheckForm(subtype, Prefix("on"), "on", true, true);
                    CheckForm(subtype, Prefix("TRUE "), "TRUE", true, true);
                    CheckForm(subtype, Prefix("Off"), "Off", true, false);
                    CheckForm(subtype, Prefix("false"), "false", true, false);
                    CheckForm(subtype, Prefix("toggle"), "toggle", false, null);
                    CheckForm(subtype, Prefix("on off"), "on off", false, null);
                }
                foreach (string cmd in new[] { "help pause", "paused", "mod-pause on", "pause\ton" })
                    CheckForm("None", cmd, null, false, null);
                CheckForm("StatusQuery", "pause", null, false, null);
                foreach (string command in new[] { "pause", " PAUSE  true ", "pause false", "pause toggle" })
                    Assert(!TryAdmin("None", command), "F8 must not send using a co-resident credential: " + command);
                foreach (string arg in new[] { "", "on", "false", "toggle" })
                    Assert(!TryAdmin("PauseToggle", arg), "typed pause must use the same permission gate: " + arg);
                Set(session, "IsLocalEmbeddedOwner", false);
                var roster = New("Net.CrewRosterStateMsg");
                Field(roster, "ViewerIsAdmin", true);
                Set(session, "LatestCrewRoster", roster);
                Assert(Can(), "a WorldServer roster admin can pause without entering a token");
                loading.SetValue(null, true);
                Assert(!Can(), "pause control is not available during a game load");
                loading.SetValue(null, false);
                // Teardown resets the snapshot before a reconnect publishes its (possibly lower) revision.
                remote.GetType().GetMethod("ResetState", all).Invoke(remote, new object[0]);
                var replacementPeer = Blank(typeof(LiteNetLib.NetPeer));
                typeof(LiteNetLib.NetPeer).GetFields(all).Single(f => f.FieldType == connection)
                    .SetValue(replacementPeer, Enum.Parse(connection, "Connected"));
                Field(session, "_serverPeer", replacementPeer);
                var dispatch = coop.GetType().GetMethod("DispatchDedicatedMessage", all);
                var type = Enum.Parse(R("Net.MsgType"), "PauseState");
                var receive = coop.GetType().GetMethod("TryReceiveWorldPause", all);
                void Deliver(object source, uint revision, string reasons, bool accepted = false)
                {
                    Field(packet, "Revision", revision);
                    Field(packet, "Reasons", Enum.Parse(reason, reasons));
                    // Rejected events must also return from the full dispatch without touching the Unity clock.
                    if (!accepted) dispatch.Invoke(coop, new[] { type, packet, source });
                    Assert((bool)receive.Invoke(coop, new[] { packet, source }) == accepted, "pause ingress authority");
                }
                Deliver(peer, 500u, "Manual");
                Assert(!Manual() && !(bool)Get(remote, "HasState"), "delayed state from the old session must not pause the replacement");
                var bubbles = Get(session, "Bubbles");
                Set(bubbles, "CurrentEnvelopeSenderNetId", 42u);
                Deliver(replacementPeer, 400u, "Manual");
                Assert(!(bool)Get(remote, "HasState"), "a player envelope cannot supply global pause state");
                Set(bubbles, "CurrentEnvelopeSenderNetId", 0u);
                // The raw host flag cannot make a different in-process clock authoritative.
                Set(session, "IsLocalEmbeddedOwner", true);
                Field(Get(host, "Host"), "_paused", true);
                Deliver(replacementPeer, 2u, "None", true);
                Assert((bool)Get(remote, "HasState") && !Manual() && (uint)Get(remote, "Revision") == 2u,
                    "the replacement server first baseline must win even at a lower revision");
                Set(session, "IsLocalEmbeddedOwner", false);
                Deliver(replacementPeer, 3u, "Manual", true);
                Assert(Manual(), "a current server pause must still apply");
                Deliver(peer, 999u, "None");
                Assert(Manual() && (uint)Get(remote, "Revision") == 3u, "a late old resume must not override the new server");
                // A local owner action can cause another command to start synchronously. Its local
                // feedback belongs in history, but only a real network receipt can settle that command.
                var history = Get(session, "AdminReplies");
                Assert((bool)history.GetType().GetMethod("TryBeginCommand", all).Invoke(history, new object[] { 4f, true }),
                    "expected an independent pending admin request");
                session.GetType().GetMethod("RecordCanonicalPauseReply", all).Invoke(session, new object[] { "Usage: pause [on|off]" });
                Assert((bool)Get(history, "CommandPending") && ((string[])history.GetType().GetMethod("Snapshot", all).Invoke(history, null))[0] ==
                    "Usage: pause [on|off]", "local help must not complete an unrelated outstanding wire command");
                Field(session, "_serverPeer", null);
                Assert(!Manual() && !Can() && Reasons() == 0, "link loss must hide the departed world pause immediately");
            }
            finally
            {
                active.SetValue(null, wasCoop);
                playing.SetValue(null, wasPlaying);
                loading.SetValue(null, wasLoading);
            }
        });
    }
}
