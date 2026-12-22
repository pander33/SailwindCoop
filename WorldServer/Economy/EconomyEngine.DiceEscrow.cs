using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        internal const string DiceEscrowKey = "dice_escrow";
        private const uint DiceEscrowV1 = 0x44455331; // DES1
        private const uint DiceEscrowV2 = 0x44455332; // DES2: DES1 plus the match each entry belongs to
        private const byte LegacyDiceEscrowWalTag = 13;
        private const byte DiceEscrowWalTag = 14;
        private const int MaxDiceEscrows = 256;
        private const int MaxDiceEscrowBytes = 8 + MaxDiceEscrows * (36 + DiceGame.MaxSeats * 36);

        private sealed class DiceClaim
        {
            public Guid Player;
            public Guid Crew;
            public int Amount;
        }

        private sealed class DiceEscrow
        {
            public byte Currency;
            public bool Closing;
            public DiceClaim[] Claims;
            // Empty in DES1 and in stakes carried over from it: such an entry never becomes a recorded match.
            public Guid MatchId;
            public byte Mode;
        }

        internal enum DiceWalletKind : byte { Personal = 0, Treasury = 1, Reserve = 2 }

        internal readonly struct DiceWalletNotice : IEquatable<DiceWalletNotice>
        {
            public readonly Guid Id;
            public readonly DiceWalletKind Kind;

            public DiceWalletNotice(Guid id, DiceWalletKind kind)
            {
                Id = id;
                Kind = kind;
            }

            public bool Equals(DiceWalletNotice other) => Id.Equals(other.Id) && Kind == other.Kind;
            public override bool Equals(object obj) => obj is DiceWalletNotice other && Equals(other);
            public override int GetHashCode() => unchecked((Id.GetHashCode() * 397) ^ (int)Kind);
        }

        private sealed class DiceBalance
        {
            public Guid Id;
            public DiceWalletKind Kind;
            public int[] Wallet;
            public int After;
        }

        private Dictionary<Guid, DiceEscrow> _diceEscrows;
        private long _diceSaveRevision;
        private readonly HashSet<DiceWalletNotice> _diceWalletNotices = new HashSet<DiceWalletNotice>();

        internal bool HasUnsettledDiceEscrow()
        {
            ReadDiceSaveRevision(out bool unsettled);
            return unsettled;
        }

        internal long ReadDiceSaveRevision(out bool unsettled)
        {
            lock (_txLock)
            {
                unsettled = GetDiceEscrows().Count != 0;
                return _diceSaveRevision;
            }
        }

        internal static bool CanWriteNativeDiceSnapshot(long expectedRevision, long currentRevision, bool unsettled)
            // No client acknowledgement proves that its vanilla wallet includes dice WAL updates.
            => !unsettled && currentRevision == 0 && currentRevision == expectedRevision;

        internal DiceWalletNotice[] TakeDiceWalletNotices()
        {
            lock (_txLock)
            {
                if (_diceWalletNotices.Count == 0) return Array.Empty<DiceWalletNotice>();
                var result = _diceWalletNotices.ToArray();
                _diceWalletNotices.Clear();
                return result;
            }
        }

        internal bool TryFundDiceEscrow(Guid id, byte currency, int stake, Guid[] players, long utcMs)
            => TryFundDice(id, currency, stake, players, utcMs, Guid.Empty, 0);

        private bool TryFundDice(Guid id, byte currency, int stake, Guid[] players, long utcMs, Guid matchId, byte mode)
        {
            lock (_txLock)
            {
                if (id == Guid.Empty || currency >= 4 || stake <= 0 || stake > ushort.MaxValue ||
                    players == null || players.Length < 2 || players.Length > DiceGame.MaxSeats ||
                    players.Contains(Guid.Empty) || players.Distinct().Count() != players.Length)
                    return false;
                var current = GetDiceEscrows();
                if (!CanOpenDiceEscrow(current, id, matchId))
                    return false;

                foreach (Guid pid in players)
                {
                    if (!_db.Players.TryGetValue(pid, out PlayerRecord player)) return false;
                    if (PluginHooks != null && PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.DiceSettle,
                        PlayerId = pid,
                        ActorNetId = player.CurrentNetId,
                        TotalCostOrDelta = -stake,
                        CurrencyIndex = currency,
                    }).IsDenied) return false;
                }

                // Re-read post-hook balances. Several seats may use the same treasury.
                current = GetDiceEscrows();
                if (!CanOpenDiceEscrow(current, id, matchId)) return false;
                var changes = new Dictionary<int[], DiceBalance>();
                var claims = new DiceClaim[players.Length];
                for (int i = 0; i < players.Length; i++)
                {
                    Guid pid = players[i];
                    if (!_db.Players.TryGetValue(pid, out PlayerRecord player)) return false;
                    int[] wallet = ResolveActiveWallet(player, out CrewRecord crew);
                    Guid source = crew?.CrewId ?? pid;
                    if (!changes.TryGetValue(wallet, out DiceBalance balance))
                        changes.Add(wallet, balance = new DiceBalance { Wallet = wallet, After = wallet[currency], Kind = crew == null ? DiceWalletKind.Personal : DiceWalletKind.Treasury, Id = source });
                    if (balance.After < stake) return false;
                    balance.After -= stake;
                    claims[i] = new DiceClaim { Player = pid, Crew = crew?.CrewId ?? Guid.Empty, Amount = stake };
                }

                // A world with match storage takes no stakes it could not link to a result.
                bool linked = UsesDiceMatches;
                if (linked && (matchId == Guid.Empty || !DiceMatchStore.HasRoom(_db) || !PrepareDiceMatchWrite(takesStakes: true))) return false;
                var next = new Dictionary<Guid, DiceEscrow>(current)
                {
                    [id] = new DiceEscrow { Currency = currency, Claims = claims, MatchId = linked ? matchId : Guid.Empty, Mode = linked ? mode : (byte)0 }
                };
                var receipt = linked ? CommitDiceMatch(DiceMatchAction.Fund, next, currency, changes.Values.ToArray(), null, utcMs)
                    : CommitDiceEscrow(next, currency, changes.Values.ToArray(), utcMs);
                foreach (Guid pid in players)
                    NotifyCommittedEconomyOp(receipt, WalOpKind.DiceSettle, pid, -1, -stake, currency, 0, 0, utcMs);
                return true;
            }
        }

        // Null or invalid winners refund the original payers. Once a closing instruction
        // is durable, subsequent recovery only credits its remainder, never re-awards the pot.
        internal void CloseDiceEscrow(Guid id, Guid[] winners, long utcMs)
        {
            lock (_txLock)
            {
                if (GetDiceEscrows().TryGetValue(id, out DiceEscrow escrow))
                    CloseDiceEscrowLocked(id, escrow, winners, utcMs);
            }
        }

        internal bool RecoverDiceEscrows(bool refundOpen, long utcMs)
        {
            lock (_txLock)
            {
                bool changed = false;
                foreach (Guid id in GetDiceEscrows().Keys.OrderBy(key => key).ToArray())
                    if (GetDiceEscrows().TryGetValue(id, out DiceEscrow escrow) &&
                        (escrow.Closing || refundOpen) && CloseDiceEscrowLocked(id, escrow, null, utcMs))
                        changed = true;
                return changed;
            }
        }

        private bool CanOpenDiceEscrow(Dictionary<Guid, DiceEscrow> current, Guid id, Guid matchId) =>
            !current.ContainsKey(id) && current.Count < MaxDiceEscrows && (matchId == Guid.Empty ||
                current.Values.All(e => e.MatchId != matchId) && !DiceMatchStore.TryFind(_db, matchId, out _, out _));

        private bool CloseDiceEscrowLocked(Guid id, DiceEscrow escrow, Guid[] winners, long utcMs)
        {
            if (!escrow.Closing && escrow.MatchId != Guid.Empty)
            {
                if (winners != null) throw new InvalidOperationException("Linked dice stakes are paid only by the result of their match.");
                return CancelDiceMatchLocked(id, escrow, utcMs);
            }
            var next = new Dictionary<Guid, DiceEscrow>(GetDiceEscrows());
            StageDiceClose(id, escrow, winners, next, out DiceBalance[] changes, out List<DiceClaim> credited);
            if (escrow.Closing && credited.Count == 0) return false;
            OperationReceiptMsg receipt;
            if (DiceMatchStore.IsEnabled(_db))
            {
                if (!PrepareDiceMatchWrite()) return false;
                receipt = CommitDiceMatch(DiceMatchAction.Release, next, escrow.Currency, changes, null, utcMs);
            }
            else receipt = CommitDiceEscrow(next, escrow.Currency, changes, utcMs);
            NotifyDiceCredits(receipt, credited, escrow.Currency, utcMs);
            return credited.Count != 0;
        }

        private void NotifyDiceCredits(OperationReceiptMsg receipt, List<DiceClaim> credited, byte currency, long utcMs)
        {
            foreach (DiceClaim claim in credited)
                NotifyCommittedEconomyOp(receipt, WalOpKind.DiceSettle, claim.Player, -1, claim.Amount, currency, 0, 0, utcMs);
        }

        // Pays what the target wallets can take now. The rest stays as a closing entry in the next set.
        private void StageDiceClose(Guid id, DiceEscrow escrow, Guid[] winners, Dictionary<Guid, DiceEscrow> next,
            out DiceBalance[] balances, out List<DiceClaim> credited)
        {
            DiceClaim[] targets = escrow.Claims;
            if (!escrow.Closing && winners != null && winners.Length > 0 &&
                winners.Distinct().Count() == winners.Length &&
                winners.All(pid => escrow.Claims.Any(c => c.Player == pid)))
            {
                int pot = escrow.Claims.Sum(c => c.Amount);
                int share = pot / winners.Length;
                targets = new DiceClaim[winners.Length];
                for (int i = 0; i < winners.Length; i++)
                {
                    DiceClaim seat = escrow.Claims.First(c => c.Player == winners[i]);
                    targets[i] = new DiceClaim { Player = seat.Player, Crew = seat.Crew, Amount = share + (i == 0 ? pot % winners.Length : 0) };
                }
            }

            var changes = new Dictionary<int[], DiceBalance>();
            var pending = new List<DiceClaim>();
            credited = new List<DiceClaim>();
            foreach (DiceClaim claim in targets)
            {
                // Refund or settle into the funding wallet, even if the member switched
                // crews. If that crew no longer exists, credit the contributor personally.
                bool crew = claim.Crew != Guid.Empty && _db.Crews.ContainsKey(claim.Crew);
                Guid target = crew ? claim.Crew : claim.Player;
                DiceWalletKind kind = crew ? DiceWalletKind.Treasury : DiceWalletKind.Personal;
                if (!crew && _db.Players.TryGetValue(target, out PlayerRecord personal))
                {
                    ResolveActiveWallet(personal, out CrewRecord activeCrew);
                    if (activeCrew != null) kind = DiceWalletKind.Reserve;
                }
                int[] wallet = DiceTargetWallet(target, kind);
                if (wallet == null)
                {
                    pending.Add(claim);
                    continue;
                }

                changes.TryGetValue(wallet, out DiceBalance balance);
                long after = (long)(balance?.After ?? wallet[escrow.Currency]) + claim.Amount;
                if (after > int.MaxValue)
                {
                    pending.Add(claim);
                    continue;
                }

                if (balance == null)
                    changes.Add(wallet, balance = new DiceBalance { Wallet = wallet, Id = target, Kind = kind });
                balance.After = (int)after;
                credited.Add(claim);
            }

            if (pending.Count == 0)
                next.Remove(id);
            else
                next[id] = new DiceEscrow { Closing = true, Currency = escrow.Currency, Claims = pending.ToArray(),
                    MatchId = escrow.MatchId, Mode = escrow.Mode };
            balances = changes.Values.ToArray();
        }

        private int[] DiceTargetWallet(Guid id, DiceWalletKind kind)
        {
            if (kind == DiceWalletKind.Treasury)
                return _db.Crews.TryGetValue(id, out CrewRecord c) ? c.Treasury : null;
            if (!_db.Players.TryGetValue(id, out PlayerRecord p)) return null;
            return kind == DiceWalletKind.Reserve ? p.PersonalReserve : p.Currencies;
        }

        private Dictionary<Guid, DiceEscrow> GetDiceEscrows()
        {
            if (_diceEscrows == null)
            {
                _db.Sidecars.TryGetValue(DiceEscrowKey, out byte[] bytes);
                _diceEscrows = DecodeDiceEscrows(bytes, out _);
            }
            return _diceEscrows;
        }

        private static byte[] EncodeDiceEscrows(Dictionary<Guid, DiceEscrow> set, bool linked) => EncodeFacts(bw =>
        {
            bw.Write(linked ? DiceEscrowV2 : DiceEscrowV1);
            bw.Write(set.Count);
            foreach (var kv in set.OrderBy(e => e.Key))
            {
                bw.Write(kv.Key.ToByteArray());
                bw.Write(kv.Value.Currency);
                bw.Write(kv.Value.Closing);
                if (linked)
                {
                    bw.Write(kv.Value.MatchId.ToByteArray());
                    bw.Write(kv.Value.Mode);
                }
                bw.Write((byte)kv.Value.Claims.Length);
                foreach (DiceClaim claim in kv.Value.Claims)
                {
                    bw.Write(claim.Player.ToByteArray());
                    bw.Write(claim.Crew.ToByteArray());
                    bw.Write(claim.Amount);
                }
            }
        });

        private static void WriteDiceBalances(BinaryWriter bw, DiceBalance[] changes)
        {
            bw.Write((byte)changes.Length);
            foreach (DiceBalance b in changes)
            {
                bw.Write(b.Id.ToByteArray());
                bw.Write((byte)b.Kind);
                bw.Write(b.After);
            }
        }

        private OperationReceiptMsg CommitDiceEscrow(Dictionary<Guid, DiceEscrow> next, byte currency, DiceBalance[] changes, long utcMs)
        {
            byte[] updated = EncodeDiceEscrows(next, linked: false);
            byte[] facts = EncodeFacts(bw =>
            {
                bw.Write(DiceEscrowWalTag);
                bw.Write(updated.Length);
                bw.Write(updated);
                bw.Write(currency);
                WriteDiceBalances(bw, changes);
            });
            var receipt = CommitAndReceipt(WalOpKind.DiceEscrow, Guid.Empty, Guid.NewGuid(), utcMs, facts, Array.Empty<byte>(),
                opId => ApplyDiceEscrowWrite(next, updated, currency, changes, opId));
            foreach (DiceBalance balance in changes)
                _diceWalletNotices.Add(new DiceWalletNotice(balance.Id, balance.Kind));
            return receipt;
        }

        private void ApplyDiceEscrowWrite(Dictionary<Guid, DiceEscrow> next, byte[] bytes, byte currency, DiceBalance[] changes, ulong opId)
        {
            StoreDiceEscrows(next, bytes, currency, changes, money: true);
            AdvanceOp(opId);
        }

        private void StoreDiceEscrows(Dictionary<Guid, DiceEscrow> next, byte[] bytes, byte currency, DiceBalance[] changes, bool money)
        {
            foreach (DiceBalance b in changes)
                b.Wallet[currency] = b.After;
            if (next.Count == 0)
                _db.Sidecars.Remove(DiceEscrowKey);
            else
                _db.Sidecars[DiceEscrowKey] = bytes;
            _diceEscrows = next;
            if (money) unchecked { _diceSaveRevision++; }
        }

        private void ReplayDiceEscrow(BinaryReader reader, WalRecord record, byte tag)
        {
            if (record.OpKind != (ushort)WalOpKind.DiceEscrow)
                throw new InvalidDataException("Invalid dice escrow WAL type.");
            if (DiceMatchStore.IsEnabled(_db))
                throw new InvalidDataException("A released dice record cannot follow linked dice storage.");
            int size = reader.ReadInt32();
            if (size < 8 || size > MaxDiceEscrowBytes || size > reader.BaseStream.Length - reader.BaseStream.Position)
                throw new InvalidDataException("Invalid dice escrow WAL length.");
            byte[] bytes = reader.ReadBytes(size);
            var next = DecodeDiceEscrows(bytes, out bool linked);
            byte currency = reader.ReadByte();
            if (linked || currency >= 4) throw new InvalidDataException("Invalid dice escrow WAL balances.");
            // Tag 13 wrote a Boolean, with false always meaning physical Currencies;
            // old WAL must not re-route that mutation according to current membership.
            var changes = ReadDiceBalances(reader, tag == LegacyDiceEscrowWalTag ? DiceWalletKind.Treasury : DiceWalletKind.Reserve);
            if (reader.BaseStream.Position != reader.BaseStream.Length)
                throw new InvalidDataException("Invalid dice escrow WAL balances.");
            ApplyDiceEscrowWrite(next, bytes, currency, changes, record.OperationId);
        }

        private DiceBalance[] ReadDiceBalances(BinaryReader reader, DiceWalletKind lastKind)
        {
            int count = reader.ReadByte();
            if (count > DiceGame.MaxSeats || reader.BaseStream.Length - reader.BaseStream.Position < count * 21L)
                throw new InvalidDataException("Invalid dice escrow WAL balances.");
            var changes = new DiceBalance[count];
            var wallets = new HashSet<int[]>();
            for (int i = 0; i < changes.Length; i++)
            {
                Guid target = new Guid(reader.ReadBytes(16));
                byte rawKind = reader.ReadByte();
                if (rawKind > (byte)lastKind) throw new InvalidDataException("Unknown dice escrow wallet in WAL.");
                var kind = (DiceWalletKind)rawKind;
                int after = reader.ReadInt32();
                int[] wallet = DiceTargetWallet(target, kind);
                if (wallet == null || !wallets.Add(wallet)) throw new InvalidDataException("Missing or repeated dice escrow wallet in WAL.");
                changes[i] = new DiceBalance { Id = target, Kind = kind, After = after, Wallet = wallet };
            }
            return changes;
        }

        private static Dictionary<Guid, DiceEscrow> DecodeDiceEscrows(byte[] bytes, out bool linked)
        {
            try { return DecodeDiceEscrowsCore(bytes, out linked); }
            catch (Exception ex) when (ex is EndOfStreamException || ex is ArgumentException)
            {
                throw new InvalidDataException("Truncated dice escrow checkpoint.", ex);
            }
        }

        private static Dictionary<Guid, DiceEscrow> DecodeDiceEscrowsCore(byte[] bytes, out bool linked)
        {
            linked = false;
            var entries = new Dictionary<Guid, DiceEscrow>();
            if (bytes == null) return entries;
            if (bytes.Length < 8 || bytes.Length > MaxDiceEscrowBytes)
                throw new InvalidDataException("Invalid dice escrow checkpoint length.");
            using (var stream = new MemoryStream(bytes, false))
            using (var reader = new BinaryReader(stream))
            {
                uint version = reader.ReadUInt32();
                linked = version == DiceEscrowV2;
                if (!linked && version != DiceEscrowV1)
                    throw new InvalidDataException("Unsupported dice escrow checkpoint version.");
                int count = reader.ReadInt32();
                if (count < 0 || count > MaxDiceEscrows || count * (linked ? 72L : 55L) > stream.Length - stream.Position)
                    throw new InvalidDataException("Invalid dice escrow count.");
                var matches = new HashSet<Guid>();
                for (int i = 0; i < count; i++)
                {
                    Guid id = new Guid(reader.ReadBytes(16));
                    byte currency = reader.ReadByte();
                    byte state = reader.ReadByte();
                    if (linked && state > 1) throw new InvalidDataException("Invalid dice escrow state.");
                    bool closing = state != 0;
                    Guid match = Guid.Empty;
                    byte mode = 0;
                    if (linked)
                    {
                        if (stream.Length - stream.Position < 18) throw new InvalidDataException("Truncated dice escrow entry.");
                        match = new Guid(reader.ReadBytes(16));
                        mode = reader.ReadByte();
                        if (mode > 1 || match == Guid.Empty && mode != 0 || match == id || match != Guid.Empty && !matches.Add(match))
                            throw new InvalidDataException("Invalid or repeated dice match link.");
                    }
                    int claimCount = reader.ReadByte();
                    if (id == Guid.Empty || entries.ContainsKey(id) || currency >= 4 ||
                        claimCount < (closing ? 1 : 2) || claimCount > DiceGame.MaxSeats || claimCount * 36L > stream.Length - stream.Position)
                        throw new InvalidDataException("Invalid dice escrow claims.");
                    var claims = new DiceClaim[claimCount];
                    var seen = new HashSet<Guid>();
                    for (int j = 0; j < claimCount; j++)
                    {
                        Guid player = new Guid(reader.ReadBytes(16));
                        Guid crew = new Guid(reader.ReadBytes(16));
                        int amount = reader.ReadInt32();
                        if (player == Guid.Empty || !seen.Add(player) || amount <= 0 ||
                            amount > ushort.MaxValue * (closing ? DiceGame.MaxSeats : 1))
                            throw new InvalidDataException("Invalid dice escrow claimant.");
                        claims[j] = new DiceClaim { Player = player, Crew = crew, Amount = amount };
                    }
                    // One stake per seat is what links the claims to a recorded result.
                    if (match != Guid.Empty && !closing && claims.Any(c => c.Amount != claims[0].Amount))
                        throw new InvalidDataException("Unequal stakes in a linked dice escrow.");
                    entries.Add(id, new DiceEscrow { Currency = currency, Closing = closing, Claims = claims, MatchId = match, Mode = mode });
                }
                if (stream.Position != stream.Length) throw new InvalidDataException("Extra dice escrow checkpoint bytes.");
            }
            return entries;
        }
    }
}
