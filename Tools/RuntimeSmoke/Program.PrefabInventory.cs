using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;
using Row = SailwindCoop.Sync.PrefabInventoryBuilder.Row;

internal static partial class Program
{
    private sealed class FakeTemplate
    {
        internal bool Alive = true;
    }

    private static void VerifyAuditedSailCollisionFix()
    {
        string vendor = Environment.GetEnvironmentVariable(VendorModsVariable);
        if (string.IsNullOrEmpty(vendor))
        {
            Console.WriteLine("SKIP audited Sail Collision Fix release: " + VendorModsVariable + " is not set");
            return;
        }
        bool verified = false;
        foreach (string path in System.IO.Directory.GetFiles(vendor, "SailCollisionFix.dll", System.IO.SearchOption.AllDirectories))
        {
            using var dll = AssemblyDefinition.ReadAssembly(path);
            var plugin = dll.MainModule.Types.SingleOrDefault(t => t.FullName == "SailCollisionFix.Main");
            var metadata = plugin?.CustomAttributes.SingleOrDefault(a => a.AttributeType.FullName == "BepInEx.BepInPlugin");
            if (metadata == null || (string)metadata.ConstructorArguments[0].Value != "com.nandbrew.sailcollisionfix" ||
                (string)metadata.ConstructorArguments[2].Value != "1.1.3") continue;
            using var sha = System.Security.Cryptography.SHA256.Create();
            string hash = BitConverter.ToString(sha.ComputeHash(System.IO.File.ReadAllBytes(path))).Replace("-", "");
            Assert(hash == "2BCDD00CBE277772B99AE0FFD82AFD693C8C61CD6CD4C9E5E8775BE0AF5DD523", "same version is not the audited release binary");
            var types = dll.MainModule.Types.Where(t => t.Name != "<Module>").ToArray();
            Assert(types.Select(t => t.FullName).SequenceEqual(new[] { "SailCollisionFix.Patches", "SailCollisionFix.Main" }) &&
                types.All(t => !t.HasNestedTypes) && dll.MainModule.Resources.Count == 0,
                "audited assembly contains no helper, deferred registration or resource payload");
            Assert(types.SelectMany(t => t.Methods).Select(m => m.Name).SequenceEqual(new[]
                { "SailsCollisionPatch", "SailObstructionPatch", "SailAnglesPatch", "Awake", ".ctor" }),
                "audited release consists only of three conditional native sail checks and initialization");
            Assert(!types.SelectMany(t => t.Methods).Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
                .Any(i => i.Operand is MemberReference member && (member.FullName.Contains("PrefabsDirectory") ||
                    member.FullName.Contains("SaveablePrefab") || member.FullName.Contains("ModAPI") ||
                    member.FullName.Contains("AssetBundle") || member.FullName.Contains("System.Reflection.MethodInfo"))),
                "audited release has no native prefab registration or resource/reflection loader path");
            verified = true;
            Console.WriteLine("Verified audited Sail Collision Fix 1.1.3 byte hash and complete method inventory: " + hash);
        }
        if (!verified) Console.WriteLine("SKIP audited Sail Collision Fix 1.1.3 release: not present in supplied vendor folder");
    }

