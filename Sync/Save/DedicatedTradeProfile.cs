using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // One slot/identity/world family; epochs are scoped on each row so replaced-world work stays available for review.
    internal sealed class DedicatedTradeProfile
    {
        internal const long MaxFileBytes = 64L * 1024 * 1024;
        private const int Version = 1;
        private const int MaxRows = 100000;
        private readonly string _path;
        private bool _preserveBackup;
        private uint _authorityBubble, _authorityEpoch, _authorityLeader;
        private bool _authorityReviewDirty;
        private const float ReviewAfterSeconds = 30f;
        private readonly Dictionary<Guid, float> _dispatchAttempts = new Dictionary<Guid, float>();

        internal readonly Guid Scope;
        internal readonly TradeSaleJournal Sales = new TradeSaleJournal();
        internal readonly CargoTradeJournal Cargo = new CargoTradeJournal();

        private DedicatedTradeProfile(string path, Guid scope)
        {
            _path = path;
            Scope = scope;
        }

        internal static string PathFor(string directory, string slotFileName, Guid baseWorld, Guid playerId)
        {
            if (baseWorld == Guid.Empty || playerId == Guid.Empty ||
                string.IsNullOrEmpty(slotFileName) || Path.GetFileName(slotFileName) != slotFileName)
                throw new ArgumentException("Dedicated trade profile needs a verified world, slot and player.");
            return Path.Combine(directory, "SailwindCoop-Trades", slotFileName, playerId.ToString("N"), baseWorld.ToString("N") + ".dat");
        }



        internal static DedicatedTradeProfile Open(string path, Guid baseWorld, Guid scope,
            Func<Dictionary<string, string>> readLegacy)
        {
            if (scope == Guid.Empty || baseWorld == Guid.Empty)
                throw new ArgumentException("Dedicated trade profile scope has not been verified.");

            bool existing = File.Exists(path) || File.Exists(path + ".bak");
            bool recovered = false;
            var profile = existing
                ? AtomicSaveFile.Read(path, stream => Read(stream, path, scope), out recovered)
                : new DedicatedTradeProfile(path, scope);
            profile._preserveBackup = recovered;
            // A reconstructed ledger cannot prove whether the last leader received a pending row.
            // Same-session retries use this live object; cold/reconnect or an epoch change opens anew.
            bool changed = existing && profile.MovePendingTradesToReview();
            if (!existing && readLegacy != null)
            {
                var old = readLegacy();
                if (old != null)
                {
                    var legacySales = new TradeSaleJournal();
                    legacySales.LoadProfile(old, baseWorld);
                    foreach (var row in legacySales.Pending.Concat(legacySales.NeedsReconciliation))
                        profile.Sales.NeedsReconciliation[row.Key] = row.Value;
                    var legacyCargo = new CargoTradeJournal();
                    legacyCargo.LoadProfile(old, baseWorld);
                    profile.Cargo.NeedsReconciliation.AddRange(legacyCargo.Pending.Concat(legacyCargo.NeedsReconciliation)
                        .GroupBy(row => row.Trade).Select(rows => rows.First()));
                }
                // Do not import Classic checkout data into the replay queue. These input records did not bind an identity.
            }
            if (!existing || changed) profile.Save();
            return profile;
        }

        internal bool ObserveAuthority(uint bubbleId, uint bubbleEpoch, uint leaderNetId)
        {
            if (bubbleId == 0 || bubbleEpoch == 0 || leaderNetId == 0) return false;
            if (_authorityBubble != 0 && (_authorityBubble != bubbleId ||
                _authorityEpoch != bubbleEpoch || _authorityLeader != leaderNetId))
            {
                // A former leader may already have applied the operation. Neither its receipt
                // cache nor its per-batch progress is a verified part of the new assignment.
                _authorityReviewDirty |= MovePendingTradesToReview();
                _dispatchAttempts.Clear();
            }
            if (_authorityReviewDirty)
            {
                Save();
                _authorityReviewDirty = false;
            }
            _authorityBubble = bubbleId;
            _authorityEpoch = bubbleEpoch;
            _authorityLeader = leaderNetId;
            return true;
        }

        // Bind only the local purchase's confirmed author/prefab. Authority changes and cold
        // starts already move unresolved sales to review, where a late grant cannot re-arm them.
        internal bool BindWalletSale(Guid author, int prefab, int instance, float now)
        {
            if (author == Guid.Empty || instance <= 0) return false;
            foreach (var row in Sales.Pending)
            {
                var sale = row.Value;
                if (sale.World != Scope || !sale.WalletTrade || sale.Author != author ||
                    sale.Prefab != prefab || sale.Instance != 0) continue;
                // The network poll can receive this grant before the expiry tick in the same frame.
                // Leave an expired wait in place for reconciliation; never turn it into a new send.
                if (_dispatchAttempts.TryGetValue(row.Key, out float deadline) && now >= deadline) return false;
                sale.Instance = instance;
                _dispatchAttempts.Remove(row.Key); // Only a binding wait, never an actual send.
                return true;
            }
            return false;
        }

        // Real sends are single-shot: transport failure cannot prove that a leader did not
        // receive the operation. For an unbound wallet sale the same 30s deadline bounds the
        // wait for its grant instead. No message is sent or automatically redelivered.
        internal bool TryBeginDispatch(Guid trade, float now)
        {
            if (trade == Guid.Empty || _authorityBubble == 0 || _dispatchAttempts.ContainsKey(trade)) return false;
            bool pendingSale = Sales.Pending.TryGetValue(trade, out var sale) && sale.World == Scope;
            if (!pendingSale && !Cargo.Pending.Exists(row => row.Trade == trade && row.World == Scope)) return false;
            _dispatchAttempts.Add(trade, now + ReviewAfterSeconds);
            return !pendingSale || !sale.WalletTrade || sale.Author == Guid.Empty || sale.Instance > 0;
        }

        internal void CompleteDispatch(Guid trade) => _dispatchAttempts.Remove(trade);

        internal bool ReviewExpiredDispatches(float now)
        {
            if (_dispatchAttempts.Count == 0) return false;
            List<Guid> expired = null;
            foreach (var attempt in _dispatchAttempts)
                if (now >= attempt.Value) (expired ?? (expired = new List<Guid>())).Add(attempt.Key);
            if (expired == null) return false;
            bool changed = false;
            foreach (Guid id in expired)
            {
                _dispatchAttempts.Remove(id);
                if (Sales.Pending.TryGetValue(id, out var sale))
                {
                    Sales.NeedsReconciliation[id] = sale;
                    Sales.Pending.Remove(id);
                    changed = true;
                }
                var cargo = Cargo.Pending.Find(row => row.Trade == id);
                if (cargo != null)
                {
                    Cargo.NeedsReconciliation.Add(cargo);
                    Cargo.Pending.Remove(cargo);
                    changed = true;
                }
            }
            return changed;
        }

        private bool MovePendingTradesToReview()
        {
            bool changed = false;
            foreach (var row in Sales.Pending.ToArray())
            {
                Sales.NeedsReconciliation[row.Key] = row.Value;
                Sales.Pending.Remove(row.Key);
                changed = true;
            }
            for (int i = Cargo.Pending.Count - 1; i >= 0; i--)
            {
                TradePurchaseMsg row = Cargo.Pending[i];
                if (!Cargo.NeedsReconciliation.Any(v => v.World == row.World && v.Trade == row.Trade))
                    Cargo.NeedsReconciliation.Add(row);
                Cargo.Pending.RemoveAt(i);
                changed = true;
            }
            return changed;
        }

        internal void Save()
        {
            var values = new Dictionary<string, string>();
            Sales.SaveProfile(values);
            Cargo.SaveProfile(values);
            if (values.Count > MaxRows) throw new InvalidDataException("Dedicated trade profile exceeds its record limit.");
            Directory.CreateDirectory(Path.GetDirectoryName(_path));
            AtomicSaveFile.Write(_path, stream =>
            {
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                {
                    writer.Write(Version);
                    writer.Write(values.Count);
                    foreach (var row in values)
                    {
                        writer.Write(row.Key);
                        writer.Write(row.Value);
                    }
                }
                if (stream.Length > MaxFileBytes)
                    throw new InvalidDataException("Dedicated trade profile exceeds its size limit.");
            }, _preserveBackup);
            _preserveBackup = false;
        }

        private static DedicatedTradeProfile Read(Stream stream, string path, Guid scope)
        {
            if (stream.Length > MaxFileBytes) throw new InvalidDataException("Dedicated trade profile exceeds its size limit.");
            var values = new Dictionary<string, string>();
            using (var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true))
            {
                if (reader.ReadInt32() != Version) throw new InvalidDataException("Unknown Dedicated trade profile version.");
                int count = reader.ReadInt32();
                if (count < 0 || count > MaxRows) throw new InvalidDataException("Invalid Dedicated trade record count.");
                for (int i = 0; i < count; i++) values.Add(reader.ReadString(), reader.ReadString());
                if (stream.Position != stream.Length) throw new InvalidDataException("Trailing Dedicated trade profile data.");
            }
            var profile = new DedicatedTradeProfile(path, scope);
            profile.Sales.LoadProfile(values);
            profile.Cargo.LoadProfile(values);
            return profile;
        }
    }
}
