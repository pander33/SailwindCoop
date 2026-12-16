using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunAuthoritativeCargoTests(string dir)
    {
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
                string[] writes = { "PurchaseGood", "SellGood", "DestroyItem", "SpawnGood", "ValidateList", "UpdatePlayerGold" };
                foreach (var method in new[] { Find(adapter, "BeforeTrade"), Find(adapter, "TryRead"), Find(module, "ReceiveReceipt") })
                    Assert(!method.Body.Instructions.Any(i => i.Operand is MethodReference m && writes.Contains(m.Name)),
                        "native worlds may mutate only through existing server projections");
            }
        });
    }
}