    private static void VerifyPrefabInventory()
    {
        VerifyAuditedSailCollisionFix();
        var components = new[] { "com.app24.sailwindmoddinghelper", "radio", "Radio" };
        var patches = new[] { "patch" };
        Assert(PrefabInventoryBuilder.Owner("registered", components, patches) == "registered", "registry wins");
        Assert(PrefabInventoryBuilder.Owner(null, components, patches) == "radio", "specific assembly wins over helper");
        Assert(PrefabInventoryBuilder.Owner("", Array.Empty<string>(), patches) == "patch", "unique patch owner");
        Assert(PrefabInventoryBuilder.Owner("", Array.Empty<string>(), new[] { "p", "q" }) == "", "ambiguous patch remains unknown");
        Assert(PrefabInventoryBuilder.Owner("", Array.Empty<string>(), new[] { "com.raddude.betterfishing", "com.kemy.kemyfurniture" }, "com.raddude.betterfishing") == "com.raddude.betterfishing",
            "observed patch writer resolves plain ShipItem slot under multiple patchers");
        Assert(PrefabInventoryBuilder.Owner("registered", components, new[] { "p", "q" }, "observed") == "registered", "registry still wins over observed");
        Assert(PrefabInventoryBuilder.Owner("", components, new[] { "p", "q" }, "observed") == "radio", "specific component assembly wins over observed");
        Assert(PrefabInventoryBuilder.Owner("", Array.Empty<string>(), patches, "com.app24.sailwindmoddinghelper") == "patch", "helper observed owner ignored");
        Assert(PrefabInventoryBuilder.Owner("", Array.Empty<string>(), patches, PrefabInventoryBuilder.CoopPluginGuid) == "patch", "coop observed owner ignored");
        Assert(PrefabInventoryBuilder.Owner(null, null, new[] { null, " radio ", "Radio" }) == "radio" &&
            PrefabInventoryBuilder.Owner(null, null, null) == "", "missing metadata and padded plugin IDs");

        VerifyResolvePatchOwner();
        VerifyPrefabPatchObserverState();
        VerifyPrefabsDirectoryObserverWiring();

        var rows = new[] {
            new Row { Slot = 53, SavedId = 901, Name = "vanilla tweak", Owner = "camera" },
            new Row { Slot = 43054, SavedId = 43054, Component = "Speaker", Name = "Speaker", Owner = "Radio" },
            new Row { Slot = 43052, SavedId = 43052, Component = "Radio", Name = "Radio", Owner = "radio", OwnerName = "Sailwind Radio" },
            new Row { Slot = 65535, SavedId = 65535, Name = "Clone" }
        };
        var groups = PrefabInventoryBuilder.Build(rows, id => id == 53);
        Assert(groups.Length == 2 && groups[0].PrefabIndices.SequenceEqual(new ushort[] { 43052, 43054 }) &&
            groups[1].OwnerGuid == "" && groups[1].SampleItemName == "Clone", "tweaked native skipped, unknown retained");
        ulong Digest() => PrefabInventoryBuilder.Build(rows.Reverse(), id => id == 53)[0].CatalogDigest;
        Assert(Digest() == groups[0].CatalogDigest, "digest depends on slot order only");
        Assert(PrefabInventoryBuilder.Matches(groups, PrefabInventoryBuilder.Build(rows.Reverse(), id => id == 53)) &&
            !PrefabInventoryBuilder.Matches(groups, groups.Take(1).ToArray()), "reconnect on changed title-scene inventory");
        rows[1].SavedId++;
        Assert(Digest() != groups[0].CatalogDigest, "different saved IDs");
        rows[1].SavedId--;
        rows[2].Name += " B";
        Assert(Digest() != groups[0].CatalogDigest, "different asset packs");
        rows[2].OwnerName = new string('a', 63) + "📻";
        var changed = PrefabInventoryBuilder.Build(rows, id => id == 53);
        Assert(changed[0].OwnerName.Length == 63 && !PrefabInventoryBuilder.Matches(groups, changed),
            "labels preserve surrogate pairs and a changed digest invalidates the offer");
    }

