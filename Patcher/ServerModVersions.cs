using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using HarmonyLib;
using Mono.Cecil;
using SailwindCoop.Sync;

namespace SailwindCoop.Patcher
{
    /// <summary>
    /// BepInEx preloader patcher:
    /// 1) In Initialize() (before plugins load and before Unity is touched), it restores server mod
    ///    versions for restoring mod managers, verifies BepInEx.dll via Mono.Cecil, and atomically
    ///    claims any one-shot session filter.
    /// 2) Only when a filter is claimed for this launch, Patch() injects a single call to
    ///    InstallSessionFilterHook() into Unity's entrypoint .cctor right after Chainloader.Initialize()
    ///    and right before Chainloader.Start(). This avoids touching Unity types or Harmony before
    ///    Unity's native engine registers its internal calls.
    /// 3) At runtime inside the entrypoint .cctor, InstallSessionFilterHook() installs a narrow
    ///    Harmony transpiler on Chainloader.Start() to skip suppressed plugins in memory without
    ///    modifying any files on disk.
    /// </summary>
    public static class ServerModVersions
    {
        private static ManualLogSource _log;
        private static bool _chainloaderVerified;
        private static string _verifyError;
        private static ModSessionFilter.Payload _claimedFilter;
        private static bool _entrypointHooked;
        private static Harmony _filterHarmony;

        public static IEnumerable<string> TargetDLLs
        {
            get
            {
                if (_claimedFilter != null && _chainloaderVerified)
                    yield return ResolveEntrypointAssemblyName();
            }
        }

        private static string ResolveEntrypointAssemblyName()
        {
            try
            {
                string corePath = Path.Combine(Paths.ManagedPath, "UnityEngine.CoreModule.dll");
                return File.Exists(corePath) ? "UnityEngine.CoreModule.dll" : "UnityEngine.dll";
            }
            catch
            {
                return "UnityEngine.CoreModule.dll";
            }
        }

        public static void Patch(AssemblyDefinition assembly)
        {
            if (_claimedFilter == null || !_chainloaderVerified || assembly == null)
                return;

            try
            {
                MethodInfo hookMethod = typeof(ServerModVersions).GetMethod(
                    nameof(InstallSessionFilterHook), BindingFlags.Public | BindingFlags.Static);
                if (hookMethod == null)
                {
                    _log?.LogWarning("Session mod filter hook method not found.");
                    return;
                }

                MethodReference hookRef = assembly.MainModule.ImportReference(hookMethod);
                int patched = 0;

                foreach (TypeDefinition type in assembly.MainModule.Types)
                {
                    if (!type.HasMethods) continue;
                    foreach (MethodDefinition method in type.Methods)
                    {
                        if (!method.HasBody) continue;
                        var instructions = method.Body.Instructions;
                        for (int i = 0; i < instructions.Count; i++)
                        {
                            Mono.Cecil.Cil.Instruction ins = instructions[i];
                            if (ins.OpCode != Mono.Cecil.Cil.OpCodes.Call) continue;
                            if (!(ins.Operand is MethodReference mr)) continue;
                            if (mr.Name == "Start" && mr.DeclaringType != null &&
                                mr.DeclaringType.FullName == "BepInEx.Bootstrap.Chainloader" &&
                                mr.Parameters.Count == 0)
                            {
                                var il = method.Body.GetILProcessor();
                                il.InsertBefore(ins, il.Create(Mono.Cecil.Cil.OpCodes.Call, hookRef));
                                patched++;
                                i++; // Skip past the original Call Chainloader.Start instruction.
                            }
                        }
                    }
                }

                if (patched > 0)
                {
                    _entrypointHooked = true;
                    _log?.LogInfo("Session mod filter entrypoint hook injected (" + patched + " call site(s)).");
                }
                else
                {
                    _log?.LogWarning("Could not find Chainloader.Start() call in " + assembly.Name.Name + ".");
                }
            }
            catch (Exception e)
            {
                _log?.LogWarning("Could not inject session mod filter entrypoint hook: " + e.Message);
            }
        }

