using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// The game throws only held <c>ShipItem</c>s. Anchor Improvements (2.0.0,
    /// <c>com.nandbrew.anchorimprovements</c>) throws anchors too: from its <c>GoPointer.LateUpdate</c>
    /// postfix it calls <c>DropItem()</c> and adds the force one physics step later, like the game's
    /// <c>ThrowItemAfterDelay</c>. A client sends its drop at <c>DropItem</c> and hands the anchor to
    /// the host's physics at once, so that force never reached the host. Our <c>DropItem</c> postfix
    /// runs inside that mod's call, before it resets its throw power, so the velocity the force will
    /// give is worked out here, with the game's formula (as <c>ItemPatches.ComputeThrowVelocity</c>).
    /// Without that mod, or another version of it, the field is not found and nothing is added.
    /// </summary>
    internal static class AnchorThrow
    {
        private static bool _resolved;
        private static System.Reflection.FieldInfo _power;

        internal static UnityEngine.Vector3 Velocity(GoPointer pointer)
        {
            try
            {
                if (pointer == null) return UnityEngine.Vector3.zero;
                if (!_resolved)
                {
                    _resolved = true;
                    if (BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("com.nandbrew.anchorimprovements", out BepInEx.PluginInfo info) && info?.Instance != null)
                        _power = info.Instance.GetType().Assembly.GetType("AnchorRework.Patches+Thrower")?
                            .GetField("currentThrowPower", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    if (_power != null) Plugin.Logger.LogInfo("[AnchorSync] Anchor Improvements found: thrown anchors carry their throw to the host");
                }
                if (_power == null) return UnityEngine.Vector3.zero;
                float power = (float)_power.GetValue(null);
                if (power <= pointer.throwDelay) return UnityEngine.Vector3.zero;
                float f = UnityEngine.Mathf.Min(power - pointer.throwDelay, 1f);
                // AddForce(forward * throwForce * f * mass), ForceMode.Force: the mass cancels.
                return pointer.transform.forward * pointer.throwForce * f * UnityEngine.Time.fixedDeltaTime;
            }
            catch { return UnityEngine.Vector3.zero; }
        }
    }

    internal static class AnchorPatches
    {
        public static void Apply(Harmony harmony)
        {
            int patched = 0;
            PatchGuard.Run(() => { harmony.Patch(AccessTools.Method(typeof(GoPointer), "PickUpItem"),
                prefix: new HarmonyMethod(typeof(AnchorPatches), nameof(PrePickup)),
                postfix: new HarmonyMethod(typeof(AnchorPatches), nameof(PostPickup))); patched++; }, Report);
            PatchGuard.Run(() => { harmony.Patch(AccessTools.Method(typeof(GoPointer), "DropItem"),
                prefix: new HarmonyMethod(typeof(AnchorPatches), nameof(PreDrop)),
                postfix: new HarmonyMethod(typeof(AnchorPatches), nameof(PostDrop))); patched++; }, Report);
            PatchGuard.Run(() => { harmony.Patch(AccessTools.Method(typeof(Anchor), "ExtraFixedUpdate"),
                prefix: new HarmonyMethod(typeof(AnchorPatches), nameof(PrePhysics))); patched++; }, Report);
            PatchGuard.Run(() => { harmony.Patch(AccessTools.Method(typeof(Anchor), "Awake"),
                postfix: new HarmonyMethod(typeof(AnchorPatches), nameof(PostAwake))); patched++; }, Report);
            PatchGuard.Run(() => { harmony.Patch(AccessTools.Method(typeof(RopeControllerAnchor), "OnEnable"),
                prefix: new HarmonyMethod(typeof(AnchorPatches), nameof(PreRopeEnable))); patched++; }, Report);
            int expected = 5;
            PatchGuard.Run(() =>
            {
                MethodInfo reset = AccessTools.DeclaredMethod(typeof(Anchor), "ResetAnchor", Type.EmptyTypes);
                if (reset == null) return; // Normal before Sailwind 1.0.3.
                expected++;
                if (!reset.IsPrivate || reset.IsStatic || reset.IsGenericMethod || reset.ReturnType != typeof(void) ||
                    !HasNativeShipyardCaller(reset))
                    throw new InvalidOperationException("Unverified Anchor.ResetAnchor call site; not installing the shipyard guard.");
                harmony.Patch(reset, prefix: new HarmonyMethod(typeof(AnchorPatches), nameof(PreShipyardReset)));
                patched++;

                // The native diagnostic precedes the call. Skip both on an unrelated anchor,
                // but keep the private prefix as a last check and as the safe fallback if
                // another transpiler has changed the exact native log/reset branch.
                expected++;
                MethodInfo physics = AccessTools.DeclaredMethod(typeof(Anchor), "ExtraFixedUpdate", Type.EmptyTypes);
                harmony.Patch(physics, transpiler: new HarmonyMethod(typeof(AnchorPatches), nameof(GuardShipyardResetBranch)));
                patched++;
            }, Report);
            PatchHealth.Report("Anchor", patched, expected, patched + "/" + expected);
        }

        private static IEnumerable<CodeInstruction> GuardShipyardResetBranch(IEnumerable<CodeInstruction> instructions)
            => AnchorShipyardBranch.AddGate(instructions,
                AccessTools.DeclaredField(typeof(GameState), nameof(GameState.currentShipyard)),
                AccessTools.DeclaredMethod(typeof(Debug), nameof(Debug.Log), new[] { typeof(object) }),
                AccessTools.DeclaredMethod(typeof(Anchor), "ResetAnchor", Type.EmptyTypes),
                AccessTools.DeclaredMethod(typeof(AnchorPatches), nameof(PreShipyardReset)));

        // Target only the private shipyard reset, not RopeControllerAnchor.ResetAnchor
        // (also used for load and handover). Reject an unexpected new direct caller.
        private static bool HasNativeShipyardCaller(MethodInfo reset)
        {
            MethodInfo expectedCaller = AccessTools.DeclaredMethod(typeof(Anchor), "ExtraFixedUpdate", Type.EmptyTypes);
            int calls = 0;
            foreach (MethodInfo method in typeof(Anchor).GetMethods(BindingFlags.Instance | BindingFlags.Static |
                         BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (method.GetMethodBody() == null) continue;
                foreach (CodeInstruction instruction in PatchProcessor.GetOriginalInstructions(method))
                {
                    if (!Equals(instruction.operand, reset)) continue;
                    if ((instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt) ||
                        !Equals(method, expectedCaller) || ++calls != 1)
                        return false;
                }
            }
            return calls == 1;
        }

        private static bool _reportedUnresolvedShipyardReset;

        private static bool PreShipyardReset(Anchor __instance)
        {
            var yard = GameState.currentShipyard;
            var coop = CoopBehaviour.Instance;
            bool coOpWorld = coop != null && (coop.IsMultiplayerConnected || coop.IsDedicatedWorldContext ||
                coop.PendingJoinLeavesHostCopy);
            if (yard == null || !coOpWorld)
                return AnchorShipyardPolicy.Decide(coOpWorld, yard != null, false, null, false, false) ==
                    AnchorShipyardResetDecision.RunNative;

            try
            {
                var joint = __instance != null ? __instance.GetComponent<ConfigurableJoint>() : null;
                var anchorBody = joint != null ? joint.connectedBody : null;
                GameObject edited = yard.GetCurrentBoat();
                var editedBody = edited != null ? edited.GetComponent<Rigidbody>() : null;
                bool pierPreview = ReferenceEquals(ShipyardSync.Instance?.PierEditor, yard);
                bool? sameBody = anchorBody == null || editedBody == null ? (bool?)null : anchorBody == editedBody;
                bool simulatesBoat = false;
                bool heldOrAttached = false;
                if (sameBody == true && !pierPreview)
                {
                    ushort boat = ShipyardSync.ResolveHull(editedBody.transform);
                    if (boat == BoatLocator.NoBoat)
                        sameBody = null;
                    else
                    {
                        simulatesBoat = SessionGateway.IsGameplayConnected() &&
                            !coop.ClientAwaitingWorldSync && SessionGateway.SimulatesBoat(boat);
                        heldOrAttached = __instance.held != null || AnchorSync.Instance?.IsCarried(__instance) == true ||
                            HooksHangMoreCompat.IsAttached(__instance);
                    }
                }
                var decision = AnchorShipyardPolicy.Decide(coOpWorld, true, pierPreview, sameBody, simulatesBoat, heldOrAttached);
                if (decision == AnchorShipyardResetDecision.UnresolvedHull)
                    ReportUnresolvedShipyardReset("the anchor or edited hull could not be resolved");
                return decision == AnchorShipyardResetDecision.RunNative;
            }
            catch (Exception e)
            {
                ReportUnresolvedShipyardReset(e.Message);
                return false;
            }
        }

        private static void ReportUnresolvedShipyardReset(string reason)
        {
            if (_reportedUnresolvedShipyardReset) return;
            _reportedUnresolvedShipyardReset = true;
            try { Plugin.Logger?.LogWarning("[AnchorPatches] Kept the shared anchor in place: " + reason + "."); }
            catch { }
        }

        private static void Report(Exception error) => Plugin.Logger.LogWarning("[AnchorPatches] " + error.Message);
        private static bool PrePickup(PickupableItem item)
            => SailwindCoop.Runtime.PatchGuard.Prefix(() =>
            {
                if (item is Anchor anchor && !InteractionContext.Suppressed)
                    return DedicatedBoatAccess.CanUseAnchor(anchor) && (AnchorSync.Instance?.CanPickUp(anchor) ?? true);
                return true;
            }, Report);
        private static void PostPickup(PickupableItem item)
            => PatchGuard.Run(() => { if (item is Anchor anchor) AnchorSync.Instance?.NotifyPickup(anchor); }, Report);
        private static void PreDrop(GoPointer __instance, ref Anchor __state)
        {
            Anchor captured = null;
            PatchGuard.Run(() => captured = __instance.GetHeldItem() as Anchor, Report);
            __state = captured;
        }
        private static void PostDrop(GoPointer __instance, Anchor __state)
            => PatchGuard.Run(() => { if (__state != null) AnchorSync.Instance?.NotifyDrop(__state, AnchorThrow.Velocity(__instance)); }, Report);
        // Every physics step: a plain try/catch, not PatchGuard (no closure).
        private static bool PrePhysics(Anchor __instance)
        {
            try { return !(AnchorSync.Instance?.SuppressPhysics(__instance, observeNativeStep: true) ?? false); }
            catch (Exception e) { PatchGuard.Fail(Report, e); return true; }
        }
        private static void PostAwake(Anchor __instance)
        {
            try { AnchorSync.PinHawseConnectedAnchor(__instance, null); }
            catch (Exception e) { PatchGuard.Fail(Report, e); }
        }
        // Runs before RopeControllerAnchor.OnEnable() calls joint.gameObject.SetActive(true),
        // preventing Unity from recomputing connectedAnchor if autoConfigureConnectedAnchor was still true.
        private static void PreRopeEnable(RopeControllerAnchor __instance)
        {
            try
            {
                ConfigurableJoint joint = __instance != null ? __instance.joint : null;
                if (joint != null)
                    AnchorSync.PinHawseConnectedAnchor(joint.GetComponent<Anchor>(), joint);
            }
            catch (Exception e) { PatchGuard.Fail(Report, e); }
        }
    }
}
