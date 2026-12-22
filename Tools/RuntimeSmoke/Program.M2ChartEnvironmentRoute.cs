using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyM2ChartEnvironmentRoute()
    {
        using var module = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var types = module.MainModule.Types;
        var awake = types.Single(t => t.Name == "CoopBehaviour").Methods.Single(m => m.Name == "Awake");
        foreach (var name in new[] { "ChartSync", "EnvironmentSync" })
        {
            var site = awake.Body.Instructions.Single(i => i.OpCode.Code == Code.Newobj &&
                i.Operand is MethodReference m && m.DeclaringType.Name == name);
            var ctor = (MethodReference)site.Operand;
            var clock = name == "ChartSync" ? site.Previous : site.Previous.Previous;
            Assert(clock.Operand is MethodReference load && load.Name == "get_SessionClock" &&
                ctor.Parameters[0].ParameterType.Name == "NetClock" &&
                (name == "ChartSync" ? ctor.Parameters.Count == 1 :
                    ctor.Parameters.Count == 2 && site.Previous.OpCode.Code == Code.Ldnull),
                name + " must compose the real clock without supplying a Classic carrier");
        }

        var chartClass = types.Single(t => t.Name == "ChartSync");
        Assert(!chartClass.Fields.Any(f => f.FieldType.Name == "CoopNet") &&
            chartClass.Methods.Single(m => m.IsConstructor && !m.IsStatic).Parameters.Single().ParameterType.Name == "NetClock" &&
            !chartClass.Methods.Any(m => m.Name == "get_ClassicHost"), "No Classic chart transport remains");
        var gate = chartClass.Methods.Single(m => m.Name == "LocalDeck");
        Assert(gate.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().Any(c => c.Name == "TryPublicDeckChart") &&
            gate.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().Any(c => c.Name == "TryGetKnownVesselState"),
            "A native deck chart still needs exact public item custody and a current vessel");

        WithRuntimeAssembly(asm =>
        {
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            Type Runtime(string s) => asm.GetType("SailwindCoop.Runtime." + s, true);
            Type Sync(string s) => asm.GetType("SailwindCoop.Sync." + s, true);
            Type Wire(string s) => asm.GetType("SailwindCoop.Net." + s, true);
            var coopType = Runtime("CoopBehaviour");
            var active = coopType.GetProperty("Instance");
            var previous = active.GetValue(null);
            var coop = FormatterServices.GetUninitializedObject(coopType);
            var authType = Sync("CoopSessionContext");
            var auth = Activator.CreateInstance(authType);
            coopType.GetProperty("Authority").SetValue(coop, auth);
            var clientType = Runtime("DedicatedClientSession");
            var client = Activator.CreateInstance(clientType, auth, null, null, null);
            coopType.GetProperty("Dedicated").SetValue(coop, client);
            var state = clientType.GetProperty("State");
            void Phase(string name) => state.SetValue(client, Enum.Parse(state.PropertyType, name));
            var peerField = clientType.GetField("_serverPeer", hidden);
            var current = FormatterServices.GetUninitializedObject(peerField.FieldType);
            var stale = FormatterServices.GetUninitializedObject(peerField.FieldType);
            peerField.SetValue(client, current);
            var envType = Sync("EnvironmentSync");
            var environment = FormatterServices.GetUninitializedObject(envType);
            var classicType = Wire("CoopNet");
            var explicitClassic = FormatterServices.GetUninitializedObject(classicType);
            var role = classicType.GetProperty("Role");
            role.SetValue(explicitClassic, Enum.Parse(role.PropertyType, "Client"));
            envType.GetField("_legacyTransport", hidden).SetValue(environment, explicitClassic);
            var receive = envType.GetMethod("ReceivesEnvironment", hidden);
            bool FollowsWeather() => (bool)receive.Invoke(environment, null);

            var chartType = Sync("ChartSync");
            var chart = FormatterServices.GetUninitializedObject(chartType);
            var chartTypeMsg = Wire("ChartCursorMsg");
            var cursor = Activator.CreateInstance(chartTypeMsg);
            var actor = chartTypeMsg.GetField("ActorNetId");
            actor.SetValue(cursor, 23u);
            var ingress = chartType.GetMethod("AcceptCursorIngress", BindingFlags.Static | BindingFlags.NonPublic);
            bool AcceptsCursor(object peer) => (bool)ingress.Invoke(null, new[] { cursor, peer });
            var docType = chartType.GetNestedType("Document", BindingFlags.NonPublic);
            var doc = Activator.CreateInstance(docType, true);
            void Witness(string f, object value) => docType.GetField(f, hidden).SetValue(doc, value);
            var retain = chartType.GetMethod("CanPublishRetainedChart", hidden);
            bool CanPublishRetained() => (bool)retain.Invoke(chart, new[] { doc });
            Witness("LocallyAuthored", true);
            Witness("AuthorSession", 120UL);
            Witness("AuthorBubble", 3u);
            Witness("AuthorEpoch", 15u);
            clientType.GetProperty("SessionId").SetValue(client, 120UL);
            try
            {
                active.SetValue(null, coop);
                Phase("Idle");
                Assert(FollowsWeather() && !AcceptsCursor(current),
                    "explicit Classic weather compatibility remains available only outside WorldServer");
                Phase("CheckingMods");
                Assert(!FollowsWeather() && !AcceptsCursor(current), "checking mods cannot use the old weather or cursor route");
                Phase("Playing");
                Assert(!AcceptsCursor(current), "provisional Playing has no live chart route");
                clientType.GetField("_joinCommitted", hidden).SetValue(client, true);
                var connectionState = peerField.FieldType.GetProperty("ConnectionState").PropertyType;
                peerField.FieldType.GetFields(hidden | BindingFlags.Public).Single(f => f.FieldType == connectionState)
                    .SetValue(current, Enum.Parse(connectionState, "Connected"));
                Assert(FollowsWeather() && AcceptsCursor(current) && !AcceptsCursor(stale) && !AcceptsCursor(null) &&
                    (uint)actor.GetValue(cursor) == 23u, "only the selected WorldServer route can project the unchanged cursor actor");
                authType.GetField("_hasBubbleAssignment", hidden).SetValue(auth, true);
                authType.GetField("_localNetId", hidden).SetValue(auth, 17u);
                authType.GetField("_leaderNetId", hidden).SetValue(auth, 17u);
                authType.GetField("_activeBubbleId", hidden).SetValue(auth, 3u);
                authType.GetField("_activeBubbleEpoch", hidden).SetValue(auth, 15u);
                Assert(!FollowsWeather() && CanPublishRetained(),
                    "Only the live author on the matching WorldServer scope may reissue a retained chart");
                authType.GetField("_activeBubbleEpoch", hidden).SetValue(auth, 16u);
                Assert(!CanPublishRetained(), "Authority transfer does not publish an old chart as the current revision");
                authType.GetField("_activeBubbleEpoch", hidden).SetValue(auth, 15u);
                clientType.GetProperty("SessionId").SetValue(client, 121UL);
                Assert(!CanPublishRetained(), "Rejoining cannot publish a chart retained from a prior session");
                Phase("Failed");
                coopType.GetField("_loadedDedicatedWorldCopy", hidden).SetValue(coop, true);
                Assert(!FollowsWeather() && !AcceptsCursor(current), "detached WorldServer copy cannot inherit a legacy role");
            }
            finally { active.SetValue(null, previous); }
        });
    }

    private static void VerifyNativeChartSaveContract()
    {
        using var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath());
        var types = game.MainModule.Types.ToDictionary(t => t.Name);
        Assert(types["SavePrefabData"].Fields.Any(f => f.Name == "chartData" && f.FieldType.Name == "ChartData"),
            "Native chart data remains attached to its own item");
        foreach (string name in new[] { "tempLine", "lines", "points" })
            Assert(types["ChartData"].Fields.Any(f => f.Name == name), name + " missing");
        Assert(types["MapChart"].Fields.Any(f => f.Name == "originalParent" && f.FieldType.Name == "Transform") &&
            types["MapChart"].Methods.Single(m => m.Name == "OnActivate").Parameters.Single().ParameterType.Name == "Vector3",
            "Native chart visibility keeps its parent and final input hook");
        Assert(types["SaveablePrefab"].Methods.Single(m => m.Name == "PrepareSaveData").Body.Instructions.Any(i =>
            i.Operand is FieldReference field && field.Name == "chartData" && i.OpCode.Code == Code.Stfld),
            "Native committed chart points still enter the individual item's save record");
    }
}