        public static void Initialize()
        {
            _log = Logger.CreateLogSource("SailwindCoop.Patcher");
            string envToken;
            try
            {
                envToken = Environment.GetEnvironmentVariable(ModSessionFilter.EnvSessionToken);
                if (envToken != null) Environment.SetEnvironmentVariable(ModSessionFilter.EnvSessionToken, null);
            }
            catch (Exception e)
            {
                envToken = ""; // Invalid, so a failed environment read cannot claim the manual filter.
                _log.LogWarning("Could not read or clear the session token: " + e.Message);
            }

            try
            {
                if (ManagedModOverrides.IsRestoringProfile(Paths.BepInExRootPath))
                    ManagedModOverrides.Apply(ManagedModOverrides.RootUnder(Paths.CachePath), Paths.PluginPath, _log.LogInfo);
            }
            catch (Exception e)
            {
                _log.LogWarning("Server mod versions were not restored: " + e.Message);
            }

            try
            {
                string bepInExDll = Path.Combine(Paths.BepInExAssemblyDirectory, "BepInEx.dll");
                _chainloaderVerified = ModSessionFilter.VerifyChainloaderAssembly(bepInExDll, out _verifyError);
                if (!_chainloaderVerified)
                    _log.LogWarning("Session mod filter unavailable: " + _verifyError);

                int pid = 0;
                try { pid = Process.GetCurrentProcess().Id; } catch { }
                _claimedFilter = ModSessionFilter.ClaimForLaunch(
                    ModSessionFilter.SessionFiltersRoot(Paths.CachePath),
                    envToken,
                    pid,
                    ModSessionFilter.UtcNowUnixSeconds(),
                    _log.LogInfo);

                if (_claimedFilter != null && _chainloaderVerified)
                {
                    Assembly selfAsm = typeof(ServerModVersions).Assembly;
                    string selfName = selfAsm.GetName().Name;
                    AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
                    {
                        try
                        {
                            if (!string.IsNullOrEmpty(args?.Name) &&
                                string.Equals(new AssemblyName(args.Name).Name, selfName, StringComparison.OrdinalIgnoreCase))
                                return selfAsm;
                        }
                        catch { }
                        return null;
                    };
                }
            }
            catch (Exception e)
            {
                _claimedFilter = null;
                _log.LogWarning("Session mod filter initialization failed: " + e.Message);
            }
        }

        public static void Finish()
        {
            try
            {
                ModSessionFilter.PublishCapability(
                    _chainloaderVerified ? ModSessionFilter.CurrentCapabilityVersion : 0,
                    _verifyError);

                if (_claimedFilter == null)
                    return;

                if (!_chainloaderVerified)
                {
                    ModSessionFilter.PublishActivation(false, _claimedFilter.ServerLabel, null, null,
                        _verifyError ?? "Chainloader.Start() could not be verified.");
                    return;
                }

                if (!_entrypointHooked)
                {
                    const string err = "Could not hook Chainloader.Start() entrypoint.";
                    _log?.LogWarning("Session mod filter not installed: " + err);
                    ModSessionFilter.PublishActivation(false, _claimedFilter.ServerLabel, null, null, err);
                }
            }
            catch (Exception e)
            {
                string err = "Could not finalize session mod filter: " + e.Message;
                _log?.LogWarning(err);
                try { ModSessionFilter.PublishActivation(false, _claimedFilter?.ServerLabel, null, null, err); } catch { }
            }
        }

