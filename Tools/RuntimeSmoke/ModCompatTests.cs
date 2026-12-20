using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static class ModCompatTests
{
    private static TarpRecordView Tarp(int ship, float wear, float x, float[] turn = null) => new TarpRecordView
    {
        Ship = ship,
        Wear = wear,
        Corners = new[] { x, 0f, 0f, x + 2f, 0f, 0f, x + 2f, 0f, 2f },
        Turns = turn ?? new[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f },
    };

    internal static void Run(Action<string, Action> test, Action<bool, string> assert)
    {
        test("Climate join requires every shared setting to match", () =>
        {
            var host = new List<ModSetting>();
            var guest = new List<ModSetting>();
            foreach (var rule in ModCatalog.SimulationSettings)
            {
                if (rule.Guid != ModCatalog.ClimateGuid) continue;
                host.Add(new ModSetting { Guid = rule.Guid, Section = rule.Section, Key = rule.Key, Value = "40" });
                guest.Add(new ModSetting { Guid = rule.Guid, Section = rule.Section, Key = rule.Key, Value = "40" });
            }
            assert(host.Count > 0 && ModCatalog.ClimateSettingsProblem(host, guest) == null, "matching settings refused");
            guest[0].Value = "50";
            string problem = ModCatalog.ClimateSettingsProblem(host, guest);
            assert(problem.Contains(guest[0].Key) && problem.Contains("40"), "setting mismatch was not explained");
            guest.RemoveAt(0);
            assert(ModCatalog.ClimateSettingsProblem(host, guest).Contains("Could not read"), "a missing setting was accepted");
        });

        test("world join registry detects conflicting item slots and carries required boat bundles", () =>
        {
            var manifest = new JoinWorldManifest();
            var hostHash = new byte[JoinWorldManifest.PrefabHashBytes];
            var conflictingHash = (byte[])hostHash.Clone();
            conflictingHash[0] = 73;
            manifest.Prefabs.Add(300, new JoinWorldManifest.PrefabIdentity("guest lantern pole", hostHash));
            manifest.Boats.Add(160, new JoinWorldManifest.BoatRequirement("1.2.0", new byte[JoinWorldManifest.BundleHashBytes]));
            manifest.TerraWorld = new byte[] { 50, 41, 12 };
            var remote = JoinWorldManifest.Decode(manifest.Encode());

            assert(remote.Boats[160].Version == "1.2.0" && remote.Boats[160].Hash.Length == JoinWorldManifest.BundleHashBytes,
                "the required boat lost its plugin version or bundle identity");
            assert(ModCatalog.Equal(remote.TerraWorld, manifest.TerraWorld), "the Terra Incognita descriptor changed on the wire");
            assert(remote.ItemProblem(300, new JoinWorldManifest.PrefabIdentity("localized display name", hostHash)) == null,
                "a different display label was considered a different prefab");
            string collision = remote.ItemProblem(300, new JoinWorldManifest.PrefabIdentity("decorated shelf", conflictingHash));
            assert(collision.Contains("300") && collision.Contains("guest lantern pole") && collision.Contains("decorated shelf"),
                "the same slot's two different prefabs did not produce both diagnostic names");
            assert(remote.ItemProblem(300, null).Contains("missing here"), "an absent shared prefab was accepted");
            assert(remote.ItemProblem(301, null).Contains("missing on the host"), "a stale host save's item index was accepted");
        });

        test("world join registry rejects truncated, duplicate and trailing records", () =>
        {
            var manifest = new JoinWorldManifest();
            var prefab = new JoinWorldManifest.PrefabIdentity("mug", new byte[JoinWorldManifest.PrefabHashBytes]);
            manifest.Prefabs.Add(300, prefab);
            manifest.Prefabs.Add(301, prefab);
            var complete = manifest.Encode();
            for (int length = 0; length < complete.Length; length++)
            {
                var truncated = new byte[length];
                Array.Copy(complete, truncated, length);
                assert(!CanReadWorldManifest(truncated), "a truncated manifest was accepted at byte " + length);
            }

            var duplicate = (byte[])complete.Clone();
            const int firstIndex = sizeof(byte) + sizeof(ushort);
            int recordLength = sizeof(int) + JoinWorldManifest.PrefabHashBytes + sizeof(byte) + "mug".Length;
            Array.Copy(complete, firstIndex, duplicate, firstIndex + recordLength, sizeof(int));
            assert(!CanReadWorldManifest(duplicate), "a duplicate item index was accepted");
            Array.Resize(ref complete, complete.Length + 1);
            assert(!CanReadWorldManifest(complete), "trailing garbage was accepted");
            assert(!CanReadWorldManifest(new byte[JoinWorldManifest.MaxBytes + 1]), "an oversized manifest was accepted");
        });

        test("tarp snapshots match order-free within tolerance and treat q and -q alike", () =>
        {
            var a = new List<TarpRecordView> { Tarp(-1, 10f, 0f), Tarp(40, 20f, 5f) };
            var b = new List<TarpRecordView> { Tarp(40, 21.5f, 5.03f), Tarp(-1, 10f, 0.01f) };
            assert(TarpSnapshotMath.SameSet(a, b), "reordered tarps with float noise did not match");

            var flipped = Tarp(-1, 10f, 0f, new[] { 0f, 0f, 0f, -1f, 0f, 0f, 0f, -1f, 0f, 0f, 0f, -1f });
            assert(TarpSnapshotMath.SameRecord(Tarp(-1, 10f, 0f), flipped), "negated quaternion treated as a different turn");

            assert(!TarpSnapshotMath.SameSet(a, new List<TarpRecordView> { Tarp(-1, 10f, 0f) }), "missing tarp matched");
            assert(!TarpSnapshotMath.SameSet(a, new List<TarpRecordView> { Tarp(-1, 10f, 0f), Tarp(50, 20f, 5f) }), "other ship matched");
            assert(!TarpSnapshotMath.SameSet(a, new List<TarpRecordView> { Tarp(-1, 10f, 0f), Tarp(40, 20f, 5.2f) }), "moved corner matched");
            assert(!TarpSnapshotMath.SameSet(a, new List<TarpRecordView> { Tarp(-1, 10f, 0f), Tarp(40, 25f, 5f) }), "repaired tarp matched");
            assert(!TarpSnapshotMath.SameSet(new List<TarpRecordView> { Tarp(-1, 10f, 0f), Tarp(-1, 10f, 0f) },
                new List<TarpRecordView> { Tarp(-1, 10f, 0f), Tarp(40, 20f, 5f) }), "one record matched twice");
            var nan = Tarp(-1, 10f, 0f); nan.Corners[0] = float.NaN;
            assert(!TarpSnapshotMath.SameRecord(nan, nan), "NaN corner matched");
            assert(TarpSnapshotMath.SameSet(new List<TarpRecordView>(), null), "two empty tarp sets differ");
        });

        test("tarp payload cap counts UTF-8 bytes, not characters", () =>
        {
            assert(TarpSnapshotMath.FitsPayload(null, 10) && TarpSnapshotMath.FitsPayload("0123456789", 10), "payload at the cap rejected");
            assert(!TarpSnapshotMath.FitsPayload("01234567890", 10), "payload over the cap accepted");
            assert(!TarpSnapshotMath.FitsPayload(new string('\u044f', 6), 10), "multi-byte payload measured in characters");
        });

        test("photo mode clock keeps running and rolls the day over at midnight", () =>
        {
            PhotoModeClock.Extrapolate(3, 10f, 11f, 0.01f, 100f, out int day, out float global, out float local);
            assert(day == 3 && Math.Abs(global - 11f) < 1e-4f && Math.Abs(local - 12f) < 1e-4f, "clock did not advance at the sampled rate");
            PhotoModeClock.Extrapolate(3, 23.5f, 23.9f, 0.01f, 100f, out day, out global, out local);
            assert(day == 4 && Math.Abs(global - 0.5f) < 1e-3f && Math.Abs(local - 0.9f) < 1e-3f, "midnight did not roll the day");
            PhotoModeClock.Extrapolate(3, 10f, 10f, -1f, 100f, out day, out global, out _);
            assert(day == 3 && global == 10f, "negative rate moved the clock back");
            PhotoModeClock.Extrapolate(3, 10f, 10f, float.NaN, 100f, out day, out global, out _);
            assert(day == 3 && global == 10f, "NaN rate corrupted the clock");

            assert(PhotoModeClock.SampleRate(23.9f, 0.1f, 20f, out float rate) && Math.Abs(rate - 0.01f) < 1e-4f, "midnight wrap broke the rate sample");
            assert(!PhotoModeClock.SampleRate(10f, 10.5f, 0.01f, out _), "too short a sample accepted");
            assert(!PhotoModeClock.SampleRate(10f, 5f, 10f, out _), "backwards scrub accepted as a rate");
        });

        test("host content epoch blocks stale drop scalars after host pour without blocking up-to-date drops", () =>
        {
            var epoch = default(ItemContentEpoch);
            assert(!epoch.SupersedesClientScalars(actor: 2, knownRevision: 5), "idle item rejected holder scalars");

            // Host pours soup into guest 2's held mug at revision 6; guest 2 drops before receiving revision 6.
            epoch.Record(revision: 6, author: 1);
            assert(epoch.SupersedesClientScalars(actor: 2, knownRevision: 5), "pre-pour drop overwrote host pour scalars");
            assert(epoch.SupersedesClientScalars(actor: 2, knownRevision: 0), "uninitialized revision overwrote host pour scalars");
            assert(!epoch.SupersedesClientScalars(actor: 2, knownRevision: 6), "drop after receiving pour result was rejected");
            assert(!epoch.SupersedesClientScalars(actor: 2, knownRevision: 7), "later ageing revision after pour was rejected");

            // Guest 2's own locally predicted operation does not reject guest 2's immediate drop, only other guests'.
            epoch.Record(revision: 8, author: 2);
            assert(!epoch.SupersedesClientScalars(actor: 2, knownRevision: 6), "author's own predicted operation blocked its drop");
            assert(epoch.SupersedesClientScalars(actor: 3, knownRevision: 6), "third player's stale drop overwrote guest 2's operation");
        });

        test("pending mug state queue clears stale entry on direct apply and expires unapplied entries", () =>
        {
            var queue = new PendingItemStateQueue<int>(capacity: 4, timeout: 15f);
            int appliedValue = 0;
            bool mugReady = false;

            queue.Receive(42, 100, now: 1f, state => { if (!mugReady) return false; appliedValue = state; return true; });
            assert(queue.Count == 1 && appliedValue == 0, "unresolved mug was not queued");

            // Mug spawns and a newer state applies directly before Tick drains the queue.
            mugReady = true;
            queue.Receive(42, 200, now: 1.1f, state => { if (!mugReady) return false; appliedValue = state; return true; });
            assert(appliedValue == 200 && queue.Count == 0, "direct apply left stale queued state behind");

            queue.Drain(now: 1.25f, state => { appliedValue = state; return true; });
            assert(appliedValue == 200, "Tick overwrote newer state with stale queued state");

            // Timeout eviction when mug never resolves.
            mugReady = false;
            queue.Receive(77, 300, now: 10f, _ => false);
            queue.Drain(now: 24.9f, _ => false);
            assert(queue.Count == 1, "pending mug expired before timeout");
            queue.Drain(now: 25.1f, _ => false);
            assert(queue.Count == 0, "timed-out mug stayed queued");
        });

        test("mod compat handlers wire host item resolution, waiting queues, and clothesline line guard", () =>
        {
            string pluginPath = ItemReliabilityTests.PluginPath();
            using (var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(pluginPath))
            {
                var vittles = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Sync.VittlesCompat");
                var stoves = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Sync.BetterStovesCompat");
                var clothesline = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Sync.ClotheslineCompat");
                var items = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Sync.ItemSync");
                assert(vittles != null && stoves != null && clothesline != null && items != null, "missing mod compat types");

                bool Calls(Mono.Cecil.MethodDefinition m, string name) =>
                    m.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MethodReference r && r.Name == name);

                var tryVittles = vittles.Methods.FirstOrDefault(m => m.Name == "TryExecuteAction");
                assert(tryVittles != null && Calls(tryVittles, "ResolveHostItem") && Calls(tryVittles, "IsTombstoned"),
                    "VittlesCompat does not refresh/check host items before executing");

                var tryPour = stoves.Methods.FirstOrDefault(m => m.Name == "TryExecutePour");
                assert(tryPour != null && Calls(tryPour, "ResolveHostItem") && Calls(tryPour, "IsTombstoned"),
                    "BetterStovesCompat does not refresh/check host items before pouring");

                var onClothesline = clothesline.Methods.FirstOrDefault(m => m.Name == "OnRequest");
                assert(onClothesline != null && Calls(onClothesline, "RejectHostClotheslineHang"),
                    "ClotheslineCompat does not guard Hang against an untied line");

                var clearActor = items.Methods.FirstOrDefault(m => m.Name == "ClearRemoteActor");
                assert(clearActor != null && Calls(clearActor, "ForgetActor"),
                    "ClearRemoteActor does not drop waiting Vittles/BetterStoves actions on disconnect");

                var applyOp = items.Methods.FirstOrDefault(m => m.Name == "ApplyOperationChange");
                assert(applyOp != null && Calls(applyOp, "SyncHostOperationChange"),
                    "ApplyOperationChange does not update Vittles bowl/jar/mug-drink state on host");

                var behaviour = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Runtime.CoopBehaviour");
                var dock = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Sync.BetterPortsDockSync");
                assert(behaviour != null && dock != null, "missing CoopBehaviour or BetterPortsDockSync");
                var reset = dock.Methods.Single(m => m.Name == "Reset");
                var tick = dock.Methods.Single(m => m.Name == "Tick");
                var remote = dock.Methods.Single(m => m.Name == "OnRemote");
                var teardown = behaviour.Methods.Single(m => m.Name == "TeardownSession");
                assert(teardown.Body.Instructions.Any(i =>
                        i.Operand is Mono.Cecil.MethodReference r && r.DeclaringType.FullName == dock.FullName && r.Name == reset.Name) &&
                    Calls(tick, "get_IsDedicatedPlaying") && Calls(remote, "HasRemoteModFeature") &&
                    !dock.Fields.Any(f => f.Name == "_remoteInDock"),
                    "BetterPorts must reset the dock projection at teardown and leave occupancy to WorldServer");
            }
        });

        test("custom mod GoPointerButton subclasses stay local in InteractionPolicy", () =>
        {
            string pluginPath = ItemReliabilityTests.PluginPath();
            using (var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(pluginPath))
            {
                var policy = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Sync.InteractionPolicy");
                var cctor = policy?.Methods.FirstOrDefault(m => m.Name == ".cctor");
                assert(policy != null && cctor != null, "missing InteractionPolicy type initializer");
                var strings = new HashSet<string>(cctor.Body.Instructions
                    .Where(i => i.Operand is string)
                    .Select(i => (string)i.Operand), StringComparer.Ordinal);
                foreach (string name in new[]
                {
                    "HearthDoorLeaf", "HearthOvenDoor", "HearthOvenMouth", "GRPart",
                    "VittlesButton", "CoopHatch", "MillButton",
                    "ClotheslineLine", "PortLadder", "TarpKnot"
                })
                    assert(strings.Contains(name), "custom button " + name + " missing from InteractionPolicy.Local");
            }
        });

        test("fixed-folder package checks cover multi-bundle ports and sail packs", () =>
        {
            assert(ModCatalog.TryFixedFolderPackage(ModCatalog.ShatteredSeasGuid, out string f1, out string[] b1) &&
                f1 == "ShatteredSeasExpansion" && b1.SequenceEqual(new[] { "Veil Piercer" }), "ShatteredSeas mapping");
            assert(ModCatalog.TryFixedFolderPackage(ModCatalog.ShatteredSeasSmallGuid, out string f2, out string[] b2) &&
                f2 == "Shattered Seas Small" && b2.SequenceEqual(new[] { "shroud small" }), "ShatteredSeasSmall mapping");
            assert(ModCatalog.TryFixedFolderPackage(ModCatalog.BetterPortsGuid, out string f3, out string[] b3) &&
                f3 == "Better Ports" && b3.SequenceEqual(new[] { "betterports", "betterportsscenery" }), "BetterPorts multi-bundle mapping");
            assert(ModCatalog.TryFixedFolderPackage(ModCatalog.GaffPackGuid, out string f4, out string[] b4) &&
                f4 == "Crystal Isles Sail Pack" && b4.SequenceEqual(new[] { "s_topsail_gaff_135" }), "GaffPack mapping");

            string root = Path.Combine(Path.GetTempPath(), "SailwindCoopFixedFolder-" + Guid.NewGuid().ToString("N"));
            try
            {
                string portsDir = Directory.CreateDirectory(Path.Combine(root, "Better Ports")).FullName;
                File.WriteAllText(Path.Combine(portsDir, "BetterPorts.dll"), "dll");
                File.WriteAllText(Path.Combine(portsDir, "betterports"), "bundle1");
                File.WriteAllText(Path.Combine(portsDir, "betterportsscenery"), "bundle2");
                var portPlugin = new LoadedPlugin { Guid = ModCatalog.BetterPortsGuid, Version = "1.0.1",
                    Location = Path.Combine(portsDir, "BetterPorts.dll") };
                var entry = ModCatalog.Build(root, new[] { portPlugin }, Array.Empty<string>(), null).Single();
                assert(ModCatalog.FixedFolderProblem(entry, null) == null, "valid Better Ports package failed check");

                string guestDir = Directory.CreateDirectory(Path.Combine(root, "guest")).FullName;
                string guestRenamed = Directory.CreateDirectory(Path.Combine(guestDir, "Better Ports")).FullName;
                File.WriteAllText(Path.Combine(guestRenamed, "BetterPorts.dll"), "dll");
                File.WriteAllText(Path.Combine(guestRenamed, "betterports"), "bundle1");
                var guestPlugin = new LoadedPlugin { Guid = ModCatalog.BetterPortsGuid, Version = "1.0.1",
                    Location = Path.Combine(guestRenamed, "BetterPorts.dll") };
                var missingSecond = ModCatalog.Compare(new[] { entry }, guestDir, new[] { guestPlugin }).Single();
                assert(missingSecond.Kind == ModDiffKind.Different && missingSecond.Detail.Contains("betterportsscenery"),
                    "missing second Better Ports bundle was not reported");
                assert(ModCatalog.FixedFolderProblem(entry, guestDir).Contains("occupied"),
                    "occupied Better Ports fixed folder was not blocked");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });

        test("exact prefab catalog mode catches non-overlapping vanilla patch slots while optional mod mode permits them", () =>
        {
            var hostHash = new byte[JoinWorldManifest.PrefabHashBytes];
            var otherHash = (byte[])hostHash.Clone();
            otherHash[0] = 55;
            var manifest = new JoinWorldManifest();
            manifest.Prefabs.Add(10, new JoinWorldManifest.PrefabIdentity("compass", hostHash));
            manifest.Prefabs.Add(42, new JoinWorldManifest.PrefabIdentity("hatchet", otherHash));

            var localSlots = new JoinWorldManifest.PrefabIdentity?[50];
            var localNames = new string[50];
            localSlots[10] = new JoinWorldManifest.PrefabIdentity("compass", hostHash);
            localNames[10] = "compass";

            // Missing slot 42 on guest: tolerated when requireExactCatalog == false (optional mods), rejected when true (identical mods / vanilla patch drift).
            assert(manifest.CatalogProblem(localSlots.Length, i => localSlots[i], i => localNames[i], requireExactCatalog: false) == null,
                "optional-mod mode rejected missing unused slot");
            string missingProblem = manifest.CatalogProblem(localSlots.Length, i => localSlots[i], i => localNames[i], requireExactCatalog: true);
            assert(missingProblem != null && missingProblem.Contains("42") && missingProblem.Contains("hatchet"),
                "exact-catalog mode failed to reject missing slot 42: " + missingProblem);

            // Guest has matching slot 42 plus an extra local slot 45 not on host.
            localSlots[42] = new JoinWorldManifest.PrefabIdentity("hatchet", otherHash);
            localNames[42] = "hatchet";
            localSlots[45] = new JoinWorldManifest.PrefabIdentity("new_spyglass", hostHash);
            localNames[45] = "new_spyglass";
            assert(manifest.CatalogProblem(localSlots.Length, i => localSlots[i], i => localNames[i], requireExactCatalog: false) == null,
                "optional-mod mode rejected guest-only slot");
            string extraProblem = manifest.CatalogProblem(localSlots.Length, i => localSlots[i], i => localNames[i], requireExactCatalog: true);
            assert(extraProblem != null && extraProblem.Contains("45") && extraProblem.Contains("new_spyglass"),
                "exact-catalog mode failed to reject extra guest slot 45: " + extraProblem);

            // Hash mismatch in slot 10 is rejected in BOTH modes.
            localSlots[10] = new JoinWorldManifest.PrefabIdentity("different_compass", otherHash);
            assert(manifest.CatalogProblem(localSlots.Length, i => localSlots[i], i => localNames[i], requireExactCatalog: false) != null,
                "optional-mod mode accepted conflicting hash");
            assert(manifest.CatalogProblem(localSlots.Length, i => localSlots[i], i => localNames[i], requireExactCatalog: true) != null,
                "exact-catalog mode accepted conflicting hash");
        });

        test("SimulationSettings covers Vittles and Dizzy.Clothesline shared config rules", () =>
        {
            int vittlesCount = ModCatalog.SimulationSettings.Count(r => r.Guid == ModCatalog.VittlesGuid);
            int clotheslineCount = ModCatalog.SimulationSettings.Count(r => r.Guid == ModCatalog.ClotheslineGuid);
            assert(vittlesCount == 10, "expected 10 Vittles SimulationSettings rules, got " + vittlesCount);
            assert(clotheslineCount == 4, "expected 4 Clothesline SimulationSettings rules, got " + clotheslineCount);
            assert(ModCatalog.SimulationSettings.Length + 16 <= ModLimits.MaxSettings,
                "ModLimits.MaxSettings cannot hold all SimulationSettings and build signatures");
        });

        test("AreModListsIdentical distinguishes matching non-excluded mods from mismatches and exclusions", () =>
        {
            assert(!ModCatalog.AreModListsIdentical(false, null, new List<ModDiff>(), new List<string>()),
                "unchecked manifest must not report identical mods");
            assert(!ModCatalog.AreModListsIdentical(true, "missing sim", new List<ModDiff>(), new List<string>()),
                "simulation problem must block VerifiedIdenticalMods");
            assert(ModCatalog.AreModListsIdentical(true, null, new List<ModDiff>(), new List<string>()),
                "zero mods must count as identical");

            string root = Path.Combine(Path.GetTempPath(), "SailwindCoopModParity-" + Guid.NewGuid().ToString("N"));
            try
            {
                string hostRoot = Directory.CreateDirectory(Path.Combine(root, "host")).FullName;
                string guestRoot = Directory.CreateDirectory(Path.Combine(root, "guest")).FullName;
                File.WriteAllText(Path.Combine(hostRoot, "ModA.dll"), "mod-a-v1");
                File.WriteAllText(Path.Combine(hostRoot, "ModB.dll"), "mod-b-v1");
                File.WriteAllText(Path.Combine(hostRoot, "PersonalUI.dll"), "ui-host");

                File.WriteAllText(Path.Combine(guestRoot, "ModA.dll"), "mod-a-v1");
                File.WriteAllText(Path.Combine(guestRoot, "ModB.dll"), "mod-b-v1");
                File.WriteAllText(Path.Combine(guestRoot, "PersonalUI.dll"), "ui-guest");

                string[] excluded = { "com.personal.ui" };
                var hostPlugins = new[]
                {
                    new LoadedPlugin { Guid = "com.example.a", Name = "ModA", Version = "1.0.0", Location = Path.Combine(hostRoot, "ModA.dll") },
                    new LoadedPlugin { Guid = "com.example.b", Name = "ModB", Version = "1.2.0", Location = Path.Combine(hostRoot, "ModB.dll") },
                    new LoadedPlugin { Guid = "com.personal.ui", Name = "PersonalUI", Version = "1.0.0", Location = Path.Combine(hostRoot, "PersonalUI.dll") },
                };
                var guestPlugins = new[]
                {
                    new LoadedPlugin { Guid = "com.example.a", Name = "ModA", Version = "1.0.0", Location = Path.Combine(guestRoot, "ModA.dll") },
                    new LoadedPlugin { Guid = "com.example.b", Name = "ModB", Version = "1.2.0", Location = Path.Combine(guestRoot, "ModB.dll") },
                    new LoadedPlugin { Guid = "com.personal.ui", Name = "PersonalUI", Version = "2.0.0", Location = Path.Combine(guestRoot, "PersonalUI.dll") },
                };

                List<ModEntry> hostMods = ModCatalog.Build(hostRoot, hostPlugins, excluded, null);
                List<ModDiff> sameDiffs = ModCatalog.Compare(hostMods, guestRoot, guestPlugins);
                List<string> localOnly = ModCatalog.LocalOnly(hostMods, guestPlugins, excluded);
                assert(sameDiffs.Count == 2 && sameDiffs.All(d => d.Kind == ModDiffKind.Same) && localOnly.Count == 0,
                    "expected 2 Same entries and 0 local-only mods");
                assert(ModCatalog.AreModListsIdentical(true, null, sameDiffs, localOnly),
                    "matching non-excluded mods (plus excluded personal mod) must count as identical");

                List<ModDiff> missingDiffs = ModCatalog.Compare(hostMods, guestRoot, new[] { guestPlugins[0] });
                assert(!ModCatalog.AreModListsIdentical(true, null, missingDiffs, localOnly),
                    "missing host mod must fail identical check");

                File.WriteAllText(Path.Combine(guestRoot, "ModB.dll"), "mod-b-modified");
                List<ModDiff> changedDiffs = ModCatalog.Compare(hostMods, guestRoot, guestPlugins);
                assert(!ModCatalog.AreModListsIdentical(true, null, changedDiffs, localOnly),
                    "different mod build hash must fail identical check");

                File.WriteAllText(Path.Combine(guestRoot, "ModB.dll"), "mod-b-v1");
                File.WriteAllText(Path.Combine(guestRoot, "GuestOnly.dll"), "guest-only");
                var withExtra = guestPlugins.Concat(new[]
                {
                    new LoadedPlugin { Guid = "com.guest.only", Name = "GuestOnly", Version = "1.0.0", Location = Path.Combine(guestRoot, "GuestOnly.dll") },
                }).ToArray();
                List<string> extraLocal = ModCatalog.LocalOnly(hostMods, withExtra, excluded);
                assert(extraLocal.Count == 1 && !ModCatalog.AreModListsIdentical(true, null, sameDiffs, extraLocal),
                    "non-excluded guest-only mod must fail identical check");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });
    }

    private static bool CanReadWorldManifest(byte[] bytes)
    {
        try { JoinWorldManifest.Decode(bytes); return true; }
        catch (Exception e) when (e is IOException || e is InvalidDataException || e is ArgumentException) { return false; }
    }
}
