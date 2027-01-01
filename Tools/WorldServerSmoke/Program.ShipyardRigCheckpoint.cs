using System;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestShipyardRigCheckpointSelection(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "verified-shipyard-rig");
        var db = WorldDatabase.CreateStarterWorld("rig-checkpoint");
        var boat = db.Vessels.Values.Single();
        const string sentinel = "distinctive-binary-rig-marker-0101";
        GenerationManifest current;
        using (var cp = new CheckpointWriter(world))
        {
            cp.AcquireWorldLock(); cp.EnsureTemplate();
            cp.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
            boat.ModRig = sentinel; boat.HasCustomRig = true;
            current = cp.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        }
        byte[] StringRecord(string s)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            writer.Write(s); writer.Flush(); return stream.ToArray();
        }
        string gen = Path.Combine(world, "generations", current.Generation.ToString("D6"));
        string state = Path.Combine(gen, "world-state.bin");
        byte[] raw = File.ReadAllBytes(state), needle = StringRecord(sentinel);
        byte[] full = StringRecord(new string('s', 16385));
        var binaryAlphabet = Encoding.GetEncoding(28591);
        string view = binaryAlphabet.GetString(raw), search = binaryAlphabet.GetString(needle);
        int start = view.IndexOf(search, StringComparison.Ordinal);
        Assert(start >= 0 && start == view.LastIndexOf(search, StringComparison.Ordinal), "synthetic rig not unique in checkpoint");
        byte[] oldFormat = new byte[raw.Length - needle.Length + full.Length];
        Buffer.BlockCopy(raw, 0, oldFormat, 0, start);
        Buffer.BlockCopy(full, 0, oldFormat, start, full.Length);
        Buffer.BlockCopy(raw, start + needle.Length, oldFormat, start + full.Length, raw.Length - start - needle.Length);
        current.WorldStateSha256 = CheckpointWriter.ComputeSha256Hex(oldFormat);
        string pointer = Path.Combine(world, "current.manifest"), previous = Path.Combine(world,"previous.manifest");
        string manifest = current.ToJson(); string prior = File.ReadAllText(previous);
        File.WriteAllBytes(state, oldFormat); File.WriteAllText(pointer, manifest); File.WriteAllText(Path.Combine(gen,"manifest.json"), manifest);

        Assert(!CheckpointWriter.TryLoadLatestValidReadOnly(world, out var readOnly, out _, out _) && readOnly == null,
            "a read-only check silently selected older progress for a verified but unrepresentable ship");
        bool refused = false;
        using (var cp = new CheckpointWriter(world))
        {
            cp.AcquireWorldLock();
            try { cp.TryLoadLatestValid(out _, out _, out _); }
            catch (InvalidDataException ex) when (ex.Message.Contains("ship") || ex.Message.Contains("Ship")) { refused = true; }
        }
        Assert(refused && File.ReadAllText(pointer) == manifest && File.ReadAllText(previous) == prior &&
            File.ReadAllBytes(state).SequenceEqual(oldFormat), "live checkpoint selection reverted or changed the unsupported ship");
    }
}
