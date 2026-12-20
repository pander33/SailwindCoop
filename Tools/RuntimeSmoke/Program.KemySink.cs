using SailwindCoop.Sync;
using Contents = SailwindCoop.Sync.KemySinkTransfer.Contents;

internal static partial class Program
{
    private static void RunKemySinkSmoke()
    {
        RunKemySinkHarmonyBoundarySmoke();

        const float cabinet = KemySinkTransfer.CabinetCapacity;
        const int water = KemySinkTransfer.Water, wine = 3;

        Test("Kemy sink exact furniture IDs, not normal bottles or storage furniture", () =>
        {
            Assert(KemySinkTransfer.IsSinkPrefab(488) && KemySinkTransfer.IsSinkPrefab(496) &&
                KemySinkTransfer.IsSinkPrefab(497), "an audited sink variant is missing");
            Assert(!KemySinkTransfer.IsSinkPrefab(55) && !KemySinkTransfer.IsSinkPrefab(451) &&
                !KemySinkTransfer.IsSinkPrefab(495), "unrelated item entered sink path");
        });
        Test("Kemy sink deposits bottle/keg first and carries the kind with fractional remainder", () =>
        {
            Assert(KemySinkTransfer.TryPlan(new Contents(59, cabinet, wine), new Contents(2.5f, 20, wine),
                KemySinkVessel.Bottle, KemySinkInput.Click, out var a), "deposit declined");
            Assert(a.Sink.Volume == 60 && a.Sink.Liquid == wine &&
                a.Held.Volume == 1.5f && a.Held.Liquid == wine, "deposit quantities/kinds differ");
            Assert(KemySinkTransfer.TryPlan(new Contents(0, cabinet), new Contents(2.5f, 20, wine),
                KemySinkVessel.Bottle, KemySinkInput.Click, out var b), "empty sink should accept wine");
            Assert(b.Sink.Volume == 2.5f && b.Sink.Liquid == wine &&
                b.Held.Volume == 0 && b.Held.Liquid == 0, "empty bottle did not reset its kind");
        });
        Test("Kemy sink draws into an empty vessel and a full sink tops up a compatible one", () =>
        {
            Assert(KemySinkTransfer.TryPlan(new Contents(3.5f, cabinet, wine), new Contents(0, 5, water),
                KemySinkVessel.Bottle, KemySinkInput.Click, out var a), "empty bottle draw declined");
            Assert(a.Held.Volume == 3.5f && a.Held.Liquid == wine &&
                a.Sink.Volume == 0f && a.Sink.Liquid == 0, "draw did not reset the last drop");
            Assert(KemySinkTransfer.TryPlan(new Contents(60, cabinet, water), new Contents(2, 5, water),
                KemySinkVessel.Bottle, KemySinkInput.Click, out var b) &&
                b.Sink.Volume == 57 && b.Held.Volume == 5, "full sink did not draw when eligible");
        });
        Test("Kemy sink refuses mixed/full/empty and out-of-contract states before changing either end", () =>
        {
            Assert(!KemySinkTransfer.TryPlan(new Contents(5, cabinet, wine), new Contents(2, 5, water),
                KemySinkVessel.Bottle, KemySinkInput.Click, out _), "mixed drinks");
            Assert(!KemySinkTransfer.TryPlan(new Contents(60, cabinet, water), new Contents(5, 5, water),
                KemySinkVessel.Bottle, KemySinkInput.Click, out _), "two full vessels moved liquid");
            Assert(!KemySinkTransfer.TryPlan(new Contents(0, cabinet), new Contents(0, 5),
                KemySinkVessel.Bottle, KemySinkInput.Click, out _), "two empty vessels moved liquid");
            Assert(!KemySinkTransfer.TryPlan(new Contents(float.NaN, cabinet), new Contents(2, 5, water),
                KemySinkVessel.Bottle, KemySinkInput.Click, out _), "unknown quantity accepted");
            Assert(!KemySinkTransfer.TryPlan(new Contents(5, cabinet, 14), new Contents(0, 5),
                KemySinkVessel.Bottle, KemySinkInput.Click, out _), "new liquid silently treated as known");
        });
        Test("Kemy kettle click and alternate input give the same water and native cooling", () =>
        {
            var a = new Contents(10, cabinet, water);
            var b = new Contents(6.5f, 10, water, 80);
            Assert(KemySinkTransfer.TryPlan(a, b, KemySinkVessel.Kettle, KemySinkInput.Click, out var click), "click declined");
            Assert(KemySinkTransfer.TryPlan(a, b, KemySinkVessel.Kettle, KemySinkInput.LookedKettle, out var poll), "alternate declined");
            Assert(click.Sink.Volume == 7f && click.Held.Volume == 9.5f && click.Held.Heat == 56f &&
                poll.Sink.Volume == click.Sink.Volume && poll.Held.Volume == click.Held.Volume &&
                poll.Held.Heat == click.Held.Heat, "alternate, floor of free capacity, or cooling differ");
            Assert(!KemySinkTransfer.TryPlan(a, new Contents(9.25f, 10, water, 80),
                KemySinkVessel.Kettle, KemySinkInput.LookedKettle, out _), "less than one free unit was filled");
        });
        Test("Kemy soup raw-water addition preserves non-water cooking state; alternate input is kettle only", () =>
        {
            Assert(KemySinkTransfer.TryPlan(new Contents(1.25f, cabinet, water), new Contents(4, 20, water, 17),
                KemySinkVessel.Soup, KemySinkInput.Click, out var a), "water to soup declined");
            Assert(a.Held.Volume == 5.25f && a.Held.Heat == 17 && a.Sink.Volume == 0 && a.Sink.Liquid == 0,
                "soup operation changed non-water state or lost liquid");
            Assert(!KemySinkTransfer.TryPlan(new Contents(4, cabinet, wine), new Contents(4, 20, water),
                KemySinkVessel.Soup, KemySinkInput.Click, out _), "non-water used for soup");
            Assert(!KemySinkTransfer.TryPlan(new Contents(4, cabinet, water), new Contents(4, 20, water),
                KemySinkVessel.Soup, KemySinkInput.LookedKettle, out _), "alternate meant for kettle filled soup");
        });
        Test("Kemy two input paths dedupe one frame pair without suppressing a second pair", () =>
        {
            var inputs = new KemySinkTransfer.FrameInputs();
            Assert(inputs.Take(17, 100, 8) && !inputs.Take(17, 100, 8), "same press committed twice");
            Assert(inputs.Take(17, 102, 9) && inputs.Take(17, 100, 9) && inputs.Take(18, 100, 8),
                "different item actions or next frame were coalesced");
        });
        Test("Kemy legacy decline permits both negative-result projections to clear their old prediction gates", () =>
        {
            var sink = new ItemStateGate();
            var held = new ItemStateGate();
            Assert(sink.Receive(8, 1, 0, 0, 7, out _, out _) &&
                held.Receive(9, 1, 0, 0, 7, out _, out _), "cannot seed the cabinet/held cut");
            sink.Begin(29); held.Begin(29);
            Assert(!sink.Receive(9, 2, 0, 0, 7, out _, out _), "generic refresh jumped over pending prediction");
            Assert(sink.Receive(9, 2, 7, 29, 7, out bool newSink, out _) &&
                held.Receive(10, 2, 7, 29, 7, out bool newHeld, out _) &&
                newSink && newHeld && !sink.Pending && !held.Pending,
                "canonical pair with same legacy receipt did not supersede both predictions");
        });
        Test("Kemy pair revisions refuse same-sink race and old receipt before and after readmission", () =>
        {
            var ledger = new OperationLedger<object>();
            var receipt = new object();
            Assert(KemySinkTransfer.EligibleRevisions(12, 4, 12, 4) &&
                ledger.TryBegin(7, 9, receipt, out _), "aligned pair did not admit");
            Assert(!ledger.TryBegin(7, 9, new object(), out var existing) && ReferenceEquals(existing, receipt),
                "duplicate actor serial did not return original receipt");
            Assert(!KemySinkTransfer.EligibleRevisions(12, 6, 13, 6), "second actor reused old sink cut");
            Assert(!KemySinkTransfer.EligibleRevisions(12, 4, 13, 5), "stale pair after readmission");
            Assert(!KemySinkTransfer.EligibleRevisions(13, 0, 13, 0), "uninitialised item admitted");
            Assert(KemySinkTransfer.EligibleRevisions(13, 5, 13, 5) &&
                ledger.TryBegin(8, 9, new object(), out _), "fresh intent could not use current pair");
            var epoch = new ItemContentEpoch(); epoch.Record(5, 1);
            Assert(epoch.SupersedesClientScalars(7, 4) && !epoch.SupersedesClientScalars(7, 5),
                "old holder report could put back the pre-transfer quantity");
        });
    }
}
