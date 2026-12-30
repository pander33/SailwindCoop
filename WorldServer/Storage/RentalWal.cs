using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // Private to the authority: intentionally no packet handler or advertised capability.
    // The host must attest EO's unowned/eligible sign, measured condition and absence of
    // collateral; those facts are NOT derivable from VesselRecord or from player input.
    internal sealed class RentalWal : IWalRecordHandler
    {
        private const byte Tag = 253, ReturnBasisTag = 252;
        internal const DurableWorldFeatures BasisFeature = DurableWorldFeatures.RentalReturnBasisV1;
        internal static bool HasReturnBasis(byte[] facts) => facts != null && facts.Length > 0 && facts[0] == ReturnBasisTag;
        internal const DurableWorldFeatures Feature = DurableWorldFeatures.OpenWorldRentalsV1;
        internal static bool IsReserved(string key) =>
            key != null && key.StartsWith(RentalLease.Prefix, StringComparison.OrdinalIgnoreCase);
        internal static bool NeedsModernFence(byte[] facts) =>
            facts != null && facts.Length >= 2 && facts[0] == Tag && facts[1] != 1;
        internal static void RequireMarkedCheckpoint(WorldDatabase db)
        {
            // The archive reader normally supplies a verified marker. A stray modern sidecar
            // in a WST7/unpromoted WST8 copy must not be copied as ordinary opaque metadata.
            foreach (var pair in db.Sidecars)
                if (pair.Key.StartsWith(RentalLease.Prefix, StringComparison.Ordinal) &&
                    (pair.Value?.Length ?? 0) > 0 && pair.Value[0] != 1 &&
                    (db.RequiredDurableFeatures & Feature) == 0)
                    throw new InvalidDataException("A modern rental checkpoint is missing its storage fence.");
        }
        private readonly WalTransactionService _tx;
        private WorldDatabase Db => _tx.Database;
        internal RentalWal(WalTransactionService tx) => _tx = tx;
        public WalOpKind OpKind => WalOpKind.EconomyRental;

        private static RentalLease Read(string key, byte[] raw)
        {
            var lease = RentalLease.Decode(raw);
            if (lease.Key != key) throw new InvalidDataException("Misdirected rental lease.");
            return lease;
        }

        internal static bool IsLeased(WorldDatabase db, Guid id)
        {
            foreach (var pair in db.Sidecars)
                if (pair.Key.StartsWith(RentalLease.Prefix, StringComparison.Ordinal))
                {
                    var lease = Read(pair.Key, pair.Value);
                    if (lease.Active && lease.Vessel == id) return true;
                }
            return false;
        }

        internal static bool HasActiveLease(WorldDatabase db, Guid playerId, Guid disbandedCrewId)
        {
            if (db == null) return false;
            foreach (var pair in db.Sidecars)
                if (pair.Key.StartsWith(RentalLease.Prefix, StringComparison.Ordinal))
                {
                    var lease = Read(pair.Key, pair.Value);
                    if (lease.Active &&
                        ((playerId != Guid.Empty && lease.Payer == playerId) ||
                         (disbandedCrewId != Guid.Empty && lease.Crew == disbandedCrewId)))
                        return true;
                }
            return false;
        }

        private bool Available(RentalLease incoming)
        {
            foreach (var pair in Db.Sidecars)
            {
                if (!pair.Key.StartsWith(RentalLease.Prefix, StringComparison.Ordinal)) continue;
                var other = Read(pair.Key, pair.Value);
                if (other.Active && (other.Crew == incoming.Crew || other.Payer == incoming.Payer ||
                    other.Terms.Scene == incoming.Terms.Scene || other.Terms.Port == incoming.Terms.Port &&
                    other.Terms.Berth == incoming.Terms.Berth)) return false;
            }
            return true;
        }

        private bool ClearToReturn(RentalLease lease, VesselRecord ship, WorldDatabase.StarterPierBerth home, RentalReturnBasis basis)
        {
            if (ship.IsStored || ship.AssignedBubbleId != 0 || ship.SimState != VesselSimState.Parked ||
                ship.ActiveYardVisitId != Guid.Empty || ship.WaterLevel != 0 ||
                (basis == null ? ship.HullDamage != 0 : basis.Generation != ship.Generation || basis.HullDamage != ship.HullDamage) ||
                !(Vector3.Distance(ship.RealPos, home.BoatPos) <= (basis == null ? 1f : 25f)) ||
                !(ship.AnchorSet || ship.Moorings.Any(m => m != null && m.IsActive && !m.IsVesselTarget)))
                return false;
            foreach (var p in Db.Players.Values)
                if (p.SupportVesselId == lease.Vessel || p.SupportBoatIndex == lease.Boat) return false;
            foreach (var item in Db.Items.Values)
                if (item.Placement != ItemPlacementKind.Tombstone &&
                    (item.VesselId == lease.Vessel || item.LastConfirmedVesselId == lease.Vessel)) return false;
            foreach (var v in Db.Vessels.Values)
                if (v.Moorings.Any(m => m != null && m.IsActive && m.IsVesselTarget &&
                    (m.TargetBoatIndex == lease.Boat || v.VesselId == lease.Vessel))) return false;
            return true;
        }

        // Calculate again, also on replay. Keep the payer personal and fixed, even
        // after a team subsequently enables shared wallets. Never redirect a debt.
        private bool Prepare(RentalLease next, bool replay, out int debit, out Action apply, RentalReturnBasis basis = null)
        {
            debit = 0;
            apply = null;
            var t = next.Terms;
            if (!t.Verified(out var home) || !Db.Players.TryGetValue(next.Payer, out var payer) ||
                !Db.Crews.TryGetValue(next.Crew, out var crew) || payer.Currencies?.Length != 4 ||
                next.Day < t.FxDay || next.Day > 10000000 || next.Revision == 0) return false;
            var prior = Db.Sidecars.TryGetValue(next.Key, out var old) ? Read(next.Key, old) : null;
            if ((long)(prior?.Revision ?? 0) + 1 != next.Revision || next.Day < (prior?.Day ?? 0)) return false;
            int balance = payer.Currencies[t.Currency];
            if (balance < 0) return false;
            bool rent = next.Change == RentalChange.Rent;
            bool returning = next.Change == RentalChange.Return;
            if (basis != null && (!returning || t.DurableProfile < 2)) return false;
            if (returning && t.DurableProfile >= 2 && basis == null && !replay) return false;
            if (rent)
            {
                if (next.Day != t.FxDay || next.Charges != 0 || !Available(next) ||
                    !Net.BoatSlots.IsClone(next.Boat, t.Scene) || Db.VesselByBoatIndex.ContainsKey(next.Boat) ||
                    (!replay && next.Boat != Db.AllocateClonedBoatIndex()) ||
                    next.Vessel == Guid.Empty || Db.Vessels.ContainsKey(next.Vessel) || crew.OwnedVesselIds.Contains(next.Vessel))
                    return false;
                if (!replay && (crew.UseSharedTreasury || payer.Currencies.Any(c => c < 0) ||
                    payer.Reputation == null || payer.Reputation.Length <= t.Currency || payer.Reputation[t.Currency] < 3600 ||
                    Db.Vessels.Values.Any(v => !v.IsStored && !(Vector3.Distance(v.RealPos, home.BoatPos) >
                        VesselSpawnService.PierBerthOccupancyRadius)))) return false;
                debit = t.Deposit;
            }
            else
            {
                if (prior == null || !prior.Active || !Db.Vessels.TryGetValue(next.Vessel, out var ship) ||
                    !Db.VesselByBoatIndex.TryGetValue(next.Boat, out var current) || current != next.Vessel ||
                    ship.BoatIndex != next.Boat || ship.PrefabIndex != t.Scene || ship.OwnerCrewId != next.Crew ||
                    ship.OriginalOwnerPlayerId != next.Payer || !crew.OwnedVesselIds.Contains(next.Vessel)) return false;

                int days = next.Day - t.FxDay - 20 * prior.Charges;
                var expected = prior.Copy();
                expected.Day = next.Day;
                expected.Revision++;
                if (returning)
                {
                    if (!replay && !ClearToReturn(prior, ship, home, basis)) return false;
                    int fees = 0;
                    // A legacy non-WAL rescue may advance the live generation after the saved
                    // checkpoint, so replay can see an earlier generation, never a later one.
                    if (basis != null && (ship.Generation > basis.Generation || !basis.TryFees(t.Price, out fees))) return false;
                    long amount = (long)Math.Max(prior.Charges == 0 ? 1 : 0, days) * t.Daily + fees - t.Deposit;
                    if (amount > int.MaxValue) return false;
                    debit = (int)amount;
                    expected.Change = RentalChange.Return;
                }
                else
                {
                    if (days < 20) return false;
                    int installment = 20 * t.Daily;
                    if (balance >= installment)
                    {
                        expected.Change = RentalChange.Collect;
                        expected.Charges++;
                        debit = installment;
                    }
                    else
                    {
                        // Persist default once; do not seize passengers, destroy cargo,
                        // zero debt or make a wallet negative. A top-up can cure it.
                        if (prior.Change == RentalChange.Arrears) return false;
                        expected.Change = RentalChange.Arrears;
                    }
                }
                if (!expected.Encode().SequenceEqual(next.Encode())) return false;
            }
            long after = (long)balance - debit;
            if (after < 0 || after > int.MaxValue) return false;
            byte[] updated = next.Encode();
            apply = () =>
            {
                payer.Currencies[t.Currency] = (int)after;
                if (rent)
                {
                    var plan = new VesselSpawnPlan(home.BoatPos, home.BoatRot, false, 0, true, true, t.Port, home);
                    var ship = VesselSpawnService.CreateVesselRecord(next.Vessel, next.Boat, 1, t.Scene,
                        next.Crew, next.Payer, 0, plan);
                    Db.Vessels.Add(next.Vessel, ship);
                    Db.VesselByBoatIndex.Add(next.Boat, next.Vessel);
                    crew.OwnedVesselIds.Add(next.Vessel);
                }
                else if (returning)
                {
                    crew.OwnedVesselIds.Remove(next.Vessel);
                    Db.Vessels.Remove(next.Vessel);
                    Db.VesselByBoatIndex.Remove(next.Boat);
                }
                Db.Sidecars[next.Key] = updated;
            };
            return true;
        }

        internal bool CanConfirm(WorldClientSession session, RentalLease quote)
        {
            return session != null && session.Stage == PeerJoinStage.Playing && session.NetId != 0 &&
                session.SessionId != 0 && !string.IsNullOrWhiteSpace(session.IdentityPubKeyHex) &&
                quote?.Terms != null && session.PlayerId != Guid.Empty && quote.Payer == session.PlayerId &&
                (quote.Change == RentalChange.Rent || quote.Change == RentalChange.Return) &&
                Db.Players.TryGetValue(session.PlayerId, out var payer) && payer.IsOnline &&
                payer.CurrentNetId == session.NetId && payer.CrewId == quote.Crew &&
                Db.Crews.TryGetValue(quote.Crew, out var crew) && crew.LeaderPlayerId == payer.PlayerId &&
                crew.MemberPlayerIds.Contains(payer.PlayerId) && quote.Terms.Verified(out var home) &&
                session.AboardBoatIndex == 0 && payer.SupportKind == SupportAnchorKind.Shore &&
                Vector3.Distance(payer.SupportPos, home.PlayerDockPos) <= 8f;
        }

        internal bool TryPreview(WorldClientSession session, RentalLease lease, out int debit, RentalReturnBasis basis = null)
        {
            lock (_tx.SyncRoot)
            {
                debit = 0;
                return CanConfirm(session, lease) && lease.Day == Db.GameDay && Prepare(lease, false, out debit, out _, basis);
            }
        }

        // A server-side candidate is immutable once quoted; it is not a request DTO.
        // Recreate from the exact bytes reviewed by the authority before checking CAS.
        internal OperationReceiptMsg Confirm(WorldClientSession session, Guid request, RentalLease quote,
            int acceptedDebit, long nowMs, RentalReturnBasis basis = null)
        {
            lock (_tx.SyncRoot)
            {
                if (!CanConfirm(session, quote)) return null;
                RentalLease next;
                try { next = RentalLease.Decode(quote.Encode()); }
                catch (InvalidDataException) { return null; }
                return Commit(request, next, acceptedDebit, nowMs, basis);
            }
        }

        // Scheduler only. Each elapsed 20-day period gets its own receipt. A caller
        // catching up may repeat against the next revision, but never a stale one.
        internal OperationReceiptMsg Collect(Guid request, int scene, uint revision, long nowMs)
        {
            lock (_tx.SyncRoot)
            {
                string key = RentalLease.Prefix + scene.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!Db.Sidecars.TryGetValue(key, out var data)) return null;
                var next = Read(key, data);
                if (!next.Active || next.Revision != revision || revision == uint.MaxValue ||
                    !Db.Players.TryGetValue(next.Payer, out var payer) || payer.Currencies?.Length != 4) return null;
                next.Day = Db.GameDay;
                next.Revision++;
                int debit = 20 * next.Terms.Daily;
                if (payer.Currencies[next.Terms.Currency] < debit)
                {
                    next.Change = RentalChange.Arrears;
                    debit = 0;
                }
                else
                {
                    next.Change = RentalChange.Collect;
                    next.Charges++;
                }
                return Commit(request, next, debit, nowMs);
            }
        }

        private static byte[] Receipt(RentalLease next, int debit)
        {
            using (var stream = new MemoryStream())
            using (var w = new BinaryWriter(stream))
            {
                w.Write(next.Encode());
                w.Write(debit);
                return stream.ToArray();
            }
        }

        private OperationReceiptMsg Commit(Guid request, RentalLease next, int acceptedDebit, long nowMs, RentalReturnBasis basis = null)
        {
            if (request == Guid.Empty) return null;
            byte[] receipt = Receipt(next, acceptedDebit);
            if (_tx.Receipts.TryGet(next.Payer, request, nowMs, out var old))
                return old.OpKind == (ushort)OpKind && old.ResultPayload.SequenceEqual(receipt) &&
                    _tx.TryGetCachedReceiptLocked(next.Payer, request, nowMs, out var cached) ? cached : null;
            if (next.Day != Db.GameDay || !Prepare(next, false, out int debit, out var apply, basis) ||
                debit != acceptedDebit) return null;
            if (next.Terms.DurableProfile != 1 &&
                ((Db.RequiredDurableFeatures & Feature) == 0 || _tx.Wal?.CanWriteDurableFeature(Feature) != true))
                return null; // No wallet/deposit/clone WAL without a published, qualified layout.
            if (basis != null && ((Db.RequiredDurableFeatures & BasisFeature) == 0 ||
                _tx.Wal?.CanWriteDurableFeature(Feature | BasisFeature) != true)) return null;
            byte[] trailer = basis?.Encode() ?? Array.Empty<byte>();
            byte[] facts = new byte[receipt.Length + 1 + trailer.Length];
            facts[0] = basis == null ? Tag : ReturnBasisTag;
            Buffer.BlockCopy(receipt, 0, facts, 1, receipt.Length);
            Buffer.BlockCopy(trailer, 0, facts, receipt.Length+1, trailer.Length);
            return _tx.CommitAndReceiptLocked(OpKind, next.Payer, request, nowMs, facts, receipt, operation =>
            {
                apply();
                _tx.AdvanceOpLocked(operation);
            });
        }

        public void ApplyReplay(WalRecord record)
        {
            lock (_tx.SyncRoot)
            {
                if (record.OperationId <= Db.LastOperationId) return;
                const int receiptSize = RentalLease.Size + sizeof(int);
                bool costed = HasReturnBasis(record.Facts);
                if (record.OpKind != (ushort)OpKind || record.PlayerId == Guid.Empty || record.ClientRequestGuid == Guid.Empty ||
                    record.Facts == null || (costed ? record.Facts.Length <= 1 + receiptSize :
                        record.Facts.Length != 1 + receiptSize || record.Facts[0] != Tag) ||
                    record.Receipt?.Length != receiptSize || !record.Facts.Skip(1).Take(receiptSize).SequenceEqual(record.Receipt))
                    throw new InvalidDataException("Invalid rental WAL record.");
                var basis = costed ? RentalReturnBasis.Decode(record.Facts,1+receiptSize) : null;
                var next = RentalLease.Decode(record.Receipt.Take(RentalLease.Size).ToArray());
                bool modern = next.Terms.DurableProfile != 1;
                if ((modern && (!Db.IsDurableCommandWorld ||
                    (Db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) != 0)) ||
                    next.Payer != record.PlayerId || !Prepare(next, true, out int debit, out var apply, basis) ||
                    !record.Receipt.SequenceEqual(Receipt(next, debit)))
                    throw new InvalidDataException("Inconsistent rental WAL transition.");
                // Live/offline journal scanners verified the physical marker. A crash may
                // have left the checkpoint one feature behind the first post-fence frame.
                var required = costed ? Feature | BasisFeature : Feature;
                if (modern && (Db.RequiredDurableFeatures & required) != required)
                    Db.Sidecars[DurableWorldLayout.FeatureSidecar] = DurableWorldLayout.Encode(Db.RequiredDurableFeatures | required);
                apply();
                _tx.Receipts.Add(new OperationReceiptRecord
                {
                    OperationId = record.OperationId, PlayerId = record.PlayerId, ClientRequestGuid = record.ClientRequestGuid,
                    OpKind = record.OpKind, Status = (byte)OperationReceiptStatus.Applied,
                    DomainRevision = Db.DomainRevision + 1, UtcMs = record.UtcMs, ResultPayload = record.Receipt,
                });
            }
        }
    }
}