        /// <summary>
        /// Invoked by Unity's patched entrypoint .cctor immediately after Chainloader.Initialize()
        /// and immediately before Chainloader.Start(), when Unity native icalls are registered.
        /// Must never throw into Application..cctor.
        /// </summary>
        public static void InstallSessionFilterHook()
        {
            try
            {
                if (_claimedFilter == null || !_chainloaderVerified)
                    return;

                MethodInfo startMethod = typeof(Chainloader).GetMethod(
                    "Start", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                if (startMethod == null)
                {
                    const string err = "Could not locate BepInEx.Bootstrap.Chainloader.Start().";
                    _log?.LogWarning("Session mod filter not installed: " + err);
                    ModSessionFilter.PublishActivation(false, _claimedFilter.ServerLabel, null, null, err);
                    return;
                }

                _filterHarmony = new Harmony("com.sailwind.coop.patcher.sessionfilter");
                var transpiler = new HarmonyMethod(typeof(ServerModVersions), nameof(TranspileChainloaderStart));
                _filterHarmony.Patch(startMethod, transpiler: transpiler);
                _log?.LogInfo("Session mod filter armed for '" + _claimedFilter.ServerLabel + "' (" +
                    _claimedFilter.SuppressGuids.Count + " plugin(s)).");
            }
            catch (Exception e)
            {
                string err = "Could not install session mod filter: " + e.Message;
                _log?.LogWarning(err);
                try { ModSessionFilter.PublishActivation(false, _claimedFilter?.ServerLabel, null, null, err); } catch { }
            }
        }

        internal static IEnumerable<CodeInstruction> TranspileChainloaderStart(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            MethodInfo filterHook = typeof(ServerModVersions).GetMethod(
                nameof(ApplySessionFilter), BindingFlags.NonPublic | BindingFlags.Static);
            if (filterHook == null)
                throw new InvalidOperationException("ApplySessionFilter hook method was not found.");

            int insertAt = -1;
            int matches = 0;
            for (int i = 0; i < list.Count; i++)
            {
                CodeInstruction ins = list[i];
                if (ins.opcode != OpCodes.Call) continue;
                if (!(ins.operand is MethodInfo mi)) continue;
                if (mi.Name == "FindPluginTypes" && mi.DeclaringType == typeof(TypeLoader) &&
                    mi.IsGenericMethod && mi.GetGenericArguments().Length == 1 &&
                    mi.GetGenericArguments()[0] == typeof(PluginInfo) && mi.ReturnType == filterHook.ReturnType)
                {
                    matches++;
                    insertAt = i + 1;
                }
            }

            if (matches != 1 || insertAt < 0)
                throw new InvalidOperationException(
                    "Expected exactly 1 TypeLoader.FindPluginTypes call in Chainloader.Start(), found " + matches + ".");

            list.Insert(insertAt, new CodeInstruction(OpCodes.Call, filterHook));
            return list;
        }

        private static Dictionary<string, List<PluginInfo>> ApplySessionFilter(
            Dictionary<string, List<PluginInfo>> discovered)
        {
            try { return ApplySessionFilterCore(discovered); }
            catch (Exception e)
            {
                try { ModSessionFilter.PublishActivation(false, "", null, null, e.Message); } catch { }
                return discovered;
            }
        }

        private static Dictionary<string, List<PluginInfo>> ApplySessionFilterCore(
            Dictionary<string, List<PluginInfo>> discovered)
        {
            ModSessionFilter.Payload active = _claimedFilter;
            if (active == null || discovered == null)
                return discovered;

            Dictionary<string, List<PluginInfo>> result = ModSessionFilter.FilterDiscovered(
                discovered, active, out var suppressedPaths, out string error);

            if (!string.IsNullOrEmpty(error))
            {
                _log?.LogWarning("Session mod filter skipped: " + error);
                ModSessionFilter.PublishActivation(false, active.ServerLabel, null, null, error);
                return discovered;
            }

            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in suppressedPaths) unique.Add(item.Guid);
            string[] suppressedGuids = new string[unique.Count];
            unique.CopyTo(suppressedGuids);

            ModSessionFilter.PublishActivation(true, active.ServerLabel, suppressedGuids, suppressedPaths, null);
            _log?.LogInfo("Session mod filter suppressed " + suppressedGuids.Length +
                " plugin(s) for '" + active.ServerLabel + "'.");
            return result;
        }
    }
}
