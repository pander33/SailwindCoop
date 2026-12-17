using System;
using System.IO;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestWalWriteFaultFence(string tempRoot)
    {
        foreach (bool failAfterApplyBegins in new[] { false, true })
        {
            string key = failAfterApplyBegins ? "wal-live-apply-fault" : "wal-live-flush-fault";
            string world = Path.Combine(tempRoot, key);
            var cfg = new ServerConfig { WorldId = key, UseRealStarterWorld = false, CrewMode = ServerConfig.CrewModeSoloTeams };
            Guid payerId = Guid.NewGuid(), recipientId = Guid.NewGuid(), request = Guid.NewGuid();
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long oldGeneration;
            ulong committedOperation;
            using (var host = new WorldServerHost(world, new NullTransport(), cfg))
            {
                var payer = host.Database.GetOrCreatePlayer(payerId, "Payer", "");
                var recipient = host.Database.GetOrCreatePlayer(recipientId, "Recipient", "");
                payer.Currencies[0] = 100;
                recipient.Currencies[0] = 20;
                recipient.IsOnline = true;
                var baseline = host.WriteEmbeddedCheckpoint();
                oldGeneration = baseline.Generation;
                committedOperation = baseline.LastOperationId + 1;

                if (!failAfterApplyBegins)
                {
                    host.Wal.AfterFrameFlushForTest = () => throw new IOException("injected ambiguous flush");
                    ExpectWalFence(() => host.Economy.TransferWallet(payerId, recipientId, request, 0, 10, nowMs));
                    Assert(host.Wal.RecoveryFailure == WalRecoveryFailure.AppendUncertain && payer.Currencies[0] == 100,
                        "an ambiguous append must not apply the transition live");
                }
                else
                {
                    using var bytes = new MemoryStream();
                    using var facts = new BinaryWriter(bytes);
                    facts.Write((byte)1); // existing WalletTransfer WAL format
                    facts.Write(payerId.ToByteArray());
                    facts.Write(recipientId.ToByteArray());
                    facts.Write(0);
                    facts.Write(10);
                    facts.Flush();
                    ExpectWalFence(() => host.WalTx.CommitExternalTransaction(WalOpKind.WalletTransfer, payerId, request,
                        nowMs, bytes.ToArray(), Array.Empty<byte>(), _ =>
                        {
                            payer.Currencies[0] -= 10;
                            throw new InvalidOperationException("injected partial live apply");
                        }));
                    Assert(host.Wal.RecoveryFailure == WalRecoveryFailure.ApplyFailed && payer.Currencies[0] == 90 &&
                           recipient.Currencies[0] == 20,
                        "the partially applied live DB must be fenced rather than saved");
                }

                Assert(host.RequiresStorageRecovery && host.IsDraining && host.Database.LastOperationId == baseline.LastOperationId,
                    "live world must stop before producing an applied receipt");
                Assert(!host.WalTx.TryGetCachedReceipt(payerId, request, nowMs, out _),
                    "no applied receipt may be published on the faulted host");
                ExpectWalFence(() => host.Economy.TransferWallet(payerId, recipientId, Guid.NewGuid(), 0, 1, nowMs));
                ExpectWalFence(() => host.WriteEmbeddedCheckpoint());
                Assert(host.ExecuteAdminCommand("save").Contains("recovery required") &&
                       !host.TryFinalizeShutdown(out string error) && error.Contains("requires recovery"),
                    "admin and final shutdown must not publish the faulted state");
            }

            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var saved, out _, out var manifest) &&
                   manifest.Generation == oldGeneration && saved.Players[payerId].Currencies[0] == 100,
                "faulted host must leave the pre-operation checkpoint intact");

            using var resumed = new WorldServerHost(world, new NullTransport(), cfg);
            Assert(resumed.Database.LastOperationId == committedOperation &&
                   resumed.Database.Players[payerId].Currencies[0] == 90 &&
                   resumed.Database.Players[recipientId].Currencies[0] == 30,
                "restart must apply the original durable frame in full and exactly once");
            var duplicate = resumed.Economy.TransferWallet(payerId, recipientId, request, 0, 10, nowMs);
            Assert(duplicate.Status == (byte)OperationReceiptStatus.DuplicateCached &&
                   duplicate.OperationId == committedOperation && resumed.Database.Players[payerId].Currencies[0] == 90,
                "the retry after restart must return the original receipt");
        }
    }

    private static void ExpectWalFence(Action action)
    {
        try { action(); }
        catch (WalRecoveryRequiredException) { return; }
        throw new Exception("expected a WAL recovery fence");
    }

    private static void TestRequiredWalFacts(string tempRoot)
    {
        (ushort Kind, byte[] Facts)[] unsupported =
        {
            ((ushort)WalOpKind.WalletTransfer, new byte[] { 255 }),
            ((ushort)WalOpKind.WalletTransfer, Array.Empty<byte>()),
            ((ushort)WalOpKind.CrewMutation, new byte[] { 11, 255 }),
            ((ushort)WalOpKind.None, new byte[] { 1 }),
        };
        for (int i = 0; i < unsupported.Length; i++)
        {
            string key = "unknown-wal-facts-" + i;
            string world = Path.Combine(tempRoot, key);
            var cfg = new ServerConfig { WorldId = key, UseRealStarterWorld = false };
            long oldGeneration;
            using (var fixture = new WorldServerHost(world, new NullTransport(), cfg))
            {
                oldGeneration = fixture.WriteEmbeddedCheckpoint().Generation;
                fixture.Wal.Append(new WalRecord
                {
                    OpKind = unsupported[i].Kind,
                    Facts = unsupported[i].Facts,
                });
                fixture.SimulateCrashDispose();
            }
            string journal = Directory.GetFiles(Path.Combine(world, "operations"), "*.journal")[0];
            byte[] expected = File.ReadAllBytes(journal);
            bool rejected = false;
            try
            {
                using var shouldNotBoot = new WorldServerHost(world, new NullTransport(), cfg);
            }
            catch (InvalidDataException) { rejected = true; }

            Assert(rejected, "required unknown facts must stop normal startup, not advance the replay watermark");
            Assert(Convert.ToHexString(File.ReadAllBytes(journal)) == Convert.ToHexString(expected) &&
                   CheckpointWriter.TryLoadLatestValidReadOnly(world, out _, out _, out var manifest) &&
                   manifest.Generation == oldGeneration, "replay refusal must preserve the WAL and recovery pointer");
        }
    }
}
