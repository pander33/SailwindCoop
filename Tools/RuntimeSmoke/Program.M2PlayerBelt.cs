using System.Linq;
using System.Reflection;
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
            Calls(inbound, "SessionGateway", "get_IsDedicatedActive") &&
            Calls(inbound, "SessionGateway", "LocalNetId"),
            "Dedicated catch-up and play must require the actual server peer and cannot consult a Classic roster");
        var outbound = Find("SendLocal");
        Assert(Calls(outbound, "SessionGateway", "LocalNetId") && Calls(outbound, "SessionGateway", "Send") &&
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
                var message = System.Activator.CreateInstance(asm.GetType("SailwindCoop.Net.BeltStateMsg", true));
                message.GetType().GetField("NetId").SetValue(message, 42u);
                message.GetType().GetField("Prefabs").SetValue(message, new[] { 1, 0, 0, 0, 0 });
                type.GetMethod("OnBeltState").Invoke(sync, new object[] { message, null });
                var views = (System.Collections.IDictionary)type.GetField("_views",
                    BindingFlags.Instance | BindingFlags.NonPublic).GetValue(sync);
                Assert(views.Count == 0, "a detached belt callback must not create a projected inventory view");
            }
            finally
            {
                coop.SetValue(null, oldCoop);
                singleton.SetValue(null, previous);
            }
        });
    }
}
