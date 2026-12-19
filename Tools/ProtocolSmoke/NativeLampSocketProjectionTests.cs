using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

internal static class NativeLampSocketProjectionTests
{
    internal static void Run(List<string> failures)
    {
        void Check(bool success, string detail) { if (!success) failures.Add(detail); }
        var key = new ScopedJoinKey(Guid.NewGuid(), 7, 8, 9, 0, 10, 11);
        Guid vessel = Guid.NewGuid();
        var view = new NativeLampSocketProjection();
        view.Reset(key, 1, 2);
        NativeLampSocketBinding Claim(uint item, uint hook, uint rev, bool detached = false) =>
            new NativeLampSocketBinding(detached ? NativeSocketDisposition.DetachedToHand : NativeSocketDisposition.Attached,
                vessel, 19, 3, item, 110, hook, NativeLampSocketCatalog.LampHook, rev, rev, detached ? 31u : 0u);
        NativeSocketStageResult Receive(bool snapshot, ulong cut, ushort part, ushort parts, params NativeLampSocketBinding[] rows) =>
            view.Receive(NativeLampSocketWire.Deliver(snapshot, key, 1, 2, cut, part, parts, rows), snapshot, out _);
        var a = Claim(100, 101, 2);
        var b = Claim(102, 103, 2);
        int writes = 0;
        var item = NativeSocketEndpointState.Waiting;
        var hook = NativeSocketEndpointState.Waiting;
        NativeLampSocketBinding last = default;
        bool Tick() => view.Tick(_ => item, _ => hook, row => { writes++; last = row; return ItemApplyStatus.Applied; });

        Check(Receive(true, 10, 0, 2, a) == NativeSocketStageResult.Staged && !view.IsReady && view.KnownCount == 0,
            "D5 must not publish the first half of a snapshot");
        Tick();
        Check(writes == 0 && Receive(true, 10, 1, 2, Claim(105, 101, 4)) == NativeSocketStageResult.Rejected &&
              view.KnownCount == 0, "D5 cross-part duplicate occupancy must not leak a single native mutation");
        Check(Receive(true, 10, 0, 2, a) == NativeSocketStageResult.Staged &&
              Receive(true, 10, 1, 2, b) == NativeSocketStageResult.Staged && view.HasCompleteLogicalCut && view.KnownCount == 2 &&
              view.GuardsLegacyPlacement(a.Item) && view.GuardsLegacyPlacement(a.Hook),
            "D5 publishes protection only after a complete exact scoped baseline");
        item = hook = NativeSocketEndpointState.Current;
        Check(Receive(true, 10, 0, 2, a) == NativeSocketStageResult.Staged && !view.HasCompleteLogicalCut &&
              view.NeedsNativeBoat(a.Boat) && !Tick() && writes == 0 &&
              Receive(true, 10, 1, 2, Claim(105, 101, 4)) == NativeSocketStageResult.Rejected &&
              view.IsReady && !view.HasCompleteLogicalCut && view.GuardsLegacyPlacement(a.Item) &&
              view.BlocksRefit(a.Boat) && !Tick() && writes == 0,
            "an incomplete or rejected replacement must not permit deck pruning, writer grant or old native projection");
        item = hook = NativeSocketEndpointState.Waiting;
        Check(Receive(true, 10, 0, 2, a) == NativeSocketStageResult.Staged &&
              Receive(true, 10, 1, 2, b) == NativeSocketStageResult.Staged && view.HasCompleteLogicalCut,
            "a validated retry restores deck pruning before either endpoint loads");
        hook = NativeSocketEndpointState.Current;
        Tick();
        Check(writes == 0, "D5 parent-first bootstrap must wait for the real child");
        var detach = Claim(a.Item, a.Hook, 3, detached: true);
        Check(Receive(false, 11, 0, 1, detach) == NativeSocketStageResult.Staged &&
              Receive(false, 10, 0, 1, a) == NativeSocketStageResult.Rejected,
            "D5 new detach prevents an old queued attach from winning");
        // The actual duplicate sequence is a same-cut attached-only baseline
        // followed by the exact-current detach, while its parent is still delayed.
        Check(Receive(true, 11, 0, 1, b) == NativeSocketStageResult.Staged &&
              Receive(false, 11, 0, 1, detach) == NativeSocketStageResult.Duplicate &&
              view.GuardsLegacyPlacement(a.Item) && view.GuardsLegacyPlacement(a.Hook),
            "D5 same-cut baseline and duplicate cannot erase an unresolved native detach");
        item = NativeSocketEndpointState.Current;
        hook = NativeSocketEndpointState.Waiting;
        Tick();
        Check(writes == 0, "D5 child-first catch-up must also wait for the real parent");
        hook = NativeSocketEndpointState.Current;
        Tick();
        Check(writes == 2 && view.GuardsLegacyPlacement(b.Item) && !view.GuardsLegacyPlacement(a.Item) &&
              view.KnownCount == 2, "D5 project confirmed detach and the different attachment once");
        Check(view.RestageLocalEviction(b.Hook) && !view.RestageLocalEviction(a.Item),
            "D5 cull of an active parent requeues a projection rather than retiring the item");
        hook = NativeSocketEndpointState.Replaced;
        Check(Tick() && writes == 2 && view.GuardsLegacyPlacement(b.Item),
            "D5 a different hull or prefab must be refused without acting on the replacement");
        view.Reset(key, 1, 3);
        Check(view.Receive(NativeLampSocketWire.Deliver(true, key, 1, 2, 11, 0, 1, new[] { b }), true, out _) ==
              NativeSocketStageResult.Rejected && view.KnownCount == 0,
            "D5 former leader deliveries cannot materialize the shadow in a new epoch");
        view.Reset(key, 1, 2);
        Receive(true, 12, 0, 1, b);
        Receive(false, 13, 0, 1, Claim(b.Item, b.Hook, 3, detached: true));
        hook = NativeSocketEndpointState.Current;
        bool retryNeeded = false;
        for (int i = 0; i < 10; ++i)
            retryNeeded |= view.Tick(_ => item, _ => hook, _ => ItemApplyStatus.Fault);
        Check(retryNeeded && view.GuardsLegacyPlacement(b.Item),
            "D5 bounded physical failure must hold placement for a resnapshot instead of accepting legacy poses");
        Check(view.Receive(NativeLampSocketWire.Deliver(true, key, 1, 2, 14, 0, 1,
                  Array.Empty<NativeLampSocketBinding>()), true, out var outOfInterest) == NativeSocketStageResult.Staged &&
              outOfInterest.Length == 0 && view.GuardsLegacyPlacement(b.Item) && view.GuardsLegacyPlacement(b.Hook),
            "D5 a same-scope baseline must not erase a pending native detach after a physical fault");
        view.Reset(key, 1, 3);
        Check(!view.GuardsLegacyPlacement(b.Item), "new scope evicts local projection without retiring the stable ID");

        view.Reset(key, 1, 2);
        bool Missing(float now) => view.Tick(_ => NativeSocketEndpointState.Waiting,
            _ => NativeSocketEndpointState.Waiting, _ => throw new Exception("unresolved hand cannot apply"), now);
        Check(Receive(true, 10, 0, 1, a) == NativeSocketStageResult.Staged && !Missing(1) && !Missing(1000),
            "D5 a cold attach may wait for distant interest without a hand timeout");
        Check(Receive(false, 11, 0, 1, detach) == NativeSocketStageResult.Staged && !Missing(1000) && !Missing(1007) &&
            Receive(true, 11, 0, 1) == NativeSocketStageResult.Staged &&
            Receive(false, 11, 0, 1, detach) == NativeSocketStageResult.Duplicate &&
            Missing(1008) && view.GuardsLegacyPlacement(a.Item) && view.NeedsNativeBoat(a.Boat),
            "D5 absent lamp or holder after a detach requests a new scope even across duplicate cuts");
        view.Reset(key, 1, 3);
        Check(!view.GuardsLegacyPlacement(a.Item), "a new confirmed scope drops the old hand deadline");

        Check(view.BlocksRefit(b.Boat), "a new scope needs a fitting cut before accepting payment");
        view.Reset(key, 1, 2);
        Check(Receive(true, 15, 0, 1, b) == NativeSocketStageResult.Staged && !Tick() &&
              !view.NeedsNativeBoat(b.Boat) && view.BlocksRefit(b.Boat) && !view.BlocksRefit(43) &&
              Receive(false, 16, 0, 1, Claim(b.Item, b.Hook, 3, detached: true)) == NativeSocketStageResult.Staged &&
              view.BlocksRefit(b.Boat) && !Tick() && !view.BlocksRefit(b.Boat),
            "only the attached hull stays fenced through the physical detach, not forever after it");
        view.NoteWitness(b.Boat, 10f);
        Check(view.WitnessPending(b.Boat, 11f) && !view.WitnessPending(43, 11f) && !view.WitnessPending(b.Boat, 18f),
            "holder payment waits for a bounded, hull-specific fitting decision");
        view.Reset(key, 1, 3);
        Check(!view.WitnessPending(b.Boat, 11f), "old witnesses never block the next scope");

        var local = new NativeLampLocalRequest();
        var action = NativeLampSocketAction.DetachToHand;
        var firstRequest = new NativeLampSocketIntent(key, Guid.NewGuid(), vessel, action, b.Boat, b.Generation, 1, 2, b.Item, b.Hook);
        var later = new NativeLampSocketIntent(key, Guid.NewGuid(), vessel, action, b.Boat, b.Generation, 1, 3, b.Item, b.Hook);
        var hand = Claim(b.Item, b.Hook, 3, detached: true);
        Check(local.Start(firstRequest, 5f) && local.BlocksRefit(b.Boat) && !local.BlocksRefit(43) &&
              local.Matches(hand, action, key, 1, 2, 6f) &&
              !local.Matches(hand, action, key, 1, 3, 6f) && local.Expire(key, 1, 3, 6f) &&
              local.Start(later, 6f) && !local.Refuse(firstRequest.Request),
            "old scope or outcome cannot authorize a same-ID hand action or block the next current request");
        Check(!local.Complete(hand, key, 1, 2, 7f) && local.Expire(key, 1, 3, 17f) &&
              !local.HasPending && local.Start(later, 18f) && local.Complete(hand, key, 1, 3, 19f),
            "lost or timed-out result releases the pending input without a speculative hand mutation");

        view.Reset(key, 1, 2);
        var distant = new NativeLampSocketBinding(NativeSocketDisposition.Attached, Guid.NewGuid(), 40, 6,
            203, 111, 204, NativeLampSocketCatalog.LampHook, 3, 3, 0);
        Receive(true, 20, 0, 1, b, distant);
        Check(view.NeedsNativeBoat(b.Boat) && view.NeedsNativeBoat(distant.Boat) && !view.NeedsNativeBoat(43),
            "D5 only hulls with relevant unresolved typed links wait for physical readiness");
        int nearWrites = 0, guessedFarWrites = 0;
        bool lost = view.Tick(row => row.Boat == distant.Boat ? NativeSocketEndpointState.Waiting : NativeSocketEndpointState.Current,
            _ => NativeSocketEndpointState.Current,
            row =>
            {
                if (row.Boat == distant.Boat) guessedFarWrites++;
                else nearWrites++;
                return ItemApplyStatus.Applied;
            });
        Check(!lost && nearWrites == 1 && guessedFarWrites == 0 &&
              !view.NeedsNativeBoat(b.Boat) && view.NeedsNativeBoat(distant.Boat),
            "D5 a distant missing child stays fenced without freezing or fabricating a related copy on a different hull");
        Check(view.RestageLocalEviction(b.Hook) && view.NeedsNativeBoat(b.Boat) && view.KnownCount == 2,
            "D5 cull of a previously realized endpoint reopens only that hull's local readiness gate");
    }
}
