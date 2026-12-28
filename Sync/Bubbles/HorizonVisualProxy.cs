using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;
using UnityEngine.Rendering;

namespace SailwindCoop.Sync
{
    /// <summary>Observer-only horizon silhouettes made exclusively of render components.</summary>
    internal sealed class HorizonVisualProxy
    {
        private struct Fence
        {
            public uint Generation;
            public long Tick;
            public float Until;
        }

        private sealed class Entry
        {
            public ushort BoatIndex;
            public uint Generation;
            public long Tick;
            public float ReceiveTime;
            public Vector3 RealPos, Velocity;
            public Quaternion Rotation;
            public float SimWaveY;
            public Visual Slot;
            public float DistanceSq;
            public Vector3[] Lamps;
            public float LampsReceived;
            public long LampsTick;
        }

        private sealed class Visual
        {
            public GameObject Object;
            public MeshRenderer Renderer;
            public int Shape = -1;
            public MeshRenderer[] Lamps;
        }

        private readonly IAuthorityContext _authority;
        private readonly Dictionary<ushort, Entry> _byBoat = new Dictionary<ushort, Entry>(HorizonVisualPolicy.MaxTracked);
        private readonly Dictionary<ushort, Fence> _fences = new Dictionary<ushort, Fence>(HorizonVisualPolicy.MaxFences);
        private readonly List<Entry> _ranked = new List<Entry>(HorizonVisualPolicy.MaxTracked);
        private readonly List<ushort> _remove = new List<ushort>(HorizonVisualPolicy.MaxFences);
        private readonly Stack<Visual> _pool = new Stack<Visual>(HorizonVisualPolicy.MaxVisible);
        private Mesh _mesh;
        private Mesh _lampMesh;
        private Material _material;
        private MaterialPropertyBlock _properties;
        private Transform _root;
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly Comparison<Entry> Rank =
            (a, b) => a.DistanceSq != b.DistanceSq ? a.DistanceSq.CompareTo(b.DistanceSq) : a.BoatIndex.CompareTo(b.BoatIndex);

        public HorizonVisualProxy(IAuthorityContext authority) => _authority = authority;
        public int Count => _byBoat.Count;

        private bool Far(ushort index) => _authority != null && _authority.HasBubbleAssignment &&
            !_authority.SimulatesBoat(index) && !_authority.DrivesRemoteBoat(index);

        public void OnAssignment()
        {
            _remove.Clear();
            foreach (var kv in _byBoat)
                if (!Far(kv.Key)) _remove.Add(kv.Key);
            for (int i = 0; i < _remove.Count; i++) Remove(_remove[i]);
            _remove.Clear();
        }

        public void Receive(FarBoatStateMsg msg)
        {
            if (msg == null || msg.BoatIndex == BoatLocator.NoBoat || msg.Generation == 0u || msg.Tick <= 0 ||
                !Finite(msg.RealPos) || !Finite(msg.RealVel) || !Finite(msg.Rot) || !Far(msg.BoatIndex) ||
                BoatGenerationBook.Session.Compare(msg.BoatIndex, msg.Generation) == GenerationOrder.Past)
                return;
            float now = Time.unscaledTime;
            if (_fences.TryGetValue(msg.BoatIndex, out Fence fence) && now < fence.Until &&
                !HorizonVisualPolicy.IsNewer(msg.Generation, msg.Tick, fence.Generation, fence.Tick)) return;

            if (_byBoat.TryGetValue(msg.BoatIndex, out Entry entry))
            {
                if (!HorizonVisualPolicy.IsNewer(msg.Generation, msg.Tick, entry.Generation, entry.Tick)) return;
                if (entry.Generation != msg.Generation)
                {
                    Return(entry);
                    entry.Lamps = null;
                    entry.LampsTick = 0;
                }
            }
            else
            {
                if (_byBoat.Count >= HorizonVisualPolicy.MaxTracked)
                {
                    Entry oldest = null;
                    foreach (var candidate in _byBoat.Values)
                        if (oldest == null || candidate.ReceiveTime < oldest.ReceiveTime) oldest = candidate;
                    if (oldest == null || now - oldest.ReceiveTime < HorizonVisualPolicy.FadeAfterSeconds) return;
                    Remove(oldest.BoatIndex);
                }
                entry = new Entry { BoatIndex = msg.BoatIndex };
                _byBoat.Add(entry.BoatIndex, entry);
            }
            entry.Generation = msg.Generation;
            entry.Tick = msg.Tick;
            entry.ReceiveTime = now;
            entry.RealPos = msg.RealPos;
            // The far stream carries the body's own velocity; a ship whose crew sleeps covers more per real second.
            entry.Velocity = Vector3.ClampMagnitude(msg.RealVel, 25f) * (Runtime.CoopBehaviour.Instance?.Env?.SeaSleepRate ?? 1f);
            entry.Rotation = msg.Rot.normalized;
            entry.SimWaveY = BoatStateMsg.DecodeSimWaveY(msg.SimWaveYmm);
        }


