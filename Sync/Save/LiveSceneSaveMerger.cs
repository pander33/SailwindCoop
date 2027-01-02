using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Snapshot of non-vessel live-scene state (personal logs, missions, quests, modData,
    /// market/port tables, weather/waves, chart drawings, and vanilla hull dirt) captured
    /// from the active Unity scene when exporting an EmbeddedHost world back to a vanilla
    /// single-player slot save.
    /// </summary>
    public sealed class LiveSceneExportOverlay
    {
        public SaveMissionData[] SavedMissions;
        public LoggedMission[] LoggedMissions;
        public TradeReceipt[] TradeReceipts;
        public int[] Quests;
        public PriceReport[] PlayerKnownPrices;
        public DaySheet[][] CurrencyDayLogs;
        public Dictionary<string, string> ModData;
        internal string[] RemovedManagedKeys;

        public bool HasWind;
        public SerializableVector3 Wind;
        public bool HasMoonPhase;
        public float MoonPhase;
        public bool HasWaves;
        public SerializableQuaternion WavesRotation;
        public float WavesMagnitude;
        public float WavesInertia;

        public int[][] PortDemands;
        public float[][] MarketsSupply;
        public PriceReport[][] MarketsKnownPrices;
        public int[][] MissionWarehouses;
        public float[] ItemSpawnerCooldowns;

        public Dictionary<int, ChartData> ChartDataByInstanceId;
        private readonly Dictionary<int, int> _chartPrefabs = new Dictionary<int, int>();
        internal void RecordChartRead(int instanceId, int prefabIndex, ChartData data)
        {
            if (data == null || instanceId <= 0) return; // unavailable, not an observed erasure
            if (ChartDataByInstanceId == null) ChartDataByInstanceId = new Dictionary<int, ChartData>();
            _chartPrefabs[instanceId] = prefabIndex;
            ChartDataByInstanceId[instanceId] = OwnerPersonalOverlay.CopyChart(data);
        }
        // The fields of OwnerPersonalOverlay in the game's own save type. Null means "not read", not "empty".
        internal SaveContainer ToPersonalSave() => new SaveContainer
        {
            loggedMissions = LoggedMissions, tradeReceipts = TradeReceipts, quests = Quests, playerKnownPrices = PlayerKnownPrices,
            currencyDayLogs = CurrencyDayLogs, dayLogs = null,
            savedPrefabs = ChartDataByInstanceId?.Select(c => new SavePrefabData(Vector3.zero, Quaternion.identity, _chartPrefabs[c.Key],
                false, false, 0f, 0f, 0, 0, 0, 0, 0, 0) { instanceId = c.Key, chartData = c.Value }).ToList(),
        };

        internal bool TryReadChart(int id, int prefab, out ChartData chart)
        {
            chart = null;
            return _chartPrefabs.TryGetValue(id, out int sourcePrefab) && sourcePrefab == prefab &&
                ChartDataByInstanceId != null && ChartDataByInstanceId.TryGetValue(id, out chart);
        }
        public Dictionary<int, HullDirtEntry> DirtBySceneIndex;
    }

    public sealed class HullDirtEntry
    {
        public byte[] Texture;
        public byte[][] Textures;
    }

    /// <summary>
    /// Implements Level-A Live-Scene Base Merge for EmbeddedHost save export:
    /// captures non-authoritative vanilla scene data from the live host scene (when playing)
    /// and merges it cleanly with any disk fallback and authoritative WorldDatabase state.
    /// </summary>
    public static class LiveSceneSaveMerger
    {
        public static LiveSceneExportOverlay TryCaptureFromLiveScene()
        {
            try
            {
                return CaptureFromLiveSceneCore();
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Live export] Using disk fallback: " + e.Message);
                return null;
            }
        }

        // Only what the owner's own game knows, without the slow reading of hull dirt. Null: no loaded game.
        internal static SaveContainer TryCapturePersonal()
        {
            try { return CapturePersonalCore(); }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Live export] The owner's journal was not read: " + e.Message);
                return null;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static SaveContainer CapturePersonalCore()
        {
            if (!GameState.playing || GameState.currentlyLoading || SaveLoadManager.instance == null) return null;
            var overlay = new LiveSceneExportOverlay();
            CapturePersonal(overlay);
            return overlay.ToPersonalSave();
        }

        private static void CapturePersonal(LiveSceneExportOverlay overlay, bool finalSlotExport = false)
        {
            TrySafe(() =>
            {
                if (MissionLog.instance != null)
                    overlay.LoggedMissions = MissionLog.instance.GetLogSaveData();
            });
            TrySafe(() =>
            {
                var rows = TradeReceiptsUI.instance != null ? TradeReceiptsUI.instance.GetData() : null;
                var session = finalSlotExport ? Runtime.CoopBehaviour.Instance?.Dedicated : null;
                // Do not coalesce an unavailable scoped result back to a live, possibly stale list.
                overlay.TradeReceipts = session != null ? session.CaptureTradeReceiptRowsForSave(rows) : rows;
            });
            TrySafe(() =>
            {
                if (Quests.instance != null && Quests.instance.currentQuests != null)
                    overlay.Quests = (int[])Quests.instance.currentQuests.Clone();
            });
            TrySafe(() =>
            {
                if (GameState.playerKnownPrices != null)
                    overlay.PlayerKnownPrices = (PriceReport[])GameState.playerKnownPrices.Clone();
            });
            TrySafe(() =>
            {
                if (DayLogs.instance != null && DayLogs.instance.dayLogs != null)
                {
                    int n = DayLogs.instance.dayLogs.Length;
                    overlay.CurrencyDayLogs = new DaySheet[n][];
                    for (int i = 0; i < n; i++)
                    {
                        if (DayLogs.instance.dayLogs[i] != null)
                            overlay.CurrencyDayLogs[i] = DayLogs.instance.dayLogs[i].GetSaveData();
                    }
                }
            });
            TrySafe(() =>
            {
                List<SaveablePrefab> prefabs = SaveLoadManager.instance.GetCurrentPrefabs();
                if (prefabs != null && prefabs.Count > 0)
                {
                    for (int i = 0; i < prefabs.Count; i++)
                    {
                        SaveablePrefab sp = prefabs[i];
                        if (sp == null || sp.instanceId <= 0) continue;
                        var chart = sp.GetComponent<ShipItemFoldable>(); // the only item the game saves chart marks for
                        if (chart == null || !chart.allowCharting) continue;
                        SavePrefabData data = null;
                        try { data = sp.PrepareSaveData(); } catch { }
                        if (data != null && data.chartData != null)
                            overlay.RecordChartRead(sp.instanceId, data.prefabIndex, data.chartData);
                    }
                }
            });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static LiveSceneExportOverlay CaptureFromLiveSceneCore()
        {
            if (!GameState.playing || GameState.currentlyLoading || SaveLoadManager.instance == null)
                return null;

            var overlay = new LiveSceneExportOverlay();
            CapturePersonal(overlay, finalSlotExport: true);

            TrySafe(() =>
            {
                if (PlayerMissions.missions != null)
                {
                    var src = PlayerMissions.missions;
                    overlay.SavedMissions = new SaveMissionData[src.Length];
                    for (int i = 0; i < src.Length; i++)
                        if (src[i] != null) overlay.SavedMissions[i] = src[i].PrepareSaveData();
                }
            });

            TrySafe(() =>
            {
                HangingHammocksCompat.CaptureErasedKeys(overlay);
                if (GameState.modData != null && GameState.modData.Count > 0)
                    overlay.ModData = new Dictionary<string, string>(GameState.modData, StringComparer.Ordinal);
            });

            TrySafe(() =>
            {
                Vector3 w = global::Wind.currentWind;
                if (IsFinite(w.x) && IsFinite(w.y) && IsFinite(w.z))
                {
                    overlay.Wind = w;
                    overlay.HasWind = true;
                }
            });
            TrySafe(() =>
            {
                if (Moon.instance != null && IsFinite(Moon.instance.currentPhase))
                {
                    overlay.MoonPhase = Moon.instance.currentPhase;
                    overlay.HasMoonPhase = true;
                }
            });
            TrySafe(() =>
            {
                WavesInertia waves = UnityEngine.Object.FindObjectOfType<WavesInertia>();
                if (waves != null)
                {
                    Quaternion wRot = waves.transform.rotation;
                    if (IsFinite(wRot.x) && IsFinite(wRot.y) && IsFinite(wRot.z) && IsFinite(wRot.w) &&
                        IsFinite(waves.currentMagnitude) && IsFinite(waves.currentInertia))
                    {
                        overlay.WavesRotation = wRot;
                        overlay.WavesMagnitude = waves.currentMagnitude;
                        overlay.WavesInertia = waves.currentInertia;
                        overlay.HasWaves = true;
                    }
                }
            });

            TrySafe(() =>
            {
                if (ItemSpawners.instance != null && ItemSpawners.instance.cooldowns != null)
                    overlay.ItemSpawnerCooldowns = (float[])ItemSpawners.instance.cooldowns.Clone();
            });

            TrySafe(() =>
            {
                if (Port.ports != null && Port.ports.Length > 0)
                {
                    int portLen = Port.ports.Length;
                    overlay.PortDemands = new int[portLen][];
                    overlay.MarketsSupply = new float[portLen][];
                    overlay.MarketsKnownPrices = new PriceReport[portLen][];
                    overlay.MissionWarehouses = new int[portLen][];
                    for (int i = 0; i < portLen; i++)
                    {
                        Port p = Port.ports[i];
                        if (p == null) continue;
                        if (p.island != null)
                            overlay.PortDemands[i] = p.island.GetDemandSaveData();
                        IslandMarket m = p.GetComponent<IslandMarket>();
                        if (m != null)
                        {
                            if (m.currentSupply != null) overlay.MarketsSupply[i] = (float[])m.currentSupply.Clone();
                            if (m.knownPrices != null) overlay.MarketsKnownPrices[i] = (PriceReport[])m.knownPrices.Clone();
                        }
                        IslandMissionOffice office = p.GetComponent<IslandMissionOffice>();
                        if (office != null)
                            overlay.MissionWarehouses[i] = office.GetData();
                    }
                }
            });

            TrySafe(() =>
            {
                SaveableObject[] objects = SaveLoadManager.instance.GetCurrentObjects();
                if (objects != null && objects.Length > 0)
                {
                    int limit = Math.Min(BoatClonePolicy.FirstClonedSceneIndex, objects.Length);
                    var dirt = new Dictionary<int, HullDirtEntry>();
                    for (int i = 1; i < limit; i++)
                    {
                        SaveableObject so = objects[i];
                        if (so == null || so.sceneIndex <= 0 || DynamicBoatCloneManager.IsClonedSceneIndex(so.sceneIndex))
                            continue;
                        byte[] singleTex = TryCaptureCleanablePng(so.GetCleanable()) ?? TryEncodeReadableTexture(so.extraTexture);
                        byte[][] multiTex = null;
                        CleanableObject[] extraCleanables = DirtSync.ExtraSurfaces(so);
                        int multiLen = Math.Max(extraCleanables != null ? extraCleanables.Length : 0, so.extraTextures != null ? so.extraTextures.Length : 0);
                        if (multiLen > 0)
                        {
                            bool anyEncoded = false;
                            var encoded = new byte[multiLen][];
                            for (int t = 0; t < multiLen; t++)
                            {
                                CleanableObject c = (extraCleanables != null && t < extraCleanables.Length) ? extraCleanables[t] : null;
                                Texture2D fallbackTex = (so.extraTextures != null && t < so.extraTextures.Length) ? so.extraTextures[t] : null;
                                encoded[t] = TryCaptureCleanablePng(c) ?? TryEncodeReadableTexture(fallbackTex);
                                if (encoded[t] != null) anyEncoded = true;
                            }
                            if (anyEncoded) multiTex = encoded;
                        }
                        if (singleTex != null || multiTex != null)
                            dirt[so.sceneIndex] = new HullDirtEntry { Texture = singleTex, Textures = multiTex };
                    }
                    if (dirt.Count > 0)
                        overlay.DirtBySceneIndex = dirt;
                }
            });

            return overlay;
        }

        private static bool IsFinite(float value)
            => !float.IsNaN(value) && !float.IsInfinity(value);

        private static byte[] TryCaptureCleanablePng(CleanableObject cleanable)
        {
            if (cleanable == null || !DirtPainter.HasTexture(cleanable))
                return null;
            try
            {
                return DirtPainter.Capture(cleanable);
            }
            catch
            {
                return null;
            }
        }

        private static byte[] TryEncodeReadableTexture(Texture2D tex)
        {
            if (tex == null) return null;
            try
            {
                return tex.EncodeToPNG();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Pure C# merge of optional disk fallback and optional live-scene overlay onto a synthesized
        /// export <see cref="SaveContainer"/> without clobbering authoritative WorldDatabase vessel/rig data.
        /// </summary>
        public static void ApplyOverlay(
            SaveContainer container,
            LiveSceneExportOverlay live,
            SaveContainer diskFallback = null)
        {
            if (container == null) return;

            if (diskFallback != null)
                ApplyDiskPersonalFallback(container, diskFallback);

            if (live != null)
                ApplyLiveOverlay(container, live);

            MergeChartData(container, live, diskFallback);
            MergeVanillaHullDirt(container, live, diskFallback);
        }

        public static void CountNonVanillaVessels(WorldDatabase db, out int clonedCount, out int storedCount)
        {
            clonedCount = 0;
            storedCount = 0;
            if (db == null || db.Vessels == null) return;
            foreach (VesselRecord vr in db.Vessels.Values)
            {
                if (vr == null) continue;
                if (vr.IsStored) storedCount++;
                else if (vr.IsDynamicClone) clonedCount++;
            }
        }

        private static void ApplyDiskPersonalFallback(SaveContainer container, SaveContainer personal)
        {
            if (personal.savedMissions != null) container.savedMissions = personal.savedMissions;
            if (personal.itemSpawnerCooldowns != null)
                container.itemSpawnerCooldowns = (float[])personal.itemSpawnerCooldowns.Clone();
            OwnerPersonalOverlay.CopyDiskFields(container, personal);
            MergeModData(container, personal.modData, preserveDiceJournal: false);
        }

        private static void ApplyLiveOverlay(SaveContainer container, LiveSceneExportOverlay live)
        {
            if (live.SavedMissions != null) container.savedMissions = live.SavedMissions;
            if (live.LoggedMissions != null && (OwnerPersonalOverlay.HasContent(live.LoggedMissions) || !OwnerPersonalOverlay.HasContent(container.loggedMissions)))
                container.loggedMissions = OwnerPersonalOverlay.Copy(live.LoggedMissions);
            if (live.TradeReceipts != null && (OwnerPersonalOverlay.HasContent(live.TradeReceipts) || !OwnerPersonalOverlay.HasContent(container.tradeReceipts)))
                container.tradeReceipts = OwnerPersonalOverlay.Copy(live.TradeReceipts);
            if (live.Quests?.Length > 0)
                container.quests = OwnerPersonalOverlay.HasContent(live.Quests) || !OwnerPersonalOverlay.HasContent(container.quests)
                    ? OwnerPersonalOverlay.CopyQuests(live.Quests, container.quests)
                    : OwnerPersonalOverlay.CopyQuests(container.quests, null, live.Quests.Length);
            if (live.PlayerKnownPrices != null && (OwnerPersonalOverlay.HasContent(live.PlayerKnownPrices) || !OwnerPersonalOverlay.HasContent(container.playerKnownPrices)))
                container.playerKnownPrices = OwnerPersonalOverlay.Copy(live.PlayerKnownPrices);
            if (live.CurrencyDayLogs != null && (OwnerPersonalOverlay.HasContent(live.CurrencyDayLogs) || !OwnerPersonalOverlay.HasContent(container.currencyDayLogs)))
                container.currencyDayLogs = OwnerPersonalOverlay.Copy(live.CurrencyDayLogs);

            if (live.HasWind) container.wind = live.Wind;
            if (live.HasMoonPhase) container.moonPhase = live.MoonPhase;
            if (live.HasWaves)
            {
                container.wavesRotation = live.WavesRotation;
                container.wavesMagnitude = live.WavesMagnitude;
                container.wavesInertia = live.WavesInertia;
            }

            if (live.PortDemands != null) container.portDemands = live.PortDemands;
            if (live.MarketsSupply != null) container.marketsSupply = live.MarketsSupply;
            if (live.MarketsKnownPrices != null) container.marketsKnownPrices = live.MarketsKnownPrices;
            if (live.MissionWarehouses != null) container.missionWarehouses = live.MissionWarehouses;
            if (live.ItemSpawnerCooldowns != null)
                container.itemSpawnerCooldowns = (float[])live.ItemSpawnerCooldowns.Clone();

            // Remove only specific keys actually erased by a participating adapter.
            // A subsequently re-added native value still wins over an older tombstone.
            if (live.RemovedManagedKeys != null && container.modData != null)
                foreach (string key in live.RemovedManagedKeys) container.modData.Remove(key);
            MergeModData(container, live.ModData, preserveDiceJournal: true);
        }

        private static void MergeModData(SaveContainer container, Dictionary<string, string> src, bool preserveDiceJournal)
        {
            if (src == null || src.Count == 0) return;
            if (container.modData == null)
                container.modData = new Dictionary<string, string>();
            foreach (KeyValuePair<string, string> kv in src)
            {
                if (string.IsNullOrEmpty(kv.Key)) continue;
                if (!preserveDiceJournal && string.Equals(kv.Key, DiceJournal.SaveKey, StringComparison.Ordinal))
                    continue;
                // The boats come from the server's records; so do their mod entries and the version they name.
                if (ShipyardNativeSchema.IsManaged(kv.Key))
                    continue;
                if (string.Equals(kv.Key, LocalSaveState.LiveHostSessionModKey, StringComparison.Ordinal))
                    continue;
                container.modData[kv.Key] = kv.Value;
            }
        }

        private static void MergeChartData(SaveContainer container, LiveSceneExportOverlay live, SaveContainer diskFallback)
        {
            if (container.savedPrefabs == null || container.savedPrefabs.Count == 0)
                return;

            if (diskFallback != null) OwnerPersonalOverlay.CopyDiskCharts(container, diskFallback);
            if (live == null) return;
            foreach (var item in container.savedPrefabs)
                if (item != null && live.TryReadChart(item.instanceId, item.prefabIndex, out var chart))
                    item.chartData = OwnerPersonalOverlay.CopyChart(chart);
        }

        private static void MergeVanillaHullDirt(SaveContainer container, LiveSceneExportOverlay live, SaveContainer diskFallback)
        {
            if (container.savedObjects == null || container.savedObjects.Count == 0)
                return;

            Dictionary<int, HullDirtEntry> diskDirt = null;
            if (diskFallback != null && diskFallback.savedObjects != null)
            {
                for (int i = 0; i < diskFallback.savedObjects.Count; i++)
                {
                    SaveObjectData so = diskFallback.savedObjects[i];
                    if (so == null || so.sceneIndex <= 0 || DynamicBoatCloneManager.IsClonedSceneIndex(so.sceneIndex))
                        continue;
                    if (so.texture != null || so.textures != null)
                    {
                        if (diskDirt == null) diskDirt = new Dictionary<int, HullDirtEntry>();
                        diskDirt[so.sceneIndex] = new HullDirtEntry { Texture = so.texture, Textures = so.textures };
                    }
                }
            }

            Dictionary<int, HullDirtEntry> liveDirt = live != null ? live.DirtBySceneIndex : null;
            if (liveDirt == null && diskDirt == null)
                return;

            for (int i = 0; i < container.savedObjects.Count; i++)
            {
                SaveObjectData so = container.savedObjects[i];
                if (so == null || so.sceneIndex <= 0 || DynamicBoatCloneManager.IsClonedSceneIndex(so.sceneIndex))
                    continue;
                if (liveDirt != null && liveDirt.TryGetValue(so.sceneIndex, out HullDirtEntry ld) && ld != null)
                {
                    if (ld.Texture != null) so.texture = ld.Texture;
                    if (ld.Textures != null) so.textures = ld.Textures;
                }
                if (diskDirt != null && diskDirt.TryGetValue(so.sceneIndex, out HullDirtEntry dd) && dd != null)
                {
                    if (so.texture == null && dd.Texture != null) so.texture = dd.Texture;
                    if (so.textures == null && dd.Textures != null) so.textures = dd.Textures;
                }
            }
        }

        private static void TrySafe(Action action, [CallerLineNumber] int line = 0)
        {
            try { action(); }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Live export] Capture failed at line " + line + ": " + e.Message);
            }
        }
    }
}
