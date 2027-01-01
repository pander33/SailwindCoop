using System;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Ephemeral observer-only optical effect. Never touches the vendor's catchable swarm.</summary>
    internal static class KeepsakesFireflyVisual
    {
        private const int MaxGroups = 8, MaxBugs = 8, MaxPacked = 0xffffff;
        private const float Lifetime = 60f, MaxDistanceSq = 45f * 45f;
        private static FieldInfo _mesh, _materials, _colors;
        private static readonly List<Group> Groups = new List<Group>(MaxGroups);
        private static uint _bubble, _epoch, _leader;

        private sealed class Group
        {
            internal GameObject Root;
            internal Transform[] Bugs;
            internal Light Light;
            internal Vector3 Center;
            internal float Started, Seed;
            internal ushort Boat = KeepsakeFireflyVisualWire.World;
            internal uint Generation;
            internal Guid Vessel;
            internal Transform Hull;
        }

        internal static void Bind(Type jar)
        {
            _mesh = _materials = _colors = null;
            if (jar == null) return;
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var mesh = jar.GetField("bola", flags);
            var materials = jar.GetField("mats", flags);
            var colors = jar.GetField("Colores", flags);
            if (mesh?.FieldType != typeof(Mesh) || materials?.FieldType != typeof(Material[]) || colors?.FieldType != typeof(Color[])) return;
            _mesh = mesh; _materials = materials; _colors = colors;
        }

        private static bool TryGetAssets(out Mesh mesh, out Material[] mats, out Color[] colors)
        {
            mesh = null; mats = null; colors = null;
            try
            {
                mesh = _mesh?.GetValue(null) as Mesh;
                mats = _materials?.GetValue(null) as Material[];
                colors = _colors?.GetValue(null) as Color[];
                if (mesh == null || mats == null || mats.Length != 7 || colors == null || colors.Length != 7) return false;
                for (int i = 0; i < mats.Length; i++) if (mats[i] == null) return false;
                return true;
            }
            catch { return false; }
        }

        // Scene assets may not exist when negotiation witnesses the
        // exact supported contract, while each incoming transient checks real assets.
        internal static bool BindingReady => _mesh != null && _materials != null && _colors != null;

        internal static bool TryDecodePacked(int packed, int[] colors, out int count)
        {
            count = 0;
            if (packed <= 0 || packed > MaxPacked || colors == null || colors.Length < MaxBugs) return false;
            for (int i = 0; i < MaxBugs; i++)
            {
                int value = (packed >> (3 * i)) & 7;
                if (value == 0) return count > 0 && (packed >> (3 * i)) == 0;
                colors[count++] = value - 1;
            }
            return true;
        }

        internal static bool StillVisible(float elapsed, float distanceSq, float night)
            => elapsed >= 0f && elapsed < Lifetime && distanceSq >= 0f && distanceSq <= MaxDistanceSq && night >= .3f;

        private static float Night()
        {
            if (Sun.sun == null) return 1f;
            float hour = Sun.sun.localTime;
            return hour >= 12f ? Mathf.InverseLerp(18f, 19.5f, hour) : 1f - Mathf.InverseLerp(5f, 6.5f, hour);
        }

        private static void ObserveRoute()
        {
            var authority = CoopBehaviour.Instance?.Authority;
            uint bubble = authority?.ActiveBubbleId ?? 0, epoch = authority?.ActiveBubbleEpoch ?? 0, leader = authority?.LeaderNetId ?? 0;
            if (bubble == _bubble && epoch == _epoch && leader == _leader) return;
            Clear();
            _bubble = bubble; _epoch = epoch; _leader = leader;
        }

        internal static bool ValidAnchorIdentity(ushort boat, uint wireGeneration, uint manifestGeneration,
            uint sessionGeneration, bool active, bool live, bool fenced) => boat != 0 && boat != KeepsakeFireflyVisualWire.World &&
            wireGeneration != 0 && wireGeneration == manifestGeneration && wireGeneration == sessionGeneration && active && live && !fenced;

        private static bool ResolveLiveHull(ushort boat, uint generation, out Transform hull, out Guid vessel)
        {
            hull = null; vessel = Guid.Empty;
            if (boat == KeepsakeFireflyVisualWire.World || boat == 0 || generation == 0) return false;
            var coop = CoopBehaviour.Instance;
            var authority = coop?.Authority;
            var bubbles = coop?.Dedicated?.Bubbles;
            if (authority == null || bubbles == null || !authority.HasBubbleAssignment ||
                !bubbles.TryGetKnownVesselState(boat, out var manifest) || manifest == null || manifest.VesselId == Guid.Empty ||
                manifest.BoatIndex != boat) return false;
            var mode = bubbles.Lifecycle.GetMode(boat);
            bool active = SessionGateway.IsDedicatedBubbleBoat(boat) &&
                (mode == VesselAuthorityMode.ActiveSimulated || mode == VesselAuthorityMode.Slaved);
            bool fenced = authority.IsServerBoatFenced(boat) || authority.IsScopedLeasePending(boat) ||
                BoatSync.IsHandoverAwaitingSnapshot(boat) || ShipyardSync.Suspended(boat);
            var body = BoatLocator.FindByIndex(boat);
            bool live = body != null && body.gameObject.activeInHierarchy && BoatLocator.IndexOf(body) == boat;
            if (!ValidAnchorIdentity(boat, generation, manifest.Generation, BoatGenerationBook.Session.Get(boat), active, live, fenced)) return false;
            hull = body; vessel = manifest.VesselId;
            return true;
        }

        private static bool StillBoundToHull(Group group)
            => group.Hull != null && ResolveLiveHull(group.Boat, group.Generation, out var live, out var vessel) &&
                ReferenceEquals(live, group.Hull) && vessel == group.Vessel;

        internal static void TryShow(KeepsakeStateMsg msg)
        {
            if (!KeepsakeFireflyVisualWire.TryRead(msg, out int packed, out ushort boat, out uint generation) || !CoordSpace.Ready) return;
            var camera = Camera.main;
            if (camera == null) return;
            var center = new Vector3(msg.X, msg.Y, msg.Z) + Vector3.up * .3f;
            float distance = (CoordSpace.RealToLocal(center) - camera.transform.position).sqrMagnitude;
            if (!StillVisible(0f, distance, Night())) return;
            var colors = new int[MaxBugs];
            if (!TryDecodePacked(packed, colors, out int count) || !TryGetAssets(out var mesh, out var mats, out var palette)) return;
            ObserveRoute();
            // Avoid an unbounded allocation if several nearby players release jars together.
            if (Groups.Count >= MaxGroups) RemoveAt(0);
            GameObject root = null;
            try
            {
                root = new GameObject("Coop firefly release (observer only)");
                if (Refs.shiftingWorld != null) root.transform.SetParent(Refs.shiftingWorld, false);
                root.transform.position = CoordSpace.RealToLocal(center);
                var group = new Group { Root = root, Center = center, Started = Time.unscaledTime,
                    Seed = ((packed ^ msg.HolderInstanceId) % 1021) * .17f, Bugs = new Transform[count] };
                // The server stamps the accepted support and generation. Resolve that exact live body once;
                // never infer from a jar/puppet, and never retry later against a possibly reused index.
                if (ResolveLiveHull(boat, generation, out var hull, out var vessel))
                {
                    group.Boat = boat; group.Generation = generation; group.Vessel = vessel; group.Hull = hull;
                    root.transform.SetParent(hull, true);
                }
                Color lightColor = Color.black;
                for (int i = 0; i < count; i++)
                {
                    var bug = new GameObject("firefly visual");
                    bug.transform.SetParent(root.transform, false);
                    bug.transform.localScale = Vector3.one * .012f;
                    bug.AddComponent<MeshFilter>().sharedMesh = mesh;
                    bug.AddComponent<MeshRenderer>().sharedMaterial = mats[colors[i]];
                    group.Bugs[i] = bug.transform;
                    lightColor += palette[colors[i]];
                }
                var emitter = new GameObject("firefly visual light");
                emitter.transform.SetParent(root.transform, false);
                group.Light = emitter.AddComponent<Light>();
                group.Light.type = LightType.Point;
                group.Light.range = 3.5f;
                group.Light.shadows = LightShadows.None;
                group.Light.color = lightColor / count;
                Animate(group, Time.time, Night());
                Groups.Add(group);
            }
            catch (Exception e)
            {
                if (root != null) UnityEngine.Object.Destroy(root);
                Plugin.Logger?.LogWarning("[Keepsakes] Firefly observer visual: " + e.Message);
            }
        }

        private static void Animate(Group group, float time, float night)
        {
            float glow = 0f;
            for (int i = 0; i < group.Bugs.Length; i++)
            {
                var bug = group.Bugs[i];
                if (bug == null) continue;
                float phase = group.Seed + i * 2.399963f;
                float drift = time * (.29f + i * .027f);
                bug.localPosition = new Vector3(1.3f * Mathf.Sin(drift + phase), .55f * Mathf.Sin(drift * 1.31f + phase * .71f),
                    1.3f * Mathf.Cos(drift * .81f + phase));
                float pulse = Mathf.Clamp01(Mathf.Sin(time * 1.5f + phase) * 1.6f + .6f) * night;
                bug.localScale = Vector3.one * (.006f + .01f * pulse);
                glow += pulse;
            }
            if (group.Light != null)
            {
                group.Light.intensity = .15f + .5f * glow / group.Bugs.Length;
                if (group.Bugs[0] != null) group.Light.transform.position = group.Bugs[0].position;
            }
        }

        internal static void Tick(bool connected)
        {
            if (Groups.Count == 0) return;
            if (!connected || !CoordSpace.Ready) { Clear(); return; }
            ObserveRoute();
            if (Groups.Count == 0) return;
            var camera = Camera.main;
            if (camera == null) { Clear(); return; }
            float now = Time.unscaledTime, time = Time.time, night = Night();
            for (int i = Groups.Count - 1; i >= 0; i--)
            {
                var group = Groups[i];
                if (group.Root == null) { RemoveAt(i); continue; }
                Vector3 local;
                if (group.Boat != KeepsakeFireflyVisualWire.World)
                {
                    // A destroyed, fenced, replaced or no-longer-active hull ends its own effect.
                    // Do not reparent to a different object, even if the numeric slot is reused.
                    if (!StillBoundToHull(group)) { RemoveAt(i); continue; }
                    local = group.Root.transform.position;
                }
                else
                {
                    // A release without qualified support stays in real space across origin shifts.
                    local = CoordSpace.RealToLocal(group.Center);
                    group.Root.transform.position = local;
                }
                if (!StillVisible(now - group.Started, (local - camera.transform.position).sqrMagnitude, night))
                { RemoveAt(i); continue; }
                Animate(group, time, night);
            }
        }

        private static void RemoveAt(int index)
        {
            var root = Groups[index].Root;
            Groups.RemoveAt(index);
            if (root != null) UnityEngine.Object.Destroy(root);
        }

        internal static void Clear()
        {
            for (int i = Groups.Count - 1; i >= 0; i--) RemoveAt(i);
            _bubble = _epoch = _leader = 0;
        }
    }
}
