using System;
using System.Collections.Generic;
using HarmonyLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// What hangs in the other players' belts. A belt item is player-local: it leaves the shared item
    /// set when it goes into a slot (<see cref="ItemSync.OnLocalInventory"/>), so the others have no
    /// copy of it, and in the game the five slots are only a panel at the camera
    /// (<c>GPButtonInventorySlot</c>), not places on the body.
    /// <para>Each machine sends what its own player has in the slots (<see cref="BeltStateMsg"/>:
    /// prefab index per slot, a bit per slot for a burning lamp) on change and every few seconds
    /// for later arrivals. The others hang a visual copy of each item at the belt of that player's
    /// avatar: meshes and materials taken from the prefab, no game script, no collider, no physics.
    /// A burning lamp gets a light like the prefab's, so a lantern on the belt lights the deck for
    /// the crew as it does for its owner.</para>
    /// </summary>
    public sealed class PlayerBelt
    {
        public static PlayerBelt Instance { get; private set; }

        private const float ScanSeconds = 0.5f;
        private const float RepeatSeconds = 5f;
        /// <summary>Elliptical waist radii (wider side-to-side than front-to-back so the rear 180-deg
        /// slot hugs the lower back instead of floating) and visual belt item scale.</summary>
        private const float RadiusX = 0.22f, RadiusZ = 0.16f, ItemScale = 0.58f;
        /// <summary>Slot places around the waist, degrees from straight ahead (right is positive);
        /// leaves the ±90..105 deg arm-hang corridor clear so bulky casks do not clip hanging arms.</summary>
        private static readonly float[] SlotAngles = { -135f, -68f, 68f, 135f, 180f };

        private readonly PlayerSync _players;

        private readonly int[] _sentPrefabs = new int[BeltStateMsg.Slots];
        private byte _sentLit;
        private bool _sentOnce;
        private float _scanTimer, _repeatTimer;

        private sealed class View
        {
            public readonly int[] Prefabs = new int[BeltStateMsg.Slots];
            public byte Lit;
            public bool Dirty = true;
            public GameObject Avatar;
            public Transform Hips;
            public int HipsRetries;
            public object CachedLoco;
            public GameObject Root;
            public readonly Copy[] Slots = new Copy[BeltStateMsg.Slots];
        }

        private sealed class Copy
        {
            public int Prefab;
            public GameObject Go;
            public Light Light;
            public GameObject FlameRoot;
            public ParticleSystem Flame;
            public Renderer Paper;
            public Material PaperOn, PaperOff;
            public bool CompactSpyglass;
            public Vector3 ModelCenter;
            public float ModelLength;
        }

        private readonly Dictionary<uint, View> _views = new Dictionary<uint, View>();
        private readonly View _localView = new View();
        private float _localScanTimer;
        private bool _localWasVisible;
        private readonly int[] _scanPrefabs = new int[BeltStateMsg.Slots];
        private readonly BeltStateMsg _outboundMsg = new BeltStateMsg();

        internal PlayerBelt(PlayerSync players)
        {
            _players = players;
            Instance = this;
        }

        public void Tick(float dt)
        {
            if (!SessionGateway.IsConnected()) return;
            SendLocal(dt);
            foreach (var pair in _views) PlaceView(pair.Key, pair.Value);
        }

        /// <summary>
        /// Aligns every remote belt after <c>AvatarRigDriver.LateUpdate</c> has applied seated,
        /// crouched, or lying body offsets and bone rotations.
        /// </summary>
        public void LatePlace()
        {
            if (!SessionGateway.IsConnected()) return;
            foreach (var pair in _views)
            {
                try { PositionRoot(pair.Key, pair.Value); }
                catch (Exception e) { Plugin.Logger.LogWarning("[PlayerBelt] LatePlace NetId=" + pair.Key + ": " + e.Message); }
            }
        }

        /// <summary>
        /// Mirrors the local player's belt items onto the local third-person avatar while it is
        /// visible (both in co-op and solo). Uses visual meshes only — lantern lights stay off
        /// so the player's own belt lantern light is not doubled.
        /// </summary>
        public void LatePlaceLocal(float dt)
        {
            var avatar = _players.LocalAvatarObject();
            if (avatar == null)
            {
                _localWasVisible = false;
                if (_localView.Root != null)
                {
                    if (_localView.Avatar == null) Destroy(_localView);
                    else if (_localView.Root.activeSelf) _localView.Root.SetActive(false);
                }
                return;
            }

            bool forceScan = !_localWasVisible || avatar != _localView.Avatar || _localView.Root == null;
            _localWasVisible = true;
            _localScanTimer += dt;
            if (forceScan || _localScanTimer >= ScanSeconds)
            {
                _localScanTimer = 0f;
                if (GameState.playing)
                {
                    TryScanLocalSlots(_scanPrefabs, out byte lit);
                    bool changed = _localView.Lit != lit;
                    for (int i = 0; i < BeltStateMsg.Slots; i++)
                    {
                        if (_localView.Prefabs[i] != _scanPrefabs[i])
                        {
                            _localView.Prefabs[i] = _scanPrefabs[i];
                            changed = true;
                        }
                    }
                    _localView.Lit = lit;
                    if (changed) _localView.Dirty = true;
                }
            }

            PlaceViewForAvatar(avatar, _localView, "local", enableLights: false);
            if (_localView.Root != null && !_localView.Root.activeSelf) _localView.Root.SetActive(true);
            PositionRootForAvatar(avatar, _players.LocalAvatarBody(), _localView);
        }

        // local belt

        // An unavailable native inventory is not an authoritative empty belt.
        private static bool TryScanLocalSlots(int[] prefabs, out byte lit)
        {
            Array.Clear(prefabs, 0, prefabs.Length);
            lit = 0;
            var slots = GPButtonInventorySlot.inventorySlots;
            bool complete = slots != null && slots.Length >= BeltStateMsg.Slots;
            for (int i = 0; i < BeltStateMsg.Slots && slots != null && i < slots.Length; i++)
            {
                if (slots[i] == null) { complete = false; continue; }
                var item = slots[i].currentItem;
                if (item == null) continue;
                var saveable = item.GetComponent<SaveablePrefab>();
                if (saveable == null || saveable.prefabIndex <= 0) continue;
                prefabs[i] = saveable.prefabIndex;
                if (item is ShipItemLight && item.amount >= 1f && item.health > 0f) lit |= (byte)(1 << i);
            }
            return complete;
        }

        // WorldServer relays this visual to the current bubble, it does not persist it.
        // Repeat even the empty snapshot: peers outside the bubble can miss the final clear.
        private bool SnapshotDue(int[] prefabs, byte lit)
        {
            if (!_sentOnce || _repeatTimer >= RepeatSeconds || lit != _sentLit) return true;
            for (int i = 0; i < BeltStateMsg.Slots; i++)
                if (prefabs[i] != _sentPrefabs[i]) return true;
            return false;
        }

        private void SendLocal(float dt)
        {
            if (!SessionGateway.IsGameplayConnected()) return;
            _scanTimer += dt;
            _repeatTimer += dt;
            if (_scanTimer < ScanSeconds) return;
            _scanTimer = 0f;
            if (!GameState.playing || GameState.currentlyLoading) return;

            uint actor = SessionGateway.LocalNetId();
            var prefabs = _scanPrefabs;
            if (actor == 0u || !TryScanLocalSlots(prefabs, out byte lit) || !SnapshotDue(prefabs, lit)) return;
            _outboundMsg.NetId = actor;
            _outboundMsg.Prefabs = prefabs;
            _outboundMsg.Lit = lit;
            SessionGateway.Send(_outboundMsg, LiteNetLib.DeliveryMethod.ReliableOrdered);
            Array.Copy(prefabs, _sentPrefabs, prefabs.Length);
            _sentLit = lit;
            _sentOnce = true;
            _repeatTimer = 0f;
        }

        // remote belts

        public void OnBeltState(BeltStateMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            try
            {
                // WorldServer stamps the sending actor and limits delivery to its bubble.
                if (msg == null || !SessionGateway.IsFromServer(fromPeer) || msg.NetId == 0 ||
                    msg.NetId == SessionGateway.LocalNetId() || msg.Prefabs == null) return;
                if (!_views.TryGetValue(msg.NetId, out var view)) _views[msg.NetId] = view = new View();
                bool changed = view.Lit != msg.Lit;
                for (int i = 0; i < BeltStateMsg.Slots; i++)
                {
                    int prefab = i < msg.Prefabs.Length ? msg.Prefabs[i] : 0;
                    if (view.Prefabs[i] != prefab) { view.Prefabs[i] = prefab; changed = true; }
                }
                view.Lit = msg.Lit;
                if (changed) view.Dirty = true;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[PlayerBelt] OnBeltState: " + e.Message); }
        }

        private void PlaceView(uint netId, View view)
        {
            PlaceViewForAvatar(_players.RemoteAvatarObject(netId), view, "NetId=" + netId, enableLights: true);
        }

        private void PlaceViewForAvatar(GameObject avatar, View view, string label, bool enableLights)
        {
            try
            {
                if (avatar != view.Avatar || view.Root == null)
                {
                    // A new model (the player changed avatar, or came back into range): start over.
                    Destroy(view);
                    view.Avatar = avatar;
                    view.HipsRetries = 0;
                    view.CachedLoco = null;
                    view.Dirty = true;
                    if (avatar == null) return;
                    view.Hips = FindHips(avatar.transform, out string anchor);
                    Plugin.Logger.LogInfo("[PlayerBelt] " + label + " '" + avatar.name + "': belt at " + anchor);
                    view.Root = new GameObject("CoopBelt");
                    view.Root.layer = avatar.layer;
                    view.Root.transform.SetParent(avatar.transform, false);
                }

                if (view.Dirty)
                {
                    view.Dirty = false;
                    for (int i = 0; i < BeltStateMsg.Slots; i++) Fill(view, i, avatar.layer, enableLights);
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[PlayerBelt] " + label + ": " + e.Message);
                Destroy(view);
                view.Avatar = null;
            }
        }

        private void PositionRoot(uint netId, View view)
        {
            PositionRootForAvatar(_players.RemoteAvatarObject(netId), _players.RemoteAvatarBody(netId), view);
        }

        private static void PositionRootForAvatar(GameObject avatar, Transform body, View view)
        {
            if (view.Root == null || avatar == null) return;

            if (view.Hips == null && view.HipsRetries < 30)
            {
                view.Hips = FindHips(avatar.transform, out _);
                view.HipsRetries++;
            }

            Transform basis = body != null ? body : avatar.transform;

            // Meters, whatever the model's scale; at the hips, turned with the body.
            // Without a hip bone (temporary primitive fallback), anchor at waist level (~0.20 m
            // below the character controller center on avatar.transform).
            Transform root = view.Root.transform;
            Vector3 lossy = avatar.transform.lossyScale;
            root.localScale = new Vector3(1f / Mathf.Max(0.01f, lossy.x), 1f / Mathf.Max(0.01f, lossy.y), 1f / Mathf.Max(0.01f, lossy.z));
            root.position = view.Hips != null ? view.Hips.position : (avatar.transform.position - avatar.transform.up * FallbackWaistDrop);
            root.rotation = basis.rotation * PlayerSync.TryReadAvatarHipsRotation(body, ref view.CachedLoco);
        }

        private static void Fill(View view, int slot, int layer, bool enableLights)
        {
            int prefab = view.Prefabs[slot];
            var copy = view.Slots[slot];
            if (copy != null && copy.Prefab != prefab)
            {
                if (copy.Go != null) { copy.Go.SetActive(false); UnityEngine.Object.Destroy(copy.Go); }
                view.Slots[slot] = copy = null;
            }
            if (copy == null && prefab > 0)
            {
                copy = Build(prefab, layer);
                if (copy != null)
                {
                    float angle = SlotAngles[slot] * Mathf.Deg2Rad;
                    var t = copy.Go.transform;
                    t.SetParent(view.Root.transform, false);
                    Vector3 pocket = new Vector3(Mathf.Sin(angle) * RadiusX, -0.08f, Mathf.Cos(angle) * RadiusZ);
                    Quaternion rotation = Quaternion.Euler(0f, SlotAngles[slot], 0f);
                    float scale = ItemScale;
                    if (copy.CompactSpyglass)
                    {
                        scale = AvatarPoseMath.CompactBeltSpyglassScale(copy.ModelLength, ItemScale);
                        // The objective points down and slightly away from the torso; the
                        // model's geometric centre, not its asymmetric pivot, sits in the pocket.
                        rotation *= Quaternion.Euler(82f, 0f, 0f);
                        pocket.y -= 0.07f;
                        pocket -= rotation * (copy.ModelCenter * scale);
                    }
                    t.localPosition = pocket;
                    t.localRotation = rotation;
                    t.localScale = Vector3.one * scale;
                }
                view.Slots[slot] = copy;
            }
            if (copy == null) return;
            bool lit = (view.Lit & (1 << slot)) != 0;
            if (copy.Light != null) copy.Light.enabled = enableLights && lit;
            SetFlameLit(copy, lit);
            if (copy.Paper != null && copy.PaperOn != null && copy.PaperOff != null)
                copy.Paper.sharedMaterial = lit ? copy.PaperOn : copy.PaperOff;
        }

        private static AccessTools.FieldRef<ShipItemLight, Light> _lampLight;
        private static AccessTools.FieldRef<ShipItemLight, Renderer> _lampPaper;
        private static AccessTools.FieldRef<ShipItemLight, Material> _lampPaperOff;
        private static AccessTools.FieldRef<ShipItemLight, ParticleSystem> _lampParticles;
        private static bool _lampFieldsTried;

        /// <summary>The lamp's private light and paper fields, looked up once; null when the game
        /// renamed them (the copy then has no light or stays with the prefab's paper).</summary>
        private static void ResolveLampFields()
        {
            if (_lampFieldsTried) return;
            _lampFieldsTried = true;
            try { _lampLight = AccessTools.FieldRefAccess<ShipItemLight, Light>("light"); }
            catch (Exception e) { Plugin.Logger.LogWarning("[PlayerBelt] ShipItemLight.light: " + e.Message); }
            try { _lampPaper = AccessTools.FieldRefAccess<ShipItemLight, Renderer>("paperRenderer"); }
            catch (Exception e) { Plugin.Logger.LogWarning("[PlayerBelt] ShipItemLight.paperRenderer: " + e.Message); }
            try { _lampPaperOff = AccessTools.FieldRefAccess<ShipItemLight, Material>("paperOffMat"); }
            catch (Exception e) { Plugin.Logger.LogWarning("[PlayerBelt] ShipItemLight.paperOffMat: " + e.Message); }
            try { _lampParticles = AccessTools.FieldRefAccess<ShipItemLight, ParticleSystem>("particles"); }
            catch (Exception e) { Plugin.Logger.LogWarning("[PlayerBelt] ShipItemLight.particles: " + e.Message); }
        }

        /// <summary>A visual copy of a prefab: its visible meshes with their materials, and the light
        /// of a lamp. Nothing of the game runs on it.</summary>
        private static Copy Build(int prefabIndex, int layer)
        {
            var dir = PrefabsDirectory.instance != null ? PrefabsDirectory.instance.directory : null;
            if (dir == null || prefabIndex <= 0 || prefabIndex >= dir.Length || dir[prefabIndex] == null) return null;
            GameObject prefab = dir[prefabIndex];
            Transform origin = prefab.transform;
            var copy = new Copy { Prefab = prefabIndex, Go = new GameObject(prefab.name + " (belt)") };
            copy.Go.layer = layer;

            var lamp = prefab.GetComponent<ShipItemLight>();
            Renderer paper = null;
            if (lamp != null)
            {
                ResolveLampFields();
                try
                {
                    paper = _lampPaper != null ? _lampPaper(lamp) : null;
                    copy.PaperOff = _lampPaperOff != null ? _lampPaperOff(lamp) : null;
                    copy.PaperOn = paper != null ? paper.sharedMaterial : null;
                }
                catch (Exception e) { Plugin.Logger.LogWarning("[PlayerBelt] lamp fields: " + e.Message); }
            }

            Transform[] retracting = null;
            float travel = 0f;
            if (prefabIndex >= 160 && prefabIndex <= 162 && prefab.GetComponent<ShipItemSpyglass>() != null)
            {
                var spyglass = prefab.GetComponent<ShipItemSpyglass>();
                try
                {
                    retracting = ItemComponents.Read<Transform[]>(spyglass, "movingParts");
                    travel = ItemComponents.Read<float>(spyglass, "partsMovement");
                }
                catch (Exception e)
                {
                    retracting = null;
                    travel = 0f;
                    if (!(e is MissingFieldException))
                        Plugin.Logger?.LogWarning("[PlayerBelt] spyglass fields: " + e.Message);
                } // Leave unrecognised shapes on the legacy mount.
            }
            bool compact = retracting != null && retracting.Length > 0 && travel > 0f;
            bool hasScopeBounds = false;
            Bounds scopeBounds = default;
            foreach (var renderer in VisibleRenderers(prefab))
            {
                var filter = renderer.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh == null) continue;
                // The native root renderer is an interaction outline, not the telescope body.
                if (compact && renderer.transform == origin) continue;
                var part = new GameObject(renderer.name);
                part.layer = layer;
                PlaceLike(part.transform, copy.Go.transform, origin, renderer.transform);
                if (compact)
                {
                    // Same local positions as vanilla at zoom=0, calculated on the mesh-only
                    // copy. Never call OnEnterInventory or mutate a prefab/collider/camera.
                    part.transform.localPosition += SpyglassRetractionOffset(origin, renderer.transform, retracting, travel);
                    ExtendModelBounds(ref scopeBounds, ref hasScopeBounds, part.transform, filter.sharedMesh.bounds);
                }
                part.AddComponent<MeshFilter>().sharedMesh = filter.sharedMesh;
                var mesh = part.AddComponent<MeshRenderer>();
                mesh.sharedMaterials = renderer.sharedMaterials;
                mesh.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                if (renderer == paper) copy.Paper = mesh;
            }

            if (compact && hasScopeBounds && scopeBounds.size.z > 0.01f)
            {
                copy.CompactSpyglass = true;
                copy.ModelCenter = scopeBounds.center;
                copy.ModelLength = scopeBounds.size.z;
            }

            Light source = null;
            if (lamp != null)
            {
                try { source = _lampLight != null ? _lampLight(lamp) : null; }
                catch { source = null; }
            }
            if (source == null) source = prefab.GetComponentInChildren<Light>(true);
            if (source != null && lamp != null)
            {
                var glow = new GameObject("light");
                glow.layer = layer;
                PlaceLike(glow.transform, copy.Go.transform, origin, source.transform);
                var light = glow.AddComponent<Light>();
                light.type = source.type;
                light.color = source.color;
                light.intensity = source.intensity;
                light.range = source.range;
                light.spotAngle = source.spotAngle;
                light.renderMode = source.renderMode;
                light.cullingMask = source.cullingMask;
                light.shadows = LightShadows.None;
                light.enabled = false;
                copy.Light = light;
            }
            if (lamp != null) BuildFlame(copy, lamp, origin, layer);
            return copy;
        }

        // The native lamp drives its serialized ParticleSystem independently of its light and
        // paper renderer. Clone only that pure visual effect, not the item or a gameplay subtree.
        private static void BuildFlame(Copy copy, ShipItemLight lamp, Transform origin, int layer)
        {
            GameObject stage = null;
            try
            {
                var source = _lampParticles != null ? _lampParticles(lamp) : null;
                if (source == null) return; // Some lamps use only an emissive paper material.
                if (source.transform == origin || !source.transform.IsChildOf(origin) ||
                    !IsPureFlame(source))
                {
                    Plugin.Logger?.LogWarning("[PlayerBelt] Not copying non-visual lamp effect on " + lamp.name);
                    return;
                }
                stage = new GameObject("flame");
                stage.SetActive(false); // No playback before stripping interaction modules.
                stage.layer = layer;
                stage.transform.SetParent(copy.Go.transform, false);
                var visual = UnityEngine.Object.Instantiate(source.gameObject, stage.transform, false);
                PlaceLike(visual.transform, stage.transform, origin, source.transform);
                foreach (var t in visual.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = layer;
                SuppressDuplicateFlamePresentation(visual);
                foreach (var ps in visual.GetComponentsInChildren<ParticleSystem>(true))
                {
                    // A belt is only presentation. Never emit real light, interact with colliders,
                    // or use a custom simulation-space transform belonging to the source item.
                    var main = ps.main;
                    // Only the root needs automatic restart when the local avatar returns. Preserve
                    // children/subemitters' native triggering configuration.
                    if (ps.transform == visual.transform) main.playOnAwake = true;
                    if (main.simulationSpace == ParticleSystemSimulationSpace.Custom)
                        main.simulationSpace = ParticleSystemSimulationSpace.Local;
                    var lights = ps.lights; lights.enabled = false;
                    var collision = ps.collision; collision.enabled = false;
                    var trigger = ps.trigger; trigger.enabled = false;
                    ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                }
                var flame = visual.GetComponent<ParticleSystem>();
                var emission = flame.emission; emission.enabled = false;
                visual.SetActive(true); // Parent remains inactive until the Lit bit is applied.
                copy.FlameRoot = stage;
                copy.Flame = flame;
            }
            catch (Exception e)
            {
                if (stage != null) UnityEngine.Object.Destroy(stage);
                Plugin.Logger?.LogWarning("[PlayerBelt] lamp flame: " + e.Message);
            }
        }

        private static void SuppressDuplicateFlamePresentation(GameObject visual)
        {
            // Build already owns the belt mesh and its one remote light. Preserve mesh/filter
            // references for native particle shapes, but their duplicate renderers and every
            // cloned Light must remain disabled even when the flame root becomes active.
            foreach (var mesh in visual.GetComponentsInChildren<MeshRenderer>(true)) mesh.enabled = false;
            foreach (var light in visual.GetComponentsInChildren<Light>(true)) light.enabled = false;
        }
        private static bool IsPureFlame(ParticleSystem source)
        {
            var root = source.transform;
            foreach (var component in source.GetComponentsInChildren<Component>(true))
            {
                if (component == null) return false;
                var type = component.GetType();
                // Stock candle lamps put their particles on the same Cube as the mesh and light.
                // All six exact types are passive; the cloned mesh/light are disabled before
                // activation. No behaviours, physics, or saveable objects may enter this copy.
                if (type != typeof(Transform) && type != typeof(ParticleSystem) &&
                    type != typeof(ParticleSystemRenderer) && type != typeof(MeshFilter) &&
                    type != typeof(MeshRenderer) && type != typeof(Light)) return false;
            }
            foreach (var ps in source.GetComponentsInChildren<ParticleSystem>(true))
            {
                var sub = ps.subEmitters;
                for (int i = 0; i < sub.subEmittersCount; i++)
                {
                    var target = sub.GetSubEmitterSystem(i);
                    if (target != null && target.transform != root &&
                        !target.transform.IsChildOf(root)) return false;
                }
                var shape = ps.shape;
                var mesh = shape.meshRenderer;
                if (mesh != null && mesh.transform != root && !mesh.transform.IsChildOf(root)) return false;
                var skinned = shape.skinnedMeshRenderer;
                if (skinned != null && skinned.transform != root && !skinned.transform.IsChildOf(root)) return false;
            }
            return true;
        }

        private static void SetFlameLit(Copy copy, bool lit)
        {
            var root = copy.FlameRoot;
            var flame = copy.Flame;
            if (root == null || flame == null || root.activeSelf == lit) return;
            var emission = flame.emission; emission.enabled = lit;
            if (lit)
            {
                root.SetActive(true);
                if (root.activeInHierarchy && !flame.isPlaying) flame.Play(false);
            }
            else
            {
                flame.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                root.SetActive(false);
            }
        }

        private static Vector3 SpyglassRetractionOffset(Transform origin, Transform renderer,
            Transform[] movingParts, float travel)
        {
            Vector3 offset = Vector3.zero;
            foreach (Transform section in movingParts)
            {
                if (section == null || section.parent == null ||
                    (renderer != section && !renderer.IsChildOf(section))) continue;
                Vector3 delta = new Vector3(0f, 0f, -travel) - section.localPosition;
                offset += origin.InverseTransformVector(section.parent.TransformVector(delta));
            }
            return offset;
        }

        private static void ExtendModelBounds(ref Bounds bounds, ref bool initialized, Transform part, Bounds mesh)
        {
            Matrix4x4 m = Matrix4x4.TRS(part.localPosition, part.localRotation, part.localScale);
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = mesh.center + new Vector3(
                    (i & 1) != 0 ? mesh.extents.x : -mesh.extents.x,
                    (i & 2) != 0 ? mesh.extents.y : -mesh.extents.y,
                    (i & 4) != 0 ? mesh.extents.z : -mesh.extents.z);
                Vector3 point = m.MultiplyPoint3x4(corner);
                if (initialized) bounds.Encapsulate(point);
                else { bounds = new Bounds(point, Vector3.zero); initialized = true; }
            }
        }

        /// <summary>Renderers a player sees on the item: enabled, in active objects, and of the
        /// first level of detail only, so a lower level is not drawn over it.</summary>
        private static List<MeshRenderer> VisibleRenderers(GameObject prefab)
        {
            var result = new List<MeshRenderer>();
            HashSet<Renderer> lowerDetail = null;
            foreach (var group in prefab.GetComponentsInChildren<LODGroup>(false))
            {
                var levels = group.GetLODs();
                for (int i = 1; i < levels.Length; i++)
                    foreach (var r in levels[i].renderers)
                        if (r != null) (lowerDetail ?? (lowerDetail = new HashSet<Renderer>())).Add(r);
            }
            foreach (var r in prefab.GetComponentsInChildren<MeshRenderer>(false))
                if (r.enabled && (lowerDetail == null || !lowerDetail.Contains(r))) result.Add(r);
            return result;
        }

        /// <summary>Puts <paramref name="part"/> under <paramref name="parent"/> where
        /// <paramref name="source"/> sits relative to the prefab root <paramref name="origin"/>.</summary>
        private static void PlaceLike(Transform part, Transform parent, Transform origin, Transform source)
        {
            part.SetParent(parent, false);
            part.localPosition = origin.InverseTransformPoint(source.position);
            part.localRotation = Quaternion.Inverse(origin.rotation) * source.rotation;
            Vector3 o = origin.lossyScale, s = source.lossyScale;
            part.localScale = new Vector3(s.x / Mathf.Max(1e-4f, o.x), s.y / Mathf.Max(1e-4f, o.y), s.z / Mathf.Max(1e-4f, o.z));
        }

        // The game's NPC rig (Synty) names the pelvis "Hips". Without a skeleton (temporary
        // primitive fallback) the copies go a fixed height above the model root.
        private static readonly string[] HipNames = { "Hips", "Pelvis", "pelvis", "Spine_01", "Spine" };

        private static Transform FindHips(Transform avatar, out string anchor)
        {
            foreach (string name in HipNames)
            {
                Transform bone = FindDeep(avatar, name);
                if (bone != null) { anchor = "bone '" + name + "'"; return bone; }
            }
            anchor = FallbackWaistDrop + " m below the avatar root (no hip bone)";
            return null;
        }

        private const float FallbackWaistDrop = 0.20f;

        private static Transform FindDeep(Transform root, string name)
        {
            if (root.name == name) return root;
            for (int i = 0; i < root.childCount; i++)
            {
                var found = FindDeep(root.GetChild(i), name);
                if (found != null) return found;
            }
            return null;
        }

        private static void Destroy(View view)
        {
            if (view.Root != null) { view.Root.SetActive(false); UnityEngine.Object.Destroy(view.Root); }
            view.Root = null;
            view.Hips = null;
            for (int i = 0; i < view.Slots.Length; i++) view.Slots[i] = null;
        }

        public void PlayerLeft(uint netId)
        {
            if (_views.TryGetValue(netId, out var view)) Destroy(view);
            _views.Remove(netId);
        }

        public void Clear()
        {
            foreach (var view in _views.Values) Destroy(view);
            _views.Clear();
            Destroy(_localView);
            _localView.Avatar = null;
            _localView.Dirty = true;
            Array.Clear(_localView.Prefabs, 0, _localView.Prefabs.Length);
            _localView.Lit = 0;
            _localScanTimer = 0f;
            _localWasVisible = false;
            _sentOnce = false;
            _scanTimer = _repeatTimer = 0f;
            Array.Clear(_sentPrefabs, 0, _sentPrefabs.Length);
            _sentLit = 0;
        }
    }
}
