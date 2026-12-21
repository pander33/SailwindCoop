using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters.Binary;
using System.Text;
using Mono.Cecil;

internal static partial class Program
{
    private static int RunM5SoloImportOnly()
    {
        if (Environment.OSVersion.Platform != PlatformID.Win32NT ||
            new DriveInfo(Path.GetPathRoot(Path.GetTempPath())).DriveFormat != "NTFS")
        {
            Console.WriteLine("SKIP M5 private Solo import: Windows NTFS is required.");
            return 2;
        }
        string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        string root = Path.Combine(temp, "sw-si-" + Guid.NewGuid().ToString("N"));
        Assert(Path.GetDirectoryName(root) == temp, "The synthetic Solo root must remain under the known temporary directory.");
        Directory.CreateDirectory(root);
        try
        {
            WithVanillaSaveTypes((plugin, saveContainer) =>
            {
                M5SoloFixture Fixture(string name) => new M5SoloFixture(plugin, saveContainer, Path.Combine(root, name));
                Test("M5 Solo candidate is a canonical, private checked genesis with an idempotent restart", () =>
                    M5SoloCheckGenesis(Fixture("canonical")));
                Test("M5 Solo staging binds the exact future Embedded destination and neither migrates nor activates a stage", () =>
                    M5SoloBindsEmbeddedDestination(Fixture("bound"), Fixture("legacy")));
                Test("M5 Solo rejects a destination collision before creating or replacing any world data", () =>
                    M5SoloRejectsBoundDestinationCollision(Fixture("target-collision")));
                Test("M5 Solo delivers the exact closed copy once without reopening the game save", () =>
                    M5SoloDeliversFenced(Fixture("delivery")));
                Test("M5 Solo late target collision and lost delivery outcome leave all payloads offline", () =>
                    M5SoloDeliveryHandlesFaults(Fixture("move-race"), Fixture("move-reply")));
                Test("M5 Solo delivery rejects an old stage and an unrelated occupied destination", () =>
                    M5SoloDeliveryRejectsUnsupported(Fixture("old-proof"), Fixture("foreign-target")));
                Test("M5 Solo refuses an unsupported staged file path before reserving any world", () =>
                    M5SoloCheckStagePathBudget(Fixture("path")));
                Test("M5 Solo requires exact held canonical native and identity primaries, no backup or hardlink", () =>
                    M5SoloRequirePrimaries(Fixture("primaries")));
                Test("M5 Solo late approval uncertainty and foreign stage inventory cannot commit a receipt", () =>
                    M5SoloRejectLateChanges(Fixture("revoked"), Fixture("foreign-root"), Fixture("foreign-generation")));
                Test("M5 Solo no-overwrite preserves a competing destination and refuses altered restart input", () =>
                    M5SoloRejectCollisionAndChangedReceipt(Fixture("collision"), Fixture("late-collision"),
                        Fixture("receipt-changed")));
                Test("M5 Solo same-byte linked templates cannot authorize a fresh or restarted stage", () =>
                    M5SoloRejectLinkedTemplate(Fixture("fresh-linked-template"), Fixture("receipt-linked-template")));
                Test("M5 Solo actual origin-bound private import grants only the WAL-backed remainder after restart", () =>
                    M5SoloVerifyClaimAcrossRestart(Fixture("restart")));
            });
            Test("M5 Solo staging has no public menu, startup, writer or reverse save caller", VerifyM5SoloNoRuntimeCaller);
            Console.WriteLine("M5 private Solo import: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class M5SoloFixture
    {
        internal readonly Assembly Plugin;
        internal readonly Type Save;
        internal const int Slot = 3, ProfileSlot = 2;
        internal readonly string Root, Primary, Key, ConfigPath, StageRoot;
        internal readonly Guid Owner;
        internal readonly Dictionary<string, byte[]> Initial;

        internal M5SoloFixture(Assembly plugin, Type save, string root)
        {
            Plugin = plugin; Save = save; Root = root;
            var slotRoot = Path.Combine(root, "vanilla");
            ConfigPath = Path.Combine(root, "config");
            var keyRoot = Path.Combine(ConfigPath, "SailwindCoop");
            StageRoot = Path.Combine(root, "private-staging");
            foreach (string dir in new[] { slotRoot, keyRoot, StageRoot }) Directory.CreateDirectory(dir);
            Primary = Path.Combine(slotRoot, "slot3.save");
            Key = Path.Combine(keyRoot, "coop_identity.2.key");
            Owner = MakeIdentity(Key);
            object source = FormatterServices.GetUninitializedObject(save);
            void Field(string name, object value) => save.GetField(name).SetValue(source, value);
            Field("gameVersion", 1); Field("day", 9); Field("time", 8f); Field("food", 61f); Field("water", 82f);
            Field("playerCurrency", new[] { 20, 2, 0, 0 });
            Field("currencyRates", new[] { 1.25f, 2f, 4f, 5f });
            Field("modData", new Dictionary<string, string> { ["m5.solo.private.fixture"] = "not-for-guests" });
            using (var stream = new FileStream(Primary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                new BinaryFormatter().Serialize(stream, source);
            File.WriteAllBytes(Primary + ".bak", new byte[] { 12, 21, 64 });
            File.WriteAllBytes(Primary + ".bak2", new byte[] { 37, 45, 80 });
            File.WriteAllBytes(Key + ".bak", new byte[] { 11, 99, 101 });
            Initial = new[] { Primary, Primary + ".bak", Primary + ".bak2", Key, Key + ".bak" }
                .ToDictionary(p => p, File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);
        }

        internal Type Core(string leaf) => Plugin.GetType("SailwindCoop.WorldServer." + leaf, true);

        internal Guid MakeIdentity(string path)
        {
            object identity = Core("IdentityCrypto").GetMethod("LoadOrCreateKeyFile").Invoke(null, new object[] { path });
            var key = (byte[])identity.GetType().GetField("PrivateKey").GetValue(identity);
            Array.Clear(key, 0, key.Length);
            return (Guid)identity.GetType().GetField("PlayerId").GetValue(identity);
        }

        internal IDisposable Prepare(Func<bool> current = null, int slot = Slot, int profile = ProfileSlot,
            Guid? recipient = null, string path = null, string stagingRoot = null) =>
            (IDisposable)Plugin.GetType("SailwindCoop.Sync.PreparedSoloWorldImport", true)
                .GetMethod("Prepare", M5SoloStatic).Invoke(null, new object[]
                { Path.GetDirectoryName(Primary), path ?? Primary, slot, ConfigPath, profile, recipient ?? Owner, stagingRoot ?? StageRoot, "Fixture Solo",
                    current ?? (Func<bool>)(() => true) });

        internal IDisposable PrepareForEmbedded(string trustedRoot, Func<bool> current = null) =>
            (IDisposable)Plugin.GetType("SailwindCoop.Sync.PreparedSoloWorldImport", true)
                .GetMethod("PrepareForEmbedded", M5SoloStatic).Invoke(null, new object[]
                { Path.GetDirectoryName(Primary), Primary, Slot, ConfigPath, ProfileSlot, Owner, StageRoot, "Fixture Solo",
                    trustedRoot, current ?? (Func<bool>)(() => true) });

        internal IDisposable PrepareDelivery(string stage, string target, Guid world, string digest, string sourcePathPin,
            Func<bool> current = null) =>
            (IDisposable)Plugin.GetType("SailwindCoop.Sync.PreparedSoloWorldDelivery", true)
                .GetMethod("Prepare", M5SoloStatic).Invoke(null, new object[] { stage, target, world, digest, sourcePathPin, Key,
                    current ?? (Func<bool>)(() => true) });

        internal string Deliver(IDisposable pending, object intent = null) =>
            pending.GetType().GetMethod("Deliver", M5SoloInstance).Invoke(pending, new[] { intent ?? Preview(pending) }).ToString();

        internal object Preview(IDisposable pending) =>
            pending.GetType().GetProperty("Preview", M5SoloInstance).GetValue(pending, null);

        internal string StagedPath(object intent) => (string)intent.GetType().GetField("StageDirectory", M5SoloInstance).GetValue(intent);

        internal string Stage(IDisposable pending, object intent = null) =>
            (string)pending.GetType().GetMethod("Stage", M5SoloInstance).Invoke(pending, new[] { intent ?? Preview(pending) });

        internal object[] Read(string path)
        {
            var args = new object[] { path, null, null, null };
            Assert((bool)Core("CheckpointWriter").GetMethod("TryLoadCurrentValidReadOnly", M5SoloStatic).Invoke(null, args),
                "The existing exact current checkpoint reader must verify the generated world.");
            return args;
        }

        internal void AssertOriginals() =>
            Assert(Initial.All(p => File.ReadAllBytes(p.Key).SequenceEqual(p.Value)) &&
                !File.Exists(Primary + ".coop-write.lock") && !File.Exists(Key + ".coop-write.lock"),
                "Original native slot, both backups, selected identity, and its backup are byte-identical with no new slot lock.");
    }

    private const BindingFlags M5SoloStatic = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private const BindingFlags M5SoloInstance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static object M5SoloField(object obj, string name) => obj.GetType().GetField(name, M5SoloInstance).GetValue(obj);

    private static void M5SoloBindsEmbeddedDestination(M5SoloFixture f, M5SoloFixture legacy)
    {
        const string name = ".world-pack-solo-import";
        string targetRoot = Path.Combine(f.ConfigPath, "SailwindCoop", "embedded-worlds");
        string otherRoot = Path.Combine(f.Root, "another-owner-root");
        Directory.CreateDirectory(targetRoot);
        Directory.CreateDirectory(otherRoot);
        string stage, destination;
        using (var pending = f.PrepareForEmbedded(targetRoot))
        {
            var intent = f.Preview(pending);
            Guid id = (Guid)M5SoloField(intent, "WorldId");
            destination = (string)M5SoloField(intent, "EmbeddedDestination");
            Assert(destination == Path.Combine(targetRoot, id.ToString("N")) &&
                !Directory.EnumerateFileSystemEntries(targetRoot).Any() &&
                !Directory.EnumerateFileSystemEntries(f.StageRoot).Any(),
                "The approved exact destination is the ordinary owner-root UUID, without creating any world during preview.");
            M5SoloAssertWriteDenied(f.Primary);
            M5SoloAssertWriteDenied(f.Key);
            stage = f.Stage(pending, intent);
        }

        string Hash(byte[] bytes) => BitConverter.ToString(M5HashBytes(bytes)).Replace("-", "");
        string PathPin(string path) => Hash(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant()));
        string[] proof = File.ReadAllText(Path.Combine(stage, name), Encoding.ASCII).Split('\n');
        var actual = f.Read(stage);
        var fingerprint = (string)actual[3].GetType().GetMethod("DurableFingerprint", M5SoloInstance).Invoke(actual[3], null);
        Assert(proof.Length == 14 && proof[0] == "SWSO2" && proof[1] == "3" && proof[2] == "2" &&
            proof[3] == f.Owner.ToString("N") && proof[4] == Path.GetFileName(destination) &&
            proof[5] == PathPin(f.Primary) && proof[6] == PathPin(f.Key) && proof[7] == PathPin(stage) &&
            proof[8] == PathPin(targetRoot) && proof[9] == PathPin(destination) &&
            proof[10] == Hash(f.Initial[f.Primary]) && proof[11] == fingerprint.ToUpperInvariant() &&
            proof[12] == Hash(File.ReadAllBytes(Path.Combine(stage, "server.config.json"))) && proof[13] == "",
            "The exact SWSO2 receipt binds source, identity, detached genesis and the independently selected destination without raw paths.");

        var saved = M5SoloSnapshot(stage);
        using (var same = f.PrepareForEmbedded(targetRoot))
            Assert(f.Stage(same) == stage, "A new same-target approval can reverify, not replace, its exact staged receipt.");
        using (var redirected = f.PrepareForEmbedded(otherRoot))
            M5SoloRefuses(() => f.Stage(redirected), "receipt does not match");
        using (var noTarget = f.Prepare())
            M5SoloRefuses(() => f.Stage(noTarget), "receipt does not match");
        Assert(M5SoloSameFiles(stage, saved) && !Directory.EnumerateFileSystemEntries(targetRoot).Any() &&
            !Directory.EnumerateFileSystemEntries(otherRoot).Any(), "Retargeting never edits the verified stage or a destination.");
        M5SoloRefuses(() => { using var writer = (IDisposable)Activator.CreateInstance(f.Core("CheckpointWriter"), stage); },
            "staged offline");
        f.AssertOriginals();

        using (var before = legacy.Prepare()) stage = legacy.Stage(before);
        Assert(File.ReadAllText(Path.Combine(stage, name), Encoding.ASCII).StartsWith("SWSO1\n", StringComparison.Ordinal),
            "An old stage has no evidence of any selected destination.");
        targetRoot = Path.Combine(legacy.ConfigPath, "SailwindCoop", "embedded-worlds");
        Directory.CreateDirectory(targetRoot);
        saved = M5SoloSnapshot(stage);
        using (var attemptedUpgrade = legacy.PrepareForEmbedded(targetRoot))
            M5SoloRefuses(() => legacy.Stage(attemptedUpgrade), "receipt does not match");
        Assert(M5SoloSameFiles(stage, saved) && !Directory.EnumerateFileSystemEntries(targetRoot).Any(),
            "Older stages are not promoted or rewritten as if their creation had selected a destination.");
        legacy.AssertOriginals();
    }

    private static void M5SoloRejectsBoundDestinationCollision(M5SoloFixture f)
    {
        string ownerRoot = Path.Combine(f.ConfigPath, "SailwindCoop", "embedded-worlds");
        Directory.CreateDirectory(ownerRoot);
        M5SoloRefuses(() => { using var relative = f.PrepareForEmbedded("not-a-trusted-worlds-root"); }, "exact local Embedded");
        M5SoloRefuses(() => { using var native = f.PrepareForEmbedded(Path.GetDirectoryName(f.Primary)); }, "separate from");
        using (var pending = f.PrepareForEmbedded(ownerRoot))
        {
            var intent = f.Preview(pending);
            string collision = (string)M5SoloField(intent, "EmbeddedDestination");
            Directory.CreateDirectory(collision);
            byte[] note = { 12, 34, 56 };
            string file = Path.Combine(collision, "unchanged.fixture");
            File.WriteAllBytes(file, note);
            M5SoloRefuses(() => f.Stage(pending, intent), "destination is already occupied");
            Assert(!Directory.EnumerateFileSystemEntries(f.StageRoot).Any() &&
                Directory.GetFileSystemEntries(collision).SequenceEqual(new[] { file }) && File.ReadAllBytes(file).SequenceEqual(note),
                "A competitor after preview is never adopted or modified and the import emits no payload.");
        }
        f.AssertOriginals();
    }

    private sealed class M5SoloDeliveryFixture
    {
        internal readonly string Stage, Root, Destination, Digest, SourcePathPin;
        internal readonly Guid World;

        internal M5SoloDeliveryFixture(string stage, string root, Guid world, string digest, string sourcePathPin)
        {
            Stage = stage; Root = root; World = world; Digest = digest; SourcePathPin = sourcePathPin;
            Destination = Path.Combine(root, world.ToString("N"));
        }
    }

    private static M5SoloDeliveryFixture M5SoloMakeDeliveryStage(M5SoloFixture f, bool oldReceipt = false)
    {
        string root = Path.Combine(f.ConfigPath, "SailwindCoop", "embedded-worlds");
        Directory.CreateDirectory(root);
        using var prepared = oldReceipt ? f.Prepare() : f.PrepareForEmbedded(root);
        var intent = f.Preview(prepared);
        var world = (Guid)M5SoloField(intent, "WorldId");
        return new M5SoloDeliveryFixture(f.Stage(prepared), root, world, (string)M5SoloField(intent, "SourceDigest"),
            (string)M5SoloField(intent, "SourcePathPin"));
    }

    private static void M5SoloRejectHosting(M5SoloFixture f, string root, Guid world)
    {
        string directory = Path.Combine(root, world.ToString("N"));
        M5SoloRefuses(() => f.Core("EmbeddedOwnedWorld").GetMethod("SelectCurrent", M5SoloStatic)
            .Invoke(null, new object[] { root, world, f.Key }), "staged offline");
        M5SoloRefuses(() => f.Core("PlayableWorldStartup").GetMethod("PrepareDedicated", M5SoloStatic)
            .Invoke(null, new object[] { Path.Combine(directory, "server.config.json"), directory, directory, true }), "staged offline");
    }

    private static void M5SoloDeliversFenced(M5SoloFixture f)
    {
        var cut = M5SoloMakeDeliveryStage(f);
        var initial = M5SoloSnapshot(cut.Stage);
        // FileShare.None proves delivery does not reopen the original native
        // input, while the key and exact prepared stage are still required.
        using (new FileStream(f.Primary, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            object stale;
            using (var prior = f.PrepareDelivery(cut.Stage, cut.Root, cut.World, cut.Digest, cut.SourcePathPin)) stale = f.Preview(prior);
            using (var fresh = f.PrepareDelivery(cut.Stage, cut.Root, cut.World, cut.Digest, cut.SourcePathPin))
                M5SoloRefuses(() => f.Deliver(fresh, stale), "exact staged Solo delivery preview");
            Assert(!Directory.EnumerateFileSystemEntries(cut.Root).Any(), "Preview and refusal leave the selected root empty.");
            using (var copy = f.PrepareDelivery(cut.Stage, cut.Root, cut.World, cut.Digest, cut.SourcePathPin))
                Assert(f.Deliver(copy) == "Delivered", "The actual first operation moves one verified fenced image.");
            M5SoloRejectHosting(f, cut.Root, cut.World);
            var delivered = M5SoloSnapshot(cut.Destination);
            Assert(delivered.Count == initial.Count && initial.All(p => delivered.TryGetValue(
                Path.Combine(cut.Destination, p.Key.Substring(cut.Stage.Length + 1)), out string hash) && hash == p.Value),
                "The full closed staged inventory, not merely the checkpoint, is identical at the exact destination.");
            using (var reopened = f.PrepareDelivery(cut.Stage, cut.Root, cut.World, cut.Digest, cut.SourcePathPin))
                Assert(f.Deliver(reopened) == "AlreadyDelivered", "A later exact stopped verification is a read-only outcome.");
            Assert(M5SoloSameFiles(cut.Destination, delivered) && M5SoloSameFiles(cut.Stage, initial) &&
                Directory.GetFileSystemEntries(cut.Root).SequenceEqual(new[] { cut.Destination }),
                "Replay writes neither world and creates no another mirror or durable reservation.");
        }
        f.AssertOriginals();
    }

    private static void M5SoloDeliveryHandlesFaults(M5SoloFixture collision, M5SoloFixture lost)
    {
        var cut = M5SoloMakeDeliveryStage(collision);
        var stage = M5SoloSnapshot(cut.Stage);
        var note = new byte[] { 8, 21, 34 };
        string competitor = Path.Combine(cut.Destination, "competitor.fixture");
        bool Race()
        {
            if (!Directory.Exists(cut.Destination) && Directory.EnumerateDirectories(cut.Root, ".world-pack-stage-*").Any())
            {
                Directory.CreateDirectory(cut.Destination);
                File.WriteAllBytes(competitor, note);
            }
            return true;
        }
        using (var copy = collision.PrepareDelivery(cut.Stage, cut.Root, cut.World, cut.Digest, cut.SourcePathPin, Race))
            M5SoloRefuses(() => collision.Deliver(copy), "no-overwrite World Pack transition");
        Assert(File.ReadAllBytes(competitor).SequenceEqual(note) && Directory.GetFileSystemEntries(cut.Destination).Length == 1 &&
            M5SoloSameFiles(cut.Stage, stage) && File.Exists(Path.Combine(
                Directory.EnumerateDirectories(cut.Root, ".world-pack-stage-*").Single(), ".world-pack-staged")),
            "A late collision never replaces the final name or clears the mirror's physical fence.");
        collision.AssertOriginals();

        cut = M5SoloMakeDeliveryStage(lost);
        stage = M5SoloSnapshot(cut.Stage);
        using (var interrupted = lost.PrepareDelivery(cut.Stage, cut.Root, cut.World, cut.Digest, cut.SourcePathPin,
            () => !Directory.Exists(cut.Destination)))
            M5SoloRefuses(() => lost.Deliver(interrupted), "could not be verified as the exact fenced Solo delivery");
        Assert(Directory.Exists(cut.Destination), "The deterministic fault is after the actual rename, not before copying.");
        M5SoloRejectHosting(lost, cut.Root, cut.World);
        var delivered = M5SoloSnapshot(cut.Destination);
        using (var recovery = lost.PrepareDelivery(cut.Stage, cut.Root, cut.World, cut.Digest, cut.SourcePathPin))
            Assert(lost.Deliver(recovery) == "AlreadyDelivered", "Restart can reconcile, without republishing, the exact fenced outcome.");
        Assert(M5SoloSameFiles(cut.Destination, delivered) && M5SoloSameFiles(cut.Stage, stage),
            "No proof or fence changed during the recovery.");
        lost.AssertOriginals();
    }

    private static void M5SoloDeliveryRejectsUnsupported(M5SoloFixture legacy, M5SoloFixture foreign)
    {
        var cut = M5SoloMakeDeliveryStage(legacy, oldReceipt: true);
        var stage = M5SoloSnapshot(cut.Stage);
        M5SoloRefuses(() => { using var denied = legacy.PrepareDelivery(cut.Stage, cut.Root, cut.World, cut.Digest, cut.SourcePathPin); },
            "not bound to this exact slot");
        Assert(M5SoloSameFiles(cut.Stage, stage) && !Directory.EnumerateFileSystemEntries(cut.Root).Any(),
            "Delivery cannot elevate SWSO1 into acceptance of any canonical root.");
        legacy.AssertOriginals();

        cut = M5SoloMakeDeliveryStage(foreign);
        string other = Path.Combine(foreign.Root, "other-embedded");
        Directory.CreateDirectory(other);
        M5SoloRefuses(() => { using var denied = foreign.PrepareDelivery(cut.Stage, other, cut.World, cut.Digest, cut.SourcePathPin); },
            "not bound to this exact slot");
        string receipt = Path.Combine(cut.Stage, ".world-pack-solo-import");
        byte[] approved = File.ReadAllBytes(receipt);
        void ChangeReceiptField(int field, string replacement)
        {
            string[] parts = Encoding.ASCII.GetString(approved).Split('\n');
            parts[field] = replacement;
            File.WriteAllText(receipt, string.Join("\n", parts), Encoding.ASCII);
            var modified = M5SoloSnapshot(cut.Stage);
            M5SoloRefuses(() =>
            {
                using var denied = foreign.PrepareDelivery(cut.Stage, cut.Root, cut.World, cut.Digest, cut.SourcePathPin);
            }, "not bound to this exact slot");
            Assert(M5SoloSameFiles(cut.Stage, modified) && !Directory.EnumerateFileSystemEntries(cut.Root).Any(),
                "Refusing a fixture's altered source stamp makes no destination and does not restore its receipt.");
        }
        ChangeReceiptField(1, "2"); // Another valid native slot, not the one defining this world UUID.
        ChangeReceiptField(5, (cut.SourcePathPin[0] == '0' ? "1" : "0") + cut.SourcePathPin.Substring(1));
        File.WriteAllBytes(receipt, approved);
        Directory.CreateDirectory(cut.Destination);
        File.WriteAllText(Path.Combine(cut.Destination, "foreign.fixture"), "do not replace");
        var occupied = M5SoloSnapshot(cut.Destination);
        using (var pending = foreign.PrepareDelivery(cut.Stage, cut.Root, cut.World, cut.Digest, cut.SourcePathPin))
            M5SoloRefuses(() => foreign.Deliver(pending), "could not be verified as the exact fenced Solo delivery");
        Assert(M5SoloSameFiles(cut.Destination, occupied) &&
            Directory.GetFileSystemEntries(cut.Root).SequenceEqual(new[] { cut.Destination }) &&
            !Directory.EnumerateFileSystemEntries(other).Any(),
            "An occupied unrelated target is not a successful retry and is never adopted or modified.");
        foreign.AssertOriginals();
    }

    private static void M5SoloCheckStagePathBudget(M5SoloFixture f)
    {
        const string stageLeaf = ".world-pack-stage-" + "00000000000000000000000000000000";
        const string tempReceipt = ".world-pack-solo-import.00000000000000000000000000000000.tmp";
        const string deepestPossibleSidecar = @"generations\000001\sidecars\item_cargo_storage_calendar_v1.bin";

        string ParentFor(string tail, int length)
        {
            int pad = length - f.StageRoot.Length - stageLeaf.Length - tail.Length - 3;
            Assert(pad > 0 && pad < 100, "Run this budget fixture from a short local Windows temp parent.");
            string parent = Path.Combine(f.StageRoot, new string('p', pad));
            Directory.CreateDirectory(parent);
            Assert(Path.Combine(parent, stageLeaf, tail).Length == length,
                "The disposable fixture must hit the exact intended legacy path boundary.");
            return parent;
        }

        // The literal receipt and this fixture's actual checkpoint entries
        // fit, but its AtomicSaveFile receipt staging sibling does not.
        string longRoot = ParentFor(tempReceipt, 261);
        Assert(Path.Combine(longRoot, stageLeaf, ".world-pack-solo-import").Length < 260,
            "The original receipt filename fits; the temporary suffix does not.");
        M5SoloRefuses(() => { using var denied = f.Prepare(stagingRoot: longRoot); }, "closer to the drive root");
        Assert(!Directory.EnumerateFileSystemEntries(longRoot).Any(), "Overlong preparation must not create even a fenced directory.");

        string longSidecar = ParentFor(deepestPossibleSidecar, 260);
        Assert(Path.Combine(longSidecar, stageLeaf, tempReceipt).Length < 260,
            "The temporary receipt fits again, but a checkpoint materialization would not.");
        M5SoloRefuses(() => { using var denied = f.Prepare(stagingRoot: longSidecar); }, "closer to the drive root");
        Assert(!Directory.EnumerateFileSystemEntries(longSidecar).Any(), "Overlong sidecar budget must not create world data.");

        string accepted = ParentFor(deepestPossibleSidecar, 259);
        string staged;
        using (var pending = f.Prepare(stagingRoot: accepted))
            staged = f.Stage(pending);
        Assert(File.Exists(Path.Combine(staged, ".world-pack-solo-import")) &&
            Directory.GetFileSystemEntries(accepted).SequenceEqual(new[] { staged }),
            "The maximum supported full filename budget still permits a confirmed private stage.");
        using (var replay = f.Prepare(stagingRoot: accepted))
            Assert(f.Stage(replay) == staged, "The near-boundary preview is idempotent on a fresh stopped reopen.");
        Assert(!Directory.EnumerateFileSystemEntries(longRoot).Any(), "Another valid stage must not modify the refused root.");
        f.AssertOriginals();
    }

    private static void M5SoloCheckGenesis(M5SoloFixture f)
    {
        string stage;
        using (var pending = f.Prepare())
        {
            var intent = f.Preview(pending);
            Assert(Directory.GetFileSystemEntries(f.StageRoot).Length == 0, "A preview cannot create storage.");
            M5SoloAssertWriteDenied(f.Primary);
            M5SoloAssertWriteDenied(f.Key);
            stage = f.Stage(pending, intent);
        }
        var actual = f.Read(stage);
        var db = actual[1]; var manifest = actual[3];
        Assert((long)M5SoloField(manifest, "Generation") == 1 && (ulong)M5SoloField(manifest, "LastOperationId") == 0 &&
            (ulong)M5SoloField(db, "WorldEpoch") == 1 && ((IDictionary)M5SoloField(db, "Players")).Count == 0 &&
            !Directory.Exists(Path.Combine(stage, "operations")), "New canonical genesis has no preseeded player and no WAL.");
        var cfg = f.Core("ServerConfig").GetMethod("FromJson").Invoke(null,
            new object[] { File.ReadAllText(Path.Combine(stage, "server.config.json")) });
        Assert((Guid)M5SoloField(cfg, "ImportOwnerPlayerId") == f.Owner && ((IList)M5SoloField(cfg, "AdminIds")).Count == 0 &&
            ((IList)M5SoloField(cfg, "WhitelistIds")).Count == 0, "Recipient is neither an admin nor a staged access grant.");
        var stored = f.Core("VanillaOwnerImport").GetMethod("ReadPendingPrivateRecipientForTransfer", M5SoloStatic);
        Assert((Guid)stored.Invoke(null, new[] { db }) == f.Owner, "The canonical private sidecar is bound to the exact recipient.");

        using (var stream = File.OpenRead(Path.Combine(stage, "template.save")))
        {
            object neutral = new BinaryFormatter().Deserialize(stream);
            Assert(f.Save.IsInstanceOfType(neutral) && ((int[])M5SoloField(neutral, "playerCurrency")).All(c => c == 0) &&
                !((IDictionary)M5SoloField(neutral, "modData")).Contains("m5.solo.private.fixture") &&
                (float)M5SoloField(neutral, "food") == 100f, "The guest template is native and strips private source data.");
        }
        var before = M5SoloSnapshot(stage);
        using (var fresh = f.Prepare())
            Assert(f.Stage(fresh) == stage, "Same exact source/recipient after a fresh attempt returns the original staged world.");
        Assert(M5SoloSameFiles(stage, before) && Directory.GetDirectories(f.StageRoot).Length == 1,
            "Restart cannot create a second stage or rewrite the selected one.");
        M5SoloRefuses(() => { using var writer = (IDisposable)Activator.CreateInstance(f.Core("CheckpointWriter"), stage); },
            "staged offline");
        string renamedReceiptOnly = Path.Combine(f.Root, "synthetic-receipt-only");
        Directory.CreateDirectory(renamedReceiptOnly);
        File.Copy(Path.Combine(stage, ".world-pack-solo-import"), Path.Combine(renamedReceiptOnly, ".world-pack-solo-import"));
        M5SoloRefuses(() => { using var writer = (IDisposable)Activator.CreateInstance(f.Core("CheckpointWriter"), renamedReceiptOnly); },
            "staged offline");
        Assert(Directory.GetFileSystemEntries(renamedReceiptOnly).Length == 1, "The receipt barrier alone is not a blank New writer.");
        f.AssertOriginals();
    }

    private static void M5SoloAssertWriteDenied(string path)
    {
        bool refused = false;
        try { using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); }
        catch (IOException) { refused = true; }
        Assert(refused, "A cooperating writer cannot change either primary during the confirmed attempt.");
    }

    private static void M5SoloRequirePrimaries(M5SoloFixture f)
    {
        M5SoloRefuses(() => { using var wrong = f.Prepare(path: f.Primary + ".bak"); }, "exact vanilla Solo slot primary");
        var otherRoot = Path.Combine(f.Root, "unrelated-native-copy");
        Directory.CreateDirectory(otherRoot);
        string sameLeaf = Path.Combine(otherRoot, "slot3.save");
        File.Copy(f.Primary, sameLeaf);
        M5SoloRefuses(() => { using var wrong = f.Prepare(path: sameLeaf); }, "in the trusted current directory");
        M5SoloRefuses(() => { using var wrong = f.Prepare(path: "slot3.save"); }, "in the trusted current directory");
        Assert(File.ReadAllBytes(sameLeaf).SequenceEqual(f.Initial[f.Primary]),
            "Even an identical canonical save filename must belong to the independently selected trusted directory.");
        M5SoloRefuses(() => { using var wrong = f.Prepare(slot: 6); }, "current local Solo slot");
        var wrongKey = Path.Combine(Path.GetDirectoryName(f.Key), "coop_identity.4.key");
        Guid different = f.MakeIdentity(wrongKey);
        M5SoloRefuses(() => { using var wrong = f.Prepare(profile: 4); }, "confirmed recipient");
        M5SoloRefuses(() => { using var wrong = f.Prepare(recipient: different); }, "confirmed recipient");

        string absent = Path.Combine(Path.GetDirectoryName(f.Key), "coop_identity.5.key");
        File.Copy(f.Key, absent + ".bak");
        M5SoloRefuses(() => { using var wrong = f.Prepare(profile: 5); }, "primary must be an existing");
        Assert(!File.Exists(absent), "An otherwise valid key backup is never read, restored or replaced.");

        foreach (string path in new[] { f.Primary, f.Key })
        {
            string alias = path + ".fixture-hardlink";
            Assert(TryCreateQaGuestScratchHardLink(alias, path, IntPtr.Zero), "Could not create a controlled fixture hardlink.");
            M5SoloRefuses(() => { using var wrong = f.Prepare(); }, "exact regular, unlinked local file");
            File.Delete(alias);
        }

        string overlay = f.Plugin.GetType("SailwindCoop.Sync.AtomicSaveFile", true)
            .GetMethod("VanillaCargoCheckpointPath", M5SoloStatic)
            .Invoke(null, new object[] { f.Primary, M5HashBytes(f.Initial[f.Primary]) }) as string;
        File.WriteAllBytes(overlay, new byte[] { 42 });
        M5SoloRefuses(() => { using var wrong = f.Prepare(); }, "active cargo overlay");
        Assert(Directory.GetFileSystemEntries(f.StageRoot).Length == 0 &&
            File.ReadAllBytes(overlay).SequenceEqual(new byte[] { 42 }), "Refusal never creates a world or opens a cargo overlay.");
        f.AssertOriginals();
    }

    private static void M5SoloRejectLateChanges(M5SoloFixture revoked, M5SoloFixture foreignRoot, M5SoloFixture foreignGeneration)
    {
        foreach (var f in new[] { revoked, foreignRoot, foreignGeneration })
        {
            string stage = null, injected = null;
            bool fired = false;
            bool AllowUntilReady()
            {
                if (stage == null || !File.Exists(Path.Combine(stage, "current.manifest"))) return true;
                if (fired) return f != revoked;
                fired = true;
                if (f == revoked) return false;
                injected = f == foreignRoot ? Path.Combine(stage, "unrelated-fixture.txt") :
                    Path.Combine(stage, "generations", "unknown-generation.txt");
                File.WriteAllText(injected, "unrelated data stays untouched");
                return true;
            }
            using (var pending = f.Prepare(AllowUntilReady))
            {
                stage = f.StagedPath(f.Preview(pending));
                M5SoloRefuses(() => f.Stage(pending), f == revoked ? "slot or owner changed" :
                    f == foreignRoot ? "unexpected root entry" : "another generation");
            }
            Assert(fired && File.Exists(Path.Combine(stage, ".world-pack-staged")) &&
                !File.Exists(Path.Combine(stage, ".world-pack-solo-import")),
                "No late refusal clears the fence or writes a completed receipt.");
            if (injected != null)
                Assert(File.ReadAllText(injected) == "unrelated data stays untouched", "Must preserve entries it did not create.");
            var interrupted = M5SoloSnapshot(stage);
            using (var retry = f.Prepare())
                M5SoloRefuses(() => f.Stage(retry), f == revoked ? "was not confirmed" :
                    f == foreignRoot ? "unexpected root entry" : "another generation");
            Assert(M5SoloSameFiles(stage, interrupted) && Directory.GetDirectories(f.StageRoot).Length == 1,
                "Reopening an unconfirmed or changed stage never writes a new copy or retries the authoring mutation.");
            f.AssertOriginals();
        }
    }

    private static void M5SoloRejectCollisionAndChangedReceipt(M5SoloFixture collision, M5SoloFixture late,
        M5SoloFixture changed)
    {
        object stale;
        using (var old = collision.Prepare()) stale = collision.Preview(old);
        using (var other = collision.Prepare())
            M5SoloRefuses(() => collision.Stage(other, stale), "exact Solo import preview");
        using (var fresh = collision.Prepare())
        {
            var output = collision.StagedPath(collision.Preview(fresh));
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, "unrelated.txt"), "occupied");
            M5SoloRefuses(() => collision.Stage(fresh), "world lock");
            Assert(Directory.GetFileSystemEntries(output).Length == 1 &&
                File.ReadAllText(Path.Combine(output, "unrelated.txt")) == "occupied", "Never replace an occupied stage.");
        }

        string lateOutput = null;
        int approvals = 0;
        using (var nearly = late.Prepare(() =>
        {
            if (lateOutput != null && ++approvals == 2)
            {
                // Both the preview and earlier absence check passed. A
                // competing creator wins the exact directory before mkdir.
                Directory.CreateDirectory(lateOutput); // deliberately empty: it still belongs to somebody else.
            }
            return true;
        }))
        {
            lateOutput = late.StagedPath(late.Preview(nearly));
            M5SoloRefuses(() => late.Stage(nearly), "could not be reserved");
        }
        Assert(approvals == 2 && Directory.GetFileSystemEntries(lateOutput).Length == 0 &&
            Directory.GetDirectories(late.StageRoot).Length == 1,
            "The exclusive directory claim refuses even an empty late collision without writing any staged data.");
        M5SoloRefuses(() =>
        {
            using var refused = (IDisposable)Activator.CreateInstance(late.Core("CheckpointWriter"), lateOutput);
        }, "staged offline");
        Assert(Directory.GetFileSystemEntries(lateOutput).Length == 0,
            "The reserved name alone prevents even a partial or empty stage from becoming playable.");

        string stage;
        using (var good = changed.Prepare()) stage = changed.Stage(good);
        File.AppendAllText(Path.Combine(stage, "server.config.json"), " ");
        var before = M5SoloSnapshot(stage);
        using (var next = changed.Prepare())
            M5SoloRefuses(() => changed.Stage(next), "receipt does not match");
        Assert(M5SoloSameFiles(stage, before) && Directory.GetDirectories(changed.StageRoot).Length == 1,
            "Expected idempotent proof cannot be rebuilt from a changed checkpoint or configuration.");
        collision.AssertOriginals();
        late.AssertOriginals();
        changed.AssertOriginals();
    }

    private static void M5SoloRejectLinkedTemplate(M5SoloFixture fresh, M5SoloFixture resumed)
    {
        foreach (var f in new[] { fresh, resumed })
        {
            string stage = null;
            bool injected = false;
            void SubstituteTemplate()
            {
                string template = Path.Combine(stage, "template.save");
                string external = Path.Combine(f.Root, "synthetic-other-template.save");
                File.Move(template, external);
                Assert(TryCreateQaGuestScratchHardLink(template, external, IntPtr.Zero), "Could not create the synthetic template alias.");
                Assert(File.ReadAllBytes(template).SequenceEqual(File.ReadAllBytes(external)),
                    "Ordinary template bytes and hash are identical across the alias.");
                injected = true;
            }

            if (f == fresh)
            {
                using var pending = f.Prepare(() =>
                {
                    if (stage != null && !injected && File.Exists(Path.Combine(stage, "current.manifest")))
                        SubstituteTemplate();
                    return true;
                });
                stage = f.StagedPath(f.Preview(pending));
                M5SoloRefuses(() => f.Stage(pending), "exact regular, unlinked local file");
                Assert(!File.Exists(Path.Combine(stage, ".world-pack-solo-import")),
                    "Fresh stage alias cannot publish a durable receipt.");
            }
            else
            {
                using (var pending = f.Prepare()) stage = f.Stage(pending);
                SubstituteTemplate();
                var changed = M5SoloSnapshot(stage);
                using (var retry = f.Prepare())
                    M5SoloRefuses(() => f.Stage(retry), "exact regular, unlinked local file");
                Assert(M5SoloSameFiles(stage, changed), "Reopening an aliased template does not recopy or repair the stage.");
            }

            Assert(injected && File.Exists(Path.Combine(stage, ".world-pack-staged")),
                "Both rejected stages stay offline, including the prior receipt case.");
            f.AssertOriginals();
        }
    }

    private static void M5SoloVerifyClaimAcrossRestart(M5SoloFixture f)
    {
        string stage;
        using (var prepared = f.Prepare()) stage = f.Stage(prepared);
        var before = M5SoloSnapshot(stage);
        var verified = f.Read(stage);
        var db = verified[1]; var savedReceipts = verified[2];
        // Test the production reducer and WAL in a separate disposable writer
        // seeded from the canonical imported genesis. The staged world is
        // never unfenced, opened for hosting, or passed to a native game.
        string replayWorld = Path.Combine(f.Root, "separate-reducer-fixture");
        Guid guest = Guid.NewGuid();
        var pendingState = f.Core("VanillaOwnerImport").GetMethod("HasPending", M5SoloStatic);
        var wallet = f.Core("PlayerRecord").GetField("Currencies");
        int[] Money(object state, Guid who) =>
            (int[])wallet.GetValue(((IDictionary)M5SoloField(state, "Players"))[who]);
        object AddPlayer(Guid playerId)
        {
            var player = db.GetType().GetMethod("GetOrCreatePlayerWithOptions")
               .Invoke(db, new object[] { playerId, "Fixture", "", false, true, Guid.Empty });
            player.GetType().GetField("HasCompletedInitialSpawn").SetValue(player, true);
            return player;
        }
        object recipient = AddPlayer(f.Owner);
        AddPlayer(guest);
        ((int[])wallet.GetValue(recipient))[0] = int.MaxValue - 7;
        using (var writer = NewWriter())
        {
            writer.GetType().GetMethod("CreateFreshDurableCommandLayout", M5SoloInstance)
                .Invoke(writer, new[] { db.GetType().GetProperty("RequiredDurableFeatures",
                    M5SoloInstance).GetValue(db, null) });
            writer.GetType().GetMethod("EnsureTemplate").Invoke(writer, new object[]
                { File.ReadAllBytes(Path.Combine(stage, "template.save")), false });
            Save(writer, db, savedReceipts);
            WithJournal(db, 0, (engine, lastOp) =>
            {
                Assert(!Claim(engine, guest) && Claim(engine, f.Owner) &&
                    Money(db, f.Owner)[0] == int.MaxValue && Money(db, guest)[0] == 0 && Pending(db),
                    "A different avatar cannot claim; the exact owner takes 7 and keeps the remaining 13.");
            });
        }
        using (var writer = NewWriter())
        {
            var state = f.Read(replayWorld);
            var recovered = state[1];
            WithJournal(recovered, (ulong)M5SoloField(state[3], "LastOperationId"), (engine, lastOp) =>
            {
                Assert(lastOp > 0 && Money(recovered, f.Owner)[0] == int.MaxValue && Pending(recovered) &&
                    !Claim(engine, f.Owner) && !Claim(engine, guest), "A restart replays the first claim and no effect is duplicated.");
                // Model ordinary resource use with a new durable checkpoint.
                Money(recovered, f.Owner)[0] = 50;
                Save(writer, recovered, state[2]);
            });
        }
        using (NewWriter())
        {
            var state = f.Read(replayWorld);
            var recovered = state[1];
            WithJournal(recovered, (ulong)M5SoloField(state[3], "LastOperationId"), (engine, lastOp) =>
            {
                Assert(Claim(engine, f.Owner) && Money(recovered, f.Owner)[0] == 63 && Money(recovered, guest)[0] == 0 &&
                    !Pending(recovered) && !Claim(engine, f.Owner), "The leftover is exactly 13, not the original 20.");
            });
        }
        using (NewWriter())
        {
            var state = f.Read(replayWorld);
            var recovered = state[1];
            WithJournal(recovered, (ulong)M5SoloField(state[3], "LastOperationId"), (engine, lastOp) =>
                Assert(Money(recovered, f.Owner)[0] == 63 && !Pending(recovered) && !Claim(engine, f.Owner),
                    "The final WAL-only remainder survives another restart once."));
        }
        Assert(M5SoloSameFiles(stage, before), "The authored stage stays fenced and byte-identical throughout reducer tests.");
        f.AssertOriginals();

        IDisposable NewWriter()
        {
            var writer = (IDisposable)Activator.CreateInstance(f.Core("CheckpointWriter"), replayWorld);
            try { writer.GetType().GetMethod("AcquireWorldLock").Invoke(writer, null); return writer; }
            catch { writer.Dispose(); throw; }
        }
        void Save(IDisposable writer, object state, object receipts) =>
            writer.GetType().GetMethod("WriteCheckpoint").Invoke(writer, new[] { state, receipts });
        bool Pending(object state) => (bool)pendingState.Invoke(null, new[] { state });
        bool Claim(object engine, Guid who) =>
            (bool)engine.GetType().GetMethod("TryCompletePendingVanillaOwnerImport", M5SoloInstance)
                .Invoke(engine, new object[] { who, 1000L });
        void WithJournal(object state, ulong watermark, Action<object, ulong> verify)
        {
            var journalType = f.Core("WalJournal");
            using var journal = (IDisposable)Activator.CreateInstance(journalType, replayWorld, 16384);
            var scan = new object[] { watermark, null };
            journalType.GetMethod("OpenAndScan").Invoke(journal, scan);
            object receipts = Activator.CreateInstance(f.Core("ReceiptCache"), 1024, 24);
            object engine = Activator.CreateInstance(f.Core("EconomyEngine"), state, journal, receipts, false);
            var replay = engine.GetType().GetMethod("ApplyWalReplay");
            foreach (object record in (IEnumerable)scan[1]) replay.Invoke(engine, new[] { record });
            verify(engine, (ulong)journalType.GetProperty("LastOperationId").GetValue(journal, null));
        }
    }

    private static byte[] M5HashBytes(byte[] data)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        return sha.ComputeHash(data);
    }

    private static Dictionary<string, string> M5SoloSnapshot(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .ToDictionary(p => p, p => Convert.ToBase64String(M5HashBytes(File.ReadAllBytes(p))), StringComparer.OrdinalIgnoreCase);

    private static bool M5SoloSameFiles(string path, Dictionary<string, string> before)
    {
        var actual = M5SoloSnapshot(path);
        return actual.Count == before.Count && before.All(p => actual.TryGetValue(p.Key, out string hash) && hash == p.Value);
    }

    private static void M5SoloRefuses(Action attempt, string reason)
    {
        string message = null;
        try { attempt(); }
        catch (TargetInvocationException ex) { message = ex.InnerException?.Message; }
        Assert(message != null && message.IndexOf(reason, StringComparison.OrdinalIgnoreCase) >= 0,
            "Expected Solo import refusal (" + reason + "), got " + message);
    }

    private static void VerifyM5SoloNoRuntimeCaller()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var methods = plugin.MainModule.Types.SelectMany(t => t.Methods).Where(m => m.HasBody).ToArray();
        var prepared = plugin.MainModule.GetType("SailwindCoop.Sync.PreparedSoloWorldImport");
        var delivery = plugin.MainModule.GetType("SailwindCoop.Sync.PreparedSoloWorldDelivery");
        bool Calls(MethodDefinition m, Func<MethodReference, bool> predicate) =>
            m.Body.Instructions.Any(i => i.Operand is MethodReference call && predicate(call));
        Assert(prepared != null && !prepared.IsPublic && delivery != null && !delivery.IsPublic &&
            !methods.Any(m => Calls(m, c =>
                (c.DeclaringType.FullName == prepared.FullName &&
                    (c.Name == "Stage" || c.Name == "Prepare" || c.Name == "PrepareForEmbedded")) ||
                (c.DeclaringType.FullName == delivery.FullName && (c.Name == "Prepare" || c.Name == "Deliver")))),
            "No ordinary session, direct writer, menu or reverse operation invokes private Solo staging.");
    }
}
