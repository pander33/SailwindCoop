using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Server;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestDiceEscrowCrashRecovery(string tempRoot)
    {
        const string key = "dice_escrow";
        string world = Path.Combine(tempRoot, "dice-escrow-crash");
        var config = new ServerConfig { WorldId = "dice-escrow", UseRealStarterWorld = false };
        Guid first = Guid.NewGuid(), second = Guid.NewGuid(), shared = Guid.NewGuid();
        long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Guid[] players = { first, second };

        using (var host = new WorldServerHost(world, new NullTransport(), config))
        {
            var a = host.Database.GetOrCreatePlayer(first, "Skipper A", "");
            var b = host.Database.GetOrCreatePlayer(second, "Skipper B", "");
            var crew = new CrewRecord { CrewId = shared, IsExplicitTeam = true, UseSharedTreasury = true };
            crew.MemberPlayerIds.AddRange(players);
            host.Database.Crews[shared] = crew;
            a.CrewId = b.CrewId = shared;
            crew.Treasury[0] = 30;
            host.ExecuteAdminCommand("save");
            ulong op = host.Database.LastOperationId;
            Assert(!host.Economy.TryFundDiceEscrow(Guid.NewGuid(), 0, 20, players, utc) &&
                op == host.Database.LastOperationId && crew.Treasury[0] == 30, "Shared treasury must cover both stakes; no partial debit");
            Guid id = Guid.NewGuid();
            Assert(host.Economy.TryFundDiceEscrow(id, 0, 10, players, utc) && crew.Treasury[0] == 10 &&
                host.Database.Sidecars.ContainsKey(key), "Shared stakes are debited together");
            Assert(!host.Economy.TryFundDiceEscrow(id, 0, 1, players, utc), "Open escrow ID cannot be funded twice");
            host.SimulateCrashDispose();
        }
        // Crash before a new checkpoint. The same WAL op contains both the debit and the held stake.
        using (var host = new WorldServerHost(world, new NullTransport(), config))
        {
            Assert(host.Database.Crews[shared].Treasury[0] == 30 && !host.Database.Sidecars.ContainsKey(key),
                "Restart must refund held stakes to the original shared treasury");
            host.SimulateCrashDispose();
        }
        using (var host = new WorldServerHost(world, new NullTransport(), config))
        {
            Assert(host.Database.Crews[shared].Treasury[0] == 30 && !host.Database.Sidecars.ContainsKey(key),
                "Crash after the recovery WAL append must not refund twice");
            var a = host.Database.Players[first];
            var b = host.Database.Players[second];
            host.Database.Crews[shared].UseSharedTreasury = false;
            a.Currencies[0] = b.Currencies[0] = 50;
            host.ExecuteAdminCommand("save");
            Guid paid = Guid.NewGuid();
            Assert(host.Economy.TryFundDiceEscrow(paid, 0, 20, players, utc), "Fund payout game");
            host.Economy.CloseDiceEscrow(paid, new[] { first }, utc);
            Assert(a.Currencies[0] == 70 && b.Currencies[0] == 30, "Winner received pot once");
            host.SimulateCrashDispose();
        }
        string zip;
        using (var host = new WorldServerHost(world, new NullTransport(), config))
        {
            var a = host.Database.Players[first];
            var b = host.Database.Players[second];
            Assert(a.Currencies[0] == 70 && b.Currencies[0] == 30, "Settled WAL game must not be re-refunded");
            Guid id = Guid.NewGuid();
            Assert(host.Economy.TryFundDiceEscrow(id, 0, 10, players, utc), "Fund game for backup");
            using (var backups = new WorldBackupService(host, _ => { }, msg => throw new Exception(msg)))
                backups.Request();
            zip = Directory.GetFiles(Path.Combine(world, "backups"), "*.zip").Single();
            host.SimulateCrashDispose();
        }
        string restored = Path.Combine(tempRoot, "dice-escrow-backup-restored");
        ZipFile.ExtractToDirectory(zip, restored);
        using (var host = new WorldServerHost(restored, new NullTransport(), config))
        {
            var a = host.Database.Players[first];
            var b = host.Database.Players[second];
            Assert(a.Currencies[0] == 70 && b.Currencies[0] == 30 && !host.Database.Sidecars.ContainsKey(key),
                "Restoring from checkpoint-only ZIP must refund without active WAL");
            Guid id = Guid.NewGuid();
            Assert(host.Economy.TryFundDiceEscrow(id, 0, 10, players, utc), "Fund overflow game");
            var applied = host.Economy.ApplyBalanceAdjustment(first, Guid.NewGuid(), 0, int.MaxValue - a.Currencies[0], utc);
            Assert(applied.Status == (byte)OperationReceiptStatus.Applied, "Create full wallet");
            host.ExecuteAdminCommand("save");
            host.SimulateCrashDispose();
        }
        using (var host = new WorldServerHost(restored, new NullTransport(), config))
        {
            var a = host.Database.Players[first];
            var b = host.Database.Players[second];
            Assert(a.Currencies[0] == int.MaxValue && b.Currencies[0] == 30 && host.Database.Sidecars.ContainsKey(key),
                "Recovery does not lose overflowing claim or prevent other refunds");
            var applied = host.Economy.ApplyBalanceAdjustment(first, Guid.NewGuid(), 0, -20, utc);
            Assert(applied.Status == (byte)OperationReceiptStatus.Applied, "Create room for pending refund");
            Assert(host.Economy.RecoverDiceEscrows(refundOpen: false, utc) &&
                a.Currencies[0] == int.MaxValue - 10 && b.Currencies[0] == 30 && !host.Database.Sidecars.ContainsKey(key),
                "Pending refund is credited once when the wallet has room");
            Assert(!host.Economy.RecoverDiceEscrows(refundOpen: false, utc), "No refund left to retry");
        }
    }
}
