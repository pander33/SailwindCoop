using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyCanonicalRequiredModInventory()
    {
        using (var module = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var reader = module.MainModule.GetType("SailwindCoop.Sync.DedicatedModCapabilities").Methods.Single(m => m.Name == "ReadChainloaderPluginsCore");
            var manifest = module.MainModule.GetType("SailwindCoop.Sync.ModSync").Methods.Single(m => m.Name == "LoadedPlugins");
            Assert(manifest.Body.Instructions.Any(i => i.Operand is MethodReference call && call.FullName == reader.FullName),
                "Manifest and required-mod capabilities currently read separate inventories; a disabled Unity component can disappear only in the second one");
            Assert(reader.Body.Instructions.Any(i => i.Operand is FieldReference field && field.Name == "BehaviourEnabled"),
                "The common inventory reader must record component enabled state separately, rather than filtering the plugin row");
            var manifestHandler = module.MainModule.GetType("SailwindCoop.Sync.ModSync").Methods.Single(m => m.Name == "OnDedicatedManifest");
            Assert(!manifestHandler.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == "get_PluginInfos"),
                "Optional Sea Life settings must use the same loaded rows as the manifest, not query Chainloader again");
        }
        WithRuntimeAssembly(asm =>
        {
            const string boat = "com.nandbrew.boatcolors", fishing = "com.raddude.betterfishing", missing = "com.smoke.missing";
            Type type = asm.GetType("SailwindCoop.Sync.LoadedPlugin", true);
            var enabled = type.GetField("BehaviourEnabled", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert(enabled != null, "The inventory row must carry Unity component status separately from loaded metadata");
            object Row(string guid, string version, bool isEnabled)
            {
                object row = Activator.CreateInstance(type);
                type.GetField("Guid").SetValue(row, guid);
                type.GetField("Version").SetValue(row, version);
                enabled.SetValue(row, isEnabled);
                return row;
            }
            Array inventory = Array.CreateInstance(type, 2);
            inventory.SetValue(Row(boat, "0.2.2", false), 0);
            inventory.SetValue(Row(fishing, "1.7.2", false), 1);
            Type caps = asm.GetType("SailwindCoop.Sync.DedicatedModCapabilities", true);
            var fromPlugins = caps.GetMethod("FromPlugins", BindingFlags.Static | BindingFlags.Public);
            const ulong paint = 1UL << 9;
            Func<string, ulong, ulong> probe = (guid, seed) => guid == boat ? paint : seed;
            object[] rows = (object[])fromPlugins.Invoke(null, new object[] { inventory, null, probe });
            Assert(rows.Length == 2, "All genuinely loaded rows must be retained for exact requirements");
            var entry = rows[0].GetType();
            var guidField = entry.GetField("Guid");
            var versionField = entry.GetField("Version");
            var featureField = entry.GetField("FeatureFlags");
            object boatRow = rows.Single(r => (string)guidField.GetValue(r) == boat);
            object fishRow = rows.Single(r => (string)guidField.GetValue(r) == fishing);
            Assert((string)versionField.GetValue(boatRow) == "0.2.2" && (ulong)featureField.GetValue(boatRow) == paint,
                "A disabled MonoBehaviour with verified live Harmony integration must keep its exact metadata and live feature");
            Assert((ulong)featureField.GetValue(fishRow) == 0UL, "A disabled component without positive live proof must not get optimistic feature flags");
            Assert(!rows.Any(r => (string)guidField.GetValue(r) == missing), "The inventory must never invent a genuinely missing required mod");
        });
    }
}