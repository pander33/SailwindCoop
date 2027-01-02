using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class ShipyardRefitPatches
    {
        private sealed class Order : IDisposable
        {
            internal Shipyard Editor;
            internal bool ReachedCommit, ReachedReset, Repair, Clean, Finished, PreviousConfirming;
            internal InteractionContext.Scope Scope;
            internal Order Previous;
            internal bool Fault, NativeReplacementPending;
            internal int QuotedCost;
            internal readonly List<int> CleanedSurfaces = new List<int>();
            public void Dispose()
            {
                if (Finished) return; Finished = true;
                try
                {
                    if (ReachedCommit)
                        ShipyardSync.Instance?.CommitLocal(Editor, Repair && (!Fault || ReachedReset), Clean, Fault, CleanedSurfaces,
                            QuotedCost,NativeReplacementPending);
                }
                finally { if (ShipyardSync.Instance != null) ShipyardSync.Instance.Confirming = PreviousConfirming; Scope.Dispose(); _order = Previous; }
            }
        }
        private struct OrderUpdateState
        {
            internal bool Active;
            internal SaveableBoatCustomization PreviousTarget;
        }
        private static Order _order;
        internal static bool RecordCleaning(int scene, int surface)
        {
            var order = _order;
            if (order == null || !order.ReachedCommit || !order.Clean || InteractionContext.Suppressed) return false;
            GameObject currentBoat = order.Editor != null ? order.Editor.GetCurrentBoat() : null;
            var owner = currentBoat != null ? currentBoat.GetComponent<SaveableObject>() : null;
            if (owner == null || owner.sceneIndex != scene) return false;
            order.CleanedSurfaces.Add(surface);
            return true;
        }
        private static bool _pierHooksReady;
        internal static bool AtomicConfirmHookReady { get; private set; }
        private static BoatMooringRopes _admittingRopes;
        internal static void Apply(Harmony harmony)
        {
            ShipyardExpansionRig.PreservePartTemplate();
            var hooks = new PatchHookCatalog();
            _pierHooksReady = hooks.Install(typeof(Shipyard), "MoveShip",
                new[] { typeof(Transform), typeof(Transform), typeof(bool), typeof(bool) },
                m => harmony.Patch(m, prefix: Hook(nameof(PreMove))));
            _pierHooksReady &= hooks.Install(typeof(BoatMooringRopes), "UnmoorAllRopes", Type.EmptyTypes,
                m => harmony.Patch(m, prefix: Hook(nameof(PreUnmoor))));
            hooks.Install(typeof(Shipyard), "AdmitShip", new[] { typeof(GameObject) },
                m => harmony.Patch(m, prefix: Hook(nameof(PreAdmit)), finalizer: Hook(nameof(EndAdmit))));
            hooks.Install(typeof(Shipyard), "CancelOrder", Type.EmptyTypes, m => harmony.Patch(m, prefix: Hook(nameof(PreCancel)), postfix: Hook(nameof(PostCancel)), finalizer: Hook(nameof(EndCancel))));
            _pierHooksReady &= hooks.Install(typeof(Shipyard), "DischargeShip", Type.EmptyTypes, m => harmony.Patch(m, postfix: Hook(nameof(PostExit))));
            AtomicConfirmHookReady = hooks.Install(typeof(Shipyard), "ConfirmOrder", Type.EmptyTypes, m => harmony.Patch(m,
                prefix: Hook(nameof(PreOrder), Priority.First), postfix: Hook(nameof(EndOrder), Priority.Last), finalizer: Hook(nameof(EndFault), Priority.Last)));
            hooks.Install(typeof(ShipyardSailInstaller), "InstallSails", Type.EmptyTypes, m => harmony.Patch(m, prefix: Hook(nameof(PreInstall))));
            hooks.Install(typeof(Shipyard), "ResetOrder", Type.EmptyTypes, m => harmony.Patch(m, prefix: Hook(nameof(PreResetOrder))));
            hooks.Install(typeof(Shipyard), "UpdateOrder", new[] { typeof(bool) }, m => harmony.Patch(m,
                prefix: Hook(nameof(PreUpdateOrder), Priority.First), finalizer: Hook(nameof(EndUpdateOrder), Priority.Last)));
            hooks.Install(typeof(SaveableBoatCustomization), "GetData", Type.EmptyTypes, m => harmony.Patch(m, prefix: Hook(nameof(PreData)),
                postfix: Hook(nameof(PostData), Priority.Last)));
            hooks.Install(typeof(Sail), "FixedUpdate", Type.EmptyTypes, m => harmony.Patch(m, prefix: Hook(nameof(PreSail)), postfix: Hook(nameof(PostSail))));
            PatchHealth.Report("Shipyard refit", hooks);
        }
        private static HarmonyMethod Hook(string name, int priority = Priority.Normal)
            => new HarmonyMethod(typeof(ShipyardRefitPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)) { priority = priority };
        private static void Report(Exception error) => ShipyardSync.Report("patch", error);
        private static bool PreAdmit(Shipyard __instance, GameObject ship, out bool __state)
        {
            bool admitted = false;
            bool allowed = false;
            PatchGuard.Run(() =>
            {
                if (!SessionGateway.IsRemoteDedicatedWorld)
                {
                    var coop = CoopBehaviour.Instance;
                    bool isConnected = SessionGateway.IsConnected();
                    if (!isConnected && !(coop != null && coop.IsDedicatedActive))
                    {
                        allowed = true;
                        return;
                    }
                    if (InteractionContext.Suppressed) return;
                    if (coop != null && coop.IsDedicatedActive)
                    {
                        if (!ShipyardSync.CanAdmitBoatNow(ship, out ushort embId, out string embReason))
                        {
                            DedicatedBoatAccess.ShowRefitNotice(true, embReason);
                            return;
                        }
                        if (!DedicatedBoatAccess.CanRefitBoatIndex(embId)) return;
                        if (ShipyardSync.Instance == null || !ShipyardSync.Instance.BeginPreview(__instance, ship, embId))
                        {
                            DedicatedBoatAccess.ShowRefitNotice(true, "Shipyard preview unavailable. Please try again later.");
                            return;
                        }
                        admitted = allowed = true;
                        return;
                    }
                    if (ship != null && !DedicatedBoatAccess.CanRefitBoat(ship.transform)) return;
                    if (ship != null && (ShipyardSync.Instance == null || !ShipyardSync.Instance.BeginPreview(__instance, ship, ShipyardSync.ResolveHull(ship.transform))))
                    {
                        DedicatedBoatAccess.ShowRefitNotice(true, "Wait for the world to finish syncing.");
                        return;
                    }
                    admitted = allowed = true;
                    return;
                }

                if (InteractionContext.Suppressed) return;
                if (!ShipyardSync.CanAdmitBoatNow(ship, out ushort id, out string reason))
                {
                    DedicatedBoatAccess.ShowRefitNotice(true, reason);
                    return;
                }
                if (!DedicatedBoatAccess.CanRefitBoatIndex(id)) return;
                var ropes = ship.GetComponent<BoatMooringRopes>();
                if (!_pierHooksReady || ropes == null || !ShipyardSync.Instance.BeginPreview(__instance, ship, id, true))
                {
                    DedicatedBoatAccess.ShowRefitNotice(true, "Shipyard preview unavailable. Please try again later.");
                    return;
                }
                _admittingRopes = ropes;
                admitted = allowed = true;
            }, Report);
            __state = admitted;
            return allowed;
        }

        private static void EndAdmit(Shipyard __instance, bool __state, Exception __exception)
        {
            if (!__state) return;
            _admittingRopes = null;
            PatchGuard.Run(() => {
                if (__exception != null || __instance.GetCurrentBoat() == null)
                    ShipyardSync.Instance?.EndPreview(__instance);
            }, Report);
        }

        // Only the synchronous call inside AdmitShip is suppressed. Recovery and manual unmooring still work.
        private static bool PreUnmoor(BoatMooringRopes __instance) => !ReferenceEquals(_admittingRopes, __instance);

        // StartCoroutine requires an enumerator even when both entry and release must leave the hull in place.
        // ShipyardUI.LateUpdate refreshes the mast buttons after the camera has bound to currentBoat.
        private static bool PreMove(Shipyard __instance, ref System.Collections.IEnumerator __result)
        {
            if (!ReferenceEquals(ShipyardSync.Instance?.PierEditor, __instance)) return true;
            __result = StayAtPier();
            return false;
        }
        private static System.Collections.IEnumerator StayAtPier() { yield break; }

        private static void PreCancel(Shipyard __instance, out Action __state)
        {
            Action complete = null;
            PatchGuard.Run(() => complete = ShipyardSync.Instance?.BeforeCancel(__instance), Report);
            __state = complete;
        }
        private static void PostCancel(Shipyard __instance, Action __state)
        {
            if (__state != null) PatchGuard.Run(__state, Report);
            PatchGuard.Run(() => ShipyardSync.Instance?.AfterCancel(__instance), Report);
        }
        private static void EndCancel(Shipyard __instance, Exception __exception)
        {
            if (__exception != null) PatchGuard.Run(() => ShipyardSync.Instance?.FailedNativeCancel(__instance), Report);
        }
        private static void PostExit(Shipyard __instance) => PatchGuard.Run(() => {
            if (__instance.GetCurrentBoat() == null) ShipyardSync.Instance?.EndPreview(__instance);
        }, Report);
        private static bool PreOrder(Shipyard __instance, out Order __state)
        {
            Order state = null;
            bool allowed = false;
            PatchGuard.Run(() => {
                var sync = ShipyardSync.Instance;
                GameObject currentBoat = __instance != null ? __instance.GetCurrentBoat() : null;
                if (SessionGateway.IsRemoteDedicatedWorld && (sync == null || !sync.CanConfirmPreview(__instance, currentBoat)))
                {
                    DedicatedBoatAccess.ShowRefitNotice(true, "Wait for boat control transfer to finish.");
                    return;
                }
                var dedicated = CoopBehaviour.Instance?.Dedicated;
                if (dedicated?.SupportsAtomicNativeShipyard == true)
                {
                    // Strict worlds never execute the native debit, including a suppressed caller.
                    if (!InteractionContext.Suppressed && sync != null && currentBoat != null &&
                        DedicatedBoatAccess.CanRefitBoat(currentBoat.transform))
                        sync.RequestAtomicShipyard(__instance, dedicated);
                    return;
                }
                if (sync == null || InteractionContext.Suppressed) { allowed = true; return; }
                if (currentBoat != null && !DedicatedBoatAccess.CanRefitBoat(currentBoat.transform)) return;
                // Legacy ConfirmOrder charges the player before CommitLocal sends a request.
                if (dedicated?.UsesNativeLampSockets == true)
                {
                    ushort boat = currentBoat == null ? BoatLocator.NoBoat : ShipyardSync.ResolveHull(currentBoat.transform);
                    if (boat == BoatLocator.NoBoat ||
                        dedicated.BlocksNativeFittingRefit(boat, Net.BoatGenerationBook.Session.Get(boat), localPayment: true))
                    {
                        DedicatedBoatAccess.ShowRefitNotice(true, "Remove wall fittings and hanging lamps, then wait for the boat to sync.");
                        return;
                    }
                }
                if (!sync.CanRecordOrder(__instance, currentBoat, out string reason, out bool nativeReplacementPending))
                {
                    DedicatedBoatAccess.ShowRefitNotice(true, reason);
                    return;
                }
                state = new Order { Editor = __instance, Repair = __instance.IncludeRepair(), Clean = __instance.IncludeHullCleaning(),
                    QuotedCost=__instance.GetCurrentOrderTotal(), NativeReplacementPending=nativeReplacementPending,
                    Previous = _order, PreviousConfirming = ShipyardSync.Instance.Confirming };
                state.Scope = InteractionContext.Begin(InteractionSource.LocalInput); _order = state; sync.Confirming = true;
                allowed = true;
            }, Report);
            __state = state;
            return allowed;
        }
        // Vanilla reaches this call only after its local payment; no affordability checks are repeated by the mod.
        private static void PreInstall() => PatchGuard.Run(() => { if (_order != null) _order.ReachedCommit = true; }, Report);
        // ConfirmOrder calls ResetOrder after writing both repaired damage values.
        private static void PreResetOrder(Shipyard __instance) => PatchGuard.Run(() =>
        {
            if (_order?.ReachedCommit == true && _order.Editor == __instance) _order.ReachedReset = true;
        }, Report);
        private static void EndOrder(Order __state) => PatchGuard.Run(() => __state?.Dispose(), Report);
        private static void EndFault(Order __state, Exception __exception) => PatchGuard.Run(() => {
            if (__state != null) { __state.Fault = __exception != null; __state.Dispose(); }
        }, Report);
        private static bool PreUpdateOrder(Shipyard __instance, out OrderUpdateState __state)
        {
            var state = default(OrderUpdateState);
            PatchGuard.Run(() =>
            {
                var sync = ShipyardSync.Instance;
                var boat = __instance != null ? __instance.GetCurrentBoat() : null;
                SaveableBoatCustomization custom = null;
                if (boat != null)
                {
                    custom = boat.GetComponent<SaveableBoatCustomization>();
                    if (custom == null) custom = boat.GetComponentInParent<SaveableBoatCustomization>();
                    if (custom == null) custom = boat.GetComponentInChildren<SaveableBoatCustomization>(true);
                }
                if (sync != null && custom != null && sync.BeginOrderUpdate(custom, out var previous))
                {
                    state.Active = true;
                    state.PreviousTarget = previous;
                }
            }, Report);
            __state = state;
            return true;
        }
        private static void EndUpdateOrder(OrderUpdateState __state)
        {
            if (!__state.Active) return;
            PatchGuard.Run(() => ShipyardSync.Instance?.EndOrderUpdate(__state.PreviousTarget), Report);
        }
        private static bool PreData(SaveableBoatCustomization __instance, ref SaveBoatCustomizationData __result)
        {
            SaveBoatCustomizationData data = null;
            bool vanilla = PatchGuard.Prefix(() => {
                if (ShipyardSync.Instance == null || !ShipyardSync.Instance.SavedPreview(__instance, out data)) return true;
                return false;
            }, Report);
            if (!vanilla) __result = data; return vanilla;
        }
        // Last postfix: runs after Shipyard Expansion's GetData postfix (HarmonyX runs postfixes even
        // when PreData skipped the original).
        private static void PostData(SaveableBoatCustomization __instance)
            => PatchGuard.Run(() => ShipyardSync.Instance?.AfterData(__instance), Report);
        // Physics-rate hook for every sail: no closure per call.
        private static bool PreSail(Sail __instance)
        {
            try { return !ShipyardSync.PauseSail(__instance); }
            catch (Exception error) { try { Report(error); } catch { } return true; }
        }
        // Sail.FixedUpdate sets isKinematic = false on its own body every physics step and pushes it
        // with the local wind. On a client that body is a ControlsSync node following the host's pose,
        // so the two fought each step and the yard shook. The game's calculation still runs (cloth,
        // sound and apparent wind read it); only a held body is made kinematic again.
        private static void PostSail(Sail __instance)
        {
            try
            {
                if (__instance == null) return;
                if (!Sync.SessionGateway.IsConnected()) return;
                var body = __instance.GetComponent<Rigidbody>();
                if (body != null && !body.isKinematic && ControlsSync.HoldsBody(body)) body.isKinematic = true;
            }
            catch (Exception error) { try { Report(error); } catch { } }
        }
    }
}
