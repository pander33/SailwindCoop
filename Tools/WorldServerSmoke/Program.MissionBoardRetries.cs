using System;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void TestMissionBoardRetries()
    {
        var book = new CanonicalMissionAccepts<object>();
        var empty = Array.Empty<MissionEntry>();
        CanonicalMissionAcceptRequest Offer(int good, int price = 75, int count = 3) => new CanonicalMissionAcceptRequest
        {
            RequestId = Guid.NewGuid(), JournalRevision = 70,
            Offer = new MissionEntry { OriginPort = 31, DestinationPort = 0, GoodPrefabIndex = good, TotalPrice = price, GoodCount = count },
        };
        var first = Offer(9);
        var other = Offer(12);
        Assert(book.StartOrRetry(first, new object(), empty, 1f) == CanonicalMissionAccepts<object>.Start.Ready, "first click");
        for (int i = 0; i < 6; i++)
        {
            float now = 1f + i * 3f;
            Assert(book.Tick(now, out var r) == CanonicalMissionAccepts<object>.Poll.Send && ReferenceEquals(r, first),
                "all sends retain first immutable offer/fence/ID");
            Assert(book.Tick(now, out _) == CanonicalMissionAccepts<object>.Poll.None, "no spin on same frame");
        }
        Assert(book.Tick(19f, out _) == CanonicalMissionAccepts<object>.Poll.Timeout &&
            book.Tick(10000f, out _) == CanonicalMissionAccepts<object>.Poll.None, "deadline releases foreground, no infinite retries");
        Assert(book.StartOrRetry(other, new object(), empty, 10001f) == CanonicalMissionAccepts<object>.Start.Ready &&
            book.Tick(10001f, out var sentOther) == CanonicalMissionAccepts<object>.Poll.Send && ReferenceEquals(other, sentOther),
            "another real offer still works");
        var late = book.FindPending(first.RequestId);
        Assert(late != null && book.FindPending(Guid.NewGuid()) == null, "late receipt must have the exact request id");
        var oldGeneration = Guid.NewGuid();
        const byte slot = 2;
        book.Confirm(late, 71, slot, oldGeneration);
        Assert(book.HasActive && book.FindPending(first.RequestId) == null,
            "late receipt neither finishes the other foreground request nor admits duplicate native effects");
        book.Reject(book.FindPending(other.RequestId));
        var rebuilt = Offer(9, price: 76);
        Assert(book.StartOrRetry(rebuilt, new object(), empty, 1f) == CanonicalMissionAccepts<object>.Start.InJournal,
            "receipt before journal blocks a stale or regenerated button");
        int effects = 0, redraws = 0;
        var matching = first.Offer;
        matching.MissionIndex = slot;
        var journal = new[] { matching };
        var generations = new Guid[CrewMissionStateMsg.MaxMissions];
        generations[slot] = oldGeneration;
        void Observe(CanonicalMissionAccepts<object>.Attempt attempt, bool active)
        {
            Assert(attempt.Request.Offer.OriginPort == 31, "redraw original port");
            redraws++;
            if (active) effects++;
        }
        book.ObserveJournal(70, journal, generations, Observe);
        Assert(redraws == 0 && book.HasOpen, "stale journal never releases a confirmed request");
        book.ObserveJournal(72, journal, null, Observe);
        Assert(redraws == 0 && book.HasOpen, "newer journal with a matching route cannot borrow the stale generation trailer");
        generations[slot] = Guid.NewGuid();
        book.ObserveJournal(72, journal, generations, Observe);
        book.ObserveJournal(73, journal, generations, Observe);
        Assert(redraws == 1 && effects == 0 && !book.HasOpen && late.Native == null &&
            book.StartOrRetry(rebuilt, new object(), journal, 1f) == CanonicalMissionAccepts<object>.Start.InJournal,
            "late confirmation of a retired exact generation never projects a reused matching route");
        Assert(book.StartOrRetry(rebuilt, new object(), empty, 2f) == CanonicalMissionAccepts<object>.Start.Ready,
            "after closing the mission, a new offer on this route is legitimate");
        book.Tick(2f, out _);
        book.Tick(21f, out _);
        var copy = Offer(9, price: 300, count: 7);
        copy.JournalRevision = 88;
        var currentNative = new object();
        Assert(book.StartOrRetry(copy, currentNative, empty, 22f) == CanonicalMissionAccepts<object>.Start.Ready,
            "a rebuilt same-route offer can retry after timeout");
        Assert(book.Tick(22f, out var original) == CanonicalMissionAccepts<object>.Poll.Send && ReferenceEquals(rebuilt, original) &&
            original.Offer.GoodCount == 3 && original.Offer.TotalPrice == 76 && original.JournalRevision == 70 &&
            ReferenceEquals(book.FindPending(original.RequestId).Native, currentNative),
            "a regenerated offer rebinds native context while the original quantity, price, fence and GUID are resent");
        var repaintedNative = new object();
        Assert(book.StartOrRetry(copy, repaintedNative, empty, 22.1f) == CanonicalMissionAccepts<object>.Start.Waiting &&
            ReferenceEquals(book.FindPending(original.RequestId).Native, repaintedNative),
            "repainting the same route during a wait rebinds only the native projection");
        var activeGeneration = Guid.NewGuid();
        book.Confirm(book.FindPending(original.RequestId), 89, slot, activeGeneration);
        book.ProjectConfirmed(Observe);
        Assert(redraws == 1 && effects == 0, "fresh success waits for a journal covering that receipt");
        generations[slot] = activeGeneration;
        book.ObserveJournal(89, journal, generations, (attempt, active) =>
        {
            Observe(attempt, active);
            Assert(ReferenceEquals(attempt.Native, repaintedNative) && attempt.Request.Offer.GoodCount == 3,
                "live effects receive the current context and the immutable grant quantity");
        });
        book.ObserveJournal(89, journal, generations, Observe);
        Assert(redraws == 2 && effects == 1 && !book.HasOpen, "one live generation projects exactly once");

        var completed = Offer(9);
        Assert(book.StartOrRetry(completed, new object(), empty, 23f) == CanonicalMissionAccepts<object>.Start.Ready,
            "later accept on the now-free route has a different request");
        // A complete journal can establish absence without any generation trailer.
        book.ObserveJournal(92, empty, null, Observe);
        book.Confirm(book.FindPending(completed.RequestId), 91, slot, Guid.NewGuid());
        book.ProjectConfirmed(Observe);
        Assert(redraws == 3 && effects == 1 && !book.HasOpen, "a late result cannot announce acceptance after the authoritative slot closed");
        book.Clear();
        Assert(!book.HasOpen && !book.HasActive && book.FindPending(rebuilt.RequestId) == null, "embedded session reuse drops old replies");
    }

    private static void TestLegacyMissionAdvertisement()
    {
        var crew = Guid.NewGuid();
        var gens = new Guid[5];
        var row = new MissionEntry { MissionIndex = 2, OriginPort = 31, DestinationPort = 0, GoodPrefabIndex = 9,
            GoodCount = 4, TotalPrice = 80, Distance = 7, DueDay = 9 };
        var hint = new LegacyMissionAdvertisement(crew, 2, 9);
        int Resolve(MissionEntry[] journal, out bool expired) => hint.Resolve(crew, 9, true, journal, gens, out expired);
        Assert(hint.Resolve(crew, 9, false, Array.Empty<MissionEntry>(), gens, out bool expired) == -1 && !expired,
            "do not infer the array index before the crew journal is ready");
        Assert(Resolve(new[] { row }, out expired) == 2 && !expired, "confirmed advertisement binds on first matching journal");
        row.DeliveredGoods++;
        Assert(Resolve(new[] { row }, out expired) == 2 && !expired, "delivery progress doesn't change identity");
        Assert(Resolve(Array.Empty<MissionEntry>(), out expired) == -1 && expired, "closed slot retires fallback");
        Assert(hint.Resolve(Guid.NewGuid(), 9, true, new[] { row }, gens, out expired) == -1 && expired, "no cross-crew reuse");
        Assert(hint.Resolve(crew, 11, true, new[] { row }, gens, out expired) == -1 && expired, "no id-to-prefab reuse");
        gens[2] = Guid.NewGuid();
        Assert(Resolve(new[] { row }, out expired) == -1 && expired, "generation change invalidates even an identical product");
        gens[2] = Guid.Empty;
        row.DestinationPort++;
        Assert(Resolve(new[] { row }, out expired) == -1 && expired, "recycled numeric slot does not inherit old cargo without a generation");
    }
}
