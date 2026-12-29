using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        // ------------------------------------------------------------------
        // Legacy subtype 64 is replay-only; new wallet changes use fenced subtype 66.
        // ------------------------------------------------------------------

        internal Action<WorldDatabase> FenceAdminWallet;
        internal bool CanPrepareAdminWallet => _db.IsDurableCommandWorld &&
            (_db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) == 0 &&
            _wal?.CanWriteDurableCommands == true &&
            (_wal.CanWriteDurableFeature(DurableWorldFeatures.AdminWalletV1) || FenceAdminWallet != null);

        internal bool AdminWalletReceiptRoom => CheckpointWriter.HasSidecarRoom(_db,
            (_db.Sidecars.ContainsKey(AdminReceiptHistoryKey)?0:1)+(_db.Sidecars.ContainsKey(DurableWorldLayout.FeatureSidecar)?0:1));

        /// <summary>
        /// Changes one balance and records the receipt in one journal record. The journal names the wallet:
        /// during replay a single-crew world does not know yet that its players share a treasury.
        /// </summary>
        internal bool CommitAdminWallet(string operation, string fingerprint, long nowUtcMs, Guid playerId,
            int currency, int delta, out string error)
        {
            error = "";
            lock (_txLock)
            {
                // Resolve existing receipts before checking current wallet value or
                // capacity; a retry must not append another WAL or reserve a slot.
                if (string.IsNullOrEmpty(operation) || string.IsNullOrEmpty(fingerprint))
                { error="invalid";return false; }
                string prior=FindAdminReceipt(_db,operation);
                if(prior!=null)
                { if(prior==fingerprint)return true;error="conflict";return false; }
                if (!CanPrepareAdminWallet) { error="world";return false; }
                if (!AdminWalletReceiptRoom) { error="receiptsFull";return false; }
                if (currency < 0 || currency >= 4 || delta == 0 ||
                    !_db.Players.TryGetValue(playerId, out PlayerRecord player) || player == null)
                {
                    error = "invalid";
                    return false;
                }
                int[] wallet = ResolveActiveWallet(player, out CrewRecord crew);
                long next = (long)wallet[currency] + delta;
                if (next < 0 || next > int.MaxValue)
                {
                    error = next < 0 ? "insufficient" : "overflow";
                    return false;
                }
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(operation);
                    w.Write(fingerprint ?? "");
                    w.Write(nowUtcMs);
                    w.Write(playerId.ToByteArray());
                    w.Write((crew?.CrewId ?? Guid.Empty).ToByteArray());
                    w.Write(currency);
                    w.Write(delta);
                });
                // Last reversible check before any new durable frame. A marker
                // may survive a failed/uncertain directory sync; never erase it.
                if(!_wal.CanWriteDurableFeature(DurableWorldFeatures.AdminWalletV1))
                {
                    try { FenceAdminWallet(_db); }
                    catch(Exception ex) when(ex is IOException||ex is UnauthorizedAccessException||ex is InvalidDataException||ex is InvalidOperationException)
                    {error="storage";return false;}
                }
                if(!_wal.CanWriteDurableFeature(DurableWorldFeatures.AdminWalletV1)||!AdminWalletReceiptRoom)
                {error="storage";return false;}
                ulong opId = CommitCrewMutation(playerId, CrewMutationSubOp.AdminWalletFenced, nowUtcMs, w => w.Write(facts), () =>
                {
                    using (var reader = new BinaryReader(new MemoryStream(facts)))
                        ApplyAdminWallet(reader);
                });
                NotifyCommittedCrewEconomyOp(opId, WalOpKind.WalletDelta, playerId, -1, delta, currency, 0, nowUtcMs);
                return true;
            }
        }

        private void ApplyAdminWallet(BinaryReader br)
        {
            string operation = br.ReadString();
            string fingerprint = br.ReadString();
            br.ReadInt64(); // now
            var playerId = new Guid(br.ReadBytes(16));
            var crewId = new Guid(br.ReadBytes(16));
            int currency = br.ReadInt32();
            int delta = br.ReadInt32();

            if (FindAdminReceipt(_db, operation) != null) return;

            int[] wallet = crewId != Guid.Empty
                ? _db.Crews.TryGetValue(crewId, out CrewRecord crew) ? crew?.Treasury : null
                : _db.Players.TryGetValue(playerId, out PlayerRecord player) ? player?.Currencies : null;
            if (wallet != null && currency >= 0 && currency < wallet.Length)
                wallet[currency] = Math.Max(0, SaturatingAdd(wallet[currency], delta));
            RecordAdminReceipt(_db, operation, fingerprint);
        }
    }
}
