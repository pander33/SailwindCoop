using System;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestEmbeddedOwnerAdmission()
    {
        var route = new EmbeddedOwnerRoute();
        var differentRoute = new EmbeddedOwnerRoute();
        var owner = Guid.NewGuid();
        var differentPlayer = Guid.NewGuid();
        const uint session = 6;
        string key = new string('a', 64);
        string differentKey = new string('b', 64);
        var attempt = new EmbeddedOwnerAdmission(route, owner, key);
        Assert(!attempt.TryClaimTransport(null, session) &&
            !attempt.TryClaimTransport(differentRoute, session) && !attempt.TryClaimTransport(route, 0) &&
            !attempt.TryAcceptVerifiedIdentity(route, session, owner, key),
            "identity alone, another route, and a missing transport claim do not admit an owner");
        Assert(attempt.TryClaimTransport(route, session) && !attempt.TryClaimTransport(route, session + 1),
            "exact transport claim binds the attempt once");
        Assert(!attempt.TryAcceptVerifiedIdentity(route, session, differentPlayer, key) &&
            !attempt.TryAcceptVerifiedIdentity(route, session, owner, differentKey) &&
            !attempt.TryAcceptVerifiedIdentity(route, session + 1, owner, key) &&
            !attempt.TryAcceptVerifiedIdentity(differentRoute, session, owner, key) &&
            !attempt.TryAcceptModCheck(route, session, owner, key),
            "each cut requires the same verified identity, route, and server-side session in order");
        Assert(attempt.TryAcceptVerifiedIdentity(route, session, owner, key) &&
            !attempt.TryAcceptPlaying(route, session, owner, key) && !attempt.IsOwnerPlaying,
            "a verified owner is not yet a playing owner");
        Assert(!attempt.TryAcceptModCheck(differentRoute, session, owner, key) &&
            !attempt.TryAcceptModCheck(route, session + 1, owner, key) &&
            !attempt.TryAcceptModCheck(route, session, owner, differentKey) &&
            attempt.TryAcceptModCheck(route, session, owner, key) &&
            !attempt.TryAcceptModCheck(route, session, owner, key),
            "mod result from another connection or identity is discarded; accepted result advances once");
        Assert(!attempt.TryAcceptPlaying(route, session, differentPlayer, key) &&
            !attempt.TryAcceptPlaying(route, session + 1, owner, key) &&
            !attempt.TryAcceptPlaying(differentRoute, session, owner, key) &&
            attempt.TryAcceptPlaying(route, session, owner, key) && attempt.IsOwnerPlaying &&
            !attempt.TryAcceptPlaying(route, session, owner, key),
            "publish readiness only once for the verified, staged owner");
        attempt.Cancel();
        Assert(!attempt.IsOwnerPlaying && !attempt.TryClaimTransport(route, session),
            "cancellation cannot be used to reopen the same attempt");

        var cancelled = new EmbeddedOwnerAdmission(route, owner, key);
        Assert(cancelled.TryClaimTransport(route, session) &&
            cancelled.TryAcceptVerifiedIdentity(route, session, owner, key), "pre-mod owner state");
        cancelled.Cancel();
        Assert(!cancelled.TryAcceptModCheck(route, session, owner, key) &&
            !cancelled.TryAcceptPlaying(route, session, owner, key), "cancelled mod and ready events are stale");
        var next = new EmbeddedOwnerAdmission(differentRoute, owner, key);
        Assert(!next.TryClaimTransport(route, session) && next.TryClaimTransport(differentRoute, session),
            "same profile and reused session number do not authorize a previous route");
    }

    private static void TestEmbeddedOwnerAttemptLifetime()
    {
        long now = 100;
        Guid owner = Guid.NewGuid();
        string key = new string('a', 64);
        const uint sid = 9;
        var generation = new EmbeddedOwnerAttemptLifetime(owner, key, () => now, 10);
        var otherGeneration = new EmbeddedOwnerAttemptLifetime(owner, key, () => now, 10);
        Assert(generation.TryBegin(out var first) && !generation.TryBegin(out _) &&
            otherGeneration.TryBegin(out var foreign) && !generation.TryClaimTransport(foreign, sid) &&
            generation.TryClaimTransport(first, sid), "one provisional slot, bound to its generation and transport");
        Assert(generation.TryAcceptVerifiedIdentity(first, sid, owner, key), "ordinary verified identity enters mod check");
        now = 110;
        Assert(!generation.TryAcceptModCheck(first, sid, owner, key),
            "deadline is inclusive");
        now = 109;
        Assert(!generation.TryAcceptModCheck(first, sid, owner, key) && !generation.TryBegin(out _) &&
            generation.TryExpire(out var expired) && expired.Session == sid && ReferenceEquals(expired.Route, first) && !generation.TryExpire(out _),
            "expiry is inclusive and yields exact claimed session exactly once; no replacement before cleanup");

        Assert(generation.TryBegin(out var second) && !generation.TryCancel(first, out _) &&
            !generation.TryClaimTransport(first, sid) && generation.TryClaimTransport(second, sid) &&
            !generation.ObserveDisconnect(first, sid) && !generation.ObserveDisconnect(second, sid + 1),
            "reused transport ID and delayed callbacks cannot mutate the replacement route");
        Assert(generation.TryAcceptVerifiedIdentity(second, sid, owner, key) &&
            generation.TryAcceptModCheck(second, sid, owner, key) &&
            generation.TryAcceptPlaying(second, sid, owner, key) && generation.IsOwnerPlaying,
            "only the exact ordinary admitted owner becomes Playing");
        now = 190;
        Assert(!generation.TryExpire(out _) && !generation.TryCancel(second, out _) &&
            generation.IsOwnerPlaying && !generation.TryBegin(out _) &&
            generation.ObserveDisconnect(second, sid) && !generation.IsOwnerPlaying,
            "startup expiry and pending cancellation do not apply to a playing owner");
        Assert(generation.TryBegin(out var third) && generation.TryCancel(third, out var cancelled) &&
            cancelled.Session == 0 && ReferenceEquals(cancelled.Route, third) && !generation.TryClaimTransport(third, sid), "unclaimed cancellation is terminal");
        Assert(generation.TryBegin(out var fourth) && generation.TryClaimTransport(fourth, sid) &&
            generation.CloseGeneration().Session == sid && generation.CloseGeneration().Route == null &&
            !generation.TryBegin(out _) && !generation.TryAcceptVerifiedIdentity(fourth, sid, owner, key),
            "shutdown returns only its actual session and permanently closes the generation");
        now = 200;
        var freshGeneration = new EmbeddedOwnerAttemptLifetime(owner, key, () => now, 10);
        Assert(freshGeneration.TryBegin(out var regressed), "start regression fixture");
        now = 209;
        Assert(freshGeneration.TryClaimTransport(regressed, sid), "record the latest monotonic observation");
        now = 205;
        Assert(!freshGeneration.TryAcceptVerifiedIdentity(regressed, sid, owner, key),
            "clock regression within the original timeout still invalidates admission");
        now = 209;
        Assert(!freshGeneration.TryAcceptVerifiedIdentity(regressed, sid, owner, key) &&
            freshGeneration.TryExpire(out var fault) && fault.Session == sid && ReferenceEquals(fault.Route, regressed),
            "clock recovery cannot revive an invalidated route and cleanup retains its exact binding");
        Assert(freshGeneration.TryBegin(out var pending) && freshGeneration.TryClaimTransport(pending, sid) &&
            freshGeneration.TryCancel(pending, out var pendingCancel) && pendingCancel.Session == sid &&
            ReferenceEquals(pendingCancel.Route, pending), "claimed cancellation identifies the exact pending peer");
    }
}
