using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Sync;

internal static partial class Program
{
    // Set to a folder of unpacked releases to check the adapters against the real DLLs.
    private const string VendorModsVariable = "SAILWIND_VENDOR_MODS";

    private class Letter { internal Letter(string id) { Id = id; } internal string Id { get; } }
    private sealed class OldRegistered : Letter { internal OldRegistered(string id) : base(id) { } }
    private sealed class OldAnonymous : Letter { internal OldAnonymous(string id) : base(id) { } }
    private static class OldRegisteredRegistry { internal static IReadOnlyList<OldRegistered> All { get; } = new[] { new OldRegistered("a"), new OldRegistered("b") }; }
    private static class OldAnonymousRegistry { internal static IReadOnlyList<OldAnonymous> All { get; } = new[] { new OldAnonymous("c") }; }
    private static class NewDefinitions
    {
        internal static IReadOnlyList<Letter> Registered { get; } = new[] { new Letter("a"), new Letter("b") };
        internal static IReadOnlyList<Letter> Anonymous { get; } = new[] { new Letter("c") };
    }
    private static class PostalFilter { private static int region = 2; internal static int Now => region; }
    private static class EoBoard
    {
        internal static int Region = 1, Flushes;
        internal static void Changed() => Flushes++;
    }

    private static void RunPostalKemyReleaseTests()
    {
        Test("Postal Expansion: both letter layouts find a letter by kind and id", () =>
        {
            var old = new Dictionary<string, Type>
            {
                ["RegisteredLetterMissionDefinition"] = typeof(OldRegistered), ["AnonymousLetterMissionDefinition"] = typeof(OldAnonymous),
                ["RegisteredLetterMissionRegistry"] = typeof(OldRegisteredRegistry), ["AnonymousLetterMissionRegistry"] = typeof(OldAnonymousRegistry),
                ["LetterMissionDefinition"] = typeof(Letter),
            };
            var current = new Dictionary<string, Type>
            {
                ["LetterMissionDefinition"] = typeof(Letter), ["LetterMissionDefinitions"] = typeof(NewDefinitions),
            };
            PostalLetterLayout Resolve(Dictionary<string, Type> types, List<string> missing) =>
                PostalLetterLayout.Resolve(name => types.TryGetValue(name, out var type) ? type : null, missing);
            foreach (var types in new[] { old, current })
            {
                var missing = new List<string>();
                var layout = Resolve(types, missing);
                Assert(layout != null && missing.Count == 0, "layout was not recognized: " + string.Join(", ", missing.ToArray()));
                Assert(PostalLetterLayout.IdOf(layout.Find(false, "b")) == "b" && PostalLetterLayout.IdOf(layout.Find(true, "c")) == "c", "letter not found");
                Assert(layout.Find(false, "c") == null && layout.Find(true, "a") == null && layout.Find(true, "") == null, "kinds must stay apart");
            }
            Assert(Resolve(old, new List<string>()).RegisteredDefinition == typeof(OldRegistered) &&
                Resolve(current, new List<string>()).RegisteredDefinition == typeof(Letter), "definition class of the layout");
            old.Remove("AnonymousLetterMissionRegistry");
            current.Remove("LetterMissionDefinitions");
            foreach (var types in new[] { old, current })
            {
                var missing = new List<string>();
                Assert(Resolve(types, missing) == null && missing.Count > 0, "an incomplete layout must name what is absent");
            }
        });

        Test("Postal Expansion: a crewmate's board ignores the simulator's own region filter", () =>
        {
            var choices = new List<PostalRegionChoice>
            {
                PostalRegionChoice.Create(typeof(PostalFilter), "region"), PostalRegionChoice.Create(typeof(EoBoard), "Region", "Changed"),
            };
            Assert(choices.All(c => c != null), "filters not bound");
            EoBoard.Flushes = 0;
            int seen = PostalRegionChoice.Lifted(choices, () => PostalFilter.Now * 10 + EoBoard.Region);
            Assert(seen == -11 && PostalFilter.Now == 2 && EoBoard.Region == 1 && EoBoard.Flushes == 2, "the filter is lifted only for the build");
            bool threw = false;
            try { PostalRegionChoice.Lifted<int>(choices, () => throw new InvalidOperationException()); }
            catch (InvalidOperationException) { threw = true; }
            Assert(threw && PostalFilter.Now == 2 && EoBoard.Region == 1, "a failed build must restore the filter");
            EoBoard.Region = -1; EoBoard.Flushes = 0;
            PostalRegionChoice.Lifted(choices, () => 0);
            Assert(EoBoard.Flushes == 0, "no filter, no cache flush");
            Assert(PostalRegionChoice.Create(null, "region") == null && PostalRegionChoice.Create(typeof(EoBoard), "Region", "Gone") == null,
                "an unknown filter is left alone");
        });

        Test("Postal Expansion: Harmony resolves the board postfix with only the UI instance", () => WithRuntimeAssembly(asm =>
        {
            const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
            var compat = asm.GetType("SailwindCoop.Sync.PostalExpansionCompat", true);
            // Use the adapter's own factory and the game's HarmonyX, not GetMethod with a signature:
            // a name-only lookup can reject multiple overloads before the hook is ever installed.
            var hook = (HarmonyMethod)compat.GetMethod("Callback", hidden).Invoke(null, new object[] { "BoardChanged" });
            var ui = Assembly.Load("Assembly-CSharp").GetType("MissionListUI", true);
            var expected = compat.GetMethod("BoardChanged", hidden, null, new[] { ui }, null);
            Assert(expected != null && hook.method == expected && hook.method.GetParameters()[0].Name == "__instance" &&
                hook.after.Contains("com.DogEggz.postalexpansion"), "wrong board hook signature or vendor patch order");
        }));

        string vendor = Environment.GetEnvironmentVariable(VendorModsVariable);
        if (string.IsNullOrEmpty(vendor))
        {
            Console.WriteLine("SKIP released Postal Expansion and Kemy checks: " + VendorModsVariable + " is not set");
            return;
        }
        foreach (string path in Directory.GetFiles(vendor, "PostalExpansion.dll", SearchOption.AllDirectories))
            Test("Released Postal Expansion binds: " + path.Substring(vendor.Length), () => VerifyPostalRelease(path));
        foreach (string path in Directory.GetFiles(vendor, "KemyFurniture.dll", SearchOption.AllDirectories))
            Test("Released Kemy Furniture qualifies: " + path.Substring(vendor.Length), () => VerifyKemyRelease(path));
    }

