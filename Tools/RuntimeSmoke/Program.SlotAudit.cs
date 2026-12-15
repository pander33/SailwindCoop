using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization.Formatters.Binary;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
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
        void WriteSlot(byte[] bytes) => AtomicSaveFile.Write(slot, s => s.Write(bytes, 0, bytes.Length),
            preserveBackup: AtomicSaveFile.PreserveSlotBackup(slot));

        WriteSlot(previous);
        Assert(!File.Exists(backup), "new slot should not invent a backup");
        string staged = slot + ".join";
        File.WriteAllBytes(staged, replacement);
        AtomicSaveFile.Commit(staged, slot, AtomicSaveFile.PreserveSlotBackup(slot));
        Assert(File.ReadAllBytes(backup).SequenceEqual(previous) && File.ReadAllBytes(slot).SequenceEqual(replacement),
            "deferred commit should back up exactly the prior save");
        // An interrupted write may have a valid header and length but not the MessageEnd.
        File.WriteAllBytes(slot, replacement.Take(replacement.Length - 1).ToArray());
        Assert(AtomicSaveFile.LooksLikeValidSaveFile(slot), "interruption fixture must still pass the fast header check");
        WriteSlot(replacement);
        Assert(File.ReadAllBytes(backup).SequenceEqual(previous), "an interrupted save displaced the good backup");
        ExpectFailure(() => AtomicSaveFile.Write(slot, s => { throw new IOException("cancelled"); },
            preserveBackup: AtomicSaveFile.PreserveSlotBackup(slot)));
        Assert(File.ReadAllBytes(backup).SequenceEqual(previous) && File.ReadAllBytes(slot).SequenceEqual(replacement),
            "a failed replacement should leave both slot versions unchanged");

        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var host = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Runtime.EmbeddedHostController");
            var start = host.Methods.Single(method => method.Name == "StartNewOrFromCurrentSave");
            var calls = start.Body.Instructions.Select(instruction => instruction.Operand as MethodReference)
                .Where(method => method != null).Select(method => method.Name).ToList();
            int check = calls.IndexOf("PreflightSave");
            Assert(check >= 0 && calls.IndexOf("WipeWorldArtifactsLocked") > check && calls.IndexOf("ExportSaveToWorldDirectory") > check,
                "embedded startup must preflight config before wiping or re-exporting its world");
        }

        WithRuntimeAssembly(asm =>
        {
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
            begin.Invoke(buffer, new object[] { 1025, 2 });
            append.Invoke(buffer, new object[] { 0, first });
            Assert(!(bool)finish.Invoke(buffer, new object[] { null }) && !(bool)active.GetValue(buffer),
                "cancelled stream must not retain partial bytes");
        });
    }
}
