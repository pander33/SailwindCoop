using System.Collections.Generic;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Boat ids shared by all peers. The id is <c>SaveableObject.sceneIndex</c> (low byte) plus the index
    /// of the embark hull under that root (high byte, always 0 for vanilla boats). Boats come from the
    /// <c>SaveLoadManager</c> registry, so boats the game has deactivated for distance are included.
    ///
    /// Not a position in a <c>FindObjectsOfType</c> list: that skips inactive boats, and
    /// <c>BoatHorizonPerformanceSwitcher</c> deactivates boats beyond ~10 km (except while loading), so host
    /// and a freshly loaded guest got different lists and different numbering.
    ///
    /// <see cref="FindBoats"/> returns owned boats (what the host streams); <see cref="FindByIndex"/> and
    /// <see cref="IndexOf"/> resolve any saveable boat.
    /// </summary>
    public static class BoatLocator
    {
        public const ushort NoBoat = ushort.MaxValue;

        /// <summary>Ownership refresh interval; picks up purchases made without our event.</summary>
        public const float CacheSeconds = 1f;

        /// <summary>The hulls are searched again at least this often even without a change seen.
        /// RegistryChanged, HullsDestroyed, and Invalidate() already trigger immediate rebuilds on scene/purchase changes.</summary>
        public const float HullRescanSeconds = 120f;

        /// <summary>A boat of the registry with its hulls, ordered by path. Rebuilt only when the
        /// registry or a hull changes; ownership is read from <see cref="Saveable"/> each refresh.</summary>
        private sealed class BoatHulls
        {
            public int SceneIndex;
            public SaveableObject Saveable;
            public bool Purchasable;
            public readonly List<Transform> Hulls = new List<Transform>();
        }

        private static readonly List<BoatHulls> _hulls = new List<BoatHulls>();
        private static SaveableObject[] _registrySeen = new SaveableObject[256];
        private static int _registrySeenLength = -1;
        private static bool _hullsValid;
        private static float _hullsStamp = float.NegativeInfinity;

        private struct Entry
        {
            public ushort Id;
            public Transform Boat;
            public SaveableObject Saveable;
            public bool Purchasable;
        }

        private static readonly Dictionary<ushort, Entry> _byId = new Dictionary<ushort, Entry>();
        private static readonly Dictionary<Transform, ushort> _idOf = new Dictionary<Transform, ushort>();
        private static readonly List<Transform> _owned = new List<Transform>();
        private static readonly List<Transform> _all = new List<Transform>();
        private static readonly List<Entry> _ownedScratch = new List<Entry>();
        private static readonly List<Entry> _lastOwned = new List<Entry>();
        private static bool _lastHadBoats;
        private static readonly List<KeyValuePair<string, Transform>> _hullScratch =
            new List<KeyValuePair<string, Transform>>();
        private static readonly List<BoatEmbarkCollider> _embarkScratch = new List<BoatEmbarkCollider>(4);
        private static readonly System.Comparison<Entry> CompareOwned = (a, b) =>
            a.Purchasable != b.Purchasable ? (a.Purchasable ? 1 : -1) : a.Id.CompareTo(b.Id);
        private static readonly System.Comparison<KeyValuePair<string, Transform>> CompareHullPaths = (a, b) =>
            string.CompareOrdinal(a.Key, b.Key);
        private static float _cacheStamp = float.NegativeInfinity;
        private static bool _haveScan;
        private static int _setEpoch;

        /// <summary>Owned boats in the same order on every peer. Shared cache — do not modify.</summary>
        public static List<Transform> FindBoats()
        {
            EnsureScan();
            return _owned;
        }

        /// <summary>All saveable boats (owned and unowned). Shared cache — do not modify.</summary>
        public static List<Transform> FindAllBoats()
        {
            EnsureScan();
            return _all;
        }

        /// <summary>Fallback boat when the player is not on one.</summary>
        public static Transform FirstBoat()
        {
            var boats = FindBoats();
            return boats.Count > 0 ? boats[0] : null;
        }

        /// <summary>Force the next lookup to rescan. Call when the boat set changes (e.g. a purchase).</summary>
        public static void Invalidate()
        {
            _cacheStamp = float.NegativeInfinity;
            _checkedFrame = -1;
            _hullsValid = false;
        }

        /// <summary>False until an owned boat is known (purchase flags load after the registry exists).
        /// Callers treat false as "not known yet" rather than "no boat".</summary>
        public static bool IndicesAuthoritative
        {
            get { EnsureScan(); return _owned.Count > 0; }
        }

        /// <summary>Incremented when the owned set changes.</summary>
        public static int SetEpoch => _setEpoch;

        public static Transform FindByIndex(ushort index)
            => TryFind(index, out var entry) ? entry.Boat : null;

        internal static Transform FindByIndex(ushort index, out bool unowned)
        {
            unowned = false;
            if (!TryFind(index, out var entry)) return null;
            unowned = entry.Purchasable && entry.Saveable != null && !entry.Saveable.extraSetting;
            return entry.Boat;
        }

        private static bool TryFind(ushort index, out Entry entry)
        {
            if (index == NoBoat) { entry = default; return false; }
            EnsureScan();
            return _byId.TryGetValue(index, out entry) && entry.Boat != null;
        }

        public static ushort IndexOf(Transform boat)
        {
            if (boat == null) return NoBoat;
            EnsureScan();
            return _idOf.TryGetValue(boat, out var id) ? id : NoBoat;
        }

        internal static bool TryGetVesselRoot(ushort hullIndex, out ushort rootIndex, out bool purchased)
        {
            rootIndex = NoBoat;
            purchased = false;
            if (!TryFind(hullIndex, out var hull) || hull.Saveable == null) return false;
            int sceneIndex = hull.Saveable.sceneIndex;
            if (sceneIndex <= 0 || sceneIndex >= NoBoat) return false;
            rootIndex = (ushort)sceneIndex;
            purchased = hull.Purchasable && hull.Saveable.extraSetting;
            return true;
        }

        // A geometry-only embark hull may have a synthetic local index. Never deduce its canonical
        // root from the index arithmetic: cloned hulls use a different assignment and slots can collide.
        internal static bool TryGetSameSaveableRoot(ushort hullIndex, out ushort rootIndex, out Transform root)
        {
            root = null;
            if (!TryGetVesselRoot(hullIndex, out rootIndex, out _) || hullIndex == rootIndex ||
                !TryFind(hullIndex, out var hull) || !TryFind(rootIndex, out var primary) ||
                primary.Saveable != hull.Saveable) return false;
            root = primary.Boat;
            return true;
        }

        public static int SceneIndexOf(ushort index) =>
            index == NoBoat ? -1 : (index >= DynamicBoatCloneManager.FirstClonedSceneIndex ? index : (index & 0xFF));

        internal static void ForceRescan()
        {
            _haveScan = false;
            _hullsValid = false;
            _checkedFrame = -1;
        }

        private static int _checkedFrame = -1;

        private static void EnsureScan()
        {
            // Unscaled: timeScale is 0 on the host during a join.
            // Check HasDestroyed at most once per frame so hundreds of boat lookups per frame skip native null scans.
            int frame = Time.frameCount;
            if (_haveScan)
            {
                if (_checkedFrame == frame) return;
                if (Time.unscaledTime - _cacheStamp < CacheSeconds && !HasDestroyed())
                {
                    _checkedFrame = frame;
                    return;
                }
            }
            Rescan();
            _checkedFrame = frame;
        }

        private static bool HasDestroyed()
        {
            foreach (var kv in _byId)
                if (kv.Value.Boat == null || kv.Value.Saveable == null) return true;
            return false;
        }

        private static void Rescan()
        {
            _byId.Clear();
            _idOf.Clear();
            _owned.Clear();
            _all.Clear();
            _ownedScratch.Clear();

            SaveableObject[] registry = null;
            try
            {
                if (SaveLoadManager.instance != null) registry = SaveLoadManager.instance.GetCurrentObjects();
            }
            catch (System.Exception e)
            {
                Plugin.Logger.LogWarning("[BoatLocator] SaveLoadManager registry unavailable: " + e.Message);
            }

            if (registry != null)
            {
                if (!_hullsValid || RegistryChanged(registry) || HullsDestroyed() ||
                    Time.unscaledTime - _hullsStamp >= HullRescanSeconds)
                    RebuildHulls(registry);

                foreach (var b in _hulls)
                {
                    for (int sub = 0; sub < b.Hulls.Count && sub <= 0xFF; sub++)
                    {
                        ushort id = b.SceneIndex >= DynamicBoatCloneManager.FirstClonedSceneIndex
                            ? (ushort)(b.SceneIndex + sub)
                            : (ushort)((sub << 8) | b.SceneIndex);
                        if (id == NoBoat) continue;
                        var e = new Entry
                        {
                            Id = id,
                            Boat = b.Hulls[sub],
                            Saveable = b.Saveable,
                            Purchasable = b.Purchasable,
                        };
                        _byId[id] = e;
                        _idOf[e.Boat] = id;
                        _all.Add(e.Boat);
                        // Same rule as SaveableObject.UnpurchasedBoatOrMooringRope.
                        if (b.Saveable.extraSetting) _ownedScratch.Add(e);
                    }
                }
            }
            else _hullsValid = false;
            // Non-purchasable boats first, then by id.
            _ownedScratch.Sort(CompareOwned);
            for (int i = 0; i < _ownedScratch.Count; i++) _owned.Add(_ownedScratch[i].Boat);

            // Empty registry = scene not loaded yet; do not cache.
            _haveScan = _byId.Count > 0;
            if (!_haveScan) _hullsValid = false;
            _cacheStamp = Time.unscaledTime;

            // Activity is left out so hiding a distant boat does not bump the epoch.
            // Compare owned (Id, Boat) directly without allocating a StringBuilder every second.
            bool hadBoats = _byId.Count > 0;
            if (OwnedSetChanged(hadBoats))
            {
                _lastHadBoats = hadBoats;
                _lastOwned.Clear();
                for (int i = 0; i < _ownedScratch.Count; i++) _lastOwned.Add(_ownedScratch[i]);
                _setEpoch++;
                if (hadBoats)
                    Plugin.Logger.LogInfo("[BoatLocator] Boats: " + _byId.Count + " saveable, owned " +
                                          Signature(withActivity: true));
            }
        }

        private static bool OwnedSetChanged(bool hadBoats)
        {
            if (hadBoats != _lastHadBoats || _ownedScratch.Count != _lastOwned.Count) return true;
            for (int i = 0; i < _ownedScratch.Count; i++)
            {
                if (_ownedScratch[i].Id != _lastOwned[i].Id ||
                    !ReferenceEquals(_ownedScratch[i].Boat, _lastOwned[i].Boat))
                    return true;
            }
            return false;
        }

        /// <summary>The game fills its fixed registry array as objects register, so the array is the same
        /// object for a whole world: compare its slots with the ones the hulls were built from.</summary>
        private static bool RegistryChanged(SaveableObject[] registry)
        {
            int n = registry.Length;
            if (n != _registrySeenLength) return true;
            for (int i = 0; i < n; i++)
                if (!ReferenceEquals(registry[i], _registrySeen[i])) return true;
            return false;
        }

        private static bool HullsDestroyed()
        {
            foreach (var b in _hulls)
            {
                if (b.Saveable == null) return true;
                for (int i = 0; i < b.Hulls.Count; i++)
                    if (b.Hulls[i] == null) return true;
            }
            return false;
        }

        private static void RebuildHulls(SaveableObject[] registry)
        {
            _hulls.Clear();
            if (_registrySeen.Length < registry.Length)
                _registrySeen = new SaveableObject[registry.Length];
            int n = registry.Length;
            for (int i = 0; i < _registrySeen.Length; i++) _registrySeen[i] = i < n ? registry[i] : null;
            _registrySeenLength = n;
            _hullsStamp = Time.unscaledTime;
            _hullsValid = true;

            for (int si = 0; si < registry.Length; si++)
            {
                var so = registry[si];
                if (so == null || so.GetComponent<Crest.BoatProbes>() == null) continue;

                // Include inactive: distant boats are deactivated by the game.
                _hullScratch.Clear();
                _embarkScratch.Clear();
                try
                {
                    so.GetComponentsInChildren(true, _embarkScratch);
                    for (int c = 0; c < _embarkScratch.Count; c++)
                    {
                        var col = _embarkScratch[c];
                        if (col == null || col.transform.parent == null) continue;
                        Transform hull = col.transform.parent;
                        bool dup = false;
                        for (int k = 0; k < _hullScratch.Count; k++)
                            if (_hullScratch[k].Value == hull) { dup = true; break; }
                        if (!dup) _hullScratch.Add(new KeyValuePair<string, Transform>(PathOf(hull), hull));
                    }
                }
                finally { _embarkScratch.Clear(); }
                if (_hullScratch.Count == 0) continue;
                _hullScratch.Sort(CompareHullPaths);

                var boat = new BoatHulls
                {
                    SceneIndex = si,
                    Saveable = so,
                    Purchasable = so.GetComponent<PurchasableBoat>() != null,
                };
                for (int k = 0; k < _hullScratch.Count; k++) boat.Hulls.Add(_hullScratch[k].Value);
                _hulls.Add(boat);
            }
            _hullScratch.Clear();
        }

        private static string Signature(bool withActivity)
        {
            if (_ownedScratch.Count == 0) return _byId.Count > 0 ? "[]" : "";
            var sb = new System.Text.StringBuilder("[");
            for (int i = 0; i < _ownedScratch.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append('#').Append(_ownedScratch[i].Id).Append(' ').Append(_ownedScratch[i].Boat.name);
                if (withActivity && !_ownedScratch[i].Boat.gameObject.activeInHierarchy) sb.Append(" (hidden)");
            }
            return sb.Append(']').ToString();
        }

        public static string PathOf(Transform t)
        {
            if (t == null) return "";
            string path = t.name;
            Transform p = t.parent;
            while (p != null)
            {
                path = p.name + "/" + path;
                p = p.parent;
            }
            return path;
        }
    }
}
