using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization.Formatters.Binary;
using System.Security.Cryptography;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private const string VanillaSlotWriterChild = "native-vanilla-slot-writer";

    private static int RunVanillaSlotWriterChild(string path)
    {
        try
        {
            AtomicSaveFile.WriteWorld(path, index => path + ".rolling-" + index, stream => stream.WriteByte(42));
            return 23;
        }
        catch (IOException error) when (error.Message.StartsWith("Could not lock vanilla save slot", StringComparison.Ordinal))
        {
            return 24;
        }
    }

    private static void VerifyVanillaSlotWriterProtocol(string dir)
    {
        string slot = Path.Combine(dir, "writer-shared.save"), other = Path.Combine(dir, "writer-independent.save");
        byte[] earlier = { 17 };
        File.WriteAllBytes(slot, earlier);
        File.WriteAllBytes(slot + ".rolling-1", earlier);
        using (AtomicSaveFile.AcquireVanillaSlotWriter(slot))
        {
            Child(VanillaSlotWriterChild, Path.Combine(dir, ".", Path.GetFileName(slot)), expectedExit: 24);
            Child(VanillaSlotWriterChild, other);
            Assert(File.ReadAllBytes(slot).SequenceEqual(earlier) &&
                File.ReadAllBytes(slot + ".rolling-1").SequenceEqual(earlier) && !File.Exists(slot + ".rolling-2") &&
                File.ReadAllBytes(other).SequenceEqual(new byte[] { 42 }),
                "a competing native save must not change the leased slot or block a separate slot");
        }
        Child(VanillaSlotWriterChild, slot);
        Assert(File.ReadAllBytes(slot).SequenceEqual(new byte[] { 42 }) &&
            File.ReadAllBytes(slot + ".rolling-1").SequenceEqual(earlier) &&
            File.ReadAllBytes(slot + ".rolling-2").SequenceEqual(earlier),
            "the other process must be able to publish and rotate backups after the lease is released");

        string newSlot = Path.Combine(dir, "writer-appeared.save");
        using (var staged = AtomicSaveFile.PreparedSlot.Stage(newSlot, keepPersonalBytes: true, source =>
        {
            Assert(source == null, "a missing target must have no personal source");
            return earlier;
        }, preserveBackup: false))
        {
            Child(VanillaSlotWriterChild, newSlot);
            AssertStale(staged);
        }
        Assert(File.ReadAllBytes(newSlot).SequenceEqual(new byte[] { 42 }) && !File.Exists(newSlot + ".bak") &&
            Directory.GetFiles(dir, "writer-*.save.*.tmp").Length == 0,
            "a file created while staging must not be overwritten or leave a stale temporary");

        using (var staged = AtomicSaveFile.PreparedSlot.Stage(slot, keepPersonalBytes: false, _ => earlier, preserveBackup: false))
        using (var sha = SHA256.Create())
        {
            string cargo = AtomicSaveFile.VanillaCargoCheckpointPath(slot, sha.ComputeHash(File.ReadAllBytes(slot)));
            using (AtomicSaveFile.AcquireVanillaSlotWriter(slot))
                AtomicSaveFile.Write(cargo, stream => stream.WriteByte(51), preserveBackup: true);
            AssertStale(staged);
            Assert(File.ReadAllBytes(cargo).SequenceEqual(new byte[] { 51 }) &&
                File.ReadAllBytes(slot).SequenceEqual(new byte[] { 42 }),
                "a native cargo checkpoint appeared after staging without changing the primary; neither may be displaced");
        }

        void AssertStale(AtomicSaveFile.PreparedSlot staged)
        {
            try { staged.Publish(); }
            catch (IOException error) when (error.Message == AtomicSaveFile.PreparedSlot.StaleSlotMessage) { return; }
            throw new Exception("prepared slot must refuse publication with an explicit stale-slot diagnostic");
        }
    }

    private static void VerifyPreparedCargoOverlayRetirement(string dir)
    {
        string slot = Path.Combine(dir, "retire-overlay.save");
        byte[] basis = { 7, 8, 9 }, overlay = { 12, 13, 14 }, next = { 17, 18, 19 };
        File.WriteAllBytes(slot, basis);
        File.WriteAllBytes(slot + ".bak", basis);
        using (var sha = SHA256.Create())
        {
            string active = AtomicSaveFile.VanillaCargoCheckpointPath(slot, sha.ComputeHash(basis));
            string future = AtomicSaveFile.VanillaCargoCheckpointPath(slot, sha.ComputeHash(next));
            File.WriteAllBytes(active, overlay);
            Assert(AtomicSaveFile.ResolveVanillaSlotReadPath(slot) == active, "the current overlay must be selected");

            using (var sameBytes = AtomicSaveFile.PreparedSlot.Stage(slot, false, _ => basis, preserveBackup: true))
            {
                if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                {
                    // A native reader permits reading the effective save but denies its
                    // rename. The old base/overlay must still be loadable after refusal.
                    using (new FileStream(active, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        ExpectFailure(sameBytes.Publish);
                        Assert(AtomicSaveFile.ResolveVanillaSlotReadPath(slot) == active &&
                            File.ReadAllBytes(active).SequenceEqual(overlay) && File.ReadAllBytes(slot).SequenceEqual(basis),
                            "locked exact overlay must abort before making the old effective save disappear");
                    }
                }
                sameBytes.Publish();
            }
            Assert(AtomicSaveFile.ResolveVanillaSlotReadPath(slot) == slot && !File.Exists(active) &&
                File.ReadAllBytes(slot).SequenceEqual(basis) && File.ReadAllBytes(slot + ".bak").SequenceEqual(basis),
                "retirement of an active overlay must also commit when the exported base is byte-identical");

            // An unremovable old overlay is not a commit failure once a different
            // base is published, nor may a metadata-cache hit make it active again.
            File.WriteAllBytes(active, overlay);
            File.WriteAllBytes(future, overlay);
            Assert(AtomicSaveFile.ResolveVanillaSlotReadPath(slot) == active, "test the exact read-path decision before publication");
            DateTime stamp = File.GetLastWriteTimeUtc(slot);
            using (Environment.OSVersion.Platform == PlatformID.Win32NT
                ? new FileStream(active, FileMode.Open, FileAccess.Read, FileShare.Read) : null)
            using (var different = AtomicSaveFile.PreparedSlot.Stage(slot, true, _ => next, preserveBackup: true))
            {
                string expected = BitConverter.ToString(sha.ComputeHash(next)).Replace("-", "").ToLowerInvariant();
                string publishing = null;
                bool published = false;
                different.Publishing = digest => publishing = digest;
                different.Published = () => published = publishing == expected;
                different.Publish();
                Assert(published, "publication reports the projected digest before completion");
                File.SetLastWriteTimeUtc(slot, stamp);
                Assert(AtomicSaveFile.ResolveVanillaSlotReadPath(slot) == slot && !File.Exists(future) &&
                    File.ReadAllBytes(slot).SequenceEqual(next) && File.ReadAllBytes(slot + ".bak").SequenceEqual(basis),
                    "the successful export takes precedence even if an old checkpoint cannot be deleted");
            }
        }
    }

    private static void VerifySlotAudit(string dir)
    {
        string slot = Path.Combine(dir, "slot-audit.save");
        string backup = slot + ".bak";
        byte[] SaveEnvelope(char value)
        {
            using (var stream = new MemoryStream())
            {
                new BinaryFormatter().Serialize(stream, new string(value, 96));
                return stream.ToArray();
            }
        }
        byte[] previous = SaveEnvelope('a');
        byte[] replacement = SaveEnvelope('b');
        void WriteSlot(byte[] bytes) => AtomicSaveFile.WriteVanillaSlot(slot, s => s.Write(bytes, 0, bytes.Length));

        WriteSlot(previous);
        Assert(!File.Exists(backup), "new slot should not invent a backup");
        string staged = slot + ".join";
        File.WriteAllBytes(staged, replacement);
        AtomicSaveFile.CommitVanillaSlot(staged, slot);
        Assert(File.ReadAllBytes(backup).SequenceEqual(previous) && File.ReadAllBytes(slot).SequenceEqual(replacement),
            "deferred commit should back up exactly the prior save");
        // An interrupted write may have a valid header and length but not the MessageEnd.
        File.WriteAllBytes(slot, replacement.Take(replacement.Length - 1).ToArray());
        Assert(AtomicSaveFile.LooksLikeValidSaveFile(slot), "interruption fixture must still pass the fast header check");
        WriteSlot(replacement);
        Assert(File.ReadAllBytes(backup).SequenceEqual(previous), "an interrupted save displaced the good backup");
        ExpectFailure(() => AtomicSaveFile.WriteVanillaSlot(slot, s => { throw new IOException("cancelled"); }));
        Assert(File.ReadAllBytes(backup).SequenceEqual(previous) && File.ReadAllBytes(slot).SequenceEqual(replacement),
            "a failed replacement should leave both slot versions unchanged");

        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var host = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Runtime.EmbeddedHostController");
            var start = host.Methods.Single(method => method.Name == "StartNewOrFromCurrentSaveCore");
            var calls = start.Body.Instructions.Select(instruction => instruction.Operand as MethodReference)
                .Where(method => method != null).Select(method => method.Name).ToList();
            int check = calls.IndexOf("PreflightSave");
            int stage = calls.IndexOf("ExportSaveToWorldDirectoryAtEpoch");
            Assert(check >= 0 && stage > check && calls.IndexOf("Install") > stage && !calls.Contains("WipeWorldArtifactsLocked"),
                "embedded startup must preflight config and stage an export before replacing its live world");
            var client = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Runtime.DedicatedClientSession");
            var ack = client.Methods.Single(method => method.Name == "HandleHelloExtAck");
            var ackCalls = ack.Body.Instructions.Select(instruction => instruction.Operand as MethodReference)
                .Where(method => method != null).Select(method => method.Name).ToList();
            Assert(!ackCalls.Contains("HasCachedTemplate") && ackCalls.Count(name => name == "OnHelloExtAck") == 1,
                "handshake must validate the cached template only after final acknowledgement");
        }

        WithRuntimeAssembly(asm =>
        {
            var synth = asm.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", true);
            const BindingFlags staticFlags = BindingFlags.Static | BindingFlags.NonPublic;
            var tryRead = synth.GetMethod("TryReadCachedTemplate", staticFlags);
            var hash = asm.GetType("SailwindCoop.WorldServer.CheckpointWriter", true).GetMethod("ComputeSha256Hex");
            string expectedSha = (string)hash.Invoke(null, new object[] { previous });
            string template = Path.Combine(dir, "cache-template.save");
            bool ReadTemplate(int expectedBytes, out byte[] bytes)
            {
                object[] args = { template, expectedSha, expectedBytes, null };
                bool ok = (bool)tryRead.Invoke(null, args);
                bytes = (byte[])args[3];
                return ok;
            }
            Assert(!ReadTemplate(previous.Length, out _), "missing cached template must be fetched");
            File.WriteAllBytes(template, previous);
            Assert(ReadTemplate(previous.Length, out byte[] cached) && cached.SequenceEqual(previous),
                "matching cached template should be reused");
            Assert(!ReadTemplate(previous.Length + 1, out _), "advertised size must agree with the cache");
            File.WriteAllBytes(template, replacement);
            Assert(!ReadTemplate(previous.Length, out _), "changed cached asset must not pass the SHA check");
            File.WriteAllBytes(template, previous);
            Assert(ReadTemplate(previous.Length, out _), "restored cache must be checked afresh");

            var type = asm.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer+JoinChunkBuffer", true);
            object buffer = Activator.CreateInstance(type, true);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            MethodInfo begin = type.GetMethod("Begin", flags);
            MethodInfo append = type.GetMethod("Append", flags);
            MethodInfo finish = type.GetMethod("Finish", flags);
            var active = type.GetProperty("Active", flags);
            var validCount = type.GetMethod("ValidCount", BindingFlags.Static | BindingFlags.NonPublic);
            bool Valid(int length, int count) => (bool)validCount.Invoke(null, new object[] { length, count });
            Assert(Valid(1025, 2) && Valid(65536, 1) && Valid(65537, 2) && !Valid(65537, 1),
                "join chunk-count bounds should match the server");
            var first = new byte[1024];
            first[1023] = 7;
            var tail = new byte[] { 8 };
            foreach (int count in new[] { 0, 2 }) // template has no count; bootstrap announces it
            {
                begin.Invoke(buffer, new object[] { 1025, count });
                Assert((bool)append.Invoke(buffer, new object[] { 0, first }), "valid first chunk rejected");
                Assert((bool)append.Invoke(buffer, new object[] { 1, tail }), "valid tail rejected");
                var args = new object[] { null };
                Assert((bool)finish.Invoke(buffer, args) && ((byte[])args[0]).SequenceEqual(first.Concat(tail)) &&
                    !(bool)active.GetValue(buffer), "join did not assemble and release the stream");
            }
            // Both the raw and gzip paths must deliver identical bytes without retaining chunks.
            MethodInfo finishPayload = type.GetMethod("FinishPayload", flags);
            var raw = new byte[128 * 1024 + 17];
            new Random(139).NextBytes(raw);
            for (int i = 0; i < raw.Length; i += 2) raw[i] = 0;
            byte[] packed = SaveCompression.Pack(raw);
            Assert(packed != null && packed.Length > 32768, "bootstrap gzip fixture must span multiple chunks");
            foreach (var payload in new[] { packed, raw })
            {
                const int chunkBytes = 32768;
                int count = (payload.Length + chunkBytes - 1) / chunkBytes;
                begin.Invoke(buffer, new object[] { payload.Length, count });
                for (int i = 0; i < count; i++)
                {
                    int offset = i * chunkBytes;
                    var piece = new byte[Math.Min(chunkBytes, payload.Length - offset)];
                    Buffer.BlockCopy(payload, offset, piece, 0, piece.Length);
                    Assert((bool)append.Invoke(buffer, new object[] { i, piece }), "bootstrap payload rejected");
                }
                var assembled = new object[] { raw.Length, null };
                Assert((bool)finishPayload.Invoke(buffer, assembled) && ((byte[])assembled[1]).SequenceEqual(raw) &&
                    !(bool)active.GetValue(buffer), "bootstrap payload changed or retained after assembly");
            }

            begin.Invoke(buffer, new object[] { 1025, 2 });
            append.Invoke(buffer, new object[] { 0, first });
            Assert(!(bool)finish.Invoke(buffer, new object[] { null }) && !(bool)active.GetValue(buffer),
                "cancelled stream must not retain partial bytes");
        });
    }
}
