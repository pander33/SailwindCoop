using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    internal sealed class DiceMatchReplay : IWalRecordHandler
    {
        private readonly EconomyEngine _economy;
        internal DiceMatchReplay(EconomyEngine economy) { _economy = economy; }
        public WalOpKind OpKind => WalOpKind.DiceMatchV1;
        public void ApplyReplay(WalRecord record) => _economy.ReplayDiceMatch(record);
    }

    // Dice matches of a world with DiceMatchesV1. One WAL record carries the accepted result, the complete set of
    // obligations after it and the final balances, so a result can never exist without its payout or the reverse.
    public sealed partial class EconomyEngine
    {
        private enum DiceMatchAction : byte { Fund = 1, Finish = 2, Release = 3 }

        private const byte DiceMatchFactsV1 = 1;

        /// <summary>
        /// Lets this host elect the new storage on a world that does not have it. The first staked or recorded match
        /// then publishes a marker older binaries refuse, so this stays off until that format is approved for release.
        /// A world that already has the feature keeps using it whatever this says.
        /// </summary>
        internal bool DiceMatchWriterEnabled { get; set; }
        internal Action<WorldDatabase> FenceDiceMatches;
        internal Action<string> DiceLog;
        private readonly HashSet<Guid> _diceHistoryNotices = new HashSet<Guid>();

        private bool CanChooseDiceFormat => DiceMatchWriterEnabled && FenceDiceMatches != null && _db.IsDurableCommandWorld &&
            (_db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) == 0;
        private bool CanElectDiceMatches => CanChooseDiceFormat && _wal?.CanWriteDurableCommands == true && _wal.CanSettleDurableCommands;

        private bool UsesDiceMatches => DiceMatchStore.IsEnabled(_db) || CanElectDiceMatches;
        // A temporary closure of the WAL gate does not turn a recordable match into a released-format match.
        private bool KeepsDiceHistory => DiceMatchStore.IsEnabled(_db) || CanChooseDiceFormat;

        // Last step before an append, after every refusal that needs no write.
        private bool PrepareDiceMatchWrite(bool takesStakes = false)
        {
            if (!DiceMatchStore.IsEnabled(_db))
            {
                if (!CanElectDiceMatches) return false;
                try { FenceDiceMatches(_db); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
                {
                    DiceLog?.Invoke("Dice matches cannot be recorded in this world: " + ex.Message);
                    return false;
                }
            }
            // A stopping host still pays what it holds, but takes no new stakes.
            return _wal?.CanSettleDurableFeature(DurableWorldFeatures.DiceMatchesV1) == true &&
                (!takesStakes || _wal.CanWriteDurableFeature(DurableWorldFeatures.DiceMatchesV1));
        }

        internal bool TryFundDiceMatch(Guid matchId, Guid escrowId, byte mode, byte currency, int stake, Guid[] players, long utcMs)
            => matchId != Guid.Empty && matchId != escrowId && mode <= 1 &&
               TryFundDice(escrowId, currency, stake, players, utcMs, matchId, mode);

        /// <summary>
        /// Commits the only terminal decision of a match together with its exact effect on the stakes. A repeat returns
        /// the first decision; a different one for the same match changes nothing.
        /// </summary>
        internal DiceMatchReceipt FinishDiceMatch(DiceMatchResult result, long utcMs)
        {
            lock (_txLock)
            {
                var current = GetDiceEscrows();
                DiceEscrow escrow = null;
                if (result.EscrowId != Guid.Empty && current.TryGetValue(result.EscrowId, out escrow) &&
                    !escrow.Closing && escrow.MatchId == Guid.Empty)
                {
                    // Stakes taken in the released format carry no match: settle them, record nothing.
                    CloseDiceEscrowLocked(result.EscrowId, escrow, result.Winners(), utcMs);
                    if (GetDiceEscrows().TryGetValue(result.EscrowId, out DiceEscrow left) && !left.Closing)
                        return new DiceMatchReceipt(DiceMatchStatus.Refused);
                    return default;
                }
                // A released world has nothing else to store, so the rules of the new records cannot hold it up.
                if (!KeepsDiceHistory && result.EscrowId == Guid.Empty) return default;

                WalTx?.EnsureCommittedCutLocked();
                DiceMatchStore.Check(result);
                if (DiceMatchStore.TryFind(_db, result.MatchId, out DiceMatchReceipt known, out byte[] digest))
                    return digest.SequenceEqual(DiceMatchStore.Digest(result)) ? known
                        : new DiceMatchReceipt(DiceMatchStatus.Conflict, known.Outcome, known.OperationId);

                if (result.EscrowId == Guid.Empty)
                {
                    if (current.Values.Any(e => e.MatchId == result.MatchId)) return new DiceMatchReceipt(DiceMatchStatus.Refused);
                }
                else if (escrow == null || escrow.Closing || !Covers(escrow, result))
                    return new DiceMatchReceipt(DiceMatchStatus.Refused);

                var next = new Dictionary<Guid, DiceEscrow>(current);
                var changes = Array.Empty<DiceBalance>();
                var credited = new List<DiceClaim>();
                if (escrow != null)
                    StageDiceClose(result.EscrowId, escrow, result.Winners(), next, out changes, out credited);
                var receipt = CommitDiceMatch(DiceMatchAction.Finish, next, result.Currency, changes, result, utcMs);
                if (receipt == null) return new DiceMatchReceipt(DiceMatchStatus.Refused);
                NotifyDiceCredits(receipt, credited, result.Currency, utcMs);
                return new DiceMatchReceipt(DiceMatchStatus.Recorded, result.Outcome, receipt.OperationId);
            }
        }

        private static bool Covers(DiceEscrow escrow, DiceMatchResult m) =>
            escrow.MatchId == m.MatchId && escrow.Mode == m.Mode && escrow.Currency == m.Currency &&
            escrow.Claims.All(c => c.Amount == m.Stake) && escrow.Claims.Select(c => c.Player).SequenceEqual(m.Seats.Select(s => s.Player));

        // Stakes whose match ended without a result: the players left, or the process stopped before one was accepted.
        private bool CancelDiceMatchLocked(Guid id, DiceEscrow escrow, long utcMs) => FinishDiceMatch(new DiceMatchResult
        {
            MatchId = escrow.MatchId, EscrowId = id, Mode = escrow.Mode, Currency = escrow.Currency,
            Stake = (ushort)escrow.Claims[0].Amount, Outcome = DiceMatchOutcome.Cancelled, EndedUtcMs = Math.Max(0L, utcMs),
            Seats = escrow.Claims.Select(c => new DiceMatchSeat
            {
                Player = c.Player,
                Name = _db.Players.TryGetValue(c.Player, out var p) ? WalFactsCodec.SanitizePlayerName(p.Name) : "",
            }).ToArray(),
        }, utcMs).Status == DiceMatchStatus.Recorded;

        private OperationReceiptMsg CommitDiceMatch(DiceMatchAction action, Dictionary<Guid, DiceEscrow> next, byte currency,
            DiceBalance[] changes, DiceMatchResult result, long utcMs)
        {
            CheckDiceTransition(action, GetDiceEscrows(), next, result, currency, changes);
            if (!DiceMatchStore.HasRoom(_db, next.Count != 0) || !PrepareDiceMatchWrite(takesStakes: action == DiceMatchAction.Fund))
                return null;
            byte[] updated = EncodeDiceEscrows(next, linked: true);
            byte[] facts = EncodeFacts(w =>
            {
                w.Write(DiceMatchFactsV1);
                w.Write((byte)action);
                w.Write(updated.Length);
                w.Write(updated);
                w.Write(currency);
                WriteDiceBalances(w, changes);
                if (result != null) DiceMatchStore.Write(w, result);
            });
            var receipt = CommitAndReceipt(WalOpKind.DiceMatchV1, Guid.Empty, Guid.NewGuid(), utcMs, facts, Array.Empty<byte>(),
                op => ApplyDiceMatch(next, updated, currency, changes, result, op));
            foreach (DiceBalance balance in changes)
                _diceWalletNotices.Add(new DiceWalletNotice(balance.Id, balance.Kind));
            if (result?.Outcome == DiceMatchOutcome.Completed)
                foreach (var seat in result.Seats) _diceHistoryNotices.Add(seat.Player);
            return receipt;
        }

        private void ApplyDiceMatch(Dictionary<Guid, DiceEscrow> next, byte[] bytes, byte currency, DiceBalance[] changes,
            DiceMatchResult result, ulong op)
        {
            DiceMatchStore.EnsureCreated(_db);
            if (result != null) DiceMatchStore.Append(_db, result, op);
            // A free match moves no money, so it does not separate the world from its vanilla wallet.
            StoreDiceEscrows(next, bytes, currency, changes, money: result == null || result.EscrowId != Guid.Empty);
            AdvanceOp(op);
        }

        internal void ReplayDiceMatch(WalRecord record)
        {
            lock (_txLock)
            {
                if (record.PlayerId != Guid.Empty || !_db.IsDurableCommandWorld ||
                    (_db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) != 0 || record.Facts == null)
                    throw new InvalidDataException("Invalid dice match operation layout.");
                try
                {
                    using (var stream = new MemoryStream(record.Facts, false))
                    using (var r = new BinaryReader(stream, Encoding.UTF8))
                    {
                        if (r.ReadByte() != DiceMatchFactsV1) throw new InvalidDataException("Unknown dice match facts version.");
                        var action = (DiceMatchAction)r.ReadByte();
                        int size = r.ReadInt32();
                        if (size < 8 || size > MaxDiceEscrowBytes || size > stream.Length - stream.Position)
                            throw new InvalidDataException("Invalid dice match obligations length.");
                        byte[] bytes = r.ReadBytes(size);
                        var next = DecodeDiceEscrows(bytes, out bool linked);
                        byte currency = r.ReadByte();
                        if (!linked || currency >= 4) throw new InvalidDataException("Invalid dice match obligations.");
                        var changes = ReadDiceBalances(r, DiceWalletKind.Reserve);
                        var result = action == DiceMatchAction.Finish ? DiceMatchStore.Read(r) : null;
                        if (stream.Position != stream.Length) throw new InvalidDataException("Extra dice match facts.");
                        CheckDiceTransition(action, GetDiceEscrows(), next, result, currency, changes);
                        // The first record may initialize a fenced marker-only world. Test its final slot use
                        // before creating any sidecars (including the in-memory feature marker).
                        if (!DiceMatchStore.HasRoom(_db, next.Count != 0))
                            throw new InvalidDataException("No checkpoint sidecar room for dice match replay.");
                        _db.Sidecars[DurableWorldLayout.FeatureSidecar] =
                            DurableWorldLayout.Encode(_db.RequiredDurableFeatures | DurableWorldFeatures.DiceMatchesV1);
                        ApplyDiceMatch(next, bytes, currency, changes, result, record.OperationId);
                    }
                }
                catch (EndOfStreamException ex) { throw new InvalidDataException("Truncated dice match facts.", ex); }
            }
        }

        // An operation may touch exactly the obligation it names. Balances are absolute, like in every other dice record.
        private void CheckDiceTransition(DiceMatchAction action, Dictionary<Guid, DiceEscrow> before, Dictionary<Guid, DiceEscrow> after,
            DiceMatchResult result, byte currency, DiceBalance[] changes)
        {
            if (currency >= 4 || (action == DiceMatchAction.Finish) != (result != null) ||
                result != null && (result.Currency != currency || DiceMatchStore.TryFind(_db, result.MatchId, out _, out _)))
                throw new InvalidDataException("Invalid dice match decision or currency.");
            Guid[] changed = before.Keys.Union(after.Keys).Where(id => !before.TryGetValue(id, out var a) ||
                !after.TryGetValue(id, out var b) || !Same(a, b)).ToArray();
            bool ok = false;
            if (changed.Length == 0)
                ok = action == DiceMatchAction.Finish && result.EscrowId == Guid.Empty && changes.Length == 0 &&
                    before.Values.All(e => e.MatchId != result.MatchId);
            else if (changed.Length == 1)
            {
                before.TryGetValue(changed[0], out DiceEscrow old);
                after.TryGetValue(changed[0], out DiceEscrow now);
                bool shrinks = old != null && (now == null || now.Closing && now.MatchId == old.MatchId && now.Mode == old.Mode &&
                    now.Currency == old.Currency && now.Claims.Sum(c => (long)c.Amount) <= old.Claims.Sum(c => (long)c.Amount));
                if (action == DiceMatchAction.Fund)
                    ok = old == null && now != null && now.Currency == currency && !now.Closing && now.MatchId != Guid.Empty &&
                        before.Values.All(e => e.MatchId != now.MatchId) && !DiceMatchStore.TryFind(_db, now.MatchId, out _, out _) &&
                        CheckDiceFunding(now, currency, changes);
                else if (action == DiceMatchAction.Finish)
                    ok = shrinks && !old.Closing && old.Currency == currency && result.EscrowId == changed[0] && Covers(old, result) &&
                        CheckDicePayout(DicePayoutClaims(old, result.Winners()), now, currency, changes);
                else if (action == DiceMatchAction.Release)
                    ok = shrinks && old.Currency == currency && (old.Closing || old.MatchId == Guid.Empty) &&
                        CheckDiceRelease(old, now, currency, changes);
            }
            if (!ok || changes.Sum(b => (long)b.After - b.Wallet[currency]) != Obligation(before, currency) - Obligation(after, currency))
                throw new InvalidDataException("Invalid dice match transition.");
        }

        private static bool Same(DiceEscrow a, DiceEscrow b) => ReferenceEquals(a, b) ||
            a.Currency == b.Currency && a.Closing == b.Closing && a.MatchId == b.MatchId && a.Mode == b.Mode &&
            a.Claims.Length == b.Claims.Length && a.Claims.Zip(b.Claims, (x, y) =>
                x.Player == y.Player && x.Crew == y.Crew && x.Amount == y.Amount).All(x => x);

        private static long Obligation(Dictionary<Guid, DiceEscrow> set, byte currency) =>
            set.Values.Where(e => e.Currency == currency).Sum(e => e.Claims.Sum(c => (long)c.Amount));

        /// <summary>Money held for matches in one currency: open stakes and shares no wallet could take yet.</summary>
        internal long DiceObligation(byte currency)
        {
            lock (_txLock) return Obligation(GetDiceEscrows(), currency);
        }

        internal bool TryGetDiceMatch(Guid matchId, out DiceMatchReceipt receipt)
        {
            lock (_txLock)
            {
                WalTx?.EnsureCommittedCutLocked();
                return DiceMatchStore.TryFind(_db, matchId, out receipt, out _);
            }
        }

        internal List<DiceMatchResult> GetDiceHistory()
        {
            lock (_txLock)
            {
                WalTx?.EnsureCommittedCutLocked();
                return DiceMatchStore.ReadHistory(_db);
            }
        }

        // Released worlds keep their existing recovery path. A world with match storage must be readable in full
        // before its host opens the journal for writing, and before it is copied to another host.
        internal void ValidateDiceStorage()
        {
            lock (_txLock)
            {
                _db.Sidecars.TryGetValue(DiceEscrowKey, out byte[] escrows);
                var entries = DecodeDiceEscrows(escrows, out bool linked);
                if (linked && !DiceMatchStore.IsEnabled(_db))
                    throw new InvalidDataException("Linked dice stakes exist without their required world feature.");
                var links = entries.Values.Where(e => e.MatchId != Guid.Empty).ToDictionary(e => e.MatchId, e => e.Closing);
                foreach (var result in DiceMatchStore.Validate(_db, links))
                    if (links.TryGetValue(result.MatchId, out bool closing) && closing &&
                        (!entries.TryGetValue(result.EscrowId, out DiceEscrow owed) || !CoversRemainingPayout(owed, result)))
                        throw new InvalidDataException("A pending dice payout contradicts its recorded result.");
            }
        }

        /// <summary>The slate text of one viewer: only matches that player took part in. Null when this world keeps none.</summary>
        internal string BuildDiceHistoryText(Guid viewer)
        {
            lock (_txLock)
            {
                if (!KeepsDiceHistory) return null;
                var journal = new DiceJournal();
                foreach (var m in GetDiceHistory().Where(m => m.Seats.Any(s => s.Player == viewer)))
                    journal.Matches.Add(new DiceMatchRecord
                    {
                        MatchId = m.MatchId, Mode = m.Mode,
                        Players = m.Seats.Select(s => new DiceSeat { Identity = s.Player, Name = s.Name, Scores = s.Scores,
                            Pairs = s.Pairs, Triples = s.Triples }).ToArray(),
                    });
                return journal.Matches.Count == 0 ? "No recorded matches yet." : journal.Summary();
            }
        }

        internal Guid[] TakeDiceHistoryNotices()
        {
            lock (_txLock)
            {
                if (_diceHistoryNotices.Count == 0) return Array.Empty<Guid>();
                var result = _diceHistoryNotices.ToArray();
                _diceHistoryNotices.Clear();
                return result;
            }
        }
    }
}
