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

        var item = new object();
        var other = new object();
        var slot = new object();
        BeltRepairAction Decide(object occupant, object physical, bool native)
            => DedicatedItemPolicy.BeltRepair(item, occupant, slot, physical, native);
        Assert(Decide(null, null, false) == BeltRepairAction.Insert &&
               Decide(item, null, false) == BeltRepairAction.Insert,
            "empty and pointer-only slots require real native insertion");
        Assert(Decide(null, slot, false) == BeltRepairAction.FinishNative &&
               Decide(item, slot, false) == BeltRepairAction.FinishNative,
            "a failed spyglass OnEnterInventory needs its native side effects completed, not only a pointer");
        Assert(Decide(null, slot, true) == BeltRepairAction.BindPointer &&
               Decide(item, slot, true) == BeltRepairAction.Complete,
            "a fully attached item must not be inserted twice");
        Assert(Decide(other, null, false) == BeltRepairAction.Wait &&
               Decide(other, slot, false) == BeltRepairAction.Wait &&
               Decide(null, other, true) == BeltRepairAction.Superseded,
            "unrelated occupants and moves to another physical slot win over the join image");

        using (var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            bool Calls(MethodDefinition m, string name) => m.Body.Instructions.Any(
                i => i.Operand is MethodReference called && called.Name == name);
            var session = asm.MainModule.Types.Single(t => t.Name == "DedicatedClientSession");
            var sync = asm.MainModule.Types.Single(t => t.Name == "ItemSync");
            Assert(Calls(session.Methods.Single(m => m.Name == "TryCompleteCatchUp"), "QueueColdBootstrapBeltRepair"),
                "the catch-up entry point must queue the corrective projection");
            var reconcile = sync.Methods.Single(m => m.Name == "ReconcileOwnServerBelt");
            Assert(!Calls(reconcile, "InsertItem") && !Calls(reconcile, "SpawnClientItem") &&
                   Calls(reconcile, "ReleaseStaleServerBelt") && reconcile.Body.ExceptionHandlers.Any(h =>
                       h.HandlerType == Mono.Cecil.Cil.ExceptionHandlerType.Catch),
                "native belt failure cannot abort synchronous world reconciliation");
            var release = sync.Methods.Single(m => m.Name == "ReleaseStaleServerBelt");
            Assert(Calls(release, "GetCurrentInventorySlot") && Calls(release, "ExitInventorySlot") &&
                   !Calls(release, "WithdrawItem"),
                "stale physical-only slots must release their own proxy, not the current occupant");
            var coroutine = sync.NestedTypes.Single(t => t.Name.StartsWith("<RepairColdBootstrapBelt>"))
                .Methods.Single(m => m.Name == "MoveNext");
            Assert(coroutine.Body.Instructions.Count(i => i.Operand is MethodReference called &&
                       called.DeclaringType.Name == "WaitForEndOfFrame") == 2 &&
                   Calls(coroutine, "get_SessionId") && Calls(coroutine, "get_LastBootstrap") &&
                   coroutine.Body.ExceptionHandlers.Any(h => h.HandlerType == Mono.Cecil.Cil.ExceptionHandlerType.Catch),
                "deferred insertion must respect vanilla's two-frame delay, session boundary and per-row failures");
            var stage = sync.Methods.Single(m => m.Name == "StageMissingServerBelt");
            Assert(Calls(stage, "SpawnClientItem") && Calls(stage, "CachedLocalItemIds") &&
                   Calls(stage, "Active") && Calls(stage, "LoadInInventory") &&
                   Calls(stage, "SetRemoteInventoryVisual"),
                "only stage missing IDs after checking cached and active instances and shielding hooks");
            foreach (string method in new[] { "BroadcastSpawn", "BroadcastDespawn", "SendExtraState",
                                               "BuildStateInto", "ApplyRemote", "Tick", "StreamLocalPose",
                                               "OnBubbleAuthorityChanged", "OnLocalInventory" })
                Assert(Calls(sync.Methods.Single(m => m.Name == method), "IsBeltProjectionPending"),
                    method + " must not publish, move or tombstone a pending belt projection");
            var repair = sync.Methods.Single(m => m.Name == "TryRepairColdBeltRecord");
            Assert(Calls(repair, "FindLiveItem") && Calls(repair, "InsertItem") && Calls(repair, "EnterInventorySlot") &&
                   Calls(repair, "GetBody") && Calls(repair, "IsUnchangedColdBeltBaseline") &&
                   Calls(repair, "StageMissingServerBelt") && Calls(repair, "RegisterToSave") &&
                   !Calls(repair, "SpawnClientItem"),
                "repair must delegate missing identity to guarded staging and preserve the native lifecycle");
        }
    }
}
