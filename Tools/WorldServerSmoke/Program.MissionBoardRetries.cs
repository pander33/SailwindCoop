using System;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void TestMissionBoardRetries()
    {
        var book = new CanonicalMissionAccepts<object>();
        var empty = Array.Empty<MissionEntry>();
        CanonicalMissionAcceptRequest Offer(int good, int price = 75) => new CanonicalMissionAcceptRequest
        {
            RequestId = Guid.NewGuid(), JournalRevision = 70,
            Offer = new MissionEntry { OriginPort = 31, DestinationPort = 0, GoodPrefabIndex = good, TotalPrice = price },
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
        book.Finish(late, 71);
        Assert(book.HasActive && book.FindPending(first.RequestId) == null && late.Native == null,
            "late receipt neither finishes the other foreground request nor projects native side effects twice");
        book.Finish(book.FindPending(other.RequestId), null);
        var rebuilt = Offer(9, price: 76);
        Assert(book.StartOrRetry(rebuilt, new object(), empty, 1f) == CanonicalMissionAccepts<object>.Start.InJournal,
            "receipt before journal blocks a stale or regenerated button");
        int redraws = 0;
        book.ObserveJournal(70, _ => redraws++);
        Assert(redraws == 0 && book.HasOpen, "stale journal never releases a confirmed request");
        book.ObserveJournal(72, offer => { Assert(offer.OriginPort == 31, "redraw original port"); redraws++; });
        book.ObserveJournal(73, _ => redraws++);
        Assert(redraws == 1 && !book.HasOpen && book.StartOrRetry(rebuilt, new object(), new[]{first.Offer}, 1f) ==
            CanonicalMissionAccepts<object>.Start.InJournal, "journal takes over duplicate protection");
        Assert(book.StartOrRetry(rebuilt, new object(), empty, 2f) == CanonicalMissionAccepts<object>.Start.Ready,
            "after closing the mission, a new offer on this route is legitimate");
        book.Tick(2f, out _);
        book.Tick(21f, out _);
        var copy = Offer(9, price: 300);
        copy.JournalRevision = 88;
        Assert(book.StartOrRetry(copy, new object(), empty, 22f) == CanonicalMissionAccepts<object>.Start.Ready &&
            book.Tick(22f, out var original) == CanonicalMissionAccepts<object>.Poll.Send && ReferenceEquals(rebuilt, original),
            "a timeout followed by a click on a regenerated board is a lookup/resend of the old request");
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
