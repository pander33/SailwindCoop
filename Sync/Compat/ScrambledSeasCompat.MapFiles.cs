using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Configuration;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class ScrambledSeasCompat
    {
        private static int _mapFileDepth;
        private static MethodInfo _mapSave, _mapSaveWrapper;
        private static Delegate _writeMap;
        private static bool _mapSaveSitesReady;

        private static bool BorrowedMapFiles
        {
            get
            {
                var coop = CoopBehaviour.Instance;
                // Pure managed ownership flags also outlive a disconnected/destroying scene.
                return _mapFileDepth != 0 || !ReferenceEquals(coop, null) && coop.HoldsBorrowedMapFiles;
            }
        }

        // Real source: NANDbrew/scrambled-seas v7.3.2, f904b6e. Its Save<T> first updates
        // GameState.modData, then conditionally writes XML/JSON. Never patch a shared Mono
        // generic body: redirect only its exact closed call in each known non-generic caller.
        private static bool TryInstallMapSaveSites(Harmony harmony, Version version, Assembly assembly, Type files, MethodInfo move)
        {
            if (!MapSaveRelease(version, assembly.ManifestModule.ModuleVersionId)) return false;
            var installed = new List<MethodInfo>();
            var transpiler = AccessTools.DeclaredMethod(typeof(ScrambledSeasCompat), nameof(ReplaceNativeMapSave));
            try
            {
                var container = assembly.GetType("ScrambledSeas.ScrambledSeasSaveContainer", true);
                var native = ResolveMapSave(files, container);
                var patch = assembly.GetType("ScrambledSeas.Patches+StartNewGamePatch", true);
                var brBool = typeof(bool).MakeByRefType();
                var brTransform = typeof(Transform).MakeByRefType();
                var start = StaticMethodChecked(patch, "Prefix", typeof(bool), new[] {
                    typeof(StartMenu), brBool, brTransform, typeof(GameObject).MakeByRefType(), typeof(int).MakeByRefType(),
                    typeof(int).MakeByRefType(), brTransform, brTransform, brTransform });
                var save = StaticMethod(assembly.GetType("ScrambledSeas.Patches+SavePatch", true), "Postfix", Type.EmptyTypes);
                var callers = new[] { save, start, move };
                foreach (var caller in callers)
                    if (FindExactMapSave(PatchProcessor.GetOriginalInstructions(caller), native) == null)
                        throw new InvalidOperationException("Expected one native map save in " + caller.DeclaringType.FullName + "." + caller.Name);

                _mapSave = native;
                _mapSaveWrapper = AccessTools.DeclaredMethod(typeof(ScrambledSeasCompat), nameof(WriteMapData)).MakeGenericMethod(container);
                _writeMap = Delegate.CreateDelegate(typeof(Action<,>).MakeGenericType(container, typeof(string)), native);
                foreach (var caller in callers)
                {
                    installed.Add(caller); // also undo a partly installed final patch
                    harmony.Patch(caller, transpiler: new HarmonyMethod(transpiler));
                }
                _mapSaveSitesReady = true;
                return true;
            }
            catch (Exception e)
            {
                _mapSaveSitesReady = false;
                for (int i = installed.Count - 1; i >= 0; --i)
                {
                    try { harmony.Unpatch(installed[i], transpiler); }
                    catch (Exception cleanup) { Plugin.Logger.LogWarning("[Scrambled Seas] Map hook cleanup: " + cleanup.Message); }
                }
                // A surviving wrapper is a passthrough. Retain the original typed delegate for it.
                Plugin.Logger.LogWarning("[Scrambled Seas] External map save protection not installed: " + e.Message);
                return false;
            }
        }

        // Identity of the published 7.3.2 DLL. An unsupported rebuild still has the basic
        // load/JSON guards; never assume its other map writes are covered.
        private static readonly Guid MapAssembly732 = new Guid("d1d836a8-4fd2-4a1c-a6e4-e28407bd149e");
        private static bool MapSaveRelease(Version v, Guid module) => module == MapAssembly732 && v != null &&
            v.Major == 7 && v.Minor == 3 && v.Build == 2 && v.Revision <= 0;

        private static MethodInfo StaticMethodChecked(Type type, string name, Type result, Type[] parameters)
        {
            var method = AccessTools.DeclaredMethod(type, name, parameters);
            if (method == null || !method.IsStatic || method.ReturnType != result || method.IsGenericMethod)
                throw new MissingMethodException(type.FullName, name);
            return method;
        }

        private static MethodInfo ResolveMapSave(Type files, Type container)
        {
            if (files.FullName != "ScrambledSeas.SaveFileHelper" || container.FullName != "ScrambledSeas.ScrambledSeasSaveContainer" ||
                files.Assembly != container.Assembly || !container.IsClass)
                throw new InvalidOperationException("Unknown Scrambled Seas map container or helper.");
            var native = files.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Single(m =>
            {
                if (m.Name != "Save" || !m.IsGenericMethodDefinition || m.ReturnType != typeof(void)) return false;
                var args = m.GetGenericArguments();
                var p = m.GetParameters();
                return args.Length == 1 && p.Length == 2 && p[0].ParameterType == args[0] && p[1].ParameterType == typeof(string);
            });
            return native.MakeGenericMethod(container);
        }

        private static CodeInstruction FindExactMapSave(IList<CodeInstruction> body, MethodInfo native)
        {
            CodeInstruction result = null;
            for (int i = 0; i < body.Count; i++)
            {
                if (body[i].opcode != OpCodes.Call || !native.Equals(body[i].operand)) continue;
                if (result != null || i == 0 || body[i - 1].opcode != OpCodes.Ldstr || !Equals(body[i - 1].operand, SaveKey)) return null;
                result = body[i];
            }
            return result;
        }

        private static IEnumerable<CodeInstruction> ReplaceNativeMapSave(IEnumerable<CodeInstruction> instructions)
        {
            var body = instructions.ToList();
            var match = FindExactMapSave(body, _mapSave);
            if (match == null) throw new InvalidOperationException("Scrambled Seas map save call/key missing or ambiguous.");
            // Preserve labels, exception blocks, arguments, return and exception propagation exactly.
            match.operand = _mapSaveWrapper;
            return body;
        }

        private static void WriteMapData<T>(T value, string name)
        {
            var native = (Action<T, string>)_writeMap;
            if (!_mapSaveSitesReady || !string.Equals(name, SaveKey, StringComparison.Ordinal))
            {
                native(value, name);
                return;
            }
            if (!BeforeLoad(out var scope)) return;
            try { native(value, name); }
            finally { AfterLoad(scope); }
        }

        private sealed class ExportSettings
        {
            internal readonly ConfigFile Config;
            internal readonly ConfigEntry<bool> External, Json;
            internal readonly bool SaveOnSet, ExternalValue, JsonValue;
            internal bool Released;

            internal ExportSettings(ConfigFile config, ConfigEntry<bool> external, ConfigEntry<bool> json)
            {
                Config = config; External = external; Json = json;
                SaveOnSet = config.SaveOnConfigSet; ExternalValue = external.Value; JsonValue = json.Value;
            }
        }

        // Applied to the vendor LoadModData postfix, not to the underlying game's load.
        private static bool BeforeLoad(out ExportSettings __state)
        {
            __state = null;
            if (!BorrowedMapFiles) return true;
            try
            {
                __state = new ExportSettings(_config, _external, _exportJson);
                ++_mapFileDepth;
                __state.Config.SaveOnConfigSet = false;
                __state.External.Value = false;
                if (__state.External.Value || __state.Config.SaveOnConfigSet)
                    throw new InvalidOperationException("The external XML setting could not be suppressed.");
                __state.Json.Value = false;
                if (__state.External.Value || __state.Json.Value || __state.Config.SaveOnConfigSet)
                    throw new InvalidOperationException("The map exporter settings could not be suppressed.");
                return true;
            }
            catch (Exception e)
            {
                AfterLoad(__state);
                __state = null;
                Plugin.Logger.LogWarning("[Scrambled Seas] Skipped the borrowed map operation: " + e.Message);
                return false;
            }
        }

        private static void AfterLoad(ExportSettings __state)
        {
            if (__state == null || __state.Released) return;
            __state.Released = true;
            try
            {
                try { __state.Config.SaveOnConfigSet = false; __state.External.Value = __state.ExternalValue; }
                finally
                {
                    try { __state.Config.SaveOnConfigSet = false; __state.Json.Value = __state.JsonValue; }
                    finally { __state.Config.SaveOnConfigSet = __state.SaveOnSet; }
                }
            }
            catch (Exception e) { Plugin.Logger.LogError("[Scrambled Seas] Could not restore export settings: " + e.Message); }
            finally { --_mapFileDepth; }
        }

        // The vendor's unscrambled path calls this writer directly, ignoring its setting.
        private static bool AllowExport() => !BorrowedMapFiles;
    }
}
