using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void RunNetworkAuditTests()
    {
        Test("ModApi: state quota tracks bytes per peer, refills, and resets on departure", () =>
        {
            var router = new ModApiRouter(new NullTransport());
            const int oneSecond = 256 * 1024;
            Assert(router.TryConsumeStateWriteQuota(1, 0, oneSecond), "First debit rejected");
            Assert(router.TryConsumeStateWriteQuota(1, 0, oneSecond), "Burst debit rejected");
            Assert(!router.TryConsumeStateWriteQuota(1, 0, 1), "Tick zero refilled the bucket");
            Assert(router.TryConsumeStateWriteQuota(2, 0, 1), "One peer exhausted another peer's budget");
            Assert(router.TryConsumeStateWriteQuota(1, 500, oneSecond / 2), "Half-second refill is wrong");
            Assert(!router.TryConsumeStateWriteQuota(1, 500, 1), "Refill exceeded elapsed time");
            router.OnPeerDisconnected(1, 1);
            Assert(router.TryConsumeStateWriteQuota(1, 500, oneSecond), "Reconnect inherited a spent budget");
        });
        Test("ModApi: small transactions also respect the per-peer operation budget", () =>
        {
            var router = new ModApiRouter(new NullTransport());
            for (int i = 0; i < 2 * ModApiRouter.StateWritesPerSecPerPeer; i++)
                Assert(router.TryConsumeStateWriteQuota(3, 100, 64), "Operation budget depleted too early");
            Assert(!router.TryConsumeStateWriteQuota(3, 100, 64), "Operation budget not enforced");
            Assert(router.TryConsumeStateWriteQuota(3, 1100, 64), "Operation budget never recovered");
        });
    }
}
