using System;
using SailwindCoop.Net;
using UnityEngine;
using RawCapture = System.Func<byte, ushort, uint, System.Guid, string, byte[]>;
using RawApply = System.Action<byte, ushort, uint, System.Guid, string, byte[], double>;
using RawCanApply = System.Func<byte, ushort, uint, System.Guid, string, bool>;

namespace SailwindCoop.ModApi
{
    public static partial class CoopModApiBridgeEntry
    {
        // Optional author capability, independent of the transport clock and of the existing local solar calendar.
        public static bool TryGetSharedGameHours(out double hours) => ModApiRuntime.TryGetSharedGameHours(out hours);

        // Additive scope/binding capability. These methods do not promise a world-operation endpoint.
        public static uint RegisterSelfSynced(string modGuid, string displayName, string modVersion,
            ushort schemaVersion, byte requirement, uint configFingerprint, uint prefabFingerprint)
        {
            if (requirement > (byte)ModRequirementPolicy.WorldCritical) return 0u;
            try
            {
                var h = CoopModApi.RegisterMod(new ModRegistrationSpec {
                    ModGuid = modGuid, DisplayName = displayName, ModVersion = modVersion, SchemaVersion = schemaVersion,
                    Requirement = (ModRequirementPolicy)requirement, ConfigFingerprint = configFingerprint,
                    PrefabFingerprint = prefabFingerprint, SynchronizesItself = true
                });
                // An existing registration is frozen during a session. Never report that its adapter
                // has been silenced when the active world actually elected the old registration.
                return ModSyncOwnership.SynchronizesItself(h.ModGuid) ? h.ModId : 0u;
            }
            catch (ArgumentException) { return 0u; }
            catch (InvalidOperationException) { return 0u; }
        }

        public static byte GetWorldStatus(string modGuid) =>
            CoopModApi.TryGetModHandle(modGuid, out var h) ? (byte)h.Scopes.WorldStatus : (byte)ModWorldStatus.Inactive;

        private static bool TryScopeKey(byte scope, ushort boat, uint item, Guid player, string scene, out ModStateKeyRef key)
        {
            key = default;
            bool noScene = string.IsNullOrEmpty(scene);
            switch ((ModStateScope)scope)
            {
                case ModStateScope.Global:
                    return boat == 0 && item == 0 && player == Guid.Empty && noScene;
                case ModStateScope.Vessel:
                    if (boat == ushort.MaxValue || item != 0 || player != Guid.Empty || !noScene) return false;
                    key = ModStateKeyRef.Vessel(boat); return true;
                case ModStateScope.Item:
                    if (boat != 0 || item == 0 || player != Guid.Empty || !noScene) return false;
                    key = ModStateKeyRef.Item(item); return true;
                case ModStateScope.Player:
                    if (boat != 0 || item != 0 || player == Guid.Empty || !noScene) return false;
                    key = ModStateKeyRef.Player(player); return true;
                case ModStateScope.Scene:
                    if (boat != 0 || item != 0 || player != Guid.Empty || noScene ||
                        !string.Equals(scene, ModIdHasher.SanitizeSceneKey(scene), StringComparison.Ordinal)) return false;
                    key = ModStateKeyRef.Scene(scene); return true;
                default: return false;
            }
        }

        public static bool IsAuthorityFor(string modGuid, byte scope, ushort boat, uint item, Guid player, string scene) =>
            CoopModApi.TryGetModHandle(modGuid, out var h) && h.Scopes.WorldStatus != ModWorldStatus.Inactive &&
            TryScopeKey(scope, boat, item, player, scene, out var key) && h.Scopes.IsAuthorityFor(key);

