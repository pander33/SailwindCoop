using System;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestVanillaExchange(string root)
    {
        var config = new ServerConfig { WorldId = "atomic-exchange", Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSingleCrew, ShareMods = false };
        var trader = IdentityCrypto.GenerateIdentity();
        var mate = IdentityCrypto.GenerateIdentity();
        var tx = new ModApiSmokeTransport();
        string dir = Path.Combine(root, config.WorldId);
        var host = new WorldServerHost(dir, tx, config);
        VanillaExchange Order() => new VanillaExchange
        {
            Id = Guid.NewGuid(), Treasury = host.Database.Players[trader.PlayerId].CrewId,
            Revision = 1, Sell = 0, Buy = 1, Cost = 50, Amount = 99, Rate = 1.98f
        };
        ExchangeResult Confirm(VanillaExchange order)
        {
            tx.Sent.Clear();
            SendModWireMsg(host, 61, order.Encode());
            var reply = tx.Sent.Where(p => p.SessionId == 61).Select(p => p.Msg).OfType<WorldAdminEnvelopeMsg>()
                .Single(x => x.SubType == (ushort)WorldAdminSubType.VanillaExchangeResult);
            Assert(order.Matches(reply.Payload, out var result) &&
                order.Id.ToByteArray().Concat(new[] { (byte)result }).SequenceEqual(reply.Payload),
                "legacy reply bytes are the input request ID and one status byte");
            return result;
        }
        VanillaExchange accepted;
        try
        {
            uint net = AuthenticateModClient(host, tx, 61, trader, "Trader", null, out bool rejected,
                coreFeatures: HelloExtClientFeatures.VanillaExchange);
            AuthenticateModClient(host, tx, 62, mate, "Mate", null, out bool oldRejected);
            bool Negotiated(uint sid) => tx.Sent.Any(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a &&
                a.Mode != 0 && (a.ServerFlags & (uint)HelloExtServerFlags.VanillaExchange) != 0);
            Assert(!rejected && !oldRejected && Negotiated(61) && !Negotiated(62), "per-peer optional exchange intent");
            accepted = Order();
            var wallet = host.Database.Crews[accepted.Treasury].Treasury;
            wallet[0] = 100; wallet[1] = 7;
            var sender = new ModCompatSenderContext { SessionId = 61, NetId = net, IsPlaying = true, IsBubbleLeader = true };
            host.ModCompat.SetPrimaryEconomyLeader(net);
            var baseline = new EconomyStateMsg { VanillaStock = true, HasFx = true, Rates = new[] { 1d, 2d, 3d, 4d },
                Ports = new[] { new MarketPort { Port = 0, Supply = new[] { 42f } } } };
            var wire = new NetDataWriter();
            baseline.Serialize(wire);
            Assert(host.ModCompat.HandleModMessage(baseline.Type, wire.CopyData(), sender, tx, new[] { sender }),
                "vanilla market seeded");
            tx.Sent.Clear();
            SendModWireMsg(host, 62, Order().Encode());
            Assert(wallet[0] == 100 && !tx.Sent.Any(p => p.Msg is WorldAdminEnvelopeMsg), "legacy peer cannot submit new envelope");
            var wrong = Order(); wrong.Amount++;
            Assert(Confirm(wrong) == ExchangeResult.Unavailable, "reject a non-native amount");
            wrong = Order(); wrong.Amount = 100; wrong.Rate = 2f;
            Assert(Confirm(wrong) == ExchangeResult.Stale, "must include the fee");
            wrong = Order(); wrong.Treasury = Guid.Empty;
            Assert(Confirm(wrong) == ExchangeResult.Unavailable, "wallet mode changed");
            wrong = Order(); wrong.Amount = 98;
            Assert(wrong.Valid, "buy-selected amount uses ceiling, not just sell-selected floor");
            wrong.Cost = 10001; wrong.Amount = 1;
            Assert(!wrong.Valid, "native transaction cap");
            SendModWireMsg(host, 62, new WalletDeltaMsg { Seq = 0x80000001u, Delta = new[] { -51, 0, 0, 0 } });
            ulong before = host.Database.LastOperationId;
            Assert(Confirm(Order()) == ExchangeResult.Insufficient && wallet[0] == 49 && wallet[1] == 7 &&
                host.Database.LastOperationId == before, "a prior crew expense cannot leave a free credit or FX pressure");
            SendModWireMsg(host, 62, new WalletDeltaMsg { Seq = 0x80000002u, Delta = new[] { 1, 0, 0, 0 } });
            wallet[1] = int.MaxValue;
            Assert(Confirm(Order()) == ExchangeResult.Unavailable && wallet[0] == 50 && wallet[1] == int.MaxValue,
                "destination overflow cannot debit source");
            wallet[1] = 7;
            bool reentered = false;
            using (host.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
            {
                if (ev.OpKind != (ushort)WalOpKind.VanillaExchange || reentered) return;
                reentered = true;
                host.EconomyService.AdjustWallet(trader.PlayerId, 0, -1);
            }))
            {
                before = host.Database.LastOperationId;
                Assert(Confirm(Order()) == ExchangeResult.Insufficient && reentered && wallet[0] == 49 && wallet[1] == 7 &&
                    host.Database.LastOperationId == before + 1 && !tx.Sent.Any(p => p.Msg is EconomyStateMsg),
                    "a reentrant policy change leaves only its own debit; the exchange must stage after the hook");
            }
            host.EconomyService.AdjustWallet(trader.PlayerId, 0, 1);
            void CheckReceiptFromHook(WalOpKind kind, bool sameTerms, ExchangeResult expectedResult)
            {
                var request = Order();
                var recorded = Order();
                recorded.Id = request.Id;
                if (!sameTerms) recorded.Amount = 98;
                bool inserted = false;
                ulong op = host.Database.LastOperationId;
                using var callback = host.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
                {
                    if (ev.OpKind != (ushort)WalOpKind.VanillaExchange || inserted) return;
                    inserted = true;
                    // Model a receipt that becomes visible while the policy hook
                    // re-enters. Only the exact exchange may be acknowledged.
                    host.Receipts.Add(new OperationReceiptRecord { PlayerId = trader.PlayerId,
                        ClientRequestGuid = request.Id, OpKind = (ushort)kind, OperationId = op,
                        UtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ResultPayload = recorded.Encode().Payload });
                });
                Assert(Confirm(request) == expectedResult && inserted && host.Database.LastOperationId == op &&
                    wallet[0] == 50 && wallet[1] == 7 && !tx.Sent.Any(p => p.Msg is EconomyStateMsg),
                    "a receipt exposed by a hook must match both kind and exact exchange terms");
            }
            CheckReceiptFromHook(WalOpKind.WalletTransfer, sameTerms: true, expectedResult: ExchangeResult.Unavailable);
            CheckReceiptFromHook(WalOpKind.VanillaExchange, sameTerms: false, expectedResult: ExchangeResult.Unavailable);
            CheckReceiptFromHook(WalOpKind.VanillaExchange, sameTerms: true, expectedResult: ExchangeResult.Duplicate);
            host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());
            before = host.Database.LastOperationId;
            var olderReplay = host.Database.CloneSnapshot();
            Assert(Confirm(accepted) == ExchangeResult.Applied && wallet[0] == 0 && wallet[1] == 106 &&
                host.Database.LastOperationId == before + 1, "exact funds; one atomic commit");
            Assert(tx.Sent.Count(p => p.Msg is EconomyStateMsg m && m.MarketRevision == 2 &&
                m.Rates[0] == 1f + 50 * 0.002f * 0.001f && m.Rates[1] == 2f - 99 * 0.002f * 0.001f) == 2 &&
                tx.Sent.Count(p => p.Msg is WalletStateMsg w && w.Currency[1] == 106) == 2, "both clients get rates and balances");
            Assert(tx.Sent.Select(p => p.Msg.Type).SequenceEqual(new[]
                { MsgType.EconomyState, MsgType.EconomyState, MsgType.WalletState, MsgType.WalletState, MsgType.WorldAdminEnvelope }),
                "live fanout still projects rates and both wallets before the initiator reply");
            Assert(Confirm(accepted) == ExchangeResult.Duplicate && host.Database.LastOperationId == before + 1 &&
                !tx.Sent.Any(p => p.Msg is EconomyStateMsg || p.SessionId == 62),
                "duplicate before restart does not project the exchange twice");

            WalJournal.ScanReadOnly(dir, before, out var exchangeTail);
            var frame = exchangeTail.Single();
            Assert(frame.OpKind == (ushort)WalOpKind.VanillaExchange && frame.Facts[0] == 252,
                "exchange facts must not use a legacy record marker");
            Assert(frame.OperationId == before + 1 && frame.PlayerId == trader.PlayerId &&
                frame.ClientRequestGuid == accepted.Id && frame.Receipt.SequenceEqual(accepted.Encode().Payload),
                "the durable receipt remains the exact legacy order bytes under its original request identity");
            // Captured from the same fixture on the pre-refactor exchange path.
            Assert(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(frame.Facts)) ==
                "B1344425DC283C7F6A04E1B3DE6C239AB2889EBB1A8C39C389C3BBF29D98A09F",
                "existing exchange facts, including the complete market snapshot, remain byte-identical");
            var oldWallet = olderReplay.Crews[accepted.Treasury].Treasury;
            byte[] oldMarket = olderReplay.Sidecars[ServerModCompatCoordinator.SidecarMarket];
            var fallback = new EconomyEngine(olderReplay, new ReceiptCache(), isSingleCrewMode: true, readOnlyMode: true);
            // The generic replay route cannot apply a typed operation without its handler.
            // It must refuse it without mutating state or silently advancing the watermark.
            bool rejectedWithoutHandler = false;
            ulong oldWatermark = olderReplay.LastOperationId;
            try { fallback.ApplyWalReplayCore(frame); }
            catch (InvalidDataException) { rejectedWithoutHandler = true; }
            Assert(rejectedWithoutHandler && olderReplay.LastOperationId == oldWatermark &&
                oldWallet[0] == 50 && oldWallet[1] == 7 &&
                oldMarket.SequenceEqual(olderReplay.Sidecars[ServerModCompatCoordinator.SidecarMarket]),
                "legacy facts fallback refuses a typed exchange without its replay handler");
            frame.Facts[0] = 1;
            bool rejectedDraft = false;
            try { new ExchangeWal(olderReplay).ApplyReplay(frame); }
            catch (InvalidDataException) { rejectedDraft = true; }
            Assert(rejectedDraft && oldWallet[0] == 50 && oldWallet[1] == 7,
                "exchange replay rejects the unpublished draft's ambiguous marker");
        }
        finally { host.SimulateCrashDispose(); }

        tx = new ModApiSmokeTransport();
        host = new WorldServerHost(dir, tx, config);
        try
        {
            var wallet = host.Database.Crews[accepted.Treasury].Treasury;
            Assert(host.ReplayedWalRecords == 1 && wallet[0] == 0 && wallet[1] == 106 &&
                host.Receipts.Snapshot().Count(r => r.ClientRequestGuid == accepted.Id) == 1,
                "one record restores both currencies and one durable receipt");
            AuthenticateModClient(host, tx, 61, trader, "Trader", null, out _, coreFeatures: HelloExtClientFeatures.VanillaExchange);
            Assert(Confirm(accepted) == ExchangeResult.Duplicate && wallet[1] == 106, "idempotent after crash");
            wallet[0] = 100;
            Assert(Confirm(Order()) == ExchangeResult.Stale && wallet[0] == 100 &&
                tx.Sent.Any(p => p.SessionId == 61 && p.Msg is EconomyStateMsg refresh && refresh.MarketRevision == 2),
                "old revision rejected and current rates returned after crash");
            var changed = Order(); changed.Id = accepted.Id; changed.Amount = 98;
            Assert(Confirm(changed) == ExchangeResult.Unavailable && wallet[0] == 100, "receipt is bound to the exact quote");
            var next = Order(); next.Revision = 2; next.Rate = (2f - 99 * 0.002f * 0.001f) / (1f + 50 * 0.002f * 0.001f) * 0.99f;
            next.Amount = 98;
            Assert(Confirm(next) == ExchangeResult.Applied && wallet[0] == 50 && wallet[1] == 204, "restored FX enables next trade");
        }
        finally { host.Dispose(); }

        config.WorldId = "personal-exchange";
        config.CrewMode = ServerConfig.CrewModeSoloTeams;
        tx = new ModApiSmokeTransport();
        host = new WorldServerHost(Path.Combine(root, config.WorldId), tx, config);
        try
        {
            uint net = AuthenticateModClient(host, tx, 61, trader, "Trader", null, out _, coreFeatures: HelloExtClientFeatures.VanillaExchange);
            var order = Order(); order.Treasury = Guid.Empty; order.Amount = 98;
            var wallet = host.Database.Players[trader.PlayerId].Currencies;
            wallet[0] = 50; wallet[1] = 0;
            Assert(Confirm(order) == ExchangeResult.Stale && wallet[0] == 50, "no settlement against seed prices");
            var sender = new ModCompatSenderContext { SessionId = 61, NetId = net, IsPlaying = true, IsBubbleLeader = true };
            host.ModCompat.SetPrimaryEconomyLeader(net);
            var baseline = new EconomyStateMsg { VanillaStock = true, HasFx = true, Rates = new[] { 1d, 2d, 3d, 4d } };
            var wire = new NetDataWriter();
            baseline.Serialize(wire);
            Assert(host.ModCompat.HandleModMessage(baseline.Type, wire.CopyData(), sender, tx, new[] { sender }),
                "personal market seeded");
            Assert(Confirm(order) == ExchangeResult.Applied && wallet[0] == 0 && wallet[1] == 98,
                "personal buy-selected settlement preserves the exact native ceiling");
        }
        finally { host.Dispose(); }
    }
}
