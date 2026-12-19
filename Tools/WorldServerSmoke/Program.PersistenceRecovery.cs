using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Server;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestPinnedBackupRecovery(string tempRoot)
    {
        foreach (string file in new[] { CargoTradeCatalog.FileName, CargoCarrierFeeCatalog.FileName, WorldContentCatalog.FileName })
        {
            string world = Path.Combine(tempRoot, "hot-" + file);
            string restored = world + "-restored";
            Directory.CreateDirectory(world);
            string catalog = Path.Combine(world, file);
            var cfg = new ServerConfig { UseRealStarterWorld = false, WorldId = "hot-recovery", Port = 0, ShareMods = false,
                AuthoritativeCargoTrade = file == CargoTradeCatalog.FileName,
                AuthoritativeCargoCarrierFees = file == CargoCarrierFeeCatalog.FileName };
            if (cfg.AuthoritativeCargoTrade) WriteTradeBackupFixture(catalog);
            else if (cfg.AuthoritativeCargoCarrierFees) WriteCarrierBackupFixture(world);
            else File.WriteAllText(catalog, WorldContentFixture());
            var errors = new List<string>();
            using var host = new WorldServerHost(world, new NullTransport(), cfg);
            var db = host.Database;
            Guid owner = Guid.NewGuid(), holder = Guid.NewGuid();
            db.GetOrCreatePlayer(owner, "A", "").SupportPos = db.DefaultSpawnPos;
            db.GetOrCreatePlayer(holder, "B", "").SupportPos = db.DefaultSpawnPos;
            db.Items[90] = new ItemRecord { ItemId = 90, PrefabIndex = 53, ItemRevision = 4,
                AccessMode = ItemAccessMode.Personal, OwnerPlayerId = owner, HolderPlayerId = holder,
                Placement = ItemPlacementKind.PlayerHand, LastConfirmedPos = db.DefaultSpawnPos };
            db.Items[91] = new ItemRecord { ItemId = 91, PrefabIndex = 55,
                Placement = ItemPlacementKind.Container, ParentItemId = 90 };
            db.Items[92] = new ItemRecord { ItemId = 92, PrefabIndex = 56,
                Placement = ItemPlacementKind.PlayerBelt, HolderPlayerId = holder };
            using (var backup = new WorldBackupService(host, _ => { }, errors.Add)) backup.Request();
            Assert(errors.Count == 0, string.Join(";", errors));
            string dir = Path.Combine(world, "backups");
            string zip = Directory.GetFiles(dir, "*.zip").Single();
            WorldBackupRestoreCli.Restore(zip, restored);
            Assert(File.ReadAllBytes(Path.Combine(restored, file)).SequenceEqual(File.ReadAllBytes(catalog)), "Missing pinned " + file);
            using (var reopened = new WorldServerHost(restored, new NullTransport(), cfg))
            {
                foreach (Guid viewer in new[] { owner, holder })
                {
                    var items = JoinBootstrapCodec.Decode(reopened.Database.BuildJoinBootstrapRaw(viewer, 0)).Items;
                    var crate = items.Single(i => i.ItemId == 90);
                    Assert(crate.ItemRevision == 5 && crate.HolderPlayerId == Guid.Empty && crate.OwnerPlayerId == owner &&
                        crate.Placement == ItemPlacementKind.WorldShore && crate.LocalPos == db.DefaultSpawnPos &&
                        items.Single(i => i.ItemId == 91).ParentItemId == 90 &&
                        items.Any(i => i.ItemId == 92) == (viewer == holder), "bad recovered hand/contents/belt");
                }
            }
            Assert(db.Items[90].HolderPlayerId == holder && db.Items[90].ItemRevision == 4, "Live hand mutated by backup");
            File.AppendAllText(catalog, " ");
            using (var backup = new WorldBackupService(host, _ => { }, errors.Add)) backup.Request();
            Assert(errors.Count == 1 && errors.Single().Contains("checksum mismatch") &&
                Directory.GetFiles(dir, "*.zip").Single() == zip, "Modified catalog was published");
        }
    }

    private static void TestTemplateRecovery(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "template-recovery");
        var cfg = new ServerConfig { WorldId = "template-recovery", UseRealStarterWorld = false, ShareMods = false };
        byte[] source = { 1, 2, 3, 4 };
        using (var cp = new CheckpointWriter(world))
        {
            cp.EnsureTemplate(source);
            cp.WriteCheckpoint(WorldDatabase.CreateDefault(cfg.WorldId), Array.Empty<OperationReceiptRecord>());
        }
        string path = Path.Combine(world, "template.save");
        string current = Path.Combine(world, "current.manifest");
        byte[] pointer = File.ReadAllBytes(current);
        foreach (byte[] bytes in new[] { null, Array.Empty<byte>(), new byte[] { 4, 3, 2, 1 } })
        {
            if (bytes == null) File.Delete(path); else File.WriteAllBytes(path, bytes);
            bool refused = false;
            try { using var damaged = new WorldServerHost(world, new NullTransport(), cfg); }
            catch (InvalidDataException ex) { refused = ex.Message.Contains("template.save"); }
            Assert(refused && File.ReadAllBytes(current).SequenceEqual(pointer) &&
                (bytes == null ? !File.Exists(path) : File.ReadAllBytes(path).SequenceEqual(bytes)), "Template silently replaced");
        }
        File.WriteAllBytes(path, source);
        using var valid = new WorldServerHost(world, new NullTransport(), cfg);
        Assert(valid.Checkpoints.TemplateBytes.SequenceEqual(source), "Wrong restored template");
    }

    private static void TestJournalCorruption(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "wal-corrupt");
        using (var wal = new WalJournal(world))
        {
            wal.OpenAndScan(0, out _);
            for (int i = 0; i < 3; i++)
                wal.Append(new WalRecord { OpKind = 1, Facts = new byte[] { 1, 2, 3 } });
        }
        string first = Path.Combine(world, "operations", "000001.journal");
        string second = Path.Combine(world, "operations", "000002.journal");
        byte[] frames = File.ReadAllBytes(first);
        int size = frames.Length / 3;
        void Reject(byte[] data, byte[] next = null)
        {
            File.WriteAllBytes(first, data);
            if (next != null) File.WriteAllBytes(second, next);
            bool refused = false;
            try { using var scan = new WalJournal(world); scan.OpenAndScan(0, out _); }
            catch (InvalidDataException) { refused = true; }
            Assert(refused && File.ReadAllBytes(first).SequenceEqual(data) &&
                (next == null || File.ReadAllBytes(second).SequenceEqual(next)), "Damaged journal modified or replayed");
            if (next != null) File.Delete(second);
        }
        foreach (int offset in new[] { size, size + 8, frames.Length - 1 })
        {
            byte[] data = frames.ToArray();
            data[offset] ^= 1;
            Reject(data);
        }
        byte[] oversized = frames.ToArray();
        BitConverter.GetBytes(2000).CopyTo(oversized, size + 4);
        Reject(oversized);
        byte[] malformed = frames.ToArray();
        malformed[size * 2 - 1] = 1;
        BitConverter.GetBytes(Crc32.Compute(malformed.Skip(size + 12).Take(size - 12).ToArray())).CopyTo(malformed, size + 8);
        Reject(malformed);
        Reject(frames.Take(size).Concat(frames.Skip(size * 2)).ToArray());
        Reject(frames.Take(size).ToArray(), frames);
        Reject(frames.Take(size - 1).ToArray(), frames.Skip(size).ToArray());
        string third = Path.Combine(world, "operations", "000003.journal");
        File.WriteAllBytes(first, frames.Take(size).ToArray());
        File.WriteAllBytes(third, frames.Skip(size).ToArray());
        using (var legacy = new WalJournal(world))
        {
            legacy.OpenAndScan(1, out var replay);
            Assert(replay.Count == 2 && legacy.LastOperationId == 3, "Legacy pruning hole with contiguous operations was rejected");
        }
        byte[] missing = frames.Skip(2 * size).ToArray();
        File.WriteAllBytes(third, missing);
        Reject(frames.Take(size).ToArray());
        Assert(File.ReadAllBytes(third).SequenceEqual(missing), "Replay gap modified a later segment");
        File.Delete(third);
        string duplicate = Path.Combine(world, "operations", "01.journal");
        File.WriteAllBytes(duplicate, Array.Empty<byte>());
        Reject(frames);
        File.Delete(duplicate);
        for (int n = 1; n < size; n++)
        {
            File.WriteAllBytes(first, frames.Take(size * 2 + n).ToArray());
            using var scan = new WalJournal(world);
            scan.OpenAndScan(1, out var replay);
            Assert(replay.Single().OperationId == 2 && scan.TruncatedTailBytes == n &&
                new FileInfo(first).Length == 2 * size, "Failed genuine partial final frame at " + n);
        }
    }
}
