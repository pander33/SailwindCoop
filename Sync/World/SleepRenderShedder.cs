using System;
using System.Collections.Generic;
using System.Reflection;
using Crest;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Suspends 3D world rendering, Crest GPU updates, sail Cloth simulation and vSync behind the
    /// fully black sleep screen during <see cref="SleepFastForwardPhase.BlackoutCruise"/>.
    /// Keeps <c>Camera.main</c> enabled with <c>cullingMask = 0</c> so IMGUI overlays (F8, status, toasts)
    /// continue drawing cleanly over solid black. Strictly disabled in VR and when menus/photo mode are open.
    /// </summary>
    internal sealed class SleepRenderShedder
    {
        private const int LeaderTargetFrameRate = 240;
        private const int FollowerTargetFrameRate = 60;

        // UnityEngine.Cloth inherits directly from UnityEngine.Component (NOT Behaviour).
        private static readonly Type ClothType =
            Type.GetType("UnityEngine.Cloth, UnityEngine.ClothModule", throwOnError: false);
        private static readonly PropertyInfo ClothEnabledProp =
            ClothType?.GetProperty("enabled", BindingFlags.Public | BindingFlags.Instance);

        private struct SavedCamera
        {
            public Camera Cam;
            public bool Enabled;
        }

        internal static bool SkipCrestRender { get; private set; }
        internal static bool CrestPatchInstalled { get; private set; }

        private bool _active;
        private bool _activeIsLeader;
        private Camera _mainCam;
        private int _savedCullingMask;
        private CameraClearFlags _savedClearFlags;
        private Color _savedBgColor;
        private int _savedVSyncCount;
        private int _savedTargetFrameRate;
        private bool _savedFrameCaps;
        private readonly List<SavedCamera> _auxCams = new List<SavedCamera>(4);
        private readonly List<Component> _disabledCloths = new List<Component>(16);
        private readonly List<Rigidbody> _scratchBodies = new List<Rigidbody>(8);

        public bool Active => _active;

        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            hooks.Install(typeof(OceanRenderer), "RunUpdate", Type.EmptyTypes, target =>
            {
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(SleepRenderShedder), nameof(PreOceanRunUpdate)));
                CrestPatchInstalled = true;
            });
            PatchHealth.Report("Sleep fast-forward Crest", hooks);
            Plugin.Logger.LogInfo("[SleepRenderShedder] " + hooks.Detail);
        }

        private static bool PreOceanRunUpdate()
        {
            try
            {
                return !SkipCrestRender;
            }
            catch (Exception e)
            {
                SkipCrestRender = false;
                SleepFastForwardController.FaultAndRestore("PreOceanRunUpdate: " + e.Message);
                return true;
            }
        }

        public bool Activate(bool isLeader, bool skipCrest)
        {
            if (_active)
            {
                var currentMain = Camera.main;
                if (_mainCam == null || !_mainCam.isActiveAndEnabled || !ReferenceEquals(_mainCam, currentMain))
                {
                    // Camera.main changed or was disabled/destroyed while shedding: restore cleanly and re-acquire.
                    Restore();
                }
                else
                {
                    SkipCrestRender = skipCrest && CrestPatchInstalled;
                    if (_activeIsLeader != isLeader)
                    {
                        _activeIsLeader = isLeader;
                        Application.targetFrameRate = isLeader ? LeaderTargetFrameRate : FollowerTargetFrameRate;
                        if (isLeader)
                            DisableLeaderCloths();
                        else
                            RestoreCloths();
                    }
                    return true;
                }
            }

            try
            {
                var main = Camera.main;
                if (main == null) return false;

                _mainCam = main;
                _savedCullingMask = main.cullingMask;
                _savedClearFlags = main.clearFlags;
                _savedBgColor = main.backgroundColor;

                main.cullingMask = 0;
                main.clearFlags = CameraClearFlags.SolidColor;
                main.backgroundColor = Color.black;

                _auxCams.Clear();
                var allCams = Camera.allCameras;
                for (int i = 0; i < allCams.Length; i++)
                {
                    var cam = allCams[i];
                    if (cam == null || cam == main) continue;
                    if (string.Equals(cam.name, "UI camera", StringComparison.OrdinalIgnoreCase)) continue;
                    _auxCams.Add(new SavedCamera { Cam = cam, Enabled = cam.enabled });
                    cam.enabled = false;
                }

                _disabledCloths.Clear();
                if (isLeader)
                    DisableLeaderCloths();

                _savedVSyncCount = QualitySettings.vSyncCount;
                _savedTargetFrameRate = Application.targetFrameRate;
                _savedFrameCaps = true;
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = isLeader ? LeaderTargetFrameRate : FollowerTargetFrameRate;

                SkipCrestRender = skipCrest && CrestPatchInstalled;
                _activeIsLeader = isLeader;
                _active = true;
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[SleepRenderShedder] Activate failed: " + e.Message);
                Restore();
                return false;
            }
        }

        private void DisableLeaderCloths()
        {
            if (ClothType == null || ClothEnabledProp == null) return;
            _scratchBodies.Clear();
            CoopBehaviour.Instance?.Boats?.CopySimulatedBodies(_scratchBodies);
            for (int i = 0; i < _scratchBodies.Count; i++)
            {
                var rb = _scratchBodies[i];
                if (rb == null) continue;
                var comps = rb.GetComponentsInChildren(ClothType, true);
                for (int c = 0; c < comps.Length; c++)
                {
                    var comp = comps[c];
                    if (comp == null) continue;
                    try
                    {
                        if (ClothEnabledProp.GetValue(comp, null) is bool en && en)
                        {
                            ClothEnabledProp.SetValue(comp, false, null);
                            _disabledCloths.Add(comp);
                        }
                    }
                    catch { }
                }
            }
            _scratchBodies.Clear();
        }

        private void RestoreCloths()
        {
            if (ClothEnabledProp == null) { _disabledCloths.Clear(); return; }
            for (int i = 0; i < _disabledCloths.Count; i++)
            {
                var comp = _disabledCloths[i];
                if (comp == null) continue;
                try { ClothEnabledProp.SetValue(comp, true, null); }
                catch { }
            }
            _disabledCloths.Clear();
        }

        public void Restore()
        {
            SkipCrestRender = false;
            if (!_active && _mainCam == null && !_savedFrameCaps && _auxCams.Count == 0 && _disabledCloths.Count == 0)
                return;

            try
            {
                if (_mainCam != null)
                {
                    _mainCam.cullingMask = _savedCullingMask;
                    _mainCam.clearFlags = _savedClearFlags;
                    _mainCam.backgroundColor = _savedBgColor;
                }
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[SleepRenderShedder] Restore mainCam: " + e.Message); }

            for (int i = 0; i < _auxCams.Count; i++)
            {
                try
                {
                    if (_auxCams[i].Cam != null)
                        _auxCams[i].Cam.enabled = _auxCams[i].Enabled;
                }
                catch { }
            }
            _auxCams.Clear();

            RestoreCloths();

            if (_savedFrameCaps)
            {
                try
                {
                    QualitySettings.vSyncCount = _savedVSyncCount;
                    Application.targetFrameRate = _savedTargetFrameRate;
                }
                catch (Exception e) { Plugin.Logger?.LogWarning("[SleepRenderShedder] Restore frame caps: " + e.Message); }
                _savedFrameCaps = false;
            }

            _mainCam = null;
            _activeIsLeader = false;
            _active = false;
        }
    }
}
