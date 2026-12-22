using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    /// <summary>Relays deliveries from Mission Rework's staging area to the shared mission journal.</summary>
    internal static class MissionReworkCompat
    {
        internal const string Guid = "com.nandbrew.missionrework";
        internal static bool Ready { get => _adapterReady && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _adapterReady = value; }
        private static bool _adapterReady;
        private static Dictionary<int, List<Good>> _staged;
        private static FieldInfo _currentOffice;
        private static FieldInfo _detailsUi;
        private static CoopNet Net => CoopBehaviour.Instance?.Net;
        internal static bool HostUsesStaging => CoopNet.IsP2PHost(Net) ? Ready :
            SessionGateway.HasRemoteModFeature(ModFeatures.MissionRework);

        internal static void Install(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info.Instance == null) return;
            var patches = info.Instance.GetType().Assembly.GetType("MissionRework.MissionPatches", true);
            _staged = AccessTools.DeclaredField(patches, "portLists")?.GetValue(null) as Dictionary<int, List<Good>>;
            _currentOffice = AccessTools.DeclaredField(typeof(MissionListUI), "currentPortDude");
            _detailsUi = AccessTools.Field(typeof(MissionDetailsUI), "UI");
            var click = AccessTools.DeclaredMethod(typeof(MissionDetailsUI), "ClickButton", Type.EmptyTypes);
            if (_staged == null || _currentOffice == null || click == null)
                throw new MissingMemberException("Mission Rework's staging area or mission button changed.");

            var prefix = new HarmonyMethod(typeof(MissionReworkCompat), nameof(BeforeClick)) { priority = Priority.First };
            var finalizer = new HarmonyMethod(typeof(MissionReworkCompat), nameof(AfterClick));
            harmony.Patch(click, prefix: prefix, finalizer: finalizer);
            var goodDeliver = AccessTools.Method(typeof(Good), "Deliver", Type.EmptyTypes);
            if (goodDeliver != null)
                harmony.Patch(goodDeliver, prefix: new HarmonyMethod(typeof(MissionReworkCompat), nameof(BeforeGoodDeliver)) { priority = Priority.Last });
            _adapterReady = true;
        }

        // Hard guard: a connected client must never run Good.Deliver() locally (e.g., if another mod's
        // ClickButton prefix ignores ___clickable under HarmonyX). Runs at Priority.Last so
        // PostalExpansionCompat.BeforeLetterDelivery still forwards letter drop-offs first.
        private static bool BeforeGoodDeliver()
        {
            try
            {
                var sync = MissionSync.Instance;
                if (ModApi.ModSyncOwnership.AdapterMayRun(Guid) && sync?.IsConnectedClient == true && !InteractionContext.Suppressed) return false;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionRework] BeforeGoodDeliver: " + e.Message); }
            return true;
        }

        private struct ClickGuard
        {
            public bool RestoreClickable;
            public bool PreviousClickable;
        }

        private static bool BeforeClick(MissionDetailsUI __instance, ref bool ___clickable, bool ___mapZoomedIn,
            Mission ___currentMission, out ClickGuard __state)
        {
            __state = default;
            var sync = MissionSync.Instance;
            if (!Ready || sync == null || (!sync.IsConnectedClient && !SessionGateway.AtomicCargoCredit) || !___clickable || ___mapZoomedIn ||
                ___currentMission == null || ___currentMission.missionIndex < 0) return true;

            try
            {
                var port = ___currentMission.destinationPort;
                var office = MissionListUI.instance == null ? null : _currentOffice.GetValue(MissionListUI.instance) as PortDude;
                if (port == null || office == null || office.GetPort() != port ||
                    !_staged.TryGetValue(port.portIndex, out var staged)) return true;

                int missionSlot = ___currentMission.missionIndex;
                bool hasDelivery = false;
                bool sentAny = false;
                foreach (var good in staged)
                {
                    if (good == null || !good.CompareTag("Good")) continue;
                    var assigned = good.GetAssignedMission();
                    if (assigned == null || assigned.missionIndex != missionSlot) continue;
                    hasDelivery = true;
                    if (HostUsesStaging && !SessionGateway.AtomicCargoCredit)
                        sentAny |= sync.RequestDeliver(good.GetComponent<ShipItem>(), port.portIndex, stagedCargo: true);
                }
                if (!hasDelivery) return true;

                bool closedUi = false;
                bool creditBlocked = MissionPatches.RefuseNativeCreditMission();
                if (!creditBlocked && HostUsesStaging)
                {
                    if (sentAny && _detailsUi?.GetValue(__instance) is UnityEngine.GameObject ui)
                    {
                        ui.SetActive(false);
                        closedUi = true;
                    }
                }
                else if (!creditBlocked)
                {
                    NotificationUi.instance?.ShowNotification("The host does not use Mission Rework.");
                }

                // HarmonyX still invokes subsequent prefixes after a prefix returns false. Clear
                // clickable for the rest of this call so Mission Rework's own ClickButton prefix
                // exits cleanly; only restore it afterwards if the panel stayed open.
                __state = new ClickGuard { RestoreClickable = !closedUi, PreviousClickable = ___clickable };
                ___clickable = false;
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MissionRework] Could not request delivery: " + e.Message);
                __state = new ClickGuard { RestoreClickable = true, PreviousClickable = ___clickable };
                ___clickable = false;
                return false;
            }
        }

        private static void AfterClick(ref bool ___clickable, ClickGuard __state)
        {
            if (__state.RestoreClickable) ___clickable = __state.PreviousClickable;
        }
    }
}
