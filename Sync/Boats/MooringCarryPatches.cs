using System;
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class MooringCarryPatches
    {
        private static MethodInfo _returnRope;
        private static FieldInfo _justUnmoored;
        private static FieldInfo _maxLength;
        private static readonly ConditionalWeakTable<PickupableBoatMooringRope, NativeMooringThrowFence> NativeThrows =
            new ConditionalWeakTable<PickupableBoatMooringRope, NativeMooringThrowFence>();

        // Stock 1.0.3 and 1.0.7 independently verified: ThrowRopeTo starts the
        // exact two-argument iterator, whose tail directly commits MoorTo.
        // Leave unqualified assemblies on their existing interaction path.
        private static readonly Guid DirectThrow103 = new Guid("4faf6eb3-f8f7-4713-af9c-79463d20a494");
        private static readonly Guid DirectThrow107 = new Guid("49688f5d-3fcb-4006-adf8-11d16422a6c2");

        internal static bool IsVerifiedDirectThrowModule(Guid module) =>
            module == DirectThrow103 || module == DirectThrow107;

        internal static bool UsesVerifiedNativeThrow { get; } =
            IsVerifiedDirectThrowModule(typeof(PickupableBoatMooringRope).Module.ModuleVersionId);
        private static bool _nativeThrowBound, _nativeDropBound, _nativeSequenceBound;
        internal static bool NativeMoorToBound { private get; set; }
        private static bool NativeThrowReady => _nativeThrowBound && _nativeDropBound && _nativeSequenceBound && NativeMoorToBound;
        private static bool GuardNativeThrow => UsesVerifiedNativeThrow && SessionGateway.IsDedicatedPlaying;

        // A missing single hook disables the affected throw: another intercepted entry can
        // still refuse it. Only a raw verified path with neither entry nor factory is unsafe.
        private static bool NeedsNativeThrowBlock(bool qualified, bool dropBound, bool throwBound, bool sequenceBound)
            => qualified && !sequenceBound && (!dropBound || !throwBound);

        internal static void Apply(Harmony harmony)
        {
            try { Install(harmony); }
            finally
            {
                if (NeedsNativeThrowBlock(UsesVerifiedNativeThrow, _nativeDropBound, _nativeThrowBound, _nativeSequenceBound))
                    PatchHealth.Block("Mooring: native rope throw cannot be guarded. Check the mooring hooks in BepInEx/LogOutput.log");
            }
        }

        private static void Install(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            hooks.Install(typeof(GoPointer), "PickUpItem", new[] { typeof(PickupableItem) }, m => harmony.Patch(m,
                prefix: Callback(nameof(PrePickup)), postfix: Callback(nameof(PostPickup))));
            hooks.Install(typeof(GoPointer), "DropItem", Type.EmptyTypes, m => harmony.Patch(m, prefix: Callback(nameof(PreDrop)), postfix: Callback(nameof(PostDrop))));
            _nativeThrowBound = hooks.Install(typeof(PickupableBoatMooringRope), "ThrowRopeTo", new[] { typeof(GPButtonDockMooring) }, m => harmony.Patch(m,
                prefix: Callback(nameof(PreThrow)), postfix: Callback(nameof(PostThrow)), finalizer: Callback(nameof(FinishThrow))));
            hooks.Install(typeof(GPButtonDockMooring), "OnItemClick", new[] { typeof(PickupableItem) }, m => harmony.Patch(m, prefix: Callback(nameof(PreDockItemClick))));
            hooks.Install(typeof(MooringRopeLengthAdjuster), "OnAltActivate", new[] { typeof(GoPointer) }, m => harmony.Patch(m, prefix: Callback(nameof(PreAdjusterAltActivate))));
            hooks.Install(typeof(MooringRopeLengthAdjuster), "OnScroll", new[] { typeof(float) }, m => harmony.Patch(m, prefix: Callback(nameof(PreAdjusterAltActivate))));
            hooks.Install(typeof(PickupableBoatMooringRope), "OnTriggerEnter", new[] { typeof(UnityEngine.Collider) }, m => harmony.Patch(m, prefix: Callback(nameof(PreTrigger))));
            // Auto-moor on drop arrived with the 0.41 hull-color component.
            if (typeof(PickupableBoatMooringRope).Assembly.GetType("BoatCustomColors") != null)
            {
                _returnRope = AccessTools.Method(typeof(PickupableBoatMooringRope), "ThrowRopeSequenceLocal", new[] { typeof(Vector3) });
                _justUnmoored = AccessTools.Field(typeof(PickupableBoatMooringRope), "justUnmoored");
                _maxLength = AccessTools.Field(typeof(PickupableBoatMooringRope), "maxLength");
                _nativeDropBound = hooks.Install(typeof(PickupableBoatMooringRope), "OnDrop", Type.EmptyTypes, m =>
                {
                    if (_returnRope == null) throw new MissingMethodException("PickupableBoatMooringRope.ThrowRopeSequenceLocal");
                    harmony.Patch(m, prefix: Callback(nameof(PreRopeDrop)));
                });
            }
            if (UsesVerifiedNativeThrow)
                _nativeSequenceBound = hooks.Install(typeof(PickupableBoatMooringRope), "ThrowRopeSequence",
                    new[] { typeof(Vector3), typeof(GPButtonDockMooring) },
                    m => harmony.Patch(m, postfix: Callback(nameof(PostNativeThrowSequence))));
            PatchHealth.Report("Mooring carry", hooks);
        }
        private static HarmonyMethod Callback(string name) => new HarmonyMethod(typeof(MooringCarryPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
        private static void Report(Exception error) { try { Plugin.Logger?.LogWarning("[MooringCarryPatches] " + error); } catch { } }
        private static bool IsCarry(PickupableItem item) => item is PickupableBoatMooringRope || item is MooringRopeLengthAdjuster;
        private static bool PrePickup(PickupableItem item)
            => PatchGuard.Prefix(() =>
            {
                if ((item is PickupableBoatMooringRope || item is MooringRopeLengthAdjuster) && !InteractionContext.Suppressed)
                    return DedicatedBoatAccess.CanUsePickup(item);
                return true;
            }, Report);
        private static bool PreDockItemClick(GPButtonDockMooring __instance, PickupableItem __0)
            => PatchGuard.Prefix(() =>
            {
                if (!InteractionContext.Suppressed)
                    return (!(__0 is PickupableBoatMooringRope rope) || CanStartNativeThrow(__instance, rope)) &&
                        DedicatedBoatAccess.CanUseDockMooring(__instance, __0);
                return true;
            }, Report);
        private static bool PreAdjusterAltActivate(MooringRopeLengthAdjuster __instance)
            => PatchGuard.Prefix(() =>
            {
                if (!InteractionContext.Suppressed && __instance != null)
                    return DedicatedBoatAccess.CanUsePickup(__instance);
                return true;
            }, Report);
        private static void PostPickup(PickupableItem item)
            => PatchGuard.Run(() => { if (IsCarry(item) && item.held != null) MooringSync.Instance?.NotifyCarry(item, true); }, Report);
        private static void PreDrop(GoPointer __instance, out PickupableItem __state)
        {
            PickupableItem captured = null;
            PatchGuard.Run(() => { var item = __instance.GetHeldItem(); if (IsCarry(item)) captured = item; }, Report);
            __state = captured;
        }
        private static void PostDrop(PickupableItem __state)
            => PatchGuard.Run(() => { if (__state != null && __state.held == null) MooringSync.Instance?.NotifyCarry(__state, false); }, Report);
        // MouseButtonPointer calls OnItemClick / OnDrop before GoPointer clears the hand,
        // outside GoPointer's ordinary input scope. Recognize only that exact tracked endpoint.
        private static InteractionContext.Scope BeginHeldThrowInput(PickupableBoatMooringRope rope)
        {
            if (InteractionContext.Suppressed || InteractionContext.HasInput) return default;
            bool qualified = GuardNativeThrow;
            bool exactHand = qualified && rope != null && rope.held != null && rope.held.GetHeldItem() == rope;
            return BeginKnownHandInput(qualified, exactHand, exactHand && IsTrackedNativeRope(rope));
        }

        private static bool IsTrackedNativeRope(PickupableBoatMooringRope rope)
        {
            if (rope == null) return false;
            bool mapped = false;
            MooringSync.Instance?.CaptureNativeThrowScope(rope, out _, out mapped);
            return mapped || BelongsToKnownVessel(rope);
        }

        private static bool CanStartNativeThrow(GPButtonDockMooring dock, PickupableBoatMooringRope rope)
        {
            // An unregistered vanilla endpoint does not participate in co-op authority.
            return !GuardNativeThrow || NativeThrowReady && DockAvailable(dock, rope) || !IsTrackedNativeRope(rope);
        }

        private static InteractionContext.Scope BeginKnownHandInput(bool qualified, bool exactHand, bool tracked)
            => qualified && exactHand && tracked && !InteractionContext.HasInput && !InteractionContext.Suppressed
                ? InteractionContext.Begin(InteractionSource.LocalInput) : default;

        private static bool PreThrow(PickupableBoatMooringRope __instance, GPButtonDockMooring __0, out InteractionContext.Scope __state)
        {
            __state = default;
            try
            {
                __state = BeginHeldThrowInput(__instance);
                return InteractionContext.Suppressed || (CanStartNativeThrow(__0, __instance) &&
                    DedicatedBoatAccess.CanUseDockMooring(__0, __instance));
            }
            catch (Exception ex) { Report(ex); return !GuardNativeThrow; }
        }

        // Keep the scope through PostThrow so a follower sends its deferred Moor before Drop.
        private static Exception FinishThrow(Exception __exception, InteractionContext.Scope __state)
        {
            __state.Dispose();
            return __exception;
        }
        private static void PostThrow(PickupableBoatMooringRope __instance, GPButtonDockMooring mooring, bool __runOriginal)
            => PatchGuard.Run(() =>
            {
                if (!__runOriginal) return;
                MooringPatches.MarkDrop(__instance);
                MooringSync.Instance?.NotifyThrow(__instance, mooring);
            }, Report);
        private static void PostNativeThrowSequence(PickupableBoatMooringRope __instance, GPButtonDockMooring __1,
            ref IEnumerator __result)
        {
            if (__result == null || __instance == null || __1 == null || !SessionGateway.IsDedicatedPlaying ||
                InteractionContext.Suppressed) return;
            try
            {
                using var input = BeginHeldThrowInput(__instance);
                if (!InteractionContext.HasInput) return;
                var sync = MooringSync.Instance;
                bool remote = false, mapped = false;
                var scope = sync?.CaptureNativeThrowScope(__instance, out remote, out mapped);
                // An unresolved tracked boat is not permission to fall back to
                // a native write. Untracked/solo ropes keep the game's path.
                if (scope == null && !mapped && !BelongsToKnownVessel(__instance)) return;
                // If an entry hook was not installed, the stock OnDrop may still reach
                // this factory. Never execute its native tail with incomplete fencing.
                if (!NativeThrowReady) scope = null;
                NativeMooringThrowFence fence = null;
                bool IsLatest() => NativeThrows.TryGetValue(__instance, out var latest) && ReferenceEquals(latest, fence);
                fence = new NativeMooringThrowFence(__result, __instance, __1, () => IsLatest() && scope?.Invoke() == true,
                    () => __instance != null && !__instance.IsMoored() && DockAvailable(__1, __instance) &&
                        DedicatedBoatAccess.CanUseDockMooring(__1, __instance, notify: false),
                    () => RestoreCancelledNativeThrow(__instance, IsLatest()), remote,
                    commitAllowed: () => __instance.held == null && MooringSync.Instance?.HasAnotherRopeHolder(__instance) != true);
                NativeThrows.Remove(__instance);
                NativeThrows.Add(__instance, fence);
                __result = fence;
            }
            catch (Exception ex)
            {
                Report(ex);
                // An unresolved guard for a local Dedicated throw must not run the original coroutine.
                __result = new NativeMooringThrowFence(__result, __instance, __1, () => false, () => false, null, false);
            }
        }

        internal static bool DockAvailable(GPButtonDockMooring dock, PickupableBoatMooringRope rope)
        {
            if (dock == null || rope == null || dock.spring == null) return false;
            var spring = dock.spring;
            var body = spring.connectedBody;
            return NativeMooringCarryAuthority.DockAvailable(true, body != null,
                MooringSync.GetMooredSpring(rope) == spring, body != null && rope.GetBoatRigidbody() == body);
        }

        private static void RestoreCancelledNativeThrow(PickupableBoatMooringRope rope, bool latest)
        {
            if (!latest || rope == null) return;
            MooringPatches.ForgetPickup(rope);
            bool authoritativeHolder = MooringSync.Instance?.HasAnotherRopeHolder(rope) == true;
            if (!NativeMooringCarryAuthority.CanRestoreVisual(latest, rope.held != null, rope.IsMoored(), authoritativeHolder))
                return;
            ResetUnheldNativeRopeVisual(rope);
        }

        internal static void ResetUnheldNativeRopeVisual(PickupableBoatMooringRope rope)
        {
            if (rope == null || rope.held != null || rope.IsMoored()) return;
            ItemComponents.Set(rope, "throwing", false);
            var collider = rope.GetComponent<Collider>();
            if (collider != null) collider.enabled = true;
            var originalParent = ItemComponents.Read<Transform>(rope, "initialParent");
            if (originalParent != null && rope.transform.parent == originalParent)
                rope.ResetRopePos(); // exact rope in its own native frame, no delayed return coroutine
        }

        private static bool BelongsToKnownVessel(PickupableBoatMooringRope rope)
        {
            var body = rope.GetBoatRigidbody();
            for (var hull = body != null ? body.transform : null; hull != null; hull = hull.parent)
            {
                ushort boat = BoatLocator.IndexOf(hull);
                if (boat != 0 && boat != BoatLocator.NoBoat &&
                    (SessionGateway.IsDedicatedKnownVessel(boat) || SessionGateway.IsDedicatedBubbleBoat(boat))) return true;
            }
            return false;
        }

        // The simulator's native coroutine has no follower PendingThrow entry.
        internal static void RetireNativeThrowTo(PickupableBoatMooringRope rope, Transform target)
        {
            if (NativeThrows.TryGetValue(rope, out var fence) &&
                fence.TargetDock is GPButtonDockMooring dock && dock != null && dock.transform.IsChildOf(target))
                RetireNativeThrow(rope, fence);
        }

        internal static void RetireNativeThrow(PickupableBoatMooringRope rope, NativeMooringThrowFence fence, bool rollback = true)
        {
            if (ReferenceEquals(rope, null) || !NativeThrows.TryGetValue(rope, out var current) ||
                !ReferenceEquals(current, fence)) return;
            if (rollback)
            {
                fence.Cancel(); // stop a suspended native iterator before it can move the endpoint
                RestoreCancelledNativeThrow(rope, latest: true); // also if its visual reached the post before scope changed
            }
            NativeThrows.Remove(rope);
            MooringPatches.ForgetPickup(rope);
        }

        internal static NativeMooringThrowFence GetNativeThrowFence(PickupableBoatMooringRope rope, GPButtonDockMooring dock)
            => SessionGateway.IsDedicatedPlaying && NativeThrows.TryGetValue(rope, out var fence) && fence.IsFor(dock)
                ? fence : null;

        private static bool PreRopeDrop(PickupableBoatMooringRope __instance)
        {
            try
            {
                using var input = BeginHeldThrowInput(__instance);
                bool remote = InteractionContext.Suppressed;
                bool guest = MooringSync.Instance?.SuppressCarryTrigger(__instance) == true;
                bool dedicatedInput = SessionGateway.IsDedicatedPlaying && InteractionContext.HasInput;
                if ((!remote && !guest && !dedicatedInput) || __instance.IsMoored() ||
                    ItemComponents.Read<bool>(__instance, "throwing")) return true;

                // The game also drops a held end from Update when its length limit is exceeded.
                if (!remote && !InteractionContext.HasInput &&
                    (__instance.held == null || __instance.held.GetHeldItem() != __instance)) return true;
                var initialPosition = ItemComponents.Read<Vector3>(__instance, "initialPos");
                GPButtonDockMooring dock = null;
                bool resetEnd = false;
                if (!remote && (!GuardNativeThrow || NativeThrowReady))
                    dock = FindDropBollard(__instance, initialPosition, out resetEnd);
                if (dock == null)
                {
                    // A replicated drop cannot pick a bollard on the receiver. The separate
                    // Moor request carries the guest's target and waits if it has not loaded.
                    ReturnRope(__instance, initialPosition, resetEnd);
                }
                else
                {
                    __instance.transform.localRotation = ItemComponents.Read<Quaternion>(__instance, "initialRot");
                    // ThrowRopeTo starts the game's animation and relays its selected target.
                    using (InteractionContext.Begin(InteractionSource.LocalInput))
                        __instance.ThrowRopeTo(dock);
                }
                return false;
            }
            catch (Exception ex) { Report(ex); return !GuardNativeThrow; }
        }
        private static GPButtonDockMooring FindDropBollard(PickupableBoatMooringRope rope, Vector3 initialPosition,
            out bool resetEnd)
        {
            resetEnd = false;
            var parent = ItemComponents.Read<Transform>(rope, "initialParent");
            if (parent == null) return null;
            var position = rope.transform.position;
            var fromAttachment = position - parent.TransformPoint(initialPosition);
            if (_maxLength?.GetValue(null) is float maxLength && fromAttachment.sqrMagnitude >= maxLength)
            {
                // The native return animates the transform. A dynamic end can fight it,
                // and neither pickup nor reset restores isKinematic. Seat this end once
                // in its native frame without borrowing physics from the next holder.
                resetEnd = NandFixesCompat.MaxTensionFix && fromAttachment.sqrMagnitude > maxLength &&
                    _justUnmoored?.GetValue(rope) is true && rope.transform.parent == parent &&
                    rope.GetComponent<Rigidbody>() is Rigidbody end && end != null &&
                    end != rope.GetBoatRigidbody() && !end.isKinematic;
                return null;
            }
            float nearest = _justUnmoored?.GetValue(rope) is true
                ? 1f : fromAttachment.magnitude;
            GPButtonDockMooring dock = null;
            // 0.41.1 limits a freshly untied end to posts strictly within 1 m.
            foreach (var collider in Physics.OverlapSphere(position, 10f))
            {
                var candidate = collider.GetComponent<GPButtonDockMooring>();
                if (candidate == null || (GuardNativeThrow && !DockAvailable(candidate, rope)) ||
                    !DedicatedBoatAccess.CanUseDockMooring(candidate, rope, notify: false)) continue;
                float distance = Vector3.Distance(position, collider.transform.position);
                if (distance >= nearest) continue;
                nearest = distance;
                dock = candidate;
            }
            return dock;
        }
        private static bool PreTrigger(PickupableBoatMooringRope __instance, Collider __0)
            => PatchGuard.Prefix(() =>
            {
                if (MooringSync.Instance?.SuppressDockTrigger(__instance) == true) return false;
                if (!SessionGateway.IsDedicatedPlaying || InteractionContext.Suppressed ||
                    !MooringPatches.HasDropIntent(__instance) || __0 == null || __instance.IsMoored() || __instance.held != null)
                    return true;
                var dock = __0.GetComponent<GPButtonDockMooring>();
                if (dock == null || ((!GuardNativeThrow || DockAvailable(dock, __instance)) &&
                    DedicatedBoatAccess.CanUseDockMooring(dock, __instance, notify: false))) return true;
                ReturnRope(__instance, ItemComponents.Read<Vector3>(__instance, "initialPos"));
                return false;
            }, Report);

        private static void ReturnRope(PickupableBoatMooringRope rope, Vector3 initialPosition, bool resetEnd = false)
        {
            MooringPatches.ForgetPickup(rope);
            if (rope == null || !rope.gameObject.activeInHierarchy) return;
            rope.transform.localRotation = ItemComponents.Read<Quaternion>(rope, "initialRot");
            if (!resetEnd && _returnRope != null)
                rope.StartCoroutine((IEnumerator)_returnRope.Invoke(rope, new object[] { initialPosition }));
            else
                rope.ResetRopePos();
        }

        internal static void ReturnRope(PickupableBoatMooringRope rope)
            => ReturnRope(rope, ItemComponents.Read<Vector3>(rope, "initialPos"));
    }
}
