using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SailwindCoop.Sync
{
    /// <summary>Replicates Sea Life's natural spawns. Random Encounters owns its own whales.</summary>
    internal static class SeaLifeCompat
    {
        internal const string Guid = "com.yourname.sailwind.sealifeplugin";
        private const float SampleInterval = .25f;
        private static readonly int BendHash = Animator.StringToHash("BendAmount");
        private static readonly Dictionary<GameObject, HostAnimal> HostAnimals = new Dictionary<GameObject, HostAnimal>();
        private static readonly Dictionary<uint, Ghost> Ghosts = new Dictionary<uint, Ghost>();
        private static readonly Dictionary<uint, SeaLifeMsg> PendingSpawns = new Dictionary<uint, SeaLifeMsg>();
        private static readonly HashSet<GameObject> LiveModels = new HashSet<GameObject>();
        private static readonly List<GameObject> Removed = new List<GameObject>();
        private static readonly List<SeaLifePose> Sample = new List<SeaLifePose>(SeaLifeMsg.PosesPerPacket);
        private static Component _plugin;
        private static Type _animalType, _effectType;
        private static FieldInfo _natural, _allLocal, _species, _prefabName, _prefab, _swimParameter, _finWhale, _orca;
        private static PropertyInfo _animalSpecies, _swimVelocity;
        private static MethodInfo _setEffectRoot;
        private static float _nextSample;
        private static bool _localWildlifeRemoved;
        private static bool _modelWarning;
        private static CoopLog.Repeat _faults;
        internal static bool Enabled { get => _adapterReady && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _adapterReady = value; }
        internal static bool ReleasedFromRandomEncounters { get; private set; }
        private static bool _adapterReady;

        private static bool IsGuest => Enabled && (SessionGateway.IsBubbleMember() || SessionGateway.IsDedicatedCatchingUp) &&
            SessionGateway.HasRemoteModFeature(ModFeatures.SeaLife);

        internal static void Install(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info.Instance == null) return;
            _plugin = info.Instance;
            Type pluginType = _plugin.GetType();
            Assembly assembly = pluginType.Assembly;
            _animalType = assembly.GetType("MarineAnimalAI");
            Type speciesType = assembly.GetType("MarineSpecies");
            _effectType = assembly.GetType("EffectController");
            if (_animalType == null || speciesType == null) throw new MissingMemberException("Sea Life wildlife types");

            _natural = AccessTools.Field(pluginType, "naturalAnimals");
            _allLocal = AccessTools.Field(pluginType, "activeAnimals");
            _species = AccessTools.Field(pluginType, "species");
            _animalSpecies = AccessTools.Property(_animalType, "Species");
            _swimVelocity = AccessTools.Property(_animalType, "SwimVelocity");
            _prefabName = AccessTools.Field(speciesType, "PrefabName");
            _prefab = AccessTools.Field(speciesType, "Prefab");
            _swimParameter = AccessTools.Field(speciesType, "SwimSpeedParameter");
            _finWhale = AccessTools.Field(speciesType, "HasFinWhaleAnimations");
            _orca = AccessTools.Field(speciesType, "OrcaAppearanceAndAnimations");
            _setEffectRoot = _effectType == null ? null : AccessTools.Method(_effectType, "SetEffectRoot", new[] { typeof(Transform) });
            var spawn = AccessTools.Method(pluginType, "TrySpawnNaturalEncounter", Type.EmptyTypes);
            if (!(_natural?.GetValue(_plugin) is IList) || !(_allLocal?.GetValue(_plugin) is IList) ||
                !(_species?.GetValue(_plugin) is Array) || _animalSpecies == null || _prefabName == null ||
                _prefab == null || _swimVelocity?.PropertyType != typeof(Vector3) || spawn == null)
                throw new MissingMemberException("Sea Life 0.1.20 spawning and species members");

            var prefabs = (Array)_species.GetValue(_plugin);
            bool assetsAvailable = false;
            foreach (object species in prefabs)
                if (_prefab.GetValue(species) is GameObject prefab && prefab != null) assetsAvailable = true;
            if (!assetsAvailable) throw new InvalidOperationException("Sea Life animal assets are unavailable");

            harmony.Patch(spawn, prefix: new HarmonyMethod(typeof(SeaLifeCompat), nameof(BeforeNaturalSpawn)));
            _adapterReady = true;
        }

        private static bool BeforeNaturalSpawn() => !IsGuest;

        /// <summary>
        /// Pure check: true if SeaLifeMod is active and either already released or currently held by RandomEncounters
        /// and ready to be released live when the join proceeds.
        /// </summary>
        internal static bool CanReleaseFromRandomEncounters()
        {
            if (ReleasedFromRandomEncounters) return true;
            if (!Enabled || _plugin == null) return false;
            try
            {
                if (!Chainloader.PluginInfos.TryGetValue(RandomEncountersCompat.Guid, out var reInfo) || reInfo?.Instance == null)
                    return false;
                Type rePluginType = reInfo.Instance.GetType();
                PropertyInfo propSeaLife = AccessTools.Property(rePluginType, "SeaLifeModPluginInstance");
                if (!(propSeaLife?.GetValue(null, null) is Object taken) || taken == null)
                    return false;
                return AccessTools.Method(_plugin.GetType(), "SpawnSeaLife", Type.EmptyTypes) != null && _plugin is MonoBehaviour;
            }
            catch { return false; }
        }

        /// <summary>
        /// When connecting to a server whose RandomEncounters config has "Control SeaLifeMod spawns = false",
        /// undo RandomEncounters's startup takeover of SeaLifeMod live in memory so the player does not
        /// need to edit BepInEx/config or restart to get all Sea Life species and sounds.
        /// </summary>
        internal static bool TryReleaseFromRandomEncounters()
        {
            if (ReleasedFromRandomEncounters) return true;
            if (!Enabled || _plugin == null) return false;
            try
            {
                if (!Chainloader.PluginInfos.TryGetValue(RandomEncountersCompat.Guid, out var reInfo) || reInfo?.Instance == null)
                    return false;
                Type rePluginType = reInfo.Instance.GetType();
                PropertyInfo propSeaLife = AccessTools.Property(rePluginType, "SeaLifeModPluginInstance");
                if (!(propSeaLife?.GetValue(null, null) is Object taken) || taken == null)
                    return false;
                MethodInfo spawnLoop = AccessTools.Method(_plugin.GetType(), "SpawnSeaLife", Type.EmptyTypes);
                if (spawnLoop == null || !(_plugin is MonoBehaviour mb))
                    return false;

                var reHarmony = AccessTools.Property(rePluginType, "HarmonyInstance")?.GetValue(null, null) as Harmony;
                if (reHarmony != null)
                {
                    string harmonyId = !string.IsNullOrEmpty(reHarmony.Id) ? reHarmony.Id : RandomEncountersCompat.Guid;
                    MethodInfo loadSounds = _effectType != null ? AccessTools.Method(_effectType, "LoadSounds", Type.EmptyTypes) : null;
                    if (loadSounds != null)
                        reHarmony.Unpatch(loadSounds, HarmonyPatchType.Prefix, harmonyId);
                    Type finWhaleType = _plugin.GetType().Assembly.GetType("FinWhaleAI");
                    if (finWhaleType != null)
                    {
                        foreach (string name in new[] { "FindPlayer", "CheckDistanceToPlayer", "SetRandomScale" })
                        {
                            MethodInfo m = AccessTools.Method(finWhaleType, name, Type.EmptyTypes);
                            if (m != null) reHarmony.Unpatch(m, HarmonyPatchType.Prefix, harmonyId);
                        }
                    }
                }

                // Disables RE's Whales, Dense Fog and Whales, and Flotsam and Whales encounters immediately.
                propSeaLife.SetValue(null, null, null);

                Type reSeaLifeType = rePluginType.Assembly.GetType("RandomEncounters.SeaLifeMod");
                if (reSeaLifeType != null)
                {
                    AccessTools.Property(reSeaLifeType, "WhalesReady")?.SetValue(null, false, null);
                    AccessTools.Property(reSeaLifeType, "ActiveWhales")?.SetValue(null, 0, null);
                    if (AccessTools.Field(reSeaLifeType, "_whaleSpawns")?.GetValue(null) is IList pool)
                    {
                        foreach (object item in pool)
                            if (item is GameObject whale && whale != null) whale.SetActive(false);
                    }
                }

                if (!(spawnLoop.Invoke(_plugin, null) is IEnumerator routine))
                    return false;
                mb.StartCoroutine(routine);

                ReleasedFromRandomEncounters = true;
                Plugin.Logger?.LogInfo("[Sea Life] Released SeaLifeMod from RandomEncounters per server config; native multi-species spawner active.");
                return true;
            }
            catch (Exception e)
            {
                Warn("release from RandomEncounters", e);
                return false;
            }
        }

        internal static void Tick()
        {
            var coop = CoopBehaviour.Instance;
            if (!Enabled || coop == null) return;
            var clock = coop.SessionClock;
            try
            {
                if (IsGuest)
                {
                    RemoveLocalWildlife();
                    if (GameState.currentlyLoading || !CoordSpace.Ready) return;
                    if (PendingSpawns.Count != 0)
                    {
                        var queued = new List<SeaLifeMsg>(PendingSpawns.Values);
                        PendingSpawns.Clear();
                        foreach (var spawn in queued) SpawnGhost(spawn);
                    }
                    foreach (var ghost in Ghosts.Values)
                        if (ghost.Model != null) ghost.Pose.Apply(ghost.Model.transform, clock.ServerTimeMs);
                    return;
                }
                if (!SessionGateway.IsHostOrBubbleLeader() || !coop.PlayingCoop || !CoordSpace.Ready ||
                    !SessionGateway.HasAnyModPeer(ModFeatures.SeaLife) || Time.unscaledTime < _nextSample) return;
                _nextSample = Time.unscaledTime + SampleInterval;

                long tick = clock.ServerTick;
                Reconcile(tick, coop.SessionRegistry);
                Sample.Clear();
                try
                {
                    foreach (var animal in HostAnimals.Values)
                    {
                        Sample.Add(Capture(animal));
                        if (Sample.Count == SeaLifeMsg.PosesPerPacket) SendSample(tick);
                    }
                    if (Sample.Count != 0) SendSample(tick);
                }
                finally { Sample.Clear(); }
            }
            catch (Exception e) { Warn("tick wildlife", e); }
        }

        private static void SendSample(long tick)
        {
            var message = new SeaLifeMsg { Action = SeaLifeAction.Poses, Tick = tick, Poses = Sample.ToArray() };
            Sample.Clear();
            SessionGateway.SendMod(message, ModFeatures.SeaLife, DeliveryMethod.Unreliable);
        }

        private static void Reconcile(long tick, NetRegistry registry)
        {
            if (_plugin == null || !(_natural.GetValue(_plugin) is IList natural)) return;
            Removed.Clear();
            try
            {
                foreach (object entry in natural)
                    if (entry is GameObject model && model != null && model.activeInHierarchy)
                        LiveModels.Add(model);
                foreach (var pair in HostAnimals)
                {
                    var model = pair.Key;
                    if (model == null || pair.Value.Ai == null || !LiveModels.Contains(model))
                        Removed.Add(model);
                }
                foreach (var model in Removed)
                {
                    if (!HostAnimals.TryGetValue(model, out var gone)) continue;
                    HostAnimals.Remove(model);
                    SessionGateway.SendMod(new SeaLifeMsg { Action = SeaLifeAction.Despawn, DespawnId = gone.Id },
                        ModFeatures.SeaLife, DeliveryMethod.ReliableOrdered);
                }
            }
            finally { LiveModels.Clear(); Removed.Clear(); }

            foreach (object entry in natural)
            {
                // The vendor's configurable cap can exceed the server's. Keep overflow
                // animals eligible for a real Spawn as soon as a published one leaves.
                if (HostAnimals.Count >= SeaLifeMsg.MaxAnimalsPerBubble) break;
                if (!(entry is GameObject model) || model == null || !model.activeInHierarchy || HostAnimals.ContainsKey(model))
                    continue;
                var ai = model.GetComponent(_animalType);
                var species = ai == null ? null : _animalSpecies.GetValue(ai, null);
                if (species == null || !(_prefabName.GetValue(species) is string name) || name.Length == 0) continue;

                var animal = new HostAnimal
                {
                    Id = registry.AllocateId(),
                    Model = model,
                    Ai = ai,
                    Prefab = name,
                    Male = _orca?.GetValue(species) is true && AccessTools.Property(ai.GetType(), "IsMale")?.GetValue(ai, null) is true,
                    Animation = new AnimationState(model, _swimParameter?.GetValue(species) as string),
                };
                HostAnimals.Add(model, animal);
                SessionGateway.SendMod(SpawnMessage(animal, tick), ModFeatures.SeaLife, DeliveryMethod.ReliableOrdered);
            }
        }

        private static SeaLifeMsg SpawnMessage(HostAnimal animal, long tick) => new SeaLifeMsg
        {
            Action = SeaLifeAction.Spawn,
            Tick = tick,
            Prefab = animal.Prefab,
            Scale = animal.Model.transform.localScale,
            Male = animal.Male,
            Spawn = Capture(animal),
        };

        private static SeaLifePose Capture(HostAnimal animal)
        {
            Transform transform = animal.Model.transform;
            var pose = new SeaLifePose
            {
                Id = animal.Id,
                Position = CoordSpace.LocalToReal(transform.position),
                Rotation = transform.rotation,
                Velocity = (Vector3)_swimVelocity.GetValue(animal.Ai, null),
                Swim = 1f,
            };
            animal.Animation.Capture(ref pose);
            return pose;
        }

        internal static void Receive(SeaLifeMsg msg)
        {
            bool serverPush = Enabled && SessionGateway.IsServerPushInDedicated() &&
                              SessionGateway.HasRemoteModFeature(ModFeatures.SeaLife);
            if ((!IsGuest && !serverPush) || msg == null) return;
            if (SessionGateway.IsHostOrBubbleLeader()) return;
            try
            {
                switch (msg.Action)
                {
                    case SeaLifeAction.Spawn:
                        if (!CoordSpace.Ready || GameState.currentlyLoading)
                        {
                            if (ValidPose(msg.Spawn) && Finite(msg.Scale)) PendingSpawns[msg.Spawn.Id] = msg;
                            break;
                        }
                        PendingSpawns.Remove(msg.Spawn.Id);
                        SpawnGhost(msg);
                        break;
                    case SeaLifeAction.Poses:
                        foreach (var pose in msg.Poses)
                            if (Ghosts.TryGetValue(pose.Id, out var ghost)) ghost.Push(pose, msg.Tick);
                        break;
                    case SeaLifeAction.Despawn:
                        PendingSpawns.Remove(msg.DespawnId);
                        if (Ghosts.TryGetValue(msg.DespawnId, out var removed))
                        {
                            Ghosts.Remove(msg.DespawnId);
                            if (removed.Model != null) Object.Destroy(removed.Model);
                        }
                        break;
                }
            }
            catch (Exception e) { Warn("receive wildlife", e); }
        }

        private static void RemoveLocalWildlife()
        {
            if (_localWildlifeRemoved || _plugin == null || GameState.currentlyLoading) return;
            var natural = (IList)_natural.GetValue(_plugin);
            var allLocal = (IList)_allLocal.GetValue(_plugin);
            foreach (object item in natural)
            {
                allLocal.Remove(item);
                if (item is GameObject model && model != null)
                {
                    model.SetActive(false);
                    Object.Destroy(model);
                }
            }
            natural.Clear();
            _localWildlifeRemoved = true;
        }

        private static void SpawnGhost(SeaLifeMsg msg)
        {
            if (Ghosts.ContainsKey(msg.Spawn.Id) || !CoordSpace.Ready || !ValidPose(msg.Spawn) || !Finite(msg.Scale) || _plugin == null) return;
            foreach (object species in (Array)_species.GetValue(_plugin))
            {
                if (!string.Equals(_prefabName.GetValue(species) as string, msg.Prefab, StringComparison.Ordinal)) continue;
                if (!(_prefab.GetValue(species) is GameObject prefab) || prefab == null) break;

                var model = Object.Instantiate(prefab, CoordSpace.RealToLocal(msg.Spawn.Position), msg.Spawn.Rotation);
                try
                {
                    model.name = msg.Prefab + " (crew)";
                    if (Refs.shiftingWorld != null) model.transform.SetParent(Refs.shiftingWorld, true);
                    model.transform.localScale = msg.Scale;
                    foreach (var collider in model.GetComponentsInChildren<Collider>(true)) collider.enabled = false;
                    foreach (var body in model.GetComponentsInChildren<Rigidbody>(true))
                    {
                        body.isKinematic = true;
                        body.detectCollisions = false;
                    }
                    foreach (var ai in model.GetComponentsInChildren(_animalType, true))
                        if (ai is Behaviour controller) controller.enabled = false;
                    if (msg.Male)
                        foreach (var renderer in model.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                        {
                            int index = renderer.sharedMesh != null ? renderer.sharedMesh.GetBlendShapeIndex("OrcaMale") : -1;
                            if (index >= 0) renderer.SetBlendShapeWeight(index, 100f);
                        }

                    var animation = new AnimationState(model, _swimParameter?.GetValue(species) as string);
                    if (_setEffectRoot != null && (_finWhale?.GetValue(species) is true || _orca?.GetValue(species) is true))
                    {
                        var receiver = animation.Animator != null ? animation.Animator.gameObject : model;
                        var effects = receiver.GetComponent(_effectType) ?? receiver.AddComponent(_effectType);
                        _setEffectRoot.Invoke(effects, new object[] { model.transform });
                    }
                    var ghost = new Ghost(model, animation);
                    ghost.Push(msg.Spawn, msg.Tick);
                    Ghosts.Add(msg.Spawn.Id, ghost);
                }
                catch
                {
                    Object.Destroy(model);
                    throw;
                }
                return;
            }
            if (!_modelWarning)
            {
                _modelWarning = true;
                Plugin.Logger.LogWarning("[Sea Life] Cannot render the host's missing local model " + msg.Prefab);
            }
        }

        internal static void Reset() => OnRouteChanged(false);

        internal static void OnRouteChanged(bool isLeader)
        {
            foreach (var ghost in Ghosts.Values)
                if (ghost.Model != null)
                {
                    ghost.Model.SetActive(false);
                    Object.Destroy(ghost.Model);
                }
            Ghosts.Clear();
            PendingSpawns.Clear();
            // A continuing leader's (owner, raw ID) pairs migrate on the server.
            if (!isLeader) HostAnimals.Clear();
            Removed.Clear();
            Sample.Clear();
            _nextSample = 0f;
            _localWildlifeRemoved = false;
            _modelWarning = false;
        }

        private static bool ValidPose(SeaLifePose pose) => pose.Id != 0 && Finite(pose.Position) && Finite(pose.Velocity) &&
            Finite(pose.Rotation.x) && Finite(pose.Rotation.y) && Finite(pose.Rotation.z) && Finite(pose.Rotation.w) &&
            Finite(pose.Phase) && Finite(pose.Swim) && Finite(pose.Bend);
        private static bool Finite(Vector3 vector) => Finite(vector.x) && Finite(vector.y) && Finite(vector.z);
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static void Warn(string step, Exception e)
            => Plugin.Logger.ReportError("[Sea Life] Could not " + step, e.InnerException ?? e, ref _faults);

        private sealed class HostAnimal
        {
            internal uint Id;
            internal GameObject Model;
            internal Component Ai;
            internal string Prefab;
            internal bool Male;
            internal AnimationState Animation;
        }

        private sealed class Ghost
        {
            internal readonly GameObject Model;
            internal readonly NetTransform Pose = new NetTransform
            {
                InterpDelayMs = 150f,
                SmoothUnderruns = true,
            };
            private readonly AnimationState _animation;
            private long _animationTick = long.MinValue;

            internal Ghost(GameObject model, AnimationState animation)
            {
                Model = model;
                _animation = animation;
            }

            internal void Push(SeaLifePose pose, long tick)
            {
                if (Model == null || !ValidPose(pose)) return;
                Pose.Push(tick, pose.Position, pose.Rotation, pose.Velocity);
                if (tick <= _animationTick) return;
                _animationTick = tick;
                _animation.Apply(pose);
            }
        }

        private sealed class AnimationState
        {
            internal readonly Animator Animator;
            private readonly int _swimHash;
            private readonly bool _hasSwim, _hasBend;
            private int _animation;

            internal AnimationState(GameObject model, string swimParameter)
            {
                Animator = model.GetComponentInChildren<Animator>(true);
                if (Animator == null || Animator.runtimeAnimatorController == null) return;
                foreach (var parameter in Animator.parameters)
                {
                    if (parameter.type != AnimatorControllerParameterType.Float) continue;
                    if (parameter.name == swimParameter)
                    {
                        _hasSwim = true;
                        _swimHash = parameter.nameHash;
                    }
                    if (parameter.nameHash == BendHash) _hasBend = true;
                }
            }

            internal void Capture(ref SeaLifePose pose)
            {
                if (Animator == null || !Animator.isActiveAndEnabled || Animator.layerCount == 0) return;
                var state = Animator.IsInTransition(0) ? Animator.GetNextAnimatorStateInfo(0) : Animator.GetCurrentAnimatorStateInfo(0);
                pose.Animation = state.fullPathHash;
                pose.Phase = state.loop ? Mathf.Repeat(state.normalizedTime, 1f) : Mathf.Clamp01(state.normalizedTime);
                if (_hasSwim) pose.Swim = Animator.GetFloat(_swimHash);
                if (_hasBend) pose.Bend = Animator.GetFloat(BendHash);
            }

            internal void Apply(SeaLifePose pose)
            {
                if (Animator == null || !Animator.isActiveAndEnabled) return;
                if (_hasSwim) Animator.SetFloat(_swimHash, pose.Swim);
                if (_hasBend) Animator.SetFloat(BendHash, pose.Bend);
                if (pose.Animation == _animation || pose.Animation == 0 ||
                    Animator.layerCount == 0 || !Animator.HasState(0, pose.Animation)) return;
                Animator.CrossFade(pose.Animation, .125f, 0, pose.Phase);
                _animation = pose.Animation;
            }
        }
    }
}
