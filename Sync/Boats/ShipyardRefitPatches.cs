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
            internal bool Fault;
            internal readonly List<int> CleanedSurfaces = new List<int>();
            public void Dispose()
            {
                if (Finished) return; Finished = true;
                try
                {
                    if (ReachedCommit)
                        ShipyardSync.Instance?.CommitLocal(Editor, Repair && (!Fault || ReachedReset), Clean, Fault, CleanedSurfaces);
                }
                finally { if (ShipyardSync.Instance != null) ShipyardSync.Instance.Confirming = PreviousConfirming; Scope.Dispose(); _order = Previous; }
            }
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
        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            hooks.Install(typeof(Shipyard), "AdmitShip", new[] { typeof(GameObject) }, m => harmony.Patch(m, prefix: Hook(nameof(PreAdmit))));
            hooks.Install(typeof(Shipyard), "CancelOrder", Type.EmptyTypes, m => harmony.Patch(m, prefix: Hook(nameof(PreCancel)), postfix: Hook(nameof(PostCancel))));
            hooks.Install(typeof(Shipyard), "DischargeShip", Type.EmptyTypes, m => harmony.Patch(m, postfix: Hook(nameof(PostExit))));
            hooks.Install(typeof(Shipyard), "ConfirmOrder", Type.EmptyTypes, m => harmony.Patch(m,
                prefix: Hook(nameof(PreOrder), Priority.First), postfix: Hook(nameof(EndOrder), Priority.Last), finalizer: Hook(nameof(EndFault), Priority.Last)));
            hooks.Install(typeof(ShipyardSailInstaller), "InstallSails", Type.EmptyTypes, m => harmony.Patch(m, prefix: Hook(nameof(PreInstall))));
            hooks.Install(typeof(Shipyard), "ResetOrder", Type.EmptyTypes, m => harmony.Patch(m, prefix: Hook(nameof(PreResetOrder))));
            hooks.Install(typeof(SaveableBoatCustomization), "GetData", Type.EmptyTypes, m => harmony.Patch(m, prefix: Hook(nameof(PreData)),
                postfix: Hook(nameof(PostData), Priority.Last)));
            hooks.Install(typeof(Sail), "FixedUpdate", Type.EmptyTypes, m => harmony.Patch(m, prefix: Hook(nameof(PreSail)), postfix: Hook(nameof(PostSail))));
            PatchHealth.Report("Shipyard refit", hooks);
        }
        private static HarmonyMethod Hook(string name, int priority = Priority.Normal)
            => new HarmonyMethod(typeof(ShipyardRefitPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)) { priority = priority };
        private static void Report(Exception error) => ShipyardSync.Report("patch", error);
        private static bool PreAdmit(Shipyard __instance, GameObject ship)
        {
            bool allowed = true;
            PatchGuard.Run(() =>
            {
                if (!InteractionContext.Suppressed && ship != null && !DedicatedBoatAccess.CanUseBoat(ship.transform))
                {
                    allowed = false;
                    return;
                }
                ShipyardSync.Instance?.BeginPreview(__instance, ship);
            }, Report);
            return allowed;
        }
        private static void PreCancel(Shipyard __instance) => PatchGuard.Run(() => ShipyardSync.Instance?.BeforeCancel(__instance), Report);
        private static void PostCancel(Shipyard __instance) => PatchGuard.Run(() => ShipyardSync.Instance?.AfterCancel(__instance), Report);
        private static void PostExit(Shipyard __instance) => PatchGuard.Run(() => {
            if (__instance.GetCurrentBoat() == null) ShipyardSync.Instance?.EndPreview(__instance);
        }, Report);
        private static void PreOrder(Shipyard __instance, out Order __state)
        {
            Order state = null;
            PatchGuard.Run(() => {
                if (ShipyardSync.Instance == null || InteractionContext.Suppressed) return;
                state = new Order { Editor = __instance, Repair = __instance.IncludeRepair(), Clean = __instance.IncludeHullCleaning(),
                    Previous = _order, PreviousConfirming = ShipyardSync.Instance.Confirming };
                state.Scope = InteractionContext.Begin(InteractionSource.LocalInput); _order = state; ShipyardSync.Instance.Confirming = true;
            }, Report); __state = state;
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
                var net = Runtime.CoopBehaviour.Instance?.Net;
                if (!Sync.SessionGateway.IsConnected(net)) return;
                var body = __instance.GetComponent<Rigidbody>();
                if (body != null && !body.isKinematic && ControlsSync.HoldsBody(body)) body.isKinematic = true;
            }
            catch (Exception error) { try { Report(error); } catch { } }
        }
    }
}