        public void ReceiveLamps(FarBoatVisualMsg msg)
        {
            if (msg == null || !Far(msg.BoatIndex) || msg.ReceiverBubble != _authority.ActiveBubbleId ||
                msg.ReceiverEpoch != _authority.ActiveBubbleEpoch || !_byBoat.TryGetValue(msg.BoatIndex, out Entry entry) ||
                msg.Generation != entry.Generation || msg.Tick <= entry.LampsTick ||
                msg.Tick < entry.Tick - 1000 || msg.Tick > entry.Tick + 2000) return;
            entry.LampsTick = msg.Tick;
            entry.Lamps = msg.LitPoints;
            entry.LampsReceived = Time.unscaledTime;
        }

        public void Tick(float dt)
        {
            float now = Time.unscaledTime;
            _remove.Clear();
            foreach (var kv in _fences)
                if (now >= kv.Value.Until) _remove.Add(kv.Key);
            for (int i = 0; i < _remove.Count; i++) _fences.Remove(_remove[i]);
            _remove.Clear();
            if (_byBoat.Count == 0) return;

            if (!CoordSpace.Ready || !GameState.playing || GameState.currentlyLoading || GameState.waitingForShift || CoordSpace.ShiftingThisFrame)
            {
                foreach (var entry in _byBoat.Values) Return(entry);
                return;
            }

            var observer = Refs.observerMirror;
            Vector3 realEye = observer != null ? CoordSpace.LocalToReal(observer.transform.position) : Vector3.zero;
            _ranked.Clear();
            foreach (var kv in _byBoat)
            {
                var entry = kv.Value;
                if (!Far(entry.BoatIndex) || HorizonVisualPolicy.Retired(now - entry.ReceiveTime) ||
                    BoatGenerationBook.Session.Compare(entry.BoatIndex, entry.Generation) == GenerationOrder.Past)
                {
                    _remove.Add(kv.Key);
                    continue;
                }
                entry.DistanceSq = (entry.RealPos - realEye).sqrMagnitude;
                _ranked.Add(entry);
            }
            for (int i = 0; i < _remove.Count; i++) Remove(_remove[i]);
            _remove.Clear();

            _ranked.Sort(Rank);
            int visible = Math.Min(HorizonVisualPolicy.MaxVisible, _ranked.Count);
            for (int i = visible; i < _ranked.Count; i++) Return(_ranked[i]);
            for (int i = 0; i < visible; i++) Present(_ranked[i], now, dt);
            _ranked.Clear();
        }

        private void Present(Entry entry, float now, float dt)
        {
            if (!EnsureResources()) return;
            bool first = entry.Slot == null || entry.Slot.Object == null;
            if (first) entry.Slot = Take();
            Visual visual = entry.Slot;
            float age = Mathf.Max(0f, now - entry.ReceiveTime);
            Transform t = visual.Object.transform;
            Vector3 local = CoordSpace.RealToLocal(entry.RealPos + entry.Velocity * HorizonVisualPolicy.Prediction(age));
            local.y += OceanSurfaceEvaluator.ComputeVisualYOffset(local, entry.SimWaveY, isLocalBoat: false);
            if (first || (t.position - local).sqrMagnitude > 10000f)
                t.SetPositionAndRotation(local, entry.Rotation);
            else if (dt > 0f)
            {
                float blend = 1f - Mathf.Exp(-8f * dt);
                t.SetPositionAndRotation(Vector3.Lerp(t.position, local, blend), Quaternion.Slerp(t.rotation, entry.Rotation, blend));
            }
            int template = ResolveShape(entry.BoatIndex);
            if (visual.Shape != template)
            {
                t.localScale = template == 2 ? new Vector3(1.55f, 1.32f, 1.5f)
                    : template == 1 ? new Vector3(1.22f, 1.13f, 1.24f) : Vector3.one;
                visual.Shape = template;
            }
            _properties.SetColor(ColorId, new Color(.32f, .29f, .24f, HorizonVisualPolicy.Opacity(age)));
            visual.Renderer.SetPropertyBlock(_properties);
            PresentLamps(visual, entry, now, t.localScale);
        }

