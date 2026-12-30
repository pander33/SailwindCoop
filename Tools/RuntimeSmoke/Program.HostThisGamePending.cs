using System;
using System.IO;
using System.Linq;
using Mono.Cecil;

internal static partial class Program
{
    private static void RunHostThisGamePendingTests(string root)
    {
        Test("HostThisGame T08: intact legacy imports remain untouched and do not block a fresh host attempt", () =>
            WithVanillaSaveTypes((plugin, save) =>
            {
                var scan = plugin.GetType("SailwindCoop.Runtime.HostPreviewSoloImport", true)
                    .GetMethod("RequireNoPendingReceipt", M5SoloStatic);
                Assert(scan != null, "Missing read-only pre-save check for a closed Solo import.");
                var f = new M5SoloFixture(plugin, save, Path.Combine(root, "t8p"));
                var cut = M5SoloMakeDeliveryStage(f);
                string stageRoot = Path.GetDirectoryName(cut.Stage);
                void Check(int slot, int profile, string path, string key, Guid owner) =>
                    scan.Invoke(null, new object[] { stageRoot, cut.Root, path, key, slot, profile, owner });
                void Original() => Check(M5SoloFixture.Slot, M5SoloFixture.ProfileSlot, f.Primary, f.Key, f.Owner);
                var changed = new byte[] { 9, 3, 92, 1, 84 };
                File.WriteAllBytes(f.Primary, changed);
                using (new FileStream(f.Primary, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    var before = M5SoloSnapshot(cut.Stage);
                    Original();
                    Assert(!Directory.Exists(cut.Destination) && M5SoloSameFiles(cut.Stage, before),
                        "Checking a staged import must not deliver, change or remove it.");
                    Check(4, M5SoloFixture.ProfileSlot, Path.Combine(Path.GetDirectoryName(f.Primary), "slot4.save"), f.Key, f.Owner);
                    Check(M5SoloFixture.Slot, M5SoloFixture.ProfileSlot, Path.Combine(f.Root, "elsewhere", "slot3.save"), f.Key, f.Owner);
                    Check(M5SoloFixture.Slot, 3, f.Primary, Path.Combine(Path.GetDirectoryName(f.Key), "coop_identity.3.key"), f.Owner);
                    Check(M5SoloFixture.Slot, M5SoloFixture.ProfileSlot, f.Primary, f.Key, Guid.NewGuid());
                    using (var pending = f.PrepareDelivery(cut.Stage, cut.Root, cut.World, cut.Digest, cut.SourcePathPin))
                        Assert(f.Deliver(pending) == "Delivered", "Seed a real delivered, still fenced import.");
                    var delivered = M5SoloSnapshot(cut.Destination);
                    Original();
                    Assert(M5SoloSameFiles(cut.Destination, delivered) && M5SoloSameFiles(cut.Stage, before),
                        "Checking a delivered import must neither activate it nor change the stage.");
                    string record = Path.Combine(cut.Destination, ".world-pack-solo-import");
                    byte[] proof = File.ReadAllBytes(record);
                    File.WriteAllBytes(record, proof.Take(proof.Length - 1).ToArray());
                    try { M5SoloRefuses(Original, "damaged destination"); }
                    finally { File.WriteAllBytes(record, proof); }
                    string activeRecord = Path.Combine(cut.Destination, ".world-pack-activated");
                    File.Copy(record, activeRecord);
                    try { M5SoloRefuses(Original, "inconsistent activation"); }
                    finally { File.Delete(activeRecord); }
                    using (var pending = f.PrepareDelivery(cut.Stage, cut.Root, cut.World, cut.Digest, cut.SourcePathPin))
                        Assert(M5SoloActivate(f, pending) == "Activated", "Seed a real completed import.");
                    var active = M5SoloSnapshot(cut.Destination);
                    Original();
                    Assert(M5SoloSameFiles(cut.Destination, active) && M5SoloSameFiles(cut.Stage, before),
                        "A completed import is not pending, even though its private stage is retained.");
                }
                Assert(File.ReadAllBytes(f.Primary).SequenceEqual(changed),
                    "The pending check must not open the native save for reading or change any bytes.");
            }));
        Test("HostThisGame T08: damaged but identifiable pending evidence refuses only its original slot and owner", () =>
            WithVanillaSaveTypes((plugin, save) =>
            {
                var scan = plugin.GetType("SailwindCoop.Runtime.HostPreviewSoloImport", true).GetMethod("RequireNoPendingReceipt", M5SoloStatic);
                Assert(scan != null, "Missing pending import verification.");
                var f = new M5SoloFixture(plugin, save, Path.Combine(root, "t8e"));
                var cut = M5SoloMakeDeliveryStage(f);
                string stageRoot = Path.GetDirectoryName(cut.Stage);
                string record = Path.Combine(cut.Stage, ".world-pack-solo-import");
                var original = File.ReadAllBytes(record);
                string encoded = System.Text.Encoding.ASCII.GetString(original);
                void Check(int slot, int profile, string path, string key, Guid owner) =>
                    scan.Invoke(null, new object[] { stageRoot, cut.Root, path, key, slot, profile, owner });
                void Original() => Check(M5SoloFixture.Slot, M5SoloFixture.ProfileSlot, f.Primary, f.Key, f.Owner);
                string Change(int field, string to)
                {
                    var fields = encoded.Split('\n'); fields[field] = to; return string.Join("\n", fields);
                }
                try
                {
                    var displaced = new string(encoded.Split('\n')[10][0] == '0' ? '1' : '0', 64);
                    foreach (string changed in new[] {
                        encoded.TrimEnd('\n'), string.Join("\n", encoded.Split('\n').Take(7)), encoded + new string('x', 800),
                        Change(9, "damaged-destination"), Change(10, "not-a-digest"), Change(10, displaced),
                        Change(11, "damaged-fingerprint"), Change(12, "damaged-config") })
                    {
                        File.WriteAllBytes(record, System.Text.Encoding.ASCII.GetBytes(changed));
                        M5SoloRefuses(Original, "damaged");
                        Check(4, M5SoloFixture.ProfileSlot, Path.Combine(Path.GetDirectoryName(f.Primary), "slot4.save"), f.Key, f.Owner);
                        Check(M5SoloFixture.Slot, 3, f.Primary, Path.Combine(Path.GetDirectoryName(f.Key), "coop_identity.3.key"), f.Owner);
                    }
                    File.WriteAllBytes(record, new byte[] { 9, 17, 91 });
                    Original(); // no scope can be attributed from arbitrary content
                }
                finally { File.WriteAllBytes(record, original); }
                f.AssertOriginals();
            }));
        Test("HostThisGame T08: persistent Solo import is checked at consent and again before native save, never by the render loop", () =>
        {
            using var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var callers = asm.MainModule.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody &&
                m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == "RequireNoPending" &&
                    call.DeclaringType.FullName == "SailwindCoop.Runtime.HostPreviewSoloImport"))
                .Select(m => m.DeclaringType.FullName + ":" + m.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            Assert(callers.OrderBy(n => n, StringComparer.Ordinal).SequenceEqual(new[] {
                "SailwindCoop.Runtime.CoopBehaviour/SoloHostRun:CanStart",
                "SailwindCoop.Runtime.CoopBehaviour:CaptureHostThisGameOptions" }),
                "Both explicit actions must check existing imports before Save; no per-frame world scan.");
        });
    }
}
