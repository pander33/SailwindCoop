using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    /// <summary>Hands the stock Escape menu's clock ownership to co-op while a session runs.</summary>
    internal static class GameMenuPause
    {
        private static StartMenu _openMenu;
        private static bool _ownsClock;
        private static bool _savingOwnWorld;
        private static object _ownSaveHoldOwner;
        private static float _resumeScale;
        private static bool _resumeAutoSync;

        internal static bool InSession
        {
            get
            {
                var coop = CoopBehaviour.Instance;
                var net = coop != null ? coop.Net : null;
                return (net != null && net.Role != Role.None && net.State == LinkState.Connected &&
                        (net.Role != Role.Client || !coop.ClientAwaitingWorldSync)) ||
                       (coop != null && coop.IsDedicatedActive);
            }
        }

        internal static bool OwnsClock => _ownsClock;
        internal static bool SavingOwnWorld => _savingOwnWorld;

        internal static bool HoldsMovement =>
            _savingOwnWorld || (_openMenu != null && GameState.inCursorMenu && InSession);

        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            foreach (string method in new[] { "GameToSettings", "SettingsToGame" })
            {
                hooks.Install(typeof(StartMenu), method, Type.EmptyTypes, target => harmony.Patch(target,
                    transpiler: new HarmonyMethod(typeof(GameMenuPause), nameof(ReplaceClockWrites))));
            }
            hooks.Install(typeof(OVRPlayerController), nameof(OVRPlayerController.UpdateMovement), Type.EmptyTypes,
                target => harmony.Patch(target,
                    prefix: new HarmonyMethod(typeof(GameMenuPause), nameof(BeforeMovement))));
            PatchHealth.Report("Escape menu clock", hooks);
            if (hooks.Installed != hooks.Total) throw new InvalidOperationException(hooks.Detail);
        }

        private static bool BeforeMovement(OVRPlayerController __instance, ref Vector3 ___MoveThrottle)
        {
            try
            {
                if (!HoldsMovement || __instance != Refs.ovrController) return true;
                // Keep the controller's gravity and collision step while suppressing player input.
                ___MoveThrottle.x = 0f;
                ___MoveThrottle.z = 0f;
                return false;
            }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[GameMenuPause] BeforeMovement failed: " + error.Message);
                return true;
            }
        }

        private static IEnumerable<CodeInstruction> ReplaceClockWrites(IEnumerable<CodeInstruction> source,
            MethodBase __originalMethod)
        {
            var setScale = AccessTools.PropertySetter(typeof(Time), nameof(Time.timeScale));
            var setAutoSync = AccessTools.PropertySetter(typeof(Physics), nameof(Physics.autoSyncTransforms));
            var apply = AccessTools.Method(typeof(GameMenuPause),
                __originalMethod.Name == "GameToSettings" ? nameof(OpenClock) : nameof(CloseClock));
            var result = new List<CodeInstruction>();
            int scaleWrites = 0, syncWrites = 0;
            foreach (var instruction in source)
            {
                if (instruction.Calls(setScale))
                {
                    scaleWrites++;
                    var loadMenu = new CodeInstruction(OpCodes.Ldarg_0);
                    loadMenu.labels.AddRange(instruction.labels);
                    loadMenu.blocks.AddRange(instruction.blocks);
                    result.Add(loadMenu);
                    result.Add(new CodeInstruction(OpCodes.Call, apply));
                }
                else if (instruction.Calls(setAutoSync))
                {
                    syncWrites++;
                    var discard = new CodeInstruction(OpCodes.Pop);
                    discard.labels.AddRange(instruction.labels);
                    discard.blocks.AddRange(instruction.blocks);
                    result.Add(discard);
                }
                else result.Add(instruction);
            }
            if (scaleWrites != 1 || syncWrites != 1)
                throw new InvalidOperationException("Unexpected clock writes in " + __originalMethod.Name);
            return result;
        }

        private static void OpenClock(float scale, StartMenu menu)
        {
            try
            {
                bool wasOwning = _ownsClock;
                float savedScale = _resumeScale > 0f ? _resumeScale : 1f;
                bool savedAutoSync = _resumeAutoSync;
                _openMenu = menu;
                _ownsClock = false;
                if (!InSession && !_savingOwnWorld)
                {
                    if (wasOwning)
                    {
                        _resumeScale = savedScale;
                        _resumeAutoSync = savedAutoSync;
                        _ownsClock = true;
                        Time.timeScale = scale;
                        Physics.autoSyncTransforms = false;
                    }
                    else
                    {
                        TakeClock(scale);
                    }
                }
                else if (wasOwning)
                {
                    Time.timeScale = savedScale;
                    Physics.autoSyncTransforms = savedAutoSync;
                }
            }
            catch (Exception error) { Plugin.Logger.LogWarning("[GameMenuPause] OpenClock failed: " + error.Message); }
        }

        private static void CloseClock(float vanillaResumeScale, StartMenu menu)
        {
            try
            {
                if (_openMenu == menu)
                {
                    if (_ownsClock)
                    {
                        Time.timeScale = _resumeScale;
                        Physics.autoSyncTransforms = true;
                    }
                    _openMenu = null;
                    _ownsClock = false;
                }
                else if (!InSession)
                {
                    Time.timeScale = vanillaResumeScale;
                    Physics.autoSyncTransforms = true;
                }
            }
            catch (Exception error) { Plugin.Logger.LogWarning("[GameMenuPause] CloseClock failed: " + error.Message); }
        }

        internal static void HandOffToSession()
        {
            _resumeScale = 1f;
            _resumeAutoSync = true;
            if (_openMenu == null || !_ownsClock) return;
            Time.timeScale = 1f;
            Physics.autoSyncTransforms = true;
            _ownsClock = false;
        }

        internal static void ReturnToSolo()
        {
            if (_openMenu != null && !_ownsClock && !_savingOwnWorld && GameState.playing && GameState.inCursorMenu)
                TakeClock(0f);
        }

        /// <summary>Temporarily releases a solo Escape-menu pause so the game can save before joining,
        /// while keeping movement suppressed until the save completes or aborts.</summary>
        internal static bool BeginOwnSaveHold(object owner = null)
        {
            if (_savingOwnWorld) return false;
            _savingOwnWorld = true;
            _ownSaveHoldOwner = owner;
            if (_ownsClock)
            {
                Time.timeScale = _resumeScale > 0f ? _resumeScale : 1f;
                Physics.autoSyncTransforms = true;
                _ownsClock = false;
            }
            return true;
        }

        /// <summary>Ends the pre-join save hold, restoring the solo Escape-menu pause if the world stays open.</summary>
        internal static void EndOwnSaveHold(bool restorePause, object owner = null)
        {
            if (!ReleaseOwnSaveHold(owner)) return;
            if (restorePause && _openMenu != null && !_ownsClock && !InSession &&
                GameState.playing && GameState.inCursorMenu)
                TakeClock(0f);
        }

        private static bool ReleaseOwnSaveHold(object owner)
        {
            if (!_savingOwnWorld || !ReferenceEquals(_ownSaveHoldOwner, owner)) return false;
            _savingOwnWorld = false;
            _ownSaveHoldOwner = null;
            return true;
        }

        /// <summary>Clears static Escape-menu pause state across a full scene reload.</summary>
        internal static void Reset()
        {
            _openMenu = null;
            _ownsClock = false;
            _savingOwnWorld = false;
            _ownSaveHoldOwner = null;
            _resumeScale = 1f;
            _resumeAutoSync = true;
            Physics.autoSyncTransforms = true;
        }

        private static void TakeClock(float scale)
        {
            _resumeScale = Time.timeScale > 0f ? Time.timeScale : 1f;
            _resumeAutoSync = Physics.autoSyncTransforms;
            _ownsClock = true;
            Time.timeScale = scale;
            Physics.autoSyncTransforms = false;
        }

        internal static bool HasOpenWorldMenu(StartMenu menu) => _openMenu != null && _openMenu == menu;
    }
}
