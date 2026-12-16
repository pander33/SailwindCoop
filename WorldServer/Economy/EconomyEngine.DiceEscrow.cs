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
        private const string DiceEscrowKey = "dice_escrow";
        private const uint DiceEscrowV1 = 0x44455331; // DES1
        private const byte LegacyDiceEscrowWalTag = 13;
        private const byte DiceEscrowWalTag = 14;
        private const int MaxDiceEscrows = 256;
        private const int MaxDiceEscrowBytes = 8 + MaxDiceEscrows * (19 + DiceGame.MaxSeats * 36);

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
        {
            lock (_txLock)
            {
                if (id == Guid.Empty || currency >= 4 || stake <= 0 || stake > ushort.MaxValue ||
                    players == null || players.Length < 2 || players.Length > DiceGame.MaxSeats ||
                    players.Contains(Guid.Empty) || players.Distinct().Count() != players.Length)
                    return false;
                var current = GetDiceEscrows();
                if (current.ContainsKey(id) || current.Count >= MaxDiceEscrows)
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
                if (current.ContainsKey(id) || current.Count >= MaxDiceEscrows) return false;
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

                var next = new Dictionary<Guid, DiceEscrow>(current)
                {
                    [id] = new DiceEscrow { Currency = currency, Claims = claims }
                };
                var receipt = CommitDiceEscrow(next, currency, changes.Values.ToArray(), utcMs);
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

        private bool CloseDiceEscrowLocked(Guid id, DiceEscrow escrow, Guid[] winners, long utcMs)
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
            var credited = new List<DiceClaim>();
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

            if (escrow.Closing && credited.Count == 0) return false;
            var next = new Dictionary<Guid, DiceEscrow>(GetDiceEscrows());
            if (pending.Count == 0)
                next.Remove(id);
            else
                next[id] = new DiceEscrow { Closing = true, Currency = escrow.Currency, Claims = pending.ToArray() };
            var receipt = CommitDiceEscrow(next, escrow.Currency, changes.Values.ToArray(), utcMs);
            foreach (DiceClaim claim in credited)
                NotifyCommittedEconomyOp(receipt, WalOpKind.DiceSettle, claim.Player, -1, claim.Amount, escrow.Currency, 0, 0, utcMs);
            return credited.Count != 0;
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
                _diceEscrows = DecodeDiceEscrows(bytes);
            }
            return _diceEscrows;
        }

        private OperationReceiptMsg CommitDiceEscrow(Dictionary<Guid, DiceEscrow> next, byte currency, DiceBalance[] changes, long utcMs)
        {
            byte[] updated = EncodeFacts(bw =>
            {
                bw.Write(DiceEscrowV1);
                bw.Write(next.Count);
                foreach (var kv in next.OrderBy(e => e.Key))
                {
                    bw.Write(kv.Key.ToByteArray());
                    bw.Write(kv.Value.Currency);
                    bw.Write(kv.Value.Closing);
                    bw.Write((byte)kv.Value.Claims.Length);
                    foreach (DiceClaim claim in kv.Value.Claims)
                    {
                        bw.Write(claim.Player.ToByteArray());
                        bw.Write(claim.Crew.ToByteArray());
                        bw.Write(claim.Amount);
                    }
                }
            });
            byte[] facts = EncodeFacts(bw =>
            {
                bw.Write(DiceEscrowWalTag);
                bw.Write(updated.Length);
                bw.Write(updated);
                bw.Write(currency);
                bw.Write((byte)changes.Length);
                foreach (DiceBalance b in changes)
                {
                    bw.Write(b.Id.ToByteArray());
                    bw.Write((byte)b.Kind);
                    bw.Write(b.After);
                }
            });
            var receipt = CommitAndReceipt(WalOpKind.DiceEscrow, Guid.Empty, Guid.NewGuid(), utcMs, facts, Array.Empty<byte>(),
                opId => ApplyDiceEscrowWrite(next, updated, currency, changes, opId));
            foreach (DiceBalance balance in changes)
                _diceWalletNotices.Add(new DiceWalletNotice(balance.Id, balance.Kind));
            return receipt;
        }

        private void ApplyDiceEscrowWrite(Dictionary<Guid, DiceEscrow> next, byte[] bytes, byte currency, DiceBalance[] changes, ulong opId)
        {
            foreach (DiceBalance b in changes)
                b.Wallet[currency] = b.After;
            if (next.Count == 0)
                _db.Sidecars.Remove(DiceEscrowKey);
            else
                _db.Sidecars[DiceEscrowKey] = bytes;
            _diceEscrows = next;
            unchecked { _diceSaveRevision++; }
            AdvanceOp(opId);
        }

        private void ReplayDiceEscrow(BinaryReader reader, WalRecord record, byte tag)
        {
            if (record.OpKind != (ushort)WalOpKind.DiceEscrow)
                throw new InvalidDataException("Invalid dice escrow WAL type.");
            int size = reader.ReadInt32();
            if (size < 8 || size > MaxDiceEscrowBytes || size > reader.BaseStream.Length - reader.BaseStream.Position)
                throw new InvalidDataException("Invalid dice escrow WAL length.");
            byte[] bytes = reader.ReadBytes(size);
            var next = DecodeDiceEscrows(bytes);
            byte currency = reader.ReadByte();
            int count = reader.ReadByte();
            if (currency >= 4 || count > DiceGame.MaxSeats || reader.BaseStream.Length - reader.BaseStream.Position != count * 21L)
                throw new InvalidDataException("Invalid dice escrow WAL balances.");
            var changes = new DiceBalance[count];
            var wallets = new HashSet<int[]>();
            for (int i = 0; i < changes.Length; i++)
            {
                Guid target = new Guid(reader.ReadBytes(16));
                byte rawKind = reader.ReadByte();
                // Tag 13 wrote a Boolean, with false always meaning physical Currencies;
                // old WAL must not re-route that mutation according to current membership.
                if (rawKind > (tag == LegacyDiceEscrowWalTag ? (byte)DiceWalletKind.Treasury : (byte)DiceWalletKind.Reserve))
                    throw new InvalidDataException("Unknown dice escrow wallet in WAL.");
                var kind = (DiceWalletKind)rawKind;
                int after = reader.ReadInt32();
                int[] wallet = DiceTargetWallet(target, kind);
                if (wallet == null || !wallets.Add(wallet)) throw new InvalidDataException("Missing or repeated dice escrow wallet in WAL.");
                changes[i] = new DiceBalance { Id = target, Kind = kind, After = after, Wallet = wallet };
            }
            ApplyDiceEscrowWrite(next, bytes, currency, changes, record.OperationId);
        }

        private static Dictionary<Guid, DiceEscrow> DecodeDiceEscrows(byte[] bytes)
        {
            var entries = new Dictionary<Guid, DiceEscrow>();
            if (bytes == null) return entries;
            if (bytes.Length < 8 || bytes.Length > MaxDiceEscrowBytes)
                throw new InvalidDataException("Invalid dice escrow checkpoint length.");
            using (var stream = new MemoryStream(bytes, false))
            using (var reader = new BinaryReader(stream))
            {
                if (reader.ReadUInt32() != DiceEscrowV1)
                    throw new InvalidDataException("Unsupported dice escrow checkpoint version.");
                int count = reader.ReadInt32();
                if (count < 0 || count > MaxDiceEscrows || count * 55L > stream.Length - stream.Position)
                    throw new InvalidDataException("Invalid dice escrow count.");
                for (int i = 0; i < count; i++)
                {
                    Guid id = new Guid(reader.ReadBytes(16));
                    byte currency = reader.ReadByte();
                    bool closing = reader.ReadBoolean();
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
                    entries.Add(id, new DiceEscrow { Currency = currency, Closing = closing, Claims = claims });
                }
                if (stream.Position != stream.Length) throw new InvalidDataException("Extra dice escrow checkpoint bytes.");
            }
            return entries;
        }
    }
}
