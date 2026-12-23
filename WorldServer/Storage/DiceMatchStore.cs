using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    internal enum DiceMatchOutcome : byte { Completed = 1, Cancelled = 2 }

    internal enum DiceMatchStatus : byte
    {
        // Released-format games do not write history. Not a failure to commit in a world that requires history.
        NotRecorded = 0,
        Recorded = 1,
        AlreadyRecorded = 2,
        Conflict = 3,
        Refused = 4,
    }

    internal readonly struct DiceMatchReceipt
    {
        internal readonly DiceMatchStatus Status;
        internal readonly DiceMatchOutcome Outcome;
        internal readonly ulong OperationId;

        internal DiceMatchReceipt(DiceMatchStatus status, DiceMatchOutcome outcome = 0, ulong operationId = 0)
        {
            Status = status;
            Outcome = outcome;
            OperationId = operationId;
        }
    }

    internal sealed class DiceMatchSeat
    {
        internal Guid Player;
        internal string Name = "";
        internal int[] Scores = new int[3];
        internal int Pairs, Triples;
        internal int Total => Scores.Sum();
    }

    /// <summary>The terminal decision of one match. Winners and shares follow from it, so they are never stored apart.</summary>
    internal sealed class DiceMatchResult
    {
        internal Guid MatchId, EscrowId;
        internal byte Mode, Currency;
        internal DiceMatchOutcome Outcome;
        internal ushort Stake;
        internal long EndedUtcMs;
        internal DiceMatchSeat[] Seats = Array.Empty<DiceMatchSeat>();

        // Same rule and order as DiceGame.Winners: the best total, in seat order.
        internal Guid[] Winners()
        {
            if (Outcome != DiceMatchOutcome.Completed) return null;
            int best = Seats.Max(s => s.Total);
            return Seats.Where(s => s.Total == best).Select(s => s.Player).ToArray();
        }
    }

    /// <summary>
    /// Two bounded sidecars of a world with <see cref="DurableWorldFeatures.DiceMatchesV1"/>.
    /// The ledger is the receipt window: which match ended, how, and in which operation. The history is the much
    /// shorter list of completed matches players may read. A repeat older than both windows still cannot assign
    /// a payout: only a matching open escrow can do so. Any closing escrow holds already-assigned shares.
    /// </summary>
    internal static class DiceMatchStore
    {
        internal const string LedgerKey = "dice_match_ledger";
        internal const string HistoryKey = "dice_match_history";
        internal const int MaxLedger = 16384, MaxHistory = 200;
        internal const int MaxNameChars = 64;
        private const uint LedgerV1 = 0x444D4C31, HistoryV1 = 0x444D4831; // DML1, DMH1
        private const int LedgerEntryBytes = 16 + 32 + 8 + 1;
        // A result with five 64-character names; UTF-8 needs at most three bytes per UTF-16 unit.
        internal const int MaxResultBytes = 48 + DiceGame.MaxSeats * (16 + 2 + MaxNameChars * 3 + 5);
        private const int MaxHistoryBytes = 8 + MaxHistory * MaxResultBytes;

        internal static bool IsReserved(string key) => key != null &&
            (string.Equals(key, LedgerKey, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(key, HistoryKey, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(key, EconomyEngine.DiceEscrowKey, StringComparison.OrdinalIgnoreCase));

        internal static bool IsEnabled(WorldDatabase db) =>
            (db.RequiredDurableFeatures & DurableWorldFeatures.DiceMatchesV1) != 0;

        // Reserved when stakes are taken: closing a match later must never need another sidecar entry.
        internal static bool HasRoom(WorldDatabase db, bool needsEscrow)
        {
            // Releasing the last obligation also frees its section in this same cut.
            bool hadEscrow = db.Sidecars.ContainsKey(EconomyEngine.DiceEscrowKey);
            int additional = (needsEscrow ? 1 : 0) - (hadEscrow ? 1 : 0);
            foreach (string key in new[] { LedgerKey, HistoryKey, DurableWorldLayout.FeatureSidecar })
                if (!db.Sidecars.ContainsKey(key)) additional++;
            // Unrelated sidecars may have filled the limit since the stakes were taken; replacing entries needs no room.
            return additional <= 0 || CheckpointWriter.HasSidecarRoom(db, additional);
        }

        internal static void EnsureCreated(WorldDatabase db)
        {
            if (!db.Sidecars.ContainsKey(LedgerKey)) db.Sidecars[LedgerKey] = Header(LedgerV1, 0);
            if (!db.Sidecars.ContainsKey(HistoryKey)) db.Sidecars[HistoryKey] = Header(HistoryV1, 0);
        }

        private static byte[] Header(uint version, int count) => WalFactsCodec.EncodeFacts(w => { w.Write(version); w.Write(count); });

        internal static bool TryFind(WorldDatabase db, Guid match, out DiceMatchReceipt receipt, out byte[] digest)
        {
            receipt = default;
            digest = null;
            byte[] bytes = Ledger(db, out int count);
            byte[] id = match.ToByteArray();
            for (int i = 0, at = 8; i < count; i++, at += LedgerEntryBytes)
            {
                int k = 0;
                while (k < 16 && bytes[at + k] == id[k]) k++;
                if (k < 16) continue;
                digest = new byte[32];
                Buffer.BlockCopy(bytes, at + 16, digest, 0, 32);
                var outcome = (DiceMatchOutcome)bytes[at + 56];
                if (outcome != DiceMatchOutcome.Completed && outcome != DiceMatchOutcome.Cancelled)
                    throw new InvalidDataException("Invalid dice match outcome.");
                receipt = new DiceMatchReceipt(DiceMatchStatus.AlreadyRecorded, outcome, BitConverter.ToUInt64(bytes, at + 48));
                return true;
            }
            // Cancellations can evict a receipt before 200 later games have actually completed. Such a result is
            // still an authoritative decision; its operation number, unlike its terms, is no longer available.
            if (count == MaxLedger)
            {
                var row = ReadHistory(db).Find(m => m.MatchId == match);
                if (row != null)
                {
                    digest = Digest(row);
                    receipt = new DiceMatchReceipt(DiceMatchStatus.AlreadyRecorded, row.Outcome);
                    return true;
                }
            }
            return false;
        }

        private static byte[] Ledger(WorldDatabase db, out int count)
        {
            count = 0;
            if (!db.Sidecars.TryGetValue(LedgerKey, out byte[] bytes)) return null;
            if (bytes == null || bytes.Length < 8 || BitConverter.ToUInt32(bytes, 0) != LedgerV1)
                throw new InvalidDataException("Unsupported dice match ledger.");
            count = BitConverter.ToInt32(bytes, 4);
            if (count < 0 || count > MaxLedger || bytes.Length != 8 + (long)count * LedgerEntryBytes)
                throw new InvalidDataException("Invalid dice match ledger length.");
            return bytes;
        }

        /// <summary>Adds one terminal decision. Shared by the live commit and WAL replay, so eviction is identical.</summary>
        internal static void Append(WorldDatabase db, DiceMatchResult result, ulong operationId)
        {
            Check(result);
            EnsureCreated(db);
            if (TryFind(db, result.MatchId, out _, out _)) throw new InvalidDataException("Repeated dice match result.");
            byte[] old = Ledger(db, out int count);
            int drop = count == MaxLedger ? 1 : 0;
            var next = new byte[8 + (count - drop + 1) * LedgerEntryBytes];
            Buffer.BlockCopy(Header(LedgerV1, count - drop + 1), 0, next, 0, 8);
            Buffer.BlockCopy(old, 8 + drop * LedgerEntryBytes, next, 8, (count - drop) * LedgerEntryBytes);
            int at = next.Length - LedgerEntryBytes;
            Buffer.BlockCopy(result.MatchId.ToByteArray(), 0, next, at, 16);
            Buffer.BlockCopy(Digest(result), 0, next, at + 16, 32);
            Buffer.BlockCopy(BitConverter.GetBytes(operationId), 0, next, at + 48, 8);
            next[at + 56] = (byte)result.Outcome;

            byte[] history = null;
            if (result.Outcome == DiceMatchOutcome.Completed)
            {
                var rows = ReadHistory(db);
                rows.Add(result);
                if (rows.Count > MaxHistory) rows.RemoveRange(0, rows.Count - MaxHistory);
                history = WalFactsCodec.EncodeFacts(w =>
                {
                    w.Write(HistoryV1);
                    w.Write(rows.Count);
                    foreach (var row in rows) Write(w, row);
                });
            }
            db.Sidecars[LedgerKey] = next;
            if (history != null) db.Sidecars[HistoryKey] = history;
        }

        // Every call decodes its own copy, so a caller cannot edit the stored rows.
        internal static List<DiceMatchResult> ReadHistory(WorldDatabase db)
        {
            var rows = new List<DiceMatchResult>();
            if (!db.Sidecars.TryGetValue(HistoryKey, out byte[] bytes)) return rows;
            if (bytes == null || bytes.Length < 8 || bytes.Length > MaxHistoryBytes)
                throw new InvalidDataException("Invalid dice match history length.");
            using (var stream = new MemoryStream(bytes, false))
            using (var r = new BinaryReader(stream, Encoding.UTF8))
            {
                if (r.ReadUInt32() != HistoryV1) throw new InvalidDataException("Unsupported dice match history.");
                int count = r.ReadInt32();
                if (count < 0 || count > MaxHistory) throw new InvalidDataException("Invalid dice match history count.");
                var seen = new HashSet<Guid>();
                for (int i = 0; i < count; i++)
                {
                    var row = Read(r);
                    if (row.Outcome != DiceMatchOutcome.Completed || !seen.Add(row.MatchId))
                        throw new InvalidDataException("Invalid or repeated dice match history row.");
                    rows.Add(row);
                }
                if (stream.Position != stream.Length) throw new InvalidDataException("Extra dice match history bytes.");
            }
            return rows;
        }

        // Names and the clock are descriptive. Everything that decides the result or the payout is in the digest.
        internal static byte[] Digest(DiceMatchResult m)
        {
            byte[] bytes = WalFactsCodec.EncodeFacts(w =>
            {
                w.Write((byte)1);
                WriteTerms(w, m);
                foreach (var s in m.Seats) WriteSeat(w, s);
            });
            using (var sha = SHA256.Create()) return sha.ComputeHash(bytes);
        }

        private static void WriteTerms(BinaryWriter w, DiceMatchResult m)
        {
            w.Write(m.MatchId.ToByteArray());
            w.Write(m.EscrowId.ToByteArray());
            w.Write(m.Mode);
            w.Write((byte)m.Outcome);
            w.Write(m.Currency);
            w.Write(m.Stake);
            w.Write((byte)m.Seats.Length);
        }

        private static void WriteSeat(BinaryWriter w, DiceMatchSeat s)
        {
            w.Write(s.Player.ToByteArray());
            foreach (int score in s.Scores) w.Write((byte)score);
            w.Write((byte)s.Pairs);
            w.Write((byte)s.Triples);
        }

        internal static void Write(BinaryWriter w, DiceMatchResult m)
        {
            Check(m);
            WriteTerms(w, m);
            w.Write(m.EndedUtcMs);
            foreach (var s in m.Seats)
            {
                WriteSeat(w, s);
                w.Write(s.Name);
            }
        }

        internal static DiceMatchResult Read(BinaryReader r)
        {
            try
            {
                var m = new DiceMatchResult
                {
                    MatchId = ReadId(r), EscrowId = ReadId(r), Mode = r.ReadByte(), Outcome = (DiceMatchOutcome)r.ReadByte(),
                    Currency = r.ReadByte(), Stake = r.ReadUInt16(),
                };
                int seats = r.ReadByte();
                if (seats > DiceGame.MaxSeats) throw new InvalidDataException("Invalid dice match seats.");
                m.EndedUtcMs = r.ReadInt64();
                m.Seats = new DiceMatchSeat[seats];
                for (int i = 0; i < seats; i++)
                    m.Seats[i] = new DiceMatchSeat
                    {
                        Player = ReadId(r), Scores = new int[] { r.ReadByte(), r.ReadByte(), r.ReadByte() },
                        Pairs = r.ReadByte(), Triples = r.ReadByte(), Name = r.ReadString(),
                    };
                Check(m);
                return m;
            }
            catch (Exception ex) when (ex is IOException || ex is FormatException || ex is ArgumentException) // A bad string length is a plain IOException.
            {
                throw new InvalidDataException("Truncated or damaged dice match result.", ex);
            }
        }

        private static Guid ReadId(BinaryReader r)
        {
            byte[] bytes = r.ReadBytes(16);
            if (bytes.Length != 16) throw new EndOfStreamException();
            return new Guid(bytes);
        }

        internal static void Check(DiceMatchResult m)
        {
            bool ok = m != null && m.MatchId != Guid.Empty && m.MatchId != m.EscrowId && m.Mode <= 1 && m.Currency < 4 &&
                (m.Outcome == DiceMatchOutcome.Completed || m.Outcome == DiceMatchOutcome.Cancelled) &&
                (m.Stake > 0) == (m.EscrowId != Guid.Empty) && m.EndedUtcMs >= 0 &&
                m.Seats != null && m.Seats.Length >= 2 && m.Seats.Length <= DiceGame.MaxSeats &&
                m.Seats.Select(s => s.Player).Distinct().Count() == m.Seats.Length;
            // Three Rounds scores one hand per round (at most 18 + 12); Liar's Dice marks its only winner.
            if (ok)
                foreach (var s in m.Seats)
                    ok &= s.Player != Guid.Empty && s.Name != null && s.Name.Length <= MaxNameChars && s.Scores?.Length == 3 &&
                        s.Scores.All(x => x >= 0 && x <= (m.Mode == 1 ? 1 : 30)) && s.Pairs >= 0 && s.Triples >= 0 &&
                        s.Pairs + s.Triples <= DiceGame.Rounds &&
                        (m.Mode == 0 || s.Scores[1] + s.Scores[2] + s.Pairs + s.Triples == 0) &&
                        (m.Outcome == DiceMatchOutcome.Completed || s.Total + s.Pairs + s.Triples == 0);
            if (ok && m.Mode == 1 && m.Outcome == DiceMatchOutcome.Completed) ok = m.Seats.Sum(s => s.Total) == 1;
            if (!ok) throw new InvalidDataException("Invalid dice match result.");
        }

        /// <summary>Complete check of both sidecars, before a host opens its writer and before a transfer.</summary>
        internal static IReadOnlyList<DiceMatchResult> Validate(WorldDatabase db, IReadOnlyDictionary<Guid, bool> closingByMatch)
        {
            bool ledgerKey = db.Sidecars.ContainsKey(LedgerKey), historyKey = db.Sidecars.ContainsKey(HistoryKey);
            if (ledgerKey != historyKey || !ledgerKey && closingByMatch.Count != 0)
                throw new InvalidDataException("Dice match storage is incomplete.");
            if (!ledgerKey) return Array.Empty<DiceMatchResult>();
            if (!IsEnabled(db)) throw new InvalidDataException("Dice match storage exists without its required world feature.");
            byte[] bytes = Ledger(db, out int count);
            var known = new Dictionary<Guid, int>(count);
            ulong last = 0;
            for (int i = 0, at = 8; i < count; i++, at += LedgerEntryBytes)
            {
                var id = new byte[16];
                Buffer.BlockCopy(bytes, at, id, 0, 16);
                var match = new Guid(id);
                ulong op = BitConverter.ToUInt64(bytes, at + 48);
                if (match == Guid.Empty || known.ContainsKey(match) || op == 0 || op < last || op > db.LastOperationId ||
                    bytes[at + 56] != (byte)DiceMatchOutcome.Completed && bytes[at + 56] != (byte)DiceMatchOutcome.Cancelled)
                    throw new InvalidDataException("Invalid or conflicting dice match ledger entry.");
                known.Add(match, at);
                last = op;
            }
            var historyIds = new HashSet<Guid>();
            var history = ReadHistory(db);
            foreach (var row in history)
            {
                historyIds.Add(row.MatchId);
                if (!known.TryGetValue(row.MatchId, out int at))
                {
                    if (count == MaxLedger) continue; // Many later cancellations may outlive the row's receipt.
                    throw new InvalidDataException("A dice match history row has no ledger entry.");
                }
                byte[] digest = Digest(row);
                for (int k = 0; k < 32; k++)
                    if (bytes[at + 16 + k] != digest[k]) throw new InvalidDataException("Dice match history contradicts its ledger.");
                if (bytes[at + 56] != (byte)row.Outcome) throw new InvalidDataException("Dice match history contradicts its ledger.");
            }
            foreach (var link in closingByMatch)
            {
                bool hasDecision = known.ContainsKey(link.Key) || historyIds.Contains(link.Key);
                if (!link.Value && hasDecision)
                    throw new InvalidDataException("A closed dice match still holds open stakes.");
                if (link.Value && !hasDecision && count != MaxLedger)
                    throw new InvalidDataException("A pending dice payout has no terminal decision.");
            }
            return history;
        }

        internal static void FillLedgerForTest(WorldDatabase db)
        {
            var next = new byte[8 + MaxLedger * LedgerEntryBytes];
            Buffer.BlockCopy(Header(LedgerV1, MaxLedger), 0, next, 0, 8);
            for (int i = 0, at = 8; i < MaxLedger; i++, at += LedgerEntryBytes)
            {
                Buffer.BlockCopy(Guid.NewGuid().ToByteArray(), 0, next, at, 16);
                Buffer.BlockCopy(BitConverter.GetBytes(db.LastOperationId), 0, next, at + 48, 8);
                next[at + 56] = (byte)DiceMatchOutcome.Cancelled;
            }
            db.Sidecars[LedgerKey] = next;
        }
    }
}