    private static void VerifyPostalRelease(string path) => WithRuntimeAssembly(asm =>
    {
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var vendor = Assembly.Load(File.ReadAllBytes(path));
        var compat = asm.GetType("SailwindCoop.Sync.PostalExpansionCompat", true);
        var missing = new List<string>();
        var layoutType = asm.GetType("SailwindCoop.Sync.PostalLetterLayout", true);
        var layout = layoutType.GetMethod("Resolve", hidden).Invoke(null, new object[]
            { (Func<string, Type>)(name => vendor.GetType("PostalExpansion." + name)), missing });
        Assert(layout != null, "letters: " + string.Join(", ", missing.ToArray()));
        compat.GetMethod("Bind", hidden).Invoke(null, new object[] { vendor });
        var absent = ((IEnumerable)compat.GetField("_missing", hidden).GetValue(null)).Cast<string>().ToArray();
        Assert(absent.Length == 0, "missing: " + string.Join(", ", absent));
        Assert((vendor.GetType("PostalExpansion.PostalItemKinds") != null) ==
            (compat.GetField("_goodJoining", hidden).GetValue(null) != null), "a parcel cannot be given its mail kind");
        // Resolve the production catalog against the real game and vendor assemblies. Only
        // detouring the resolved methods is replaced: their native Unity calls need the game.
        var captured = new List<string>();
        void Record(string kind, MethodInfo target, HarmonyMethod hook) =>
            captured.Add(target.DeclaringType.Name + "." + target.Name + "(" +
                string.Join(",", target.GetParameters().Select(p => p.ParameterType.Name)) + ") " + kind + " " + hook.method.Name);
        var sync = compat.GetField("_syncEnabled", hidden);
        sync.SetValue(null, true); // Init enables sync after the Bind above has no missing members.
        compat.GetMethod("RegisterHooks", hidden).Invoke(null, new object[] {
            (Action<MethodInfo, HarmonyMethod>)((target, hook) => Record("postfix", target, hook)),
            (Action<MethodInfo, HarmonyMethod>)((target, hook) => Record("prefix", target, hook)),
            (Action<MethodInfo, HarmonyMethod, HarmonyMethod>)((target, prefix, finalizer) => { Record("prefix", target, prefix); Record("finalizer", target, finalizer); }) });
        Assert((bool)sync.GetValue(null) && captured.Count == 8 && new HashSet<string>(captured).SetEquals(new[] {
            "MissionListUI.EnablePortMissionUI(Mission[],Transform,PortDude) postfix BoardChanged",
            "MissionListUI.ResetPage() postfix BoardChanged",
            "MissionListUI.ChangePage(Int32) postfix BoardChanged",
            "MissionDetailsUI.ClickButton() postfix OfferClicked",
            "Good.Deliver() prefix BeforeLetterDelivery",
            "LetterDeliveryArea.TryDeliver() prefix BeforeDropOff",
            "PostalMissionUi.GetAvailableMissions(Port,PostalMissionTab) prefix BeginPostalPriceScope",
            "PostalMissionUi.GetAvailableMissions(Port,PostalMissionTab) finalizer EndPostalPriceScope",
        }), "incomplete Postal hooks: " + string.Join("; ", captured));
        foreach (bool anonymous in new[] { false, true })
        {
            var property = (PropertyInfo)layoutType.GetField(anonymous ? "_anonymous" : "_registered", hidden).GetValue(layout);
            var list = (IEnumerable)property.GetValue(null, null);
            var ids = list.Cast<object>().Select(d => (string)layoutType.GetMethod("IdOf", hidden).Invoke(null, new[] { d })).ToArray();
            Assert(ids.Length > 0 && ids.All(id => !string.IsNullOrEmpty(id) &&
                layoutType.GetMethod("Find", hidden).Invoke(layout, new object[] { anonymous, id }) != null), "letters cannot be found by id");
        }
    });

