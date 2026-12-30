using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Replicates Viking-D-Mike's Viking Horn 1.0.1 using start and stop events on the instrument channel.
    /// Item sync supplies the held pose. During remote playback, suppress the horn's idle fade until the stop event.
    /// </summary>
    public static class VikingHornCompat
    {
        public const string Guid = "com.hornmod.vikinghorn";
        private const string AssemblyName = "HornMod";

        public static bool IsInstalled { get; private set; }
        public static bool SyncEnabled { get => _syncEnabled && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _syncEnabled = value; }
        private static bool _syncEnabled;

        private static Type _hornType;          // HornItem (global namespace)
        private static MethodInfo _lateUpdate;  // public override void ExtraLateUpdate()
        private static FieldInfo _using;        // Blow input flag sampled before HornItem resets it
        private static FieldInfo _baseVolume;   // private float volumenOriginal

        // Last activity time for each remotely played horn
        private class RemoteBlow
        {
            public uint Actor;
            public float Since;
        }

        private static readonly Dictionary<ShipItem, RemoteBlow> _remote = new Dictionary<ShipItem, RemoteBlow>();
        private static readonly HashSet<ShipItem> _sentBlowing = new HashSet<ShipItem>();
        private static readonly List<ShipItem> _scratch = new List<ShipItem>();

        // Allow for pickup replication to arrive after the initial blow event.
        private const float BlowGrace = 2f;
        private const float TickInterval = 0.5f;
        private static float _nextTick;

        public static void Init()
        {
            IsInstalled = false;
            _syncEnabled = false;
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info == null)
                {
                    Plugin.Logger.LogInfo("[HornCompat] Viking Horn not installed.");
                    return;
                }
                IsInstalled = true;
                string version = info.Metadata.Version.ToString();

                var asm = info.Instance != null ? info.Instance.GetType().Assembly : null;
                asm = asm ?? AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == AssemblyName);

                _hornType = asm?.GetType("HornMod.HornItem") ?? asm?.GetType("HornItem");
                _lateUpdate = _hornType != null ? AccessTools.DeclaredMethod(_hornType, "ExtraLateUpdate", Type.EmptyTypes) : null;
                _using = _hornType != null ? AccessTools.Field(_hornType, "usando") : null;
                _baseVolume = _hornType != null ? AccessTools.Field(_hornType, "volumenOriginal") : null;

                _syncEnabled = _lateUpdate != null && _using != null && _baseVolume != null;
                if (_syncEnabled)
                    Plugin.Logger.LogInfo($"[HornCompat] Viking Horn v{version} detected; horn sound sync enabled.");
                else
                    Plugin.Logger.LogWarning($"[HornCompat] Viking Horn v{version} detected, but its members did not resolve. " +
                        "Horn sound sync disabled, so crewmates will not hear each other's horn. Check for a Sailwind Co-op update.");
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[HornCompat] Detection threw. Horn sound sync disabled. " + e);
            }
        }

        public static void ApplyPatches(HarmonyLib.Harmony harmony)
        {
            if (!_syncEnabled) return;
            try
            {
                harmony.Patch(_lateUpdate, prefix: new HarmonyMethod(typeof(VikingHornCompat), nameof(LateUpdatePrefix)));
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[HornCompat] Patching threw. Horn sound sync disabled. " + e);
            }
        }

        public static void Reset()
        {
            if (_remote.Count > 0)
            {
                foreach (var kvp in _remote)
                {
                    if (kvp.Key == null) continue;
                    var sound = kvp.Key.GetComponent<AudioSource>();
                    if (sound != null)
                    {
                        if (sound.isPlaying) sound.Stop();
                        sound.volume = ReadBaseVolume(kvp.Key);
                    }
                }
            }
            _remote.Clear();
            _sentBlowing.Clear();
        }

        private static float ReadBaseVolume(ShipItem item)
        {
            try { return (float)_baseVolume.GetValue(item); }
            catch { return 1f; }
        }

        private static void ApplyRemoteHornVolume(ShipItem item, AudioSource sound, float mult)
        {
            if (sound == null) return;
            if (mult <= 0.001f)
            {
                sound.volume = 0f;
                if (sound.isPlaying) sound.Stop();
                return;
            }
            sound.volume = ReadBaseVolume(item) * mult;
            if (!sound.isPlaying) sound.Play();
        }

        // Sample usando before ExtraLateUpdate resets it. Skip the idle fade while a remote blow is active.
        private static bool LateUpdatePrefix(ShipItem __instance)
        {
            try { return ReadHorn(__instance); }
            catch (Exception error) { PatchGuard.Fail(Report, error); return true; }
        }

        private static void Report(Exception error) => Plugin.Logger.LogWarning("[HornCompat] " + error.Message);

        private static bool ReadHorn(ShipItem __instance)
        {
            if (__instance == null || !CrewMusic.Active || !SyncEnabled) return true;

            if (__instance.held != null)
            {
                if (_remote.Remove(__instance))
                {
                    var sound = __instance.GetComponent<AudioSource>();
                    if (sound != null) sound.volume = ReadBaseVolume(__instance);
                }
                bool blowing = false;
                try { blowing = (bool)_using.GetValue(__instance); } catch { }
                if (blowing != _sentBlowing.Contains(__instance) && Send(__instance, blowing))
                {
                    if (blowing) _sentBlowing.Add(__instance); else _sentBlowing.Remove(__instance);
                }
                return true;
            }

            // Publish the stop transition when the local player releases or stows the horn.
            if (_sentBlowing.Remove(__instance)) Send(__instance, false);

            return !_remote.ContainsKey(__instance);
        }

        private static bool Send(ShipItem horn, bool blowing)
            => CrewMusic.Send(horn, CrewNoteKind.Horn, -1, blowing);

        /// <summary>Apply a horn event after the instrument handler has handled forwarding.</summary>
        public static void OnRemoteHorn(CrewNoteMsg packet)
        {
            if (!SyncEnabled) return;
            var item = ItemSync.Instance?.FindSharedItem(packet.ItemInstanceId, packet.PrefabIndex);
            if (item == null || !_hornType.IsInstanceOfType(item)) return;
            if (item.held != null)
            {
                if (_remote.Remove(item))
                {
                    var heldSound = item.GetComponent<AudioSource>();
                    if (heldSound != null) heldSound.volume = ReadBaseVolume(item);
                }
                return;
            }

            if (!packet.Playing)
            {
                if (_remote.TryGetValue(item, out var ending) && ending.Actor == packet.Actor)
                {
                    _remote.Remove(item);
                    var endSound = item.GetComponent<AudioSource>();
                    if (endSound != null) endSound.volume = ReadBaseVolume(item);
                }
                return;
            }

            if (!_remote.TryGetValue(item, out var current) || current.Actor != packet.Actor)
                _remote[item] = new RemoteBlow { Actor = packet.Actor, Since = Time.unscaledTime };
            else
                current.Since = Time.unscaledTime;
            var sound = item.GetComponent<AudioSource>();
            if (sound == null) return;
            ApplyRemoteHornVolume(item, sound, CrewMusic.InstrumentVolume);
        }

        public static void ClearRemoteActor(uint actor)
        {
            if (actor == 0 || _remote.Count == 0) return;
            _scratch.Clear();
            foreach (var kvp in _remote)
                if (kvp.Value.Actor == actor) _scratch.Add(kvp.Key);
            foreach (var item in _scratch)
            {
                if (item != null)
                {
                    var sound = item.GetComponent<AudioSource>();
                    if (sound != null)
                    {
                        if (sound.isPlaying) sound.Stop();
                        sound.volume = ReadBaseVolume(item);
                    }
                }
                _remote.Remove(item);
            }
            _scratch.Clear();
        }

        /// <summary>End remote playback when the horn disappears or changes hands away from its remote player.</summary>
        public static void Tick()
        {
            if (_remote.Count == 0 || Time.unscaledTime < _nextTick) return;
            _nextTick = Time.unscaledTime + TickInterval;

            float mult = CrewMusic.InstrumentVolume;
            _scratch.Clear();
            foreach (var kvp in _remote)
            {
                if (kvp.Key == null || kvp.Key.held != null) { _scratch.Add(kvp.Key); continue; }
                bool carried = ItemSync.Instance?.HeldByRemotePlayer(kvp.Key, kvp.Value.Actor) == true;
                if (!carried && Time.unscaledTime - kvp.Value.Since > BlowGrace) { _scratch.Add(kvp.Key); continue; }
                var sound = kvp.Key.GetComponent<AudioSource>();
                if (sound != null) ApplyRemoteHornVolume(kvp.Key, sound, mult);
            }
            foreach (var item in _scratch)
            {
                if (item != null)
                {
                    var sound = item.GetComponent<AudioSource>();
                    if (sound != null)
                    {
                        if (sound.isPlaying) sound.Stop();
                        sound.volume = ReadBaseVolume(item);
                    }
                }
                _remote.Remove(item);
            }
            _scratch.Clear();
        }

    }
}
