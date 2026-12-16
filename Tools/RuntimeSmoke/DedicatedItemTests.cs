using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static class DedicatedItemTests
{
    internal static void Run(Action<string, Action> test)
    {
        test("D1-1 Dedicated item control waits for BubbleAssign before and after authority reset", () =>
        {
            var auth = new CoopSessionContext(() => true);
            bool Controls(bool dedicated) => auth.HasBubbleAssignment ? auth.SimulatesBoat(12) :
                DedicatedItemPolicy.CanControlUnassigned(dedicated, auth.IsBubbleLeader);
            Check(!Controls(true) && Controls(false), "legacy host fallback leaked into Dedicated");
            Check(!DedicatedItemPolicy.CanControlUnassigned(false, false), "P2P guest controls without assignment");
            auth.ApplyBubbleAssign(1, 1, 42, 42, new ushort[] { 12 }, Array.Empty<ushort>(), true);
            Check(Controls(true), "assigned leader lost boat item control");
            auth.Reset();
            Check(!Controls(true) && Controls(false), "authority reset re-enabled Dedicated item control");
        });

        test("D1-3 Dedicated applied trades survive retry as reconciliation, never as a local commit", () =>
        {
            var journal = new Dictionary<string, string>();
            var world = Guid.NewGuid();
            var trade = Guid.NewGuid();
            TradeSaleJournal.CommitCargo(journal, world, trade);
            var reloaded = new Dictionary<string, string>(journal);
            Check(TradeSaleJournal.IsCargoCommitted(reloaded, world, trade) &&
                  !TradeSaleJournal.IsCargoCommitted(reloaded, Guid.NewGuid(), trade), "trade identity crossed worlds");
            Check(DedicatedItemPolicy.AwaitingPersistence(true, false) &&
                  DedicatedItemPolicy.AwaitingPersistence(true, true), "local journal triggered a durable acknowledgement");
            Check(DedicatedItemPolicy.AwaitingPersistence(false, true) &&
                  !DedicatedItemPolicy.AwaitingPersistence(false, false), "P2P checkpoint was bypassed");
            var pending = new List<Guid> { trade, Guid.NewGuid() };
            var review = new List<Guid>();
            Check(!DedicatedItemPolicy.StageForReconciliation(false, pending, review, trade) &&
                  pending.Count == 2 && review.Count == 0, "P2P awaiting receipt must stay pending");
            Check(DedicatedItemPolicy.StageForReconciliation(true, pending, review, trade) &&
                  !DedicatedItemPolicy.StageForReconciliation(true, pending, review, trade) &&
                  pending.Count == 1 && !pending.Contains(trade) && review.SequenceEqual(new[] { trade }),
                  "a reconnect would resubmit the applied batch or duplicate review");
        });

        test("D1-7 unloaded houses do not starve ready boats; retry, replacement, cancellation and reset are bounded", () =>
        {
            var queue = new DeferredBootstrapSpawns<string>();
            Check(queue.Enqueue(1, "house") && queue.Enqueue(2, "boat") && queue.Enqueue(1, "house2") &&
                  queue.Count == 2, "duplicate queue entry");
            for (int i = 0; i < 1000; i++)
            {
                Check(queue.Rotate(out var home) == 1 && home == "house2", "lost distant house");
                Check(queue.Rotate(out var hull) == 2 && hull == "boat", "starved boat");
            }
            Check(queue.BeginAttempt(2), "waiting for boat consumed retry budget");
            queue.Remove(2);
            Check(!queue.TryGet(2, out _) && queue.Count == 1, "successful spawn not removed");
            for (int i = 0; i < DeferredBootstrapSpawns<string>.MaxAttempts; i++)
                Check(queue.BeginAttempt(1), "premature expiry while attempting spawn");
            Check(!queue.BeginAttempt(1) && queue.Count == 0, "unbounded failing spawn");
            for (int i = 1; i <= DeferredBootstrapSpawns<string>.Capacity; i++)
                Check(queue.Enqueue(i, "wait"), "capacity lower than advertised");
            Check(!queue.Enqueue(int.MaxValue, "overflow") && queue.Enqueue(2, "new"), "capacity bypass or update lost");
            queue.Clear();
            Check(queue.Count == 0 && !queue.TryGet(2, out _), "old world survived clear");
            var ledger = new ClientItemLedger();
            ledger.TryAcceptSnapshot(1, 3, 0, 0, true);
            Check(!DedicatedItemPolicy.Superseded(ledger, 1, 3, 3), "valid baseline was dropped");
            Check(DedicatedItemPolicy.Superseded(ledger, 1, 2, 2) &&
                  DedicatedItemPolicy.Superseded(ledger, 1, 3, 4), "newer snapshot ignored");
            ledger.MarkTombstone(1);
            Check(DedicatedItemPolicy.Superseded(ledger, 1, 3, 3), "tombstoned item could respawn");
        });

        test("D4-1 Embedded uses the Steam callback policy before relay admission", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            MethodDefinition Find(string type, string name) =>
                plugin.MainModule.Types.Single(t => t.FullName == type).Methods.Single(m => m.Name == name);
            var embedded = Find("SailwindCoop.Runtime.EmbeddedHostController", "TryStartSteamHostRelay").Body.Instructions;
            Check(embedded.Any(i => i.Operand is MethodReference called && called.Name == "IsVerifiedSteamAccountBanned") &&
                  embedded.Any(i => i.Operand is MethodReference called && called.Name == "OpenHost" && called.Parameters.Count == 3),
                "Embedded relay was opened without the verified Steam admission policy");

            var callback = Find("SailwindCoop.Net.SteamNative", "OnSessionRequest").Body.Instructions;
            int policy = callback.IndexOf(callback.Single(i => i.Operand is FieldReference field && field.Name == "RejectVerifiedAccount"));
            int admit = callback.IndexOf(callback.Single(i => i.Operand is MethodReference called && called.Name == "Admit"));
            int accept = callback.IndexOf(callback.Single(i => i.Operand is MethodReference called && called.Name == "AcceptP2PSessionWithUser"));
            Check(policy < admit && admit < accept, "Steam blacklist must run before native admission");
            var auth = Find("SailwindCoop.WorldServer.IdentityStore", "AuthorizeJoin").Body.Instructions;
            int keyProof = auth.IndexOf(auth.Single(i => i.Operand is MethodReference called && called.Name == "Verify"));
            int resolve = auth.IndexOf(auth.Single(i => i.Operand is MethodReference called && called.Name == "TryResolveVerifiedSteamAccount"));
            int ban = auth.IndexOf(auth.Single(i => i.Operand is MethodReference called && called.Name == "IsVerifiedSteamAccountBanned"));
            int bind = auth.IndexOf(auth.Single(i => i.Operand is MethodReference called && called.Name == "TryBindVerifiedSteamAccount"));
            Check(keyProof < resolve && resolve < ban && ban < bind,
                "Steam binding or moderation must follow successful identity and resolver checks");
        });

        test("Dedicated promotion keeps hidden and stored replicas out of loose physics", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemSync");
            MethodDefinition Find(string name) => items.Methods.Single(m => m.Name == name);
            string Called(Mono.Cecil.Cil.Instruction i) => (i.Operand as MethodReference)?.Name;
            var promote = Find("OnBubbleAuthorityChanged").Body.Instructions;
            var stored = promote.Single(i => Called(i) == "PreserveStoredItemOnPromotion");
            var branch = stored.Next;
            Check((branch.OpCode.Code == Mono.Cecil.Cil.Code.Brtrue || branch.OpCode.Code == Mono.Cecil.Cil.Code.Brtrue_S) &&
                branch.Operand is Mono.Cecil.Cil.Instruction skip && promote.IndexOf(skip) >
                promote.IndexOf(promote.Single(i => Called(i) == "SetPuppet")),
                "the actual promotion callback must not unpuppet a protected stored object");
            var preserve = Find("PreserveStoredItemOnPromotion").Body.Instructions;
            Check(preserve.Any(i => Called(i) == "TryGet") &&
                preserve.Any(i => Called(i) == "ReferenceEquals" ||
                    i.OpCode.Code == Mono.Cecil.Cil.Code.Bne_Un || i.OpCode.Code == Mono.Cecil.Cil.Code.Bne_Un_S) &&
                preserve.Any(i => Called(i) == "FreezePendingStoredReplica") &&
                preserve.Any(i => Called(i) == "ApplyNativeContainerReplica"),
                "pending identity and actual native container both protect promotion");
            var frozen = Find("FreezePendingStoredReplica").Body.Instructions;
            Check(frozen.Any(i => Called(i) == "SetRemoteInventoryVisual") && frozen.Any(i => Called(i) == "SetPuppet") &&
                frozen.Any(i => Called(i) == "MoveProxyToItem") &&
                Find("RetryPendingBootstrapMemberships").Body.Instructions.Any(i => Called(i) == "FreezePendingStoredReplica"),
                "unready replicas must suppress renderers and physical proxy even if the body starts late");
            var finish = Find("FinishBootstrapMembershipVisual").Body.Instructions;
            Check(finish.Any(i => Called(i) == "ApplyNativeContainerReplica") &&
                finish.Any(i => Called(i) == "IsBubbleLeader") && finish.Any(i => Called(i) == "SetPuppet"),
                "actual resolved membership uses native storage; a resolved loose item restores the current role");
        });

        test("D1 item gates are wired into the live client", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemSync");
            bool Calls(string method, string target) => items.Methods.Single(m => m.Name == method)
                .Body.Instructions.Any(i => i.Operand is MethodReference called && called.Name == target);
            Check(Calls("CanLocalControlItem", "CanControlUnassigned") &&
                  Calls("CanLocalControlItem", "get_IsDedicatedActive"), "missing control gate");
            Check(Calls("TickCargoTrades", "get_IsDedicatedActive") &&
                  Calls("TickCargoTrades", "SaveCargoCheckpoint") &&
                  Calls("OnTradePurchase", "AwaitingPersistence") &&
                  Calls("ReceiveCargoTradeReceipt", "StageForReconciliation"), "missing trade gates");
            Check(Calls("ReconcileDedicatedBootstrapItemsInPlace", "DeferBootstrapSpawn") &&
                  Calls("Tick", "RetryDeferredBootstrapSpawns") &&
                  Calls("RetryDeferredBootstrapSpawns", "ReconcileDedicatedBootstrapItemsInPlace") &&
                  Calls("RetryDeferredBootstrapSpawns", "BootstrapAttachmentReady") &&
                  Calls("ReconcileDedicatedBootstrapItemsInPlace", "BootstrapAttachmentReady") &&
                  Calls("ReconcileBootstrapMembership", "FreezePendingStoredReplica") &&
                  Calls("RetryPendingBootstrapMemberships", "Rotate") &&
                  Calls("TryApplyItemState", "TryMaterializeDeferredState") &&
                  Calls("PrepareInPlaceRejoin", "ClearDeferredBootstrapSpawns") &&
                  Calls("ResetLoadedWorldBaseline", "ClearDeferredBootstrapSpawns") &&
                  Calls("Clear", "ClearDeferredBootstrapSpawns"), "missing bootstrap lifecycle");
        });
    }

    private static void Check(bool success, string reason)
    {
        if (!success) throw new Exception(reason);
    }
}
