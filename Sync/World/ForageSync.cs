using System;
using System.Collections.Generic;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Forage spots (game 0.40: <c>WorldItemSpawner</c>, mushrooms and coconuts on islands).
    /// <para>The game spawns the spot's item on every machine for itself (sold, not in the save,
    /// frozen) and keeps a respawn time per spot in <c>ItemSpawners.cooldowns</c>, which is saved.
    /// The item enters the save only when it is taken in hand: <c>WorldItemSpawner.Update</c> sees
    /// <c>item.held</c>, writes the cooldown, registers the item and forgets it. Until then the item
    /// has no instance id, so <see cref="ItemSync"/> does not see it; the copies on each machine
    /// stand at different places (the spot's randomizer is local) and that is left as it is.</para>
    /// <para>On a pickup the taker sends <see cref="ForageTakenMsg"/>: the others remove their item
    /// of that spot and take the taker's cooldown, so the spot respawns together. WorldServer
    /// retains the cooldown for catch-up. The picked item becomes shared separately through
    /// <see cref="ItemSync.NotifyClientAuthored"/>, just as bought goods do.</para>
    /// <para>When loading the world snapshot rewrites local cooldowns, the client can apply
    /// the targets already projected from the same WorldServer again.</para>
    /// <para>Two players picking the same spot within one round trip keep one item each.</para>
    /// </summary>
    public sealed class ForageSync
    {
        public static ForageSync Instance { get; private set; }

        /// <summary>WorldServer takes received in this session, by spot, until the next save load.</summary>
        private readonly Dictionary<int, float> _receivedTakes = new Dictionary<int, float>();

        internal ForageSync() => Instance = this;

        /// <summary>A session is up: forage spots are kept in step.</summary>
        internal bool Active => SessionGateway.IsGameplayConnected();
        internal bool IsGuest => SessionGateway.IsDedicatedPlaying;
        /// <summary>Only solo play or each bubble's leader runs <c>RandomFloatingItemSpawner</c>.</summary>
        internal bool CanRunFloatingSpawner => !SessionGateway.IsDedicatedActive || SessionGateway.IsBubbleLeader();

        /// <summary>The local player took the item of a forage spot (called after the game's Update).</summary>
        internal void OnLocalTaken(int spawner, ShipItem item)
        {
            if (!Active) return;
            if (!ForagePatches.TryGetCooldown(spawner, out float cooldown)) return;
            SessionGateway.Send(new ForageTakenMsg { Spawner = spawner, Cooldown = cooldown },
                           LiteNetLib.DeliveryMethod.ReliableOrdered);
            if (item != null)
            {
                // The native Update has assigned the forage item's save identity. Publish a
                // first held coconut before the next Eat, never synthesize it from Eat itself.
                ItemSync.Instance?.NotifyFirstNativeCoconutPickup(item);
                ItemSync.Instance?.NotifyClientAuthored(item);
            }
            Log("took spot=" + spawner + " cooldown=" + cooldown.ToString("0") +
                (item != null ? " '" + item.name + "'" : ""));
        }

        // Stage only targets from the same WorldServer route. Catch-up must not
        // require live input readiness before it can restore a local cooldown.
        internal bool RecordServerTake(ForageTakenMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (msg == null || !SessionGateway.IsFromServer(fromPeer)) return false;
            if (IsGuest) _receivedTakes[msg.Spawner] = msg.Cooldown;
            return true;
        }

        public void OnForageTaken(ForageTakenMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (!RecordServerTake(msg, fromPeer)) return;
            try
            {
                if (msg.Cooldown == 0f)
                {
                    // Server expiration signal: clear any pending removal and mark the spot ready
                    // without destroying an item that may have already respawned locally on this frame.
                    ForagePatches.CancelDeferred(msg.Spawner);
                    if (ForagePatches.SetReady(msg.Spawner))
                        Log("spot=" + msg.Spawner + " ready to respawn");
                    return;
                }
                if (!ForagePatches.SetCooldown(msg.Spawner, msg.Cooldown))
                {
                    string role = CoopBehaviour.Instance?.PacketDiagnosticRole ?? "WorldServerClient";
                    Plugin.Logger.LogInfo("[ForageSync] role=" + role + " no spot " + msg.Spawner);
                    return;
                }
                string removed = ForagePatches.RemoveSpawned(msg.Spawner);
                Log("spot=" + msg.Spawner + " taken elsewhere, cooldown=" + msg.Cooldown.ToString("0") +
                    (removed != null ? ", " + removed : ""));
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[ForageSync] OnForageTaken: " + e.Message); }
        }

        /// <summary>
        /// Client: the game has just loaded a save and written its cooldowns. A take received before
        /// that came after the host wrote the save; write it again. Held only until this load:
        /// a session loads the host's save once.
        /// </summary>
        internal void AfterSaveLoaded()
        {
            if (!IsGuest || _receivedTakes.Count == 0) return;
            int applied = 0;
            foreach (var take in _receivedTakes)
            {
                bool ok = take.Value == 0f
                    ? ForagePatches.SetReady(take.Key)
                    : ForagePatches.SetCooldown(take.Key, take.Value);
                if (ok) applied++;
            }
            Log("save loaded: wrote " + applied + " of " + _receivedTakes.Count + " takes received before it");
            _receivedTakes.Clear();
        }

        public void Clear()
        {
            _receivedTakes.Clear();
            ForagePatches.ClearDeferred();
        }

        private static void Log(string text) => Plugin.Logger.LogInfo("[ForageSync] " + text);
    }

    /// <summary>
    /// Harmony bridge for <see cref="ForageSync"/>: a prefix/postfix pair on
    /// <c>WorldItemSpawner.Update</c> notices the moment the game lets go of a held spot item, and
    /// a postfix of <c>SaveLoadManager.LoadGame</c> writes back takes a client received early.
    /// </summary>
    public static class ForagePatches
    {
        private static Type _spawnerType;
        private static AccessTools.FieldRef<object, ShipItem> _item;
        private static AccessTools.FieldRef<object, int> _index;

        /// <summary>
        /// Spots whose item was taken elsewhere in the frame the item appeared here. The game's own
        /// <c>FreezeItem</c> coroutine reads the item at the end of that frame, so it is removed on
        /// a later Update of the spot instead.
        /// </summary>
        private static readonly HashSet<int> _deferred = new HashSet<int>();

        public static void Apply(Harmony harmony)
        {
            var floatingSpawner = typeof(WorldItemSpawner).Assembly.GetType("RandomFloatingItemSpawner");
            if (floatingSpawner != null)
            {
                var hooks = new PatchHookCatalog();
                hooks.Install(floatingSpawner, "Update", Type.EmptyTypes, m => harmony.Patch(m,
                    prefix: new HarmonyMethod(typeof(ForagePatches), nameof(PreFloatingUpdate))));
                PatchHealth.Report("Floating items", hooks);
            }
            _spawnerType = AccessTools.TypeByName("WorldItemSpawner");
            if (_spawnerType == null) throw new MissingMemberException("WorldItemSpawner (game 0.40 forage spots)");
            _item = AccessTools.FieldRefAccess<ShipItem>(_spawnerType, "item");
            _index = AccessTools.FieldRefAccess<int>(_spawnerType, "itemSpawnerIndex");
            var update = AccessTools.Method(_spawnerType, "Update");
            if (update == null) throw new MissingMethodException("WorldItemSpawner.Update");
            harmony.Patch(update,
                prefix: new HarmonyMethod(typeof(ForagePatches), nameof(PreUpdate)),
                postfix: new HarmonyMethod(typeof(ForagePatches), nameof(PostUpdate)));

            bool load = false;
            try
            {
                var loadGame = AccessTools.Method(typeof(SaveLoadManager), "LoadGame", new[] { typeof(int) });
                if (loadGame != null)
                {
                    harmony.Patch(loadGame, postfix: new HarmonyMethod(typeof(ForagePatches), nameof(PostLoadGame)));
                    load = true;
                }
            }
            catch (Exception e) { Warn("LoadGame: " + e.Message); }

            Plugin.Logger.LogInfo("[ForagePatches] WorldItemSpawner.Update patched, LoadGame=" + load);
            SailwindCoop.Runtime.PatchHealth.Report("Forage", load ? 2 : 1, 2);
        }

        // Registered floating items are replicated by ItemSync; run the spawner in solo play and on each bubble leader.
        private static bool PreFloatingUpdate() => ForageSync.Instance?.CanRunFloatingSpawner != false;

        private static void PreUpdate(object __instance, out ShipItem __state)
        {
            __state = null;
            try
            {
                var sync = ForageSync.Instance;
                if (sync == null || !sync.Active) return;
                var item = _item(__instance);
                if (item == null) return;
                if (_deferred.Count > 0 && _deferred.Remove(_index(__instance)) && item.held == null)
                {
                    _item(__instance) = null;
                    UnityEngine.Object.Destroy(item.gameObject);
                    return;
                }
                if (item.held != null) __state = item;
            }
            catch (Exception e) { Warn("PreUpdate: " + e.Message); }
        }

        private static void PostUpdate(object __instance, ShipItem __state)
        {
            try
            {
                if (__state == null) return;
                if (_item(__instance) != null) return;   // the game did not let go
                ForageSync.Instance?.OnLocalTaken(_index(__instance), __state);
            }
            catch (Exception e) { Warn("PostUpdate: " + e.Message); }
        }

        private static void PostLoadGame()
        {
            try { ForageSync.Instance?.AfterSaveLoaded(); }
            catch (Exception e) { Warn("PostLoadGame: " + e.Message); }
        }

        internal static bool TryGetCooldown(int spawner, out float cooldown)
        {
            cooldown = 0f;
            var cooldowns = ItemSpawners.instance != null ? ItemSpawners.instance.cooldowns : null;
            if (cooldowns == null || spawner < 0 || spawner >= cooldowns.Length) return false;
            cooldown = cooldowns[spawner];
            return true;
        }

        internal static bool SetCooldown(int spawner, float cooldown)
        {
            var cooldowns = ItemSpawners.instance != null ? ItemSpawners.instance.cooldowns : null;
            if (cooldowns == null || spawner < 0 || spawner >= cooldowns.Length) return false;
            cooldowns[spawner] = cooldown;
            return true;
        }

        internal static bool SetReady(int spawner)
        {
            var cooldowns = ItemSpawners.instance != null ? ItemSpawners.instance.cooldowns : null;
            if (cooldowns == null || spawner < 0 || spawner >= cooldowns.Length) return false;
            float current = cooldowns[spawner];
            // Only clear active timers or permanent markers (-999f); leave unused slots (-5f) and already-ready spots alone.
            if (current <= 0f && current > -10f) return false;
            cooldowns[spawner] = 0f;
            return true;
        }

        internal static void CancelDeferred(int spawner) => _deferred.Remove(spawner);

        /// <summary>
        /// Removes this machine's item of the spot, unless the local player holds it (then both
        /// players picked it; each keeps one). Returns what was done, or null when nothing was there.
        /// </summary>
        internal static string RemoveSpawned(int spawner)
        {
            if (_spawnerType == null || _item == null) return null;
            foreach (var spot in UnityEngine.Object.FindObjectsOfType(_spawnerType))
            {
                if (_index(spot) != spawner) continue;
                var item = _item(spot);
                if (item == null || item.held != null) return null;
                // Not frozen yet: it appeared in this frame and the game's FreezeItem still reads it.
                var body = item.GetItemRigidbody();
                if (body != null && !body.debugForceKinematic)
                {
                    _deferred.Add(spawner);
                    return "removal of '" + item.name + "' deferred to the next frame";
                }
                _item(spot) = null;
                string name = item.name;
                UnityEngine.Object.Destroy(item.gameObject);
                return "removed '" + name + "'";
            }
            return null;
        }

        internal static void ClearDeferred() => _deferred.Clear();

        private static void Warn(string text) => Plugin.Logger.LogWarning("[ForagePatches] " + text);
    }
}
