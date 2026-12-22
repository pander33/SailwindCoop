using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2PlayerBeltRoute()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = plugin.MainModule;
        var belt = module.GetType("SailwindCoop.Sync.PlayerBelt");
        var awake = module.GetType("SailwindCoop.Runtime.CoopBehaviour").Methods.Single(m => m.Name == "Awake");
        var liveConstructor = awake.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
            .Single(m => m.Name == ".ctor" && m.DeclaringType.FullName == belt.FullName);
        Assert(liveConstructor.Parameters.Count == 1 && liveConstructor.Parameters[0].ParameterType.Name == "PlayerSync",
            "production belt visuals must not own the Classic transport");

        MethodDefinition Find(string name) => belt.Methods.Single(m => m.Name == name);
        static bool Calls(MethodDefinition method, string type, string name) =>
            method.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
                .Any(m => m.DeclaringType.Name == type && m.Name == name);

        var inbound = Find("OnBeltState");
        Assert(Calls(inbound, "SessionGateway", "IsFromServer") &&
            belt.Fields.All(f => f.FieldType.Name != "CoopNet") &&
            belt.Methods.Where(m => m.IsConstructor).All(m => m.Parameters.All(p => p.ParameterType.Name != "CoopNet")) &&
            Calls(inbound, "SessionGateway", "LocalNetId"),
            "Dedicated catch-up and play must require the actual server peer and cannot consult a Classic roster");
        var outbound = Find("SendLocal");
        Assert(Calls(outbound, "SessionGateway", "IsGameplayConnected") && Calls(outbound, "SessionGateway", "LocalNetId") && Calls(outbound, "SessionGateway", "Send") &&
            Calls(Find("Tick"), "SessionGateway", "IsConnected"),
            "local periodic belt publication must use the current route and actor");
        Assert(!Calls(Find("LatePlaceLocal"), "SessionGateway", "IsConnected"),
            "single-player local third-person belt rendering remains independent of the network");

        WithRuntimeAssembly(asm =>
        {
            var type = asm.GetType(belt.FullName, true);
            var singleton = type.GetProperty("Instance");
            var previous = singleton.GetValue(null);
            var coopType = asm.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var coop = coopType.GetProperty("Instance");
            var oldCoop = coop.GetValue(null);
            try
            {
                coop.SetValue(null, null);
                var ctor = type.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
                    .Single(c => c.GetParameters().Length == 1);
                var sync = ctor.Invoke(new object[] { null });
                const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
                var typeMsg = asm.GetType("SailwindCoop.Net.BeltStateMsg", true);
                var message = Activator.CreateInstance(typeMsg);
                var capacity = (int)typeMsg.GetField("Slots").GetRawConstantValue();
                var nonempty = new int[capacity]; nonempty[0] = 37;
                var empty = new int[capacity];
                typeMsg.GetField("NetId").SetValue(message, 42u);
                typeMsg.GetField("Prefabs").SetValue(message, nonempty);
                var views = (IDictionary)type.GetField("_views", hidden).GetValue(sync);
                void Apply(object origin) => type.GetMethod("OnBeltState").Invoke(sync, new[] { message, origin });
                Apply(null);
                Assert(views.Count == 0, "a detached belt callback must not create a projected inventory view");

                var host = FormatterServices.GetUninitializedObject(coopType);
                var clientType = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
                var auth = Activator.CreateInstance(asm.GetType("SailwindCoop.Sync.CoopSessionContext", true));
                var client = Activator.CreateInstance(clientType, auth, null, null, null);
                var peerField = clientType.GetField("_serverPeer", hidden);
                var current = FormatterServices.GetUninitializedObject(peerField.FieldType);
                var stale = FormatterServices.GetUninitializedObject(peerField.FieldType);
                var state = clientType.GetProperty("State");
                peerField.SetValue(client, current);
                coopType.GetProperty("Dedicated").SetValue(host, client);
                coop.SetValue(null, host);
                state.SetValue(client, Enum.Parse(state.PropertyType, "WaitingCatchUp"));
                Apply(stale);
                Assert(views.Count == 0, "a late packet from a replaced server route must not reach the belt");
                Apply(current);
                Assert(views.Count == 1, "the current WorldServer baseline is accepted while catching up");
                var projection = views[42u];
                var projected = (int[])projection.GetType().GetField("Prefabs").GetValue(projection);
                Assert(projected.SequenceEqual(nonempty), "remote belt retains the item in the published slot");
                typeMsg.GetField("Prefabs").SetValue(message, empty);
                Apply(stale);
                Assert(projected.SequenceEqual(nonempty), "a stale clear must not erase a current belt");
                Apply(current);
                Assert(projected.SequenceEqual(empty), "a current all-empty snapshot removes the last item");

                type.GetMethod("SendLocal", hidden).Invoke(sync, new object[] { 10f });
                Assert(!(bool)type.GetField("_sentOnce", hidden).GetValue(sync) &&
                    (float)type.GetField("_scanTimer", hidden).GetValue(sync) == 0f,
                    "catch-up cannot consume or throttle the first published gameplay snapshot");
                bool Due(int[] slots, byte lit = 0) => (bool)type.GetMethod("SnapshotDue", hidden)
                    .Invoke(sync, new object[] { slots, lit });
                Assert(Due(empty), "initial empty belt still publishes");
                type.GetField("_sentOnce", hidden).SetValue(sync, true);
                type.GetField("_repeatTimer", hidden).SetValue(sync, 4.99f);
                Assert(!Due(empty) && Due(nonempty) && Due(empty, 1),
                    "no extra unchanged broadcast; item and lighting changes publish immediately");
                type.GetField("_repeatTimer", hidden).SetValue(sync, 5f);
                Assert(Due(empty), "late bubble peers must receive an empty baseline without a new item change");

                var scan = type.GetMethod("TryScanLocalSlots", BindingFlags.Static | BindingFlags.NonPublic);
                var native = asm.GetReferencedAssemblies().Single(x => x.Name == "Assembly-CSharp");
                var slotsField = Assembly.Load(native).GetType("GPButtonInventorySlot", true).GetField("inventorySlots");
                var originalSlots = slotsField.GetValue(null);
                try
                {
                    slotsField.SetValue(null, null);
                    object[] scanArgs = { new int[capacity], (byte)0 };
                    Assert(!(bool)scan.Invoke(null, scanArgs), "uninitialized game slots are not an empty belt");
                }
                finally { slotsField.SetValue(null, originalSlots); }
            }
            finally
            {
                coop.SetValue(null, oldCoop);
                singleton.SetValue(null, previous);
            }
        });
    }
}
