using System;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestVerifiedV7RollbackCopy(string tempRoot)
    {
        const string worldId = "rollback-wst6";
        string success = Path.Combine(tempRoot, "wst6-verified");
        string failed = Path.Combine(tempRoot, "wst6-failed");
        var cfg = new ServerConfig { WorldId = worldId, UseRealStarterWorld = false };

        byte[] Seed(string world, bool damageTemplate, bool omitManifestSchema = false)
        {
            var db = WorldDatabase.CreateDefault(worldId);
            db.Vessels.Clear();
            db.Items.Clear();
            using var writer = new CheckpointWriter(world);
            var expected = writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
            using var data = new MemoryStream();
            using (var fields = new BinaryWriter(data, Encoding.UTF8, leaveOpen: true))
            {
                fields.Write(0x57535436u); // Exact WST6 empty layout; optional manual-restore trailer absent.
                fields.Write(6);
                fields.Write(db.WorldId);
                fields.Write(db.ServerTick);
                fields.Write(db.GameDay);
                fields.Write(db.TimeOfDay);
                fields.Write(db.LastOperationId);
                fields.Write(db.DomainRevision);
                fields.Write(db.NextItemId);
                fields.Write(db.NextBoatIndex);
                fields.Write(0); // Vessels
                fields.Write(0); // Items
                fields.Write(0); // Inline sidecars
            }
            byte[] binary = data.ToArray();
            expected.SchemaVersion = 6;
            expected.WorldStateSha256 = CheckpointWriter.ComputeSha256Hex(binary);
            string gen = Path.Combine(world, "generations", "000001");
            File.WriteAllBytes(Path.Combine(gen, "world-state.bin"), binary);
            var fieldsMap = SimpleJson.ParseObject(expected.ToJson());
            if (omitManifestSchema) fieldsMap.Remove("SchemaVersion");
            string manifestJson = SimpleJson.SerializeObject(fieldsMap);
            File.WriteAllText(Path.Combine(gen, "manifest.json"), manifestJson);
            string current = Path.Combine(world, "current.manifest");
            File.Move(current, current + ".bak");
            File.WriteAllText(current + ".bak", manifestJson);
            if (damageTemplate) File.AppendAllText(Path.Combine(world, "template.save"), "synthetic bad template");
            return File.ReadAllBytes(current + ".bak");
        }

        byte[] oldPointer = Seed(success, false, omitManifestSchema: true);
        using (var world = new WorldServerHost(success, new NullTransport(), cfg))
        {
            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(success, out var db, out _, out var current) &&
                current.SchemaVersion == 7 && current.VerifiedWorldStateVersion == 7 && db.WorldEpoch == 1,
                "WST6 fallback with missing manifest schema should publish v7 at epoch 1");
            var directory = Directory.GetDirectories(tempRoot, "wst6-verified.before-v7-*").Single();
            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(directory, out _, out _, out var old) &&
                old.VerifiedWorldStateVersion == 6 && old.SchemaVersion == 7 &&
                File.ReadAllBytes(Path.Combine(directory, "current.manifest.bak")).SequenceEqual(oldPointer),
                "Rollback is a verified copy of the exact old checkpoint, including fallback manifest");
            world.SimulateCrashDispose();
        }
        // A current checkpoint must not get an extra backup even if its JSON metadata is stale.
        string livePointer = Path.Combine(success, "current.manifest");
        var stale = SimpleJson.ParseObject(File.ReadAllText(livePointer));
        stale["SchemaVersion"] = 6;
        File.WriteAllText(livePointer, SimpleJson.SerializeObject(stale));
        using (var reopened = new WorldServerHost(success, new NullTransport(), cfg))
        {
            Assert(Directory.GetDirectories(tempRoot, "wst6-verified.before-v7-*").Length == 1,
                "Actual WST7 data must not trigger another backup regardless of manifest metadata");
            reopened.SimulateCrashDispose();
        }
        byte[] damagedPointer = Seed(failed, true);
        bool refused = false;
        try { using var world = new WorldServerHost(failed, new NullTransport(), cfg); }
        catch (IOException ex) { refused = ex.Message.Contains("Pre-upgrade backup did not complete"); }
        Assert(refused && !File.Exists(Path.Combine(failed, "current.manifest")) &&
            File.ReadAllBytes(Path.Combine(failed, "current.manifest.bak")).SequenceEqual(damagedPointer) &&
            Directory.GetDirectories(Path.Combine(failed, "generations")).Length == 1 &&
            Directory.GetDirectories(tempRoot, "wst6-failed.before-v7-*").Single().EndsWith(".partial", StringComparison.Ordinal),
            "Failed verification must not write new checkpoints or expose a rollback folder as complete");
    }
}
