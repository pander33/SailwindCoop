using System;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Harmony patches capturing local player action sounds (drinking, eating loop, pipe exhale,
    /// elixir consumption, liquid pouring) and forwarding them to <see cref="PlayerActionSoundSync"/>.
    /// </summary>
    public static class PlayerSoundPatches
    {
        private const float LoopKeepaliveSec = 3.5f;
        private static readonly FieldInfo EatAudioField = AccessTools.Field(typeof(MouthCol), "eatAudio");
        private static bool _wasEating;
        private static float _nextEatKeepaliveAt;
        private static bool _mouthUpdateWarned;

        public static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            TryPatch(harmony, hooks, typeof(MouthCol), "PlayDrinkSound", Type.EmptyTypes, postfixName: nameof(PostDrinkSound));
            TryPatch(harmony, hooks, typeof(MouthCol), "Update", Type.EmptyTypes, postfixName: nameof(PostMouthUpdate));
            TryPatch(harmony, hooks, typeof(PipeExhaleEffect), "Exhale", new[] { typeof(float) }, postfixName: nameof(PostPipeExhale));
            TryPatch(harmony, hooks, typeof(ShipItemElixir), "OnAltActivate", Type.EmptyTypes,
                prefixName: nameof(PreElixirAltActivate), postfixName: nameof(PostElixirAltActivate));
            TryPatch(harmony, hooks, typeof(ShipItemRandomElixir), "OnAltActivate", Type.EmptyTypes,
                prefixName: nameof(PreElixirAltActivate), postfixName: nameof(PostElixirAltActivate));
            TryPatch(harmony, hooks, typeof(UISoundPlayer), "PlayLiquidPourSound", Type.EmptyTypes, postfixName: nameof(PostLiquidPour));
            PatchHealth.Report("PlayerSounds", hooks);
            Plugin.Logger.LogInfo("[PlayerSoundPatches] " + hooks.Detail);
        }

        internal static void Reset()
        {
            _wasEating = false;
            _nextEatKeepaliveAt = 0f;
            _mouthUpdateWarned = false;
        }

        private static bool TryPatch(Harmony harmony, PatchHookCatalog hooks,
            Type type, string method, Type[] args, string prefixName = null, string postfixName = null)
        {
            bool ok = hooks.Install(type, method, args, target =>
            {
                HarmonyMethod prefix = prefixName == null ? null : Callback(prefixName);
                HarmonyMethod postfix = postfixName == null ? null : Callback(postfixName);
                harmony.Patch(target, prefix: prefix, postfix: postfix);
            });
            if (!ok) WarnPatch("[PlayerSoundPatches] role=initializing required hook " +
                PatchHookCatalog.Signature(type.Name, method, args) +
                " missing/failed; " + hooks.Detail);
            return ok;
        }

        private static HarmonyMethod Callback(string name)
        {
            var method = typeof(PlayerSoundPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
            if (method == null) throw new MissingMethodException(typeof(PlayerSoundPatches).Name, name);
            return new HarmonyMethod(method);
        }

        private static void WarnPatch(string message)
        {
            try { Plugin.Logger?.LogWarning(message); } catch { }
        }

        private static void PostDrinkSound()
        {
            try
            {
                PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.Drink);
            }
            catch (Exception e)
            {
                WarnPatch("[PlayerSoundPatches] PostDrinkSound: " + e.Message);
            }
        }

        private static void PostMouthUpdate(MouthCol __instance)
        {
            try
            {
                if (__instance == null || CoopBehaviour.Instance?.PlayingCoop != true)
                {
                    _wasEating = false;
                    return;
                }
                if (EatAudioField == null) return;
                var eatAudio = EatAudioField.GetValue(__instance) as AudioSource;
                bool eating = eatAudio != null && eatAudio.isPlaying;
                float now = Time.unscaledTime;
                if (!eating)
                {
                    _nextEatKeepaliveAt = 0f;
                    if (!_wasEating) return;
                    _wasEating = false;
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.EatLoop, 0);
                    return;
                }
                if (!_wasEating || now >= _nextEatKeepaliveAt)
                {
                    _wasEating = true;
                    _nextEatKeepaliveAt = now + LoopKeepaliveSec;
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.EatLoop, 1);
                }
            }
            catch (Exception e)
            {
                if (!_mouthUpdateWarned)
                {
                    _mouthUpdateWarned = true;
                    WarnPatch("[PlayerSoundPatches] PostMouthUpdate: " + e.Message);
                }
            }
        }

        private static void PostPipeExhale(float __0)
        {
            try
            {
                float scaled = float.IsNaN(__0) || float.IsInfinity(__0) ? 0f : __0 * 25f;
                byte param = (byte)Mathf.Clamp(Mathf.RoundToInt(scaled), 1, 255);
                PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.PipeExhale, 0, param);
            }
            catch (Exception e)
            {
                WarnPatch("[PlayerSoundPatches] PostPipeExhale: " + e.Message);
            }
        }

        private static void PreElixirAltActivate(ShipItem __instance, out bool __state)
        {
            __state = false;
            try
            {
                __state = __instance != null && __instance.sold && !InteractionContext.Suppressed;
            }
            catch (Exception e)
            {
                WarnPatch("[PlayerSoundPatches] PreElixirAltActivate: " + e.Message);
            }
        }

        private static void PostElixirAltActivate(bool __state)
        {
            try
            {
                if (__state)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.Elixir);
            }
            catch (Exception e)
            {
                WarnPatch("[PlayerSoundPatches] PostElixirAltActivate: " + e.Message);
            }
        }

        private static void PostLiquidPour()
        {
            try
            {
                if (CoopBehaviour.Instance?.PlayingCoop == true &&
                    !InteractionContext.Suppressed &&
                    ItemSync.Instance?.LocalHeldItem is ShipItemBottle)
                {
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.Pour);
                }
            }
            catch (Exception e)
            {
                WarnPatch("[PlayerSoundPatches] PostLiquidPour: " + e.Message);
            }
        }
    }
}
