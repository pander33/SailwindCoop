using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections;

internal static partial class Program
{
    private static readonly byte[] T08CatalogStorageJson = Encoding.UTF8.GetBytes(
        @"{""schema"":3,""mods"":[{""guid"":""com.pander33.sailwind.heraldchat.content"",
        ""version"":""1.0.0"",""schema"":1,""configFingerprint"":""418e40f0"",""prefabFingerprint"":""418c2b69"",
        ""products"":[{""kind"":""item"",""key"":""herald-scroll"",""boxPrefab"":24640,""capacity"":1,
        ""category"":""tools"",""starterBelt"":true}],""offers"":[]}]}");

    // Keep the installed world short enough for the unrelated PRO6 stopped
    // backup to complete, while the test lengthens only the Solo staging path.
    // The test runner already supplies an isolated TEMP directory.
    private sealed class T08CatalogStorageScratch : IDisposable
    {
        internal readonly string Root;
        internal T08CatalogStorageScratch()
        {
            string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            Root = Path.Combine(temp, "t8c" + Guid.NewGuid().ToString("N").Substring(0, 12));
            Assert(string.Equals(Path.GetDirectoryName(Root), temp, StringComparison.OrdinalIgnoreCase) &&
                !Directory.Exists(Root) && !File.Exists(Root), "Expected a new isolated catalog fixture under TEMP.");
            Directory.CreateDirectory(Root);
        }
        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }

    private static M5SoloDeliveryFixture T08CatalogStage(M5SoloFixture f, byte[] catalog, bool mutateCaller = false, string stagingRoot = null)
    {
        string root = Path.Combine(f.ConfigPath, "SailwindCoop", "embedded-worlds");
        Directory.CreateDirectory(root);
        var prepare = f.Plugin.GetType("SailwindCoop.Sync.PreparedSoloWorldImport", true)
            .GetMethod("PrepareForEmbeddedWithCatalog", M5SoloStatic);
        Assert(prepare != null, "Missing catalog-bound private Solo staging path.");
        using var prepared = (IDisposable)prepare.Invoke(null, new object[] {
            Path.GetDirectoryName(f.Primary), f.Primary, M5SoloFixture.Slot, f.ConfigPath,
            M5SoloFixture.ProfileSlot, f.Owner, stagingRoot ?? f.StageRoot, "Fixture Solo", root, (Func<bool>)(() => true), catalog });
        var intent = f.Preview(prepared);
        if (mutateCaller) catalog[0] = 0;
        var world = (Guid)M5SoloField(intent, "WorldId");
        return new M5SoloDeliveryFixture(f.Stage(prepared), root, world, (string)M5SoloField(intent, "SourceDigest"),
            (string)M5SoloField(intent, "SourcePathPin"));
    }

    private static void RunHostThisGameCatalogStorageTests(string root)
    {
        const string fileName = "world-content.v1.json", pinKey = "world.content.v1.sha256";
        const string receipt = ".world-pack-solo-import", active = ".world-pack-activated";
        Test("HostThisGame T08: starter receipt has a compact physical projection at a real long-path boundary without changing its packed semantic key", () =>
            WithVanillaSaveTypes((plugin, save) =>
            {
                const string guid = "com.pander33.sailwind.heraldchat.content", key = "herald-scroll";
                using var scratch = new T08CatalogStorageScratch();
                var f = new M5SoloFixture(plugin, save, scratch.Root);
                object solo;
                using (var stream = File.OpenRead(f.Primary))
                    solo = new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter().Deserialize(stream);
                var modData = (IDictionary)save.GetField("modData").GetValue(solo);
                modData["sailwind.world-content.starter-belt." + guid + "." + key] = "24640";
                using (var stream = File.Create(f.Primary))
                    new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter().Serialize(stream, solo);
                f.Initial[f.Primary] = File.ReadAllBytes(f.Primary);
                uint modId = (uint)plugin.GetType("SailwindCoop.Net.ModIdHasher", true)
                    .GetMethod("ComputeModId").Invoke(null, new object[] { guid });
                string semantic = "world.content.v1.starter-belt." + modId.ToString("x8") + "." + key + "." + f.Owner.ToString("N");
                string physical = "wc-starter." + BitConverter.ToString(M5HashBytes(Encoding.UTF8.GetBytes(semantic)))
                    .Replace("-", "").Substring(0, 32).ToLowerInvariant();
                string stagingRoot = f.StageRoot;
                const string placeholderStage = ".world-pack-stage-00000000000000000000000000000000";
                string Sidecars(string dir, long generation) => Path.Combine(dir, "generations", generation.ToString("D6"), "sidecars");
                string Legacy(string rootDir) => Path.Combine(Sidecars(Path.Combine(rootDir, placeholderStage), 1), semantic.Replace('.', '_') + ".bin");
                int missing = 262 - Legacy(stagingRoot).Length;
                if (missing > 1)
                {
                    stagingRoot = Path.Combine(stagingRoot, new string('p', missing - 1));
                    Directory.CreateDirectory(stagingRoot);
                }
                Assert(Legacy(stagingRoot).Length >= 260 &&
                    Path.Combine(Sidecars(Path.Combine(stagingRoot, placeholderStage), 1), physical + ".bin").Length < 260,
                    "The fixture must exercise the physical projection's actual Windows path limit.");

                string backupImage = Path.Combine(f.ConfigPath, "SailwindCoop", "embedded-worlds",
                    new string('0', 32) + ".before-pro6-" + new string('0', 16) + "-v2.partial", "world");
                Assert(Path.Combine(Sidecars(backupImage, 1), physical + ".bin").Length < 260,
                    "Unrelated synthetic PRO6 backup must fit, so the test isolates the chosen long-stage boundary.");

                var cut = T08CatalogStage(f, T08CatalogStorageJson, stagingRoot: stagingRoot);
                void Verify(string world, long generation)
                {
                    var pack = (IDictionary)M5SoloField(f.Read(world)[1], "Sidecars");
                    Assert(pack.Contains(semantic) && BitConverter.ToUInt32((byte[])pack[semantic], 0) == 0 &&
                        !pack.Contains(physical), "Packed receipt no longer uses the authoritative semantic key.");
                    Assert(File.ReadAllBytes(Path.Combine(Sidecars(world, generation), physical + ".bin"))
                        .SequenceEqual((byte[])pack[semantic]), "Compact checkpoint projection must contain the exact receipt bytes.");
                }
                Verify(cut.Stage, 1);
                var sanitize = f.Core("CheckpointWriter").GetMethod("SanitizeFileName", M5SoloStatic);
                string Name(string value) => (string)sanitize.Invoke(null, new object[] { value });
                Assert(Name(semantic) == physical && Name(physical) != physical && Name(semantic + "x") != physical &&
                    Name("golden_notes") == "golden_notes", "Only the reserved namespace may use compact, collision-separated filenames.");
                using (var d = M5SoloPrepareActivation(f, cut)) Assert(f.Deliver(d) == "Delivered", "long-path catalog delivery");
                Verify(cut.Destination, 1);
                using (var d = M5SoloPrepareActivation(f, cut)) Assert(M5SoloActivate(f, d) == "Activated", "long-path catalog activation");
                long generation;
                using (var server = M5SoloOpenOrdinaryOwner(f, M5SoloPrepareOrdinaryOwner(f, cut)))
                    generation = M5SoloFinalizeOwner(server);
                Verify(cut.Destination, generation);
                using var next = M5SoloOpenOrdinaryOwner(f, M5SoloPrepareOrdinaryOwner(f, cut));
                Assert(M5SoloFinalizeOwner(next) > generation, "Ordinary successor must preserve semantic entitlement.");
                f.AssertOriginals();
            }));
        Test("HostThisGame T08: catalog and exact digest survive fenced stage, delivery, activation, recovery and ordinary successor", () =>
            WithVanillaSaveTypes((plugin, save) =>
            {
                using var scratch = new T08CatalogStorageScratch();
                var f = new M5SoloFixture(plugin, save, scratch.Root);
                var cut = T08CatalogStage(f, (byte[])T08CatalogStorageJson.Clone(), mutateCaller: true);
                var hash = M5HashBytes(T08CatalogStorageJson);
                string stageFile = Path.Combine(cut.Stage, fileName), targetFile = Path.Combine(cut.Destination, fileName);
                Assert(File.ReadAllBytes(stageFile).SequenceEqual(T08CatalogStorageJson), "Stage must contain the immutable approved catalog bytes.");
                var proof = File.ReadAllText(Path.Combine(cut.Stage, receipt), Encoding.ASCII).Split('\n');
                Assert(proof.Length == 15 && proof[0] == "SWSO3" && proof[13] == BitConverter.ToString(hash).Replace("-", ""),
                    "Catalog-bound receipt must pin the exact bytes independently of a later checkpoint.");
                using (new FileStream(f.Primary, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    using (var d = M5SoloPrepareActivation(f, cut)) Assert(f.Deliver(d) == "Delivered", "catalog delivery");
                    Assert(File.ReadAllBytes(targetFile).SequenceEqual(T08CatalogStorageJson), "exact catalog mirror");
                    var scan = plugin.GetType("SailwindCoop.Runtime.HostPreviewSoloImport", true).GetMethod("RequireNoPendingReceipt", M5SoloStatic);
                    void Scan() => scan.Invoke(null, new object[] { f.StageRoot, cut.Root, f.Primary, f.Key, M5SoloFixture.Slot, M5SoloFixture.ProfileSlot, f.Owner });
                    string Recovery()
                    {
                        var args = new object[] { f.StageRoot, cut.Root, cut.World, M5SoloFixture.Slot, cut.SourcePathPin,
                            f.Key, (Func<bool>)(() => true), null };
                        string phase = plugin.GetType("SailwindCoop.Sync.PreparedSoloWorldDelivery", true)
                            .GetMethod("InspectKnownStage", M5SoloStatic).Invoke(null, args).ToString();
                        Assert(string.Equals((string)args[7], cut.Digest, StringComparison.OrdinalIgnoreCase), "Recovery approved another source.");
                        return phase;
                    }
                    M5SoloRefuses(Scan, "unfinished Solo import");
                    Assert(Recovery() == "Delivered", "Explicit recovery recognizes a catalog-bound delivered receipt.");
                    string stageReceipt = Path.Combine(cut.Stage, receipt);
                    byte[] intactReceipt = File.ReadAllBytes(stageReceipt);
                    var damaged = Encoding.ASCII.GetString(intactReceipt).Split('\n');
                    damaged[13] = "damaged-catalog-pin";
                    File.WriteAllText(stageReceipt, string.Join("\n", damaged), Encoding.ASCII);
                    try { M5SoloRefuses(Scan, "damaged"); }
                    finally { File.WriteAllBytes(stageReceipt, intactReceipt); }
                    using (var d = M5SoloPrepareActivation(f, cut)) Assert(M5SoloActivate(f, d) == "Activated", "catalog activation");
                    Scan();
                    Assert(Recovery() == "Active", "Explicit recovery verifies the activated catalog-bound world.");
                    Assert(File.ReadAllBytes(Path.Combine(cut.Destination, active)).SequenceEqual(File.ReadAllBytes(Path.Combine(cut.Stage, receipt))),
                        "The exact receipt, including catalog pin, becomes immutable activation evidence.");
                    long generation;
                    using (var server = M5SoloOpenOrdinaryOwner(f, M5SoloPrepareOrdinaryOwner(f, cut)))
                    {
                        var state = M5SoloField(server.GetType().GetProperty("Database", M5SoloInstance).GetValue(server), "Sidecars") as IDictionary;
                        Assert(state != null && state.Contains(pinKey) && ((byte[])state[pinKey]).SequenceEqual(hash), "Genesis catalog checkpoint pin missing.");
                        generation = M5SoloFinalizeOwner(server);
                    }
                    Assert(generation > 1, "The real ordinary owner publishes a successor.");
                    using (var d = M5SoloPrepareActivation(f, cut)) Assert(M5SoloActivate(f, d) == "AlreadyActive", "catalog recovery after a successor");
                    Assert(Recovery() == "Active", "Exact recovery works after ordinary checkpoint evolution.");
                    File.Delete(targetFile);
                    M5SoloRefuses(() => M5SoloPrepareOrdinaryOwner(f, cut), "catalog");
                    M5SoloRefuses(() => { using var d = M5SoloPrepareActivation(f, cut); M5SoloActivate(f, d); }, "catalog");
                    File.WriteAllBytes(targetFile, T08CatalogStorageJson.Concat(new byte[] { 32 }).ToArray());
                    M5SoloRefuses(() => M5SoloPrepareOrdinaryOwner(f, cut), "catalog");
                    File.WriteAllBytes(targetFile, T08CatalogStorageJson);
                    Directory.Move(cut.Stage, Path.Combine(f.Root, "withheld-stage"));
                    using var next = M5SoloOpenOrdinaryOwner(f, M5SoloPrepareOrdinaryOwner(f, cut));
                    Assert(M5SoloFinalizeOwner(next) > generation, "Cold Continue verifies target alone, not source or stage.");
                }
                f.AssertOriginals();
            }));
        Test("HostThisGame T08: catalog stages and activation fail closed on absent, changed or linked catalog", () =>
            WithVanillaSaveTypes((plugin, save) =>
            {
                var f = new M5SoloFixture(plugin, save, Path.Combine(root, "tcf"));
                var cut = T08CatalogStage(f, T08CatalogStorageJson);
                string stageFile = Path.Combine(cut.Stage, fileName), targetFile = Path.Combine(cut.Destination, fileName);
                File.Delete(stageFile);
                M5SoloRefuses(() => { using var ignored = M5SoloPrepareActivation(f, cut); }, "catalog");
                Assert(!Directory.Exists(cut.Destination), "Missing catalog must prevent delivery.");
                File.WriteAllBytes(stageFile, T08CatalogStorageJson.Concat(new byte[] { 32 }).ToArray());
                M5SoloRefuses(() => { using var ignored = M5SoloPrepareActivation(f, cut); }, "catalog");
                File.WriteAllBytes(stageFile, T08CatalogStorageJson);
                string alias = Path.Combine(f.Root, "catalog-alias");
                Assert(TryCreateQaGuestScratchHardLink(alias, stageFile, IntPtr.Zero), "Could not hardlink controlled catalog fixture.");
                try { M5SoloRefuses(() => { using var ignored = M5SoloPrepareActivation(f, cut); }, "catalog"); }
                finally { File.Delete(alias); }
                using (var deliver = M5SoloPrepareActivation(f, cut)) Assert(f.Deliver(deliver) == "Delivered", "restore exact stage");
                File.WriteAllBytes(targetFile, T08CatalogStorageJson.Concat(new byte[] { 32 }).ToArray());
                M5SoloRefuses(() => { using var d = M5SoloPrepareActivation(f, cut); M5SoloActivate(f, d); }, "catalog");
                Assert(!File.Exists(Path.Combine(cut.Destination, active)) && File.Exists(Path.Combine(cut.Destination, receipt)),
                    "Changed catalog must not activate the delivered world.");
                File.WriteAllBytes(targetFile, T08CatalogStorageJson);
                using (var d = M5SoloPrepareActivation(f, cut)) Assert(M5SoloActivate(f, d) == "Activated", "restore exact destination");
                f.AssertOriginals();
            }));
    }
}
