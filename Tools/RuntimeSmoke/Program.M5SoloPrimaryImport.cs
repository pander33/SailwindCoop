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
                Test("M5 HostPreview copies only after each explicit action, recovers on reopening and selects ordinary Continue", () =>
                    M5HostPreviewSoloCopy(Fixture("ui")));
                Test("M5 HostPreview resumes a selected private copy after its native save has changed or disappeared", () =>
                    M5HostPreviewResumeChangedNative(Fixture("ui-resume")));
                Test("M5 HostPreview offers an empty co-op profile without creating a key or importing until separately confirmed", () =>
                    M5HostPreviewFirstProfile(Fixture("ui-first")));
                Test("M5 HostPreview refuses changed source, revoked selection and nonliteral slot before creating directories", () =>
                    M5HostPreviewSoloReject(Fixture("ui-refuse")));
                Test("M5 Solo candidate is a canonical, private checked genesis with an idempotent restart", () =>
                    M5SoloCheckGenesis(Fixture("canonical")));
                Test("M5 Solo staging binds the exact future Embedded destination and neither migrates nor activates a stage", () =>
                    M5SoloBindsEmbeddedDestination(Fixture("bound"), Fixture("legacy")));
                Test("M5 Solo rejects a destination collision before creating or replacing any world data", () =>
                    M5SoloRejectsBoundDestinationCollision(Fixture("target-collision")));
                Test("M5 Solo delivers the exact closed copy once without reopening the game save", () =>
                    M5SoloDeliversFenced(Fixture("delivery")));
                Test("M5 Solo delivery respects the Owned browser limit and can resume after freeing a slot", () =>
                    M5SoloFullBrowser(Fixture("full")));
                Test("M5 Solo late target collision and lost delivery outcome leave all payloads offline", () =>
                    M5SoloDeliveryHandlesFaults(Fixture("move-race"), Fixture("move-reply")));
                Test("M5 Solo delivery rejects an old stage and an unrelated occupied destination", () =>
                    M5SoloDeliveryRejectsUnsupported(Fixture("old-proof"), Fixture("foreign-target")));
                Test("M5 Solo activation opens and saves only through the exact ordinary owner Continue", () =>
                    M5SoloActivationOwnsOrdinaryContinue(Fixture("activated")));
                Test("M5 transfers an activated Solo successor to ordinary Dedicated without the native save or local identity on the destination", () =>
                    M5SoloTransfersActivatedWorld(Fixture("xfer")));
                Test("M5 Solo activation result reconciles after the final rename but partial evidence cannot start", () =>
                    M5SoloActivationRecoversAndRejectsMarkerLoss(Fixture("ar")));
                Test("M5 Solo activation enforces exact primary key, gen-1 config edit recovery, gen-2+ recipient, publish recheck and offline boundaries", () =>
                    M5SoloActivationHardeningChecks(Fixture("act-h")));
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
            Test("M5 Solo staging is only reached from the confirmed From Solo page, never at startup", VerifyM5SoloNoRuntimeCaller);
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
            .Invoke(null, new object[] { Path.Combine(directory, "server.config.json"), directory, directory, true, null }), "staged offline");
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

    private static void M5SoloFullBrowser(M5SoloFixture f)
    {
        var cut = M5SoloMakeDeliveryStage(f);
        var original = M5SoloSnapshot(cut.Stage);
        string last = null;
        for (int i = 0; i < 256; ++i)
            Directory.CreateDirectory(last = Path.Combine(cut.Root, Guid.NewGuid().ToString("N")));
        using (var full = f.PrepareDelivery(cut.Stage, cut.Root, cut.World, cut.Digest, cut.SourcePathPin))
            M5SoloRefuses(() => f.Deliver(full), "world list is full");
        Assert(!Directory.Exists(cut.Destination) && Directory.GetFileSystemEntries(cut.Root).Length == 256 &&
            M5SoloSameFiles(cut.Stage, original), "A full browser leaves no mirror or destination and preserves recovery.");
        Directory.Delete(last);
        using (new FileStream(Path.Combine(cut.Root, ".owned-delivery-capacity.lease"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose))
        using (var busy = f.PrepareDelivery(cut.Stage, cut.Root, cut.World, cut.Digest, cut.SourcePathPin))
            M5SoloRefuses(() => f.Deliver(busy), "Another delivery has reserved");
        Assert(!Directory.Exists(cut.Destination), "Two distinct deliveries cannot take the last place.");
        var newOwned = f.Core("EmbeddedOwnedWorld").GetMethod("SelectNew", M5SoloStatic).Invoke(null, new object[] { cut.Root, f.Key });
        var newSelection = f.Core("PlayableWorldSelection").GetMethod("ForOwnedWorld", M5SoloStatic).Invoke(null, new[] { newOwned });
        var newDirectory = (string)newOwned.GetType().GetProperty("WorldDirectory", M5SoloInstance).GetValue(newOwned, null);
        var newLaunch = f.Core("PlayableWorldStartup").GetMethod("PrepareEmbedded", M5SoloStatic).Invoke(null, new[] { newDirectory, newSelection });
        bool interposed = false;
        bool TryNewWhileCopying()
        {
            if (!interposed && Directory.EnumerateDirectories(cut.Root, ".world-pack-stage-*").Any())
            {
                interposed = true;
                using (new FileStream(Path.Combine(cut.Root, ".owned-delivery-capacity.lease"), FileMode.CreateNew,
                    FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose)) { }
                M5SoloRefuses(() => { using var blocked = M5SoloOpenOrdinaryOwner(f, newLaunch); }, "world list is full");
            }
            return true;
        }
        using (var retry = f.PrepareDelivery(cut.Stage, cut.Root, cut.World, cut.Digest, cut.SourcePathPin, TryNewWhileCopying))
            Assert(f.Deliver(retry) == "Delivered", "The elected Solo delivery publishes at capacity.");
        Assert(interposed && !Directory.Exists(newDirectory) && Directory.GetFileSystemEntries(cut.Root).Length == 256,
            "An ordinary prepared New cannot consume the slot reserved for Solo or leave scratch.");
        using (var check = f.PrepareDelivery(cut.Stage, cut.Root, cut.World, cut.Digest, cut.SourcePathPin))
            Assert(f.Deliver(check) == "AlreadyDelivered", "An existing destination requires no extra slot.");
        // The same game runtime also publishes and saves a New once a slot is free.
        Directory.Delete(Directory.EnumerateDirectories(cut.Root).First(d => d != cut.Destination && !Directory.EnumerateFileSystemEntries(d).Any()));
        var freed = f.Core("PlayableWorldStartup").GetMethod("PrepareEmbedded", M5SoloStatic).Invoke(null, new[] { newDirectory, newSelection });
        using (var server = M5SoloOpenOrdinaryOwner(f, freed)) M5SoloFinalizeOwner(server);
        Assert(File.Exists(Path.Combine(newDirectory, "current.manifest")), "New takes the freed slot and saves.");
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

    private static object M5SoloPrepareOrdinaryOwner(M5SoloFixture f, M5SoloDeliveryFixture cut, string key = null)
    {
        object owned = f.Core("EmbeddedOwnedWorld").GetMethod("SelectCurrent", M5SoloStatic)
            .Invoke(null, new object[] { cut.Root, cut.World, key ?? f.Key });
        object selection = f.Core("PlayableWorldSelection").GetMethod("ForOwnedWorld", M5SoloStatic)
            .Invoke(null, new[] { owned });
        return f.Core("PlayableWorldStartup").GetMethod("PrepareEmbedded", M5SoloStatic)
            .Invoke(null, new[] { cut.Destination, selection });
    }

    private static IDisposable M5SoloOpenOrdinaryOwner(M5SoloFixture f, object prepared)
    {
        var transport = Activator.CreateInstance(f.Core("WorldServerHost+OfflineNoOpTransport"), nonPublic: true);
        return (IDisposable)prepared.GetType().GetMethod("Open", M5SoloInstance).Invoke(prepared, new[] { transport });
    }

    private static IDisposable M5SoloPrepareActivation(M5SoloFixture f, M5SoloDeliveryFixture cut, Func<bool> current = null) =>
        f.PrepareDelivery(cut.Stage, cut.Root, cut.World, cut.Digest, cut.SourcePathPin, current);

    private static string M5SoloActivate(M5SoloFixture f, IDisposable activation, object exact = null) =>
        activation.GetType().GetMethod("Activate", M5SoloInstance).Invoke(activation, new[] { exact ?? f.Preview(activation) }).ToString();

    private static long M5SoloFinalizeOwner(IDisposable server)
    {
        var error = new object[] { null };
        Assert((bool)server.GetType().GetMethod("TryFinalizeShutdown", M5SoloInstance).Invoke(server, error),
            "The confirmed owner must be able to write its real final checkpoint: " + error[0]);
        object writer = server.GetType().GetProperty("Checkpoints", M5SoloInstance).GetValue(server, null);
        return (long)writer.GetType().GetProperty("CurrentGeneration", M5SoloInstance).GetValue(writer, null);
    }

    private static void M5SoloActivationOwnsOrdinaryContinue(M5SoloFixture f)
    {
        const string Active = ".world-pack-activated", Receipt = ".world-pack-solo-import";
        var cut = M5SoloMakeDeliveryStage(f);
        var original = M5SoloSnapshot(cut.Stage);
        using (new FileStream(f.Primary, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            using (var missing = M5SoloPrepareActivation(f, cut))
                M5SoloRefuses(() => M5SoloActivate(f, missing), "deliver the exact fenced Solo destination");
            using (var delivery = M5SoloPrepareActivation(f, cut))
                Assert(f.Deliver(delivery) == "Delivered", "Explicit delivery is still distinct from activation.");
            M5SoloRejectHosting(f, cut.Root, cut.World);
            string receipt = Path.Combine(cut.Destination, Receipt);
            byte[] proof = File.ReadAllBytes(receipt);
            object stale;
            using (var prior = M5SoloPrepareActivation(f, cut)) stale = f.Preview(prior);
            using (var current = M5SoloPrepareActivation(f, cut))
                M5SoloRefuses(() => M5SoloActivate(f, current, stale), "exact staged Solo activation preview");
            using (var current = M5SoloPrepareActivation(f, cut))
                Assert(M5SoloActivate(f, current) == "Activated", "The first explicit activation commits its single proof rename.");
            string active = Path.Combine(cut.Destination, Active);
            Assert(!File.Exists(receipt) && proof.SequenceEqual(File.ReadAllBytes(active)) &&
                File.Exists(Path.Combine(cut.Destination, ".world-pack-staged")) &&
                M5SoloSameFiles(cut.Stage, original),
                "Only the canonical typed receipt changed names; the physical fence and original stage survive.");

            // This canonical active target still cannot use the Dedicated or
            // direct writer path, or a duplicate key from another slot.
            M5SoloRefuses(() => f.Core("PlayableWorldStartup").GetMethod("PrepareDedicated", M5SoloStatic)
                .Invoke(null, new object[] { Path.Combine(cut.Destination, "server.config.json"), cut.Destination, cut.Destination, true, null }), "staged offline");
            M5SoloRefuses(() => { using var other = (IDisposable)Activator.CreateInstance(f.Core("CheckpointWriter"), cut.Destination); },
                "staged offline");
            string duplicateKey = Path.Combine(Path.GetDirectoryName(f.Key), "coop_identity.8.key");
            File.Copy(f.Key, duplicateKey);
            M5SoloRefuses(() => M5SoloPrepareOrdinaryOwner(f, cut, duplicateKey), "originally selected Embedded owner profile");

            long generation;
            using (var first = M5SoloOpenOrdinaryOwner(f, M5SoloPrepareOrdinaryOwner(f, cut)))
            {
                object state = first.GetType().GetProperty("Database", M5SoloInstance).GetValue(first, null);
                object checkpoint = first.GetType().GetProperty("Checkpoints", M5SoloInstance).GetValue(first, null);
                Assert((string)M5SoloField(state, "WorldId") == cut.World.ToString("N") &&
                    (ulong)M5SoloField(state, "WorldEpoch") == 1UL && (ulong)M5SoloField(state, "LastOperationId") == 0UL,
                    "The actual ordinary Open hosts the exact Solo genesis, not a reconstruction.");
                var from = f.Read(cut.Destination);
                string held = Path.Combine(f.Root, "temporarily-withheld-audit.fixture");
                File.Move(active, held);
                M5SoloRefuses(() => checkpoint.GetType().GetMethod("WriteCheckpoint").Invoke(checkpoint, new[] { state, from[2] }),
                    "activation evidence changed");
                File.Move(held, active);
                M5SoloRefuses(() => checkpoint.GetType().GetMethod("EnsureTemplate").Invoke(checkpoint, new object[] { new byte[] { 1 }, true }),
                    "cannot be created or replaced");
                generation = M5SoloFinalizeOwner(first);
            }
            Assert(generation > 1, "The normal owner writer published a genuine successor.");
            var saved = M5SoloSnapshot(cut.Destination);
            using (var delayedDeliveryReply = M5SoloPrepareActivation(f, cut))
                Assert(f.Deliver(delayedDeliveryReply) == "AlreadyDelivered",
                    "An exact delayed delivery retry verifies a later active successor without recopying or activating.");
            using (var repeated = M5SoloPrepareActivation(f, cut))
                Assert(M5SoloActivate(f, repeated) == "AlreadyActive", "A later valid same-lineage checkpoint is not a second activation.");
            Assert(M5SoloSameFiles(cut.Destination, saved) && M5SoloSameFiles(cut.Stage, original),
                "Historical activation replay writes neither an evolved current generation nor the original stage.");

            // A real cold Continue now needs only the canonical target and
            // exact owner profile, not the native save or the checked stage.
            Directory.Move(cut.Stage, Path.Combine(f.Root, "withheld-test-original-stage"));
            using var next = M5SoloOpenOrdinaryOwner(f, M5SoloPrepareOrdinaryOwner(f, cut));
            Assert(M5SoloFinalizeOwner(next) > generation, "A fresh ordinary Continue saves again without the original stage.");
        }
        f.AssertOriginals();
    }

    private static void M5SoloActivationRecoversAndRejectsMarkerLoss(M5SoloFixture f)
    {
        var cut = M5SoloMakeDeliveryStage(f);
        using (var deliver = M5SoloPrepareActivation(f, cut))
            Assert(f.Deliver(deliver) == "Delivered", "The test starts from a real independently delivered candidate.");
        string active = Path.Combine(cut.Destination, ".world-pack-activated");
        using (var failed = M5SoloPrepareActivation(f, cut, () => !File.Exists(active)))
            M5SoloRefuses(() => M5SoloActivate(f, failed), "committed, but post-commit verification failed");
        Assert(File.Exists(active), "The deterministic acknowledgement fault took place after the actual proof rename.");
        var committed = M5SoloSnapshot(cut.Destination);
        using (var verified = M5SoloPrepareActivation(f, cut))
            Assert(M5SoloActivate(f, verified) == "AlreadyActive", "A lost result can be verified without a second publication.");
        Assert(M5SoloSameFiles(cut.Destination, committed), "Reconciliation must leave all committed files intact.");

        var prepared = M5SoloPrepareOrdinaryOwner(f, cut);
        string before = Path.Combine(f.Root, "sw-test-activated-receipt");
        File.Move(active, before);
        var missing = M5SoloSnapshot(cut.Destination);
        M5SoloRejectHosting(f, cut.Root, cut.World);
        M5SoloRefuses(() => { using var blocked = M5SoloOpenOrdinaryOwner(f, prepared); }, "activation evidence changed");
        Assert(M5SoloSameFiles(cut.Destination, missing), "A removed proof cannot fall back or write a new lock marker.");
        File.Move(before, active);

        string physical = Path.Combine(cut.Destination, ".world-pack-staged");
        string savedFence = Path.Combine(f.Root, "sw-test-physical-fence");
        File.Move(physical, savedFence);
        M5SoloRefuses(() => M5SoloPrepareOrdinaryOwner(f, cut), "staged offline");
        File.Move(savedFence, physical);
        using var server = M5SoloOpenOrdinaryOwner(f, M5SoloPrepareOrdinaryOwner(f, cut));
        Assert(M5SoloFinalizeOwner(server) > 1, "A fully restored exact pair reopens and checkpoints normally.");
        f.AssertOriginals();
    }

    private static void M5SoloActivationHardeningChecks(M5SoloFixture f)
    {
        var cut = M5SoloMakeDeliveryStage(f);
        string fingerprint;
        using (var deliver = M5SoloPrepareActivation(f, cut))
        {
            fingerprint = (string)M5SoloField(f.Preview(deliver), "Fingerprint");
            Assert(f.Deliver(deliver) == "Delivered", "Deliver before hardening checks.");
        }
        using (var act = M5SoloPrepareActivation(f, cut))
            Assert(M5SoloActivate(f, act) == "Activated", "Activate before hardening checks.");

        string configPath = Path.Combine(cut.Destination, "server.config.json");
        string activePath = Path.Combine(cut.Destination, ".world-pack-activated");

        // 1. Offline boundaries: DedicatedWorldProfile.Preflight and StoppedWorldCopyCut.Capture refuse Solo worlds.
        object cfgObj = Activator.CreateInstance(f.Core("ServerConfig"));
        M5SoloRefuses(() => f.Core("DedicatedWorldProfile").GetMethod("Preflight", M5SoloStatic)
            .Invoke(null, new object[] { cut.Destination, cfgObj, null, false }), "staged offline");
        using (var stopped = (IDisposable)f.Core("CheckpointWriter").GetMethod("OpenExistingStoppedWorld", M5SoloStatic)
            .Invoke(null, new object[] { cut.Destination }))
        {
            M5SoloRefuses(() => f.Core("StoppedWorldCopyCut").GetMethod("Capture", M5SoloStatic)
                .Invoke(null, new object[] { stopped, fingerprint, f.Key }), "staged offline");
        }

        // 1b. Damaged Solo directory (.world-pack-staged deleted while .world-pack-activated SWSO2 remains) is also refused.
        string stageFencePath = Path.Combine(cut.Destination, ".world-pack-staged");
        byte[] savedStageFence = File.ReadAllBytes(stageFencePath);
        File.Delete(stageFencePath);
        try
        {
            using (var stopped = (IDisposable)f.Core("CheckpointWriter").GetMethod("OpenExistingStoppedWorld", M5SoloStatic)
                .Invoke(null, new object[] { cut.Destination }))
            {
                M5SoloRefuses(() => f.Core("StoppedWorldCopyCut").GetMethod("Capture", M5SoloStatic)
                    .Invoke(null, new object[] { stopped, fingerprint, f.Key }), "staged offline");
            }
        }
        finally
        {
            File.WriteAllBytes(stageFencePath, savedStageFence);
        }

        // 2. Ambiguous marker combinations (leftover receipt alongside activated marker) are rejected.
        string strayReceipt = Path.Combine(cut.Destination, ".world-pack-solo-import");
        File.Copy(activePath, strayReceipt);
        M5SoloRefuses(() => M5SoloPrepareOrdinaryOwner(f, cut), "not exact");
        File.Delete(strayReceipt);

        // 3. Gen-1 admin access change (server.config.json edit) + crash before gen 2 does NOT permanently lock the world.
        string originalConfig = File.ReadAllText(configPath);
        string editedConfig = originalConfig.Replace("\"Whitelist\": []", "\"Whitelist\": [\"00000000000000000000000000000001\"]");
        if (editedConfig == originalConfig)
            editedConfig = originalConfig.Replace("\"WorldName\":", "\"Passcode\": \"test-access\",\n  \"WorldName\":");
        Assert(editedConfig != originalConfig, "Config fixture must produce a distinct primary digest.");
        File.WriteAllText(configPath, editedConfig);
        using (var gen1AfterAdminEdit = M5SoloOpenOrdinaryOwner(f, M5SoloPrepareOrdinaryOwner(f, cut)))
        {
            // Simulate crash before writing gen 2 (dispose without TryFinalizeShutdown).
        }
        // Still selectable and able to produce gen 2 after gen-1 crash with edited config.
        long gen2;
        using (var promoteToGen2 = M5SoloOpenOrdinaryOwner(f, M5SoloPrepareOrdinaryOwner(f, cut)))
            gen2 = M5SoloFinalizeOwner(promoteToGen2);
        Assert(gen2 > 1, "Gen-1 admin config edit + crash must remain continuable and produce gen 2.");

        // 4. Backup .bak identity key fallback is rejected for Solo Continue.
        string keyBak = f.Key + ".bak";
        string heldKey = Path.Combine(f.Root, "held-primary-key");
        bool createdBak = !File.Exists(keyBak);
        if (createdBak) File.Copy(f.Key, keyBak);
        File.Move(f.Key, heldKey);
        try
        {
            M5SoloRefuses(() => M5SoloPrepareOrdinaryOwner(f, cut), "regular local identity primary");
        }
        finally
        {
            File.Move(heldKey, f.Key);
            if (createdBak && File.Exists(keyBak)) File.Delete(keyBak);
        }

        // 5. Gen 2+ with unclaimed pending VanillaOwnerImport rejects tampered ImportOwnerPlayerId,
        //    and missing primary config rejects AlreadyActive reconciliation.
        string savedGen2Config = File.ReadAllText(configPath);
        string wrongRecipient = Guid.NewGuid().ToString("N");
        string tamperedConfig = savedGen2Config.Replace(f.Owner.ToString("N"), wrongRecipient);
        if (tamperedConfig == savedGen2Config)
            tamperedConfig = savedGen2Config.Replace(f.Owner.ToString("D"), Guid.NewGuid().ToString("D"));
        Assert(tamperedConfig != savedGen2Config, "Config must contain the owner ImportOwnerPlayerId.");
        File.WriteAllText(configPath, tamperedConfig);
        M5SoloRefuses(() => M5SoloPrepareOrdinaryOwner(f, cut), "configured import recipient differs");
        using (var reconcileBadConfig = M5SoloPrepareActivation(f, cut))
            M5SoloRefuses(() => M5SoloActivate(f, reconcileBadConfig), "configured import recipient differs");
        File.Delete(configPath);
        using (var reconcileMissingConfig = M5SoloPrepareActivation(f, cut))
            M5SoloRefuses(() => M5SoloActivate(f, reconcileMissingConfig), "valid primary server configuration");
        File.WriteAllText(configPath, savedGen2Config);

        // 6. Proof removed inside BeforeCurrentManifestPublishForTest aborts checkpoint publication.
        string heldActive = Path.Combine(f.Root, "held-before-publish-active");
        using (var server = M5SoloOpenOrdinaryOwner(f, M5SoloPrepareOrdinaryOwner(f, cut)))
        {
            object checkpoint = server.GetType().GetProperty("Checkpoints", M5SoloInstance).GetValue(server, null);
            var hookProp = checkpoint.GetType().GetProperty("BeforeCurrentManifestPublishForTest", M5SoloInstance);
            object state = server.GetType().GetProperty("Database", M5SoloInstance).GetValue(server, null);
            var from = f.Read(cut.Destination);
            long beforeGen = (long)checkpoint.GetType().GetProperty("CurrentGeneration", M5SoloInstance).GetValue(checkpoint, null);
            Action removeOnce = () => { if (File.Exists(activePath)) File.Move(activePath, heldActive); };
            hookProp.SetValue(checkpoint, removeOnce, null);
            try
            {
                M5SoloRefuses(() => checkpoint.GetType().GetMethod("WriteCheckpoint").Invoke(checkpoint, new[] { state, from[2] }),
                    "activation evidence changed");
                Assert((long)checkpoint.GetType().GetProperty("CurrentGeneration", M5SoloInstance).GetValue(checkpoint, null) == beforeGen,
                    "Aborting before pointer commit must not advance the published generation.");
            }
            finally
            {
                hookProp.SetValue(checkpoint, null, null);
                if (File.Exists(heldActive)) File.Move(heldActive, activePath);
            }
        }

        // Restored proof still reconciles and continues cleanly.
        using (var okReconcile = M5SoloPrepareActivation(f, cut))
            Assert(M5SoloActivate(f, okReconcile) == "AlreadyActive", "Intact gen-2+ Solo world reconciles as AlreadyActive.");
        using (var finalRun = M5SoloOpenOrdinaryOwner(f, M5SoloPrepareOrdinaryOwner(f, cut)))
            Assert(M5SoloFinalizeOwner(finalRun) > gen2, "Restored gen-2+ Solo world continues and saves.");
        f.AssertOriginals();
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
        var methods = plugin.MainModule.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).ToArray();
        var prepared = plugin.MainModule.GetType("SailwindCoop.Sync.PreparedSoloWorldImport");
        var delivery = plugin.MainModule.GetType("SailwindCoop.Sync.PreparedSoloWorldDelivery");
        bool Calls(MethodDefinition m, Func<MethodReference, bool> predicate) =>
            m.Body.Instructions.Any(i => i.Operand is MethodReference call && predicate(call));
        var callers = methods.Where(m => Calls(m, c =>
            (c.DeclaringType.FullName == prepared.FullName &&
                (c.Name == "Stage" || c.Name == "Prepare" || c.Name == "PrepareForEmbedded" || c.Name == "PrepareForEmbeddedWithCatalog" || c.Name == "PrepareHostThisGame")) ||
            (c.DeclaringType.FullName == delivery.FullName &&
                (c.Name == "Prepare" || c.Name == "Deliver" || c.Name == "Activate")))).ToArray();
        const string flow = "SailwindCoop.Runtime.HostPreviewSoloImport";
        Assert(prepared != null && !prepared.IsPublic && delivery != null && !delivery.IsPublic &&
            plugin.MainModule.GetType(flow) != null &&
            callers.Length == 2 && callers.Count(m => m.Name == "Advance" && m.DeclaringType.FullName == flow + "/Source") == 1 &&
                callers.Count(m => m.Name == "InspectKnownStage" && m.DeclaringType == delivery &&
                    !Calls(m, c => c.Name == "Deliver" || c.Name == "Activate" || c.Name == "Stage")) == 1,
            "Only a confirmed preview action can mutate; the one recovery entry can only open a verified stage for inspection.");
        Assert(methods.Where(m => m.DeclaringType.FullName.StartsWith(flow, StringComparison.Ordinal))
            .All(m => !Calls(m, c => c.Name == "TryStartContinue" || c.Name == "TryStartNew" || c.Name == "TryStartOwner")),
            "An import may not implicitly start a world.");
        var firstProfileCalls = methods.Where(m => m.DeclaringType.FullName.StartsWith(flow, StringComparison.Ordinal) &&
            Calls(m, c => c.Name == "TryPrepareExplicitNewOwnerProfile")).ToArray();
        Assert(firstProfileCalls.Length == 1 && firstProfileCalls[0].Name == "ConfirmOnMainThread" &&
            firstProfileCalls[0].DeclaringType.FullName == flow + "/FirstProfile" &&
            methods.Where(m => Calls(m, c => c.DeclaringType.FullName == flow + "/FirstProfile" && c.Name == "ConfirmOnMainThread"))
                .Select(m => m.DeclaringType.FullName + ":" + m.Name).SequenceEqual(new[] { flow + ":Poll" }) &&
            !Calls(firstProfileCalls[0], c => c.Name == "PrepareForEmbedded" || c.Name == "Stage" || c.Name == "Activate"),
            "Only the explicit preview setup button can call the regular M4 owner initializer; it grants no world action.");
        var recoveryCallers = methods.Where(m => Calls(m, c => c.DeclaringType.FullName == delivery.FullName && c.Name == "InspectKnownStage"));
        Assert(recoveryCallers.Select(m => m.DeclaringType.FullName + ":" + m.Name).SequenceEqual(new[] { flow + "/Source:Recover" }) &&
            !Calls(recoveryCallers.Single(), c => c.Name == "ReadSourceDigest" || c.Name == "PrepareForEmbedded" || c.Name == "Deliver" || c.Name == "Activate"),
            "Only the explicit recovery selection reads a staged copy; no native save read or world mutation from it.");
        var pollOwners = methods.Where(m => Calls(m, c => c.DeclaringType.FullName == flow && c.Name == "Poll"))
            .Select(m => m.DeclaringType.FullName + ":" + m.Name).ToArray();
        const string hostFlow = "SailwindCoop.Runtime.HostThisGameFlow";
        const string behaviour = "SailwindCoop.Runtime.CoopBehaviour";
        string[] CallersOf(string type, string name) => methods.Where(m => Calls(m, c => c.DeclaringType.FullName == type && c.Name == name))
            .Select(m => m.DeclaringType.FullName + ":" + m.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        // Two separate owners: a manually confirmed From Solo menu and one confirmed T08 operation.
        // Neither first-profile commit can be reached from OnGUI/Layout or a general background worker.
        Assert(pollOwners.OrderBy(n => n, StringComparer.Ordinal).SequenceEqual(new[] {
                behaviour + "/HostingImport:Poll", "SailwindCoop.Runtime.CoopMenuUI:TickSoloImport" }) &&
            CallersOf("SailwindCoop.Runtime.CoopMenuUI", "TickSoloImport").SequenceEqual(new[] { behaviour + ":Update" }) &&
            CallersOf(hostFlow + "/IImport", "Poll").SequenceEqual(new[] { hostFlow + ":Tick" }) &&
            CallersOf(hostFlow, "Tick").SequenceEqual(new[] { behaviour + ":TickHostThisGame" }) &&
            CallersOf(behaviour, "TickHostThisGame").SequenceEqual(new[] { behaviour + ":Update" }),
            "The two exact import owners may poll only their own import from the main-thread Update.");
        var twoMenus = new[] { "SailwindCoop.Runtime.CoopMenuUI", "SailwindCoop.Runtime.GameMenuUI" };
        foreach (var menu in twoMenus)
            Assert(new[] { "OpenSoloImport", "ConfirmSoloImport", "CopyRecovery", "PasteRecovery" }.All(name => methods.Any(m =>
                (m.DeclaringType.FullName == menu || m.DeclaringType.FullName.StartsWith(menu + "/", StringComparison.Ordinal)) &&
                Calls(m, c => c.DeclaringType.FullName == (name == "CopyRecovery" || name == "PasteRecovery" ? flow : twoMenus[0]) && c.Name == name))),
                "Both actual menus share the same gated From Solo confirmation and explicit clipboard actions.");
    }
}
