using System;
using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Lets HelmVR's hand input use the existing item and rotary-control channels.</summary>
    internal static class HelmVRCompat
    {
        internal const string Guid = ModCapabilityMap.HelmVrGuid;
        private static IDictionary _rotaryGrabs;
        private static PropertyInfo _rigInstance, _vrActive, _interactor;
        private static FieldInfo _left, _right, _pointer;
        private static Func<object> _rigInstanceGetter;
        private static Func<object, bool> _vrActiveGetter;
        private static Func<object, object> _interactorGetter;
        private static Func<object, GoPointer> _leftPointerGetter;
        private static Func<object, GoPointer> _rightPointerGetter;
        private static readonly GPButtonSteeringWheel[] _trackedWheels = new GPButtonSteeringWheel[4];
        private static readonly float[] _trackedWheelInputs = new float[4];
        private static int _trackedWheelCount;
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
            BuildFastAccessors(rig, interactor, hand);
            _ready = true;
        }

        private static void BuildFastAccessors(Type rigType, Type interactorType, Type handType)
        {
            try
            {
                _rigInstanceGetter = Expression.Lambda<Func<object>>(
                    Expression.Convert(Expression.Property(null, _rigInstance), typeof(object))).Compile();

                ParameterExpression rigParam = Expression.Parameter(typeof(object), "rig");
                UnaryExpression typedRig = Expression.Convert(rigParam, rigType);
                _vrActiveGetter = Expression.Lambda<Func<object, bool>>(
                    Expression.Property(typedRig, _vrActive), rigParam).Compile();
                _interactorGetter = Expression.Lambda<Func<object, object>>(
                    Expression.Convert(Expression.Property(typedRig, _interactor), typeof(object)), rigParam).Compile();

                ParameterExpression interParam = Expression.Parameter(typeof(object), "inter");
                UnaryExpression typedInter = Expression.Convert(interParam, interactorType);
                MemberExpression leftSlot = Expression.Field(typedInter, _left);
                MemberExpression rightSlot = Expression.Field(typedInter, _right);
                _leftPointerGetter = Expression.Lambda<Func<object, GoPointer>>(
                    Expression.Condition(
                        Expression.Equal(Expression.Convert(leftSlot, typeof(object)), Expression.Constant(null)),
                        Expression.Constant(null, typeof(GoPointer)),
                        Expression.Field(Expression.Convert(leftSlot, handType), _pointer)),
                    interParam).Compile();
                _rightPointerGetter = Expression.Lambda<Func<object, GoPointer>>(
                    Expression.Condition(
                        Expression.Equal(Expression.Convert(rightSlot, typeof(object)), Expression.Constant(null)),
                        Expression.Constant(null, typeof(GoPointer)),
                        Expression.Field(Expression.Convert(rightSlot, handType), _pointer)),
                    interParam).Compile();
            }
            catch
            {
                _rigInstanceGetter = null;
                _vrActiveGetter = null;
                _interactorGetter = null;
                _leftPointerGetter = null;
                _rightPointerGetter = null;
            }
        }

        private static HarmonyMethod Callback(string name, int priority = Priority.Normal) =>
            new HarmonyMethod(typeof(HelmVRCompat), name) { priority = priority };

        internal static bool IsGrabbed(GoPointerButton button) => _ready && button != null && _rotaryGrabs.Contains(button);

        internal static bool IsVrActive
        {
            get
            {
                if (!_ready) return false;
                try
                {
                    object rig = _rigInstanceGetter != null ? _rigInstanceGetter() : _rigInstance.GetValue(null, null);
                    if (!(rig is UnityEngine.Object instance) || instance == null) return false;
                    return _vrActiveGetter != null ? _vrActiveGetter(rig) : (_vrActive.GetValue(rig, null) is true);
                }
                catch (Exception e)
                {
                    Report(e);
                    return false;
                }
            }
        }

        internal static GoPointerButton FirstGrabbedControl()
        {
            if (!_ready || _rotaryGrabs == null || _rotaryGrabs.Count == 0) return null;
            try
            {
                IDictionaryEnumerator enumerator = _rotaryGrabs.GetEnumerator();
                try
                {
                    while (enumerator.MoveNext())
                    {
                        if (enumerator.Key is GoPointerButton button && button != null)
                            return button;
                    }
                }
                finally
                {
                    (enumerator as IDisposable)?.Dispose();
                }
            }
            catch (Exception e)
            {
                Report(e);
            }
            return null;
        }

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

        internal static GoPointer InteractingPointer(Func<GoPointer, bool> hasActiveButton)
        {
            try
            {
                if (!TryGetHands(out var left, out var right)) return null;
                if (right != null && right.GetHeldItem() != null) return right;
                if (left != null && left.GetHeldItem() != null) return left;
                if (hasActiveButton != null)
                {
                    if (right != null && hasActiveButton(right)) return right;
                    if (left != null && hasActiveButton(left)) return left;
                }
                return null;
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
            object rig = _rigInstanceGetter != null ? _rigInstanceGetter() : _rigInstance.GetValue(null, null);
            if (!(rig is UnityEngine.Object instance) || instance == null) return false;
            bool vrOn = _vrActiveGetter != null ? _vrActiveGetter(rig) : (_vrActive.GetValue(rig, null) is true);
            if (!vrOn) return false;
            object interactor = _interactorGetter != null ? _interactorGetter(rig) : _interactor.GetValue(rig, null);
            if (interactor == null) return false;
            if (_leftPointerGetter != null && _rightPointerGetter != null)
            {
                left = _leftPointerGetter(interactor);
                right = _rightPointerGetter(interactor);
            }
            else
            {
                object leftHand = _left.GetValue(interactor), rightHand = _right.GetValue(interactor);
                if (leftHand != null) left = _pointer.GetValue(leftHand) as GoPointer;
                if (rightHand != null) right = _pointer.GetValue(rightHand) as GoPointer;
            }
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
                    SyncGrabbedWheels();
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
            try
            {
                SyncGrabbedWheels();
                __state.Dispose();
            }
            catch (Exception e) { Report(e); }
        }

        private static void SyncGrabbedWheels()
        {
            if (!_ready || _rotaryGrabs == null || InteractionContext.Suppressed)
            {
                ClearTrackedWheels();
                return;
            }
            if (_rotaryGrabs.Count == 0)
            {
                if (_trackedWheelCount > 0) ClearTrackedWheels();
                return;
            }

            var controls = ControlsSync.Instance;
            int prevCount = _trackedWheelCount;
            int nextCount = 0;

            IDictionaryEnumerator enumerator = _rotaryGrabs.GetEnumerator();
            try
            {
                while (enumerator.MoveNext() && nextCount < _trackedWheels.Length)
                {
                    if (!(enumerator.Key is GPButtonSteeringWheel wheel) || wheel == null)
                        continue;

                    float curInput = wheel.currentInput;
                    bool foundPrev = false;
                    float prevInput = curInput;
                    for (int i = 0; i < prevCount; i++)
                    {
                        if (_trackedWheels[i] == wheel)
                        {
                            foundPrev = true;
                            prevInput = _trackedWheelInputs[i];
                            break;
                        }
                    }

                    if (!foundPrev || Mathf.Abs(curInput - prevInput) > 0.0001f)
                        controls?.NotifyWheelInput(wheel);

                    _trackedWheels[nextCount] = wheel;
                    _trackedWheelInputs[nextCount] = curInput;
                    nextCount++;
                }
            }
            finally
            {
                (enumerator as IDisposable)?.Dispose();
            }

            for (int i = nextCount; i < _trackedWheels.Length; i++)
                _trackedWheels[i] = null;
            _trackedWheelCount = nextCount;
        }

        private static void ClearTrackedWheels()
        {
            for (int i = 0; i < _trackedWheelCount; i++)
                _trackedWheels[i] = null;
            _trackedWheelCount = 0;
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
