using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyM2MarketRoute()
    {
        using var module = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var awake = module.MainModule.Types.Single(t => t.Name == "CoopBehaviour").Methods.Single(m => m.Name == "Awake");
        Assert(awake.Body.Instructions.Any(i => i.OpCode.Code == Code.Newobj &&
            i.Operand is MethodReference ctor && ctor.DeclaringType.Name == "MarketSync" && ctor.Parameters.Count == 0),
            "the market projection must not require a Classic transport");
        var market = module.MainModule.Types.Single(t => t.Name == "MarketSync");
        var stock = market.Methods.Single(m => m.Name == "TickHost").Body.Instructions.ToList();
        int Call(string name) => stock.FindIndex(i => i.Operand is MethodReference method && method.Name == name);
        Assert(Call("get_IsDedicatedPlaying") >= 0 && Call("get_ClassicHost") > Call("get_IsDedicatedPlaying") &&
            Call("TryApplyNativeMarketContinuation") > Call("get_ClassicHost") &&
            Call("ReadyClientIds") > Call("TryApplyNativeMarketContinuation"),
            "Dedicated stock must continue before the guarded Classic peer path");

        WithRuntimeAssembly(asm =>
        {
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            var coopType = asm.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var active = coopType.GetProperty("Instance");
            var previousCoop = active.GetValue(null);
            var coop = FormatterServices.GetUninitializedObject(coopType);
            var type = asm.GetType("SailwindCoop.Sync.MarketSync", true);
            var instance = type.GetProperty("Instance");
            var previous = instance.GetValue(null);
            var netType = asm.GetType("SailwindCoop.Net.CoopNet", true);
            var net = FormatterServices.GetUninitializedObject(netType);
            var role = netType.GetProperty("Role");
            var link = netType.GetProperty("State");
            role.SetValue(net, Enum.Parse(role.PropertyType, "Host"));
            link.SetValue(net, Enum.Parse(link.PropertyType, "Connected"));
            var oldRoute = type.GetProperty("ClassicHost", hidden);
            var copy = coopType.GetField("_loadedDedicatedWorldCopy", hidden);

            try
            {
                active.SetValue(null, coop);
                var production = Activator.CreateInstance(type, nonPublic: true);
                var legacy = Activator.CreateInstance(type, net);
                Assert(oldRoute.GetValue(production) == null && ReferenceEquals(oldRoute.GetValue(legacy), net),
                    "only an explicit connected Classic host may offer old stock and fees outside Dedicated");
                link.SetValue(net, Enum.Parse(link.PropertyType, "Connecting"));
                Assert(oldRoute.GetValue(legacy) == null, "an unopened Classic route cannot publish");
                link.SetValue(net, Enum.Parse(link.PropertyType, "Connected"));
                copy.SetValue(coop, true);
                Assert(oldRoute.GetValue(legacy) == null, "a retained Dedicated scene cannot inherit the Classic market");
                var feeReader = type.GetMethod("ClassicPersonalFeeLevels", hidden);
                try
                {
                    feeReader.Invoke(legacy, new object[] { 22u });
                    Assert(false, "a negotiated personal quote cannot silently fall back to host rates");
                }
                catch (TargetInvocationException e) when (e.InnerException is InvalidOperationException) { }

                var msgType = asm.GetType("SailwindCoop.Net.EconomyStateMsg", true);
                var oldMessage = Activator.CreateInstance(msgType);
                msgType.GetField("ClassicFeeLevels").SetValue(oldMessage, new byte[] { 1, 2 });
                var args = new object[] { oldMessage, false };
                type.GetMethod("ReceiveClassicCargo", hidden).Invoke(production, args);
                Assert((bool)args[1] && type.GetField("_classicFeeLevels", hidden).GetValue(production) == null,
                    "an unnegotiated Classic envelope is consumed before it can resemble Dedicated stock");
            }
            finally
            {
                instance.SetValue(null, previous);
                active.SetValue(null, previousCoop);
            }
        });
    }
}
