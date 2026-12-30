using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2NpcHorizonRoute()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var type = plugin.MainModule.Types.Single(t => t.Name == "NpcBoatPatches");
        var method = type.Methods.Single(m => m.Name == "PostDistanceCheck");
        var calls = method.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().ToList();
        bool Calls(string owner, string name) =>
            calls.Any(m => m.DeclaringType.Name == owner && m.Name == name);
        var getFresh = type.Methods.Single(m => m.Name == "GetFreshRemotePositions");
        var freshCalls = getFresh.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().ToList();
        Assert(!Calls("CoopBehaviour", "get_Net") &&
            Calls("CoopBehaviour", "get_Players") &&
            Calls("SessionGateway", "IsBubbleLeader") &&
            Calls("NpcBoatPatches", "GetFreshRemotePositions") &&
            freshCalls.Any(m => m.DeclaringType.Name == "PlayerSync" && m.Name == "CollectFreshRemotePositions"),
            "NPC horizon extension must use bubble leader authority (IsGameplayConnected) and fresh remote positions without a Classic carrier");
        Assert(calls.FindIndex(m => m.Name == "IsBubbleLeader") <
               calls.FindIndex(m => m.Name == "GetFreshRemotePositions"),
            "the native activation radius must not consult detached remote positions");

        var keepActive = type.Methods.Single(m => m.Name == "UpdateNpcHorizonVisibility");
        var keepCalls = keepActive.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().ToList();
        Assert(!keepCalls.Any(m => m.DeclaringType.Name == "CoopBehaviour" && m.Name == "get_Net") &&
            keepCalls.Any(m => m.DeclaringType.Name == "SessionGateway" && m.Name == "IsBubbleLeader") &&
            keepCalls.Any(m => m.DeclaringType.Name == "NpcBoatPatches" && m.Name == "GetFreshRemotePositions") &&
            keepCalls.FindIndex(m => m.Name == "IsBubbleLeader") <
                keepCalls.FindIndex(m => m.Name == "GetFreshRemotePositions"),
            "NPC SetHidden keep-awake must require bubble leader authority before consulting remote positions");

        var prefix = type.Methods.Single(m => m.Name == "PreUpdateKinematic");
        var checks = prefix.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().ToList();
        bool Guard(string owner, string name) => checks.Any(m => m.DeclaringType.Name == owner && m.Name == name);
        int published = checks.FindIndex(m => m.DeclaringType.Name == "CoopBehaviour" && m.Name == "get_IsDedicatedPlaying");
        Assert(published >= 0 && published < checks.FindIndex(m => m.Name == "get_transform") &&
            !Guard("CoopBehaviour", "get_Net") && !checks.Any(m => m.DeclaringType.Name == "CoopNet") &&
            Guard("NpcBoatSync", "IsSlaved") && Guard("BetterNpcBoatsCompat", "IsSlaved") &&
            Guard("FarBoatRenderer", "DrivesBody") && Guard("BoatSync", "DrivesBody"),
            "before the native horizon/body is accessed, require the published WorldServer; suppress physics only for its driven copies");
    }

    private static void VerifyM2WavePhasePublisher()
    {
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var root = assembly.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var session = assembly.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            var context = assembly.GetType("SailwindCoop.Sync.CoopSessionContext", true);
            var coop = FormatterServices.GetUninitializedObject(root);
            var select = root.GetMethod("WavePhasePublisher", all);
            Assert(select != null, "the wave step has no Classic broadcaster; the sender must be the current leader link");
            object Publisher() => select.Invoke(coop, null);
            Assert(Publisher() == null, "Solo cannot publish wave phases");

            foreach (bool embedded in new[] { false, true })
            {
                var authority = Activator.CreateInstance(context);
                var client = Activator.CreateInstance(session, authority, null, null, null);
                void Field(string n, object v) => session.GetField(n, all).SetValue(client, v);
                void Set(string n, object v) => session.GetProperty(n, all).SetValue(client, v);
                var phase = session.GetProperty("State");
                void Phase(string n) => phase.SetValue(client, Enum.Parse(phase.PropertyType, n));
                void Assignment(uint epoch, uint leader, uint local) => context.GetMethod("ApplyBubbleAssign").Invoke(authority,
                    new object[] { 1u, epoch, leader, local, Array.Empty<ushort>(), Array.Empty<ushort>(), true });

                var peerSlot = session.GetField("_serverPeer", all);
                var peer = FormatterServices.GetUninitializedObject(peerSlot.FieldType);
                var connection = peerSlot.FieldType.GetProperty("ConnectionState").PropertyType;
                peerSlot.FieldType.GetFields(all).Single(f => f.FieldType == connection).SetValue(peer, Enum.Parse(connection, "Connected"));
                var dedicated = root.GetProperty("Dedicated");
                dedicated.SetValue(coop, client);
                Set("IsLocalEmbeddedOwner", embedded);
                Set("AssignedNetId", 7u);
                peerSlot.SetValue(client, peer);
                Assignment(1, 7, 7);
                Phase("LoadingBootstrap");
                Assert(Publisher() == null, "a leader assignment before world publication is not a phase sender");
                Phase("Playing");
                Assert(Publisher() == null, "provisional Playing is not permission");
                Field("_joinCommitted", true);
                Assert(ReferenceEquals(Publisher(), client), "the published local leader sends through exactly its own link");
                Field("_projectingScopedJoin", true);
                Assert(Publisher() == null, "a provisional replay cannot write phases");
                Field("_projectingScopedJoin", false);
                Assignment(2, 8, 7);
                Assert(Publisher() == null, "a published follower does not author wave phases after handoff");
                Assignment(3, 8, 8);
                Assert(Publisher() == null, "the leader assignment of another actor is not this connection's grant");
                Assignment(4, 7, 7);
                peerSlot.SetValue(client, null);
                Assert(Publisher() == null, "a physically disconnected link cannot use its retained leader assignment");
                peerSlot.SetValue(client, peer);
                context.GetMethod("Reset").Invoke(authority, null);
                Assert(Publisher() == null, "a connected session with no assignment does not publish");
                Assignment(5, 7, 7);
                dedicated.SetValue(coop, null);
                Assert(Publisher() == null, "a removed session does not lend a grant to the next world");
            }
        });
    }
}