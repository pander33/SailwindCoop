using System;
using System.Collections.Generic;
using System.Net;
using SailwindCoop.WorldServer;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static void RunDirectGuestScope(string root)
    {
        Test("HostThisGame T13: direct subnet membership, VPNs and fallback", () =>
        {
            DirectGuestScope.Subnet S(string a, int n) => new DirectGuestScope.Subnet(IPAddress.Parse(a), n);
            var active = new[] { S("192.168.1.5",24), S("26.0.0.5",8), S("100.64.0.7",10), S("2a00:1:100::f",48), S("8.0.0.1",7), S("10.0.0.1",0) };
            foreach (var a in new[] {"127.0.0.2","::1","192.168.1.20","::ffff:192.168.1.20","26.10.1.1","100.100.1.1","fe80::1","2a00:1:100::2"})
                Assert(DirectGuestScope.IsLocal(IPAddress.Parse(a), active), "local: " + a);
            foreach (var a in new[] {"192.168.2.20","8.8.8.8","2a00:1:101::1","100.128.0.1"})
                Assert(!DirectGuestScope.IsLocal(IPAddress.Parse(a), active), "foreign: " + a);
            Assert(DirectGuestScope.IsLocal(IPAddress.Parse("192.168.2.20"), null) &&
                !DirectGuestScope.IsLocal(IPAddress.Parse("8.8.8.8"), null) &&
                !DirectGuestScope.IsLocal(IPAddress.Parse("192.168.2.20"), Array.Empty<DirectGuestScope.Subnet>()), "initial read failure is distinct from known empty");
        });
        Test("HostThisGame T13: LAN and mixed direct sources preserve loopback and relay separation", () =>
        {
            var log = new List<string>(); long now = 0;
            var scope = new EmbeddedDirectGuestSources(() => new[] { new DirectGuestScope.Subnet(IPAddress.Parse("192.168.1.5"), 24) }, () => now, log.Add);
            scope.Refresh(); Assert(System.Threading.SpinWait.SpinUntil(() => scope.HasSnapshot, 3000), "worker publishes snapshot");
            var remote = IPAddress.Parse("8.8.8.9");
            Assert(scope.Classify(IPAddress.Loopback, 2222, out var loop) && !loop.IsRelay, "no Steam: local loopback");
            Assert(!scope.Classify(remote, 2222, out _) && !scope.Classify(remote, 2223, out _) && log.Count == 1 &&
                !log[0].Contains("8.8.8.9"), "one redacted refusal per address per minute");
            now = 60000; Assert(!scope.Classify(remote, 2222, out _) && log.Count == 2, "logging resumes after one minute");
            var mixed = new EmbeddedRelayGuestSources(null, null, () => true, () => true, _ => false, scope);
            Assert(!mixed.Classify(remote, 2222, out _), "mixed direct path also filtered");
            scope.InternetOpen = true;
            Assert(mixed.Classify(remote, 2222, out var leased) && !leased.IsRelay && leased.StillAllowed(), "mixed open");
            scope.InternetOpen = false;
            Assert(!leased.StillAllowed(), "mixed lease reevaluates");
        });
        Test("HostThisGame T13: background refresh retains previous adapter inventory on read failure", () =>
        {
            long now = 0; int reads = 0;
            var old = new DirectGuestScope.Subnet(IPAddress.Parse("26.0.0.5"), 8);
            var fresh = new DirectGuestScope.Subnet(IPAddress.Parse("100.64.0.7"), 10);
            int ownerThread = Environment.CurrentManagedThreadId;
            int workerThread = 0;
            var policy = new EmbeddedDirectGuestSources(() =>
            {
                workerThread = Environment.CurrentManagedThreadId;
                int read = System.Threading.Interlocked.Increment(ref reads);
                if (read == 2) throw new InvalidOperationException("fixture adapter failure");
                return new[] { read == 1 ? old : fresh };
            }, () => now, _ => {});
            void Refresh()
            {
                policy.Refresh();
                Assert(System.Threading.SpinWait.SpinUntil(() => !policy.IsRefreshing, 3000), "worker completed");
            }
            Refresh();
            Assert(workerThread != ownerThread && reads == 1 && policy.HasSnapshot, "background initial read");
            now = 29999; Refresh(); Assert(reads == 1, "one read per 30s");
            now = 30000; Refresh();
            Assert(policy.Classify(IPAddress.Parse("26.10.1.1"), 2222, out var oldLease) && reads == 2 &&
                !policy.Classify(IPAddress.Parse("100.100.1.1"), 2222, out _), "failed read retains exact previous list");
            now = 60000; Refresh();
            Assert(reads == 3 && !oldLease.StillAllowed() && policy.Classify(IPAddress.Parse("100.100.1.1"), 2222, out _), "success replaces list");
        });
        foreach (var kind in new[] {"wan","lan","steam"})
        {
            Test("HostThisGame T13: closing internet selectively retires Playing " + kind, () =>
            {
                using var f = new M4EmbeddedGuestHarness(root, "scope-" + kind, 2);
                var policy = new EmbeddedDirectGuestSources(() => null, () => 0, _ => {});
                bool Classify(IPAddress ignored, int port, out EmbeddedGuestAdmission.GuestTransportLease lease)
                {
                    if (kind == "steam") { lease = new EmbeddedGuestAdmission.GuestTransportLease(true, () => true); return true; }
                    return policy.Classify(IPAddress.Parse(kind == "wan" ? "8.8.8.8" : "10.1.2.3"), port, out lease);
                }
                Assert(f.Gate.TryInstallGuestSourceClassifier(f.Lease, Classify), "install before admission");
                var owner = f.PublishFirstOwner(out _);
                if (kind == "wan") Assert(f.Reserve(2) == EmbeddedGuestAdmission.Admission.Closed, "starts closed");
                policy.InternetOpen = true;
                var guest = f.Hello(2, f.B); f.Apply(guest, f.ReachFence(guest));
                Assert(f.Host.PlayingCount == 2, "owner and guest playing");
                policy.InternetOpen = false; f.Host.Tick(f.Host.ClockMs);
                Assert(f.Host.PlayingCount == (kind == "wan" ? 1 : 2) && f.Host.Sessions.ById.ContainsKey(owner.SessionId) &&
                    f.Host.Sessions.ById.ContainsKey(guest.SessionId) == (kind != "wan"), "selective retirement");
            });
        }
    }
}