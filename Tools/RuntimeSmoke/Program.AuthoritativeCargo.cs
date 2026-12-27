using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void VerifyNativeCargoBuyIl() => WithRuntimeAssembly(plugin =>
    {
        var native = Assembly.LoadFrom(Path.Combine(ResolveGameRootDir(FindRepoRoot()), "Sailwind_Data", "Managed", "Assembly-CSharp.dll"));
        var hooks = plugin.GetType("SailwindCoop.Sync.NativeCargoBuy", throwOnError: true);
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
        int Found(IList<CodeInstruction> code, string name) =>
            Enumerable.Range(0, code.Count).Single(i => code[i].operand is MethodInfo m && m.Name == name);

        var spawn = native.GetType("IslandMarket", true).GetMethod("SpawnGood");
        var spawnCode = PatchProcessor.GetOriginalInstructions(spawn);
        var rewrittenSpawn = ((IEnumerable<CodeInstruction>)hooks.GetMethod("RewriteSpawn", hidden)
            .Invoke(null, new object[] { spawnCode })).ToList();
        Assert(rewrittenSpawn.Count == spawnCode.Count + 2 && Found(rewrittenSpawn, "RegisterGood") == rewrittenSpawn.Count - 2,
            "capture the actual spawned Good at native missionless finalization");

        var buy = native.GetType("EconomyUI", true).GetMethod("BuyGood");
        var buyCode = PatchProcessor.GetOriginalInstructions(buy, out var gen);
        var rewrite = hooks.GetMethod("RewriteBuy", hidden);
        var rewrittenBuy = ((IEnumerable<CodeInstruction>)rewrite.Invoke(null, new object[] { buyCode, gen })).ToList();
        int publish = Found(rewrittenBuy, "PublishPurchase"), call = Found(rewrittenBuy, "SpawnDuringPurchase");
        Assert(rewrittenBuy.Count == buyCode.Count + 3 && publish > call &&
            rewrittenBuy[publish - 2].opcode == OpCodes.Stind_I4 && rewrittenBuy[publish - 1].opcode == OpCodes.Ldloc &&
            rewrittenBuy[call + 1].opcode == OpCodes.Stloc && Equals(rewrittenBuy[call + 1].operand, rewrittenBuy[publish - 1].operand),
            "load the same exact cargo result after the native wallet write and never recompute the displayed price");
        buyCode[Found(buyCode, "SpawnGood") + 9] = new CodeInstruction(OpCodes.Nop);
        Assert(((IEnumerable<CodeInstruction>)rewrite.Invoke(null, new object[] { buyCode, gen })).SequenceEqual(buyCode),
            "unrecognized debit leaves every original instruction unchanged");

        using var metadata = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var oldPrefix = metadata.MainModule.Types.Single(t => t.Name == "ItemPatches").Methods
            .Single(m => m.Name == "PreMarketSpawnGood").Body.Instructions;
        Assert(oldPrefix.Any(i => i.Operand is MethodReference m && m.Name == "IsScopedSpawn"),
            "the legacy prefab scan must leave captured vanilla purchases alone");
    });

    private static void RunAuthoritativeCargoTests(string dir)
    {
        Test("Wallet trades preserve purchase and resale identity through delayed binding", TestHeldTrades);
        Test("Vanilla cargo buy binds the actual installed spawn and debit IL", VerifyNativeCargoBuyIl);
        Test("Vanilla cargo buy publishes once after its native debit through the patched action", VerifyNativeCargoBuyEntry);
        Test("Authoritative cargo: member sale uses post-haul revision without inventing state", () => WithRuntimeAssembly(plugin =>
        {
            var method = plugin.GetType("SailwindCoop.Sync.ItemSync", true)
                .GetMethod("WarehouseRevision", BindingFlags.Static | BindingFlags.NonPublic);
            uint Revision(uint authored, bool valid, uint received) =>
                (uint)method.Invoke(null, new object[] { authored, valid, received });
            Assert(Revision(1, true, 3) == 3 && Revision(4, true, 3) == 4 &&
                Revision(1, false, 3) == 1 && Revision(0, false, 0) == 0,
                "member gate, leader publication, no applied state, and unknown identity");
        }));
        Test("Authoritative cargo: durable confirmation stays in its world, player and slot", () =>
        {
            Guid world = Guid.NewGuid(), player = Guid.NewGuid(), otherWorld = Guid.NewGuid(), otherPlayer = Guid.NewGuid();
            Guid request = Guid.NewGuid(), quote = Guid.NewGuid();
            var intent = CargoTradeIntent.Open(dir, 1, world, player, 7);
            Assert(!intent.Pending && intent.Record(request, quote, 135), "record the exact confirmation before sending");
            Assert(!intent.Record(Guid.NewGuid(), Guid.NewGuid(), 25), "no additional checkout while first is uncertain");

            var resumed = CargoTradeIntent.Open(dir, 1, world, player, 7);
            Assert(resumed.Pending && resumed.RequestId == request && resumed.QuoteId == quote &&
                resumed.NetCost == 135, "rejoin queries the same request; a new quote does not replace it");
            Assert(!CargoTradeIntent.Open(dir, 1, otherWorld, player, 8).Pending &&
                !CargoTradeIntent.Open(dir, 2, world, player, 7).Pending &&
                !CargoTradeIntent.Open(dir, 1, world, otherPlayer, 7).Pending,
                "do not consume another world's, slot's or player's pending receipt");
            Assert(!resumed.Resolve(Guid.NewGuid()) && resumed.Resolve(request) &&
                !CargoTradeIntent.Open(dir, 1, world, player, 7).Pending, "only matching terminal receipt closes the entry");

            var next = CargoTradeIntent.Open(dir, 1, world, player, 7);
            Assert(next.Record(Guid.NewGuid(), Guid.NewGuid(), -20), "selling keeps signed net cost");
            string file = Path.Combine(dir, "SailwindCoop-CargoIntents", "1", player.ToString("N"), world.ToString("N") + ".dat");
            File.WriteAllText(file, "corrupt current intent");
            bool blocked = false;
            try { CargoTradeIntent.Open(dir, 1, world, player, 7); }
            catch (InvalidDataException) { blocked = true; }
            Assert(blocked, "stale blank backup must not authorize more credit/debit after corruption");
        });

        Test("Authoritative cargo: native adapter separates confirmation, durable dispatch and projection", () =>
        {
            using (var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                MethodDefinition Find(string name, string method) => asm.MainModule.Types
                    .Single(t => t.Name == name).Methods.Single(m => m.Name == method);
                const string module = "DedicatedCargoTradeModule", adapter = "AuthoritativeCargoTradePatches";
                string[] calls = Find(module, "Commit").Body.Instructions
                    .Select(i => (i.Operand as MethodReference)?.Name).Where(n => n != null).ToArray();
                Assert(Array.IndexOf(calls, "Record") >= 0 && Array.IndexOf(calls, "Record") < Array.IndexOf(calls, "Send"),
                    "record confirmation before sending commit");
                Assert(Find(module, "OnFrameTick").Body.Instructions.Any(i => i.Operand is MethodReference m &&
                    m.DeclaringType.Name == "CargoTradeStatusMsg" && m.Name == ".ctor") &&
                    !Find(module, "OnFrameTick").Body.Instructions.Any(i => i.Operand is MethodReference m &&
                    m.DeclaringType.Name == "CargoTradeCommitMsg" && m.Name == ".ctor"), "background uses status only");
                Assert(Find(adapter, "BeforeTrade").Body.Instructions.Any(i => i.Operand is MethodReference m &&
                    m.Name == "get_SupportsVanillaWarehouseCheckout") &&
                    Find(adapter, "get_RequiresAuthoritativeCargo").Body.Instructions.Any(i =>
                        i.Operand is MethodReference m && m.Name == "get_SupportsVanillaWarehouseCheckout") &&
                    Find(module, "ReadSelection").Body.Instructions.Any(i => i.Operand is MethodReference m &&
                        m.Name == "get_SupportsVanillaWarehouseCheckout"),
                    "negotiated vanilla book and auto-sale guard cannot fall through to the post-debit route");
                string[] removal = Find("ItemSync", "OnDespawnObject").Body.Instructions
                    .Select(i => (i.Operand as MethodReference)?.Name).Where(n => n != null).ToArray();
                Assert(Array.IndexOf(removal, "LeaveWarehouse") >= 0 &&
                    Array.IndexOf(removal, "LeaveWarehouse") < Array.IndexOf(removal, "DestroyClientEntry"),
                    "server removal updates warehouse count before destroying the exact registered cargo");
                string[] writes = { "PurchaseGood", "SellGood", "DestroyItem", "SpawnGood", "ValidateList", "UpdatePlayerGold" };
                foreach (var method in new[] { Find(adapter, "BeforeTrade"), Find(adapter, "TryRead"), Find(module, "ReceiveReceipt") })
                    Assert(!method.Body.Instructions.Any(i => i.Operand is MethodReference m && writes.Contains(m.Name)),
                        "native worlds may mutate only through existing server projections");
            }
        });
    }
}
