using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters.Binary;
using System.Security.Cryptography;
using HarmonyLib;
using SailwindCoop.Sync;

internal static partial class Program
{
    private const string NativeSlotOpenPublishChild = "native-slot-open-embedded-publish";

    private static int RunNativeSlotOpenPublishChild(string primary)
    {
        byte[] projection = File.ReadAllBytes(primary + ".projection-fixture");
        using (var staged = AtomicSaveFile.PreparedSlot.Stage(primary, false, _ => projection, preserveBackup: true))
            staged.Publish();
        return 23;
    }

    private static void VerifyNativeWorldReadEntry(string dir) => WithVanillaSaveTypes((plugin, save) =>
    {
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
        var target = save.Assembly.GetType("SaveLoadManager", true).GetMethod("LoadGame", new[] { typeof(int) });
        var hooks = plugin.GetType("SailwindCoop.Sync.SavePatches", true);
        var open = hooks.GetMethod("OpenWorldReadFile", hidden);
        var instructions = PatchProcessor.GetOriginalInstructions(target);
        int CountCalls(IEnumerable<CodeInstruction> il, string method) =>
            il.Count(instruction => instruction.operand is MethodInfo info && info.Name == method);
        var patched = ((IEnumerable<CodeInstruction>)hooks.GetMethod("ReadStagedWorld", hidden)
            .Invoke(null, new object[] { instructions })).ToList();
        int entry = patched.FindIndex(instruction => Equals(instruction.operand, open));
        int deserialize = patched.FindIndex(instruction => instruction.operand is MethodInfo info && info.Name == "Deserialize");
        Assert(patched.Count == instructions.Count + 1 && entry > 2 && deserialize > entry &&
            patched[entry - 2].opcode == OpCodes.Ldc_I4_3 && patched[entry - 1].opcode == OpCodes.Ldarg_1 &&
            CountCalls(patched, "Open") == 0 && CountCalls(patched, "OpenWorldReadFile") == 1 &&
            CountCalls(patched, "GetCurrentSavePath") == 1 && CountCalls(patched, "GetBackupPath") == 1 &&
            CountCalls(patched, "Close") == CountCalls(instructions, "Close"),
            "real LoadGame retains both native paths, mode, close and deserialize, with only the open redirected");
        var router = PatchProcessor.GetOriginalInstructions(open);
        int IndexOf(string method) => router.FindIndex(instruction => instruction.operand is MethodInfo info && info.Name == method);
        Assert(IndexOf("Open") >= 0 && IndexOf("Open") < IndexOf("GetDedicatedStagedLoadPath") &&
            IndexOf("GetDedicatedStagedLoadPath") < IndexOf("GetStagedLoadPath") &&
            IndexOf("GetStagedLoadPath") < IndexOf("OpenVanillaSlotRead") && CountCalls(router, "Open") == 3,
            "numbered backups and both private staging paths must still use the original File.Open");

        var transfer = plugin.GetType("SailwindCoop.Sync.SaveTransferSync", true)
            .GetMethod("ReadHostSaveBytes", BindingFlags.Static | BindingFlags.Public);
        var hostRead = PatchProcessor.GetOriginalInstructions(transfer);
        var current = PatchProcessor.GetOriginalInstructions(hooks.GetMethod("OpenCurrentWorldRead", hidden));
        Assert(CountCalls(hostRead, "OpenCurrentWorldRead") == 1 && CountCalls(hostRead, "ReadBytes") == 1 &&
            CountCalls(hostRead, "ReadAllBytes") == 0 && CountCalls(current, "OpenVanillaSlotRead") == 1 &&
            CountCalls(current, "ResolveSlotSavePath") == 1,
            "Classic streaming must read the same leased handle, not resolve a path and open it again");

        var slots = save.Assembly.GetType("SaveSlots", true);
        var currentSlot = slots.GetField("currentSlot", BindingFlags.Public | BindingFlags.Static);
        var instanceSlot = plugin.GetType("SailwindCoop.Runtime.LocalInstanceSlot", true);
        var activeLease = instanceSlot.GetField("_processLease", hidden);
        object previousSlot = currentSlot.GetValue(null), previousLease = activeLease.GetValue(null);
        var dayField = save.GetField("day");
        byte[] Save(int day)
        {
            object value = FormatterServices.GetUninitializedObject(save);
            dayField.SetValue(value, day);
            using (var stream = new MemoryStream())
            {
                new BinaryFormatter().Serialize(stream, value);
                return stream.ToArray();
            }
        }
        int ReadDay(FileStream stream) => (int)dayField.GetValue(new BinaryFormatter().Deserialize(stream));
        FileStream Open(string path, int backup = 0)
            => (FileStream)open.Invoke(null, new object[] { path, FileMode.Open, backup });

        string slot = Path.Combine(dir, "native-open-slot.save");
        string backupPath = Path.Combine(dir, "native-open-slot_backup2.save");
        try
        {
            currentSlot.SetValue(null, 0);
            File.WriteAllBytes(slot, Save(1));
            File.WriteAllBytes(backupPath, Save(8));
            using var sha = SHA256.Create();
            string overlay = AtomicSaveFile.VanillaCargoCheckpointPath(slot, sha.ComputeHash(File.ReadAllBytes(slot)));
            File.WriteAllBytes(overlay, Save(2));
            Assert(AtomicSaveFile.ResolveVanillaSlotReadPath(slot) == overlay, "fixture must select the overlay");

            using (AtomicSaveFile.AcquireVanillaSlotWriter(backupPath))
            using (var backup = Open(backupPath, 2))
                Assert(backup.CanWrite && ReadDay(backup) == 8,
                    "the native numbered backup keeps its exact path, original access and no slot lease");
            using (AtomicSaveFile.AcquireVanillaSlotWriter(slot))
            {
                bool blocked = false;
                try { using (Open(slot)) { } }
                catch (TargetInvocationException e) when (e.InnerException is IOException io && io.Message.Contains("for reading"))
                { blocked = true; }
                Assert(blocked, "an ordinary load cannot select/open while a publisher has the slot leased");
            }

            string lockFile = slot + ".coop-write.lock";
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                var originalLockMode = File.GetAttributes(lockFile);
                File.SetAttributes(lockFile, originalLockMode | FileAttributes.ReadOnly);
                try
                {
                    using var readonlyLease = Open(slot);
                    Assert(ReadDay(readonlyLease) == 2, "read-only lock still selects the correct overlay");
                }
                finally { File.SetAttributes(lockFile, originalLockMode); }
            }

            using (var openedOverlay = Open(slot))
            {
                Assert(!openedOverlay.CanWrite, "the current snapshot must be read-only");
                File.WriteAllBytes(slot + ".projection-fixture", Save(3));
                Child(NativeSlotOpenPublishChild, slot);
                Assert(!File.Exists(overlay) && ReadDay(openedOverlay) == 2,
                    "a second process can retire the selected overlay during load without breaking its already-open handle");
                bool stalePathIsGone = false;
                try { using (File.Open(overlay, FileMode.Open)) { } }
                catch (FileNotFoundException) { stalePathIsGone = true; }
                Assert(stalePathIsGone, "the former path-only reader would have failed on the exact same interleaving");
            }

            using (var openedPrimary = Open(slot))
            {
                File.WriteAllBytes(slot + ".projection-fixture", Save(4));
                Child(NativeSlotOpenPublishChild, slot);
                Assert(ReadDay(openedPrimary) == 3, "the second process must also replace an already-open primary");
                using (var fresh = Open(slot))
                    Assert(ReadDay(fresh) == 4, "a new load reads the new generation, not the retained old descriptor");
            }

            var leaseType = instanceSlot.GetNestedType("Lease", BindingFlags.Public);
            using (var lease = (IDisposable)Activator.CreateInstance(leaseType,
                BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { 2, null, "" }, null))
            {
                activeLease.SetValue(null, lease);
                currentSlot.SetValue(null, 6);
                string vanilla = Path.Combine(dir, "slot6.save");
                string isolated = Path.Combine(dir, "slot6.2.save");
                File.WriteAllBytes(vanilla, Save(10));
                File.WriteAllBytes(isolated, Save(20));
                using (AtomicSaveFile.AcquireVanillaSlotWriter(vanilla))
                using (var isolatedRead = Open(vanilla))
                    Assert(ReadDay(isolatedRead) == 20 && File.Exists(isolated + ".coop-write.lock"),
                        "the current per-process guest slot must resolve and lease only its suffixed primary");
            }
        }
        finally
        {
            activeLease.SetValue(null, previousLease);
            currentSlot.SetValue(null, previousSlot);
        }
    });
}
