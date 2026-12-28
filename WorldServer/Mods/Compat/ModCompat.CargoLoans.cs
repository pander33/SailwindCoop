using System;
using System.Collections.Generic;
using System.IO;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        private const string LoanKey = "compat:owner_bound_cargo.v1";
        private const ModFeatures LoanFeatures = ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets |
            ModFeatures.DedicatedFinancedCargo124;

        private sealed class LoanRow
        {
            public Guid Owner;
            public CargoLoanTerms Terms;
        }

        private readonly SortedDictionary<int, LoanRow> _loans = new SortedDictionary<int, LoanRow>();
        private ulong _loanRevision;

        internal bool IsLoanLocked(uint id) => id <= int.MaxValue && _loans.ContainsKey((int)id);

        // Owner and terms are private. An empty view is also the server's explicit
        // opt-in handshake; clients must never infer this mode from their own DLL.
        private FinancedCargoMsg LoanView(Guid actor)
        {
            var ids = new int[_loans.Count];
            var mine = new List<CargoLoanTerms>();
            int i = 0;
            foreach (var row in _loans.Values)
            {
                ids[i++] = row.Terms.Id;
                if (row.Owner == actor) mine.Add(row.Terms);
            }
            return new FinancedCargoMsg { Enabled = true, WorldEpoch = _db.WorldEpoch, Revision = _loanRevision,
                InstanceIds = ids, Owned = mine.ToArray() };
        }

        // Clients submit explicit open/close deltas, never a replacement ID set.
        // EO owns wallet, FX and reputation. A snapshot is an acknowledgment of
        // collateral state only; no inbound balance can post a second debit.
        private bool ApplyLoanChange(FinancedCargoMsg msg, ModCompatSenderContext sender,
            IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (_primaryEconomyNetId == 0 || sender.PlayerId == Guid.Empty ||
                (sender.ModFeatures & LoanFeatures) != LoanFeatures || msg.WorldEpoch != _db.WorldEpoch ||
                !msg.Enabled || msg.Revision == 0 || msg.InstanceIds.Length != 0 ||
                msg.Owned == null || msg.Closed == null || msg.Owned.Length > FinancedCargoMsg.Limit ||
                msg.Closed.Length > FinancedCargoMsg.Limit || msg.Owned.Length + msg.Closed.Length == 0)
                return false;

            void Reply(ModCompatSenderContext peer) => transport?.SendToPeer(peer.SessionId,
                PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, LoanView(peer.PlayerId));

            if (msg.Revision != _loanRevision)
            {
                // Duplicate, expired or overtaken by an admin prune: rebase
                // against the same authoritative view, without reapplying.
                Reply(sender);
                return false;
            }
            if (_loanRevision == ulong.MaxValue ||
                _loans.Count - msg.Closed.Length + msg.Owned.Length > FinancedCargoMsg.Limit) return false;

            var seen = new HashSet<int>();
            foreach (var t in msg.Closed)
                if (!t.Valid || !seen.Add(t.Id) || !_loans.TryGetValue(t.Id, out var existing) ||
                    existing.Owner != sender.PlayerId || !existing.Terms.Equals(t)) return false;
            foreach (var t in msg.Owned)
            {
                if (!t.Valid || !seen.Add(t.Id) || _loans.ContainsKey(t.Id)) return false;
                // EO publishes before new items enter the item stream. If the
                // item already exists, never lock another player's property.
                if (_db.Items.TryGetValue((uint)t.Id, out var item) &&
                    (item.Placement == ItemPlacementKind.Tombstone || item.MissionIndex >= 0 ||
                     !_db.Players.TryGetValue(sender.PlayerId, out var actor) ||
                     !ItemAccessPolicyEngine.CanUse(actor, item))) return false;
            }

            foreach (var t in msg.Closed) _loans.Remove(t.Id);
            foreach (var t in msg.Owned) _loans.Add(t.Id, new LoanRow { Owner = sender.PlayerId, Terms = t });
            _loanRevision++;
            SaveLoanBook();
            Reply(sender);
            if (peers != null)
                foreach (var peer in peers)
                    if (peer != null && peer.IsPlaying && peer.SessionId != 0 && peer.NetId != sender.NetId &&
                        (peer.ModFeatures & LoanFeatures) == LoanFeatures)
                        Reply(peer);
            return true;
        }

        private int PruneLoanBook(HashSet<int> ids, Guid ownerPlayerId = default(Guid))
        {
            int removed = 0;
            if (_loanRevision == ulong.MaxValue || ((ids == null || ids.Count == 0) && ownerPlayerId == Guid.Empty)) return removed;
            if (ids != null)
                foreach (int id in ids)
                    if (_loans.Remove(id)) removed++;
            if (ownerPlayerId != Guid.Empty)
            {
                List<int> ownedIds = null;
                foreach (var kv in _loans)
                    if (kv.Value.Owner == ownerPlayerId)
                        (ownedIds ?? (ownedIds = new List<int>())).Add(kv.Key);
                if (ownedIds != null)
                {
                    for (int i = 0; i < ownedIds.Count; i++)
                        if (_loans.Remove(ownedIds[i])) removed++;
                }
            }
            if (removed > 0) { _loanRevision++; SaveLoanBook(); }
            return removed;
        }

        private void SaveLoanBook() => WriteSidecar(LoanKey, w =>
        {
            w.Write(_loanRevision);
            w.Write(_loans.Count);
            foreach (var row in _loans.Values)
            {
                var t = row.Terms;
                w.Write(row.Owner.ToByteArray());
                w.Write(t.Id); w.Write(t.Principal); w.Write(t.Interest); w.Write(t.Region);
                w.Write(t.Port); w.Write(t.Reservation); w.Write(t.Gold);
            }
        });

        private void LoadLoanBook()
        {
            _loans.Clear();
            _loanRevision = 0;
            bool exists = _db.Sidecars.TryGetValue(LoanKey, out byte[] data);
            if (!_config.OwnerBoundFinancedCargo)
            {
                if (exists) throw new InvalidDataException("Restore OwnerBoundFinancedCargo for this world.");
                return;
            }
            _config.ValidateCargoTradeModes();
            if (_db.Sidecars.ContainsKey(SidecarFinancedCargo))
                throw new InvalidDataException(ServerConfig.IncompatibleCargoModes);
            if (!exists)
            {
                if (!_db.IsNewWorld || _db.Players.Count != 0 || _db.LastOperationId != 0)
                    throw new InvalidDataException("Owner-bound cargo requires a fresh world. Existing loans cannot be assigned safely.");
                _loanRevision = 1;
                SaveLoanBook();
                return;
            }
            // Never interpret corrupt or partially decoded collateral as a release.
            using var r = new BinaryReader(new MemoryStream(data, false));
            if (r.ReadUInt32() != SidecarMagic || (_loanRevision = r.ReadUInt64()) == 0)
                throw new InvalidDataException("Invalid owner-bound cargo header.");
            int count = ReadBoundedCount(r, FinancedCargoMsg.Limit);
            for (int i = 0; i < count; i++)
            {
                Guid owner = new Guid(r.ReadBytes(16));
                var t = new CargoLoanTerms { Id = r.ReadInt32(), Principal = r.ReadInt32(), Interest = r.ReadInt32(),
                    Region = r.ReadInt32(), Port = r.ReadInt32(), Reservation = r.ReadDouble(), Gold = r.ReadBoolean() };
                if (owner == Guid.Empty || !t.Valid || _loans.ContainsKey(t.Id))
                    throw new InvalidDataException("Invalid owner-bound cargo row.");
                _loans.Add(t.Id, new LoanRow { Owner = owner, Terms = t });
            }
            if (r.BaseStream.Position != r.BaseStream.Length)
                throw new InvalidDataException("Trailing owner-bound cargo data.");
        }
    }
}