        private void PresentLamps(Visual visual, Entry entry, float now, Vector3 scale)
        {
            int count = entry.Lamps != null && now - entry.LampsReceived <= 2.5f ? entry.Lamps.Length : 0;
            if (count == 0 && visual.Lamps == null) return;
            if (visual.Lamps == null) visual.Lamps = new MeshRenderer[FarBoatVisualMsg.MaxPoints];
            for (int i = 0; i < visual.Lamps.Length; i++)
            {
                MeshRenderer marker = visual.Lamps[i];
                if (i >= count)
                {
                    if (marker != null) marker.gameObject.SetActive(false);
                    continue;
                }
                if (marker == null)
                {
                    if (_lampMesh == null) _lampMesh = CreateLampMarker();
                    var go = new GameObject("SailwindCoop.HorizonLampMarker");
                    go.transform.SetParent(visual.Object.transform, false);
                    go.AddComponent<MeshFilter>().sharedMesh = _lampMesh;
                    marker = go.AddComponent<MeshRenderer>();
                    marker.sharedMaterial = _material;
                    marker.shadowCastingMode = ShadowCastingMode.Off;
                    marker.receiveShadows = false;
                    marker.lightProbeUsage = LightProbeUsage.Off;
                    marker.reflectionProbeUsage = ReflectionProbeUsage.Off;
                    visual.Lamps[i] = marker;
                }
                Vector3 p = entry.Lamps[i];
                marker.transform.localPosition = new Vector3(p.x / scale.x, p.y / scale.y, p.z / scale.z);
                marker.gameObject.SetActive(true);
                _properties.SetColor(ColorId, new Color(1f, .69f, .26f, HorizonVisualPolicy.Opacity(now - entry.ReceiveTime)));
                marker.SetPropertyBlock(_properties);
            }
        }

        private static Mesh CreateLampMarker()
        {
            var mesh = new Mesh { name = "SailwindCoop.HorizonLamp" };
            mesh.vertices = new[]
            {
                new Vector3(-.6f,0f,0f), new Vector3(.6f,0f,0f), new Vector3(0f,-.6f,0f), new Vector3(0f,.6f,0f),
                new Vector3(0f,0f,-.6f), new Vector3(0f,0f,.6f),
            };
            mesh.uv = new Vector2[6];
            var white = new Color32(255,255,255,255);
            mesh.colors32 = new[] { white, white, white, white, white, white };
            mesh.triangles = new[] { 0,2,1, 0,1,3, 4,2,5, 4,5,3 };
            mesh.RecalculateBounds();
            return mesh;
        }

        private static int ResolveShape(ushort boatIndex)
        {
            int prefab = boatIndex;
            var coop = Runtime.CoopBehaviour.Instance;
            var ded = coop != null ? coop.Dedicated : null;
            if (ded != null && ded.Bubbles.TryGetKnownVesselState(boatIndex, out VesselManifestDto manifest) && manifest != null)
                prefab = manifest.PrefabIndex;
            switch (prefab)
            {
                case 30: case 50: case 80: return 2; // Ganja, Brig, Junk
                case 20: case 70: return 1; // Sanbuq, Jong
                default: return 0;
            }
        }

        private bool EnsureResources()
        {
            if (_root == null)
            {
                _pool.Clear();
                _root = new GameObject("SailwindCoop.HorizonVisuals").transform;
            }
            if (_material == null)
            {
                Shader shader = Shader.Find("Sprites/Default");
                if (shader == null) return false;
                _material = new Material(shader);
                _properties = new MaterialPropertyBlock();
            }
            if (_mesh == null) _mesh = CreateSilhouette();
            return true;
        }

