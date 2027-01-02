using UnityEngine;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    // Local bed/edit restrictions are not a grant of physics authority. A missing witness always
    // restores the native answer. World sleep, warp, recovery, load and debug locks stay global.
    internal static class ScopedCargoFreeze
    {
        internal static bool HasLocalEditor => GameState.currentShipyard || ShipyardSync.Instance?.PierEditor != null;
        internal static bool CargoSleeping(ShipItem item) => GameState.sleeping || SleepPhysics.FreezeCargoActive || BedFreeze(item);
        internal static bool LocalFreeze(ShipItem item) => BedFreeze(item) || ShipyardFreeze(item);

        private static bool Valid(ushort id) => id != 0 && id != BoatLocator.NoBoat;
        // The extra pier preview does not exist in vanilla: with no binding/subject/target
        // evidence retain the original value, even when that value was false.
        internal static bool Applies(bool native, bool eligible, ushort deck, ushort target, bool shore, bool pier)
        {
            if (!eligible || !Valid(deck) || (!shore && !Valid(target))) return native;
            return (native || pier) && !shore && target == deck;
        }

        // Agreed world warp and the local coarse-physics cargo threshold are different:
        // sea physics at x2/x4 (and calendar-only Timeskip) can keep the normal fixed step.
        // The extra world-warp fence preserves an existing bed/editor restriction only.
        // It must not be added to CargoSleeping, which would freeze awake participants too.
        internal static bool MayScopeForSleep(bool sleeping, bool freezeCargoActive, bool worldWarp)
            => !sleeping && !freezeCargoActive && !worldWarp;

        private static bool TryScope(ShipItem item, out ushort deck)
        {
            deck = BoatLocator.NoBoat;
            return ItemPatches.NativeScopedFreezeBound && GameState.playing && !GameState.justStarted &&
                !GameState.currentlyLoading && !GameState.loadingBoatLocalItems && GameState.loadingScenes == 0 &&
                !GameState.changingStartRegion && !GameState.recovering && SessionGateway.IsGameplayConnected() &&
                MayScopeForSleep(GameState.sleeping, SleepPhysics.FreezeCargoActive,
                    CoopBehaviour.Instance?.Env?.DedicatedWarpActive == true) &&
                ItemSync.TryGetSimulatedDeck(item, out deck) && ItemSync.IsLooseFreezeSubject(item);
        }

        internal static bool BedFreeze(ShipItem item)
        {
            var bed = GameState.inBed;
            if (!bed) return false;
            try
            {
                if (!TryScope(item, out var deck)) return true;
                var target = ActualBedSupport(bed, out bool shore);
                return Applies(true, true, deck, target, shore, false);
            }
            catch { return true; }
        }

        internal static bool ShipyardFreeze(ShipItem item)
        {
            var native = GameState.currentShipyard;
            var pier = ShipyardSync.Instance?.PierEditor;
            if (!native && !pier) return false;
            try
            {
                // In Solo, while loading, on a puppet, or after a failed IL bind, return *exactly*
                // the native guard. A pier preview is additional evidence only in the live session.
                if (!TryScope(item, out var deck)) return native;
                if (native && pier && native != pier) return true;
                var editor = native ? native : pier;
                var actual = editor.GetCurrentBoat();
                if (!actual) return native;
                ushort target = ShipyardSync.ResolveCargoEditorHull(editor, actual);
                return Applies(native, true, deck, target, false, pier);
            }
            catch { return native; }
        }

        private static ushort ParentHull(Transform node)
        {
            for (var t = node; t != null; t = t.parent)
            {
                ushort id = BoatLocator.IndexOf(t);
                if (Valid(id)) return id;
            }
            return BoatLocator.NoBoat;
        }

        private static ushort ActualBedSupport(Transform bed, out bool shore)
        {
            shore = false;
            if (!bed.gameObject.activeInHierarchy || !bed.gameObject.scene.isLoaded) return BoatLocator.NoBoat;
            var portable = bed.GetComponentInParent<ShipItemBed>();
            if (portable != null && portable.held != null) return BoatLocator.NoBoat;
            var hull = portable != null ? portable.currentActualBoat : null;
            ushort id = ParentHull(bed);
            if (hull != null)
            {
                ushort reported = BoatLocator.IndexOf(hull);
                if (!Valid(reported) || (Valid(id) ? reported != id : !ItemSync.BedOnLinkedWalkDeck(portable, hull)))
                    return BoatLocator.NoBoat;
                id = reported;
            }
            var player = GameState.currentBoat;
            if (player != null)
            {
                ushort aboard = BoatLocator.IndexOf(player);
                if (!Valid(aboard) || (Valid(id) && id != aboard)) return BoatLocator.NoBoat;
                if (!Valid(id))
                {
                    // The native fixed berth can live in the stationary walk hierarchy, separate
                    // from the moving hull. A matching native hull or embarked portable bed is proof;
                    // a possibly stale currentBoat on its own is not.
                    var berth = bed.GetComponentInParent<GPButtonBed>();
                    if (berth == null || berth.damage == null) return BoatLocator.NoBoat;
                    var damage = berth.damage.transform;
                    ushort supported = portable == null ? FixedBerthHull(bed, player, damage, aboard) : ShipyardSync.ResolveHull(damage);
                    if (supported != aboard) return BoatLocator.NoBoat;
                    id = aboard;
                }
            }
            if (Valid(id)) return id;
            // Do not mistake an unindexed boat or a transient/loose object for land. Only actual
            // island ancestry or a physical contact under the portable bed proves a shore berth.
            if (player != null || (portable != null && portable.currentWalkCol != null) ||
                bed.GetComponentInParent<BoatEmbarkCollider>() != null || bed.GetComponentInParent<BoatDamage>() != null ||
                bed.GetComponentInParent<BoatHorizon>() != null)
                return BoatLocator.NoBoat;
            shore = OnIsland(bed) || (portable != null && PortableBedTouchesShore(portable));
            return BoatLocator.NoBoat;
        }

        // Cache only the fallback for a native fixed berth whose damage/walk wrapper is
        // above the actual hull, not the bed proof or any item's authority. A fixed berth's
        // wrapper membership is fixed for this step; an owned-set revision or a changed
        // physical relation both force a fresh lookup.
        private static readonly FixedBerthHullCache _fixedBerthHull = new FixedBerthHullCache();

        private static ushort FixedBerthHull(Transform bed, Transform player, Transform damage, ushort aboard)
        {
            // Preserve ResolveHull's preference for actual ancestors, including ambiguous
            // or invalid root ids. Even a cache hit must not borrow a previous hierarchy.
            for (var t = damage; t != null; t = t.parent)
            {
                ushort id = BoatLocator.IndexOf(t);
                if (id != BoatLocator.NoBoat) return id;
            }

            // ResolveHull can otherwise scan every owned hull for an enclosing wrapper.
            // Verify the live canonical hull relation first, then cache just that scan.
            var hull = BoatLocator.FindByIndex(aboard);
            if (hull == null || !hull.IsChildOf(damage)) return BoatLocator.NoBoat;
            int frame = Time.frameCount, epoch = BoatLocator.SetEpoch;
            float step = Time.fixedTime;
            int bedId = bed.GetInstanceID(), playerId = player.GetInstanceID();
            int damageId = damage.GetInstanceID(), hullId = hull.GetInstanceID();
            if (_fixedBerthHull.TryGet(frame, step, epoch, bedId, playerId, damageId, hullId, out var cached))
                return cached;
            ushort target = ShipyardSync.ResolveHull(damage);
            _fixedBerthHull.Store(frame, step, epoch, bedId, playerId, damageId, hullId, target);
            return target;
        }

        private sealed class FixedBerthHullCache
        {
            private int _frame = -1, _epoch, _bedId, _playerId, _damageId, _hullId;
            private float _step;
            private ushort _target;

            internal bool TryGet(int frame, float step, int epoch, int bedId, int playerId, int damageId, int hullId, out ushort target)
            {
                target = _target;
                return _frame == frame && _step == step && _epoch == epoch && _bedId == bedId &&
                    _playerId == playerId && _damageId == damageId && _hullId == hullId;
            }

            internal void Store(int frame, float step, int epoch, int bedId, int playerId, int damageId, int hullId, ushort target)
            {
                _frame = frame;
                _step = step;
                _epoch = epoch;
                _bedId = bedId;
                _playerId = playerId;
                _damageId = damageId;
                _hullId = hullId;
                _target = target;
            }
        }

        private static bool OnIsland(Transform tr) => tr.GetComponentInParent<IslandSceneryScene>() != null ||
            tr.GetComponentInParent<IslandHorizon>() != null || tr.GetComponentInParent<Port>() != null;

        private static int _shoreBed, _shoreFrame = -1;
        private static bool _touchesShore;
        private static float _shorePhysicsTime;
        private static Vector3 _shorePosition;
        private static bool PortableBedTouchesShore(ShipItemBed bed)
        {
            // One non-allocating contact probe for the one current bed, not a zone around the player.
            int id = bed.GetInstanceID(), frame = Time.frameCount;
            var rb = bed.itemRigidbodyC != null ? bed.itemRigidbodyC.GetBody() : null;
            if (rb == null) return false;
            if (_shoreFrame == frame && _shoreBed == id && _shorePhysicsTime == Time.fixedTime &&
                _shorePosition.Equals(rb.position)) return _touchesShore;
            _shoreFrame = frame; _shoreBed = id; _shorePhysicsTime = Time.fixedTime;
            _shorePosition = rb.position; _touchesShore = false;
            var col = rb.GetComponent<Collider>();
            if (col == null || !col.enabled || col.isTrigger) return false;
            var box = col.bounds;
            if (!Physics.Raycast(box.center, Vector3.down, out var hit, box.extents.y + Physics.defaultContactOffset * 2f,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore) || hit.collider == null) return false;
            var under = hit.collider.transform;
            if (under.IsChildOf(rb.transform) || hit.collider.attachedRigidbody != null ||
                under.GetComponentInParent<BoatEmbarkCollider>() != null || under.GetComponentInParent<BoatHorizon>() != null)
                return false;
            return _touchesShore = hit.collider is TerrainCollider || OnIsland(under);
        }
    }

    public sealed partial class ItemSync
    {
        internal static bool BedOnLinkedWalkDeck(ShipItemBed bed, Transform hull)
        {
            var walk = bed.currentWalkCol;
            if (walk == null || !bed.transform.IsChildOf(walk)) return false;
            var volume = CurrentEmbark.Get(bed);
            if (volume == null || !volume.enabled || !volume.transform.IsChildOf(hull)) return false;
            var embark = volume.GetComponent<BoatEmbarkCollider>();
            return embark != null && embark.walkCollider == walk;
        }
    }
}
