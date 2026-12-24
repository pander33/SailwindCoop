using System;
using System.Collections.Generic;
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

        public Dictionary<int, ChartData> ChartDataByInstanceId;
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

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static LiveSceneExportOverlay CaptureFromLiveSceneCore()
        {
            if (!GameState.playing || GameState.currentlyLoading || SaveLoadManager.instance == null)
                return null;

            var overlay = new LiveSceneExportOverlay();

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
                if (MissionLog.instance != null)
                    overlay.LoggedMissions = MissionLog.instance.GetLogSaveData();
            });
            TrySafe(() =>
            {
                if (TradeReceiptsUI.instance != null)
                    overlay.TradeReceipts = TradeReceiptsUI.instance.GetData();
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
                List<SaveablePrefab> prefabs = SaveLoadManager.instance.GetCurrentPrefabs();
                if (prefabs != null && prefabs.Count > 0)
                {
                    var charts = new Dictionary<int, ChartData>();
                    for (int i = 0; i < prefabs.Count; i++)
                    {
                        SaveablePrefab sp = prefabs[i];
                        if (sp == null || sp.instanceId <= 0) continue;
                        SavePrefabData data = null;
                        try { data = sp.PrepareSaveData(); } catch { }
                        if (data != null && data.chartData != null)
                            charts[sp.instanceId] = data.chartData;
                    }
                    if (charts.Count > 0)
                        overlay.ChartDataByInstanceId = charts;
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
                        if (so == null || so.sceneIndex <= 0 || so.sceneIndex >= BoatClonePolicy.FirstClonedSceneIndex)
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
                else if (vr.BoatIndex >= BoatClonePolicy.FirstClonedSceneIndex) clonedCount++;
            }
        }

        private static void ApplyDiskPersonalFallback(SaveContainer container, SaveContainer personal)
        {
            if (personal.savedMissions != null) container.savedMissions = personal.savedMissions;
            if (personal.loggedMissions != null) container.loggedMissions = personal.loggedMissions;
            if (personal.tradeReceipts != null) container.tradeReceipts = personal.tradeReceipts;
            if (personal.quests != null) container.quests = personal.quests;
            if (personal.playerKnownPrices != null) container.playerKnownPrices = personal.playerKnownPrices;
            if (personal.currencyDayLogs != null) container.currencyDayLogs = personal.currencyDayLogs;
            if (personal.dayLogs != null) container.dayLogs = personal.dayLogs;
            MergeModData(container, personal.modData, preserveDiceJournal: false);
        }

        private static void ApplyLiveOverlay(SaveContainer container, LiveSceneExportOverlay live)
        {
            if (live.SavedMissions != null) container.savedMissions = live.SavedMissions;
            if (live.LoggedMissions != null) container.loggedMissions = live.LoggedMissions;
            if (live.TradeReceipts != null) container.tradeReceipts = live.TradeReceipts;
            if (live.Quests != null) container.quests = live.Quests;
            if (live.PlayerKnownPrices != null) container.playerKnownPrices = live.PlayerKnownPrices;
            if (live.CurrencyDayLogs != null) container.currencyDayLogs = live.CurrencyDayLogs;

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
                if (kv.Key.StartsWith("SEboatSails.", StringComparison.Ordinal) ||
                    string.Equals(kv.Key, ShipyardExpansionRig.Guid, StringComparison.Ordinal))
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

            Dictionary<int, ChartData> diskCharts = null;
            if (diskFallback != null && diskFallback.savedPrefabs != null)
            {
                for (int i = 0; i < diskFallback.savedPrefabs.Count; i++)
                {
                    SavePrefabData sp = diskFallback.savedPrefabs[i];
                    if (sp != null && sp.instanceId > 0 && sp.chartData != null)
                    {
                        if (diskCharts == null) diskCharts = new Dictionary<int, ChartData>();
                        diskCharts[sp.instanceId] = sp.chartData;
                    }
                }
            }

            Dictionary<int, ChartData> liveCharts = live != null ? live.ChartDataByInstanceId : null;
            if (liveCharts == null && diskCharts == null)
                return;

            for (int i = 0; i < container.savedPrefabs.Count; i++)
            {
                SavePrefabData sp = container.savedPrefabs[i];
                if (sp == null || sp.instanceId <= 0) continue;
                if (liveCharts != null && liveCharts.TryGetValue(sp.instanceId, out ChartData liveChart) && liveChart != null)
                    sp.chartData = liveChart;
                else if (sp.chartData == null && diskCharts != null && diskCharts.TryGetValue(sp.instanceId, out ChartData diskChart) && diskChart != null)
                    sp.chartData = diskChart;
            }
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
                    if (so == null || so.sceneIndex <= 0 || so.sceneIndex >= BoatClonePolicy.FirstClonedSceneIndex)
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
                if (so == null || so.sceneIndex <= 0 || so.sceneIndex >= BoatClonePolicy.FirstClonedSceneIndex)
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
