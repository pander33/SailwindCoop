using System;
using System.Collections;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    /// <summary>Lets HelmVR's hand input use the existing item and rotary-control channels.</summary>
    internal static class HelmVRCompat
    {
        internal const string Guid = "com.skeptic043.sailwind.helmvr";
        private static IDictionary _rotaryGrabs;
        private static PropertyInfo _rigInstance, _vrActive, _interactor;
        private static FieldInfo _left, _right, _pointer;
        private static bool _ready;

        internal static void Install(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info.Instance == null) return;
            var assembly = info.Instance.GetType().Assembly;
            var rig = assembly.GetType("HelmVR.VrRigController", throwOnError: true);
            var interactor = assembly.GetType("HelmVR.VrHandInteractor", throwOnError: true);
            var hand = assembly.GetType("HelmVR.VrHandSlot", throwOnError: true);
            var rotary = assembly.GetType("HelmVR.VrRotaryController", throwOnError: true);
            _rigInstance = AccessTools.DeclaredProperty(rig, "Instance");
            _vrActive = AccessTools.DeclaredProperty(rig, "IsVrActive");
            _interactor = AccessTools.DeclaredProperty(rig, "HandInteractor");
            _left = AccessTools.DeclaredField(interactor, "Left");
            _right = AccessTools.DeclaredField(interactor, "Right");
            _pointer = AccessTools.DeclaredField(hand, "Pointer");
            _rotaryGrabs = AccessTools.DeclaredField(rotary, "ActiveByControl")?.GetValue(null) as IDictionary;
            var update = AccessTools.DeclaredMethod(interactor, "Update", Type.EmptyTypes);
            if (_rigInstance == null || _vrActive?.PropertyType != typeof(bool) || _interactor == null ||
                _left == null || _right == null || _pointer?.FieldType != typeof(GoPointer) ||
                _rotaryGrabs == null || update == null)
                throw new MissingMemberException("HelmVR 0.11.0 hand and control members");

            var pointerArgs = new[] { typeof(GoPointer) };
            harmony.Patch(update, prefix: Callback(nameof(BeginHandInput)), finalizer: Callback(nameof(EndHandInput)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GoPointer), nameof(GoPointer.PickUpItem), new[] { typeof(PickupableItem) }),
                prefix: Callback(nameof(AllowPickup), Priority.First));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(CrateInventoryButton), nameof(CrateInventoryButton.OnActivate), pointerArgs),
                prefix: Callback(nameof(AllowCrateWithdrawal), Priority.First));
            var cargoWithdraw = AccessTools.Method(typeof(CargoCarrier), "WithdrawItem", new[] { typeof(GoPointer), typeof(int) });
            if (cargoWithdraw != null)
                harmony.Patch(cargoWithdraw, prefix: Callback(nameof(AllowCrateWithdrawal), Priority.First));
            var beltActivate = AccessTools.Method(typeof(GPButtonInventorySlot), "OnActivate", pointerArgs);
            if (beltActivate != null)
                harmony.Patch(beltActivate, prefix: Callback(nameof(AllowCrateWithdrawal), Priority.First));
            _ready = true;
        }

        private static HarmonyMethod Callback(string name, int priority = Priority.Normal) =>
            new HarmonyMethod(typeof(HelmVRCompat), name) { priority = priority };

        internal static bool IsGrabbed(GoPointerButton button) => _ready && button != null && _rotaryGrabs.Contains(button);

        internal static GoPointer HoldingPointer()
        {
            try
            {
                if (!TryGetHands(out var left, out var right)) return null;
                if (right != null && right.GetHeldItem() != null) return right;
                return left != null && left.GetHeldItem() != null ? left : null;
            }
            catch (Exception e)
            {
                Report(e);
                return null;
            }
        }

        internal static bool TryGetHands(out GoPointer left, out GoPointer right)
        {
            left = right = null;
            if (!_ready) return false;
            object rig = _rigInstance.GetValue(null, null);
            if (!(rig is UnityEngine.Object instance) || instance == null || !(_vrActive.GetValue(rig, null) is true)) return false;
            object interactor = _interactor.GetValue(rig, null);
            if (interactor == null) return false;
            object leftHand = _left.GetValue(interactor), rightHand = _right.GetValue(interactor);
            if (leftHand != null) left = _pointer.GetValue(leftHand) as GoPointer;
            if (rightHand != null) right = _pointer.GetValue(rightHand) as GoPointer;
            return true;
        }

        private static bool BeginHandInput(out InteractionContext.Scope __state)
        {
            __state = default;
            var coop = CoopBehaviour.Instance;
            if (!_ready || coop?.PlayingCoop != true) return true;
            try
            {
                __state = InteractionContext.Begin(InteractionSource.LocalInput);
                if (coop.WorldGameplayPaused)
                {
                    if (TryGetHands(out var left, out var right))
                    {
                        if (left != null) InputScopePatches.ReleaseClick(left);
                        if (right != null) InputScopePatches.ReleaseClick(right);
                    }
                    return false;
                }
                if (coop.Knockdown?.Down != true)
                {
                    if (coop.ItemCatch != null && TryGetHands(out var catchL, out var catchR))
                    {
                        if ((catchR != null && coop.ItemCatch.HandlePointer(catchR)) ||
                            (catchL != null && coop.ItemCatch.HandlePointer(catchL)))
                            return false;
                    }
                    return true;
                }
                if (TryGetHands(out var lHand, out var rHand))
                {
                    if (lHand != null) coop.Knockdown.HandlePointer(lHand);
                    if (rHand != null) coop.Knockdown.HandlePointer(rHand);
                }
                return false;
            }
            catch (Exception e) { Report(e); return true; }
        }

        private static void EndHandInput(ref InteractionContext.Scope __state)
        {
            try { __state.Dispose(); }
            catch (Exception e) { Report(e); }
        }

        private static bool AllowPickup(GoPointer __instance, PickupableItem __0) =>
            AllowNewHeldItem(__instance, __0);

        // CrateInventoryButton withdraws before it calls PickUpItem. Guard the withdrawal
        // itself so refusing a second item cannot move it out of its crate.
        private static bool AllowCrateWithdrawal(GoPointer __0)
        {
            try { return __0 == null || __0.GetHeldItem() != null || AllowNewHeldItem(__0, null); }
            catch (Exception e) { Report(e); return true; }
        }

        private static bool AllowNewHeldItem(GoPointer pointer, PickupableItem item)
        {
            if (!_ready || CoopBehaviour.Instance?.PlayingCoop != true || InteractionContext.Suppressed || pointer == null)
                return true;
            try
            {
                if (!TryGetHands(out var left, out var right)) return true;
                if (pointer == left) return right == null || right.GetHeldItem() == null;
                if (pointer == right) return left == null || left.GetHeldItem() == null;
                var held = left != null ? left.GetHeldItem() : null;
                if (held == null && right != null) held = right.GetHeldItem();
                return held == null || held == item;
            }
            catch (Exception e) { Report(e); return true; }
        }

        private static void Report(Exception error)
        {
            try { Plugin.Logger?.LogWarning("[HelmVR] " + error.Message); } catch { }
        }
    }
}
