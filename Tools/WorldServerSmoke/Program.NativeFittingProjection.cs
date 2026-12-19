using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestNativeFittingProjection()
    {
        var key = new ScopedJoinKey(Guid.NewGuid(), 3, 5, 1, 900, 12, 4);
        var vessel = Guid.NewGuid();
        var hook = new NativeFittingSeed(NativeFittingKind.DeckHook, vessel, 1020, 3, 10, 4, 79, 1, 1, 0, 0,
            true, 1, 80, new float[5], new NativeWallHullPose(Vector3.zero, Quaternion.identity));
        var lamp = new NativeFittingSeed(NativeFittingKind.Occupant, vessel, 1020, 3, 10, 5, 110, 2, 2, 4, 0,
            false, .6f, 90, new float[5], new NativeWallHullPose(Vector3.zero, Quaternion.identity));
        var bond = new NativeLampSocketBinding(NativeSocketDisposition.Attached, vessel, 1020, 3,
            5, 110, 4, 79, 2, 2, 0);
        NativeFittingSeed Wall(bool hand = false, uint revision = 2, int prefab = 115) =>
            new NativeFittingSeed(hand ? NativeFittingKind.Hand : NativeFittingKind.Wall, vessel, 1020, 3, 10,
                6, prefab, revision, revision, 0, hand ? 7u : 0u, false, 1, 89,
                new float[5], new NativeWallHullPose(new Vector3(1, 1, 2), Quaternion.identity));
        BubbleControlEnvelopeMsg Snapshot(ushort part, params NativeFittingSeed[] rows) =>
            NativeFixtureWire.Deliver(true, key, 44, 9, 12, part, 2, rows);
        BubbleControlEnvelopeMsg Delta(ulong cut, NativeFittingSeed seed) =>
            NativeFixtureWire.Deliver(false, key, 44, 9, cut, 0, 1, new[] { seed });
        var p = new NativeFittingProjection();
        p.Reset(key, 44, 9);
        var start = Snapshot(0, lamp);
        for (int i = 0; i < start.Payload.Length; i++)
            Assert(!p.Stage(new BubbleControlEnvelopeMsg { SubType = start.SubType, Payload = start.Payload.Take(i).ToArray() }, true),
                "truncated frame cannot create a seed");
        Assert(!p.Stage(Snapshot(1, hook), true) && p.Stage(start, true) && !p.Commit(12, new[] { bond }) &&
            !p.Stage(Snapshot(1, lamp), true), "missing first frame, missing final frame and duplicate endpoint");
        Assert(p.Stage(start, true) && p.Stage(Snapshot(1, Wall()), true) && !p.Commit(12, new[] { bond }) &&
            !p.IsReady && !p.Guards(5), "unresolved hook never publishes a partial endpoint set");
        Assert(p.Stage(start, true) && p.Stage(Snapshot(1, hook, Wall()), true) &&
            !p.Commit(13, new[] { bond }) && !p.HasCompleteLogicalCut &&
            p.Commit(12, new[] { bond }) && p.HasCompleteLogicalCut && p.Guards(5) &&
            p.Requires(1020) && !p.Requires(1010), "the endpoint graph and link cut must match before deck pruning, without waiting for Unity");
        Assert(p.Stage(start, true) && !p.HasCompleteLogicalCut && p.Guards(6) &&
            p.Stage(Snapshot(1, hook, Wall()), true) && p.Commit(12, new[] { bond }) && p.HasCompleteLogicalCut,
            "a replacement fixture graph suspends deck pruning without losing old endpoint protection");
        var applied = new List<uint>();
        NativeFittingResult Apply(NativeFittingSeed seed)
        {
            applied.Add(seed.Item);
            return NativeFittingResult.Applied;
        }
        Assert(p.Pump(s => s.Item == 4 ? NativeFittingResult.Waiting : Apply(s)) && p.Requires(1020) &&
            !applied.Contains(4) && applied.Count == 2 && p.Pump(Apply) && !p.Requires(1020),
            "a late parent waits without blocking the other endpoints");
        Assert(p.Restage(5) && p.Restage(5) && p.Pump(Apply) && applied.Count(id => id == 5) == 2 &&
            p.Requires(1020) == false && p.Guards(5), "eviction of one child rematerializes only its stable seed once");
        Assert(!p.Stage(Delta(13, Wall(true, 3, 116)), false) && !p.Stage(Delta(12, Wall(true, 3)), false) &&
            p.Stage(Delta(13, Wall(true, 3)), false) && !p.Stage(Delta(14, Wall()), false),
            "slot reuse, stale hand or stale pre-detach mount cannot replace a live item");
        Assert(p.Stage(Delta(14, Wall(false, 4)), false) &&
            p.Pump(s => { Assert(s.Kind == NativeFittingKind.Wall && s.Revision == 4, "only the latest stable wall is visible"); return Apply(s); }),
            "pending detach followed by reattachment never steals the hand");
        p.RetireLamp(new NativeLampSocketBinding(NativeSocketDisposition.DetachedToHand, vessel, 1020, 3,
            5, 110, 4, 79, 3, 3, 7));
        Assert(!p.Guards(4) && !p.Guards(5) && p.Guards(6), "unrelated typed wall survives lamp release");
        Assert(!p.Requires(1020) && p.BlocksRefit(1020) && !p.BlocksRefit(1010) &&
            p.Stage(Delta(15, Wall(true, 5)), false) && p.BlocksRefit(1020) && p.Pump(Apply) && !p.BlocksRefit(1020),
            "simulation readiness is not permission to refit a mounted wall; wait through the hand transition");
        p.Reset(key, 44, 10);
        Assert(!p.IsReady && !p.Guards(6) && !p.Stage(start, true), "handover cannot realize an old endpoint");
        p.Reset(key, 44, 9);
        Assert(p.Stage(Snapshot(0, hook), true) && p.Stage(Snapshot(1, lamp), true) &&
            p.Commit(12, new[] { bond }) && p.Pump(s => s.Item == 5 ? NativeFittingResult.Waiting : Apply(s)) &&
            p.Requires(1020) && p.Pump(Apply) && !p.Requires(1020), "reversed load order restores the exact same bond");
        var wallHook = new NativeFittingSeed(NativeFittingKind.Wall, vessel, 1020, 3, 10, 4, 79, 2, 2, 0, 0,
            false, 1, 80, new float[5], hook.Pose);
        p.Reset(key, 44, 9);
        Assert(p.Stage(start, true) && p.Stage(Snapshot(1, wallHook), true) && p.Commit(12, new[] { bond }),
            "exact wall anchor is sufficient even without an unrelated deck nail");
        p.RetireLamp(new NativeLampSocketBinding(NativeSocketDisposition.DetachedToHand, vessel, 1020, 4,
            5, 110, 4, 79, 3, 3, 7));
        Assert(p.Guards(4) && p.Guards(5), "wrong hull generation cannot release a pending wall bond");
        p.RetireLamp(new NativeLampSocketBinding(NativeSocketDisposition.DetachedToHand, vessel, 1020, 3,
            5, 110, 4, 79, 3, 3, 7));
        Assert(p.Guards(4) && !p.Guards(5) && p.Pump(Apply) && !p.Requires(1020),
            "detach before materialization retains only the original typed wall root");

        p.Reset(key, 44, 9);
        bool Waiting(float now) => p.Pump(_ => NativeFittingResult.Waiting, now);
        var cold = NativeFixtureWire.Deliver(true, key, 44, 9, 12, 0, 1, new[] { Wall() });
        var after = NativeFixtureWire.Deliver(true, key, 44, 9, 13, 0, 1, Array.Empty<NativeFittingSeed>());
        Assert(p.Stage(cold, true) && p.Commit(12, Array.Empty<NativeLampSocketBinding>()) &&
            Waiting(1) && Waiting(1000) && p.Requires(1020), "unloaded distant wall is not a timed hand transition");
        Assert(p.Stage(Delta(13, Wall(true, 3)), false) && Waiting(1001) && Waiting(1008) &&
            p.Stage(after, true) && p.Commit(13, Array.Empty<NativeLampSocketBinding>()) &&
            !Waiting(1009) && p.Guards(6) && p.Requires(1020), "same-scope cut cannot extend an unresolved hand forever");
        p.Reset(key, 44, 9);
        Assert(p.Stage(cold, true) && p.Commit(12, Array.Empty<NativeLampSocketBinding>()) &&
            p.Stage(Delta(13, Wall(true, 3)), false) && Waiting(1001) && p.Pump(Apply, 1007) &&
            !p.Guards(6) && !p.Requires(1020), "late exact hand succeeds before resnapshot deadline");
    }
}
