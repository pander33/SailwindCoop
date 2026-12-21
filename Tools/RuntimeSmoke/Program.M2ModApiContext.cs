using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2ModApiContext()
    {
        using var module = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var bridgeIl = module.MainModule.GetType("SailwindCoop.ModApi.CoopModApiBridgeEntry").Methods
            .Single(method => method.Name == "IsConsumableNetworkGame");
        var runtimeIl = module.MainModule.GetType("SailwindCoop.ModApi.ModApiRuntime").Methods
            .Single(method => method.Name == "get_IsSoloWorld");
        bool Calls(MethodDefinition method, string type, string name) => method.Body.Instructions.Any(
            instruction => instruction.Operand is MethodReference call && call.DeclaringType.Name == type &&
                           call.Name == name);
        Assert(Calls(bridgeIl, "ModApiRuntime", "get_IsSoloWorld") &&
               Calls(runtimeIl, "CoopBehaviour", "get_HasModMultiplayerWorldContext"),
            "the SDK and regular mod authority must share the exact production context");

        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags allStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            var coopType = assembly.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var active = coopType.GetProperty("Instance");
            var previousCoop = active.GetValue(null);
            var coop = FormatterServices.GetUninitializedObject(coopType);
            var context = coopType.GetProperty("HasModMultiplayerWorldContext", privateInstance);
            var sessionType = assembly.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            var session = FormatterServices.GetUninitializedObject(sessionType);
            var state = sessionType.GetProperty("State");
            var runtime = assembly.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
            var sessionActive = runtime.GetField("_sessionActiveFlag", allStatic);
            var startEmitted = runtime.GetField("_sessionStartedEmitted", allStatic);
            var previousActive = sessionActive.GetValue(null);
            var previousEmitted = startEmitted.GetValue(null);
            var topology = runtime.GetMethod("WorldServerTopology", allStatic);
            var consumables = assembly.GetType("SailwindCoop.ModApi.CoopModApiBridgeEntry", true)
                .GetMethod("IsConsumableNetworkGame");
            void Phase(string name) => state.SetValue(session, Enum.Parse(state.PropertyType, name));
            void Flag(string name, bool value) => coopType.GetField(name, privateInstance).SetValue(coop, value);
            bool NetworkContext() => (bool)context.GetValue(coop);
            bool SessionPublished() => Convert.ToByte(topology.Invoke(null, new[] { state.GetValue(session), (object)false })) != 0;
            void Protected(string stage) => Assert(NetworkContext() && !SessionPublished(), stage);

            try
            {
                sessionActive.SetValue(null, false);
                startEmitted.SetValue(null, false);
                active.SetValue(null, null);
                Assert((bool)consumables.Invoke(null, new object[] { "test.fixture" }),
                    "bridge must not authorize native consumables before root exists");
                // Managed roots have no native Unity object identity. Execute the real root context and
                // separate public topology classifier, without pretending this fixture is a live component.
                coopType.GetField("_loadedDedicatedWorldId", privateInstance).SetValue(coop, "");
                Assert(!NetworkContext(), "true Solo must not require CoopNet");
                coopType.GetProperty("Dedicated").SetValue(coop, session);
                foreach (string phase in new[] { "Connecting", "WaitingCatchUp", "WaitingLiveGrant", "Playing" })
                {
                    Phase(phase);
                    Protected(phase + " before the public Mod API session grant is not Solo");
                }
                Phase("Idle");
                Flag("_loadedDedicatedWorldCopy", true);
                Protected("a disconnected borrowed world cannot run native Solo consumables");
                Flag("_loadedDedicatedWorldCopy", false);
                Flag("_dedicatedSlotSaved", true);
                Protected("an outstanding staged-slot restore must keep Solo effects fenced");
                Flag("_dedicatedSlotSaved", false);
                Flag("_inHostWorldCopy", true);
                Protected("detached legacy world copies also keep their existing guard");
                Flag("_inHostWorldCopy", false);
                Assert(!NetworkContext() && !SessionPublished(), "after teardown Solo is usable again");

                Phase("Playing");
                sessionActive.SetValue(null, true);
                startEmitted.SetValue(null, true);
                Assert(NetworkContext() && SessionPublished(), "a published dedicated session must still use the network API");
            }
            finally
            {
                startEmitted.SetValue(null, previousEmitted);
                sessionActive.SetValue(null, previousActive);
                active.SetValue(null, previousCoop);
            }
        });
    }
}