    private static void VerifyCanonicalPrefabAliases()
    {
        const string owner = "com.vikingdmike.adornosmod";
        var directory = new FakeTemplate[23551];
        var savedIds = new Dictionary<int, int>();
        for (int id = 23400; id < 23438; id++) { directory[id] = new FakeTemplate(); savedIds[id] = id; }
        for (int id = 23530; id <= 23550; id++) { directory[id] = new FakeTemplate(); savedIds[id] = id; }

        bool IsAlias(int slot, int savedId) => PrefabInventoryBuilder.IsCanonicalAlias(directory, slot, savedId);
        SailwindCoop.Net.ClientPrefabGroup[] Scan() => PrefabInventoryBuilder.Build(savedIds
            .Where(p => directory[p.Key] != null && !IsAlias(p.Key, p.Value))
            .Select(p => new Row { Slot = p.Key, SavedId = p.Value, Owner = owner, Name = "Item " + p.Value, Component = "AdornoItem" }), _ => false);

        var title = Scan();
        Assert(title.Single().PrefabIndices.Length == 59, "title catalog contains 59 distinct saved item IDs");
        // Keepsakes 1.3.1 RegistrarAntiguos installs these exact 21 shared-object aliases before LoadGame.
        for (int id = 20530; id <= 20550; id++) { directory[id] = directory[id + 3000]; savedIds[id] = id + 3000; }
        var gameplay = Scan();
        Assert(PrefabInventoryBuilder.Matches(title, gameplay) && gameplay.Single().PrefabIndices.Length == 59 &&
            !gameplay.Single().PrefabIndices.Contains((ushort)20530) && gameplay.Single().PrefabIndices.Contains((ushort)23530),
            "legacy exact aliases must leave the title/gameplay admission catalog unchanged and canonical-only");
        Assert(IsAlias(20530, 23530) && !IsAlias(23530, 23530) && !IsAlias(20530, 0) &&
            !IsAlias(20530, 65536) && !IsAlias(20530, 23529), "alias proof requires a different, present, valid canonical slot");

        // Matching metadata without the same template is not proof; neither is a missing canonical slot.
        directory[20530] = new FakeTemplate();
        Assert(!IsAlias(20530, 23530) && Scan().Single().PrefabIndices.Contains((ushort)20530) &&
            !PrefabInventoryBuilder.Matches(title, Scan()), "distinct template remains in strict admission");
        directory[20530] = directory[23530];
        directory[23530] = null;
        Assert(!IsAlias(20530, 23530) && Scan().Single().PrefabIndices.Contains((ushort)20530),
            "a missing canonical template never proves an alias");
        directory[23000] = new FakeTemplate(); savedIds[23000] = 23000;
        Assert(Scan().Single().PrefabIndices.Contains((ushort)23000), "genuine new late prefab remains visible to strict admission");

        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        bool CallsProof(string type, string method) => plugin.MainModule.GetType(type).Methods.Single(m => m.Name == method).Body.Instructions.Any(i =>
            i.Operand is MethodReference call && call.Name == "IsCanonicalAlias" && call.DeclaringType.Name == "PrefabInventoryBuilder");
        Assert(CallsProof("SailwindCoop.Sync.ClientPrefabScanner", "Scan") &&
            CallsProof("SailwindCoop.Runtime.DedicatedClientSession", "CheckLatePrefabs") &&
            !CallsProof("SailwindCoop.Runtime.DedicatedClientSession", "CanPublishPrefab"),
            "scanner and late diagnostics share exact alias proof; publication must not admit alias IDs");
    }

    private static void VerifyResolvePatchOwner()
    {
        var installed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["com.nandbrew.Windicators"] = "com.nandbrew.Windicators",
            ["com.kemy.kemyfurniture"] = "com.kemy.kemyfurniture",
            ["com.pack.modA"] = "com.pack.modA",
            ["com.pack.modB"] = "com.pack.modB",
            ["com.pack.modC"] = "com.pack.modC",
        };
        string Resolve(string guid) => installed.TryGetValue(guid, out string canonical) ? canonical : "";

