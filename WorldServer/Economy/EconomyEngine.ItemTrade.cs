using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        private const byte ItemTradeFacts = 23;
        private const byte ItemTradeCartFacts = 25;

        // The normal spawn/despawn route has already projected these rows. Journal the
        // exact versions together with all currency legs, never a second item operation.
        internal bool CommitItemTrade(Guid player, WalletDeltaMsg payment, ItemRecord[] items,
            ItemRecord[] journalRows, long utc, Func<bool> stillConnected)
        {
            lock (_txLock)
            {
                if (TryGetExternalCachedReceipt(player, payment.TradeId, utc, out _, out ushort kind))
                    return kind == (ushort)WalOpKind.WalletDelta;
                byte mode = (payment.Seq & 0x80000000u) != 0 ? (byte)2 : (byte)1;
                if (!_db.Players.TryGetValue(player, out var actor)) return false;
                int[] wallet = TryResolveExplicitWalletTarget(actor, mode);
                if (wallet == null || payment.Delta.Length > 4 || items.Length == 0 ||
                    items.Length != payment.TradeItems.Length) return false;
                var deltas = new int[4];
                payment.Delta.CopyTo(deltas, 0);
                bool changed = false;
                var revisions = new uint[items.Length];
                for (int i = 0; i < items.Length; i++) revisions[i] = items[i].LifecycleRevision;
                for (int c = 0; c < 4; c++)
                {
                    if (deltas[c] == 0) continue;
                    changed = true;
                    if (PluginHooks == null) continue;
                    var verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.WalletDelta, PlayerId = player, ActorNetId = actor.CurrentNetId,
                        TotalCostOrDelta = deltas[c], CurrencyIndex = c,
                    });
                    if (verdict.IsDenied) return false;
                    if (TryGetExternalCachedReceipt(player, payment.TradeId, utc, out _, out kind))
                        return kind == (ushort)WalOpKind.WalletDelta;
                }
                if (!changed || !stillConnected() || !_db.Players.TryGetValue(player, out actor) ||
                    !ReferenceEquals(wallet, TryResolveExplicitWalletTarget(actor, mode))) return false;
                for (int c = 0; c < 4; c++)
                {
                    long next = (long)wallet[c] + deltas[c];
                    if (deltas[c] != 0 && ((deltas[c] < 0 && next < 0) || next < int.MinValue || next > int.MaxValue))
                        return false;
                }
                for (int i = 0; i < items.Length; i++)
                {
                    var item = items[i];
                    if (!_db.Items.TryGetValue(payment.TradeItems[i], out var current) ||
                        !ReferenceEquals(item, current) || item.LifecycleRevision != revisions[i] ||
                        journalRows[i].ItemId != payment.TradeItems[i] ||
                        (journalRows[i].Placement == ItemPlacementKind.Tombstone) != payment.Sale) return false;
                }
                // Keep the existing item codec and the ordinary trade facts unchanged.
                // Cargo access (crew/personal/public) does not identify the cart depositor.
                bool recordsCartOwner = Array.Exists(journalRows, row => WorldServerHost.CargoCarrierIndex(row) >= 0);
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(recordsCartOwner ? ItemTradeCartFacts : ItemTradeFacts);
                    w.Write(mode);
                    w.Write(payment.Sale);
                    for (int c = 0; c < 4; c++) w.Write(deltas[c]);
                    w.Write(items.Length);
                    foreach (var item in journalRows)
                    {
                        WorldDatabase.WriteItem(w, item, 7);
                        if (recordsCartOwner)
                            w.Write((WorldServerHost.CargoCarrierIndex(item) >= 0
                                ? item.CargoCarrierOwnerPlayerId : Guid.Empty).ToByteArray());
                    }
                });
                if (facts.Length > WalJournal.MaxRecordBytes - 1024) return false;
                var receipt = CommitAndReceipt(WalOpKind.WalletDelta, player, payment.TradeId, utc,
                    facts, Array.Empty<byte>(), op =>
                    {
                        foreach (var row in items)
                        {
                            if (payment.Sale) row.BeforeSale = null;
                            else row.UnpaidPurchase = false;
                        }
                        ApplyTradeWallet(wallet, deltas, op);
                    });
                for (int c = 0; c < 4; c++)
                    if (deltas[c] != 0)
                        NotifyCommittedEconomyOp(receipt, WalOpKind.WalletDelta, player, -1, deltas[c], c, 0, 0, utc);
                return true;
            }
        }

        private void ApplyTradeWallet(int[] wallet, int[] deltas, ulong op)
        {
            for (int c = 0; c < 4; c++) wallet[c] = checked(wallet[c] + deltas[c]);
            AdvanceOp(op);
        }

        private void ReplayItemTrade(BinaryReader reader, WalRecord record, bool recordsCartOwner = false)
        {
            byte mode = reader.ReadByte();
            byte sale = reader.ReadByte();
            if (record.OpKind != (ushort)WalOpKind.WalletDelta || record.ClientRequestGuid == Guid.Empty ||
                (mode != 1 && mode != 2) || sale > 1 || !_db.Players.TryGetValue(record.PlayerId, out var player))
                throw new InvalidDataException("Invalid item trade header.");
            var wallet = TryResolveExplicitWalletTarget(player, mode);
            if (wallet == null && mode == 2 && _db.Crews.TryGetValue(player.CrewId, out var singleCrew) &&
                singleCrew != null && singleCrew.IsGlobalSingleCrew)
                wallet = singleCrew.Treasury;
            if (wallet == null) throw new InvalidDataException("Missing item trade wallet.");
            var delta = new int[4];
            for (int c = 0; c < 4; c++)
            {
                delta[c] = reader.ReadInt32();
                long next = (long)wallet[c] + delta[c];
                if (delta[c] != 0 && ((delta[c] < 0 && next < 0) || next < int.MinValue || next > int.MaxValue))
                    throw new InvalidDataException("Invalid item trade balance.");
            }
            int count = reader.ReadInt32();
            if (count < 1 || count > WalletDeltaMsg.MaxTradeItems)
                throw new InvalidDataException("Invalid item trade count.");
            var seen = new HashSet<uint>();
            var rows = new ItemRecord[count];
            for (int i = 0; i < count; i++)
            {
                var item = rows[i] = WorldDatabase.ReadItem(reader, 7);
                if (item.ItemId == 0 || !seen.Add(item.ItemId) ||
                    (item.Placement == ItemPlacementKind.Tombstone) != (sale == 1))
                    throw new InvalidDataException("Invalid item trade row.");
                if (recordsCartOwner)
                {
                    byte[] owner = reader.ReadBytes(16);
                    if (owner.Length != 16) throw new InvalidDataException("Missing item trade cart owner.");
                    item.CargoCarrierOwnerPlayerId = new Guid(owner);
                    if (WorldServerHost.CargoCarrierIndex(item) < 0 && item.CargoCarrierOwnerPlayerId != Guid.Empty)
                        throw new InvalidDataException("Unexpected item trade cart owner.");
                }
            }
            if (reader.BaseStream.Position != reader.BaseStream.Length)
                throw new InvalidDataException("Trailing item trade facts.");
            foreach (var row in rows) ApplyItem(row, cartOwnerRecorded: recordsCartOwner);
            ApplyTradeWallet(wallet, delta, record.OperationId);
        }
    }
}
