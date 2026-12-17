using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestInvalidStagedCheckpoint(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "invalid-staged-checkpoint");
        var cfg = new ServerConfig
        {
            WorldId = "invalid-staged-checkpoint", UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, CheckpointKeepGenerations = 0,
        };
        using var host = new WorldServerHost(world, new NullTransport(), cfg);
        var payer = host.Database.GetOrCreatePlayer(Guid.NewGuid(), "Payer", "");
        var recipient = host.Database.GetOrCreatePlayer(Guid.NewGuid(), "Recipient", "");
        payer.Currencies[0] = 100;
        recipient.IsOnline = true;
        host.Economy.TransferWallet(payer.PlayerId, recipient.PlayerId, Guid.NewGuid(), 0, 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        host.HouseDoorStatesInternal[42] = true;
        host.WriteEmbeddedCheckpoint();
        host.WriteEmbeddedCheckpoint();
        var lastGood = host.WriteEmbeddedCheckpoint();
        Assert(lastGood.LastOperationId > 0, "test must retain positive checkpoints");
        string pointer = Path.Combine(world, "current.manifest");
        byte[] before = File.ReadAllBytes(pointer);
        byte[] previous = File.ReadAllBytes(Path.Combine(world, "previous.manifest"));
        host.HouseDoorStatesInternal[42] = false;
        host.Checkpoints.BeforeStagedVerificationForTest = generation =>
            File.WriteAllBytes(Path.Combine(generation, "profiles.bin"), new byte[] { 0 });
        bool failed = false;
        try { host.WriteEmbeddedCheckpoint(); }
        catch (IOException) { failed = true; }
        Assert(failed && before.SequenceEqual(File.ReadAllBytes(pointer)) &&
               previous.SequenceEqual(File.ReadAllBytes(Path.Combine(world, "previous.manifest"))),
            "an ordinary corrupted staging generation must not change either live pointer");

        host.Checkpoints.BeforeStagedVerificationForTest = null;
        var good = host.WriteEmbeddedCheckpoint();
        Assert(good.Generation > lastGood.Generation &&
               CheckpointWriter.TryLoadLatestValidReadOnly(world, out var saved, out _, out var manifest) &&
               manifest.Generation == good.Generation && saved.Sidecars.ContainsKey("world_ephemeral"),
            "retry must publish a new verified generation without reusing the corrupt directory");
        host.Checkpoints.PruneOldGenerations(3, out ulong minRetained);
        Assert(minRetained == 0UL, "retention must not compact WAL past an unverifiable retained cut");
    }

    private static void TestManifestSwitchFaults(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "independent-manifest-fallback");
        var cfg = new ServerConfig { WorldId = "independent-manifest-fallback", UseRealStarterWorld = false, CrewMode = ServerConfig.CrewModeSoloTeams };
        using var host = new WorldServerHost(world, new NullTransport(), cfg);
        var payer = host.Database.GetOrCreatePlayer(Guid.NewGuid(), "Payer", "");
        var recipient = host.Database.GetOrCreatePlayer(Guid.NewGuid(), "Recipient", "");
        payer.Currencies[0] = 100;
        recipient.IsOnline = true;
        host.Economy.TransferWallet(payer.PlayerId, recipient.PlayerId, Guid.NewGuid(), 0, 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        host.WriteEmbeddedCheckpoint();
        host.WriteEmbeddedCheckpoint();
        var primary = host.WriteEmbeddedCheckpoint();
        string current = Path.Combine(world, "current.manifest");
        string previous = Path.Combine(world, "previous.manifest");
        byte[] currentBefore = File.ReadAllBytes(current);
        byte[] previousBefore = File.ReadAllBytes(previous);
        Assert(!currentBefore.SequenceEqual(previousBefore), "fixture must have independent generations");

        host.Checkpoints.BeforeCurrentManifestPublishForTest = () => throw new IOException("injected primary publication failure");
        bool primaryFailed = false;
        try { host.WriteEmbeddedCheckpoint(); }
        catch (IOException) { primaryFailed = true; }
        Assert(primaryFailed && currentBefore.SequenceEqual(File.ReadAllBytes(current)) &&
               previousBefore.SequenceEqual(File.ReadAllBytes(previous)),
            "failure at the primary switch must leave both independent recovery pointers untouched");

        host.Checkpoints.BeforeCurrentManifestPublishForTest = null;
        host.Checkpoints.BeforePreviousManifestPublishForTest = () => throw new IOException("injected previous publication failure");
        var installed = host.WriteEmbeddedCheckpoint();
        Assert(installed.Generation > primary.Generation &&
               previousBefore.SequenceEqual(File.ReadAllBytes(previous)) &&
               currentBefore.SequenceEqual(File.ReadAllBytes(current + ".bak")),
            "a failed fallback rotation must preserve the older pointer and the former primary above it");

        byte[] template = File.ReadAllBytes(Path.Combine(world, "template.save"));
        File.WriteAllBytes(Path.Combine(world, "template.save"), new byte[] { 0 });
        try
        {
            host.Checkpoints.PruneOldGenerations(3, out ulong minRetained);
            Assert(minRetained == 0UL, "template pin mismatch must block WAL compaction");
        }
        finally
        {
            File.WriteAllBytes(Path.Combine(world, "template.save"), template);
        }
    }

    private static void TestExactCheckpointReceipts(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "exact-checkpoint-receipts");
        var cfg = new ServerConfig { WorldId = "exact-checkpoint-receipts", UseRealStarterWorld = false, CrewMode = ServerConfig.CrewModeSoloTeams };
        Guid actor = Guid.NewGuid(), partner = Guid.NewGuid();
        long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var original = new OperationReceiptMsg[4];
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            host.Database.GetOrCreatePlayer(actor, "Payer", "").Currencies[0] = 100;
            var receiver = host.Database.GetOrCreatePlayer(partner, "Recipient", "");
            receiver.Currencies[0] = 20;
            receiver.IsOnline = true;
            host.WriteEmbeddedCheckpoint();
            for (int i = 0; i < original.Length; i++)
            {
                original[i] = host.Economy.TransferWallet(actor, partner, Guid.NewGuid(), 0, i + 1, utc);
                Assert(original[i].Status == (byte)OperationReceiptStatus.Applied, "wallet receipt applied");
                if (i == 1) host.WriteEmbeddedCheckpoint();
            }
            host.SimulateCrashDispose();
        }

        using var reloaded = new WorldServerHost(world, new NullTransport(), cfg);
        Assert(reloaded.ReplayedWalRecords == 2, "replay only the two operations after the checkpoint cut");
        foreach (var expected in original)
        {
            Assert(reloaded.WalTx.TryGetCachedReceipt(actor, expected.ClientRequestGuid, utc, out var actual) &&
                   actual.Status == (byte)OperationReceiptStatus.DuplicateCached &&
                   actual.OperationId == expected.OperationId && actual.DomainRevision == expected.DomainRevision &&
                   actual.ResultPayload.SequenceEqual(expected.ResultPayload),
                "restart must preserve the operation payload and revision that were sent before the crash");
        }
    }
}
