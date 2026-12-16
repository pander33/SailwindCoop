using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestDiceWalletDestinationsAndVanillaExport(string tempRoot)
    {
        const string escrow = "dice_escrow";
        string world = Path.Combine(tempRoot, "dice-wallet-destinations");
        var cfg = new ServerConfig { WorldId = "dice-destinations", UseRealStarterWorld = false };
        Guid first = Guid.NewGuid(), second = Guid.NewGuid(), crewId = Guid.NewGuid();
        Guid[] players = { first, second };
        long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        CrewRecord SeedWallets(WorldServerHost host, int firstCoins, int secondCoins, bool sharedTreasury)
        {
            var a = host.Database.GetOrCreatePlayer(first, "Skipper A", "");
            var b = host.Database.GetOrCreatePlayer(second, "Skipper B", "");
            a.Currencies[0] = firstCoins;
            b.Currencies[0] = secondCoins;
            a.CrewId = b.CrewId = crewId;
            var crew = new CrewRecord { CrewId = crewId, LeaderPlayerId = first, IsExplicitTeam = true,
                UseSharedTreasury = sharedTreasury };
            crew.MemberPlayerIds.AddRange(players);
            crew.Treasury[0] = 100;
            host.Database.Crews[crewId] = crew;
            host.ExecuteAdminCommand("save");
            return crew;
        }

        void AssertExportRefused(WorldServerHost host, bool stopping)
        {
            bool refused = false;
            try { host.CaptureVanillaExportSnapshot(stopping); }
            catch (InvalidOperationException ex) { refused = ex.Message.Contains("Dice") || ex.Message.Contains("dice"); }
            Assert(refused, "Vanilla export must clearly refuse unresolved dice funds");
        }

        void Seat(WorldServerHost host, uint sessionId, Guid playerId)
        {
            host.Sessions.ById[sessionId] = new WorldClientSession
            {
                SessionId = sessionId, PlayerId = playerId, NetId = sessionId, Stage = PeerJoinStage.Playing
            };
        }

        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            SeedWallets(host, int.MaxValue, 100, sharedTreasury: false);
            var id = Guid.NewGuid();
            Assert(host.Economy.TryFundDiceEscrow(id, 0, 20, players, utc), "Fund personal stakes");
            ulong op = host.Database.LastOperationId;
            AssertExportRefused(host, false);
            Assert(host.Database.LastOperationId == op && host.Database.Players[first].Currencies[0] == int.MaxValue - 20,
                "Manual vanilla export must not refund or rewrite an active game");
            Assert(host.Economy.SetCrewSharedTreasury(first, crewId, true, false, utc, out _),
                "Enable shared treasury after funding from personal wallets");
            Assert(host.Economy.WithdrawFromTreasury(first, 0, 15, utc, out _, out _), "Make reserve too full for refund");
            host.Economy.CloseDiceEscrow(id, null, utc);
            Assert(host.Database.Players[first].PersonalReserve[0] == int.MaxValue - 5 &&
                host.Database.Players[first].Currencies[0] == 0 &&
                host.Database.Players[second].PersonalReserve[0] == 100 &&
                host.Database.Sidecars.ContainsKey(escrow), "Only refund that fits; first stays pending in escrow");
            AssertExportRefused(host, true);
            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var checkpoint, out _, out _) &&
                checkpoint.Sidecars.ContainsKey(escrow), "Shutdown export refusal must keep a precise hosted checkpoint");
        }

        var transport = new CapturingTransport();
        using (var host = new WorldServerHost(world, transport, cfg))
        {
            Seat(host, 101, first);
            Seat(host, 102, second);
            Assert(host.Economy.DepositReserveToTreasury(first, 0, 15, utc, out _, out _),
                "Make room in the personal reserve through the ordinary ledger");
            host.Tick(500);
            Assert(host.Database.Players[first].PersonalReserve[0] == int.MaxValue &&
                !host.Database.Sidecars.ContainsKey(escrow), "Deferred refund credited to the exact reserve");
            Assert(transport.Sent.Any(p => p.SessionId == 101 && p.Msg is CrewRosterStateMsg roster &&
                roster.PersonalReserve[0] == int.MaxValue), "Send private reserve refresh to its owner");
            Assert(!transport.Sent.Any(p => p.SessionId != 101 && p.Msg is CrewRosterStateMsg roster &&
                roster.PersonalReserve[0] == int.MaxValue), "Do not send one player's reserve in another viewer's roster");
            // Ensure the exact reserve field replays from the journal, rather than a new checkpoint.
            host.SimulateCrashDispose();
        }
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(host.Database.Players[first].PersonalReserve[0] == int.MaxValue &&
                host.Database.Players[first].Currencies[0] == 0 && !host.Database.Sidecars.ContainsKey(escrow),
                "New WAL tag replays the physical reserve with no duplicate credit");
            host.SimulateCrashDispose();
        }

        string treasuryWorld = Path.Combine(tempRoot, "dice-treasury-notice");
        var treasuryTransport = new CapturingTransport();
        using (var host = new WorldServerHost(treasuryWorld, treasuryTransport, cfg))
        {
            CrewRecord original = SeedWallets(host, 0, 0, sharedTreasury: true);
            Seat(host, 201, first);
            Seat(host, 202, second);
            Guid id = Guid.NewGuid();
            Assert(host.Economy.TryFundDiceEscrow(id, 0, 10, players, utc) && original.Treasury[0] == 80, "Fund shared pot");
            host.Tick(500);
            Assert(host.Economy.LeaveCrewToSolo(first, first, true, utc, out _), "First seat leaves the funding crew");
            treasuryTransport.Sent.Clear();
            host.Economy.CloseDiceEscrow(id, new[] { first }, utc);
            host.Tick(1500);
            Assert(original.Treasury[0] == 100 && treasuryTransport.Sent.Any(p =>
                p.SessionId == 202 && p.Msg is WalletStateMsg w && w.Currency[0] == 100),
                "After a winner moves, credit the exact original treasury and publish to its remaining members");
        }

        string legacyWorld = Path.Combine(tempRoot, "dice-legacy-wal");
        using (var host = new WorldServerHost(legacyWorld, new NullTransport(), cfg))
        {
            SeedWallets(host, 0, 0, sharedTreasury: true);
            using var storage = new MemoryStream();
            using (var writer = new BinaryWriter(storage, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                writer.Write((byte)13); // Old dice escrow wallet facts use a Boolean target.
                writer.Write(8);
                writer.Write(0x44455331u);
                writer.Write(0);
                writer.Write((byte)0);
                writer.Write((byte)1);
                writer.Write(first.ToByteArray());
                writer.Write(false);
                writer.Write(17);
            }
            host.Wal.Append(new WalRecord { OperationId = host.Database.LastOperationId + 1,
                OpKind = (ushort)WalOpKind.DiceEscrow, PlayerId = Guid.Empty,
                ClientRequestGuid = Guid.NewGuid(), UtcMs = utc, Facts = storage.ToArray() });
            host.SimulateCrashDispose();
        }
        using (var host = new WorldServerHost(legacyWorld, new NullTransport(), cfg))
        {
            Assert(host.Database.Players[first].Currencies[0] == 17 &&
                host.Database.Players[first].PersonalReserve[0] == 0, "Old tag 13 remains physical-wallet replay");
            host.SimulateCrashDispose();
        }

        string exportWorld = Path.Combine(tempRoot, "dice-drain-export");
        using (var host = new WorldServerHost(exportWorld, new NullTransport(), cfg))
        {
            SeedWallets(host, 50, 70, sharedTreasury: false);
            long pristine = host.Economy.ReadDiceSaveRevision(out bool unsettled);
            Assert(EconomyEngine.CanWriteNativeDiceSnapshot(pristine, pristine, unsettled),
                "A pristine hosted wallet may use the native save path");
            Assert(host.Economy.TryFundDiceEscrow(Guid.NewGuid(), 0, 10, players, utc), "Fund open game");
            long active = host.Economy.ReadDiceSaveRevision(out unsettled);
            Assert(unsettled && !EconomyEngine.CanWriteNativeDiceSnapshot(pristine, active, unsettled),
                "A round starting after the prefix invalidates native save permission");
            WorldDatabase snapshot = host.CaptureVanillaExportSnapshot(shuttingDown: true);
            long settled = host.Economy.ReadDiceSaveRevision(out unsettled);
            Assert(!unsettled && settled != active && !EconomyEngine.CanWriteNativeDiceSnapshot(active, settled, unsettled) &&
                !EconomyEngine.CanWriteNativeDiceSnapshot(settled, settled, unsettled),
                "A settlement during OR before a save requires the authoritative wallet; empty escrow alone is insufficient");
            Assert(snapshot.Players[first].Currencies[0] == 50 && snapshot.Players[second].Currencies[0] == 70 &&
                !snapshot.Sidecars.ContainsKey(escrow) && host.IsDraining,
                "Shutdown snapshot includes refunds even with no connected seats");
        }
    }
}
