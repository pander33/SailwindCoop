using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Hands cargo in from Mission Rework's receiving area through the server. The mod's own button
    /// delivers and abandons locally, so its prefix is replaced for the length of a co-op session;
    /// other mods' handlers of the same button see their input unchanged.
    /// </summary>
    internal static class MissionReworkCompat
    {
        internal const string Guid = "com.nandbrew.missionrework";
        internal static bool Ready { get => _adapterReady && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _adapterReady = value; }
        private static bool _adapterReady;
        private static Dictionary<int, List<Good>> _staged;
        private static FieldInfo _currentOffice, _detailsUi, _missionPage, _areaPort;
        internal static bool HostUsesStaging => SessionGateway.HasRemoteModFeature(ModFeatures.MissionRework);

        internal enum ClickAction { Vendor, HandIn, Changed, Abandon }

        internal static void Install(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info.Instance == null) return;
            Bind(info.Instance.GetType().Assembly, out var click, out var abandon);
            _currentOffice = AccessTools.DeclaredField(typeof(MissionListUI), "currentPortDude");
            _detailsUi = AccessTools.Field(typeof(MissionDetailsUI), "UI");
            var texts = AccessTools.DeclaredMethod(typeof(MissionDetailsUI), "UpdateTexts", Type.EmptyTypes);
            if (_currentOffice == null || _detailsUi == null || texts == null)
                throw new MissingMemberException("The mission details panel changed.");

            harmony.Patch(click, prefix: First(nameof(BeforeVendorClick)));
            harmony.Patch(abandon, prefix: First(nameof(BeforeVendorAbandon)));
            harmony.Patch(texts, prefix: First(nameof(ForgetRemovedCargo)));
            var goodDeliver = AccessTools.Method(typeof(Good), "Deliver", Type.EmptyTypes);
            if (goodDeliver != null)
                harmony.Patch(goodDeliver, prefix: new HarmonyMethod(typeof(MissionReworkCompat), nameof(BeforeGoodDeliver)) { priority = Priority.Last });
            _adapterReady = true;
        }

        // Same members in the published 1.0.2 and 1.0.3.
        private static void Bind(Assembly mod, out MethodInfo click, out MethodInfo abandon)
        {
            var patches = mod.GetType("MissionRework.MissionPatches", true);
            _staged = AccessTools.DeclaredField(patches, "portLists")?.GetValue(null) as Dictionary<int, List<Good>>;
            _areaPort = AccessTools.DeclaredField(patches, "currentPortIndex");
            _missionPage = AccessTools.DeclaredField(mod.GetType("MissionRework.GPMissionTypeButton", true), "missionType");
            click = AccessTools.DeclaredMethod(AccessTools.Inner(patches, "MissionDetailsUiPatch"), "ClickButton", new[]
            {
                typeof(MissionDetailsUI), typeof(bool).MakeByRefType(), typeof(bool), typeof(Mission).MakeByRefType(),
                typeof(GameObject).MakeByRefType(), typeof(TextMesh).MakeByRefType(),
            });
            abandon = AccessTools.DeclaredMethod(AccessTools.Inner(patches, "PlayerMissionsPatches"), "AbandonMissionPatch",
                new[] { typeof(int) });
            if (_staged == null || _areaPort?.FieldType != typeof(int) || _missionPage?.FieldType.IsEnum != true ||
                click?.ReturnType != typeof(bool) || abandon?.ReturnType != typeof(bool))
                throw new MissingMemberException("Mission Rework's receiving area or mission button changed.");
        }

        private static HarmonyMethod First(string method) =>
            new HarmonyMethod(typeof(MissionReworkCompat), method) { priority = Priority.First };

        internal static bool IsStaged(Good good, int port) =>
            good != null && good.CompareTag("Good") && _staged != null && _staged.TryGetValue(port, out var cargo) &&
            cargo.Contains(good) && ItemSync.TryNativeCargoScope(good.GetComponent<ShipItem>(), out int slot, out _) && slot == -1;

        // Hard guard: a connected client must never run Good.Deliver() locally. Runs at Priority.Last so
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

        // A handed-in crate is destroyed without leaving the trigger, and the mod keeps counting it.
        private static void ForgetRemovedCargo()
        {
            try
            {
                if (_staged == null || !SessionGateway.IsDedicatedPlaying) return;
                foreach (var cargo in _staged.Values) cargo.RemoveAll(good => good == null);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[MissionRework] ForgetRemovedCargo: " + e.Message); }
        }

        // The mod's AbandonMission prefix abandons locally. HarmonyX still runs ours after it, so a
        // forwarded abandon would be applied twice.
        private static bool BeforeVendorAbandon(int __0, ref bool __result)
        {
            try
            {
                if (MissionSync.Instance?.ForwardsAbandon(__0) != true) return true;
                __result = true;
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MissionRework] BeforeVendorAbandon: " + e.Message);
                return true;
            }
        }

        /// <summary>What the button does. <paramref name="vendorDelivers"/>: the mod would take its delivery
        /// branch, which abandons the mission when the area holds only other missions' crates.</summary>
        internal static ClickAction ClassifyClick(string caption, int crates, bool vendorDelivers)
        {
            if (crates > 0) return ClickAction.HandIn;
            if (caption != null && caption.StartsWith("Deliver", StringComparison.Ordinal)) return ClickAction.Changed;
            return vendorDelivers ? ClickAction.Abandon : ClickAction.Vendor;
        }

        // Prefix of the mod's own ClickButton prefix: __1 clickable, __2 mapZoomedIn, __3 currentMission, __5 buttonText.
        private static bool BeforeVendorClick(MissionDetailsUI __0, bool __1, bool __2, Mission __3, TextMesh __5, ref bool __result)
        {
            var mission = __3;
            if (CoopBehaviour.Instance?.HasDedicatedSceneOrTransition != true || !__1 || __2 || mission == null ||
                mission.missionIndex < 0 || ModApi.ModSyncOwnership.SynchronizesItself(Guid)) return true;
            __result = false;
            try
            {
                var port = mission.destinationPort;
                if (port == null || _missionPage.GetValue(null).ToString() != "Active") return true;
                _staged.TryGetValue(port.portIndex, out var area);
                var office = MissionListUI.instance == null ? null : _currentOffice.GetValue(MissionListUI.instance) as PortDude;
                var crates = new List<Good>();
                if (area != null && office != null && office.GetPort() == port)
                    foreach (var good in area)
                    {
                        // By slot: a journal update replaces the Mission object under an open panel.
                        var assigned = IsStaged(good, port.portIndex) ? good.GetAssignedMission() : null;
                        if (assigned != null && assigned.missionIndex == mission.missionIndex && assigned.destinationPort == port)
                            crates.Add(good);
                    }

                switch (ClassifyClick(__5 != null ? __5.text : null, crates.Count,
                    area != null && area.Count > 0 && (int)_areaPort.GetValue(null) == port.portIndex))
                {
                    case ClickAction.Vendor:
                        return true;
                    case ClickAction.Changed:
                        Notify("No loose cargo of this mission is in the receiving area.");
                        return false;
                    case ClickAction.Abandon:
                        PlayerMissions.AbandonMission(mission.missionIndex);
                        MissionListUI.instance.RefreshList();
                        CloseDetails(__0);
                        return false;
                }
                if (MissionPatches.RefuseNativeCreditMission()) return false;
                var sync = MissionSync.Instance;
                if (!Ready || sync == null || !SessionGateway.IsDedicatedPlaying)
                {
                    Notify(Ready ? "Wait for the connection to the server." : "Mission Rework is inactive in this world.");
                    return false;
                }
                if (sync.RequestStagedHandIn(mission, crates))
                {
                    CloseDetails(__0);
                    return false;
                }
                // No server-checked route: the leader delivers natively, a follower asks the leader.
                if (!sync.IsConnectedClient) return true;
                if (!HostUsesStaging)
                {
                    Notify("The host does not use Mission Rework.");
                    return false;
                }
                bool sent = false;
                foreach (var good in crates)
                    sent |= sync.RequestDeliver(good.GetComponent<ShipItem>(), port.portIndex, stagedCargo: true);
                if (sent) CloseDetails(__0);
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MissionRework] Could not request delivery: " + e.Message);
                return false;
            }
        }

        private static void CloseDetails(MissionDetailsUI panel)
        {
            if (_detailsUi.GetValue(panel) is GameObject ui && ui != null) ui.SetActive(false);
        }

        private static void Notify(string text)
        {
            if (NotificationUi.instance != null) NotificationUi.instance.ShowNotification(text);
        }
    }
}
