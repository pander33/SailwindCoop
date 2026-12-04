using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class ScrambledSeasCompat
    {
        internal const string SaveKey = "ScrambledSeas";
        internal static bool Ready { get; private set; }

        private static ConfigFile _config;
        private static ConfigEntry<bool> _external, _exportJson;
        private static FieldInfo _setupRan, _regions, _marketVisited, _boats, _recoveryPorts;
        private static MethodInfo _readDefinitions, _defaultDefinitions;
        private static PropertyInfo _regionIndex, _regionName, _bottomPlane, _regionIslands;
        private static string _regionPath, _worldRegionFingerprint;
        private static SaveLoadManager _world;

        internal static string WorldRegionFingerprint => _world == SaveLoadManager.instance ? _worldRegionFingerprint : null;

        internal static void Apply(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue(ModCatalog.ScrambledSeasGuid, out var info) || info?.Instance == null) return;
            var assembly = info.Instance.GetType().Assembly;
            var scrambler = assembly.GetType("ScrambledSeas.WorldScrambler", true);
            var files = assembly.GetType("ScrambledSeas.SaveFileHelper", true);
            var loadPatch = assembly.GetType("ScrambledSeas.Patches+LoadGamePatch", true);

            var load = StaticMethod(loadPatch, "Postfix", Type.EmptyTypes);
            var export = StaticMethod(files, "SaveCoordsToJSON", new[] { typeof(string) });
            var move = StaticMethod(scrambler, "Move", Type.EmptyTypes);
            var scramble = StaticMethod(scrambler, "Scramble", Type.EmptyTypes);
            _setupRan = StaticField<bool>(scrambler, "setupRan");
            _regions = StaticField<Dictionary<int, Region>>(scrambler, "regions");
            _marketVisited = StaticField<Dictionary<int, bool>>(scrambler, "marketVisited");
            _boats = StaticField<List<PurchasableBoat>>(scrambler, "boatArray");
            _recoveryPorts = StaticField<List<RecoveryPort>>(scrambler, "recoveryArray");
            var definition = assembly.GetType("ScrambledSeas.RegionDefinition", true);
            _regionIndex = RegionProperty<int>(definition, "index");
            _regionName = RegionProperty<string>(definition, "objectName");
            _bottomPlane = RegionProperty<string>(definition, "bottomPlane");
            _regionIslands = RegionProperty<List<int>>(definition, "islands");
            _readDefinitions = AccessTools.DeclaredMethod(scrambler, "ReadRegionDefs", new[] { typeof(string) });
            _defaultDefinitions = AccessTools.DeclaredMethod(scrambler, "GenerateDefs", Type.EmptyTypes);
            if (_readDefinitions == null || _defaultDefinitions == null)
                throw new MissingMethodException(scrambler.FullName, "region definition loaders");
            _regionPath = Path.Combine(Path.GetDirectoryName(info.Location), ModCatalog.RegionsKey);
            _config = info.Instance.Config;
            var externalKey = new ConfigDefinition("Settings", "ExternalSave");
            var exportKey = new ConfigDefinition("Settings", "saveCoordsToJSON");
            if (!_config.TryGetEntry(externalKey, out _external) || !_config.TryGetEntry(exportKey, out _exportJson))
                throw new InvalidOperationException("Scrambled Seas export settings were not found");

            harmony.Patch(load, prefix: Callback(nameof(BeforeLoad)), finalizer: Callback(nameof(AfterLoad)));
            harmony.Patch(export, prefix: Callback(nameof(AllowExport)));
            harmony.Patch(move, prefix: Callback(nameof(RefreshWorld)));
            harmony.Patch(scramble, prefix: Callback(nameof(RefreshWorld)));
            Ready = true;
            PatchHealth.Report("Scrambled Seas", 4, 4);
        }

        private static HarmonyMethod Callback(string name) => new HarmonyMethod(typeof(ScrambledSeasCompat), name);

        private static MethodInfo StaticMethod(Type type, string name, Type[] parameters)
        {
            var method = AccessTools.DeclaredMethod(type, name, parameters);
            if (method == null || !method.IsStatic || method.ReturnType != typeof(void))
                throw new MissingMethodException(type.FullName, name);
            return method;
        }

        private static FieldInfo StaticField<T>(Type type, string name)
        {
            var field = AccessTools.DeclaredField(type, name);
            if (field == null || !field.IsStatic || field.FieldType != typeof(T))
                throw new MissingFieldException(type.FullName, name);
            return field;
        }

        private static PropertyInfo RegionProperty<T>(Type type, string name)
        {
            var property = AccessTools.DeclaredProperty(type, name);
            if (property?.PropertyType != typeof(T)) throw new MissingMemberException(type.FullName, name);
            return property;
        }

        internal static string ReadRegionFingerprint()
        {
            if (!Ready) return null;
            try
            {
                var definitions = (IEnumerable)(File.Exists(_regionPath)
                    ? _readDefinitions.Invoke(null, new object[] { _regionPath })
                    : _defaultDefinitions.Invoke(null, null));
                using (var bytes = new MemoryStream())
                using (var writer = new BinaryWriter(bytes))
                using (var hash = SHA256.Create())
                {
                    // Use the mod's parser and order. Whitespace and JSON property order do not affect the layout.
                    foreach (var region in definitions)
                    {
                        writer.Write((int)_regionIndex.GetValue(region));
                        writer.Write((string)_regionName.GetValue(region));
                        writer.Write((string)_bottomPlane.GetValue(region));
                        var islands = (List<int>)_regionIslands.GetValue(region);
                        writer.Write(islands.Count);
                        foreach (int island in islands) writer.Write(island);
                    }
                    writer.Flush();
                    bytes.Position = 0;
                    return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "");
                }
            }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[Scrambled Seas] Could not read region definitions: " + error.Message);
                return null;
            }
        }

        private struct ExportSettings
        {
            internal bool Active, SaveOnSet, External, Json;
        }

        private static bool LoadingHostWorld => Ready && CoopBehaviour.Instance?.SaveTransfer?.LoadingHostWorld == true;

        private static void BeforeLoad(out ExportSettings __state)
        {
            __state = default;
            try
            {
                if (!LoadingHostWorld) return;

                // The native loader prefers its per-slot XML to the copy embedded in the save and
                // writes the chosen map back during Move. Limit the overrides to this synchronous call.
                __state = new ExportSettings { Active = true, SaveOnSet = _config.SaveOnConfigSet,
                    External = _external.Value, Json = _exportJson.Value };
                _config.SaveOnConfigSet = false;
                _external.Value = false;
                _exportJson.Value = false;
            }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[Scrambled Seas] BeforeLoad failed: " + error.Message);
                __state = default;
            }
        }

        private static void AfterLoad(ExportSettings __state)
        {
            if (!__state.Active) return;
            try
            {
                try { _external.Value = __state.External; }
                finally { _exportJson.Value = __state.Json; }
            }
            catch (Exception error) { Plugin.Logger.LogError("[Scrambled Seas] Could not restore export settings: " + error); }
            finally { _config.SaveOnConfigSet = __state.SaveOnSet; }
        }

        // The non-scrambled branch calls the JSON exporter directly, outside its config check.
        private static bool AllowExport() => !LoadingHostWorld;

        private static void RefreshWorld()
        {
            try
            {
                if (!Ready) return;
                var world = SaveLoadManager.instance;
                if (world == null || ReferenceEquals(_world, world)) return;

                // The registration patches have already collected boats and recovery ports from the
                // new scene. Drop the destroyed entries while keeping these new registrations.
                ((List<PurchasableBoat>)_boats.GetValue(null)).RemoveAll(boat => boat == null);
                ((List<RecoveryPort>)_recoveryPorts.GetValue(null)).RemoveAll(port => port == null);
                ((Dictionary<int, Region>)_regions.GetValue(null)).Clear();
                ((Dictionary<int, bool>)_marketVisited.GetValue(null)).Clear();
                _setupRan.SetValue(null, false);
                _worldRegionFingerprint = ReadRegionFingerprint();
                _world = world;
            }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[Scrambled Seas] RefreshWorld failed: " + error.Message);
            }
        }
    }
}
