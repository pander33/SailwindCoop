using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Mono.Cecil;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

internal static partial class Program
{
    // Same ownership contract as T14: Dispose cancels pending work AND removes a lease
    // created by a late router response. No socket or real router is used here.
    private sealed class DelayedT15Router : IInternetMapping
    {
        internal readonly TaskCompletionSource<RouterPortResult> Reply = new TaskCompletionSource<RouterPortResult>();
        internal bool Withdrawn, Mapped, Shared;
        internal int Calls, Port;
        internal IPAddress Address { get; set; }
        public RouterPortResult ReadLease(out IPAddress address)
        {
            address = Address;
            return Shared ? RouterPortResult.SharedAddress : address == null ? RouterPortResult.Refused : RouterPortResult.Opened;
        }
        public Task<RouterPortResult> Open(int port) { ++Calls; Port = port; return Reply.Task; }
        public Task CloseAsync() { Withdrawn = true; Mapped = false; return Task.CompletedTask; }
        internal void Complete(RouterPortResult result, string address = "203.0.113.42")
        {
            Address = result == RouterPortResult.Opened ? IPAddress.Parse(address) : null;
            Mapped = !Withdrawn && result == RouterPortResult.Opened;
            Reply.SetResult(result);
        }
    }

    // Two leases on the same IGD key are indistinguishable to the router. A late
    // delete would remove the next session's rule if its Add were allowed to overlap.
    private sealed class T15PortRule { internal int Owner; }
    private sealed class SharedKeyT15Router : IInternetMapping
    {
        private readonly T15PortRule _rule;
        private readonly int _id;
        internal readonly TaskCompletionSource<bool> Removed = new TaskCompletionSource<bool>();
        internal bool Started, Closing;
        internal SharedKeyT15Router(T15PortRule rule, int id) { _rule = rule; _id = id; }
        public RouterPortResult ReadLease(out IPAddress address)
        {
            address = IPAddress.Parse("203.0.113.42");
            return RouterPortResult.Opened;
        }
        public Task<RouterPortResult> Open(int port) { Started = true; _rule.Owner = _id; return Task.FromResult(RouterPortResult.Opened); }
        public Task CloseAsync() { Closing = true; return Removed.Task; }
        internal void ArriveDelete() { _rule.Owner = 0; Removed.TrySetResult(true); }
    }

