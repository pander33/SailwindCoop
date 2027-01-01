using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class InputScopePatches
    {
        private static readonly AccessTools.FieldRef<GoPointer, GoPointerButton> ClickedButtonRef = InitFieldRef<GoPointer, GoPointerButton>("clickedButton");
        private static readonly AccessTools.FieldRef<GoPointer, GoPointerButton> StickyClickedButtonRef = InitFieldRef<GoPointer, GoPointerButton>("stickyClickedButton");
        private static readonly AccessTools.FieldRef<GoPointerButton, GoPointer> StickyClickedByRef = InitFieldRef<GoPointerButton, GoPointer>("stickyClickedBy");
        private static readonly AccessTools.FieldRef<GPButtonSteeringWheel, TouchRotateHandle> WheelRotHandleRef = InitFieldRef<GPButtonSteeringWheel, TouchRotateHandle>("rotHandle");
        private static readonly AccessTools.FieldRef<Rudder, float> RudderAngleOffsetRef = InitFieldRef<Rudder, float>("angleOffset");

        private static AccessTools.FieldRef<T, TField> InitFieldRef<T, TField>(string name)
        {
            try { return AccessTools.FieldRefAccess<T, TField>(name); }
            catch { return null; }
        }

        private static readonly FieldInfo ClickedButton = AccessTools.Field(typeof(GoPointer), "clickedButton");
        private static readonly FieldInfo StickyClickedButton = AccessTools.Field(typeof(GoPointer), "stickyClickedButton");

        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            bool scope = hooks.Install(typeof(GoPointer), "LateUpdate", Type.EmptyTypes, m => harmony.Patch(m,
                prefix: Callback(nameof(PreInput)), finalizer: Callback(nameof(FinishInput))));
            // Every forwarded interaction requires this scope; without it a session would look alive and sync nothing.
            if (!scope) PatchHealth.Block("Input origin (GoPointer.LateUpdate hook is absent)");
            hooks.Install(typeof(GPButtonRopeWinch), "DeltaToLength", Type.EmptyTypes, m => harmony.Patch(m,
                prefix: Callback(nameof(PreLength)), postfix: Callback(nameof(PostLength))));
            foreach (string method in new[] { "Lock", "Unlock" })
                hooks.Install(typeof(GPButtonSteeringWheel), method, Type.EmptyTypes, m => harmony.Patch(m,
                    prefix: Callback(nameof(PreLock)), postfix: Callback(nameof(PostLock))));
            hooks.Install(typeof(GPButtonSteeringWheel), "ExtraLateUpdate", Type.EmptyTypes, m => harmony.Patch(m,
                prefix: new HarmonyMethod(typeof(InputScopePatches), nameof(PreWheelInput)) { before = new[] { HelmVRCompat.Guid } },
                postfix: Callback(nameof(PostWheelInput))));
            hooks.Install(typeof(GPButtonSteeringWheel), "ApplyRudderRotationFromWheel", new[] { typeof(float) }, m => harmony.Patch(m,
                prefix: Callback(nameof(PreTouchWheel)), postfix: Callback(nameof(PostTouchWheel))));
            PatchHealth.Report("Input origin", hooks);
            Plugin.Logger.LogInfo("[InputScopePatches] role=initializing " + hooks.Detail);
        }
        private static HarmonyMethod Callback(string name)
            => new HarmonyMethod(typeof(InputScopePatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
        private static void Report(Exception error)
        {
            try { Plugin.Logger?.LogWarning("[InputScopePatches] " + error); } catch { }
        }
        // GoPointer.LateUpdate and the wheel's ExtraLateUpdate run every frame: plain try/catch here,
        // not PatchGuard, whose closure and delegates were garbage on every call. Report never throws.
        private static bool PreInput(GoPointer __instance, out InteractionContext.Scope __state)
        {
            __state = default(InteractionContext.Scope);
            try { __state = InteractionContext.Begin(InteractionSource.LocalInput); }
            catch (Exception e) { Report(e); }
            if (AdminObservationController.BlocksGameplayInput) return false;
            // A release edge could otherwise be lost during the hold. StartMenu uses its own
            // MouseButtonPointer and remains clickable.
            if (CoopBehaviour.Instance?.HostPause?.Frozen == true)
            {
                try { ReleaseClick(__instance); }
                catch (Exception e) { Report(e); }
                return false;
            }
            try
            {
                var clicked = ClickedButtonRef != null ? ClickedButtonRef(__instance) : ClickedButton?.GetValue(__instance) as GoPointerButton;
                var sticky = StickyClickedButtonRef != null ? StickyClickedButtonRef(__instance) : StickyClickedButton?.GetValue(__instance) as GoPointerButton;
                if (IsBoatLockedButton(clicked))
                {
                    ReleaseClick(__instance);
                    return false;
                }
                if (IsBoatLockedButton(sticky))
                {
                    ReleaseClick(__instance);
                    return false;
                }
            }
            catch (Exception e) { Report(e); }
            bool consumed = false;
            try { consumed = CoopBehaviour.Instance?.Dice?.Input.Handle(__instance) == true; }
            catch (Exception e) { Report(e); }
            // A knocked-over player lets go of what it holds here, in the input scope, and points at nothing.
            if (!consumed)
                try { consumed = CoopBehaviour.Instance?.Knockdown?.HandlePointer(__instance) == true; }
                catch (Exception e) { Report(e); }
            if (!consumed)
                try { consumed = CoopBehaviour.Instance?.ItemCatch?.HandlePointer(__instance) == true; }
                catch (Exception e) { Report(e); }
            return !consumed;
        }
        private static void FinishInput(ref InteractionContext.Scope __state)
        {
            try { __state.Dispose(); }
            catch (Exception e) { Report(e); }
        }

        private static bool IsBoatLockedButton(GoPointerButton btn)
        {
            if (btn == null || InteractionContext.Suppressed) return false;
            if (btn is DockPushCol)
                return !DedicatedBoatAccess.CanUseBoat(GameState.currentBoat);
            if (DedicatedBoatAccess.IsBoatDoor(btn))
                return !DedicatedBoatAccess.CanUseBoat(btn, allowUnowned: true);
            if (btn is GPButtonRopeWinch ||
                btn is GPButtonSteeringWheel ||
                btn is BilgePump ||
                btn is GPButtonBoatPushCol ||
                btn is GPButtonSailPusher ||
                btn is MooringRopeLengthAdjuster)
            {
                return !DedicatedBoatAccess.CanUseBoat(btn);
            }
            return false;
        }

        internal static bool CanObserveWithoutReleasingHands()
        {
            // Fail closed on missing native fields; entering observation must never drop an item
            // or cancel an ongoing wheel/rope click. Scan only once at explicit entry.
            if (ClickedButton == null || StickyClickedButton == null) return false;
            try
            {
                foreach (var pointer in UnityEngine.Object.FindObjectsOfType<GoPointer>())
                {
                    if (pointer == null) continue;
                    if (pointer.GetHeldItem() != null ||
                        (ClickedButtonRef != null ? ClickedButtonRef(pointer) : ClickedButton.GetValue(pointer) as GoPointerButton) != null ||
                        (StickyClickedButtonRef != null ? StickyClickedButtonRef(pointer) : StickyClickedButton.GetValue(pointer) as GoPointerButton) != null) return false;
                }
                return true;
            }
            catch (Exception e) { Report(e); return false; }
        }

        internal static void ReleaseClick(GoPointer pointer)
        {
            if (pointer == null) return;
            var clicked = ClickedButtonRef != null ? ClickedButtonRef(pointer) : ClickedButton?.GetValue(pointer) as GoPointerButton;
            if (clicked != null)
            {
                try
                {
                    clicked.OnUnactivate();
                    clicked.OnUnactivate(pointer);
                    clicked.Unclick();
                }
                catch (Exception e) { Report(e); }
                finally
                {
                    if (ClickedButtonRef != null) ClickedButtonRef(pointer) = null;
                    else ClickedButton?.SetValue(pointer, null);
                }
            }
            var sticky = StickyClickedButtonRef != null ? StickyClickedButtonRef(pointer) : StickyClickedButton?.GetValue(pointer) as GoPointerButton;
            if (sticky != null)
            {
                try
                {
                    sticky.UnStickyClick();
                    var coop = CoopBehaviour.Instance;
                    bool frozen = coop?.HostPause?.Frozen == true;
                    if (frozen || coop?.Knockdown?.Down == true || coop?.Sit?.Sitting == true)
                    {
                        if (frozen) coop.HostPause.RestoreControlWhenReady();
                        Refs.SetPlayerControl(false);
                    }
                }
                catch (Exception e) { Report(e); }
                finally
                {
                    if (StickyClickedButtonRef != null) StickyClickedButtonRef(pointer) = null;
                    else StickyClickedButton?.SetValue(pointer, null);
                }
            }
        }

        private struct LengthState { internal bool Captured; internal float Before; }
        private static bool PreLength(GPButtonRopeWinch __instance, out LengthState __state)
        {
            __state = default(LengthState);
            try
            {
                if (__instance != null && !InteractionContext.Suppressed && !DedicatedBoatAccess.CanUseBoat(__instance))
                    return false;
                if (__instance != null && __instance.rope != null)
                {
                    __state.Before = __instance.rope.currentLength;
                    __state.Captured = true;
                }
            }
            catch (Exception e) { Report(e); }
            return true;
        }
        private static void PostLength(GPButtonRopeWinch __instance, LengthState __state)
        {
            try
            {
                if (!__state.Captured || __instance == null || __instance.rope == null ||
                    __instance.rope.currentLength.Equals(__state.Before) || InteractionContext.Suppressed) return;
                // DeltaToLength is invoked only by the grabbed-winch input branch, after quick-release.
                using (InteractionContext.Begin(InteractionSource.ActiveHold))
                    ControlsSync.Instance?.NotifyLocalWinchChanged(__instance);
            }
            catch (Exception e) { Report(e); }
        }
        private struct WheelState { internal bool Captured, Locked, Held; internal float Input; internal Quaternion PreLocalRotation; }
        private sealed class WheelPresentation
        {
            internal Quaternion RestRotation;
            internal bool HasRest;
            internal float Angle;
            internal float ReturnStartAngle;
            internal Quaternion LocalRotation;
            internal float ReturnStarted = -1f;
            internal bool Returning;
            internal Rudder CachedRudder;
            internal bool RudderChecked;
        }
        private const float WheelReturnSeconds = 0.28f;
        private static readonly ConditionalWeakTable<GPButtonSteeringWheel, WheelPresentation> WheelViews =
            new ConditionalWeakTable<GPButtonSteeringWheel, WheelPresentation>();
        internal static void EnsureWheelRestRotation(GPButtonSteeringWheel wheel)
        {
            if (wheel == null) return;
            if (!WheelViews.TryGetValue(wheel, out var view))
            {
                view = new WheelPresentation();
                WheelViews.Add(wheel, view);
            }
            if (!view.HasRest)
            {
                view.RestRotation = wheel.transform.localRotation * Quaternion.AngleAxis(-wheel.currentInput, Vector3.right);
                view.HasRest = true;
            }
        }
        private static bool PreLock(GPButtonSteeringWheel __instance, out WheelState __state)
        {
            var state = new WheelState();
            if (__instance != null && !InteractionContext.Suppressed && !DedicatedBoatAccess.CanUseBoat(__instance))
            {
                __state = state;
                return false;
            }
            PatchGuard.Run(() => { if (__instance != null && !InteractionContext.Suppressed)
                { state.Locked = ControlsSync.Locked(__instance); state.Captured = true; } }, Report);
            __state = state;
            return true;
        }
        private static void PostLock(GPButtonSteeringWheel __instance, WheelState __state)
            => PatchGuard.Run(() => { if (__state.Captured && __instance != null && !InteractionContext.Suppressed &&
                __state.Locked != ControlsSync.Locked(__instance)) ControlsSync.Instance?.NotifyWheelLock(__instance); }, Report);
        private static bool PreWheelInput(GPButtonSteeringWheel __instance, out WheelState __state)
        {
            __state = default(WheelState);
            try
            {
                var coop = CoopBehaviour.Instance;
                if (coop?.HostPause?.Frozen == true ||
                    (coop?.Knockdown?.Down == true && __instance != null && ControlsSync.WheelHeld(__instance)))
                    return false;
                if (__instance != null && !InteractionContext.Suppressed && ControlsSync.WheelHeld(__instance) &&
                    !DedicatedBoatAccess.CanUseBoat(__instance, notify: false))
                    return false;
                if (__instance != null && !InteractionContext.Suppressed)
                {
                    __state.Input = __instance.currentInput;
                    __state.Held = ControlsSync.WheelHeld(__instance);
                    __state.PreLocalRotation = __instance.transform.localRotation;
                    __state.Captured = true;
                }
            }
            catch (Exception e) { Report(e); }
            return true;
        }
        private static void PostWheelInput(GPButtonSteeringWheel __instance, WheelState __state)
        {
            try
            {
                if (__state.Captured && __state.Held && __instance != null &&
                    !__state.Input.Equals(__instance.currentInput) && !InteractionContext.Suppressed)
                    ControlsSync.Instance?.NotifyWheelInput(__instance);
                if (__instance != null && !InteractionContext.Suppressed)
                {
                    if (!ControlsSync.HasLocalWheelControl(__instance) &&
                        ControlsSync.Instance != null &&
                        ControlsSync.Instance.TryGetActiveRemoteWheelInput(__instance, out float remoteTarget))
                    {
                        using (InteractionContext.Begin(InteractionSource.RemoteApply))
                            ControlsSync.ApplyWheelDirect(__instance, remoteTarget, ControlsSync.Locked(__instance));
                    }
                    PresentWheel(
                        __instance,
                        __state.Captured ? __state.PreLocalRotation : __instance.transform.localRotation,
                        __state.Captured ? __state.Input : __instance.currentInput);
                }
            }
            catch (Exception e) { Report(e); }
        }
        private static void PresentWheel(GPButtonSteeringWheel wheel, Quaternion preLocalRot, float preInput)
        {
            var controls = ControlsSync.Instance;
            if (controls == null || !controls.IsRemotelySimulatedWheel(wheel))
            {
                if (WheelViews.TryGetValue(wheel, out var resetView))
                {
                    resetView.Returning = false;
                    resetView.ReturnStarted = -1f;
                    resetView.RudderChecked = false;
                    resetView.CachedRudder = null;
                }
                return;
            }

            if (!WheelViews.TryGetValue(wheel, out var view))
            {
                view = new WheelPresentation();
                WheelViews.Add(wheel, view);
            }
            if (!view.HasRest)
            {
                view.RestRotation = preLocalRot * Quaternion.AngleAxis(-preInput, Vector3.right);
                view.HasRest = true;
            }

            var rotHandle = WheelRotHandleRef != null ? WheelRotHandleRef(wheel) : ItemComponents.Read<TouchRotateHandle>(wheel, "rotHandle");
            if (ControlsSync.Grabbed(rotHandle))
            {
                view.Angle = wheel.currentInput;
                view.Returning = true;
                view.ReturnStarted = -1f;
                return;
            }

            // Desktop input already updates the commanded angle this frame. Only the
            // visible wheel follows it locally. The host still simulates the rudder.
            bool steering = (StickyClickedByRef != null ? StickyClickedByRef(wheel) : ItemComponents.Read<GoPointer>(wheel, "stickyClickedBy")) != null ||
                (Settings.steeringWithMouse && wheel.IsCliked()) ||
                HelmVRCompat.IsGrabbed(wheel);
            if (steering)
            {
                view.Angle = wheel.currentInput;
                view.LocalRotation = view.RestRotation * Quaternion.AngleAxis(view.Angle, Vector3.right);
                view.Returning = true;
                view.ReturnStarted = -1f;
                wheel.transform.localRotation = view.LocalRotation;
                return;
            }

            float rudderWheelAngle = ComputeRudderDrivenWheelAngle(wheel, view);
            if (view.Returning)
            {
                float now = Time.unscaledTime;
                if (view.ReturnStarted < 0f)
                {
                    view.ReturnStarted = now;
                    view.ReturnStartAngle = view.Angle;
                }
                float progress = (now - view.ReturnStarted) / WheelReturnSeconds;
                if (progress >= 1f)
                {
                    view.Returning = false;
                    view.ReturnStarted = -1f;
                    view.Angle = rudderWheelAngle;
                }
                else
                {
                    view.Angle = Mathf.Lerp(view.ReturnStartAngle, rudderWheelAngle, Mathf.SmoothStep(0f, 1f, progress));
                }
            }
            else
            {
                view.Angle = rudderWheelAngle;
            }

            view.LocalRotation = view.RestRotation * Quaternion.AngleAxis(view.Angle, Vector3.right);
            wheel.transform.localRotation = view.LocalRotation;
        }
        private static float ComputeRudderDrivenWheelAngle(GPButtonSteeringWheel wheel, WheelPresentation view)
        {
            if (wheel.attachedRudder == null)
                return wheel.currentInput;

            float rudderY = wheel.attachedRudder.transform.localRotation.eulerAngles.y;
            if (rudderY > 180f) rudderY -= 360f;
            if (rudderY < -180f) rudderY += 360f;

            if (!view.RudderChecked)
            {
                view.RudderChecked = true;
                view.CachedRudder = wheel.attachedRudder.GetComponent<Rudder>();
            }
            if (view.CachedRudder != null)
            {
                float offset = RudderAngleOffsetRef != null
                    ? RudderAngleOffsetRef(view.CachedRudder)
                    : view.CachedRudder.currentAngle - rudderY;
                float netRudder = Mathf.DeltaAngle(0f, rudderY + offset);
                return netRudder * wheel.gearRatio;
            }
            return rudderY * wheel.gearRatio;
        }
        private static bool PreTouchWheel(GPButtonSteeringWheel __instance)
            => PatchGuard.Prefix(() => InteractionContext.Suppressed || DedicatedBoatAccess.CanUseBoat(__instance), Report);

        private static void PostTouchWheel(GPButtonSteeringWheel __instance, float rotation)
        {
            try
            {
                if (__instance == null || InteractionContext.Suppressed || !ControlsSync.WheelHeld(__instance)) return;
                if (!DedicatedBoatAccess.CanUseBoat(__instance, notify: false)) return;
                float input = rotation * __instance.gearRatio;
                if (__instance.currentInput.Equals(input)) return;
                // Touch/VR writes the rudder transform directly and otherwise leaves currentInput stale.
                __instance.currentInput = input;
                ControlsSync.Instance?.NotifyWheelInput(__instance);
            }
            catch (Exception e) { Report(e); }
        }
    }
}
