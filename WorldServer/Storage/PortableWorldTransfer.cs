using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Read-side of a portable world transfer. Works on a stopped world or a complete,
    /// immutable administrative copy. Never initializes or repairs storage.
    /// </summary>
    internal static partial class PortableWorldTransfer
    {
        internal sealed class Snapshot
        {
            public WorldDatabase Database { get; set; }
            public GenerationManifest Manifest { get; set; }
            public ulong ThroughOperationId { get; set; }
            internal IReadOnlyList<OperationReceiptRecord> CheckpointReceipts { get; set; }
            internal bool HasCurrentOpenAtomicIntent { get; set; }
            internal bool HasVittlesItemBindings { get; set; }
        }

        public static Snapshot ReadSnapshot(string sourceWorldDir, ServerConfig config)
        {
            using var stopped = CheckpointWriter.OpenExistingStoppedWorld(sourceWorldDir);
            var snapshot = ReadSnapshotLocked(stopped, config, includeCatalogEvidence: false);
            if ((snapshot.Database.RequiredDurableFeatures & DurableWorldFeatures.VirtualCrewPayrollV1) != 0)
                throw new InvalidDataException("Portable JSON cannot preserve the Virtual Crew roster and payroll; use a full WorldPack.");
            return snapshot;
        }

        internal static Snapshot ReadSnapshotLocked(CheckpointWriter stopped, ServerConfig config,
            bool includeCatalogEvidence, string expectedManifestFingerprint = null, bool requireRegularWalPaths = false,
            bool ordinaryWriterSizes = false)
        {
            string worldDir = stopped.RequireStoppedWorldLease();
            AdminLabFence.RequireOrdinary(worldDir);
            // A world that stays on this computer may be as large as its ordinary writer allows.
            if (!(ordinaryWriterSizes
                ? CheckpointWriter.TryLoadActivatedCurrentReadOnly(worldDir, out var db, out var savedReceipts, out var manifest)
                : CheckpointWriter.TryLoadCurrentValidReadOnly(worldDir, out db, out savedReceipts, out manifest)))
                throw new InvalidDataException("Cannot verify current world checkpoint and its catalog dependencies. Recover the stopped world explicitly before exporting.");
            AdminLabFence.RequireOrdinary(db.RequiredDurableFeatures);
            if (expectedManifestFingerprint != null && manifest.DurableFingerprint() != expectedManifestFingerprint)
                throw new InvalidDataException("The selected closed checkpoint manifest or operation cut has changed.");
            if (string.IsNullOrEmpty(db.WorldId) || !string.Equals(db.WorldId, manifest.WorldId, StringComparison.Ordinal) ||
                db.WorldEpoch == 0 || db.LastOperationId != manifest.LastOperationId || db.ServerTick != manifest.ServerTick)
                throw new InvalidDataException("World identity or operation watermark does not match the current checkpoint.");
            ServerConfig cfg = config ?? new ServerConfig();
            if (!ServerConfig.IsPlaceholderOrEmptyWorldId(cfg.WorldId) &&
                !string.Equals(cfg.WorldId, db.WorldId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Selected configuration is for a different world.");

            // Verify template integrity without opening it as a save or exposing it to output.
            string templatePath = CheckpointWriter.TemplatePath(worldDir);
            if ((File.GetAttributes(templatePath) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The selected template must not be a link.");
            using (var template = new FileStream(templatePath, FileMode.Open,
                FileAccess.Read, FileShare.Read))
            using (var sha = SHA256.Create())
            {
                if (template.Length == 0 || template.Length > 128L * 1024 * 1024)
                    throw new InvalidDataException("The template is empty or outside transfer bounds.");
                string actual = BitConverter.ToString(sha.ComputeHash(template)).Replace("-", "");
                if (!string.Equals(actual, manifest.TemplateSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Template checksum does not match the current checkpoint.");
            }

            var replay = WalJournal.ScanReadOnlyForTransfer(worldDir, manifest.LastOperationId,
                requireRegularPaths: requireRegularWalPaths);
            var receipts = new ReceiptCache(cfg.ReceiptRetentionCount, cfg.ReceiptRetentionHours);
            foreach (var receipt in savedReceipts) receipts.Add(receipt);
            var economy = new EconomyEngine(db, receipts, cfg.IsSingleCrewMode, readOnlyMode: true);
            AdminQuarantineVault.Validate(db);
            economy.ValidateDiceStorage(); // Validate the source cut before replay has a chance to replace its sections.
            var modApi = new ModStateStore(db, economy, null, receipts, cfg, null);
            var transaction = WalTransactionService.CreateStandardReplayRouter(db, null, receipts, economy, modApi, readOnlyMode: true);
            transaction.StrictTransferReplay = true;
            ulong through = replay.Count > 0 ? replay[replay.Count - 1].OperationId : manifest.LastOperationId;
            if (transaction.ReplayAll(replay) != replay.Count || db.LastOperationId != through)
                throw new InvalidDataException("Operation replay did not reach the expected watermark.");
            AdminQuarantineVault.Validate(db);
            economy.ValidateDiceStorage();
            if (economy.HasUnsettledDiceEscrow())
                throw new InvalidDataException("Finish or refund outstanding dice stakes before preparing a transfer.");

            return new Snapshot
            {
                Database = db, Manifest = manifest, ThroughOperationId = through,
                // The very first recipe may predate any galley consumption marker. Inspect the replayed state, not just its checkpoint.
                HasVittlesItemBindings = (db.RequiredDurableFeatures & DurableWorldFeatures.VittlesScopedItemsV1) != 0 || modApi.EnumerateKeys(ModIdHasher.ComputeModId(GalleyScopedItem.Guid), ModStateScope.Item)
                    .Exists(k => k.Persistent && k.KeyId == GalleyScopedItem.Key),
                CheckpointReceipts = includeCatalogEvidence ? savedReceipts.AsReadOnly() : null,
                HasCurrentOpenAtomicIntent = includeCatalogEvidence &&
                    AtomicCatalogCheckpoint.IsRequired(db.RequiredDurableFeatures) &&
                    transaction.AtomicIntents.HasCurrentOpenIntentForCatalogPromotion(),
            };
        }
    }
}
