using System;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    // Released Kemy Furniture 1.8 attaches this companion to ShipItem #498.
    // The crank itself is the original BilgePump, not a subclass. Kemy
    // replaces ApplyRotation with its own local axis but native Update still
    // subtracts water afterwards.
    internal static class KemyPortableBilgePump
    {
        private const string CompanionName = "KemyFurniture.Items.BilgePumpItem.BilgePumpItemLogic";

        private static Assembly _assembly;
        private static Type _companion;
        private static FieldInfo _pump, _item, _axis, _invert;
        private static readonly FieldInfo NativePumpAudio = AccessTools.Field(typeof(BilgePump), "audio");
        private static bool _hooksReady;
        private static float _noticeAt = -1f;

        internal static bool Ready => _hooksReady && ResolvePublishedType();

        private static bool ResolvePublishedType()
        {
            var a = KemyFurnitureProtocol.Published180Assembly;
            if (a == null || !KemyFurnitureProtocol.Published180ContentReady) return false;
            if (_assembly != a)
            {
                _assembly = a;
                _pump = _item = _axis = _invert = null;
                _companion = a.GetType(CompanionName, false);
                if (_companion == null || !typeof(MonoBehaviour).IsAssignableFrom(_companion)) return false;
                _pump = ExactField("pump", typeof(BilgePump));
                _item = ExactField("shipItem", typeof(ShipItem));
                _axis = ExactField("crankLocalAxis", typeof(Vector3));
                _invert = ExactField("invertCrankDirection", typeof(bool));
            }
            return _pump != null && _item != null && _axis != null && _invert != null;
        }

        private static FieldInfo ExactField(string name, Type expected)
        {
            var field = _companion.GetField(name, BindingFlags.DeclaredOnly | BindingFlags.Instance |
                BindingFlags.Public | BindingFlags.NonPublic);
            return field?.FieldType == expected ? field : null;
        }

        internal static ShipItem MovableRoot(BilgePump handle)
        {
            if (handle == null) return null;
            // Deliberately include inactive descendants in the stock filter.
            for (var t = handle.transform; t != null; t = t.parent)
            {
                var item = t.GetComponent<ShipItem>();
                if (item != null) return item;
            }
            return null;
        }

        internal static bool IsPortableItem(ShipItem item)
            => item != null && item.GetPrefabIndex() == PortablePumpTarget.Prefab;

        internal static bool IsKemyHandle(BilgePump handle) => HasKemyCompanion(MovableRoot(handle));

        internal static BilgePump[] FixedHandles(Transform boat)
            => PortablePumpTarget.FixedRoster(boat.GetComponentsInChildren<BilgePump>(true), IsKemyHandle);

        internal static bool TryPlacement(ShipItem item, BilgePump handle, out Transform boat,
            out ushort index, out Vector3 axis, out float sign)
        {
            boat = null; index = BoatLocator.NoBoat; axis = Vector3.up; sign = 1f;
            if (!Ready || !IsPortableItem(item) || !item.gameObject.activeInHierarchy ||
                !item.sold || !item.nailed || item.held != null)
                return false;
            var companion = item.GetComponent(_companion);
            if (companion == null || !(companion is Behaviour behaviour) || !behaviour.isActiveAndEnabled ||
                (_item.GetValue(companion) as ShipItem) != item) return false;
            var resolved = _pump.GetValue(companion) as BilgePump;
            if (resolved == null || !resolved.isActiveAndEnabled || (handle != null && handle != resolved) ||
                MovableRoot(resolved) != item || resolved.damage == null || resolved.damage.sunk) return false;

            var current = item.currentActualBoat;
            if (current != null)
            {
                // A real native attachment stays authoritative, including on
                // the host. A conflicting native attachment never gets a fallback.
                if (NativeBoatDamage(current) != resolved.damage) return false;
                for (var t = current; t != null; t = t.parent)
                {
                    ushort found = BoatLocator.IndexOf(t);
                    if (found == BoatLocator.NoBoat || BoatLocator.FindByIndex(found) != t) continue;
                    boat = t; index = found; break;
                }
                if (boat == null) return false;
            }
            else if (!TryGuestProjection(item, resolved, out boat, out index)) return false;
            var values = (Vector3)_axis.GetValue(companion);
            if (!Finite(values.x) || !Finite(values.y) || !Finite(values.z) || !Finite(values.sqrMagnitude)) return false;
            axis = values.sqrMagnitude > .0001f ? values.normalized : Vector3.up;
            sign = (bool)_invert.GetValue(companion) ? -1f : 1f;
            return true;
        }

        private static BoatDamage NativeBoatDamage(Transform boat)
            => boat.GetComponent<BoatDamage>() ?? boat.GetComponentInParent<BoatDamage>() ??
                boat.GetComponentInChildren<BoatDamage>();

        // A nailed guest replica can be correctly parented after receiving
        // ItemState without vanilla's physics fields. Use only its exact
        // approved deck projection; don't initialize or rewrite native fields.
        private static bool TryGuestProjection(ShipItem item, BilgePump handle, out Transform boat, out ushort index)
        {
            boat = null; index = BoatLocator.NoBoat;
            var coop = CoopBehaviour.Instance;
            if (coop?.PlayingCoop != true || coop.Net.Role != Role.Client || ItemSync.Instance == null)
                return false;

            var visualDamage = item.GetComponentInParent<BoatDamage>();
            if (visualDamage == null || visualDamage != handle.damage) return false;
            var walk = item.currentWalkCol;
            if (walk != null && (walk.GetComponentInParent<BoatDamage>() ??
                walk.GetComponentInChildren<BoatDamage>()) != visualDamage) return false;

            for (var t = item.transform.parent; t != null; t = t.parent)
            {
                ushort found = BoatLocator.IndexOf(t);
                if (found == BoatLocator.NoBoat) continue;
                // The first tracked ancestor is the actual geometry. Don't
                // skip a conflicting nested hull to reach the expected one.
                if (BoatLocator.FindByIndex(found) != t || NativeBoatDamage(t) != visualDamage ||
                    !ItemSync.Instance.HasCurrentKemyPumpReplica(item, found)) return false;
                boat = t; index = found; return true;
            }
            return false;
        }

        internal static BilgePump Handle(ShipItem item)
        {
            if (!Ready || !IsPortableItem(item)) return null;
            var c = item.GetComponent(_companion);
            return c != null ? _pump.GetValue(c) as BilgePump : null;
        }

        internal static bool HasKemyCompanion(ShipItem item)
        {
            if (!IsPortableItem(item)) return false;
            if (Ready) return item.GetComponent(_companion) != null;
            // Do not change another add-on's item merely for sharing a number.
            foreach (var b in item.GetComponents<MonoBehaviour>())
                if (b != null && b.GetType().FullName == CompanionName &&
                    b.GetType().Assembly.GetName().Name == "KemyFurniture") return true;
            return false;
        }

        internal static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        internal static void Install(Harmony harmony, bool motionHook)
        {
            try
            {
                var update = AccessTools.DeclaredMethod(typeof(BilgePump), "Update", Type.EmptyTypes);
                var activate = AccessTools.DeclaredMethod(typeof(BilgePump), "OnActivate", new[] { typeof(GoPointer) });
                if (update == null || activate == null || !motionHook) return;
                harmony.Patch(update, prefix: Patch(nameof(BeforeUpdate)), finalizer: Patch(nameof(AfterUpdate)));
                harmony.Patch(activate, prefix: Patch(nameof(BeforeActivate)));
                _hooksReady = true;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[KemyPortablePump] Optional native hooks not ready: " + e.Message);
            }
        }

        private static HarmonyMethod Patch(string name)
            => new HarmonyMethod(AccessTools.DeclaredMethod(typeof(KemyPortableBilgePump), name));

        private struct DrainGuard { internal bool Active; internal float NativeRate; }

        private static bool BeforeActivate(BilgePump __instance)
            => Permit(__instance, alwaysNotice: true, out _);

        private static bool BeforeUpdate(BilgePump __instance, out DrainGuard __state)
        {
            __state = default;
            if (!Permit(__instance, alwaysNotice: false, out bool guestPortable))
            {
                // Skipping native Update also skips its end-of-stroke audio
                // fade; do not leave a loop playing on a detached/denied pump.
                var audio = __instance != null ? NativePumpAudio?.GetValue(__instance) as AudioSource : null;
                if (audio != null && audio.isPlaying) audio.Stop();
                return false;
            }
            if (guestPortable)
            {
                // Preserve local crank animation, gauge/audio and costs, but
                // never let guest Update decrease its own BoatDamage water.
                __state = new DrainGuard { Active = true, NativeRate = __instance.drainRate };
                __instance.drainRate = 0f;
            }
            return true;
        }

        private static Exception AfterUpdate(BilgePump __instance, DrainGuard __state, Exception __exception)
        {
            if (__state.Active && __instance != null) __instance.drainRate = __state.NativeRate;
            return __exception;
        }

        private static bool Permit(BilgePump handle, bool alwaysNotice, out bool guestPortable)
        {
            guestPortable = false;
            var coop = CoopBehaviour.Instance;
            var net = coop?.Net;
            if (net == null || net.State != LinkState.Connected || net.Role == Role.None) return true;
            var item = MovableRoot(handle);
            bool guest = net.Role == Role.Client;
            bool tell = alwaysNotice || (handle != null && (handle.IsStickyClicked() || handle.IsCliked()));
            bool portable = HasKemyCompanion(item);
            if (!PortablePumpTarget.NativeUpdateAllowed(portable, coop.WorldGameplayPaused))
            {
                if (tell) Notice("The world is paused. The portable pump will work when it resumes.");
                return false; // Before native rotation, stamina, water/food costs and drain.
            }
            if (!portable)
            {
                if (tell && guest && !KemyFurnitureProtocol.CanExchange(net.HostModFeatures) &&
                    BoatDamageSync.Instance?.CanUseLegacyFixedPump(handle) == false)
                {
                    Notice("This boat's pump layout changed. Update the host before using its fixed pumps from a guest.");
                    return false;
                }
                return true;
            }
            try
            {
                bool placed = TryPlacement(item, handle, out _, out ushort boat, out _, out _) &&
                    !GameState.currentlyLoading && !ShipyardSync.Suspended(boat);
                if (placed)
                {
                    BoatDamageSync.Instance?.NotePortablePumpHull(boat);
                    if (ItemSync.Instance != null && ItemSync.Instance.TryKemyPumpPlacement(item, boat, out _) &&
                        (!guest || KemyFurnitureProtocol.CanExchange(net.HostModFeatures)))
                    {
                        guestPortable = guest;
                        return true; // host-local native drain is not repeated by sync.
                    }
                }
                if (tell)
                    Notice(!Ready ? "Portable pumping needs the supported Kemy Furniture 1.8.0 release and Co-op adapter here."
                        : guest && !KemyFurnitureProtocol.CanExchange(net.HostModFeatures)
                            ? "This portable pump needs a host with updated Co-op and supported Kemy Furniture 1.8."
                            : "Wait for this portable pump to be nailed down and synced to its boat.");
            }
            catch (Exception e)
            {
                if (tell) Notice("This portable pump could not be linked to its boat.");
                Plugin.Logger?.LogDebug("[KemyPortablePump] Placement check: " + e.Message);
            }
            return false;
        }

        internal static void Notice(string text)
        {
            if (Time.unscaledTime < _noticeAt) return;
            _noticeAt = Time.unscaledTime + 2f;
            CoopBehaviour.Notice(text);
        }
    }
}
