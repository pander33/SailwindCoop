using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.ModApi;
using Watches = SailwindCoop.ModApi.ModVesselBodyWatches<object>;

internal static partial class Program
{
    private static void VerifyVesselBodyChanges()
    {
        var watches = new Watches();
        var faults = new ModFaultTracker("bodies");
        var events = new List<string>();
        var first = new Watches.Body(Guid.NewGuid(), 1309, false, new object());
        var copy = new Watches.Body(Guid.NewGuid(), 1309, true, new object());
        var live = new Dictionary<ushort, Watches.Body>();
        using var all = watches.Subscribe(faults,
            (slot, id, type, clone, root) =>
            {
                var row = live[slot];
                Assert(id == row.Vessel && type == row.Prefab && clone == row.Clone && ReferenceEquals(root, row.Root),
                    "The callback must report the current body and full identity");
                events.Add("+" + slot);
            }, (slot, id) => events.Add("-" + slot), 0);
        watches.Reconcile(live);
        live[1309] = first;
        live[10000] = copy;
        watches.Reconcile(live);
        watches.Reconcile(live);
        Assert(events.Count == 2 && faults.TotalErrors == 0, "One callback per visible vessel");
        int filtered = 0;
        using var late = watches.Subscribe(faults, (slot, id, type, clone, root) => filtered++,
            (slot, id) => filtered--, 1309);
        watches.Reconcile(live);
        Assert(filtered == 2 && events.Count == 2, "A new subscriber must not replay old subscribers");
        events.Clear();
        live[1309] = copy;
        live[10000] = first;
        watches.Reconcile(live);
        Assert(string.Concat(events.Select(s => s[0])) == "--++" && filtered == 2,
            "All old bindings must release before a slot swap is published");
        events.Clear();
        live[1309] = new Watches.Body(copy.Vessel, copy.Prefab, copy.Clone, new object());
        watches.Reconcile(live);
        Assert(string.Join(",", events) == "-1309,+1309", "Changing only the local object requires a rebind");
        live[1309] = new Watches.Body(Guid.NewGuid(), 7001, false, new object());
        live.Remove(10000);
        watches.Reconcile(live);
        Assert(filtered == 0, "An unloaded or replaced template must leave the filtered set");
        events.Clear();
        watches.EndSession();
        watches.EndSession();
        watches.Reconcile(live);
        Assert(string.Join(",", events) == "-1309,+1309" && faults.TotalErrors == 0,
            "Subscriptions must survive reconnect without retaining old bodies");
    }

    private static void VerifyVesselBodyCallbacks()
    {
        var watches = new Watches();
        var good = new ModFaultTracker("good");
        var bad = new ModFaultTracker("bad");
        var live = new Dictionary<ushort, Watches.Body>
        {
            [303] = new Watches.Body(Guid.NewGuid(), 303, false, new object()),
            [10020] = new Watches.Body(Guid.NewGuid(), 303, true, new object())
        };
        int attaches = 0, releases = 0, later = 0;
        IDisposable self = null;
        self = watches.Subscribe(good, (slot, id, type, clone, root) => { attaches++; self.Dispose(); },
            (slot, id) => releases++, 0);
        var broken = watches.Subscribe(bad, (slot, id, type, clone, root) => throw new Exception("attach"),
            (slot, id) => throw new Exception("detach"), 0);
        var next = watches.Subscribe(good, (slot, id, type, clone, root) => later++, null, 0);
        watches.Reconcile(live);
        watches.Reconcile(live);
        self.Dispose();
        broken.Dispose();
        next.Dispose();
        Assert(attaches == 1 && releases == 1 && later == 2 && !watches.HasSubscribers &&
            bad.TotalErrors == 4 && good.TotalErrors == 0, "Reentrant disposal and faults stay local");

        int bound = 0, detached = 0;
        using (watches.Subscribe(good, (slot, id, type, clone, root) => bound++,
            (slot, id) => { if (++detached == 1) watches.EndSession(); }, 0))
        {
            watches.Reconcile(live);
            live[303] = new Watches.Body(Guid.NewGuid(), 303, false, live[303].Root);
            watches.Reconcile(live);
            Assert(bound == 2 && detached == 2 && watches.NeedsSnapshot,
                "Disconnect during detach must release the other body and cancel the replacement");
        }

        using var close = watches.Subscribe(good, (slot, id, type, clone, root) => watches.EndSession(),
            (slot, id) => releases++, 0);
        using var skipped = watches.Subscribe(good, (slot, id, type, clone, root) => later++, null, 0);
        watches.Reconcile(live);
        Assert(releases == 2 && later == 2 && good.TotalErrors == 0,
            "Teardown in the first attach must cancel the rest of the snapshot");
    }
}