        private Visual Take()
        {
            while (_pool.Count > 0)
            {
                Visual item = _pool.Pop();
                if (item.Object == null) continue;
                item.Object.SetActive(true);
                return item;
            }
            var go = new GameObject("SailwindCoop.HorizonHull");
            go.transform.SetParent(_root, false);
            go.AddComponent<MeshFilter>().sharedMesh = _mesh;
            var renderer = go.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = _material;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.lightProbeUsage = LightProbeUsage.Off;
            renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            return new Visual { Object = go, Renderer = renderer };
        }

        private static Mesh CreateSilhouette()
        {
            // Simplified 14 m cutter hull and mast. Unknown/custom rigs remain neutral.
            var mesh = new Mesh { name = "SailwindCoop.HorizonSilhouette" };
            mesh.vertices = new[]
            {
                new Vector3(0f,.9f,8f), new Vector3(-2.2f,.8f,1f), new Vector3(2.2f,.8f,1f),
                new Vector3(-1.6f,.9f,-6f), new Vector3(1.6f,.9f,-6f), new Vector3(0f,-1.2f,-1f),
                new Vector3(-.12f,.8f,.3f),new Vector3(.12f,.8f,.3f),new Vector3(0f,7f,.3f),
                new Vector3(0f,.8f,.18f),new Vector3(0f,.8f,.42f),
            };
            mesh.uv = new Vector2[11];
            var colors = new Color32[11];
            for (int i = 0; i < colors.Length; i++) colors[i] = new Color32(255,255,255,255);
            mesh.colors32 = colors;
            mesh.triangles = new[] { 0,1,2, 1,3,4, 1,4,2, 0,5,1, 0,2,5, 1,5,3, 5,2,4, 3,5,4, 6,7,8, 9,10,8 };
            mesh.RecalculateBounds();
            return mesh;
        }

        private void Return(Entry entry)
        {
            Visual slot = entry.Slot;
            entry.Slot = null;
            if (slot == null || slot.Object == null) return;
            slot.Object.SetActive(false);
            if (slot.Lamps != null)
                for (int i = 0; i < slot.Lamps.Length; i++)
                    if (slot.Lamps[i] != null) slot.Lamps[i].gameObject.SetActive(false);
            if (_pool.Count < HorizonVisualPolicy.MaxVisible) _pool.Push(slot);
            else UnityEngine.Object.Destroy(slot.Object);
        }

        public void Remove(ushort index)
        {
            if (!_byBoat.TryGetValue(index, out Entry entry)) return;
            Return(entry);
            _byBoat.Remove(index);
            if (_fences.Count >= HorizonVisualPolicy.MaxFences && !_fences.ContainsKey(index))
            {
                float earliest = float.PositiveInfinity;
                ushort earliestIndex = 0;
                foreach (var kv in _fences)
                    if (kv.Value.Until < earliest) { earliest = kv.Value.Until; earliestIndex = kv.Key; }
                _fences.Remove(earliestIndex);
            }
            _fences[index] = new Fence { Generation = entry.Generation, Tick = entry.Tick, Until = Time.unscaledTime + HorizonVisualPolicy.FenceLifetimeSeconds };
        }

        public void Clear()
        {
            foreach (var item in _byBoat.Values) Return(item);
            _byBoat.Clear();
            _pool.Clear();
            _fences.Clear();
            _ranked.Clear();
            _remove.Clear();
            if (_root != null) UnityEngine.Object.Destroy(_root.gameObject);
            if (_material != null) UnityEngine.Object.Destroy(_material);
            if (_mesh != null) UnityEngine.Object.Destroy(_mesh);
            if (_lampMesh != null) UnityEngine.Object.Destroy(_lampMesh);
            _lampMesh = null;
            _root = null;
            _material = null;
            _mesh = null;
            _properties = null;
        }

        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v) && Mathf.Abs(v) < 100000000f;
        private static bool Finite(Vector3 v) => Finite(v.x) && Finite(v.y) && Finite(v.z);
        private static bool Finite(Quaternion q) => Finite(q.x) && Finite(q.y) && Finite(q.z) && Finite(q.w) &&
            Mathf.Abs(q.x) <= 1.1f && Mathf.Abs(q.y) <= 1.1f && Mathf.Abs(q.z) <= 1.1f && Mathf.Abs(q.w) <= 1.1f &&
            q.x*q.x + q.y*q.y + q.z*q.z + q.w*q.w > .01f;
    }
}