        Assert(PrefabInventoryBuilder.ResolvePatchOwner(
            new[] { "com.nandbrew.Windicators" }, "arbitrary.harmony.id", Resolve) == "com.nandbrew.Windicators",
            "single-plugin assembly wins even when Harmony ID differs");
        Assert(PrefabInventoryBuilder.ResolvePatchOwner(
            new[] { "com.pack.modA", "com.pack.modB", "com.pack.modC" }, "com.pack.modc", Resolve) == "com.pack.modC",
            "multi-plugin assembly resolves member plugin case-insensitively without truncating candidates");
        Assert(PrefabInventoryBuilder.ResolvePatchOwner(
            new[] { "com.pack.modA", "com.pack.modB" }, "com.kemy.kemyfurniture", Resolve) == "",
            "multi-plugin assembly rejects unrelated plugin GUID instead of cross-blaming");
        Assert(PrefabInventoryBuilder.ResolvePatchOwner(
            Array.Empty<string>(), "com.nandbrew.windicators", Resolve) == "com.nandbrew.Windicators",
            "non-plugin helper DLL resolves canonical plugin GUID case-insensitively");
        Assert(PrefabInventoryBuilder.ResolvePatchOwner(
            new[] { PrefabInventoryBuilder.ModdingHelperGuid }, PrefabInventoryBuilder.ModdingHelperGuid, Resolve) == "" &&
            PrefabInventoryBuilder.ResolvePatchOwner(
                Array.Empty<string>(), PrefabInventoryBuilder.CoopPluginGuid, Resolve) == "",
            "modding helper and coop GUIDs are ignored as patch owners");
    }

    private static void VerifyPrefabPatchObserverState()
    {
        var state = new PrefabPatchObserverState<string, FakeTemplate>(
            t => t != null && t.Alive,
            (a, b) => a != null && b != null && a.Alive && b.Alive && ReferenceEquals(a, b));
        Func<int, bool> isVanilla = id => id == 53;

        Assert(state.RegisterMethodOwner("Outer.StartPostfix", "com.mod.outer"), "outer method registered");
        Assert(state.RegisterMethodOwner("Inner.PopulatePrefix", "com.mod.inner"), "inner method registered");

        var dir = new FakeTemplate[810];
        var vanilla = new FakeTemplate();
        var outerPre = new FakeTemplate();
        var innerItem = new FakeTemplate();
        var outerPost = new FakeTemplate();
        dir[53] = vanilla;

        // Nested execution: outer writes slot 801, calls PopulateShipItems (inner writes 802),
        // then outer writes 803. Outer finalizer must NOT overwrite inner's claim on 802.
        var outerFrame = state.BeginFrame(dir, directoryPresent: true, isVanilla);
        dir[801] = outerPre;
        var innerFrame = state.BeginFrame(dir, directoryPresent: true, isVanilla);
        dir[802] = innerItem;
        state.EndFrame(innerFrame, "Inner.PopulatePrefix", dir, isVanilla);
        dir[803] = outerPost;
        state.EndFrame(outerFrame, "Outer.StartPostfix", dir, isVanilla);

        Assert(state.ObservedOwner(53, vanilla) == null, "vanilla slot is ignored");
        Assert(state.ObservedOwner(801, outerPre) == "com.mod.outer", "outer pre-nested slot keeps outer owner");
        Assert(state.ObservedOwner(802, innerItem) == "com.mod.inner", "nested inner slot is not overwritten by outer finalizer");
        Assert(state.ObservedOwner(803, outerPost) == "com.mod.outer", "outer post-nested slot gets outer owner");

        // Null baseline (directoryPresent == false) must abort cleanly and never steal existing slots.
        state.RegisterMethodOwner("Early.Prefix", "com.mod.early");
        var missingDirFrame = state.BeginFrame(null, directoryPresent: false, isVanilla);
        Assert(missingDirFrame == null, "missing ActiveDirectory produces null frame");
        state.EndFrame(missingDirFrame, "Early.Prefix", dir, isVanilla);
        Assert(state.ObservedOwner(801, outerPre) == "com.mod.outer" &&
            state.ObservedOwner(802, innerItem) == "com.mod.inner",
            "null baseline frame must not steal existing slots");

        // Present ActiveDirectory with initially null array creates an empty baseline and captures new writes.
        var nullArrayFrame = state.BeginFrame(null, directoryPresent: true, isVanilla);
        Assert(nullArrayFrame != null, "present ActiveDirectory with null array still creates empty baseline");
        var createdDir = new FakeTemplate[810];
        var createdItem = new FakeTemplate();
        createdDir[804] = createdItem;
        state.EndFrame(nullArrayFrame, "Early.Prefix", createdDir, isVanilla);
        Assert(state.ObservedOwner(804, createdItem) == "com.mod.early",
            "empty baseline captures slots allocated when directory array starts null");

        // Conflicting owners on a shared MethodBase demote it to ambiguous ("") and hide its writes from outer frames.
        Assert(state.RegisterMethodOwner("Shared.Prefix", "com.mod.one"), "first shared owner registered");
        Assert(!state.RegisterMethodOwner("Shared.Prefix", "com.mod.two") &&
            state.MethodOwner("Shared.Prefix") == "", "conflicting shared method owner demoted to ambiguous");
        var sharedItem = new FakeTemplate();
        var outer2 = state.BeginFrame(dir, directoryPresent: true, isVanilla);
        var sharedFrame = state.BeginFrame(dir, directoryPresent: true, isVanilla);
        dir[805] = sharedItem;
        state.EndFrame(sharedFrame, "Shared.Prefix", dir, isVanilla);
        state.EndFrame(outer2, "Outer.StartPostfix", dir, isVanilla);
        Assert(state.ObservedOwner(805, sharedItem) == "",
            "ambiguous shared inner patch leaves slot unattributed and prevents outer patch from claiming it");

        // Destroyed Unity-style templates must never match ObservedOwner (including null == destroyed).
        outerPre.Alive = false;
        Assert(state.ObservedOwner(801, outerPre) == null && state.ObservedOwner(801, null) == null,
            "destroyed or null template never matches ObservedOwner");

        // Scene-reload restore records surviving owner cleanly.
        var restored = new FakeTemplate();
        state.SetObservedOwner(806, restored, "com.raddude.betterfishing");
        Assert(state.ObservedOwner(806, restored) == "com.raddude.betterfishing",
            "SetObservedOwner restores surviving prefab attribution");
    }

    private sealed class FakePrefabDirectory
    {
        internal FakeTemplate[] Slots = new FakeTemplate[3];
    }

    private static void TestUnknownPatchMaskAndEarlyStart()
    {
        var state = new PrefabPatchObserverState<string, FakeTemplate>(t => t != null && t.Alive, null);
        Assert(state.MethodOwner("missing") == null, "unregistered methods have no owner record");
        foreach (string unknown in new[] { "", "  ", null, "B" })
        {
            foreach (bool unknownFirst in new[] { true, false })
            {
                string method = "Populate" + unknownFirst + ":" + (unknown ?? "null");
                Assert(state.RegisterMethodOwner(method, unknownFirst ? unknown : "A") &&
                    !state.RegisterMethodOwner(method, unknownFirst ? "A" : unknown) &&
                    !state.RegisterMethodOwner(method, "A") && state.MethodOwner(method) == "",
                    "a shared method stays ambiguous regardless of registration order");
            }
        }
        state.RegisterMethodOwner("Start", "A");
        state.RegisterMethodOwner("Start", " a ");
        Assert(state.MethodOwner("Start") == "A", "case-only duplicates preserve the original GUID");
        var current = new FakePrefabDirectory();
        var stale = new FakePrefabDirectory();
        Action<object, FakePrefabDirectory> typed = (other, directory) => { };
        Action<object> untyped = other => { };
        FakePrefabDirectory Resolve(Delegate patch, FakePrefabDirectory singleton, params object[] args) =>
            PrefabPatchObserverState<string, FakeTemplate>.ResolveDirectory(patch.Method, args, singleton,
                candidate => ReferenceEquals(candidate, current));
        Assert(Resolve(untyped, null, current) == null && Resolve(untyped, stale, current) == null &&
            Resolve(untyped, current, stale) == current && Resolve(typed, current, stale, null) == null &&
            Resolve(typed, stale, stale, current) == current,
            "only a declared directory argument or a live matching singleton may supply the baseline");
        var early = Resolve(typed, null, stale, current);
        Assert(early == current, "Start prefix before singleton assignment uses the declared argument");
        var outer = state.BeginFrame(early.Slots, true, null, early);
        early.Slots[1] = new FakeTemplate();
        state.RegisterMethodOwner("Populate", " ");
        var inner = state.BeginFrame(early.Slots, true, null, early);
        Array.Resize(ref early.Slots, 5);
        early.Slots[3] = new FakeTemplate();
        var slots = ((FakePrefabDirectory)inner.Directory).Slots;
        state.EndFrame(inner, "Populate", slots, null);
        state.EndFrame(outer, "Start", ((FakePrefabDirectory)outer.Directory).Slots, null);
        var patches = new[] { "A" };
        string observed = state.ObservedOwner(3, slots[3]);
        Assert(state.ObservedOwner(1, slots[1]) == "A" && observed == "" &&
            PrefabInventoryBuilder.Owner(null, null, patches, observed) == "" &&
            PrefabInventoryBuilder.Owner(null, null, patches, state.ObservedOwner(3, new FakeTemplate())) == "A",
            "unknown nested writes mask only the exact slot and template even with one remaining patch owner");
        Assert(PrefabInventoryBuilder.Owner("API", new[] { "C" }, patches, observed) == "API" &&
            PrefabInventoryBuilder.Owner(null, new[] { "C" }, patches, observed) == "C",
            "exact binding and unambiguous component take precedence over a masked write");

        var failed = state.BeginFrame(slots, true, null);
        state.MarkActiveFramesAmbiguous();
        slots[2] = new FakeTemplate();
        state.EndFrame(failed, "Start", slots, null);
        Assert(state.ObservedOwner(2, slots[2]) == "", "failed nested detour cannot give a slot to the outer patch");
        var enclosing = state.BeginFrame(slots, true, null);
        var throwing = state.BeginFrame(slots, true, null);
        slots[4] = new FakeTemplate();
        try { state.EndFrame(throwing, "Populate", slots, _ => throw new InvalidOperationException()); }
        catch (InvalidOperationException) { }
        state.EndFrame(enclosing, "Start", slots, null);
        Assert(state.ObservedOwner(4, slots[4]) == "", "failed observation masks the enclosing writer");
        var next = state.BeginFrame(slots, true, null);
        slots[4] = new FakeTemplate();
        state.EndFrame(next, "Start", slots, null);
        Assert(state.ObservedOwner(4, slots[4]) == "A" && !throwing.Baseline.ContainsKey(4),
            "a throwing frame is removed and cannot participate in subsequent observations");

        var reloaded = new PrefabPatchObserverState<string, FakeTemplate>(t => t != null && t.Alive, null);
        reloaded.SetObservedOwner(3, slots[3], observed);
        slots[2] = slots[3];
        var plan = System.Reflection.Assembly.LoadFrom(ItemReliabilityTests.PluginPath())
            .GetType("SailwindCoop.Sync.PrefabsDirectoryPatches", true)
            .GetMethod("PlanThirdPartyRestore", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        var restored = (int[])plan.Invoke(null, new object[] {
            new[] { 1, 2, 3, 4 },
            (Func<int, bool>)(id => !PrefabInventoryBuilder.IsCanonicalAlias(slots, id, id == 2 ? 3 : id)),
            (Func<int, bool>)(id => id == 1), (Func<int, bool>)(id => id != 4)
        });
        Assert(restored.SequenceEqual(new[] { 3 }) && reloaded.ObservedOwner(3, slots[3]) == "",
            "reload preserves the ambiguous item and excludes managed, alias and occupied slots");
    }

    private static void VerifyPrefabsDirectoryObserverWiring()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var patches = plugin.MainModule.GetType("SailwindCoop.Sync.PrefabsDirectoryPatches");
        static List<string> CallNames(MethodDefinition method) =>
            method.Body.Instructions.Where(i => i.Operand is MethodReference)
                .Select(i => ((MethodReference)i.Operand).Name).ToList();

        var apply = patches.Methods.Single(m => m.Name == "Apply");
        Assert(CallNames(apply).Contains("add_sceneLoaded") && CallNames(apply).Contains("AttachPrefabPatchObservers") &&
            CallNames(patches.Methods.Single(m => m.Name == "OnSceneLoaded")).Contains("AttachPrefabPatchObservers"),
            "PrefabsDirectoryPatches.Apply must subscribe SceneManager.sceneLoaded to attach observers before Start");

        var attach = patches.Methods.Single(m => m.Name == "AttachPrefabPatchObservers");
        var attachCalls = CallNames(attach);
        int resolveIdx = attachCalls.IndexOf("ResolvePatchOwner");
        int patchIdx = attachCalls.IndexOf("Patch");
        Assert(resolveIdx >= 0 && patchIdx > resolveIdx &&
            attachCalls.Contains("RegisterMethodOwner") && attachCalls.Contains("CreateProcessor"),
            "AttachPrefabPatchObservers must resolve owner before patching, track shared methods, and refresh target wrappers");

        var prefix = patches.Methods.Single(m => m.Name == "OnModPrefabPatchPrefix");
        var finalizer = patches.Methods.Single(m => m.Name == "OnModPrefabPatchFinalizer");
        Assert(CallNames(prefix).Contains("BeginFrame") && CallNames(prefix).Contains("ResolveDirectory") &&
            CallNames(finalizer).Contains("EndFrame") && finalizer.ReturnType.FullName == "System.Exception" &&
            !finalizer.Body.Instructions.Any(i => i.Operand is FieldReference field && field.Name == "instance"),
            "observer prefix/finalizer must delegate frame/null-baseline/nesting tracking to PrefabPatchObserverState");
        var capture = patches.Methods.Single(m => m.Name == "CaptureThirdPartyPrefabsBeforeSceneReload");
        Assert(!patches.Fields.Any(f => f.Name == "NativeSlots") && CallNames(capture).Contains("get_Items") &&
            CallNames(capture).Contains("IsManagedIndex"), "early Start writes are filtered by catalog and managed IDs");
    }
}