        public static bool SetWorldExecutorReady(string modGuid, bool ready)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out var h) || (ready && h.Scopes.WorldStatus == ModWorldStatus.Inactive)) return false;
            h.Scopes.SetWorldExecutorReady(ready);
            return true; // Local offer; only IsAuthorityFor is a grant.
        }

        public static IDisposable AcquireScene(string modGuid, string sceneKey, Vector3 localPosition)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out var h) || h.Scopes.WorldStatus == ModWorldStatus.Inactive ||
                !TryScopeKey((byte)ModStateScope.Scene, 0, 0, Guid.Empty, sceneKey, out _)) return null;
            return h.Scopes.AcquireScene(sceneKey, localPosition);
        }

        public static bool IsCrewmate(string modGuid, Guid player) =>
            CoopModApi.TryGetModHandle(modGuid, out var h) && h.Scopes.IsCrewmate(player);

        private static readonly object AuthoritySubSync = new object();
        private static readonly System.Collections.Generic.Dictionary<string, System.Collections.Generic.Dictionary<Delegate, Action<ModStateKeyRef, bool>>> AuthoritySubs =
            new System.Collections.Generic.Dictionary<string, System.Collections.Generic.Dictionary<Delegate, Action<ModStateKeyRef, bool>>>(StringComparer.OrdinalIgnoreCase);

        public static bool OnAuthorityChanged(string modGuid, Action<byte, ushort, uint, Guid, string, bool> changed)
        {
            if (changed == null || !CoopModApi.TryGetModHandle(modGuid, out var h)) return false;
            Action<ModStateKeyRef, bool> wrapper = null;
            lock (AuthoritySubSync)
            {
                if (!AuthoritySubs.TryGetValue(h.ModGuid, out var map))
                    AuthoritySubs[h.ModGuid] = map = new System.Collections.Generic.Dictionary<Delegate, Action<ModStateKeyRef, bool>>();
                if (map.ContainsKey(changed)) return true;
                wrapper = (key, granted) => changed((byte)key.Scope, key.BoatIndex, key.ItemId,
                    key.PlayerId, key.SceneKey, granted && h.Scopes.WorldStatus != ModWorldStatus.Inactive);
                map[changed] = wrapper;
            }
            h.Scopes.AuthorityChanged += wrapper;
            return true;
        }

        public static bool OffAuthorityChanged(string modGuid, Action<byte, ushort, uint, Guid, string, bool> changed)
        {
            if (changed == null || !CoopModApi.TryGetModHandle(modGuid, out var h)) return false;
            Action<ModStateKeyRef, bool> wrapper = null;
            lock (AuthoritySubSync)
            {
                if (!AuthoritySubs.TryGetValue(h.ModGuid, out var map) || !map.TryGetValue(changed, out wrapper))
                    return false;
                map.Remove(changed);
                if (map.Count == 0) AuthoritySubs.Remove(h.ModGuid);
            }
            h.Scopes.AuthorityChanged -= wrapper;
            return true;
        }

        public static bool BindState(string modGuid, byte scope, ushort keyId, RawCapture capture, RawApply apply,
            RawCanApply canApply, Action reset) => BindStateCore(modGuid, scope, keyId, capture, apply, canApply, reset, false);

        // Optional additive ABI-4 entry. Only this binding waits for the receiver's confirmed world clock.
        public static bool BindStateAfterWriteClock(string modGuid, byte scope, ushort keyId, RawCapture capture, RawApply apply,
            RawCanApply canApply, Action reset) => BindStateCore(modGuid, scope, keyId, capture, apply, canApply, reset, true);

        private static bool BindStateCore(string modGuid, byte scope, ushort keyId, RawCapture capture, RawApply apply,
            RawCanApply canApply, Action reset, bool waitForWriteClock)
        {
            if (scope > (byte)ModStateScope.Scene || !CoopModApi.TryGetModHandle(modGuid, out var h)) return false;
            if (capture == null && apply == null && canApply == null && reset == null)
            {
                h.State.Bind((ModStateScope)scope, keyId, null);
                return true;
            }
            if (capture == null || apply == null) return false;
            h.State.Bind((ModStateScope)scope, keyId, new ModStateBinding {
                WaitForWriteClock = waitForWriteClock,
                Capture = k => capture((byte)k.Scope, k.BoatIndex, k.ItemId, k.PlayerId, k.SceneKey),
                Apply = (k, bytes, hours) => apply((byte)k.Scope, k.BoatIndex, k.ItemId, k.PlayerId, k.SceneKey, bytes, hours),
                CanApply = canApply == null ? (Func<ModStateKeyRef, bool>)null :
                    k => canApply((byte)k.Scope, k.BoatIndex, k.ItemId, k.PlayerId, k.SceneKey),
                Reset = reset
            });
            return true;
        }

        // Optional per-registration item view. No clock/route, pending state or a superseded binding never exposes an old projection.
        public static Func<uint, bool> OpenClockOrderedItemView(string modGuid, ushort keyId)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out var h) || !(h is ModApiRuntime.ModHandle owner)) return null;
            return owner.StateBindings.OpenClockOrderedItemView(keyId, () => ModApiRuntime.IsInSession &&
                h.Scopes.WorldStatus != ModWorldStatus.Inactive && ModApiRuntime.TryGetSharedGameHours(out _));
        }

        // Optional additive ABI-4 view of a confirmed, ordered bound value. No mod callback,
        // mutation or authority inquiry is made by reading it.
        public static Func<ushort, uint, Guid, string, Tuple<byte[], bool>> OpenConfirmedBindingView(string modGuid, byte scope, ushort keyId)
        {
            if (scope > (byte)ModStateScope.Scene || !CoopModApi.TryGetModHandle(modGuid, out var h) ||
                !(h is ModApiRuntime.ModHandle owner)) return null;
            var read = owner.StateBindings.OpenConfirmedBindingView((ModStateScope)scope, keyId, ModApiRuntime.OpenSessionBindingClock());
            if (read == null) return null;
            return (boat, item, player, scene) => TryScopeKey(scope, boat, item, player, scene, out var key) ? read(key) : null;
        }

        public static bool MarkChanged(string modGuid, byte scope, ushort boat, uint item, Guid player, string scene, ushort keyId) =>
            CoopModApi.TryGetModHandle(modGuid, out var h) && h.Scopes.WorldStatus != ModWorldStatus.Inactive &&
            TryScopeKey(scope, boat, item, player, scene, out var key) && h.State.MarkChanged(key, keyId);
    }
}
