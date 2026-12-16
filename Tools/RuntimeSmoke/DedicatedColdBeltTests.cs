using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void TestDedicatedColdBeltRepair()
    {
        var ledger = new ClientItemLedger();
        const uint id = 611625580;
        Assert(!ledger.IsUnchangedColdBeltBaseline(id, 40), "missing item cannot be restored from a stale record");
        ledger.TryAcceptSnapshot(id, 40, 0, 0, true);
        Assert(ledger.IsUnchangedColdBeltBaseline(id, 40), "own join record can recover a missing native belt placement");
        Assert(!ledger.IsUnchangedColdBeltBaseline(id, 39), "outdated join record cannot place the item");
        ledger.TryAcceptSnapshot(id, 41, 1020, 0, true);
        Assert(!ledger.IsUnchangedColdBeltBaseline(id, 41), "deck item is no longer a private belt candidate");
        ledger.TryAcceptSnapshot(id, 42, 0, 9, true);
        Assert(!ledger.IsUnchangedColdBeltBaseline(id, 42), "container membership wins over belt restoration");
        ledger.TryAcceptSnapshot(id, 43, 0, 0, false);
        Assert(!ledger.IsUnchangedColdBeltBaseline(id, 43), "live world updates must not be interpreted as join belt records");
        ledger.MarkTombstone(id, 44);
        Assert(!ledger.IsUnchangedColdBeltBaseline(id, 44), "retired item cannot be recreated");

        using (var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            bool Calls(MethodDefinition m, string name) => m.Body.Instructions.Any(
                i => i.Operand is MethodReference called && called.Name == name);
            var session = asm.MainModule.Types.Single(t => t.Name == "DedicatedClientSession");
            var sync = asm.MainModule.Types.Single(t => t.Name == "ItemSync");
            Assert(Calls(session.Methods.Single(m => m.Name == "TryCompleteCatchUp"), "QueueColdBootstrapBeltRepair"),
                "the cold catch-up entry point must queue the corrective projection");
            var repair = sync.Methods.Single(m => m.Name == "TryRepairColdBeltRecord");
            Assert(Calls(repair, "FindLiveItem") && Calls(repair, "InsertItem") && !Calls(repair, "SpawnClientItem"),
                "repair must reuse the exact existing item, not spawn another object");
        }
    }
}
