#if EMBEDDED_HOST
using System;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    internal sealed partial class HostPreviewSoloImport
    {
        // Explicit solo consent only, never a per-frame scan or a recovery operation.
        // A newly saved slot can have a different digest while a previously staged
        // copy still belongs to this very same save path and local owner.
        internal static void RequireNoPending(HostThisGameSelection chosen)
        {
            if (chosen == null || !LocalInstanceSlot.IsActiveOwnerLease(chosen.Lease))
                throw new InvalidDataException("The selected local co-op profile changed.");
            string stageRoot = Path.Combine(chosen.ConfigRoot, "solo-import-staging");
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(stageRoot, allowMissing: true);
            if (!Directory.Exists(stageRoot)) return;
            if (!EmbeddedOwnerProfile.TryReadForListing(chosen.ConfigRoot, out var owner, out bool missing, out string error))
                throw new InvalidDataException(error);
            if (!missing)
            {
                if (owner == null || !owner.IsHeld(chosen.ConfigRoot))
                    throw new InvalidDataException("The selected local co-op profile changed.");
                var link = HostedSlotLink.Read(chosen.ConfigRoot, HostThisGameFlow.NumberedSlot(chosen.Slot), chosen.Lease.Slot);
                RequireNoPendingReceiptCore(stageRoot, owner.WorldRoot, chosen.SlotPath, owner.KeyPath,
                    chosen.Slot, chosen.Lease.Slot, owner.PlayerId, link?.CreatedWorlds);
            }
            if (!LocalInstanceSlot.IsActiveOwnerLease(chosen.Lease))
                throw new InvalidDataException("The selected local co-op profile changed.");
        }

        // At most the owned browser's 256 candidate directories, tiny identity/activation records
        // and a fixed fence. No current slot bytes, world images, stopped
        // leases, or paths obtained from a receipt. A receipt can *refuse*, never grant a start.
        internal static void RequireNoPendingReceipt(string stageRoot, string worldRoot, string nativePath,
            string keyPath, int slot, int profile, Guid owner) =>
            RequireNoPendingReceiptCore(stageRoot, worldRoot, nativePath, keyPath, slot, profile, owner, null);

        private static void RequireNoPendingReceiptCore(string stageRoot, string worldRoot, string nativePath,
            string keyPath, int slot, int profile, Guid owner, List<Guid> createdWorlds)
        {
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(stageRoot, allowMissing: true);
            if (!Directory.Exists(stageRoot)) return;
            const string prefix = CheckpointWriter.WorldPackStagePrefix;
            const int limit = 256;
            string sourcePin = StoppedWorldPackProof.PathPin(nativePath), keyPin = StoppedWorldPackProof.PathPin(keyPath);
            string slotText = slot.ToString(CultureInfo.InvariantCulture), profileText = profile.ToString(CultureInfo.InvariantCulture);
            int inspected = 0;
            foreach (string entry in Directory.EnumerateDirectories(stageRoot, prefix + "*", SearchOption.TopDirectoryOnly))
            {
                if (++inspected > limit)
                    throw new InvalidDataException("There are too many private Solo copies to check safely before hosting.");
                string name = Path.GetFileName(entry);
                if (!name.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(name.Substring(prefix.Length), "N", out var world) ||
                    world == Guid.Empty || name != prefix + world.ToString("N") ||
                    (File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) continue;
                string stage = PreparedSoloWorldImport.ReservedStagePath(stageRoot, world);
                byte[] receipt = ReadPendingRecord(stage, StoppedWorldPackProof.SoloImportReceipt, out bool oversized);
                if (receipt == null) continue;
                string[] f = Encoding.ASCII.GetString(receipt).Split('\n');
                // A foreign record or an interrupted write with no identifiable owner/slot does
                // not belong to this selection. Once *both* independent path pins and the owner
                // match, damaged evidence is not permission to start another import.
                if (f.Length < 7 || (f[0] != "SWSO2" && f[0] != "SWSO3" && f[0] != "SWSO4") || f[1] != slotText || f[2] != profileText ||
                    f[3] != owner.ToString("N") || f[5] != sourcePin || f[6] != keyPin) continue;
                string destination = Path.Combine(worldRoot, world.ToString("N"));
                if (oversized || !SoloContentCatalogPin.IsCanonicalReceipt(f) || f[4] != world.ToString("N") ||
                    f[7] != StoppedWorldPackProof.PathPin(stage) || f[8] != StoppedWorldPackProof.PathPin(worldRoot) ||
                    f[9] != StoppedWorldPackProof.PathPin(destination) ||
                    !CanonicalPendingDigest(f[10]) || !CanonicalPendingDigest(f[11]) || !CanonicalPendingDigest(f[12]) ||
                    world != SoloActiveProof.DeriveReceiptWorldId(slot, owner, f[10].ToLowerInvariant(), f))
                    throw new InvalidDataException("The unfinished Solo import for this slot and profile has a damaged record. Hosting was not started.");

                // A verified, previously attempted T08 copy is distinct from manual From Solo.
                // Leave it fenced exactly as found, even if its activation never finished.
                // A new nonce can never select, resume or overwrite these files. Earlier T08
                // receipts are indistinguishable from manual copies unless the exact slot's
                // own marker already records their world ID.
                if (f[0] == "SWSO4" || createdWorlds?.Contains(world) == true)
                {
                    StoppedWorldPackCopy.RequireKnownFence(stage, CheckpointWriter.WorldPackStageMarker);
                    using var catalog = SoloContentCatalogPin.Hold(stage, SoloContentCatalogPin.ReceiptDigest(f), fresh: false);
                    continue;
                }

                // Stage is retained after completion. The exact proof was renamed only on
                // activation at the destination. A later ordinary transfer/retirement of that
                // world does not make its original, already-finished import unfinished again.
                EmbeddedOwnedWorld.RequireUnlinkedDirectory(destination, allowMissing: true);
                if (Directory.Exists(destination) &&
                    !StoppedWorldPackProof.MarkerExists(destination, StoppedWorldPackProof.SoloImportReceipt) &&
                    !StoppedWorldPackProof.MarkerExists(destination, StoppedWorldPackProof.ActivationPendingMarker))
                {
                    byte[] activated = ReadPendingRecord(destination, StoppedWorldPackProof.ActivatedMarker, out bool tooLong);
                    if (!tooLong && activated != null && receipt.SequenceEqual(activated))
                    {
                        StoppedWorldPackCopy.RequireKnownFence(destination, CheckpointWriter.WorldPackStageMarker);
                        using var catalog = SoloContentCatalogPin.Hold(destination, SoloContentCatalogPin.ReceiptDigest(f), fresh: false);
                        continue;
                    }
                }
                throw new InvalidOperationException("Finish the unfinished Solo import for this slot and profile before hosting.");
            }
        }

        private static bool CanonicalPendingDigest(string value)
        {
            if (value.Length != 64) return false;
            foreach (char c in value) if (!(c >= '0' && c <= '9') && !(c >= 'A' && c <= 'F')) return false;
            return true;
        }

        private static byte[] ReadPendingRecord(string directory, string leaf, out bool oversized)
        {
            oversized = false;
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(directory, allowMissing: false);
            string path = Path.Combine(directory, leaf);
            if (!CheckpointWriter.IsRegularCheckpointEntry(path)) return null;
            using var held = PreparedSoloWorldImport.OpenPrimary(path); // exact regular single-link file
            if (held.Length <= 0) return null;
            oversized = held.Length > 768;
            int length = oversized ? 768 : (int)held.Length;
            using var reader = new BinaryReader(held, Encoding.ASCII, leaveOpen: true);
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length || (!oversized && held.ReadByte() != -1)) throw new IOException("The Solo import record changed during preflight.");
            return bytes;
        }
    }
}
#endif
