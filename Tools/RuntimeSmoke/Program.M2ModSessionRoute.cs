using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2ModSessionRoute()
    {
        VerifyNegotiatedWorldServerFeatureLifetime();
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
        var session = plugin.MainModule.Types.Single(t => t.Name == "DedicatedClientSession");
        var hello = session.Methods.Single(m => m.Name == "HandleHelloExtAck");
        var grant = session.Methods.Single(m => m.Name == "ApplyWorldServerModGrant");
        var helloCalls = hello.Body.Instructions.Select(i => (i.Operand as MethodReference)?.Name).ToList();
        int n = helloCalls.IndexOf("ApplyWorldServerModGrant");
        Assert(modReset >= 0 && stop > modReset && mirrorClear < 0 && !Calls(hello, "set_HostModFeatures") &&
            n > helloCalls.LastIndexOf("HasRequiredDedicatedProfileFlags") && helloCalls.LastIndexOf("HasRequiredDedicatedProfileFlags") >= 0 &&
            n < helloCalls.IndexOf("OnHelloExtAck") && Calls(grant, "set_EffectiveModFeatures"),
            "only the accepted WorldServer hello grants features before bootstrap");
        var connectReset = session.Methods.Single(m => m.Name == "ResetPerConnectSessionFields");
        Assert(Calls(connectReset, "set_EffectiveModFeatures") &&
            Calls(session.Methods.Single(m => m.Name == "ConnectCore"), "ResetPerConnectSessionFields") &&
            Calls(session.Methods.Single(m => m.Name == "PrepareEmbeddedRelayLocalSocket"), "ResetPerConnectSessionFields"),
            "UDP and Relay socket establishment retire the same session grant");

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
        // A version difference already accepted by the player must not stop an automatic reconnect.
        var manifest = mod.Methods.Single(m => m.Name == "HandleDedicatedManifest" || m.Name == "OnDedicatedManifest");
        Assert(manifest.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "IsAutomaticJoin") &&
            manifest.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_acceptedDifferences") &&
            awake.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "IsAutomaticJoin"),
            "an automatic reconnect must reuse the answer given to the same differences");
        var target = type.GetField("_coopTarget", privateInstance);
        var differences = type.GetMethod("DescribeDifferences", privateInstance);
        target.SetValue(sync, "0.19.0");
        string accepted = (string)differences.Invoke(sync, null);
        Assert(accepted == (string)differences.Invoke(sync, null), "the same differences keep one answer");
        target.SetValue(sync, "0.19.1");
        Assert(accepted != (string)differences.Invoke(sync, null), "another server version is a new question");
        setWaiting();
        var unknown = (System.Collections.Generic.List<string>)type.GetField("_unknownMods", privateInstance).GetValue(sync);
        foreach (int unknownCount in new[] { 0, 1 })
        foreach (string refusal in new[] { null, "a required mod is missing: " + new string('x', 30) + " " + new string('y', 30) })
        {
            unknown.Clear();
            if (unknownCount == 1) unknown.Add("Odd Weather 1.2");
            problem.SetValue(sync, refusal);
            object prompt = type.GetMethod("BuildView").Invoke(sync, null);
            var shown = ((string)prompt.GetType().GetField("ScrollText").GetValue(prompt)).Split('\n');
            Assert(shown.Length <= 4 && (refusal != null || shown.Any(l => l.Contains("server 0.19.1"))),
                "the scroll shows four lines and must not cut the advice: " + string.Join(" | ", shown));
        }
        problem.SetValue(sync, null);
        setWaiting();
        reads = 2;
        reset.Invoke(sync, null);
        tick.Invoke(sync, null);
        Assert(reads == 2 && phase.GetValue(sync).ToString() == "Idle" &&
            connection.GetValue(sync) == null, "reset must not keep or invoke the old route on the next session");
    }

    private static void VerifyNegotiatedWorldServerFeatureLifetime()
    {
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type Get(string name) => assembly.GetType("SailwindCoop." + name, true);
            var root = Get("Runtime.CoopBehaviour");
            var active = root.GetProperty("Instance");
            var before = active.GetValue(null);
            var coop = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(root);
            var clientType = Get("Runtime.DedicatedClientSession");
            var session = Activator.CreateInstance(clientType, Activator.CreateInstance(Get("Sync.CoopSessionContext")), null, null, null);
            var state = clientType.GetProperty("State");
            var features = clientType.GetProperty("EffectiveModFeatures");
            var applyGrant = clientType.GetMethod("ApplyWorldServerModGrant", Instance);
            var reset = clientType.GetMethod("ResetPerConnectSessionFields", Instance);
            var rosterType = Get("Net.CrewRosterStateMsg");
            var receiveRoster = clientType.GetMethod("HandleCrewRosterState", Instance);
            var available = Get("Sync.SessionGateway").GetMethod("HasRemoteModFeature", Static);
            var ackType = Get("Net.HelloExtAckMsg");
            object Feature(string name) => Enum.Parse(features.PropertyType, name);
            ulong Mask(string name) => Convert.ToUInt64(Feature(name));
            bool Has(string name) => (bool)available.Invoke(null, new[] { Feature(name) });
            var loading = Assembly.Load("Assembly-CSharp").GetType("GameState", true).GetField("currentlyLoading", Static);
            object oldLoading = loading.GetValue(null);
            void Reset() => reset.Invoke(session, null);
            void Grant(string name, bool continuation)
            {
                object ack = Activator.CreateInstance(ackType);
                var receiptOffer = (ulong)Get("Net.HelloExtMsg").GetField("LegacyRefitReceiptOffer", Static).GetRawConstantValue();
                ackType.GetField("EffectiveModFeatures").SetValue(ack, Mask(name) | Mask("EoMarketContinuation124") | receiptOffer);
                uint market = Convert.ToUInt32(Enum.Parse(Get("Net.HelloExtServerFlags"), "EoMarketSettings"));
                ackType.GetField("ServerFlags").SetValue(ack, continuation ? market : 0u);
                applyGrant.Invoke(session, new[] { ack });
            }
            try
            {
                loading.SetValue(null, true); // no native save-slot access in this lifecycle fixture
                active.SetValue(null, coop);
                root.GetProperty("Dedicated").SetValue(coop, session);
                state.SetValue(session, Enum.Parse(state.PropertyType, "Handshaking"));
                Assert(!Has("SharedMarkets"), "a fresh connection has no feature grant");
                Grant("SharedMarkets", true);
                Assert(Has("SharedMarkets") && Has("EoMarketContinuation124") && !Has("ShipyardExpansion") &&
                    Convert.ToUInt64(features.GetValue(session)) == (Mask("SharedMarkets") | Mask("EoMarketContinuation124")),
                    "the active WorldServer grant reaches the existing gameplay reader");
                var roster = Activator.CreateInstance(rosterType);
                var online = Get("Net.OnlinePlayerEntryDto");
                var player = Activator.CreateInstance(online);
                online.GetField("NetId").SetValue(player, 23u);
                online.GetField("Name").SetValue(player, "Old crew");
                var entries = Array.CreateInstance(online, 1);
                entries.SetValue(player, 0);
                rosterType.GetField("OnlinePlayers").SetValue(roster, entries);
                // Same-crew roster refresh: exercise the wire handler and reader, not Unity scene reprojection.
                clientType.GetProperty("LatestCrewRoster").SetValue(session, Activator.CreateInstance(rosterType));
                active.SetValue(null, null); // no native toast UI
                receiveRoster.Invoke(session, new[] { roster });
                active.SetValue(null, coop);
                string Name() => (string)Get("Sync.SessionGateway").GetMethod("GetPlayerName", Static).Invoke(null, new object[] { 23u });
                Assert(ReferenceEquals(roster, clientType.GetProperty("LatestCrewRoster").GetValue(session)) && Name() == "Old crew",
                    "the WorldServer roster reaches the gameplay name reader without a Classic peer table");
                Reset(); // the common reconnect boundary must be sufficient even after an incomplete previous cleanup
                state.SetValue(session, Enum.Parse(state.PropertyType, "Handshaking"));
                Assert(!Has("SharedMarkets") && !Has("EoMarketContinuation124") &&
                    Convert.ToUInt64(features.GetValue(session)) == 0 && clientType.GetProperty("LatestCrewRoster").GetValue(session) == null && Name() == "Player #23",
                    "before the next grant neither a previous session's capabilities nor its crew roster may survive");
                Grant("ShipyardExpansion", false);
                Assert(!Has("SharedMarkets") && !Has("EoMarketContinuation124") && Has("ShipyardExpansion") &&
                    Convert.ToUInt64(features.GetValue(session)) == Mask("ShipyardExpansion"),
                    "only the second grant applies; market continuation still requires the current server flag");
                clientType.GetMethod("Stop", Instance).Invoke(session, new object[] { "smoke", false, true });
                Assert(state.GetValue(session).ToString() == "Idle" && Convert.ToUInt64(features.GetValue(session)) == 0 &&
                    !Has("ShipyardExpansion"), "normal Dedicated shutdown retires the grant");
            }
            finally { active.SetValue(null, before); loading.SetValue(null, oldLoading); }
        });
    }
}
