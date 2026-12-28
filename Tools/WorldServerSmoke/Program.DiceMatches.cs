using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunDiceMatchTests(string root)
    {
        Test("Dice matches are recorded by default, and without the switch the released escrow format stays untouched", () => TestDiceWriterGate(root));
        Test("The first planned Dice stake must not bypass a closed command gate", () => TestFirstDiceFundingGate(root, commandClosed: true));
        Test("The first planned Dice stake must not bypass a closed settlement gate", () => TestFirstDiceFundingGate(root, commandClosed: false));
        Test("Completed dice matches of both games settle and record in one operation", () => TestDiceCompletion(root));
        Test("Free dice matches use the same result record and move no money", () => TestDiceFreeMatches(root));
        Test("Every way to abandon a dice match refunds once and adds no history", () => TestDiceCancellation(root));
        Test("Dice settlement survives a crash at each side of the append", () => TestDiceCrashBoundaries(root));
        Test("Dice read-only replay validates each payer, recipient, currency and obligation before changing the cut", TestDiceMoneyFacts);
        Test("A lost write during live play publishes nothing and recovers the result with its payout", () => TestDiceLiveWriteFault(root));
        Test("Random dice settlements conserve money across crashes, limits and shared wallets", () => TestDiceRandomSettlement(root));
        Test("Partial dice payouts keep the outcome and conserve money until the remainder is paid", () => TestDicePartialPayout(root));
        Test("Dice repeats stay harmless after leaving the visible history and the receipt window", () => TestDiceDedupWindow(root));
        Test("Dice history and funded stakes reserve only the sidecars they actually need", () => TestDiceHistoryCapacity(root));
        Test("Offline player reset keeps the stakes of an interrupted match and its next refund", () => TestDiceOfflineReset(root));
        Test("A refused dice settlement keeps the table open and pays its winner later", () => TestDiceSettlementRetry(root));
        Test("A stopping server settles or refunds open dice stakes into its final checkpoint", () => TestDiceDrain(root));
        Test("Old open dice stakes are refunded without inventing a match", () => TestDiceLegacyEscrow(root));
        Test("Damaged, conflicting and unknown dice storage is refused before the world changes", () => TestDiceDamagedStorage(root));
        Test("Dice history is private to its players and distinct from an unsupported server", () => TestDiceHistoryView(root));
        TestOnWindows("Dice history and balances survive transfers in both directions", () => TestDiceTransfers(root));
    }

    private static readonly long DiceUtc = 1_790_000_000_000L;

    private static WorldServerHost OpenDiceWorld(string world, bool writer = true)
    {
        var host = M5OrdinaryStartup(world).Open(new NullTransport());
        host.Economy.DiceMatchWriterEnabled = writer;
        return host;
    }

    private static Guid[] SeedDicePlayers(WorldServerHost host, int count = 2, int coins = 100)
    {
        var ids = new Guid[count];
        for (int i = 0; i < count; i++)
        {
            ids[i] = Guid.NewGuid();
            var p = host.Database.GetOrCreatePlayer(ids[i], "Dicer " + (char)('A' + i), "");
            host.Economy.ResolveActiveWallet(p, out _)[0] = coins;
        }
        host.ExecuteAdminCommand("save");
        return ids;
    }

    private static int DiceCoins(WorldServerHost host, Guid id) =>
        host.Economy.ResolveActiveWallet(host.Database.Players[id], out _)[0];

    // Every durable part a repeat, a replay or a transfer could disturb.
    private static string DiceCut(WorldDatabase db)
    {
        string Side(string key) => db.Sidecars.TryGetValue(key, out var b) ? CheckpointWriter.ComputeSha256Hex(b) : "-";
        return string.Join("|", db.Players.Values.OrderBy(p => p.PlayerId).Select(p => string.Join(",", p.Currencies) + "/" +
                string.Join(",", p.PersonalReserve))) + "#" +
            string.Join("|", db.Crews.Values.OrderBy(c => c.CrewId).Select(c => string.Join(",", c.Treasury))) + "#" +
            Side("dice_escrow") + "#" + Side(DiceMatchStore.LedgerKey) + "#" + Side(DiceMatchStore.HistoryKey);
    }

    private static DiceRequestMsg DiceReq(uint table, DiceAction action, byte mask = 0, ushort stake = 0, bool flag = true) =>
        new DiceRequestMsg { TableId = table, Action = action, Mask = mask, Stake = stake, Flag = flag, BoatIndex = ushort.MaxValue };

    private static uint StartDice(ServerDiceEngine dice, Guid[] players, byte mode, ushort stake)
    {
        bool Do(int seat, DiceRequestMsg q, out uint id) =>
            dice.HandleRequest(players[seat], (uint)(100 + seat), "Dicer " + (char)('A' + seat), 1, q, DiceUtc, out id);
        Assert(Do(0, DiceReq(0, DiceAction.Place), out uint table), "place");
        for (int i = 0; i < players.Length; i++) Assert(Do(i, DiceReq(table, DiceAction.Join), out _), "join");
        if (mode != 0) Assert(Do(0, DiceReq(table, DiceAction.SetMode, mask: mode), out _), "mode");
        if (stake != 0) Assert(Do(0, DiceReq(table, DiceAction.SetStake, stake: stake), out _), "stake");
        for (int i = 0; i < players.Length; i++) Assert(Do(i, DiceReq(table, DiceAction.Ready), out _), "ready");
        Assert(DiceGame.InProgress((DicePhase)dice.BuildStateForViewer(table, players[0]).Phase), "the match must have started");
        return table;
    }

    private static DiceStateMsg PlayDice(ServerDiceEngine dice, uint table, Guid[] players, Action beforeAction = null,
        bool stopOnRefusal = false, Func<Guid, DiceRequestMsg, bool> sendAction = null)
    {
        for (int guard = 0; guard < 2000; guard++)
        {
            var s = dice.BuildStateForViewer(table, players[0]);
            Guid actor = players[s.Seat];
            DiceRequestMsg q;
            switch ((DicePhase)s.Phase)
            {
                case DicePhase.AwaitRoll: q = DiceReq(table, DiceAction.Roll); break;
                case DicePhase.Selecting: q = DiceReq(table, DiceAction.Bank); break;
                case DicePhase.LiarReveal: q = DiceReq(table, DiceAction.LiarNext); break;
                case DicePhase.LiarBidding:
                    q = s.LiarQuantity == 0 ? DiceReq(table, DiceAction.LiarBid, mask: 6, stake: 1) : DiceReq(table, DiceAction.LiarChallenge);
                    break;
                default: return s;
            }
            beforeAction?.Invoke();
            bool accepted = sendAction != null ? sendAction(actor, q) : dice.HandleRequest(actor, 0, "", 1, q, DiceUtc, out _);
            if (!accepted && stopOnRefusal) return null;
            Assert(accepted, "dice step " + q.Action + " in " + (DicePhase)s.Phase);
        }
        throw new Exception("dice match did not finish");
    }

    private static DiceMatchResult DiceResult(Guid match, Guid escrow, Guid[] players, byte stake = 0,
        DiceMatchOutcome outcome = DiceMatchOutcome.Completed, int winner = 0, byte mode = 1) => new DiceMatchResult
    {
        MatchId = match, EscrowId = escrow, Mode = mode, Outcome = outcome, Currency = 0, Stake = stake, EndedUtcMs = DiceUtc,
        Seats = players.Select((p, i) => new DiceMatchSeat { Player = p, Name = "Dicer " + (char)('A' + i),
            Scores = new[] { outcome == DiceMatchOutcome.Completed && i == winner ? 1 : 0, 0, 0 } }).ToArray(),
    };

    // Hand-built V1 facts exercise the registered reader's money contract without constructing a WAL writer,
    // promoting a directory or relying on the live writer to produce the expected values.
    private static void TestDiceMoneyFacts()
    {
        Guid[] players = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        Guid match = Guid.NewGuid(), escrow = Guid.NewGuid(), treasury = Guid.NewGuid();
        WorldDatabase Fresh()
        {
            var db = new WorldDatabase();
            db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
            foreach (Guid p in players) db.GetOrCreatePlayer(p, "Dicer", "").Currencies[1] = 100;
            return db;
        }
        EconomyEngine Reader(WorldDatabase db, bool single = false) => new EconomyEngine(db, new ReceiptCache(), single, readOnlyMode: true);
        byte[] Escrow(bool closing, Guid[] seats, int[] shares, Guid[] crews = null) => WalFactsCodec.EncodeFacts(w =>
        {
            w.Write(0x44455332u);
            w.Write(seats.Length == 0 ? 0 : 1);
            if (seats.Length == 0) return;
            w.Write(escrow.ToByteArray()); w.Write((byte)1); w.Write(closing);
            w.Write(match.ToByteArray()); w.Write((byte)0); w.Write((byte)seats.Length);
            for (int i = 0; i < seats.Length; i++)
            {
                w.Write(seats[i].ToByteArray()); w.Write((crews?[i] ?? Guid.Empty).ToByteArray()); w.Write(shares[i]);
            }
        });
        var empty = Escrow(false, Array.Empty<Guid>(), Array.Empty<int>());
        WalRecord Record(byte action, ulong op, byte[] next, (Guid id, byte kind, int after)[] wallets, byte currency = 1,
            DiceMatchResult decision = null) => new WalRecord
        {
            OpKind = (ushort)WalOpKind.DiceMatchV1, OperationId = op, Facts = WalFactsCodec.EncodeFacts(w =>
            {
                w.Write((byte)1); w.Write(action); w.Write(next.Length); w.Write(next); w.Write(currency);
                w.Write((byte)wallets.Length);
                foreach (var b in wallets) { w.Write(b.id.ToByteArray()); w.Write(b.kind); w.Write(b.after); }
                if (decision != null) DiceMatchStore.Write(w, decision);
            })
        };
        (Guid, byte, int) P(int i, int amount) => (players[i], 0, amount);
        (Guid, byte, int) T(int amount) => (treasury, 1, amount);
        string Cut(WorldDatabase db) => DiceCut(db) + "|" + db.RequiredDurableFeatures + "|" + db.LastOperationId + "|" + db.DomainRevision;
        void Reject(WorldDatabase db, WalRecord record)
        {
            var reader = Reader(db);
            string before = Cut(db);
            bool refused = false;
            try { reader.ReplayDiceMatch(record); }
            catch (InvalidDataException) { refused = true; }
            Assert(refused && Cut(db) == before && reader.TakeDiceWalletNotices().Length == 0 &&
                reader.TakeDiceHistoryNotices().Length == 0, "invalid money facts must leave the entire cut alone");
        }

        var db = Fresh();
        var held = Escrow(false, players, new[] { 5, 5, 5 });
        var fund = Record(1, 1, held, new[] { P(0, 95), P(1, 95), P(2, 95) });
        var noSlots = Fresh();
        int fillers = 0;
        while (CheckpointWriter.HasSidecarRoom(noSlots, 1)) noSlots.Sidecars.Add("full-fixture-" + fillers++, Array.Empty<byte>());
        Reject(noSlots, fund); // replay must not build a cut that would be refused by checkpoint publication
        var fenced = Fresh();
        fenced.Sidecars[DurableWorldLayout.FeatureSidecar] = DurableWorldLayout.Encode(DicePlayable);
        while (CheckpointWriter.HasSidecarRoom(fenced, 3)) fenced.Sidecars.Add("full-fixture-" + fillers++, Array.Empty<byte>());
        var fencedReader = Reader(fenced);
        fencedReader.ValidateDiceStorage();
        var firstFree = DiceResult(Guid.NewGuid(), Guid.Empty, players);
        firstFree.Currency = 1;
        fencedReader.ReplayDiceMatch(Record(2, 1, empty, Array.Empty<(Guid, byte, int)>(), decision: firstFree));
        Assert(fenced.LastOperationId == 1 && fencedReader.GetDiceHistory().Single().MatchId == firstFree.MatchId &&
            !fenced.Sidecars.ContainsKey(EconomyEngine.DiceEscrowKey) && CheckpointWriter.HasSidecarRoom(fenced, 0),
            "a legitimate marker-only cut can initialize exactly two sections at its replay limit");
        Reject(db, Record(1, 1, held, new[] { P(0, 90), P(1, 100), P(2, 95) })); // right total, wrong debits
        Reject(db, Record(1, 1, held, new[] { P(0, 95), P(1, 95), P(2, 95) }, currency: 0));
        Reader(db).ReplayDiceMatch(fund);
        byte[] emptyHistory = db.Sidecars[DiceMatchStore.HistoryKey];
        var tie = DiceResult(match, escrow, players, stake: 5, mode: 0);
        tie.Currency = 1;
        tie.Seats[1].Scores[0] = 1; // 15 coins: 8 to the first winning seat, 7 to the second
        Reject(db, Record(2, 2, empty, new[] { P(0, 102), P(1, 103) }, decision: tie));
        Reject(db, Record(2, 2, empty, new[] { P(0, 103), P(2, 102) }, decision: tie));
        Reject(db, Record(2, 2, empty, new[] { P(0, 104), P(1, 102) }, decision: tie));
        Reject(db, Record(2, 2, Escrow(true, new[] { players[0] }, new[] { 8 }), new[] { P(1, 102) }, decision: tie));
        db.Players[players[0]].Currencies[1] = int.MaxValue;
        var pending = Escrow(true, new[] { players[0] }, new[] { 8 });
        Reader(db).ReplayDiceMatch(Record(2, 2, pending, new[] { P(1, 102) }, decision: tie));
        var readerAfterCut = Reader(db);
        Assert(readerAfterCut.DiceObligation(1) == 8 && readerAfterCut.GetDiceHistory().Count == 1, "one full wallet keeps exactly its own share");
        readerAfterCut.ValidateDiceStorage();
        var aged = db.CloneSnapshot();
        DiceMatchStore.FillLedgerForTest(aged);
        Reader(aged).ValidateDiceStorage(); // a receipt eviction alone does not erase the still-visible decision
        // The original terms are still in the short history window. Matching MatchId alone does not establish
        // that a closing checkpoint liability belongs to a winner, or that its recorded share has the right size.
        foreach (var inconsistent in new[] { Escrow(true, new[] { players[2] }, new[] { 8 }),
            Escrow(true, new[] { players[0] }, new[] { 9 }) })
        {
            var snapshot = db.CloneSnapshot();
            snapshot.Sidecars[EconomyEngine.DiceEscrowKey] = inconsistent;
            string before = Cut(snapshot);
            AssertLayoutRefused(() => Reader(snapshot).ValidateDiceStorage());
            Assert(Cut(snapshot) == before, "validating the remaining payoff must not correct or pay a damaged snapshot");
        }
        aged.Sidecars[DiceMatchStore.HistoryKey] = emptyHistory;
        Reader(aged).ValidateDiceStorage(); // all detailed evidence may age out while a legitimate wallet stays full
        db.Players[players[0]].Currencies[1] = -20; // a signed native balance can accept the remainder
        Reject(db, Record(3, 3, empty, new[] { P(1, 110) }));
        readerAfterCut.ReplayDiceMatch(Record(3, 3, empty, new[] { P(0, -12) }));
        Assert(readerAfterCut.DiceObligation(1) == 0 && db.Players[players[0]].Currencies[1] == -12 &&
            readerAfterCut.GetDiceHistory().Count == 1, "release does not record again");
        var free = DiceResult(Guid.NewGuid(), Guid.Empty, players);
        free.Currency = 1;
        Reject(db, Record(2, 4, empty, new[] { P(0, -11), P(1, 101) }, decision: free));

        var cancelled = Fresh();
        var cancellationReader = Reader(cancelled);
        cancellationReader.ReplayDiceMatch(fund);
        cancelled.Players[players[0]].Currencies[1] = int.MaxValue;
        var refund = DiceResult(match, escrow, players, stake: 5, outcome: DiceMatchOutcome.Cancelled, mode: 0);
        refund.Currency = 1;
        cancellationReader.ReplayDiceMatch(Record(2, 2, Escrow(true, new[] { players[0] }, new[] { 5 }),
            new[] { P(1, 100), P(2, 100) }, decision: refund));
        cancellationReader.ValidateDiceStorage();
        Assert(cancellationReader.DiceObligation(1) == 5 && cancellationReader.GetDiceHistory().Count == 0,
            "a partial refund has only a cancellation receipt, and must remain recoverable");

        // The global single-crew preference may differ on the replay host. Once recorded, the physical route wins.
        db = Fresh();
        var global = new CrewRecord { CrewId = treasury, IsGlobalSingleCrew = true, UseSharedTreasury = false };
        db.Crews[treasury] = global;
        global.Treasury[1] = 100;
        foreach (var id in players) { db.Players[id].CrewId = treasury; global.MemberPlayerIds.Add(id); }
        Reader(db, single: false).ReplayDiceMatch(Record(1, 1, Escrow(false, players, new[] { 5, 5, 5 },
            new[] { treasury, treasury, treasury }), new[] { T(85) }));
        Reader(db, single: false).ReplayDiceMatch(Record(2, 2, empty, new[] { T(100) }, decision: tie));
        Assert(global.Treasury[1] == 100 && players.All(id => db.Players[id].Currencies[1] == 100),
            "two winning shares in one original treasury are applied exactly once");
    }

    private static void TestDiceWriterGate(string root)
    {
        string world = NewPlayableWorld(root, "dice-gate");
        using var host = M5OrdinaryStartup(world).Open(new NullTransport());
        Assert(host.Economy.DiceMatchWriterEnabled, "every host records dice matches by default");
        Assert(DiskMarker(world) == DedicatedWorldProfile.RequiredFeatures, "opening a world does not change its format before the first match");
        host.Economy.DiceMatchWriterEnabled = false;
        var players = SeedDicePlayers(host);
        var dice = new ServerDiceEngine(host.Economy, seed: 3);
        uint table = StartDice(dice, players, 1, 10);
        Assert(BitConverter.ToUInt32(host.Database.Sidecars["dice_escrow"], 0) == 0x44455331, "open stakes keep the released DES1 bytes");
        PlayDice(dice, table, players);
        Assert(DiceCoins(host, players[0]) + DiceCoins(host, players[1]) == 200 && DiceCoins(host, players[0]) != 100, "the pot is paid");
        // The strict shape of a new record must never hold the stakes of a world that does not write such records.
        Guid held = Guid.NewGuid();
        int[] had = players.Select(p => DiceCoins(host, p)).ToArray();
        Assert(host.Economy.TryFundDiceMatch(Guid.NewGuid(), held, 1, 0, 10, players, DiceUtc), "released stakes");
        var odd = DiceResult(Guid.NewGuid(), held, players, 10);
        odd.Seats[0].Scores[0] = 99;
        Assert(host.Economy.FinishDiceMatch(odd, DiceUtc).Status == DiceMatchStatus.NotRecorded && !host.Economy.HasUnsettledDiceEscrow() &&
            DiceCoins(host, players[0]) == had[0] + 10 && DiceCoins(host, players[1]) == had[1] - 10, "the released payout does not depend on the new rules");
        odd.EscrowId = Guid.Empty;
        Assert(host.Economy.FinishDiceMatch(odd, DiceUtc).Status == DiceMatchStatus.NotRecorded, "a free match stores nothing");
        table = StartDice(new ServerDiceEngine(host.Economy, seed: 3), players, 0, 0);
        Assert(DiskMarker(world) == DedicatedWorldProfile.RequiredFeatures &&
            host.Database.RequiredDurableFeatures == DedicatedWorldProfile.RequiredFeatures &&
            !host.Database.Sidecars.Keys.Any(DiceMatchStore.IsReserved), "no feature, history or ledger without the switch");
        Assert(host.Economy.BuildDiceHistoryText(players[0]) == null, "history is unavailable, not empty");
        host.SimulateCrashDispose();
        Assert(WalJournal.ScanReadOnly(world, 0, out _).All(r => r.OpKind != (ushort)WalOpKind.DiceMatchV1), "no new WAL kind");
    }

    private static void TestFirstDiceFundingGate(string root, bool commandClosed)
    {
        string gate = commandClosed ? "command" : "settlement";
        foreach (bool planned in new[] { true, false })
        {
            string world = NewPlayableWorld(root, "first-dice-stake-" + gate + "-" + planned);
            using var host = OpenDiceWorld(world, writer: planned);
            var db = host.Database;
            var players = SeedDicePlayers(host);
            byte[] marker = CheckpointWriter.ReadVerifiedDurableCommandMarker(world);
            byte[] featureSidecar = (byte[])db.Sidecars[DurableWorldLayout.FeatureSidecar].Clone();
            ulong through = db.LastOperationId;
            Assert(db.RequiredDurableFeatures == DedicatedWorldProfile.RequiredFeatures && host.Wal.LastOperationId == through &&
                !host.Economy.HasUnsettledDiceEscrow(), "the fixture starts before the first Dice marker and stakes");
            string before = DiceCut(db);

            void BlockOneGate() => host.Wal.BindDurableCommandGate(() => !commandClosed, () => db.RequiredDurableFeatures,
                settlementGate: () => commandClosed);
            void OpenBothGates() => host.Wal.BindDurableCommandGate(() => true, () => db.RequiredDurableFeatures,
                settlementGate: () => true);
            void RefuseWithoutChanges(Guid match, Guid escrow)
            {
                string cut = DiceCut(db);
                byte[] disk = CheckpointWriter.ReadVerifiedDurableCommandMarker(world);
                byte[] layout = (byte[])db.Sidecars[DurableWorldLayout.FeatureSidecar].Clone();
                ulong op = db.LastOperationId;
                Assert(!host.Economy.TryFundDiceMatch(match, escrow, 1, 0, 10, players, DiceUtc), gate + " gate refuses funding");
                Assert(DiceCut(db) == cut && db.LastOperationId == op && host.Wal.LastOperationId == op &&
                    !host.RequiresStorageRecovery && db.Sidecars[DurableWorldLayout.FeatureSidecar].SequenceEqual(layout) &&
                    CheckpointWriter.ReadVerifiedDurableCommandMarker(world).SequenceEqual(disk),
                    "refusal leaves wallets, every Dice section, both operation cuts and both feature stamps unchanged");
            }

            Guid match = Guid.NewGuid(), escrow = Guid.NewGuid();
            BlockOneGate();
            if (planned)
            {
                RefuseWithoutChanges(match, escrow);
                Assert(DiceCut(db) == before && !db.Sidecars.ContainsKey(EconomyEngine.DiceEscrowKey) &&
                    !host.Economy.HasUnsettledDiceEscrow() && players.All(p => DiceCoins(host, p) == 100),
                    "refusing the first linked stake creates no released obligation or debit");
                OpenBothGates();
                Assert(host.Economy.TryFundDiceMatch(match, escrow, 1, 0, 10, players, DiceUtc) &&
                    db.LastOperationId == through + 1 && host.Wal.LastOperationId == through + 1 &&
                    host.Economy.DiceObligation(0) == 20 && players.All(p => DiceCoins(host, p) == 90) &&
                    BitConverter.ToUInt32(db.Sidecars[EconomyEngine.DiceEscrowKey], 0) == 0x44455332u &&
                    db.RequiredDurableFeatures == DicePlayable && DiskMarker(world) == DicePlayable,
                    "retrying the same IDs writes exactly one linked debit after both gates reopen");
                host.Economy.DiceMatchWriterEnabled = false; // An already-promoted fixture still must not downgrade.
                BlockOneGate();
                RefuseWithoutChanges(Guid.NewGuid(), Guid.NewGuid());
            }
            else
            {
                Assert(host.Economy.TryFundDiceMatch(match, escrow, 1, 0, 10, players, DiceUtc) &&
                    db.LastOperationId == through + 1 && host.Wal.LastOperationId == through + 1 &&
                    host.Economy.DiceObligation(0) == 20 && players.All(p => DiceCoins(host, p) == 90) &&
                    BitConverter.ToUInt32(db.Sidecars[EconomyEngine.DiceEscrowKey], 0) == 0x44455331u &&
                    db.Sidecars[DurableWorldLayout.FeatureSidecar].SequenceEqual(featureSidecar) &&
                    CheckpointWriter.ReadVerifiedDurableCommandMarker(world).SequenceEqual(marker),
                    "a never-promoted fixture with its writer off keeps legitimate released stakes");
            }
            host.SimulateCrashDispose();
            WalJournal.ScanReadOnly(world, through, out var tail);
            var added = tail.Single();
            Assert(added.OperationId == through + 1 && added.OpKind == (ushort)(planned ? WalOpKind.DiceMatchV1 : WalOpKind.DiceEscrow),
                "the disk journal contains exactly the requested format's accepted debit, never a fallback record");
        }
    }

    private static void TestDiceCompletion(string root)
    {
        foreach (byte mode in new byte[] { 0, 1 })
        {
            string world = NewPlayableWorld(root, "dice-done-" + mode);
            Guid[] players;
            DiceMatchResult saved;
            string cut;
            using (var host = OpenDiceWorld(world))
            {
                players = SeedDicePlayers(host, 3);
                var dice = new ServerDiceEngine(host.Economy, seed: 11 + mode);
                uint table = StartDice(dice, players, mode, 10);
                Assert(DiskMarker(world) == DicePlayable, "the first linked stake crosses the fence");
                ulong funded = host.Database.LastOperationId;
                Assert(players.All(p => DiceCoins(host, p) == 90) && host.Economy.GetDiceHistory().Count == 0, "funding is not a result");
                var final = PlayDice(dice, table, players);
                Assert(final.Phase == (byte)DicePhase.Completed && host.Database.LastOperationId == funded + 1,
                    "result, ledger and payout are one operation");
                saved = host.Economy.GetDiceHistory().Single();
                Assert(saved.MatchId == Guid.Parse(final.MatchId) && saved.EscrowId != Guid.Empty && saved.EscrowId != saved.MatchId &&
                    saved.Mode == mode && saved.Stake == 10 && saved.Seats.Select(s => s.Player).SequenceEqual(players),
                    "the record names the played match, not its escrow");
                for (int i = 0; i < 3; i++)
                    Assert(saved.Seats[i].Scores.SequenceEqual(final.Players[i].Scores) && saved.Seats[i].Name == final.Players[i].Name, "scores");
                int best = saved.Seats.Max(s => s.Scores.Sum());
                var winners = Enumerable.Range(0, 3).Where(i => saved.Seats[i].Scores.Sum() == best).ToArray();
                for (int i = 0; i < 3; i++)
                {
                    int expected = 90 + (winners.Contains(i) ? 30 / winners.Length + (winners[0] == i ? 30 % winners.Length : 0) : 0);
                    Assert(DiceCoins(host, players[i]) == expected, "payout, rounding and seat order stay as before");
                }
                Assert(!host.Economy.HasUnsettledDiceEscrow(), "nothing is owed");

                cut = DiceCut(host.Database);
                var again = host.Economy.FinishDiceMatch(saved, DiceUtc + 5);
                Assert(again.Status == DiceMatchStatus.AlreadyRecorded && again.OperationId == funded + 1, "a repeat returns the first result");
                var other = DiceResult(saved.MatchId, saved.EscrowId, players, 10, DiceMatchOutcome.Cancelled, mode: mode);
                Assert(host.Economy.FinishDiceMatch(other, DiceUtc).Status == DiceMatchStatus.Conflict, "another outcome is refused");
                Assert(!host.Economy.TryFundDiceMatch(saved.MatchId, Guid.NewGuid(), mode, 0, 10, players, DiceUtc), "a closed match cannot be funded again");
                Assert(DiceCut(host.Database) == cut && host.Database.LastOperationId == funded + 1, "repeats write nothing");
                Assert(dice.HandleRequest(players[0], 100, "", 1, DiceReq(table, DiceAction.Rematch), DiceUtc, out _), "rematch");
                Assert(dice.BuildStateForViewer(table, players[0]).MatchId != final.MatchId && DiceCut(host.Database) == cut, "a rematch is a new match");
                host.SimulateCrashDispose();
            }
            for (int restart = 0; restart < 3; restart++)
                using (var host = OpenDiceWorld(world, writer: false))
                {
                    Assert(DiceCut(host.Database) == cut && host.Database.RequiredDurableFeatures == DicePlayable,
                        "replay " + restart + " restores the same money, ledger and history");
                    Assert(host.Economy.FinishDiceMatch(saved, DiceUtc).Status == DiceMatchStatus.AlreadyRecorded, "a repeat after restart");
                    if (restart == 1) host.ExecuteAdminCommand("save");
                    host.SimulateCrashDispose();
                }
        }
    }

    private static void TestDiceFreeMatches(string root)
    {
        string world = NewPlayableWorld(root, "dice-free");
        string cut;
        using (var host = OpenDiceWorld(world))
        {
            var players = SeedDicePlayers(host);
            foreach (byte mode in new byte[] { 0, 1 })
            {
                var dice = new ServerDiceEngine(host.Economy, seed: 21 + mode);
                var final = PlayDice(dice, StartDice(dice, players, mode, 0), players);
                var last = host.Economy.GetDiceHistory().Last();
                Assert(last.MatchId == Guid.Parse(final.MatchId) && last.EscrowId == Guid.Empty && last.Stake == 0 && last.Mode == mode, "free result");
            }
            // Any mode byte other than 1 has always been played as Three Rounds.
            var odd = new ServerDiceEngine(host.Economy, seed: 25);
            PlayDice(odd, StartDice(odd, players, 7, 0), players);
            Assert(host.Economy.GetDiceHistory().Last().Mode == 0, "an unknown mode byte is recorded as the game that was played");
            Assert(host.Economy.GetDiceHistory().Count == 3 && players.All(p => DiceCoins(host, p) == 100), "three results, no money");
            Assert(host.Economy.ReadDiceSaveRevision(out bool owed) == 0 && !owed, "a free match must not block the vanilla save");
            string stored = DiceCut(host.Database);
            var edited = host.Economy.GetDiceHistory()[0];
            edited.Seats[0].Name = "someone else";
            Assert(DiceCut(host.Database) == stored && host.Economy.GetDiceHistory()[0].Seats[0].Name == "Dicer A", "callers cannot edit stored results");
            cut = DiceCut(host.Database);
            host.SimulateCrashDispose();
        }
        using (var host = OpenDiceWorld(world, writer: false))
        {
            Assert(DiceCut(host.Database) == cut, "free results replay once");
            host.SimulateCrashDispose();
        }
    }

    private static void TestDiceCancellation(string root)
    {
        string world = NewPlayableWorld(root, "dice-cancel");
        using var host = OpenDiceWorld(world);
        var players = SeedDicePlayers(host);
        int closed = 0;
        void Case(string name, ushort stake, Action<ServerDiceEngine, uint> abandon)
        {
            var dice = new ServerDiceEngine(host.Economy, seed: 5);
            uint table = StartDice(dice, players, (byte)(closed % 2), stake);
            Guid match = Guid.Parse(dice.BuildStateForViewer(table, players[0]).MatchId);
            Assert(DiceCoins(host, players[0]) == 100 - stake, name + ": stakes held");
            abandon(dice, table);
            closed++;
            Assert(players.All(p => DiceCoins(host, p) == 100) && !host.Economy.HasUnsettledDiceEscrow(), name + ": refunded once");
            Assert(host.Economy.TryGetDiceMatch(match, out var receipt) && receipt.Outcome == DiceMatchOutcome.Cancelled, name + ": outcome is durable");
            Assert(host.Economy.GetDiceHistory().Count == 1, name + ": a cancelled match is not a result");
        }
        void Req(ServerDiceEngine d, int seat, DiceRequestMsg q) => Assert(d.HandleRequest(players[seat], 0, "", 1, q, DiceUtc, out _), q.Action.ToString());
        var oddTable = new ServerDiceEngine(host.Economy, seed: 6);
        PlayDice(oddTable, StartDice(oddTable, players, 9, 10), players);
        Assert(players.Sum(p => DiceCoins(host, p)) == 200 && !host.Economy.HasUnsettledDiceEscrow() && host.Economy.GetDiceHistory().Count == 1, "an unknown mode byte still pays");
        foreach (Guid p in players) host.Economy.ResolveActiveWallet(host.Database.Players[p], out _)[0] = 100;
        foreach (ushort stake in new ushort[] { 10, 0 })
        {
            Case("leave", stake, (d, t) => Req(d, 1, DiceReq(t, DiceAction.Leave)));
            Case("vote", stake, (d, t) =>
            {
                Req(d, 0, DiceReq(t, DiceAction.Pause));
                Req(d, 0, DiceReq(t, DiceAction.CancelVote));
                Req(d, 1, DiceReq(t, DiceAction.CancelVote));
            });
            Case("disconnect", stake, (d, t) => d.HandlePlayerDisconnected(players[1], DiceUtc));
            Case("admin", stake, (d, t) => Assert(d.AdminCloseTable(t, DiceUtc, out _, out _), "admin close"));
            Case("remove paused", stake, (d, t) =>
            {
                Req(d, 0, DiceReq(t, DiceAction.Pause));
                Req(d, 0, DiceReq(t, DiceAction.Remove));
            });
            Case("replace paused", stake, (d, t) =>
            {
                Req(d, 0, DiceReq(t, DiceAction.Pause));
                Req(d, 0, DiceReq(0, DiceAction.Place));
            });
        }
        host.SimulateCrashDispose();
    }

    private static void TestDiceCrashBoundaries(string root)
    {
        // Completion by the timer, as in a live host, with a process death at each boundary.
        foreach (string at in new[] { "before-append", "after-append", "after-apply", "after-checkpoint" })
        {
            string world = NewPlayableWorld(root, "dice-" + at);
            Guid[] players;
            Guid match = Guid.NewGuid(), escrow = Guid.NewGuid();
            DiceMatchResult result;
            using (var host = OpenDiceWorld(world))
            {
                players = SeedDicePlayers(host);
                Assert(host.Economy.TryFundDiceMatch(match, escrow, 1, 0, 40, players, DiceUtc), "fund");
                result = DiceResult(match, escrow, players, 40);
                if (at == "after-append")
                {
                    host.Wal.AfterFrameFlushForTest = () => throw new InvalidOperationException("process death after flush");
                    ExpectWalFence(() => host.Economy.FinishDiceMatch(result, DiceUtc));
                    Assert(DiceCoins(host, players[0]) == 60 && host.Economy.HasUnsettledDiceEscrow() && host.RequiresStorageRecovery,
                        "an uncertain write publishes no success");
                    ExpectWalFence(() => host.Economy.GetDiceHistory());
                }
                else if (at != "before-append")
                    Assert(host.Economy.FinishDiceMatch(result, DiceUtc).Status == DiceMatchStatus.Recorded, "finish");
                if (at == "after-checkpoint") host.ExecuteAdminCommand("save");
                host.SimulateCrashDispose();
            }
            bool paid = at != "before-append";
            string cut = null;
            for (int restart = 0; restart < 3; restart++)
                using (var host = OpenDiceWorld(world))
                {
                    Assert(DiceCoins(host, players[0]) == (paid ? 140 : 100) && DiceCoins(host, players[1]) == (paid ? 60 : 100) &&
                        !host.Economy.HasUnsettledDiceEscrow() && host.Economy.GetDiceHistory().Count == (paid ? 1 : 0),
                        at + ": restart " + restart + " applies the closing decision exactly once");
                    var repeat = host.Economy.FinishDiceMatch(result, DiceUtc);
                    Assert(repeat.Status == (paid ? DiceMatchStatus.AlreadyRecorded : DiceMatchStatus.Conflict),
                        at + ": a late result after a refund cannot pay, a repeat returns the original");
                    Assert(cut == null || cut == DiceCut(host.Database), at + ": restarts converge");
                    cut = DiceCut(host.Database);
                    host.SimulateCrashDispose();
                }
        }
    }

    private static void TestDicePartialPayout(string root)
    {
        string world = NewPlayableWorld(root, "dice-partial");
        Guid[] players;
        Guid match = Guid.NewGuid();
        string cut;
        long Total(WorldServerHost h) => h.Database.Players.Values.Sum(p => (long)p.Currencies[0] + p.PersonalReserve[0]) +
            h.Database.Crews.Values.Sum(c => (long)c.Treasury[0]) + h.Economy.DiceObligation(0);
        using (var host = OpenDiceWorld(world))
        {
            players = SeedDicePlayers(host, 3);
            Guid escrow = Guid.NewGuid();
            Assert(host.Economy.TryFundDiceMatch(match, escrow, 0, 0, 10, players, DiceUtc), "fund");
            Assert(host.Economy.ApplyBalanceAdjustment(players[0], Guid.NewGuid(), 0, int.MaxValue - 90, DiceUtc).Status ==
                (byte)OperationReceiptStatus.Applied, "fill the first winner's wallet");
            long total = Total(host);
            var tie = DiceResult(match, escrow, players, 10, mode: 0);
            for (int i = 0; i < 3; i++) tie.Seats[i].Scores = i < 2 ? new[] { 10, 10, 10 } : new[] { 3, 3, 3 };
            Assert(host.Economy.FinishDiceMatch(tie, DiceUtc).Status == DiceMatchStatus.Recorded, "a blocked wallet does not block the result");
            Assert(DiceCoins(host, players[0]) == int.MaxValue && DiceCoins(host, players[1]) == 105 && Total(host) == total &&
                host.Economy.DiceObligation(0) == 15 && host.Economy.GetDiceHistory().Count == 1, "one share paid, one still owed");
            Assert(host.Economy.FinishDiceMatch(tie, DiceUtc).Status == DiceMatchStatus.AlreadyRecorded &&
                !host.Economy.RecoverDiceEscrows(refundOpen: true, DiceUtc) && Total(host) == total, "retries without room pay nothing");
            host.SimulateCrashDispose();
        }
        using (var host = OpenDiceWorld(world, writer: false))
        {
            long total = Total(host);
            Assert(host.Economy.DiceObligation(0) == 15, "the remainder is durable");
            Assert(host.Economy.ApplyBalanceAdjustment(players[0], Guid.NewGuid(), 0, -100, DiceUtc).Status ==
                (byte)OperationReceiptStatus.Applied, "make room");
            string history = Convert.ToHexString(host.Database.Sidecars[DiceMatchStore.HistoryKey]);
            string ledger = Convert.ToHexString(host.Database.Sidecars[DiceMatchStore.LedgerKey]);
            Assert(host.Economy.RecoverDiceEscrows(refundOpen: false, DiceUtc) && DiceCoins(host, players[0]) == int.MaxValue - 85 &&
                Total(host) == total - 100 && host.Economy.DiceObligation(0) == 0, "the remainder is paid once");
            Assert(history == Convert.ToHexString(host.Database.Sidecars[DiceMatchStore.HistoryKey]) &&
                ledger == Convert.ToHexString(host.Database.Sidecars[DiceMatchStore.LedgerKey]), "a remainder creates no second match");
            cut = DiceCut(host.Database);
            host.SimulateCrashDispose();
        }
        using (var host = OpenDiceWorld(world, writer: false))
        {
            Assert(DiceCut(host.Database) == cut && !host.Economy.RecoverDiceEscrows(refundOpen: true, DiceUtc), "remainder replay");

            // One treasury pays both seats, a member switches crews, then the treasury disappears.
            var crew = new CrewRecord { CrewId = Guid.NewGuid(), IsExplicitTeam = true, UseSharedTreasury = true };
            crew.MemberPlayerIds.AddRange(players.Take(2));
            crew.Treasury[0] = 50;
            host.Database.Crews[crew.CrewId] = crew;
            foreach (Guid p in players.Take(2)) host.Database.Players[p].CrewId = crew.CrewId;
            host.ExecuteAdminCommand("save");
            long total = Total(host);
            var pair = players.Take(2).ToArray();
            Guid m = Guid.NewGuid(), e = Guid.NewGuid();
            Assert(host.Economy.TryFundDiceMatch(m, e, 0, 0, 20, pair, DiceUtc) && crew.Treasury[0] == 10 && Total(host) == total, "both seats share a wallet");
            host.Database.Players[pair[1]].CrewId = Guid.Empty;
            var both = DiceResult(m, e, pair, 20, mode: 0);
            foreach (var s in both.Seats) s.Scores = new[] { 5, 5, 5 };
            Assert(host.Economy.FinishDiceMatch(both, DiceUtc).Status == DiceMatchStatus.Recorded && crew.Treasury[0] == 50 && Total(host) == total,
                "a tie returns both shares to the wallet that paid");
            host.SimulateCrashDispose();
        }
    }

    private static void TestDiceDedupWindow(string root)
    {
        string world = NewPlayableWorld(root, "dice-window");
        using var host = OpenDiceWorld(world);
        var players = SeedDicePlayers(host);
        Guid match = Guid.NewGuid(), escrow = Guid.NewGuid();
        Assert(host.Economy.TryFundDiceMatch(match, escrow, 1, 0, 10, players, DiceUtc), "fund");
        var paid = DiceResult(match, escrow, players, 10);
        Assert(host.Economy.FinishDiceMatch(paid, DiceUtc).Status == DiceMatchStatus.Recorded, "finish");
        // Fill the visible history through the codec: one durable append per row is only slower.
        void Push(int count)
        {
            var db = host.Database;
            for (int i = 0; i < count; i++) DiceMatchStore.Append(db, DiceResult(Guid.NewGuid(), Guid.Empty, players), db.LastOperationId);
        }
        Push(DiceMatchStore.MaxHistory);
        Assert(host.Economy.GetDiceHistory().Count == DiceMatchStore.MaxHistory && host.Economy.GetDiceHistory().All(m => m.MatchId != match), "the row left the slate");
        string cut = DiceCut(host.Database);
        Assert(host.Economy.FinishDiceMatch(paid, DiceUtc).Status == DiceMatchStatus.AlreadyRecorded && DiceCut(host.Database) == cut,
            "the visible limit does not shorten payout protection");

        // Beyond the receipt window no open escrow carries this match, so there is nothing a repeat could pay from.
        DiceMatchStore.FillLedgerForTest(host.Database);
        var historical = host.Economy.GetDiceHistory().First();
        string visibleCut = DiceCut(host.Database);
        ulong visibleOp = host.Database.LastOperationId;
        var repeated = host.Economy.FinishDiceMatch(historical, DiceUtc);
        Assert(repeated.Status == DiceMatchStatus.AlreadyRecorded && repeated.OperationId == 0 &&
            host.Economy.GetDiceHistory().Count(x => x.MatchId == historical.MatchId) == 1, "history-only evidence does not invent an operation ID or add a row");
        historical.Seats[0].Scores[0] = 0;
        historical.Seats[1].Scores[0] = 1;
        Assert(host.Economy.FinishDiceMatch(historical, DiceUtc).Status == DiceMatchStatus.Conflict &&
            !host.Economy.TryFundDiceMatch(historical.MatchId, Guid.NewGuid(), 1, 0, 5, players, DiceUtc) &&
            host.Database.LastOperationId == visibleOp && DiceCut(host.Database) == visibleCut,
            "an evicted receipt cannot be used to replace a result or fund its match again while it remains on the slate");
        Assert(!host.Economy.TryGetDiceMatch(match, out _), "the receipt itself has aged out");
        cut = DiceCut(host.Database);
        ulong op = host.Database.LastOperationId;
        Assert(host.Economy.FinishDiceMatch(paid, DiceUtc).Status == DiceMatchStatus.Refused &&
            DiceCut(host.Database) == cut && host.Database.LastOperationId == op, "an ancient repeat pays nothing and writes nothing");
        Guid next = Guid.NewGuid();
        Assert(host.Economy.FinishDiceMatch(DiceResult(next, Guid.Empty, players), DiceUtc).Status == DiceMatchStatus.Recorded &&
            host.Economy.TryGetDiceMatch(next, out _), "a full window keeps accepting matches");
        host.ExecuteAdminCommand("save");
        cut = DiceCut(host.Database);
        host.SimulateCrashDispose();
        using var reopened = OpenDiceWorld(world, writer: false);
        Assert(DiceCut(reopened.Database) == cut, "a full window survives a checkpoint");
        reopened.SimulateCrashDispose();
    }

    private static void TestDiceHistoryCapacity(string root)
    {
        string world = NewPlayableWorld(root, "dice-capacity");
        using var host = OpenDiceWorld(world);
        var players = SeedDicePlayers(host);
        int fillers = 0;
        void Fill()
        {
            while (CheckpointWriter.HasSidecarRoom(host.Database, 1))
                host.Database.Sidecars.Add("capacity-fixture-" + fillers++, Array.Empty<byte>());
        }
        void MakeRoom(int count)
        {
            for (int i = 0; i < count; i++) Assert(host.Database.Sidecars.Remove("capacity-fixture-" + --fillers), "remove only a fixture row");
        }
        // A live gate can temporarily refuse the first recording even before the world's irreversible marker exists.
        host.Wal.BindDurableCommandGate(() => false, () => host.Database.RequiredDurableFeatures);
        ulong ordinary = host.Database.LastOperationId;
        Assert(host.Economy.FinishDiceMatch(DiceResult(Guid.NewGuid(), Guid.Empty, players), DiceUtc).Status == DiceMatchStatus.Refused &&
            !DiceMatchStore.IsEnabled(host.Database) && host.Database.LastOperationId == ordinary,
            "paused election is a refusal, not a successful unrecorded game");
        host.Wal.BindDurableCommandGate(() => true, () => host.Database.RequiredDurableFeatures, settlementGate: () => false);
        Assert(host.Economy.FinishDiceMatch(DiceResult(Guid.NewGuid(), Guid.Empty, players), DiceUtc).Status == DiceMatchStatus.Refused &&
            DiskMarker(world) == DedicatedWorldProfile.RequiredFeatures && host.Database.LastOperationId == ordinary,
            "an unavailable settlement gate is detected before publishing the irreversible marker");
        host.Wal.BindDurableCommandGate(() => true, () => host.Database.RequiredDurableFeatures);
        Fill();
        uint table = StartDice(host.Dice, players, 1, 0);
        ulong cut = host.Database.LastOperationId;
        bool refused = PlayDice(host.Dice, table, players, stopOnRefusal: true) == null;
        Assert(refused && !DiceMatchStore.IsEnabled(host.Database) && host.Database.LastOperationId == cut &&
            host.Dice.BuildStateForViewer(table, players[0]).Phase != (byte)DicePhase.Completed,
            "a refused free result stays pending and does not elect an irreversible format");
        foreach (var request in new[] { DiceReq(table, DiceAction.Remove), DiceReq(table, DiceAction.Rematch), DiceReq(0, DiceAction.Place) })
            Assert(!host.Dice.HandleRequest(players[0], 100, "", 1, request, DiceUtc, out _), "cannot replace or remove a pending result");
        Assert(!host.Dice.AdminCloseTable(table, DiceUtc, out _, out var refunded) && refunded.Count == 0 &&
            host.Dice.GetBubbleTableIds(1).Contains(table), "admin close cannot bypass the retry or drop the table");
        MakeRoom(2); // the durable feature marker is an existing entry; no escrow is required for a free game
        Assert(host.Dice.AdvanceTables(0, DiceUtc + 1000)?.Count == 1 && host.Economy.GetDiceHistory().Count == 1 &&
            !host.Database.Sidecars.ContainsKey(EconomyEngine.DiceEscrowKey), "retry creates the two history entries, not escrow");
        Fill();
        Assert(host.Economy.FinishDiceMatch(DiceResult(Guid.NewGuid(), Guid.Empty, players), DiceUtc).Status == DiceMatchStatus.Recorded,
            "a free match at capacity replaces existing history and requires no new sidecar");
        Guid match = Guid.NewGuid(), escrow = Guid.NewGuid();
        cut = host.Database.LastOperationId;
        Assert(!host.Economy.TryFundDiceMatch(match, escrow, 1, 0, 5, players, DiceUtc) && host.Database.LastOperationId == cut &&
            players.All(p => DiceCoins(host, p) == 100), "new stakes must have space for escrow before a debit");
        MakeRoom(1);
        Assert(host.Economy.TryFundDiceMatch(match, escrow, 1, 0, 5, players, DiceUtc), "reserve the last slot for held money");
        Fill();
        Assert(host.Economy.FinishDiceMatch(DiceResult(match, escrow, players, 5), DiceUtc).Status == DiceMatchStatus.Recorded &&
            !host.Economy.HasUnsettledDiceEscrow() && players.Sum(p => DiceCoins(host, p)) == 200,
            "pay an accepted stake even when no new sidecar fits");
        host.SimulateCrashDispose();
    }

    private static void TestDiceLegacyEscrow(string root)
    {
        string world = NewPlayableWorld(root, "dice-legacy");
        Guid[] players;
        Guid legacy = Guid.NewGuid();
        using (var host = OpenDiceWorld(world, writer: false))
        {
            players = SeedDicePlayers(host, 3);
            Assert(host.Economy.TryFundDiceMatch(Guid.NewGuid(), legacy, 0, 0, 10, players, DiceUtc), "a released world funds without a link");
            // Promotion while a DES1 obligation is open: the entry is carried over, still unlinked.
            host.Economy.DiceMatchWriterEnabled = true;
            Assert(host.Economy.FinishDiceMatch(DiceResult(Guid.NewGuid(), Guid.Empty, players), DiceUtc).Status == DiceMatchStatus.Recorded, "promote");
            Assert(host.Economy.DiceObligation(0) == 30, "the old obligation is kept");
            host.SimulateCrashDispose();
        }
        string cut;
        using (var host = OpenDiceWorld(world, writer: false))
        {
            Assert(players.All(p => DiceCoins(host, p) == 100) && host.Economy.GetDiceHistory().Count == 1 &&
                !host.Economy.HasUnsettledDiceEscrow(), "restart refunds the old stakes and invents no match");
            cut = DiceCut(host.Database);
            host.SimulateCrashDispose();
        }
        using (var host = OpenDiceWorld(world, writer: false))
        {
            Assert(DiceCut(host.Database) == cut, "legacy refund replays once");
            host.SimulateCrashDispose();
        }
    }

    private static void TestDiceDamagedStorage(string root)
    {
        string world = NewPlayableWorld(root, "dice-damage");
        Guid[] players;
        Guid openMatch = Guid.NewGuid(), done = Guid.NewGuid();
        WalRecord finish;
        using (var host = OpenDiceWorld(world))
        {
            players = SeedDicePlayers(host);
            Guid e = Guid.NewGuid();
            Assert(host.Economy.TryFundDiceMatch(done, e, 1, 0, 10, players, DiceUtc) &&
                host.Economy.FinishDiceMatch(DiceResult(done, e, players, 10), DiceUtc).Status == DiceMatchStatus.Recorded &&
                host.Economy.TryFundDiceMatch(openMatch, Guid.NewGuid(), 0, 0, 10, players, DiceUtc), "seed");
            host.SimulateCrashDispose();
        }
        finish = WalJournal.ScanReadOnly(world, 0, out _).Last(r => r.OpKind == (ushort)WalOpKind.DiceMatchV1 && r.Facts[1] == 2);

        void Refused(string name, string damaged)
        {
            var before = M4FileSnapshot(damaged);
            AssertLayoutRefused(() => { using var h = M5OrdinaryStartup(damaged).Open(new NullTransport()); });
            var after = M4FileSnapshot(damaged);
            string diff = string.Join(", ", before.Keys.Union(after.Keys).Where(k => k != "world.lock" && before.GetValueOrDefault(k) != after.GetValueOrDefault(k)));
            Assert(diff == "", name + ": refusal changes no file: " + diff);
        }
        int n = 0;
        string Copy()
        {
            string to = Path.Combine(root, "dd" + n++);
            CopyLayoutDirectory(world, to);
            return to;
        }
        void Checkpoint(string name, Action<WorldDatabase> damage)
        {
            string copy = Copy();
            using (var host = OpenDiceWorld(copy))
            {
                Assert(host.Economy.TryFundDiceMatch(Guid.NewGuid(), Guid.NewGuid(), 0, 0, 10, players, DiceUtc), "open stakes");
                damage(host.Database);
                host.ExecuteAdminCommand("save");
                host.SimulateCrashDispose();
            }
            Refused(name, copy);
        }
        const string L = DiceMatchStore.LedgerKey, H = DiceMatchStore.HistoryKey, E = "dice_escrow";
        void Edit(WorldDatabase db, string key, Func<byte[], byte[]> f) => db.Sidecars[key] = f((byte[])db.Sidecars[key].Clone());
        foreach (string key in new[] { L, H, E })
        {
            Checkpoint(key + " unknown version", db => Edit(db, key, b => { b[0] = 0x39; return b; }));
            Checkpoint(key + " truncated", db => Edit(db, key, b => b.Take(b.Length - 1).ToArray()));
            Checkpoint(key + " trailing byte", db => Edit(db, key, b => b.Append((byte)0).ToArray()));
            Checkpoint(key + " count", db => Edit(db, key, b => { b[7] = 0x7f; return b; }));
        }
        Checkpoint("second stakes entry cut short", db => Edit(db, E, b =>
        {
            // Three announced entries, one of five claims: the size estimate passes and the second entry is missing.
            b[4] = 3;
            b[8 + 35] = 5;
            var claims = Enumerable.Range(0, 5).SelectMany(_ => Guid.NewGuid().ToByteArray().Concat(new byte[16]).Concat(BitConverter.GetBytes(10)));
            return b.Take(8 + 36).Concat(claims).ToArray();
        }));
        Checkpoint("stakes claim count", db => Edit(db, E, b => { b[8 + 35] = 5; return b.Concat(Guid.NewGuid().ToByteArray()).ToArray(); }));
        Checkpoint("missing history", db => db.Sidecars.Remove(H));
        Checkpoint("missing ledger", db => db.Sidecars.Remove(L));
        Checkpoint("open linked stakes with neither section", db => { db.Sidecars.Remove(L); db.Sidecars.Remove(H); });
        Checkpoint("empty ledger under a history", db => Edit(db, L, b => { Array.Clear(b, 4, 4); return b.Take(8).ToArray(); }));
        Checkpoint("ledger digest conflict", db => Edit(db, L, b => { b[8 + 20] ^= 1; return b; }));
        Checkpoint("history name length", db => Edit(db, H, b => { b[75] = b[76] = b[77] = b[78] = 0xff; b[79] = 0x0f; return b; }));
        Checkpoint("repeated ledger entry", db => Edit(db, L, b => { b[4]++; return b.Concat(b.Skip(8).Take(57)).ToArray(); }));
        Checkpoint("feature stamp removed", db => db.Sidecars[DurableWorldLayout.FeatureSidecar] =
            DurableWorldLayout.Encode(DedicatedWorldProfile.RequiredFeatures));
        Checkpoint("closed match with open stakes", db => Edit(db, E, b =>
        {
            Buffer.BlockCopy(done.ToByteArray(), 0, b, 8 + 18, 16); // the first entry's match link
            return b;
        }));

        void Journal(string name, Func<byte[], byte[]> facts)
        {
            string copy = Copy();
            CheckpointWriter.TryLoadLatestValidReadOnly(copy, out _, out _, out var manifest);
            using (var raw = new WalJournal(copy))
            {
                raw.OpenAndScan(manifest.LastOperationId, out _);
                raw.BindDurableCommandGate(() => true, () => DicePlayable);
                raw.Append(new WalRecord { OpKind = finish.OpKind, ClientRequestGuid = Guid.NewGuid(), UtcMs = 1, Facts = facts((byte[])finish.Facts.Clone()) });
            }
            Refused(name, copy);
        }
        Journal("the same result again", b => b);
        Journal("facts version", b => { b[0] = 2; return b; });
        Journal("facts action", b => { b[1] = 9; return b; });
        Journal("facts truncated", b => b.Take(b.Length - 3).ToArray());
        Journal("facts trailing", b => b.Append((byte)0).ToArray());

        // Stakes of an open match may leave the set only together with the result of that match.
        string played = NewPlayableWorld(root, "dice-swap");
        Guid swap = Guid.NewGuid(), swapEscrow = Guid.NewGuid();
        Guid[] pair;
        using (var host = OpenDiceWorld(played))
        {
            pair = SeedDicePlayers(host);
            Assert(host.Economy.TryFundDiceMatch(swap, swapEscrow, 1, 0, 10, pair, DiceUtc), "seed swap");
            host.SimulateCrashDispose();
        }
        string silent = Path.Combine(root, "dice-swap-silent"), foreign = Path.Combine(root, "dice-swap-foreign");
        CopyLayoutDirectory(played, silent);
        CopyLayoutDirectory(played, foreign);
        CheckpointWriter.TryLoadLatestValidReadOnly(played, out var swapDb, out _, out var swapManifest);
        byte[] Payout(byte action, DiceMatchResult result, Guid? recipient = null) => WalFactsCodec.EncodeFacts(w =>
        {
            w.Write((byte)1);
            w.Write(action);
            w.Write(8); // an empty DES2 set: every stake is gone
            w.Write(0x44455332u);
            w.Write(0);
            w.Write((byte)0);
            w.Write((byte)1);
            w.Write((recipient ?? pair[1]).ToByteArray());
            w.Write((byte)0);
            w.Write(110);
            if (result != null) DiceMatchStore.Write(w, result);
        });
        foreach (var (copy, facts) in new[] { (silent, Payout(3, null)), (foreign, Payout(2, DiceResult(Guid.NewGuid(), Guid.Empty, pair))) })
        {
            using (var raw = new WalJournal(copy))
            {
                raw.OpenAndScan(swapManifest.LastOperationId, out _);
                raw.BindDurableCommandGate(() => true, () => DicePlayable);
                raw.Append(new WalRecord { OpKind = finish.OpKind, ClientRequestGuid = Guid.NewGuid(), UtcMs = 1, Facts = facts });
            }
            Refused("stakes paid without their own result", copy);
        }

        // A newer, honest settlement is not evidence that the underlying checkpoint retained every older result.
        string missingBase = NewPlayableWorld(root, "dice-missing-base");
        Guid[] basePlayers;
        Guid pendingMatch = Guid.NewGuid(), pendingEscrow = Guid.NewGuid();
        using (var host = OpenDiceWorld(missingBase))
        {
            basePlayers = SeedDicePlayers(host);
            Assert(host.Economy.FinishDiceMatch(DiceResult(Guid.NewGuid(), Guid.Empty, basePlayers), DiceUtc).Status == DiceMatchStatus.Recorded &&
                host.Economy.TryFundDiceMatch(pendingMatch, pendingEscrow, 1, 0, 10, basePlayers, DiceUtc), "a previous result and an open stake");
            host.Database.Sidecars.Remove(L);
            host.Database.Sidecars.Remove(H);
            host.ExecuteAdminCommand("save");
            host.SimulateCrashDispose();
        }
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(missingBase, out var damagedBase, out _, out var damagedManifest),
            "fixture has a structurally valid but semantically incomplete checkpoint");
        using (var raw = new WalJournal(missingBase))
        {
            raw.OpenAndScan(damagedManifest.LastOperationId, out _);
            raw.BindDurableCommandGate(() => true, () => DicePlayable);
            raw.Append(new WalRecord { OpKind = finish.OpKind, ClientRequestGuid = Guid.NewGuid(), UtcMs = DiceUtc,
                Facts = Payout(2, DiceResult(pendingMatch, pendingEscrow, basePlayers, 10, winner: 1), basePlayers[1]) });
        }
        Refused("a valid later Finish must not mask missing checkpoint history on startup", missingBase);
        AssertLayoutRefused(() => PortableWorldTransfer.ReadSnapshot(missingBase, new ServerConfig { WorldId = damagedBase.WorldId }));

        // A torn last frame is an ordinary interrupted append: the decision before it stands.
        string torn = NewPlayableWorld(root, "dice-torn");
        Guid m = Guid.NewGuid(), escrow = Guid.NewGuid();
        using (var host = OpenDiceWorld(torn))
        {
            players = SeedDicePlayers(host);
            Assert(host.Economy.TryFundDiceMatch(m, escrow, 1, 0, 10, players, DiceUtc) &&
                host.Economy.FinishDiceMatch(DiceResult(m, escrow, players, 10), DiceUtc).Status == DiceMatchStatus.Recorded, "seed torn");
            host.SimulateCrashDispose();
        }
        string segment = Directory.GetFiles(Path.Combine(torn, "operations")).Where(f => new FileInfo(f).Length > 0)
            .OrderBy(f => f, StringComparer.Ordinal).Last();
        using (var file = new FileStream(segment, FileMode.Open)) file.SetLength(file.Length - 5);
        using (var host = OpenDiceWorld(torn, writer: false))
        {
            Assert(players.All(p => DiceCoins(host, p) == 100) && host.Economy.GetDiceHistory().Count == 0 &&
                host.Economy.TryGetDiceMatch(m, out var r) && r.Outcome == DiceMatchOutcome.Cancelled, "a torn result refunds the durable stakes");
            host.SimulateCrashDispose();
        }
    }

    private static void TestDiceHistoryView(string root)
    {
        const uint a = 81, b = 82, watcher = 83;
        foreach (bool enabled in new[] { false, true })
        {
            var wire = new ModApiSmokeTransport();
            using var host = M5OrdinaryStartup(NewPlayableWorld(root, "dice-history-" + enabled)).Open(wire);
            host.Economy.DiceMatchWriterEnabled = enabled;
            host.Tick(50);
            var mod = MakeModRec(V5Guid, ModRequirementPolicy.ClientOptional);
            mod.Flags |= ModWorldOperationWire.RegistrationFlag | ModScopeWire.ScopeAwareRegistration;
            using var recipe = host.Economy.RegisterModWorldRecipe(mod.ModId, mod.SchemaVersion, _ => null);
            foreach (uint sid in new[] { a, b, watcher }) AdmitOwnedWorldMod(host, wire, sid, IdentityCrypto.GenerateIdentity(), mod);
            long step = 1000;
            for (int i = 0; i < 16; i++, step += 250) host.StepClustering(step, forceRun: true);
            uint request = 0;
            string Text(uint sid) => wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<DiceJournalMsg>().LastOrDefault()?.Text;
            void Send(uint sid, DiceRequestMsg q) { q.RequestId = ++request; q.X = 15; SendModWireMsg(host, sid, q); }
            wire.Sent.Clear();
            Send(a, DiceReq(0, DiceAction.RequestBaseline));
            Assert(Text(a) == (enabled ? "No recorded matches yet." : null), "an unsupported world says nothing; a supported empty one says so: " + enabled + " " + Text(a));

            Send(a, DiceReq(0, DiceAction.Place));
            var ids = new[] { host.Sessions.ById[a].PlayerId, host.Sessions.ById[b].PlayerId };
            uint table = host.Dice.ListTables().Single().TableId;
            Send(a, DiceReq(table, DiceAction.Join));
            Send(b, DiceReq(table, DiceAction.Join));
            Send(a, DiceReq(table, DiceAction.SetMode, mask: 1));
            Send(a, DiceReq(table, DiceAction.Ready));
            Send(b, DiceReq(table, DiceAction.Ready));
            wire.Sent.Clear();
            PlayDice(host.Dice, table, ids);
            Assert(Text(a) == null, "history follows the durable result, in the host's own tick");
            host.Tick(50);
            if (enabled)
                Assert(Text(a).StartsWith("Completed matches: 1") && Text(a) == Text(b) && Text(a).Contains(" won"), "both players read the result");
            else Assert(Text(a) == null && Text(b) == null, "no history without storage");
            Assert(Text(watcher) == null, "a bystander is not sent other players' results");
            Send(watcher, DiceReq(0, DiceAction.RequestBaseline));
            Assert(Text(watcher) == (enabled ? "No recorded matches yet." : null), "a bystander's own history is empty");
            if (enabled)
            {
                // RequestBaseline is also used to resync after reconnect. Exercise the host transport, not just
                // the table projection: a pending second result must not replace the first game's durable journal.
                Send(a, DiceReq(table, DiceAction.Rematch));
                Send(a, DiceReq(table, DiceAction.Ready));
                Send(b, DiceReq(table, DiceAction.Ready));
                uint[] sessions = { a, b, watcher };
                byte[] Bytes(DiceStateMsg view)
                {
                    var writer = new LiteNetLib.Utils.NetDataWriter(); view.Serialize(writer); return writer.CopyData();
                }
                byte[][] expected = null;
                bool SendAction(Guid actor, DiceRequestMsg q)
                {
                    uint sid = actor == ids[0] ? a : b;
                    Send(sid, q);
                    return !wire.Sent.Any(p => p.SessionId == sid && p.Msg is DiceResultMsg r && r.RequestId == q.RequestId &&
                        r.Result == DiceResultKind.ResyncNeeded);
                }
                host.Wal.BindDurableCommandGate(() => false, () => host.Database.RequiredDurableFeatures);
                bool refused = PlayDice(host.Dice, table, ids, () => expected = sessions.Select(sid =>
                    Bytes(host.Dice.BuildStateForViewer(table, host.Sessions.ById[sid].PlayerId))).ToArray(),
                    stopOnRefusal: true, sendAction: SendAction) == null;
                Assert(refused && expected != null, "second free match is awaiting its commit");
                wire.Sent.Clear();
                for (int i = 0; i < sessions.Length; i++)
                {
                    uint sid = sessions[i];
                    Send(sid, DiceReq(0, DiceAction.RequestBaseline));
                    var sent = wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).ToArray();
                    Assert(sent.OfType<DiceBaselineMsg>().Single().Tables.Contains(table) &&
                        Bytes(sent.OfType<DiceStateMsg>().Single(s => s.TableId == table)).SequenceEqual(expected[i]) &&
                        (sid == watcher ? Text(sid) == "No recorded matches yet." : Text(sid)?.StartsWith("Completed matches: 1") == true),
                        "every wire baseline names its table but never exposes an unsettled result or another player's private hand");
                }
                host.Wal.BindDurableCommandGate(() => true, () => host.Database.RequiredDurableFeatures);
                Assert(host.Dice.AdvanceTables(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000)?.Count == 1 &&
                    host.Economy.GetDiceHistory().Count == 2,
                    "the result becomes visible following one accepted retry");
            }
            host.SimulateCrashDispose();
        }
    }

    private static string TransferDiceWorld(string root, string source, string worldId, string key, StoppedWorldPackPreparation.TargetShell shell)
    {
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(source, out _, out _, out var current), "stopped source");
        string fingerprint = current.DurableFingerprint(), dest;
        Guid delivery;
        using (var area = StoppedWorldPackDeliveryArea.CreateUnder(root))
        {
            dest = Path.Combine(area.DirectoryPath, Guid.Parse(worldId).ToString("N"));
            using var prepare = StoppedWorldPackPreparation.CreateVerifiedStage(source, area.CreateEmptyStage(), dest, shell, fingerprint, key);
            delivery = prepare.DeliverFenced(area, prepare.Preview);
        }
        using (var retire = StoppedWorldPackRetirement.Prepare(source, dest, delivery, fingerprint, key)) retire.Retire(retire.Preview);
        using (var activate = StoppedWorldPackActivation.Prepare(source, dest, delivery, fingerprint, key)) activate.Activate(activate.Preview);
        return dest;
    }

    private static void TestDiceTransfers(string parent)
    {
        string root = Path.Combine(parent, "dt");
        Directory.CreateDirectory(root);
        string key = M4LocalOwner(root, out _);
        var choice = EmbeddedOwnedWorld.SelectNew(Path.Combine(root, "worlds"), key);
        string worldId = choice.WorldId, source = choice.WorldDirectory;
        Guid[] players;
        Guid match = Guid.NewGuid(), escrow = Guid.NewGuid();
        DiceMatchResult paid;
        string cut;
        void Stop(WorldServerHost host) => Assert(host.TryFinalizeShutdown(out var error), "stop: " + error);
        // A marker published just before a crash travels ahead of the checkpoint, in either shell.
        var ahead = EmbeddedOwnedWorld.SelectNew(Path.Combine(root, "ahead"), key);
        using (var host = PlayableWorldStartup.PrepareEmbedded(ahead.WorldDirectory, PlayableWorldSelection.ForOwnedWorld(ahead)).Open(new NullTransport()))
        {
            Stop(host);
        }
        using (var host = PlayableWorldStartup.PrepareEmbedded(ahead.WorldDirectory, PlayableWorldSelection.ForOwnedWorld(
            EmbeddedOwnedWorld.SelectCurrent(Path.GetDirectoryName(ahead.WorldDirectory), Guid.Parse(ahead.WorldId), key))).Open(new NullTransport()))
        {
            host.ExecuteAdminCommand("save");
            host.Checkpoints.FenceDiceMatches(host.Database);
            host.SimulateCrashDispose();
        }
        string aheadDedicated = TransferDiceWorld(root, ahead.WorldDirectory, ahead.WorldId, key, StoppedWorldPackPreparation.TargetShell.Dedicated);
        Assert(DiskMarker(aheadDedicated) == DicePlayable, "the leading fence is copied");
        using (var host = M5OrdinaryStartup(aheadDedicated).Open(new NullTransport())) Stop(host);
        using (var host = PlayableWorldStartup.PrepareEmbedded(source, PlayableWorldSelection.ForOwnedWorld(choice)).Open(new NullTransport()))
        {
            host.Economy.DiceMatchWriterEnabled = true;
            players = SeedDicePlayers(host);
            Assert(host.Economy.TryFundDiceMatch(match, escrow, 1, 0, 10, players, DiceUtc), "fund");
            paid = DiceResult(match, escrow, players, 10);
            host.ExecuteAdminCommand("save");
            host.SimulateCrashDispose();
        }
        // Open stakes: both transfer readers refuse and leave the source as it is.
        var before = M4FileSnapshot(source);
        try
        {
            TransferDiceWorld(root, source, worldId, key, StoppedWorldPackPreparation.TargetShell.Dedicated);
            throw new Exception("a world with open stakes was transferred");
        }
        catch (InvalidDataException) { }
        Assert(M4SameFiles(source, before), "refusing the transfer does not touch the source");
        string text;
        using (var host = PlayableWorldStartup.PrepareEmbedded(source, PlayableWorldSelection.ForOwnedWorld(
            EmbeddedOwnedWorld.SelectCurrent(Path.GetDirectoryName(source), Guid.Parse(worldId), key))).Open(new NullTransport()))
        {
            Assert(players.All(p => DiceCoins(host, p) == 100), "the interrupted match is refunded");
            Guid e = Guid.NewGuid(), m = Guid.NewGuid();
            Assert(host.Economy.TryFundDiceMatch(m, e, 1, 0, 10, players, DiceUtc), "fund again");
            paid = DiceResult(m, e, players, 10);
            Assert(host.Economy.FinishDiceMatch(paid, DiceUtc).Status == DiceMatchStatus.Recorded, "finish");
            text = host.Economy.BuildDiceHistoryText(players[0]);
            Stop(host);
            cut = DiceCut(host.Database);
        }
        void Check(WorldServerHost host, string where)
        {
            Assert(DiceCut(host.Database) == cut && host.Economy.BuildDiceHistoryText(players[0]) == text &&
                host.Database.WorldId == worldId, where + ": balances, receipts and history arrive unchanged");
            Assert(host.Economy.FinishDiceMatch(paid, DiceUtc).Status == DiceMatchStatus.AlreadyRecorded && DiceCut(host.Database) == cut,
                where + ": a repeat is still known");
        }
        string dedicated = TransferDiceWorld(root, source, worldId, key, StoppedWorldPackPreparation.TargetShell.Dedicated);
        Assert(DiskMarker(dedicated) == DicePlayable, "the fence travels with the world");
        using (var host = M5OrdinaryStartup(dedicated).Open(new NullTransport()))
        {
            Check(host, "Dedicated");
            var dice = new ServerDiceEngine(host.Economy, seed: 9);
            PlayDice(dice, StartDice(dice, players, 0, 5), players);
            Assert(host.Economy.GetDiceHistory().Count == 2, "a promoted world keeps recording without the local switch");
            text = host.Economy.BuildDiceHistoryText(players[0]);
            Stop(host);
            cut = DiceCut(host.Database);
        }
        string embedded = TransferDiceWorld(root, dedicated, worldId, key, StoppedWorldPackPreparation.TargetShell.Embedded);
        using (var host = PlayableWorldStartup.PrepareEmbedded(embedded, PlayableWorldSelection.ForOwnedWorld(
            EmbeddedOwnedWorld.SelectCurrent(Path.GetDirectoryName(embedded), Guid.Parse(worldId), key))).Open(new NullTransport()))
        {
            Check(host, "Embedded");
            Stop(host);
        }
    }

    private static void TestDiceLiveWriteFault(string root)
    {
        foreach (byte mode in new byte[] { 0, 1 })
        {
            string world = NewPlayableWorld(root, "dice-live-fault-" + mode);
            Guid[] players;
            Guid match;
            using (var host = OpenDiceWorld(world))
            {
                players = SeedDicePlayers(host);
                var dice = new ServerDiceEngine(host.Economy, seed: 31);
                uint table = StartDice(dice, players, mode, 10);
                match = Guid.Parse(dice.BuildStateForViewer(table, players[0]).MatchId);
                host.Wal.AfterFrameFlushForTest = () => throw new InvalidOperationException("lost after flush");
                uint revision = 0;
                ExpectWalFence(() =>
                {
                    for (int i = 0; i < 2000; i++)
                    {
                        revision = dice.MaxRevision;
                        var s = dice.BuildStateForViewer(table, players[0]);
                        var q = s.Phase == (byte)DicePhase.AwaitRoll ? DiceReq(table, DiceAction.Roll) : s.Phase == (byte)DicePhase.Selecting
                            ? DiceReq(table, DiceAction.Bank) : s.Phase == (byte)DicePhase.LiarReveal ? DiceReq(table, DiceAction.LiarNext)
                            : s.LiarQuantity == 0 ? DiceReq(table, DiceAction.LiarBid, mask: 6, stake: 1) : DiceReq(table, DiceAction.LiarChallenge);
                        dice.HandleRequest(players[s.Seat], 0, "", 1, q, DiceUtc, out _);
                    }
                });
                Assert(dice.MaxRevision == revision && host.Economy.TakeDiceHistoryNotices().Length == 0 && players.All(p => DiceCoins(host, p) == 90),
                    "no new table state, history or payout is published for an uncertain result");
                host.SimulateCrashDispose();
            }
            using (var host = OpenDiceWorld(world, writer: false))
            {
                Assert(host.Economy.TryGetDiceMatch(match, out var r) && r.Outcome == DiceMatchOutcome.Completed &&
                    host.Economy.GetDiceHistory().Single().MatchId == match && players.Sum(p => DiceCoins(host, p)) == 200,
                    "the frame reached the disk, so the result and its payout stand together");
                host.SimulateCrashDispose();
            }
        }
    }

    private static void TestDiceRandomSettlement(string root)
    {
        string world = NewPlayableWorld(root, "dice-random");
        var random = new System.Random(20261222);
        WorldServerHost host = OpenDiceWorld(world);
        try
        {
            var players = SeedDicePlayers(host, 6, 500);
            var crew = new CrewRecord { CrewId = Guid.NewGuid(), IsExplicitTeam = true, UseSharedTreasury = true };
            crew.Treasury[0] = 400;
            crew.MemberPlayerIds.AddRange(players.Take(3));
            host.Database.Crews[crew.CrewId] = crew;
            foreach (Guid p in players.Take(3)) host.Database.Players[p].CrewId = crew.CrewId;
            host.ExecuteAdminCommand("save");
            long Total() => host.Database.Players.Values.Sum(p => (long)p.Currencies[0] + p.PersonalReserve[0]) +
                host.Database.Crews.Values.Sum(c => (long)c.Treasury[0]) + host.Economy.DiceObligation(0);
            long expected = Total();
            var open = new List<DiceMatchResult>();
            var closed = new List<DiceMatchResult>();
            int completed = 0, partial = 0;
            for (int step = 0; step < 400; step++)
            {
                int roll = random.Next(100);
                if (roll < 40)
                {
                    var seats = players.OrderBy(_ => random.Next()).Take(random.Next(2, 6)).ToArray();
                    byte mode = (byte)random.Next(2);
                    bool free = random.Next(4) == 0;
                    var m = DiceResult(Guid.NewGuid(), free ? Guid.Empty : Guid.NewGuid(), seats, free ? (byte)0 : (byte)random.Next(1, 60), mode: mode);
                    if (mode == 0) foreach (var s in m.Seats) s.Scores = new[] { random.Next(3, 6), 3, 3 };
                    else for (int i = 0, w = random.Next(seats.Length); i < seats.Length; i++) m.Seats[i].Scores = new[] { i == w ? 1 : 0, 0, 0 };
                    if (free || host.Economy.TryFundDiceMatch(m.MatchId, m.EscrowId, mode, 0, m.Stake, seats, DiceUtc)) open.Add(m);
                }
                else if (roll < 75 && open.Count > 0)
                {
                    var m = open[random.Next(open.Count)];
                    open.Remove(m);
                    if (random.Next(3) == 0)
                    {
                        m.Outcome = DiceMatchOutcome.Cancelled;
                        foreach (var s in m.Seats) s.Scores = new int[3];
                    }
                    else completed++;
                    long owed = host.Economy.DiceObligation(0) - (long)m.Stake * m.Seats.Length;
                    Assert(host.Economy.FinishDiceMatch(m, DiceUtc).Status == DiceMatchStatus.Recorded, "finish at step " + step);
                    if (host.Economy.DiceObligation(0) > owed) partial++;
                    closed.Add(m);
                }
                else if (roll < 85)
                {
                    // Push a wallet to its limit or relieve it: that is what turns payouts into remainders.
                    Guid p = players[random.Next(players.Length)];
                    int[] wallet = host.Economy.ResolveActiveWallet(host.Database.Players[p], out _);
                    int delta = wallet[0] > 1_000_000 ? 300 - wallet[0] : int.MaxValue - wallet[0] - random.Next(20);
                    if (host.Economy.ApplyBalanceAdjustment(p, Guid.NewGuid(), 0, delta, DiceUtc).Status == (byte)OperationReceiptStatus.Applied) expected += delta;
                }
                else if (roll < 92) host.Economy.RecoverDiceEscrows(refundOpen: false, DiceUtc);
                else if (closed.Count > 0)
                {
                    string cut = DiceCut(host.Database);
                    var m = closed[random.Next(closed.Count)];
                    Assert(host.Economy.FinishDiceMatch(m, DiceUtc + step).Status == DiceMatchStatus.AlreadyRecorded && DiceCut(host.Database) == cut, "repeat");
                }
                Assert(Total() == expected, "money is conserved at step " + step + ": " + Total() + " != " + expected);
                if (step % 40 != 39) continue;
                if (step % 80 == 79) host.ExecuteAdminCommand("save");
                string before = DiceCut(host.Database);
                bool noneOpen = open.All(m => m.EscrowId == Guid.Empty);
                host.SimulateCrashDispose();
                // Read-only replay reaches the same cut; then the live host refunds what was still open.
                host = OpenDiceWorld(world);
                if (noneOpen && host.Economy.DiceObligation(0) == 0) Assert(DiceCut(host.Database) == before, "replay at step " + step);
                Assert(Total() == expected, "restart conserves money at step " + step);
                foreach (var m in open.Where(m => m.EscrowId != Guid.Empty))
                    Assert(host.Economy.FinishDiceMatch(m, DiceUtc).Status == DiceMatchStatus.Conflict, "a match refunded by the restart cannot be won later");
                open.RemoveAll(m => m.EscrowId != Guid.Empty);
                Assert(host.Economy.GetDiceHistory().Count == Math.Min(completed, DiceMatchStore.MaxHistory), "one row per completed match at step " + step);
            }
            Assert(completed > 40 && partial > 3, "the sequence must reach payouts and remainders: " + completed + "/" + partial);
        }
        finally { host.SimulateCrashDispose(); }
    }

    private static void TestDiceOfflineReset(string root)
    {
        string world = NewPlayableWorld(root, "dice-offline-reset");
        Guid match = Guid.NewGuid();
        Guid[] players;
        ServerConfig config;
        using (var host = OpenDiceWorld(world))
        {
            players = SeedDicePlayers(host);
            config = host.Config;
            Assert(host.Economy.TryFundDiceMatch(match, Guid.NewGuid(), 0, 0, 10, players, DiceUtc), "fund");
            host.SimulateCrashDispose();
        }
        int code = WorldServerHost.RunOfflineResetPlayer(world, config, players[1].ToString("N"), out _, out string error);
        Assert(code == 0, "offline reset of a promoted world: " + error);
        Assert(DiskMarker(world) == DicePlayable && CheckpointWriter.TryLoadLatestValidReadOnly(world, out var stored, out _, out _) &&
            stored.RequiredDurableFeatures == DicePlayable, "maintenance must not drop the fence");
        using (var host = OpenDiceWorld(world, writer: false))
        {
            Assert(host.Economy.TryGetDiceMatch(match, out var receipt) && receipt.Outcome == DiceMatchOutcome.Cancelled &&
                DiceCoins(host, players[0]) == 100, "the remaining player is refunded once");
            Assert(host.Economy.DiceObligation(0) == 10 && host.Economy.HasUnsettledDiceEscrow(), "the removed player's share is held, not lost");
            host.Database.GetOrCreatePlayer(players[1], "Dicer B", "");
            int before = DiceCoins(host, players[1]);
            host.Economy.RecoverDiceEscrows(refundOpen: false, DiceUtc);
            Assert(DiceCoins(host, players[1]) == before + 10 && !host.Economy.HasUnsettledDiceEscrow(), "the share is paid when that identity returns");
            host.SimulateCrashDispose();
        }
    }

    private static void TestDiceDrain(string root)
    {
        foreach (var (linked, menu) in new[] { (true, false), (false, false), (true, true), (false, true) })
        {
            string world = NewPlayableWorld(root, "dice-drain-" + linked + menu);
            Guid[] players;
            Guid finished, open;
            using (var host = OpenDiceWorld(world, linked))
            {
                players = SeedDicePlayers(host);
                Guid Match(uint t) => Guid.Parse(host.Dice.BuildStateForViewer(t, players[0]).MatchId);
                uint table = StartDice(host.Dice, players, 1, 10); // no deferred rolls in this mode
                finished = Match(table);
                host.ExecuteAdminCommand("drain on");
                var done = PlayDice(host.Dice, table, players);
                Assert(done.Phase == (byte)DicePhase.Completed && players.Sum(p => DiceCoins(host, p)) == 200 &&
                    !host.Economy.HasUnsettledDiceEscrow(), "a match in progress is settled while the server drains");
                Assert(host.Dice.HandleRequest(players[0], 100, "", 1, DiceReq(table, DiceAction.Remove), DiceUtc), "remove");
                if (linked)
                    Assert(!host.Economy.TryFundDiceMatch(Guid.NewGuid(), Guid.NewGuid(), 0, 0, 10, players, DiceUtc) &&
                        !host.Economy.HasUnsettledDiceEscrow(), "a draining server takes no new linked stakes");
                host.ExecuteAdminCommand("drain off");
                open = Match(StartDice(host.Dice, players, 1, 10));
                Assert(host.Economy.DiceObligation(0) == 20, "stakes are open at the stop");
                string error;
                if (menu)
                {
                    // The menu stop saves first and refunds afterwards, so its refund is left to the journal.
                    host.EmbeddedOwnerPlayerId = players[0];
                    Assert(host.TryPrepareMenuStop() && host.TrySaveAndDrainEmbeddedForMenu(null, out error), "the menu stop must complete");
                }
                else Assert(host.TryFinalizeShutdown(out error), "the stop must complete: " + error);
            }
            using (var host = OpenDiceWorld(world, writer: false))
            {
                Assert(menu == (host.ReplayedWalRecords != 0) && !host.Economy.HasUnsettledDiceEscrow() &&
                    players.Sum(p => DiceCoins(host, p)) == 200, "the refund is saved once, by the final checkpoint or the journal");
                if (linked)
                    Assert(host.Economy.TryGetDiceMatch(finished, out var a) && a.Outcome == DiceMatchOutcome.Completed &&
                        host.Economy.TryGetDiceMatch(open, out var b) && b.Outcome == DiceMatchOutcome.Cancelled &&
                        host.Economy.GetDiceHistory().Single().MatchId == finished, "both decisions are recorded");
                host.SimulateCrashDispose();
            }
        }
    }

    private static void TestDiceSettlementRetry(string root)
    {
        foreach (bool linked in new[] { true, false })
        {
            string world = NewPlayableWorld(root, "dice-retry-" + linked);
            using var host = OpenDiceWorld(world, writer: linked);
            var players = SeedDicePlayers(host);
            // Take genuine released-format stakes with the optional writer off, not through a closed gate.
            uint table = StartDice(host.Dice, players, 1, 10);
            Assert(BitConverter.ToUInt32(host.Database.Sidecars["dice_escrow"], 0) == (linked ? 0x44455332u : 0x44455331u), "stakes format");
            // Another match promotes the world meanwhile.
            if (!linked) host.Economy.DiceMatchWriterEnabled = true;
            Assert(host.Economy.FinishDiceMatch(DiceResult(Guid.NewGuid(), Guid.Empty, players), DiceUtc).Status == DiceMatchStatus.Recorded, "promote");

            host.Wal.BindDurableCommandGate(() => false, () => host.Database.RequiredDurableFeatures);
            Guid watcher = Guid.NewGuid();
            var viewers = players.Append(watcher).ToArray();
            byte[][] PreviousViews(uint id) => viewers.Select(viewer =>
            {
                var w = new LiteNetLib.Utils.NetDataWriter();
                host.Dice.BuildStateForViewer(id, viewer).Serialize(w);
                return w.CopyData();
            }).ToArray();
            byte[][] confirmed = null;
            bool refused = PlayDice(host.Dice, table, players, () => confirmed = PreviousViews(table), stopOnRefusal: true) == null;
            Assert(refused && !host.RequiresStorageRecovery && host.Economy.DiceObligation(0) == 20, "the refusal is reported and the stakes stay held");
            Assert(confirmed != null && host.Dice.GetBubbleTableIds(1).Contains(table) &&
                PreviousViews(table).Zip(confirmed, (a, b) => a.SequenceEqual(b)).All(same => same),
                "reconnect baseline for both players and an unseated viewer returns their own exact previous projection");
            Assert(host.Dice.AdvanceTables(0, DiceUtc) == null && host.Economy.DiceObligation(0) == 20, "a pending retry does not stop the server loop");
            host.Wal.BindDurableCommandGate(() => true, () => host.Database.RequiredDurableFeatures);
            Assert(host.Dice.AdvanceTables(0, DiceUtc + 999) == null, "storage is not retried on each tick");
            var advanced = host.Dice.AdvanceTables(0, DiceUtc + 1000);
            Assert(advanced?.Count == 1 && advanced[0].Completed && !host.Economy.HasUnsettledDiceEscrow() &&
                players.Select(p => DiceCoins(host, p)).OrderBy(c => c).SequenceEqual(new[] { 90, 110 }), "the winner is paid without any player action");
            Assert(host.Dice.AdvanceTables(0, DiceUtc) == null && host.Economy.GetDiceHistory().Count == (linked ? 2 : 1), "settled once");

            // A player who leaves while storage refuses must still be processed to the end.
            Assert(host.Dice.HandleRequest(players[0], 100, "", 1, DiceReq(table, DiceAction.Remove), DiceUtc), "remove");
            uint second = StartDice(host.Dice, players, 1, 10);
            uint shown = host.Dice.MaxRevision;
            confirmed = PreviousViews(second);
            host.Wal.BindDurableCommandGate(() => false, () => host.Database.RequiredDurableFeatures);
            Assert(host.Dice.HandlePlayerDisconnected(players[1], DiceUtc, out var refunded).Count == 0 && refunded.Count == 0 &&
                host.Dice.MaxRevision == shown && host.Economy.DiceObligation(0) == 20, "nothing is announced before the refund is stored");
            Assert(PreviousViews(second).Zip(confirmed, (a, b) => a.SequenceEqual(b)).All(same => same),
                "disconnect cannot publish a premature cancellation or reveal private hands");
            host.Wal.BindDurableCommandGate(() => true, () => host.Database.RequiredDurableFeatures);
            advanced = host.Dice.AdvanceTables(0, DiceUtc + 1000);
            Assert(advanced?.Count == 1 && advanced[0].TableId == second && !host.Economy.HasUnsettledDiceEscrow() &&
                players.Sum(p => DiceCoins(host, p)) == 200 && host.Economy.GetDiceHistory().Count == (linked ? 2 : 1),
                "the interrupted match is refunded later and adds no history");
            host.SimulateCrashDispose();
        }
    }
}
