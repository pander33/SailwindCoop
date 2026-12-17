using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestWalletTransferAfterPolicy(string root)
    {
        var config = new ServerConfig { WorldId = "wallet-policy-cas", Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        string dir = Path.Combine(root, config.WorldId);
        using var host = new WorldServerHost(dir, tx, config);
        var giver = IdentityCrypto.GenerateIdentity();
        var taker = IdentityCrypto.GenerateIdentity();
        uint from = AuthenticateModClient(host, tx, 67, giver, "Giver", null, out bool giverRejected);
        uint to = AuthenticateModClient(host, tx, 68, taker, "Recipient", null, out bool takerRejected);
        Assert(from != 0 && to != 0 && !giverRejected && !takerRejected, "both clients entered the world");

        var source = host.Database.Players[giver.PlayerId];
        var target = host.Database.Players[taker.PlayerId];
        source.Currencies[0] = 100;
        target.Currencies[0] = 10;
        host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());

        void Send()
        {
            tx.Sent.Clear();
            SendModWireMsg(host, 67, new MoneyTransferMsg { FromNetId = to, ToNetId = to, Currency = 0, Amount = 75 });
        }
        bool Refused() => tx.Sent.Count(p => p.Msg is MoneyTransferMsg) == 1 &&
            tx.Sent.Any(p => p.SessionId == 67 && p.Msg is MoneyTransferMsg t && t.FromNetId == from && t.Returned);

        ulong before = host.Database.LastOperationId;
        using (host.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
        {
            if (ev.OpKind == (ushort)WalOpKind.WalletTransfer) host.EconomyService.AdjustWallet(giver.PlayerId, 0, -60);
        }))
        {
            Send();
            Assert(Refused() && source.Currencies[0] == 40 && target.Currencies[0] == 10 &&
                host.Database.LastOperationId == before + 1,
                "after a prior policy-hook expense there is no second WAL entry, new credit or success notice");
        }

        host.EconomyService.AdjustWallet(giver.PlayerId, 0, 60);
        before = host.Database.LastOperationId;
        using (host.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
        {
            if (ev.OpKind == (ushort)WalOpKind.WalletTransfer) target.IsOnline = false;
        }))
        {
            Send();
            Assert(Refused() && source.Currencies[0] == 100 && target.Currencies[0] == 10 &&
                host.Database.LastOperationId == before, "recipient no longer online when the policy callback returned");
        }
        target.IsOnline = true;
        var originalTreasury = target.CrewId;
        using (host.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
        {
            if (ev.OpKind != (ushort)WalOpKind.WalletTransfer) return;
            // Model a crew change visible during a reentrant callback.
            var crew = host.Database.Crews[source.CrewId];
            crew.MemberPlayerIds.Add(target.PlayerId);
            crew.UseSharedTreasury = true;
            target.CrewId = source.CrewId;
        }))
        {
            Send();
            Assert(Refused() && source.Currencies[0] == 100 && target.Currencies[0] == 10 &&
                host.Database.LastOperationId == before, "wallet/account identity changes even if balances stay unchanged");
        }
        var originalCrew = host.Database.Crews[source.CrewId];
        originalCrew.MemberPlayerIds.Remove(target.PlayerId);
        originalCrew.UseSharedTreasury = false;
        target.CrewId = originalTreasury;
        Send();
        Assert(!Refused() && source.Currencies[0] == 25 && target.Currencies[0] == 85 &&
            host.Database.LastOperationId == before + 1 &&
            tx.Sent.Count(p => p.SessionId == 68 && p.Msg is MoneyTransferMsg t && !t.Returned) == 1,
            "the successful retry debits and credits exactly once and only after the commit");
        WalJournal.ScanReadOnly(dir, before, out var tail);
        var frame = tail.Single();
        Assert(frame.OpKind == (ushort)WalOpKind.WalletTransfer &&
            frame.Facts.SequenceEqual(new byte[] { 1 }.Concat(giver.PlayerId.ToByteArray())
                .Concat(taker.PlayerId.ToByteArray()).Concat(BitConverter.GetBytes(0)).Concat(BitConverter.GetBytes(75))) &&
            frame.Receipt.SequenceEqual(BitConverter.GetBytes(25).Concat(BitConverter.GetBytes(85))),
            "the same legacy facts and resulting wallet bytes are persisted");
        ulong committed = host.Database.LastOperationId;
        host.SimulateCrashDispose();
        using var recovered = new WorldServerHost(dir, new ModApiSmokeTransport(), config);
        Assert(recovered.Database.LastOperationId == committed &&
            recovered.Database.Players[giver.PlayerId].Currencies[0] == 25 &&
            recovered.Database.Players[taker.PlayerId].Currencies[0] == 85, "WAL replay restores the committed effect exactly once");

        recovered.Database.Players[taker.PlayerId].IsOnline = true;
        Guid request = Guid.NewGuid();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bool reentered = false;
        OperationReceiptMsg inner = null;
        using var listener = recovered.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
        {
            if (ev.OpKind != (ushort)WalOpKind.WalletTransfer || reentered) return;
            reentered = true;
            inner = recovered.Economy.TransferWallet(giver.PlayerId, taker.PlayerId, request, 0, 5, now);
            ev.Verdict = PluginHookVerdict.Deny("late outer veto");
        });
        var outer = recovered.Economy.TransferWallet(giver.PlayerId, taker.PlayerId, request, 0, 5, now);
        Assert(inner?.Status == (byte)OperationReceiptStatus.Applied &&
            outer.Status == (byte)OperationReceiptStatus.DuplicateCached && outer.OperationId == inner.OperationId &&
            recovered.Database.LastOperationId == committed + 1 &&
            recovered.Database.Players[giver.PlayerId].Currencies[0] == 20 &&
            recovered.Database.Players[taker.PlayerId].Currencies[0] == 90,
            "a late outer veto cannot hide an already committed receipt from the same internal request");
    }
}