    private sealed class T15LoopbackMapping : IInternetMapping
    {
        private readonly RouterPortMapping _mapping;
        internal T15LoopbackMapping(LoopbackIgd router) { _mapping = router.Mapper(leaseSeconds: 2); }
        public Task<RouterPortResult> Open(int port) => _mapping.OpenAsync(port, System.Threading.CancellationToken.None);
        public Task CloseAsync() => _mapping.CloseAsync();
        public RouterPortResult ReadLease(out IPAddress address) => _mapping.ReadLease(out address);
    }
    private static void RunOpenToInternetTests()
    {
        foreach (RouterPortResult outcome in Enum.GetValues(typeof(RouterPortResult)))
            Test("HostThisGame T15 nonblocking open, result and close: " + outcome, () =>
            {
                var router = new DelayedT15Router(); bool allowed = false;
                var session = new EmbeddedInternetSession(() => router);
                var ticket = new object();
                Assert(session.State == InternetAccess.Closed && !allowed && session.Endpoint == "", "initially closed");
                Assert(session.TryOpen(ticket, 7777, open => allowed = open) && allowed &&
                    session.State == InternetAccess.Opening && !router.Reply.Task.IsCompleted && router.Port == 7777, "opening is immediate");
                Assert(!session.TryOpen(ticket, 7777, open => allowed = open) && router.Calls == 1, "no duplicate router request");
                router.Complete(outcome); session.Poll(ticket);
                if (outcome == RouterPortResult.Opened)
                    Assert(allowed && session.State == InternetAccess.Open && session.Endpoint == "203.0.113.42:7777" &&
                        session.Text == "Friends can join at 203.0.113.42:7777" && router.Mapped, "copy and show the actual endpoint");
                else if (outcome == RouterPortResult.SharedAddress)
                    Assert(!allowed && session.State == InternetAccess.SharedAddress && session.Endpoint == "" && router.Withdrawn &&
                        session.Text == "Your provider does not give you a public address. Use Steam or a VPN.", "shared address not admitted");
                else
                    Assert(allowed && session.State == InternetAccess.OpenManually && session.Endpoint == "" &&
                        session.Text == "Forward UDP port 7777 to this computer in your router settings.", "manual forwarding keeps admission");
                session.Close(); session.Close();
                Assert(!allowed && !router.Mapped && router.Withdrawn && session.State == InternetAccess.Closed &&
                    session.Text == "" && session.Endpoint == "", "idempotent close clears admission and private address");
            });
        foreach (bool recover in new[] { true, false })
            Test("HostThisGame T15 lost renewal reply keeps guests and retries; recovery=" + recover, () =>
            {
                using var igd = new LoopbackIgd { DropAddressCount = recover ? 1 : int.MaxValue };
                var session = new EmbeddedInternetSession(() => new T15LoopbackMapping(igd));
                var ticket = new object(); int disconnects = 0;
                bool Until(Func<bool> done) => System.Threading.SpinWait.SpinUntil(() => { session.Poll(ticket); return done(); }, 4200);
                try
                {
                    Assert(session.TryOpen(ticket, 7777, open => { if (!open) ++disconnects; }) &&
                        Until(() => session.State == InternetAccess.Open), "initial forwarding confirmed");
                    Assert(Until(() => igd.DroppedAddressReplies > 0) && disconnects == 0 && igd.Mapped, "single missed reply is not a disconnect");
                    if (recover)
                    {
                        Assert(Until(() => igd.Leases.Count >= 2) && session.State == InternetAccess.Open &&
                            session.Endpoint != "" && disconnects == 0 && igd.DroppedAddressReplies == 1, "retry renews without toggling WAN");
                    }
                    else
                    {
                        Assert(Until(() => session.State == InternetAccess.OpenManually) &&
                            igd.DroppedAddressReplies == 2 && disconnects == 0 && session.Endpoint == "" &&
                            session.Text == "Forward UDP port 7777 to this computer in your router settings." &&
                            igd.Mapped && igd.DeleteAttempts == 0, "bounded retry leaves admission and last mapping intact, without claiming verified reachability");
                    }
                }
                finally { session.Close(); session.WaitForRemoval(); }
                Assert(disconnects == 1 && !igd.Mapped && igd.Deletions == 1, "owner close still removes only its rule");
            });
        foreach (string invalid in new[] { null, "", "not-an-address", "2001:db8::1", "127", "0.0.0.0" })
            Test("HostThisGame T15 unverifiable WAN IPv4 on renewal is not confirmed CGNAT: " + (invalid ?? "(missing element)"), () =>
            {
                using var igd = new LoopbackIgd();
                var session = new EmbeddedInternetSession(() => new T15LoopbackMapping(igd));
                var ticket = new object(); int disconnects = 0;
                bool Until(Func<bool> done) => System.Threading.SpinWait.SpinUntil(() => { session.Poll(ticket); return done(); }, 4200);
                try
                {
                    Assert(session.TryOpen(ticket, 7777, open => { if (!open) ++disconnects; }) &&
                        Until(() => session.State == InternetAccess.Open), "initial forwarding confirmed");
                    igd.Public = invalid;
                    Assert(Until(() => session.State != InternetAccess.Open) && session.State == InternetAccess.OpenManually &&
                        igd.AddressReads == 3 && disconnects == 0 && session.Endpoint == "" && igd.Mapped && igd.DeleteAttempts == 0,
                        "unusable addresses must be retried, then require manual forwarding; no invented CGNAT confirmation");
                }
                finally { session.Close(); session.WaitForRemoval(); }
            });
        Test("HostThisGame T15 router publishes the shared renewal and clears the address in one snapshot", () =>
        {
            using var igd = new LoopbackIgd();
            using var router = igd.Mapper(leaseSeconds: 2);
            Assert(igd.Open(router) == RouterPortResult.Opened && router.ReadLease(out var initial) == RouterPortResult.Opened &&
                initial.Equals(IPAddress.Parse(igd.Public)), "initial public lease and address");
            igd.Public = "100.64.1.1";
            Assert(System.Threading.SpinWait.SpinUntil(() => router.ReadLease(out var address) == RouterPortResult.SharedAddress &&
                address == null && !igd.Mapped, 2500), "shared renewal visible without obsolete public endpoint");
        });
        foreach (bool delayPoll in new[] { false, true })
            Test("HostThisGame T15 shared renewal closes admission and explains why; delayed first poll=" + delayPoll, () =>
            {
                var router = new DelayedT15Router(); bool allowed = false;
                var session = new EmbeddedInternetSession(() => router); var ticket = new object();
                try
                {
                    Assert(session.TryOpen(ticket, 37600, x => allowed = x), "start");
                    router.Complete(RouterPortResult.Opened);
                    if (!delayPoll) { session.Poll(ticket); Assert(session.State == InternetAccess.Open && allowed, "initial public lease"); }
                    router.Address = null; router.Shared = true; // T14 renewal saw a shared address.
                    session.Poll(ticket);
                    Assert(!allowed && session.State == InternetAccess.SharedAddress && session.Endpoint == "" && router.Withdrawn &&
                        session.Text == "Your provider does not give you a public address. Use Steam or a VPN.",
                        "current shared renewal must override the historical successful open");
                }
                finally { session.Close(); }
            });
        Test("HostThisGame T15 loss of a confirmed lease before the first poll is not manual forwarding", () =>
        {
            var router = new DelayedT15Router(); bool allowed = false;
            var session = new EmbeddedInternetSession(() => router); var ticket = new object();
            try
            {
                Assert(session.TryOpen(ticket, 37601, x => allowed = x), "start");
                router.Complete(RouterPortResult.Opened);
                router.Address = null; // Renewal invalidated the lease without a known shared address.
                session.Poll(ticket);
                Assert(!allowed && session.State == InternetAccess.Closed && session.Endpoint == "" && router.Withdrawn,
                    "an expired successful lease is closed even when its initial success was not polled");
            }
            finally { session.Close(); }
        });
        Test("HostThisGame T15 close, restart and late success cannot change the new generation", () =>
        {
            var old = new DelayedT15Router(); var fresh = new DelayedT15Router();
            int n = 0; var session = new EmbeddedInternetSession(() => n++ == 0 ? old : fresh);
            var first = new object(); var next = new object(); bool oldGate = false, newGate = false;
            Assert(session.TryOpen(first, 4777, x => oldGate = x), "first open");
            session.Poll(next);
            Assert(!oldGate && old.Withdrawn && session.State == InternetAccess.Closed, "replacement starts closed");
            Assert(session.TryOpen(next, 4777, x => newGate = x), "new open");
            old.Complete(RouterPortResult.Opened);
            session.Poll(next);
            Assert(newGate && !old.Mapped && session.State == InternetAccess.Opening && session.Endpoint == "", "late success ignored");
            fresh.Complete(RouterPortResult.Opened, "2001:db8::17"); session.Poll(next);
            Assert(newGate && session.Endpoint == "[2001:db8::17]:4777", "bracketed IPv6");
            session.Close(); Assert(!newGate && !fresh.Mapped, "shutdown releases new mapping");
        });
        Test("HostThisGame T15 the shared UDP key waits for actual deletion across controllers and skipped generations", () =>
        {
            var rule = new T15PortRule();
            var old = new SharedKeyT15Router(rule, 1); var skipped = new SharedKeyT15Router(rule, 2);
            var fresh = new SharedKeyT15Router(rule, 3);
            var a = new EmbeddedInternetSession(() => old); var b = new EmbeddedInternetSession(() => skipped);
            var c = new EmbeddedInternetSession(() => fresh); var owner = new object(); bool allowed = false;
            Assert(a.TryOpen(owner, 35111, x => { }), "first starts"); a.Poll(owner);
            a.Close();
            Assert(old.Closing && !old.Removed.Task.IsCompleted && rule.Owner == 1, "late physical Delete while game already closed");
            var stop = System.Diagnostics.Stopwatch.StartNew();
            a.WaitForRemoval();
            Assert(stop.ElapsedMilliseconds <= 2000 && !old.Removed.Task.IsCompleted && rule.Owner == 1,
                "stop has one <=2s budget even when physical router cleanup is still pending");
            Assert(b.TryOpen(owner, 35111, x => { }), "waiting generation"); b.Poll(owner);
            Assert(!skipped.Started, "a following Add must not overtake actual removal");
            b.Close();
            Assert(c.TryOpen(owner, 35111, x => allowed = x), "replacement host opens the admission gate");
            c.Poll(owner); Assert(allowed && !fresh.Started && c.State == InternetAccess.Opening, "cancelled intermediate generation preserves barrier");
            old.ArriveDelete();
            Assert(System.Threading.SpinWait.SpinUntil(() => { c.Poll(owner); return c.State == InternetAccess.Open; }, 1000) &&
                !skipped.Started && rule.Owner == 3 && allowed, "no delayed deletion of the new lease");
            c.Close(); fresh.ArriveDelete(); Assert(!allowed && rule.Owner == 0, "last owner cleaned");
        });
        Test("HostThisGame T15 restricts the offer to published direct owners and both menus use owner controls", () =>
        {
            Assert(!EmbeddedInternetSession.CanOffer(false, true, 7777) && !EmbeddedInternetSession.CanOffer(true, false, 7777) &&
                !EmbeddedInternetSession.CanOffer(true, true, 0) && EmbeddedInternetSession.CanOffer(true, true, 7777), "owner and real bound direct port required");
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var types = dll.MainModule.Types;
            bool Calls(string type, string method, string target) => types.Single(t => t.Name == type).Methods.Single(m => m.Name == method)
                .Body.Instructions.Any(i => i.Operand is MethodReference called && called.Name == target);
            Assert(Calls("EmbeddedHostController", "ReleaseCandidateResources", "CloseToInternet"), "stop/title/quit close the mapping");
            Assert(Calls("CoopMenuUI", "HostCommand", "TryOpenToInternet") && Calls("CoopMenuUI", "HostCommand", "CloseToInternet") &&
                Calls("CoopMenuUI", "DrawHostControls", "get_PreviewInternetButton") &&
                Calls("GameMenuUI", "HostControls", "get_PreviewInternetButton"), "both actual menus share guarded controller commands");
        });
    }
}
