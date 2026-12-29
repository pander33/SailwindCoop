using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static int RunDiceStorageOnly()
    {
        string root = Path.Combine(Path.GetTempPath(), "dice-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(root);
        try
        {
            RunDiceMatchStorageTests(root);
            RunDiceMatchTests(root);
            RunDiceOldReaderTests(root);
            Console.WriteLine("Dice match storage: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        finally { Directory.Delete(root, true); }
    }

    private static void RunDiceMatchStorageTests(string root)
    {
        Test("Storage features above 16 bits keep every older marker, manifest and mask byte-exact", TestWideFeatureCodec);
        if (StoppedWorldPackProof.SupportsActivationVolume(root))
            Test("Storage: complete optional markers survive physical reads, ZIP and stopped World Pack copy", () => TestCombinedDurableMarkers(root));
        Test("Dice storage promotion recovers at each boundary and never drops another promotion", () => TestDiceLayoutPromotion(root));
        Test("Dice journal without its marker, and unknown feature masks, fail closed", () => TestDiceLayoutRefusals(root));
        Test("Official backup and restore accept an interrupted promotion", () => TestInterruptedPromotionBackup(root));
        Test("ZIP validates the Dice cut before publication while retaining legitimate unsettled stakes", () => TestDiceZipCut(root));
    }

    private const DurableWorldFeatures DicePlayable = DedicatedWorldProfile.RequiredFeatures | DurableWorldFeatures.DiceMatchesV1;
    private const DurableWorldFeatures ModPlayable = DedicatedWorldProfile.RequiredFeatures | DurableWorldFeatures.ModWorldOperationsV1;

    private static void TestWideFeatureCodec()
    {
        const string playable = "WST8\nHAND-TRANSFERS-1\nNATIVE-CONSUMPTION-1\nNATIVE-WATER-1\nPUBLIC-DECK-CHARTS-1\n" +
            "SCOPED-AUTHORITY-1\nCOMPLETE-NATIVE-CONSUMPTION-1\nSTRANGE-MUSHROOM-DELIVERY-1\n";
        string Text(DurableWorldFeatures f) => Encoding.ASCII.GetString(DurableWorldLayout.Encode(f));
        Assert(Text(DedicatedWorldProfile.RequiredFeatures) == playable &&
            Text(ModPlayable) == playable + "MOD-WORLD-OPERATIONS-1\n" && (uint)ModPlayable == 35824u,
            "existing markers and numbers must not change");
        Assert((ulong)DurableWorldFeatures.DiceMatchesV1 == 65536UL, "the new feature must not reuse a 16-bit value");
        foreach (var f in new[] { DicePlayable, DicePlayable | ModPlayable })
        {
            byte[] bytes = DurableWorldLayout.Encode(f);
            Assert(bytes.Length <= 256 && DurableWorldLayout.Decode(bytes) == f && DedicatedWorldProfile.IsPlayableLayout(f),
                "wide mask round trip: " + f);
            var m = GenerationManifest.FromJson(new GenerationManifest { WorldId = "w", RequiredDurableFeatures = f }.ToJson());
            Assert(m.RequiredDurableFeatures == f, "manifest must keep the wide mask");
        }
        Assert(GenerationManifest.FromJson(new GenerationManifest { RequiredDurableFeatures = ModPlayable }.ToJson())
            .RequiredDurableFeatures == ModPlayable, "old manifest mask");
        AssertLayoutRefused(() => DurableWorldLayout.Encode(DurableWorldFeatures.DiceMatchesV1 |
            DurableWorldFeatures.ScopedAuthorityV1 | DurableWorldFeatures.AtomicIntentV1));
        AssertLayoutRefused(() => DurableWorldLayout.Decode(Encoding.ASCII.GetBytes(Text(DicePlayable) + "FUTURE-FORMAT-1\n")));
        AssertLayoutRefused(() => DurableWorldLayout.Decode(Encoding.ASCII.GetBytes(Text(DicePlayable).TrimEnd('\n'))));
        AssertLayoutRefused(() => DurableWorldLayout.Decode(Encoding.ASCII.GetBytes(
            playable + "DICE-MATCHES-1\nMOD-WORLD-OPERATIONS-1\n")));

        var plain = DedicatedWorldProfile.RequiredFeatures;
        var both = DicePlayable | ModPlayable;
        Assert(DurableWorldLayout.MarkerCovers(DicePlayable, plain) && DurableWorldLayout.MarkerCovers(both, plain) &&
            DurableWorldLayout.MarkerCovers(both, DicePlayable) && DurableWorldLayout.MarkerCovers(both, ModPlayable) &&
            DurableWorldLayout.MarkerCovers(both, both), "a marker may lead by either optional promotion");
        Assert(!DurableWorldLayout.MarkerCovers(plain, DicePlayable) && !DurableWorldLayout.MarkerCovers(ModPlayable, DicePlayable) &&
            !DurableWorldLayout.MarkerCovers(plain | DurableWorldFeatures.RescueV1, plain),
            "a marker must never trail a checkpoint or lead by a feature that cannot be promoted");
    }

    private static string NewPlayableWorld(string root, string name)
    {
        string world = Path.Combine(root, name);
        Directory.CreateDirectory(world);
        using var host = M5OrdinaryStartup(world).Open(new NullTransport());
        host.ExecuteAdminCommand("save");
        Assert(host.Database.RequiredDurableFeatures == DedicatedWorldProfile.RequiredFeatures, "a new world must stay in the current format");
        host.SimulateCrashDispose();
        return world;
    }

    private static DurableWorldFeatures DiskMarker(string world) =>
        DurableWorldLayout.Decode(CheckpointWriter.ReadVerifiedDurableCommandMarker(world));

    private static void TestDiceLayoutPromotion(string root)
    {
        var plain = DedicatedWorldProfile.RequiredFeatures;
        foreach (bool diceFirst in new[] { true, false })
        {
            string world = NewPlayableWorld(root, "promote-" + (diceFirst ? "d" : "m"));
            var first = diceFirst ? DurableWorldFeatures.DiceMatchesV1 : DurableWorldFeatures.ModWorldOperationsV1;
            var second = diceFirst ? DurableWorldFeatures.ModWorldOperationsV1 : DurableWorldFeatures.DiceMatchesV1;
            // A torn staging file is what a process death before the rename leaves behind.
            File.WriteAllText(Path.Combine(world, CheckpointWriter.DurableCommandArchiveMarker + ".interrupted.tmp"), "WST8\nDICE");
            using (var host = M5OrdinaryStartup(world).Open(new NullTransport()))
            {
                Assert(DiskMarker(world) == plain, "a torn staging file is not a promotion");
                host.Checkpoints.FenceOptionalFeature(host.Database, first);
                Assert(DiskMarker(world) == (plain | first), "marker first");
                host.SimulateCrashDispose(); // before the first append
            }
            using (var host = M5OrdinaryStartup(world).Open(new NullTransport()))
            {
                Assert(host.Database.RequiredDurableFeatures == plain, "the unused promotion is not guessed from the marker");
                host.ExecuteAdminCommand("save"); // an older cut may still be published behind the leading marker
                host.Checkpoints.FenceOptionalFeature(host.Database, second);
                Assert(DiskMarker(world) == (plain | first | second), "the second promotion must keep the interrupted first one");
                host.SimulateCrashDispose();
            }
            using (var host = M5OrdinaryStartup(world).Open(new NullTransport()))
            {
                host.Checkpoints.FenceOptionalFeature(host.Database, first);
                host.Checkpoints.FenceOptionalFeature(host.Database, second);
                host.Checkpoints.FenceOptionalFeature(host.Database, second);
                Assert(host.Database.RequiredDurableFeatures == (plain | first | second), "retry completes both");
                host.ExecuteAdminCommand("save");
                host.SimulateCrashDispose();
            }
            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var saved, out _, out var manifest) &&
                manifest.RequiredDurableFeatures == (plain | first | second) && saved.RequiredDurableFeatures == manifest.RequiredDurableFeatures,
                "the checkpoint carries both wide features");
        }
    }

    private static void TestDiceLayoutRefusals(string root)
    {
        // The feature appears only in WAL: neither startup nor an offline reader may skip the record.
        string world = NewPlayableWorld(root, "wal-only");
        CheckpointWriter.TryLoadLatestValidReadOnly(world, out _, out _, out var manifest);
        using (var raw = new WalJournal(world))
        {
            raw.OpenAndScan(manifest.LastOperationId, out _);
            raw.BindDurableCommandGate(() => true, () => DicePlayable);
            raw.Append(new WalRecord { OpKind = (ushort)WalOpKind.DiceMatchV1, ClientRequestGuid = Guid.NewGuid(),
                UtcMs = 1, Facts = new byte[] { 1, 1 } });
        }
        var before = M4FileSnapshot(Path.Combine(world, "operations"));
        AssertLayoutRefused(() => { using var h = M5OrdinaryStartup(world).Open(new NullTransport()); });
        AssertLayoutRefused(() => WalJournal.ScanReadOnly(world, 0, out _));
        AssertLayoutRefused(() => WalJournal.ScanReadOnlyForTransfer(world, manifest.LastOperationId));
        Assert(M4SameFiles(Path.Combine(world, "operations"), before), "refusal must not repair or trim the journal");

        // A writer cannot append this kind to an ordinary world at all.
        string ordinary = NewPlayableWorld(root, "gate");
        using (var host = M5OrdinaryStartup(ordinary).Open(new NullTransport()))
        {
            bool refused = false;
            try
            {
                host.Wal.Append(new WalRecord { OpKind = (ushort)WalOpKind.DiceMatchV1, UtcMs = 1, Facts = new byte[] { 1 } });
            }
            catch (InvalidOperationException) { refused = true; }
            Assert(refused && !host.RequiresStorageRecovery, "an unfenced append is refused before touching the journal");
            host.SimulateCrashDispose();
        }

        // A pointer from a newer format must not be mistaken for a damaged one and silently replaced by an older cut.
        string pointer = Path.Combine(ordinary, "current.manifest");
        var future = GenerationManifest.FromJson(File.ReadAllText(pointer));
        File.Copy(pointer, Path.Combine(ordinary, "previous.manifest"), true);
        future.RequiredDurableFeatures |= (DurableWorldFeatures)(1u << 30);
        File.WriteAllText(pointer, future.ToJson());
        var files = M4FileSnapshot(Path.Combine(ordinary, "generations"));
        AssertLayoutRefused(() => { using var h = M5OrdinaryStartup(ordinary).Open(new NullTransport()); });
        Assert(M4SameFiles(Path.Combine(ordinary, "generations"), files), "a future pointer leaves every generation untouched");
    }

    private static void TestDiceZipCut(string root)
    {
        foreach (string shape in new[] { "released", "marker-only", "open", "partial", "missing-ledger", "missing-history", "missing-both" })
        {
            string source = NewPlayableWorld(root, "dice-zip-" + shape), target = Path.Combine(root, "restored-" + shape), zip;
            Guid match = Guid.NewGuid(), escrow = Guid.NewGuid();
            Guid[] players;
            string sourceCut;
            ulong through;
            using (var host = OpenDiceWorld(source, writer: shape != "released"))
            {
                players = SeedDicePlayers(host);
                if (shape == "marker-only") host.Checkpoints.FenceDiceMatches(host.Database);
                else
                {
                    Assert(host.Economy.TryFundDiceMatch(match, escrow, 1, 0, 10, players, DiceUtc), "fixture takes its stakes");
                    if (shape == "partial")
                    {
                        Assert(host.Economy.ApplyBalanceAdjustment(players[0], Guid.NewGuid(), 0, int.MaxValue - 90, DiceUtc).Status ==
                            (byte)SailwindCoop.Net.OperationReceiptStatus.Applied, "fill destination");
                        Assert(host.Economy.FinishDiceMatch(DiceResult(match, escrow, players, 10), DiceUtc).Status == DiceMatchStatus.Recorded,
                            "store the decision even when the wallet cannot fit its payout");
                    }
                    if (shape == "missing-ledger" || shape == "missing-both") host.Database.Sidecars.Remove(DiceMatchStore.LedgerKey);
                    if (shape == "missing-history" || shape == "missing-both") host.Database.Sidecars.Remove(DiceMatchStore.HistoryKey);
                }
                sourceCut = DiceCut(host.Database);
                through = host.Database.LastOperationId;
                string error = null;
                using (var service = new SailwindCoop.Server.WorldBackupService(host, _ => { }, msg => error = msg)) service.Request();
                Assert(error == null, "content and manifest are written by the official backup service: " + error);
                zip = Directory.GetFiles(Path.Combine(source, "backups"), "*.zip").Single();
                host.SimulateCrashDispose();
            }
            var sourceFiles = M4FileSnapshot(source);
            if (shape.StartsWith("missing-", StringComparison.Ordinal))
            {
                AssertLayoutRefused(() => SailwindCoop.Server.WorldBackupRestoreCli.Restore(zip, target));
                Assert(!Directory.Exists(target) && M4SameFiles(source, sourceFiles),
                    shape + ": semantic rejection precedes publication and leaves the source untouched");
                continue;
            }
            SailwindCoop.Server.WorldBackupRestoreCli.Restore(zip, target);
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(target, out var restored, out _, out _) &&
                DiceCut(restored) == sourceCut && restored.LastOperationId == through &&
                !Directory.Exists(Path.Combine(target, "operations")) && M4SameFiles(source, sourceFiles),
                shape + ": restore preserves the exact cut without creating a journal, replaying or refunding");
            if (shape == "marker-only")
                Assert(DiceMatchStore.IsEnabled(restored) && !restored.Sidecars.ContainsKey(DiceMatchStore.LedgerKey) &&
                    !restored.Sidecars.ContainsKey(DiceMatchStore.HistoryKey), "an empty fenced checkpoint does not need synthetic history");
            if (shape == "open" || shape == "released")
            {
                // In contrast, the stopped World Pack reader must not export these exact, restorable stakes.
                AssertLayoutRefused(() => PortableWorldTransfer.ReadSnapshot(source, new ServerConfig { WorldId = restored.WorldId }));
                for (int boot = 0; boot < 2; boot++)
                {
                    using var h = OpenDiceWorld(target, writer: false);
                    Assert(players.All(p => DiceCoins(h, p) == 100) && !h.Economy.HasUnsettledDiceEscrow() &&
                        h.Economy.GetDiceHistory().Count == 0, "ordinary startup, not ZIP, refunds the open stakes once");
                    if (shape == "open")
                        Assert(h.Economy.TryGetDiceMatch(match, out var decision) && decision.Outcome == DiceMatchOutcome.Cancelled,
                            "new-format refund is a single cancelled decision");
                    h.SimulateCrashDispose();
                }
            }
            if (shape == "partial")
            {
                using var h = OpenDiceWorld(target, writer: false);
                Assert(h.Economy.DiceObligation(0) == 20 && h.Economy.GetDiceHistory().Single().MatchId == match &&
                    DiceCoins(h, players[0]) == int.MaxValue, "the terminal decision and its unpaid share both survive");
                Assert(h.Economy.ApplyBalanceAdjustment(players[0], Guid.NewGuid(), 0, -30, DiceUtc).Status ==
                    (byte)SailwindCoop.Net.OperationReceiptStatus.Applied, "make room for the original share");
                Assert(h.Economy.RecoverDiceEscrows(false, DiceUtc) && !h.Economy.RecoverDiceEscrows(false, DiceUtc) &&
                    DiceCoins(h, players[0]) == int.MaxValue - 10 && h.Economy.GetDiceHistory().Count == 1, "settle exactly once");
                h.SimulateCrashDispose();
            }
        }
    }

    private static void TestInterruptedPromotionBackup(string root)
    {
        string world = NewPlayableWorld(root, "lead-backup");
        using (var host = M5OrdinaryStartup(world).Open(new NullTransport()))
        {
            host.Checkpoints.FenceOptionalFeature(host.Database, DurableWorldFeatures.DiceMatchesV1);
            host.SimulateCrashDispose();
        }
        string restored = Path.Combine(root, "lead-restored"), zip;
        using (var host = M5OrdinaryStartup(world).Open(new NullTransport()))
        {
            string error = null;
            using (var backups = new SailwindCoop.Server.WorldBackupService(host, _ => { }, e => error = e)) backups.Request();
            Assert(error == null, "backup behind a leading marker: " + error);
            zip = Directory.GetFiles(Path.Combine(world, "backups"), "*.zip").Single();
            host.SimulateCrashDispose();
        }
        SailwindCoop.Server.WorldBackupRestoreCli.Restore(zip, restored);
        Assert(DiskMarker(restored) == DicePlayable &&
            CheckpointWriter.TryLoadCurrentValidReadOnly(restored, out var db, out _, out _) &&
            db.RequiredDurableFeatures == DedicatedWorldProfile.RequiredFeatures, "restore keeps the leading fence and the exact cut");
    }
}
