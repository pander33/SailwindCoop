using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    private static void RunModBulkTradeBookTests()
    {
        Test("Mod bulk book: vanilla buy/sell interception dispatches the mod selection before default single-unit checkout", () =>
        {
            using var module = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var patch = module.MainModule.Types.Single(t => t.Name == "AuthoritativeCargoTradePatches");
            var before = patch.Methods.Single(m => m.Name == "BeforeTrade");
            var calls = before.Body.Instructions.Select(i => i.Operand as MethodReference).Where(m => m != null).ToList();
            int bulk = calls.FindIndex(m => m.Name == "SelectModBook");
            int single = calls.FindIndex(m => m.DeclaringType.Name == "DedicatedCargoTradeModule" && m.Name == "Select");
            Assert(bulk >= 0 && single > bulk, "Harmony Priority.First otherwise consumes BuyGood/SellGood as quantity 1 before the external prefix can run");
            var btb = module.MainModule.Types.Single(t => t.Name == "BetterTradeBookCompat");
            Assert(btb.Methods.Single(m => m.Name == "Begin").Body.Instructions.Any(i => i.Operand is MethodReference c && c.Name == "SelectModBook"),
                "direct BetterTradeBook.BulkTrade.Execute must use the same path");
        });
        foreach (var spec in new[] { new[] { "SAILWIND_BTB_DLL", "BetterTradeBook" }, new[] { "SAILWIND_EO124_DLL", "EconomyOverhaul" }, new[] { "SAILWIND_EO133_DLL", "EconomyOverhaul" } })
        {
            string file = Environment.GetEnvironmentVariable(spec[0]);
            if (string.IsNullOrEmpty(file)) continue; // no game installs or external packages required for the normal suite
            Test("Mod bulk book: actual " + spec[0] + " release binds its hovered button and cart selection without spawning the game", () => WithRuntimeAssembly(plugin =>
            {
                var mod = Assembly.Load(File.ReadAllBytes(file));
                var selector = plugin.GetType("SailwindCoop.Sync.AuthoritativeModTradeBook", true);
                var bind = selector.GetMethod("Bind", BindingFlags.Static | BindingFlags.NonPublic);
                Assert(bind.Invoke(null, new object[] { mod.GetType(spec[1] + ".BulkTrade",true), mod.GetType(spec[1] + ".BulkTradeUI",true) }) != null,
                    "exact public package + installed game signatures bind");
            }));
        }
        Test("Mod bulk book: held actions are bounded and a cart may not silently become a warehouse delivery", () => WithRuntimeAssembly(plugin =>
        {
            var t = plugin.GetType("SailwindCoop.Sync.AuthoritativeModTradeBook", true);
            var method = t.GetMethod("CanQuoteWarehouse", BindingFlags.Static | BindingFlags.NonPublic);
            bool Quote(bool buy, bool? cart, int n) => (bool)method.Invoke(null, new object[] { buy, cart, n });
            Assert(Quote(true,false,1) && new[]{5,10,20}.All(n => !Quote(true,false,n)) &&
                new[]{1,5,10,20}.All(n => Quote(false,false,n) && !Quote(false,true,n) && !Quote(false,null,n)) &&
                !Quote(true,null,1) && !Quote(false,false,0) && !Quote(false,false,21),
                "single and modifiers, explicit delivery target and upper/lower bounds");
        }));
    }
}
