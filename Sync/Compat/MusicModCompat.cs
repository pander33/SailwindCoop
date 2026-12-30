using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Configuration;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Replicates instrument input for Viking-D-Mike's MusicMod 1.1.2. Lute and drum strikes travel as individual events.
    /// Flute and hurdy-gurdy packets carry play mode and note index. The receiver supplies that input to MusicMod
    /// so its own audio code handles pitch changes, crossfades and the drone.
    /// </summary>
    public static class MusicModCompat
    {
        public const string Guid = "com.vikingdmike.musicmod";
        private const string AssemblyName = "LaudMod";

        public static bool IsInstalled { get; private set; }
        public static bool SyncEnabled { get => _syncEnabled && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _syncEnabled = value; }
        private static bool _syncEnabled;

        private static Type _instrumentType;    // LaudMod.InstrumentoItem
        private static Type _pianoType, _citaraType;
        private static Type _fluteType;         // LaudMod.FlautaItem (the hurdy-gurdy derives from it)
        private static MethodInfo _strike;      // protected void Golpe(int)
        private static MethodInfo _fluteRead;   // protected override void LeerTeclas(bool), FlautaItem
        private static MethodInfo _gurdyRead;   // protected override void LeerTeclas(bool), ZanfonaItem (may be absent)
        private static FieldInfo _playing;      // protected bool tocando (InstrumentoItem)
        private static FieldInfo _note;         // private int notaActual (FlautaItem)
        private static PropertyInfo _data;      // public abstract Instrumento Datos
        private static FieldInfo _keys;         // public ConfigEntry<KeyCode>[] Teclas (Instrumento)

        private static readonly MethodInfo InputGetKeyDown = AccessTools.Method(typeof(Input), nameof(Input.GetKeyDown), new[] { typeof(KeyCode) });
        private static readonly MethodInfo InputGetKey = AccessTools.Method(typeof(Input), nameof(Input.GetKey), new[] { typeof(KeyCode) });

        // Ignore strikes triggered by incoming packets when capturing local input.
        private static bool _applying;

        /// <summary>Tracks a remote sustained note and the local key that plays it.</summary>
        private class RemoteVoice
        {
            public uint Actor;
            public float Since;
            public int Note = -1;
            public KeyCode Key = KeyCode.None;
        }

        private sealed class SourceScaleState
        {
            public float UnscaledVolume;
            public bool Scaled;
        }

        private static readonly Dictionary<AudioSource, SourceScaleState> _sourceScales = new Dictionary<AudioSource, SourceScaleState>();
        private static readonly Dictionary<ShipItem, RemoteVoice> _remote = new Dictionary<ShipItem, RemoteVoice>();

        /// <summary>Last play mode and note index sent for a locally held instrument.</summary>
        private struct SentState
        {
            public bool Playing;
            public int Note;
        }

        private static readonly Dictionary<ShipItem, SentState> _sent = new Dictionary<ShipItem, SentState>();
        private static readonly List<ShipItem> _scratch = new List<ShipItem>();


        // Allow a note packet to arrive before the corresponding pickup becomes visible.
        private const float VoiceGrace = 2f;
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
                    Plugin.Logger.LogInfo("[MusicCompat] MusicMod not installed.");
                    return;
                }
                IsInstalled = true;
                string version = info.Metadata.Version.ToString();

                var asm = info.Instance != null ? info.Instance.GetType().Assembly : null;
                asm = asm ?? AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == AssemblyName);

                _instrumentType = asm?.GetType("LaudMod.InstrumentoItem");
                _pianoType = asm?.GetType("LaudMod.PianoItem");
                _citaraType = asm?.GetType("LaudMod.CitaraItem");
                _fluteType = asm?.GetType("LaudMod.FlautaItem");
                var gurdyType = asm?.GetType("LaudMod.ZanfonaItem");
                var dataType = asm?.GetType("LaudMod.Instrumento");

                _strike = _instrumentType != null ? AccessTools.Method(_instrumentType, "Golpe", new[] { typeof(int) }) : null;
                _playing = _instrumentType != null ? AccessTools.Field(_instrumentType, "tocando") : null;
                _data = _instrumentType != null ? AccessTools.Property(_instrumentType, "Datos") : null;
                _fluteRead = _fluteType != null ? AccessTools.DeclaredMethod(_fluteType, "LeerTeclas", new[] { typeof(bool) }) : null;
                _note = _fluteType != null ? AccessTools.Field(_fluteType, "notaActual") : null;
                _gurdyRead = gurdyType != null ? AccessTools.DeclaredMethod(gurdyType, "LeerTeclas", new[] { typeof(bool) }) : null;
                _keys = dataType != null ? AccessTools.Field(dataType, "Teclas") : null;

                _syncEnabled = _strike != null && _playing != null && _data != null && _fluteRead != null && _note != null
                              && _keys != null && InputGetKeyDown != null && InputGetKey != null;
                if (_syncEnabled)
                    Plugin.Logger.LogInfo($"[MusicCompat] MusicMod v{version} detected; instrument sync enabled" +
                                       (_gurdyRead == null ? " (no hurdy-gurdy in this version)." : "."));
                else
                    Plugin.Logger.LogWarning($"[MusicCompat] MusicMod v{version} detected, but its members did not resolve. " +
                        "Instrument sync disabled, so crewmates will not hear each other play. Check for a Sailwind Co-op update.");
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[MusicCompat] Detection threw. Instrument sync disabled. " + e);
            }
        }

        public static void ApplyPatches(HarmonyLib.Harmony harmony)
        {
            if (!_syncEnabled) return;
            try
            {
                harmony.Patch(_strike,
                    prefix: new HarmonyMethod(typeof(MusicModCompat), nameof(StrikePrefix)),
                    postfix: new HarmonyMethod(typeof(MusicModCompat), nameof(StrikePostfix)));
                harmony.Patch(_fluteRead,
                    prefix: new HarmonyMethod(typeof(MusicModCompat), nameof(ReadPrefix)),
                    postfix: new HarmonyMethod(typeof(MusicModCompat), nameof(FluteReadPostfix)),
                    transpiler: new HarmonyMethod(typeof(MusicModCompat), nameof(FluteReadTranspiler)));
                // Set activo before the hurdy-gurdy updates its drone and crank.
                if (_gurdyRead != null)
                    harmony.Patch(_gurdyRead, prefix: new HarmonyMethod(typeof(MusicModCompat), nameof(ReadPrefix)));
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[MusicCompat] Patching threw. Instrument sync disabled. " + e);
            }
        }

        public static void Reset()
        {
            foreach (var kvp in _sourceScales)
            {
                if (kvp.Key != null && kvp.Value.Scaled)
                    kvp.Key.volume = kvp.Value.UnscaledVolume;
            }
            _sourceScales.Clear();
            _remote.Clear();
            _sent.Clear();
            _applying = false;
        }

        private static void RestoreItemSources(ShipItem item)
        {
            if (item == null || _sourceScales.Count == 0) return;
            AudioSource[] sources = item.GetComponentsInChildren<AudioSource>(true);
            for (int i = 0; i < sources.Length; i++)
            {
                AudioSource src = sources[i];
                if (src != null && _sourceScales.TryGetValue(src, out var st) && st.Scaled)
                {
                    src.volume = st.UnscaledVolume;
                    st.Scaled = false;
                }
            }
        }

        private static void ScaleItemSources(ShipItem item, float mult)
        {
            if (item == null) return;
            AudioSource[] sources = item.GetComponentsInChildren<AudioSource>(true);
            for (int i = 0; i < sources.Length; i++)
            {
                AudioSource src = sources[i];
                if (src == null) continue;
                if (!_sourceScales.TryGetValue(src, out var st))
                {
                    st = new SourceScaleState();
                    _sourceScales[src] = st;
                }
                if (!st.Scaled)
                    st.UnscaledVolume = src.volume;
                src.volume = st.UnscaledVolume * mult;
                st.Scaled = true;
            }
        }

        private static bool IsLocallyPlayingInstrument(ShipItem item)
        {
            if (item == null) return false;
            if (item.held != null) return true;
            // Standing instruments in MusicMod 1.4.0 (PianoItem, CitaraItem) are played while placed
            // on a deck or surface: TocarColocado(true) sets tocando = true while held remains null.
            if (_playing == null || _remote.ContainsKey(item) ||
                (_pianoType?.IsInstanceOfType(item) != true && _citaraType?.IsInstanceOfType(item) != true)) return false;
            try { return (bool)_playing.GetValue(item); }
            catch { return false; }
        }

        // Capturing local input

        private static void StrikePrefix(ShipItem __instance)
        {
            try
            {
                if (!_applying && IsLocallyPlayingInstrument(__instance))
                    RestoreItemSources(__instance);
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void StrikePostfix(ShipItem __instance, int nota)
        {
            try
            {
                if (!CrewMusic.Active || !SyncEnabled || _applying || !IsLocallyPlayingInstrument(__instance)) return;
                CrewMusic.Send(__instance, CrewNoteKind.Strike, nota, true);
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void FluteReadPostfix(ShipItem __instance)
        {
            try { FluteReadPostfixCore(__instance); }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void FluteReadPostfixCore(ShipItem __instance)
        {
            if (!CrewMusic.Active || !SyncEnabled || __instance == null) return;

            bool inOurHands = __instance.held != null;
            // ReadPrefix restores the previous source volumes before every read.
            // Remote playback must be mixed even if this peer never sent a note for the item.
            if (!inOurHands && _remote.ContainsKey(__instance))
            {
                float mult = CrewMusic.InstrumentVolume;
                if (mult < 0.999f)
                    ScaleItemSources(__instance, mult);
            }

            bool known = _sent.TryGetValue(__instance, out var last);
            if (!inOurHands && !known) return;

            var now = new SentState { Playing = false, Note = -1 };
            if (inOurHands)
            {
                now.Playing = (bool)_playing.GetValue(__instance);
                now.Note = now.Playing ? (int)_note.GetValue(__instance) : -1;
            }
            bool silent = !now.Playing && now.Note < 0;
            if (known ? (now.Playing == last.Playing && now.Note == last.Note) : silent) return;

            if (CrewMusic.Send(__instance, CrewNoteKind.Voice, now.Note, now.Playing))
            {
                if (silent) _sent.Remove(__instance);
                else _sent[__instance] = now;
            }
        }

        // Instrument playback

        public static void OnRemoteNote(CrewNoteMsg packet)
        {
            if (packet.Kind == CrewNoteKind.Horn) { VikingHornCompat.OnRemoteHorn(packet); return; }
            if (!SyncEnabled) return;

            var item = ItemSync.Instance?.FindSharedItem(packet.ItemInstanceId, packet.PrefabIndex);
            if (item == null || !_instrumentType.IsInstanceOfType(item)) return;
            // Local input takes over as soon as the instrument is picked up here.
            if (item.held != null)
            {
                _remote.Remove(item);
                RestoreItemSources(item);
                return;
            }

            if (packet.Kind == CrewNoteKind.Strike)
            {
                float mult = CrewMusic.InstrumentVolume;
                if (mult <= 0.001f) return;
                _applying = true;
                try
                {
                    RestoreItemSources(item);
                    ScaleItemSources(item, mult);
                    _strike.Invoke(item, new object[] { (int)packet.Note });
                }
                catch (Exception e) { Plugin.Logger.LogWarning($"[MusicCompat] Could not play a crewmate's note on {item.name}: {e.Message}"); }
                finally { _applying = false; }
                return;
            }

            if (!_fluteType.IsInstanceOfType(item)) return;
            if (!packet.Playing)
            {
                if (_remote.TryGetValue(item, out var ending) && ending.Actor == packet.Actor)
                    _remote.Remove(item);
                return;
            }
            if (!_remote.TryGetValue(item, out var voice) || voice.Actor != packet.Actor)
            {
                voice = new RemoteVoice { Actor = packet.Actor, Since = Time.unscaledTime };
                _remote[item] = voice;
            }
            voice.Note = packet.Note;
            voice.Key = KeyFor(item, packet.Note);
        }

        /// <summary>
        /// Release sustained notes when the instrument disappears, changes to local control or loses its remote holder.
        /// </summary>
        public static void ClearRemoteActor(uint actor)
        {
            if (actor == 0 || _remote.Count == 0) return;
            _scratch.Clear();
            foreach (var kvp in _remote)
                if (kvp.Value.Actor == actor) _scratch.Add(kvp.Key);
            foreach (var item in _scratch)
            {
                _remote.Remove(item);
                RestoreItemSources(item);
            }
            _scratch.Clear();
        }

        public static void Tick()
        {
            if (_remote.Count == 0 || Time.unscaledTime < _nextTick) return;
            _nextTick = Time.unscaledTime + TickInterval;

            _scratch.Clear();
            foreach (var kvp in _remote)
            {
                if (kvp.Key == null || kvp.Key.held != null) { _scratch.Add(kvp.Key); continue; }
                bool carried = ItemSync.Instance?.HeldByRemotePlayer(kvp.Key, kvp.Value.Actor) == true;
                if (!carried && Time.unscaledTime - kvp.Value.Since > VoiceGrace) _scratch.Add(kvp.Key);
            }
            foreach (var item in _scratch)
            {
                _remote.Remove(item);
                RestoreItemSources(item);
            }
            _scratch.Clear();
        }

        // Enable sustained playback on the receiver even though its local player is empty-handed.
        private static void ReadPrefix(ShipItem __instance, ref bool activo)
        {
            try
            {
                if (_sourceScales.Count > 0 && __instance != null)
                    RestoreItemSources(__instance);
                if (_remote.Count == 0 || __instance == null || __instance.held != null) return;
                if (_remote.ContainsKey(__instance))
                    activo = CrewMusic.InstrumentVolume > 0.001f;
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static IEnumerable<CodeInstruction> FluteReadTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var keyDown = AccessTools.Method(typeof(MusicModCompat), nameof(KeyDown));
            var key = AccessTools.Method(typeof(MusicModCompat), nameof(KeyHeld));
            int swapped = 0;
            foreach (var ci in instructions)
            {
                bool isDown = ci.Calls(InputGetKeyDown);
                if (isDown || ci.Calls(InputGetKey))
                {
                    // Preserve the KeyCode operand and push the instrument as the second argument.
                    var self = new CodeInstruction(OpCodes.Ldarg_0);
                    self.labels.AddRange(ci.labels);
                    self.blocks.AddRange(ci.blocks);
                    ci.labels.Clear();
                    ci.blocks.Clear();
                    yield return self;
                    yield return new CodeInstruction(OpCodes.Call, isDown ? keyDown : key) { labels = ci.labels, blocks = ci.blocks };
                    swapped++;
                    continue;
                }
                yield return ci;
            }
            if (swapped == 0)
                Plugin.Logger.LogWarning("[MusicCompat] Found no key reads in the flute's LeerTeclas; held notes from crewmates will be silent.");
        }

        // Report both a press and a hold for the remote note. The flute uses those checks to select and sustain it.
        public static bool KeyDown(KeyCode code, ShipItem self)
        {
            if (_remote.Count != 0 && self != null && self.held == null && _remote.TryGetValue(self, out var voice))
                return voice.Note >= 0 && code == voice.Key && code != KeyCode.None;
            var coop = Runtime.CoopBehaviour.Instance;
            if (Runtime.CoopKeybinds.SuppressGameplayInput || (coop != null && coop.MenuTypingText)) return false;
            return Input.GetKeyDown(code);
        }

        public static bool KeyHeld(KeyCode code, ShipItem self)
        {
            if (_remote.Count != 0 && self != null && self.held == null && _remote.TryGetValue(self, out var voice))
                return voice.Note >= 0 && code == voice.Key && code != KeyCode.None;
            var coop = Runtime.CoopBehaviour.Instance;
            if (Runtime.CoopKeybinds.SuppressGameplayInput || (coop != null && coop.MenuTypingText)) return false;
            return Input.GetKey(code);
        }

        private static void Report(Exception error) => Plugin.Logger.LogWarning("[MusicCompat] " + error.Message);

        // Note and instrument lookup

        // Resolve the transmitted note index against local bindings. If indices share a key, MusicMod selects the higher one.
        private static KeyCode KeyFor(ShipItem item, int note)
        {
            if (note < 0) return KeyCode.None;
            try
            {
                var data = _data.GetValue(item, null);
                var keys = data != null ? _keys.GetValue(data) as ConfigEntry<KeyCode>[] : null;
                if (keys == null || note >= keys.Length || keys[note] == null) return KeyCode.None;
                return keys[note].Value;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning($"[MusicCompat] Could not read the note keys of {item.name}: {e.Message}");
                return KeyCode.None;
            }
        }

    }
}