    private static void VerifyKemyRelease(string path) => WithRuntimeAssembly(asm =>
    {
        var vendor = Assembly.Load(File.ReadAllBytes(path)); // LoadFrom returns the first of two releases that share an identity.
        var plugin = Mono.Cecil.ModuleDefinition.ReadModule(path).GetType("KemyFurniture.FurniturePlugin").CustomAttributes
            .Single(a => a.AttributeType.Name == "BepInPlugin");
        var version = new Version((string)plugin.ConstructorArguments[2].Value);
        Assert(KemyShopMeshContract.IsReleasedBuild(version, vendor.ManifestModule.ModuleVersionId, path), version + " does not have a usable installed DLL");
        // Admission no longer pins third-party release numbers or MVIDs. The bundle and actual
        // shop method shape below still have to qualify, regardless of the advertised version.
        Assert(KemyShopMeshContract.IsReleasedBuild(new Version(1, 8, 9), Guid.Empty, path), "do not gate on a hardcoded release");
        Assert(!KemyShopMeshContract.IsReleasedBuild(null, Guid.Empty, path) &&
            !KemyShopMeshContract.IsReleasedBuild(version, Guid.Empty, path + ".not-installed"), "an installed version and DLL are required");
        Assert(KemyPublishedContent.MatchesSiblingBundle(path), "asset bundle");
        var spawner = AccessTools.Method(vendor.GetType("KemyFurniture.ShopStallInjection"), "CreateShopItemSpawner");
        var parameters = spawner.GetParameters();
        Assert(KemyShopMeshContract.TryUseSharedMesh(PatchProcessor.GetOriginalInstructions(spawner), parameters[4].ParameterType,
            AccessTools.TypeByName("UnityEngine.MeshFilter"), out _), "shop mesh copy layout");
    });
}
