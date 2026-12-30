using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Player Home adapter: the WorldServer owns deeds; warehouse items remain ordinary world items.</summary>
    public static partial class PlayerHomeCompat
    {
        public const string Guid = "com.yourname.playerhome";
        private const string AssemblyName = "PlayerHome";

        private static bool ClientActive => SyncEnabled && SessionGateway.IsGuestWorld();


        public static bool IsInstalled { get; private set; }
        public static bool SyncEnabled => DeedsReady && ModApi.ModSyncOwnership.AdapterMayRun(Guid);
        private static bool _syncEnabled, _patchesReady;
        // Static reflection by itself is not proof that the native debit/save hooks are installed.
        internal static bool DeedsReady => _syncEnabled && _patchesReady && _deeds != null;

        private static Type _pluginType;
        private static FieldInfo _fInstance;
        private static FieldInfo _fHomes;
        private static FieldInfo _fSave;
        private static FieldInfo _fWorldReady;
        private static FieldInfo _fOwnedIds;
        private static FieldInfo _fHomeDef;
        private static FieldInfo _fHomeOwned;
        private static FieldInfo _fHomeIsClaimedTavern;
        private static FieldInfo _fHomeBuyButton;
        private static FieldInfo _fHomeRestButton;
        private static FieldInfo _fDefId;

        private static MethodInfo _mTryBuy;
        private static MethodInfo _mRest;
        private static MethodInfo _mDisableTavernBusiness;
        private static MethodInfo _mRestoreItemsFor;
        private static MethodInfo _mCaptureItemsFor;
        private static MethodInfo _mUpdateHomePresence;
        private static MethodInfo _mOnGameSave;
        private static MethodInfo _mModSaveLoad;
        private static MethodInfo _mModSaveSave;

        public static void Init()
        {
            IsInstalled = false;
            _patchesReady = false;
            _syncEnabled = false;
            _pluginType = null;
            _fInstance = _fHomes = _fSave = _fWorldReady = _fOwnedIds = null;
            _fHomeDef = _fHomeOwned = _fHomeIsClaimedTavern = _fHomeBuyButton = _fHomeRestButton = _fDefId = null;
            _mTryBuy = _mRest = _mDisableTavernBusiness = _mRestoreItemsFor = _mCaptureItemsFor = null;
            _mUpdateHomePresence = _mOnGameSave = _mModSaveLoad = _mModSaveSave = null;

            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info == null)
                    return;
                IsInstalled = true;
                var asm = info.Instance != null ? info.Instance.GetType().Assembly : null;
                asm = asm ?? AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == AssemblyName);
                if (asm == null) return;

                _pluginType = asm.GetType("PlayerHome.PlayerHomePlugin");
                var homeType = asm.GetType("PlayerHome.Home");
                var defType = asm.GetType("PlayerHome.HomeDef");
                var saveType = asm.GetType("PlayerHome.SaveData");
                if (_pluginType == null || homeType == null || defType == null || saveType == null) return;

                _fInstance = AccessTools.Field(_pluginType, "I");
                _fHomes = AccessTools.Field(_pluginType, "_homes");
                _fSave = AccessTools.Field(_pluginType, "_save");
                _fWorldReady = AccessTools.Field(_pluginType, "_worldReady");
                _fOwnedIds = AccessTools.Field(saveType, "ownedIds");
                _fHomeDef = AccessTools.Field(homeType, "def");
                _fHomeOwned = AccessTools.Field(homeType, "owned");
                _fHomeIsClaimedTavern = AccessTools.Field(homeType, "isClaimedTavern");
                _fHomeBuyButton = AccessTools.Field(homeType, "buyButton");
                _fHomeRestButton = AccessTools.Field(homeType, "restButton");
                _fDefId = AccessTools.Field(defType, "id");

                _mTryBuy = AccessTools.Method(_pluginType, "TryBuy", new[] { homeType });
                _mRest = AccessTools.Method(_pluginType, "Rest", new[] { homeType });
                _mDisableTavernBusiness = AccessTools.Method(_pluginType, "DisableTavernBusiness", new[] { homeType });
                _mRestoreItemsFor = AccessTools.Method(_pluginType, "RestoreItemsFor", new[] { homeType });
                _mCaptureItemsFor = AccessTools.Method(_pluginType, "CaptureItemsFor", new[] { homeType });
                _mUpdateHomePresence = AccessTools.Method(_pluginType, "UpdateHomePresence", Type.EmptyTypes);
                _mOnGameSave = AccessTools.Method(_pluginType, "OnGameSave", Type.EmptyTypes);

                var modSaveType = AccessTools.TypeByName("SailwindModdingHelper.ModSave");
                if (modSaveType != null)
                {
                    var objRef = typeof(object).MakeByRefType();
                    var methods = modSaveType.GetMethods(BindingFlags.Public | BindingFlags.Static);
                    _mModSaveLoad = methods.FirstOrDefault(m =>
                    {
                        if (m.Name != "Load" || m.IsGenericMethod) return false;
                        var ps = m.GetParameters();
                        return ps.Length == 2 && ps[0].ParameterType == typeof(PluginInfo) && ps[1].ParameterType == objRef;
                    });
                    _mModSaveSave = methods.FirstOrDefault(m =>
                    {
                        if (m.Name != "Save" || m.IsGenericMethod) return false;
                        var ps = m.GetParameters();
                        return ps.Length == 2 && ps[0].ParameterType == typeof(PluginInfo) && ps[1].ParameterType == typeof(object);
                    });
                }

                _price = AccessTools.Field(defType, "price");
                _tavern = AccessTools.Field(homeType, "tavern");
                _syncEnabled = _fInstance != null && _fHomes != null && _fSave != null && _fOwnedIds != null &&
                    _fHomeDef != null && _fHomeOwned != null && _fDefId != null && _mTryBuy != null && _mRest != null &&
                    _mDisableTavernBusiness != null && _mRestoreItemsFor != null && _mCaptureItemsFor != null &&
                    _mModSaveLoad != null && _mModSaveSave != null && _mOnGameSave != null &&
                    _price?.FieldType == typeof(int) && _tavern?.FieldType == typeof(Tavern);
                if (!_syncEnabled)
                    Plugin.Logger.LogWarning("[PlayerHomeCompat] PlayerHome detected, but required members did not resolve.");
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[PlayerHomeCompat] Detection threw: " + e.Message);
            }
        }

        public static void ApplyPatches(Harmony harmony)
        {
            _patchesReady = false;
            if (!_syncEnabled) return;
            try
            {
                harmony.Patch(_mTryBuy, prefix: new HarmonyMethod(typeof(PlayerHomeCompat), nameof(PreTryBuy)));
                harmony.Patch(_mRest, prefix: new HarmonyMethod(typeof(PlayerHomeCompat), nameof(PreHomeRest)));
                harmony.Patch(_mDisableTavernBusiness, prefix: new HarmonyMethod(typeof(PlayerHomeCompat), nameof(PreDisableTavernBusiness)));
                harmony.Patch(AccessTools.Method(typeof(Tavern), "ClickSleepButton"), prefix: new HarmonyMethod(typeof(PlayerHomeCompat), nameof(PreTavernRest)));
                if (_mRestoreItemsFor != null)
                    harmony.Patch(_mRestoreItemsFor,
                        prefix: new HarmonyMethod(typeof(PlayerHomeCompat), nameof(PreGuestZeroInt)));
                if (_mCaptureItemsFor != null)
                    harmony.Patch(_mCaptureItemsFor,
                        prefix: new HarmonyMethod(typeof(PlayerHomeCompat), nameof(PreGuestZeroInt)));
                if (_mUpdateHomePresence != null)
                    harmony.Patch(_mUpdateHomePresence,
                        prefix: new HarmonyMethod(typeof(PlayerHomeCompat), nameof(PreGuestSkip)));
                if (_mOnGameSave != null)
                    harmony.Patch(_mOnGameSave,
                        prefix: new HarmonyMethod(typeof(PlayerHomeCompat), nameof(PreGuestSkip)));
                if (_mModSaveLoad != null)
                    harmony.Patch(_mModSaveLoad,
                        prefix: new HarmonyMethod(typeof(PlayerHomeCompat), nameof(PreModSaveLoad)));
                if (_mModSaveSave != null)
                    harmony.Patch(_mModSaveSave,
                        prefix: new HarmonyMethod(typeof(PlayerHomeCompat), nameof(PreModSaveSave)));
                RegisterDeeds();
                _patchesReady = true;
                Plugin.Logger.LogInfo("[PlayerHomeCompat] PlayerHome detected; ownership sync enabled.");
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                _patchesReady = false;
                Plugin.Logger.LogWarning("[PlayerHomeCompat] Patching threw: " + e.Message);
            }
        }

        internal static PlayerHomeSoloPin CaptureSolo(string primary, int slot, SaveContainer source)
        {
            object save = null;
            if (DeedsReady && _pluginType != null && _fWorldReady != null &&
                _mModSaveLoad?.Module.ModuleVersionId == new System.Guid("1fd023b6-d1da-4670-b634-7a64f69e7f91") &&
                BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var installed) && installed?.Metadata?.Version?.ToString() == "1.0.0" &&
                _fInstance.GetValue(null) is object plugin && _fWorldReady.GetValue(plugin) is bool ready && ready)
                save = _fSave.GetValue(plugin);
            return PlayerHomeSoloPin.CaptureNative(primary, slot, save, _pluginType?.Assembly, source);
        }

        private static bool PreModSaveLoad(PluginInfo __0, ref object __1, ref bool __result)
        {
            try
            {
                if (ClientActive && __0?.Metadata != null &&
                    string.Equals(__0.Metadata.GUID, Guid, StringComparison.OrdinalIgnoreCase))
                {
                    __1 = null;
                    __result = false;
                    return false;
                }
            }
            catch { }
            return true;
        }

        private static bool PreModSaveSave(PluginInfo __0)
        {
            try
            {
                if (ClientActive && __0?.Metadata != null &&
                    string.Equals(__0.Metadata.GUID, Guid, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            catch { }
            return true;
        }

        private static bool PreGuestZeroInt(ref int __result)
        {
            if (!ClientActive) return true;
            __result = 0;
            return false;
        }

        private static bool PreGuestSkip() => !ClientActive;

        private static string IdOf(object home)
        {
            var def = _fHomeDef.GetValue(home);
            return def != null ? _fDefId.GetValue(def) as string : null;
        }
    }
}
