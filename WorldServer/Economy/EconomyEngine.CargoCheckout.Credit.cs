using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        internal const byte CreditBatchFactsVersion = 6;
        internal const string BatchCreditTransferRefusal = "Portable JSON cannot preserve bulk cargo credit and its collateral; use a full WorldPack.";
        internal Action<WorldDatabase> FenceBulkCargoCredit;
        private bool CanPrepareBulkCargoCredit => _db.IsDurableCommandWorld &&
            (_db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) == 0 && _wal?.CanWriteDurableCommands == true &&
            (_wal.CanWriteDurableFeature(DurableWorldFeatures.CargoBatchCreditV1) || FenceBulkCargoCredit != null);

        private bool TryFenceBulkCargoCredit()
        {
            if (!CanPrepareBulkCargoCredit) return false;
            if (!_wal.CanWriteDurableFeature(DurableWorldFeatures.CargoBatchCreditV1))
            {
                try { FenceBulkCargoCredit(_db); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException || ex is InvalidOperationException)
                { return false; }
            }
            return _wal.CanWriteDurableFeature(DurableWorldFeatures.CargoBatchCreditV1);
        }

        private readonly struct CreditUnit
        {
            internal readonly int Principal, Interest;
            internal CreditUnit(int principal, int interest) { Principal = principal; Interest = interest; }
            internal bool Valid => Principal > 0 && Interest >= 0 && (long)Principal + Interest <= int.MaxValue;
        }

        private static bool SameCreditTerms(CargoPlan a, CargoPlan b)
        {
            if (a.NewPrincipal != b.NewPrincipal || a.NewInterest != b.NewInterest || a.Repaid != b.Repaid ||
                (a.CreditRows?.Count ?? 0) != (b.CreditRows?.Count ?? 0)) return false;
            for (int i = 0; i < (a.CreditRows?.Count ?? 0); i++)
                if (a.CreditRows[i].Principal != b.CreditRows[i].Principal || a.CreditRows[i].Interest != b.CreditRows[i].Interest) return false;
            return true;
        }

        private const byte CreditCheckoutFactsVersion = 3, CreditPayoffFactsVersion = 4;
        private const string CreditLedgerKey = "cargo.v1.credit";
        // Same ceiling as the registered price-grid entities.
        private const int CreditRowBytes = 33;
        private byte[] _creditCacheBlob;
        private SortedDictionary<uint, CargoCreditDebt> _creditCache;

        private sealed class CargoCreditDebt
        {
            public Guid Owner;
            public uint ItemId;
            public int Port, Principal, Interest;
            public byte Currency;
            public int Due => checked(Principal + Interest);
        }

        private SortedDictionary<uint, CargoCreditDebt> ReadCreditLedger()
        {
            if (!_db.Sidecars.TryGetValue(CreditLedgerKey, out byte[] bytes))
            {
                if (_creditCacheBlob != null) _creditCache = null;
                _creditCacheBlob = null;
                return _creditCache ?? (_creditCache = new SortedDictionary<uint, CargoCreditDebt>());
            }
            if (ReferenceEquals(bytes, _creditCacheBlob) && _creditCache != null) return _creditCache;
            var ledger = DecodeCreditLedger(bytes);
            _creditCacheBlob = bytes;
            return _creditCache = ledger;
        }

        private static SortedDictionary<uint, CargoCreditDebt> DecodeCreditLedger(byte[] bytes)
        {
            var result = new SortedDictionary<uint, CargoCreditDebt>();
            if (bytes == null || bytes.Length % CreditRowBytes != 0 || bytes.Length / CreditRowBytes > PriceGridCargoLimit)
                throw new InvalidDataException("Invalid authoritative cargo credit ledger.");
            using var reader = new BinaryReader(new MemoryStream(bytes, false));
            while (reader.BaseStream.Position < reader.BaseStream.Length)
            {
                var debt = new CargoCreditDebt { ItemId = reader.ReadUInt32(), Owner = new Guid(reader.ReadBytes(16)),
                    Port = reader.ReadInt32(), Principal = reader.ReadInt32(), Interest = reader.ReadInt32(),
                    Currency = reader.ReadByte() };
                if (debt.ItemId == 0 || debt.ItemId > int.MaxValue || debt.Owner == Guid.Empty || debt.Port < 0 ||
                    debt.Principal <= 0 || debt.Interest < 0 || debt.Principal > int.MaxValue - debt.Interest ||
                    debt.Currency > 2 || result.ContainsKey(debt.ItemId))
                    throw new InvalidDataException("Invalid authoritative cargo credit row.");
                result.Add(debt.ItemId, debt);
            }
            return result;
        }

        // Native Solo contains no authoritative debt ledger. A guest's unrelated loan may remain in
        // the retained hosted world, but no owner's debt or projected collateral may be exported free.
        internal static void RequireNativeCreditExportable(WorldDatabase snapshot, Guid owner, bool projected)
        {
            if (!snapshot.Sidecars.TryGetValue(CreditLedgerKey, out byte[] bytes)) return;
            foreach (var debt in DecodeCreditLedger(bytes).Values)
                if (owner == Guid.Empty || owner == debt.Owner || (projected && snapshot.Items.TryGetValue(debt.ItemId, out var item) &&
                    item?.Placement != ItemPlacementKind.Tombstone))
                    throw new InvalidDataException("Repay outstanding cargo credit before exporting its borrower or collateral to Solo. Keep the complete hosted world.");
        }

        private static byte[] EncodeCreditLedger(SortedDictionary<uint, CargoCreditDebt> rows) =>
            EncodeFacts(w =>
            {
                foreach (var row in rows.Values)
                {
                    w.Write(row.ItemId); w.Write(row.Owner.ToByteArray()); w.Write(row.Port);
                    w.Write(row.Principal); w.Write(row.Interest); w.Write(row.Currency);
                }
            });

        internal bool IsCargoCreditCollateral(uint itemId)
        {
            lock (_txLock) return ReadCreditLedger().ContainsKey(itemId);
        }

        internal static bool HasCargoCreditLedger(WorldDatabase db)
            => db != null && db.Sidecars.TryGetValue(CreditLedgerKey, out byte[] bytes) && bytes != null && bytes.Length > 0;

        internal static bool IsCargoCreditCollateral(WorldDatabase db, uint itemId)
        {
            if (db == null || !db.Sidecars.TryGetValue(CreditLedgerKey, out byte[] bytes) || bytes == null || bytes.Length == 0) return false;
            try { return DecodeCreditLedger(bytes).ContainsKey(itemId); }
            catch (InvalidDataException) { return true; }
        }

        internal int[] CargoCreditCollateral()
        {
            lock (_txLock)
            {
                var rows = ReadCreditLedger();
                var result = new int[rows.Count];
                int index = 0;
                foreach (uint itemId in rows.Keys) result[index++] = (int)itemId;
                return result;
            }
        }

        private void PurgeCreditLedgerForReset(Guid playerId, HashSet<uint> removedItemIds)
        {
            if (!_db.Sidecars.ContainsKey(CreditLedgerKey)) return;
            var current = ReadCreditLedger();
            if (current.Count == 0) return;
            SortedDictionary<uint, CargoCreditDebt> kept = null;
            foreach (var kv in current)
            {
                bool drop = (playerId != Guid.Empty && kv.Value.Owner == playerId) ||
                            (removedItemIds != null && removedItemIds.Contains(kv.Key));
                if (drop)
                {
                    if (kept == null)
                    {
                        kept = new SortedDictionary<uint, CargoCreditDebt>();
                        foreach (var prior in current)
                        {
                            if (prior.Key == kv.Key) break;
                            kept.Add(prior.Key, prior.Value);
                        }
                    }
                    continue;
                }
                kept?.Add(kv.Key, kv.Value);
            }
            if (kept == null) return;
            if (kept.Count == 0)
            {
                _db.Sidecars.Remove(CreditLedgerKey);
                _creditCacheBlob = null;
                _creditCache = null;
                return;
            }
            byte[] encoded = EncodeCreditLedger(kept);
            _db.Sidecars[CreditLedgerKey] = encoded;
            _creditCacheBlob = encoded;
            _creditCache = kept;
        }

        private static bool TryBorrow(CargoTradeCatalog catalog, CargoPlan plan, PlayerRecord player,
            SortedDictionary<uint, CargoCreditDebt> loans, int price, out string detail)
        {
            detail = "No verified credit offer for this player and warehouse.";
            if (catalog.Credit == null || !catalog.Credit.Ports.TryGetValue(plan.Port.Id, out var profile) ||
                plan.TreasuryId != Guid.Empty || player.Reputation == null || player.Reputation.Length <= plan.Port.Currency)
                return false;
            int points = player.Reputation[plan.Port.Currency];
            if (points < profile.MinPoints || points > profile.MaxPoints) return false;

            if (catalog.Credit.Native && plan.WalletAtQuote < 0)
            {
                detail = "Native credit is unavailable while your lender-currency balance is negative.";
                return false;
            }

            // This one-lender, fixed-rate native profile makes recomputing
            // principal / pinned smooth FX identical to the native reservation
            // stored at origination. Never use live/client rate observations.
            double available = profile.CreditUnits;
            double lenderRate = catalog.Rates[plan.Port.Currency];
            double reserved = 0d;
            foreach (var existing in loans.Values)
            {
                if (existing.Owner != player.PlayerId || existing.Currency != plan.Port.Currency) continue;
                if (catalog.Credit.Native) reserved += existing.Principal / lenderRate;
                else available -= existing.Principal / lenderRate; // preserve the pinned Format 1 calculation
            }
            if (catalog.Credit.Native) available = Math.Max(0d, available - reserved);
            // EO subtracts each preceding unit's reservation sequentially from the
            // same binary64 balance; summing first and dividing once changes boundary cases.
            if (plan.Grants != null) foreach (var granted in plan.Grants) available -= granted.Principal / lenderRate;
            int principal = (int)Math.Min(price, Math.Max(0.0, Math.Floor(available * lenderRate)));
            long interest = (long)Math.Ceiling(principal * profile.Interest - 1e-8);
            if (principal <= 0 || interest < 0 || principal + interest > int.MaxValue)
            {
                detail = "No verified remaining cargo credit.";
                return false;
            }
            if ((long)plan.NewPrincipal + principal > int.MaxValue || (long)plan.NewInterest + interest > int.MaxValue)
            { detail = "Bulk cargo credit exceeds the supported total."; return false; }
            (plan.Grants ??= new List<CreditUnit>()).Add(new CreditUnit(principal, (int)interest));
            plan.NewPrincipal += principal;
            plan.NewInterest += (int)interest;
            plan.FinanceDetail = "Borrow " + plan.NewPrincipal + "; total repayment " + ((long)plan.NewPrincipal + plan.NewInterest) + " local coins.";
            return true;
        }

        // Loans.Collect charges the recorded principal plus interest. Unlike a
        // sale, neither condition nor the current market price changes that sum.
        private bool TryPlanPayoff(CargoTradeCatalog catalog, Guid actor, UnityEngine.Vector3 position,
            CargoTradeQuoteRequestMsg request, out CargoPlan plan, out CargoTxCode code, out string detail)
        {
            plan = null; code = CargoTxCode.Rejected;
            detail = "Only the borrower can repay a verified loan at its original warehouse.";
            uint id = request.PayoffItemId;
            if (!request.IsStandalonePayoff || request.RequestId == Guid.Empty || actor == Guid.Empty ||
                catalog.PriceGrid?.NativeQuotes != true || catalog.Credit?.Native != true ||
                !ReadCreditLedger().TryGetValue(id, out var debt) || debt.Owner != actor ||
                !catalog.Credit.Ports.ContainsKey(debt.Port) || !catalog.Ports.TryGetValue(debt.Port, out var port) ||
                debt.Currency != port.Currency || !_db.Players.TryGetValue(actor, out var player) ||
                !ReadPriceGridCargo().Contains(id)) return false;

            detail = "Place your pledged crate in the original warehouse and stand next to it.";
            if (!_db.Items.TryGetValue(id, out var item) || item.ItemId != id || !item.IsSold ||
                item.OwnerPlayerId != actor || item.AccessMode != ItemAccessMode.Personal || item.MissionIndex >= 0 ||
                item.Placement != ItemPlacementKind.WorldShore || item.HolderPlayerId != Guid.Empty ||
                item.ParentItemId != 0 || item.Nailed || item.VesselId != Guid.Empty ||
                WorldServerHost.HasNonWorldSceneMetadata(item.SceneKey) || !port.TryGoodForPrefab(item.PrefabIndex, out _) ||
                !IsFiniteVec3(position) || !IsFiniteVec3(item.LocalPos) || !port.ContainsSaleCargo(item.LocalPos) ||
                (position - port.Anchor).sqrMagnitude > 35f * 35f || (position - item.LocalPos).sqrMagnitude > 4f * 4f)
                return false;

            var wallet = ResolveActiveWallet(player, out var treasury);
            detail = "Repayment requires enough personal coins in the lender's currency.";
            if (treasury != null || wallet == null || debt.Currency >= wallet.Length || wallet[debt.Currency] < debt.Due)
                return false;
            plan = new CargoPlan { Request = request, Port = port, Repaid = debt.Due, NetCost = debt.Due,
                WalletAtQuote = wallet[debt.Currency], WalletAfter = wallet[debt.Currency] - debt.Due,
                FinanceDetail = "Principal " + debt.Principal + " + interest " + debt.Interest + ". Keep the crate sealed." };
            code = CargoTxCode.Ok; detail = "";
            return true;
        }

        // Replay the exact committed change, not the current provider inputs or
        // reputation. Apply wallet, collateral and receipt in the same WAL operation.
        private byte[] CreditAfterCheckout(Guid actor, Guid treasury, byte currency, int port,
            IReadOnlyList<ItemRecord> sold, IReadOnlyList<ItemRecord> granted, int principal, int interest, bool creditFacts, uint payoff, int netCost, List<CreditUnit> batch)
        {
            var current = ReadCreditLedger();
            var rows = creditFacts ? new SortedDictionary<uint, CargoCreditDebt>(current) : current;
            bool changed = false;
            if (payoff != 0)
            {
                if (!creditFacts || principal != 0 || interest != 0 || sold.Count != 0 || granted.Count != 0 ||
                    treasury != Guid.Empty || !rows.TryGetValue(payoff, out var debt) || debt.Owner != actor ||
                    debt.Currency != currency || debt.Port != port || debt.Due != netCost)
                    throw new InvalidDataException("Invalid standalone cargo repayment.");
                rows.Remove(payoff);
                changed = true;
            }
            if (sold.Count > 0 && batch != null && sold.Count != batch.Count)
                throw new InvalidDataException("Invalid bulk collateral count.");
            for (int i = 0; i < sold.Count; i++)
            {
                var item = sold[i];
                var expected = batch == null ? default : batch[i];
                if (!rows.TryGetValue(item.ItemId, out var loan))
                {
                    if (expected.Principal != 0 || expected.Interest != 0)
                        throw new InvalidDataException("Missing bulk collateral.");
                    continue;
                }
                if (!creditFacts || principal != 0 || loan.Owner != actor || treasury != Guid.Empty ||
                    loan.Currency != currency || loan.Port != port || (sold.Count != 1 && batch == null) || granted.Count != 0 ||
                    (batch != null && (expected.Principal != loan.Principal || expected.Interest != loan.Interest)))
                    throw new InvalidDataException("Invalid cargo collateral settlement.");
                rows.Remove(item.ItemId);
                changed = true;
            }
            if (principal != 0 || interest != 0)
            {
                if (!creditFacts || treasury != Guid.Empty || currency > 2 || sold.Count != 0 ||
                    granted.Count != (batch?.Count ?? 1) || granted.Count == 0 || granted.Count > CargoTxWire.NativeLimit ||
                    rows.Count + granted.Count > PriceGridCargoLimit)
                    throw new InvalidDataException("Invalid cargo credit grant.");
                for (int i = 0; i < granted.Count; i++)
                {
                    uint id = granted[i].ItemId;
                    var unit = batch == null ? new CreditUnit(principal, interest) : batch[i];
                    if (rows.ContainsKey(id) || !unit.Valid || id == 0 ||
                        (batch != null && (granted[i].OwnerPlayerId != actor || granted[i].AccessMode != ItemAccessMode.Personal)))
                        throw new InvalidDataException("Invalid cargo credit grant.");
                    rows.Add(id, new CargoCreditDebt { ItemId = id, Owner = actor, Currency = currency, Port = port,
                        Principal = unit.Principal, Interest = unit.Interest });
                }
                changed = true;
            }
            if (creditFacts && !changed) throw new InvalidDataException("Cargo credit facts had no loan change.");
            return changed ? EncodeCreditLedger(rows) : null;
        }
    }
}
