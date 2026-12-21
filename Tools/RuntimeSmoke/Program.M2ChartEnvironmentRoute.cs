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
            var ingress = chartType.GetMethod("AcceptCursorIngress", hidden);
            bool AcceptsCursor(object peer) => (bool)ingress.Invoke(chart, new[] { cursor, peer });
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
                Assert(!FollowsWeather(), "a current Dedicated bubble leader does not smooth the follower wind cache");
                Phase("Failed");
                coopType.GetField("_loadedDedicatedWorldCopy", hidden).SetValue(coop, true);
                Assert(!FollowsWeather() && !AcceptsCursor(current), "detached WorldServer copy cannot inherit a legacy role");
            }
            finally { active.SetValue(null, previous); }
        });
    }
}
