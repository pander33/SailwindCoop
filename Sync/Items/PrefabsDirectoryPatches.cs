using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.ModApi;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Owns the <see cref="PrefabsDirectory.Start"/> lifecycle for mod prefab registration.
    /// Mods may register custom/WorldContent/consumable prefabs at any time before joining
    /// (Awake, PrefabsDirectory.Start prefix, or postfix); this hook tracks the starting
    /// directory during prefixes and binds/verifies all registered catalogs once
    /// <see cref="PrefabsDirectory.instance"/> and <c>shipItems</c> are populated.
    /// Also preserves surviving third-party mod prefabs across <c>SceneManager.LoadScene(0)</c>
    /// (Return to Main Menu / session leave) for mods that guard registration with a one-shot flag.
    /// </summary>
    internal static class PrefabsDirectoryPatches
    {
        private static readonly string[] ObservedDirectoryMethods = { "Awake", "Start", "PopulateShipItems" };

        private sealed class ObservedSlotOwner
        {
            internal string OwnerGuid;
            internal GameObject Template;
        }

        private static Harmony _harmony;
        private static readonly Dictionary<int, ObservedSlotOwner> _observedSlotOwners =
            new Dictionary<int, ObservedSlotOwner>();
        private static readonly Dictionary<MethodBase, string> _patchMethodOwners =
            new Dictionary<MethodBase, string>();
        private static readonly HashSet<MethodBase> _observedPatchMethods =
            new HashSet<MethodBase>();

        internal static IEnumerable<Patch> DirectoryPatches(bool includeTranspilers = true)
        {
            foreach (string methodName in ObservedDirectoryMethods)
            {
                var method = AccessTools.Method(typeof(PrefabsDirectory), methodName);
                var patches = method == null ? null : Harmony.GetPatchInfo(method);
                if (patches == null) continue;
                IEnumerable<Patch> list = patches.Prefixes.Concat(patches.Postfixes).Concat(patches.Finalizers);
                if (includeTranspilers) list = list.Concat(patches.Transpilers);
                foreach (var p in list)
                    yield return p;
            }
        }

        internal static string ObservedOwner(int id, GameObject template) =>
            _observedSlotOwners.TryGetValue(id, out var row) && row.Template == template
                ? row.OwnerGuid : "";

        private static void AttachPrefabPatchObservers(Harmony harmony)
        {
            if (harmony == null) return;
            try
            {
                var prefix = new HarmonyMethod(typeof(PrefabsDirectoryPatches), nameof(OnModPrefabPatchPrefix));
                var finalizer = new HarmonyMethod(typeof(PrefabsDirectoryPatches), nameof(OnModPrefabPatchFinalizer));
                foreach (var patch in DirectoryPatches(includeTranspilers: false))
                {
                    var method = patch?.PatchMethod;
                    if (method == null || method.DeclaringType == null) continue;
                    if (method.DeclaringType.Assembly == typeof(PrefabsDirectoryPatches).Assembly) continue;
                    if (method.IsAbstract || method.IsGenericMethodDefinition || method.ContainsGenericParameters ||
                        method.DeclaringType.IsGenericTypeDefinition || method.GetMethodBody() == null) continue;
                    if (!_observedPatchMethods.Add(method)) continue;

                    string ownerGuid = ClientPrefabScanner.ResolvePatchOwner(patch);
                    if (string.IsNullOrEmpty(ownerGuid)) continue;

                    _patchMethodOwners[method] = ownerGuid;
                    try
                    {
                        harmony.Patch(method, prefix: prefix, finalizer: finalizer);
                    }
                    catch (Exception ex)
                    {
                        _patchMethodOwners.Remove(method);
                        Plugin.Logger?.LogWarning("[Prefabs] Could not observe prefab patch " +
                            method.DeclaringType.FullName + "." + method.Name + ": " + ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[Prefabs] Failed attaching prefab patch observers: " + ex.Message);
            }
        }

        private static void OnModPrefabPatchPrefix(MethodBase __originalMethod, out Dictionary<int, GameObject> __state)
        {
            __state = null;
            try
            {
                var dir = SharedPrefabRegistry.ActiveDirectory?.directory;
                if (dir == null) return;
                var snapshot = new Dictionary<int, GameObject>();
                for (int i = 1; i < dir.Length && i <= ushort.MaxValue; i++)
                {
                    if (VanillaItemCatalog.Items.ContainsKey(i)) continue;
                    var go = dir[i];
                    if (go != null) snapshot[i] = go;
                }
                __state = snapshot;
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[Prefabs] Observer prefix failed: " + ex.Message);
            }
        }

        private static void OnModPrefabPatchFinalizer(MethodBase __originalMethod, Dictionary<int, GameObject> __state)
        {
            try
            {
                if (__originalMethod == null || !_patchMethodOwners.TryGetValue(__originalMethod, out string ownerGuid) ||
                    string.IsNullOrEmpty(ownerGuid))
                    return;
                var dir = SharedPrefabRegistry.ActiveDirectory?.directory;
                if (dir == null) return;
                for (int i = 1; i < dir.Length && i <= ushort.MaxValue; i++)
                {
                    if (VanillaItemCatalog.Items.ContainsKey(i)) continue;
                    var go = dir[i];
                    if (go == null) continue;
                    if (__state != null && __state.TryGetValue(i, out var prev) && prev == go) continue;
                    _observedSlotOwners[i] = new ObservedSlotOwner { OwnerGuid = ownerGuid, Template = go };
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[Prefabs] Observer finalizer failed: " + ex.Message);
            }
        }

        private const int StartPrefixPriority = Priority.First + 100;
        private const int StartPostfixPriority = Priority.Last - 100;

        private sealed class ThirdPartyPrefabSnapshot
        {
            internal int Id;
            internal GameObject Template;
            internal SaveablePrefab Saved;
            internal ShipItem Item;
            internal string OwnerGuid;
        }

        private static readonly HashSet<int> NativeSlots = new HashSet<int>();
        private static readonly Dictionary<int, ThirdPartyPrefabSnapshot> _capturedThirdPartyPrefabs =
            new Dictionary<int, ThirdPartyPrefabSnapshot>();

        internal static void Apply(Harmony harmony)
        {
            _harmony = harmony;
            var start = AccessTools.Method(typeof(PrefabsDirectory), "Start");
            if (start == null)
                throw new MissingMethodException(nameof(PrefabsDirectory), "Start");

            harmony.Patch(
                start,
                prefix: new HarmonyMethod(typeof(PrefabsDirectoryPatches), nameof(OnDirectoryStartPrefix))
                {
                    priority = StartPrefixPriority,
                },
                postfix: new HarmonyMethod(typeof(PrefabsDirectoryPatches), nameof(OnDirectoryStartPostfix))
                {
                    priority = StartPostfixPriority,
                },
                finalizer: new HarmonyMethod(typeof(PrefabsDirectoryPatches), nameof(OnDirectoryStartFinalizer))
                {
                    priority = StartPostfixPriority,
                });

            AttachPrefabPatchObservers(harmony);

            var live = PrefabsDirectory.instance;
            if (live != null && live.directory != null && live.shipItems != null)
                ModApiRuntime.OnPrefabsDirectoryReady(live);
        }

        /// <summary>
        /// Snapshots surviving third-party mod prefabs before <c>SceneManager.LoadScene(0)</c>
        /// destroys the current <see cref="PrefabsDirectory"/>. Mods that cache <c>DontDestroyOnLoad</c>
        /// or AssetBundle prefabs behind a one-shot flag skip re-registration on the new title scene;
        /// those exact live templates are reinstated if their slot stays empty after all mods run.
        /// Exclude slots populated before Start prefixes, including native templates.
        /// A second reload before the new directory starts has nothing to read and keeps the first snapshot.
        /// </summary>
        internal static void CaptureThirdPartyPrefabsBeforeSceneReload(PrefabsDirectory directory)
        {
            if (directory == null || directory.directory == null) return;
            GameObject[] dir = directory.directory;
            for (int i = 1; i < dir.Length; i++)
            {
                if (NativeSlots.Contains(i) || SharedPrefabRegistry.IsManagedIndex(i)) continue;
                GameObject go = dir[i];
                if (go == null) continue;
                SaveablePrefab saved = go.GetComponent<SaveablePrefab>();
                ShipItem item = go.GetComponent<ShipItem>();
                if (saved == null || saved.prefabIndex != i || item == null) continue;
                _capturedThirdPartyPrefabs[i] = new ThirdPartyPrefabSnapshot
                {
                    Id = i,
                    Template = go,
                    Saved = saved,
                    Item = item,
                    OwnerGuid = ObservedOwner(i, go),
                };
            }
        }

        /// <summary>
        /// Pure planner for reinstating surviving third-party prefab slots into a freshly loaded
        /// directory without ever overwriting occupied or ModApi-managed slots.
        /// </summary>
        internal static int[] PlanThirdPartyRestore(
            int[] capturedIds,
            Func<int, bool> isAliveAndValid,
            Func<int, bool> isManagedIndex,
            Func<int, bool> isSlotEmpty)
        {
            if (capturedIds == null || capturedIds.Length == 0 ||
                isAliveAndValid == null || isManagedIndex == null || isSlotEmpty == null)
                return Array.Empty<int>();
            var restore = new List<int>();
            var seen = new HashSet<int>();
            for (int i = 0; i < capturedIds.Length; i++)
            {
                int id = capturedIds[i];
                if (id <= 0 || !seen.Add(id)) continue;
                if (isManagedIndex(id) || !isSlotEmpty(id) || !isAliveAndValid(id)) continue;
                restore.Add(id);
            }
            return restore.ToArray();
        }

        private static void RestoreSurvivingThirdPartyPrefabs(PrefabsDirectory directory)
        {
            if (directory == null || !ReferenceEquals(directory, PrefabsDirectory.instance) ||
                directory.directory == null || directory.shipItems == null) return;
            // A postfix can grow directory after PopulateShipItems, or fill a hole without updating the cache.
            var items = directory.shipItems;
            if (items.Length < directory.directory.Length) Array.Resize(ref items, directory.directory.Length);
            for (int i = 1; i < directory.directory.Length; i++)
                if (directory.directory[i] != null && items[i] == null && !SharedPrefabRegistry.IsManagedIndex(i))
                    items[i] = directory.directory[i].GetComponent<ShipItem>();
            directory.shipItems = items;
            if (_capturedThirdPartyPrefabs.Count == 0) return;
            var byId = _capturedThirdPartyPrefabs;
            var ids = new int[byId.Count];
            byId.Keys.CopyTo(ids, 0);
            int[] toRestore = PlanThirdPartyRestore(
                ids,
                id =>
                {
                    var s = byId[id];
                    return s.Template != null && s.Saved != null && s.Item != null &&
                           s.Saved.prefabIndex == id &&
                           s.Template.GetComponent<SaveablePrefab>() == s.Saved &&
                           s.Template.GetComponent<ShipItem>() == s.Item;
                },
                SharedPrefabRegistry.IsManagedIndex,
                id => (id >= directory.directory.Length || directory.directory[id] == null) &&
                      (id >= items.Length || items[id] == null || items[id] == byId[id].Item));
            if (toRestore.Length == 0)
            {
                byId.Clear();
                return;
            }

            int maxId = 0;
            for (int i = 0; i < toRestore.Length; i++)
                if (toRestore[i] > maxId) maxId = toRestore[i];

            GameObject[] dir = directory.directory;
            if (dir.Length <= maxId)
                Array.Resize(ref dir, maxId + 1);

            if (items.Length < dir.Length)
                Array.Resize(ref items, dir.Length);

            for (int i = 0; i < toRestore.Length; i++)
            {
                var s = byId[toRestore[i]];
                dir[s.Id] = s.Template;
                items[s.Id] = s.Item;
                if (!string.IsNullOrEmpty(s.OwnerGuid))
                    _observedSlotOwners[s.Id] = new ObservedSlotOwner { OwnerGuid = s.OwnerGuid, Template = s.Template };
            }
            directory.directory = dir;
            directory.shipItems = items;
            byId.Clear();
            Plugin.Logger?.LogInfo("[Prefabs] Restored " + toRestore.Length +
                " surviving third-party mod prefab slot(s) after scene reload.");
        }

        private static void OnDirectoryStartPrefix(PrefabsDirectory __instance, out PrefabsDirectory __state)
        {
            __state = SharedPrefabRegistry.BeginPrefabsDirectoryStart(__instance);
            AttachPrefabPatchObservers(_harmony);
            NativeSlots.Clear();
            var dir = __instance?.directory;
            if (dir != null)
                for (int i = 1; i < dir.Length; i++)
                    if (dir[i] != null) NativeSlots.Add(i);
        }

        private static void OnDirectoryStartPostfix(PrefabsDirectory __instance, PrefabsDirectory __state, bool __runOriginal)
        {
            SharedPrefabRegistry.EndPrefabsDirectoryStart(__instance, __state);
            if (!__runOriginal)
            {
                SharedPrefabRegistry.InvalidateDirectory(__instance);
                return;
            }
            try { RestoreSurvivingThirdPartyPrefabs(__instance); }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[Prefabs] Could not restore third-party prefabs: " + ex.Message);
            }
            try
            {
                ModApiRuntime.OnPrefabsDirectoryReady(__instance);
            }
            catch (Exception ex)
            {
                SharedPrefabRegistry.InvalidateDirectory(__instance);
                Plugin.Logger?.LogWarning("[ModApi] PrefabsDirectory.Start postfix failed: " + ex.Message);
            }
        }

        private static Exception OnDirectoryStartFinalizer(PrefabsDirectory __instance, PrefabsDirectory __state, Exception __exception)
        {
            // Always unwind _startingDirectory even if an earlier Harmony finalizer swallowed an exception
            // and caused OnDirectoryStartPostfix to be skipped.
            SharedPrefabRegistry.EndPrefabsDirectoryStart(__instance, __state);
            if (__exception != null)
                SharedPrefabRegistry.InvalidateDirectory(__instance);
            return __exception;
        }
    }
}
