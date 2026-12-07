using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization.Formatters.Binary;
using System.Text;
using BepInEx;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Client-side template cache and SaveContainer builder for dedicated / bubble joins.
    /// Fetches template.save on cache miss without stopping live server simulation,
    /// overlays JoinBootstrapData into slot6.save, and notifies readiness for CatchUp.
    /// </summary>
    public sealed class ClientBootstrapSynthesizer
    {
        private const string NeutralTemplateMarker = "SW_NEUTRAL_TEMPLATE_V1";

        private readonly List<byte[]> _templateChunks = new List<byte[]>();
        private readonly Dictionary<int, byte[]> _bootstrapChunks = new Dictionary<int, byte[]>();
        private string _expectedTemplateSha = "";
        private ulong _bootstrapSessionId;
        private long _bootstrapBaselineTick;
        private int _bootstrapTotalBytes;
        private int _bootstrapChunkCount;
        private int _bootstrapRawBytes;
        private uint _bootstrapCrc32;
        private byte[] _cachedTemplateBytes;

        public string CacheRootDir => Path.Combine(Paths.BepInExRootPath, "cache", "SailwindCoop", "templates");
        public bool TemplateReady => _cachedTemplateBytes != null;
        public bool BootstrapReady { get; private set; }
        public JoinBootstrapData LastBootstrap { get; private set; }
        public long AppliedBaselineTick { get; private set; }
        public string LastError { get; private set; } = "";
        public bool SkipDiskStage { get; set; }
        public byte[] LastSynthesizedSaveBytes { get; private set; }

        public string TemplatePathFor(string sha256)
        {
            string safe = SanitizeSha(sha256);
            return Path.Combine(CacheRootDir, safe + ".save");
        }

        public bool HasCachedTemplate(string sha256, out byte[] bytes)
        {
            bytes = null;
            if (string.IsNullOrEmpty(sha256)) return false;
            try
            {
                string path = TemplatePathFor(sha256);
                if (!File.Exists(path)) return false;
                byte[] candidate = File.ReadAllBytes(path);
                if (string.Equals(CheckpointWriter.ComputeSha256Hex(candidate), sha256, StringComparison.OrdinalIgnoreCase))
                {
                    bytes = candidate;
                    return true;
                }
            }
            catch { }
            return false;
        }

        public void OnHelloExtAck(HelloExtAckMsg ack, Action<INetMessage, DeliveryMethod> send, string sentCachedSha = "")
        {
            if (ack == null || send == null) return;
            _expectedTemplateSha = ack.TemplateSha256 ?? "";
            _bootstrapChunks.Clear();
            BootstrapReady = false;
            LastError = "";

            if (HasCachedTemplate(_expectedTemplateSha, out byte[] cached))
            {
                _cachedTemplateBytes = cached;
                Plugin.Logger?.LogInfo("[Bootstrap] Template cache hit: " + _expectedTemplateSha);
                // Always signal cache-hit readiness over FileTransferChannel so Channel 0 ack precedes Channel 2 bootstrap.
                send(new TemplateRequestMsg
                {
                    TemplateSha256 = _expectedTemplateSha,
                    ResumeChunkIndex = -1,
                }, DeliveryMethod.ReliableOrdered);
                return;
            }

            _cachedTemplateBytes = null;
            _templateChunks.Clear();
            Plugin.Logger?.LogInfo("[Bootstrap] Requesting missing template: " + _expectedTemplateSha);
            send(new TemplateRequestMsg
            {
                TemplateSha256 = _expectedTemplateSha,
                ResumeChunkIndex = 0,
            }, DeliveryMethod.ReliableOrdered);
        }

        public void OnTemplateChunk(TemplateChunkMsg msg)
        {
            if (msg == null || msg.ChunkIndex < 0 || msg.ChunkIndex >= 16384) return;
            while (_templateChunks.Count <= msg.ChunkIndex)
                _templateChunks.Add(null);
            _templateChunks[msg.ChunkIndex] = msg.Data ?? Array.Empty<byte>();
        }

        public void OnTemplateEnd(TemplateEndMsg msg)
        {
            if (msg == null) return;
            if (!msg.Ok)
            {
                LastError = msg.Error ?? "Template stream failed";
                Plugin.Logger?.LogWarning("[Bootstrap] Template transfer failed: " + LastError);
                return;
            }

            int total = 0;
            for (int i = 0; i < _templateChunks.Count; i++)
            {
                if (_templateChunks[i] == null)
                {
                    LastError = "Missing template chunk #" + i;
                    return;
                }
                total += _templateChunks[i].Length;
            }

            byte[] assembled = new byte[total];
            int pos = 0;
            for (int i = 0; i < _templateChunks.Count; i++)
            {
                byte[] part = _templateChunks[i];
                if (part.Length > 0)
                {
                    Buffer.BlockCopy(part, 0, assembled, pos, part.Length);
                    pos += part.Length;
                }
            }
            _templateChunks.Clear();

            string actualSha = CheckpointWriter.ComputeSha256Hex(assembled);
            if (!string.IsNullOrEmpty(_expectedTemplateSha) &&
                !string.Equals(actualSha, _expectedTemplateSha, StringComparison.OrdinalIgnoreCase))
            {
                LastError = "Template SHA-256 mismatch";
                Plugin.Logger?.LogWarning("[Bootstrap] " + LastError);
                return;
            }

            _cachedTemplateBytes = assembled;
            try
            {
                Directory.CreateDirectory(CacheRootDir);
                AtomicSaveFile.Write(TemplatePathFor(actualSha), s => s.Write(assembled, 0, assembled.Length));
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Bootstrap] Could not persist cached template: " + e.Message);
            }
        }

        public void OnJoinBootstrapBegin(JoinBootstrapBeginMsg msg)
        {
            if (msg == null) return;
            _bootstrapSessionId = msg.SessionId;
            _bootstrapBaselineTick = msg.BaselineTick;
            _bootstrapTotalBytes = msg.TotalBytes;
            _bootstrapChunkCount = msg.ChunkCount;
            _bootstrapRawBytes = msg.RawBytes;
            _bootstrapCrc32 = msg.PayloadCrc32;
            _bootstrapChunks.Clear();
            BootstrapReady = false;
            LastError = "";
        }

        public void OnJoinBootstrapChunk(JoinBootstrapChunkMsg msg)
        {
            if (msg == null || msg.SessionId != _bootstrapSessionId) return;
            _bootstrapChunks[msg.ChunkIndex] = msg.Data ?? Array.Empty<byte>();
        }

        public bool OnJoinBootstrapEnd(JoinBootstrapEndMsg msg, int coopSlot, Action<INetMessage, DeliveryMethod> send)
            => OnJoinBootstrapEnd(msg, coopSlot, send, SkipDiskStage);

        public bool OnJoinBootstrapEnd(JoinBootstrapEndMsg msg, int coopSlot, Action<INetMessage, DeliveryMethod> send, bool skipDiskStage)
        {
            if (msg == null || msg.SessionId != _bootstrapSessionId) return false;
            if (!msg.Ok)
            {
                LastError = msg.Error ?? "Join bootstrap aborted";
                send?.Invoke(new ClientBootstrapReadyMsg
                {
                    SessionId = _bootstrapSessionId,
                    AppliedBaselineTick = 0L,
                    SceneLoadOk = false,
                    Error = LastError,
                }, DeliveryMethod.ReliableOrdered);
                return false;
            }

            if (_bootstrapChunks.Count < _bootstrapChunkCount || _bootstrapTotalBytes <= 0)
            {
                LastError = "Incomplete bootstrap chunks";
                SendBootstrapFailure(send);
                return false;
            }

            byte[] packed = new byte[_bootstrapTotalBytes];
            int offset = 0;
            for (int i = 0; i < _bootstrapChunkCount; i++)
            {
                if (!_bootstrapChunks.TryGetValue(i, out byte[] chunk) || offset + chunk.Length > packed.Length)
                {
                    LastError = "Invalid bootstrap chunk #" + i;
                    SendBootstrapFailure(send);
                    return false;
                }
                Buffer.BlockCopy(chunk, 0, packed, offset, chunk.Length);
                offset += chunk.Length;
            }
            _bootstrapChunks.Clear();

            byte[] raw;
            try
            {
                raw = packed.Length < _bootstrapRawBytes
                    ? SaveCompression.Unpack(packed, _bootstrapRawBytes)
                    : packed;
            }
            catch (Exception e)
            {
                LastError = "Bootstrap decompression failed: " + e.Message;
                SendBootstrapFailure(send);
                return false;
            }

            if (Crc32.Compute(raw) != _bootstrapCrc32)
            {
                LastError = "Bootstrap CRC-32 mismatch";
                SendBootstrapFailure(send);
                return false;
            }

            JoinBootstrapData decoded;
            try
            {
                decoded = JoinBootstrapCodec.Decode(raw);
            }
            catch (Exception e)
            {
                LastError = "Bootstrap decode failed: " + e.Message;
                SendBootstrapFailure(send);
                return false;
            }
            LastBootstrap = decoded;

            SaveContainer synthesizedContainer;
            byte[] synthesized;
            try
            {
                synthesizedContainer = SynthesizeSaveContainer(_cachedTemplateBytes, decoded);
                synthesized = SerializeContainer(synthesizedContainer);
            }
            catch (Exception e)
            {
                LastError = "Bootstrap save synthesis failed: " + e.Message;
                Plugin.Logger?.LogError("[Bootstrap] " + LastError);
                SendBootstrapFailure(send);
                return false;
            }
            LastSynthesizedSaveBytes = synthesized;

            if (!skipDiskStage)
            {
                bool unityAvailable = false;
                try
                {
                    unityAvailable = !string.IsNullOrEmpty(UnityEngine.Application.persistentDataPath);
                }
                catch
                {
                    unityAvailable = false;
                }

                if (unityAvailable)
                {
                    try
                    {
                        int slot = CoopSettingsLogic.ClampSaveSlot(coopSlot);
                        string slotPath = SaveSlots.GetSlotSavePath(slot);
                        AtomicSaveFile.Write(slotPath, s => s.Write(synthesized, 0, synthesized.Length), preserveBackup: File.Exists(slotPath));
                        ItemSync.Instance?.SetSaveBaseline(synthesizedContainer.savedPrefabs);
                    }
                    catch (Exception e)
                    {
                        LastError = "Failed to stage dedicated world slot: " + e.Message;
                        Plugin.Logger?.LogError("[Bootstrap] " + LastError);
                        SendBootstrapFailure(send);
                        return false;
                    }
                }
            }

            AppliedBaselineTick = _bootstrapBaselineTick;
            BootstrapReady = true;

            send?.Invoke(new ClientBootstrapReadyMsg
            {
                SessionId = _bootstrapSessionId,
                AppliedBaselineTick = AppliedBaselineTick,
                SceneLoadOk = true,
                Error = "",
            }, DeliveryMethod.ReliableOrdered);
            return true;
        }

        private void SendBootstrapFailure(Action<INetMessage, DeliveryMethod> send)
        {
            send?.Invoke(new ClientBootstrapReadyMsg
            {
                SessionId = _bootstrapSessionId,
                AppliedBaselineTick = 0L,
                SceneLoadOk = false,
                Error = LastError ?? "Bootstrap failed",
            }, DeliveryMethod.ReliableOrdered);
        }

        public static SaveContainer SynthesizeSaveContainer(byte[] templateBytes, JoinBootstrapData bootstrap)
        {
            SaveContainer container = DeserializeOrCreateTemplate(templateBytes);
            if (bootstrap == null) return container;

            if (container.modData == null)
                container.modData = new Dictionary<string, string>();
            Guid worldGuid = DeriveWorldGuid(bootstrap.WorldId);
            if (worldGuid != Guid.Empty)
                container.modData[DiceJournal.SaveKey] = worldGuid.ToString("N");

            container.day = bootstrap.GameDay;
            container.time = bootstrap.TimeOfDay;

            PlayerRecord player = bootstrap.Player ?? new PlayerRecord();
            container.playerGold = 0;
            int curLen = (container.playerCurrency != null && container.playerCurrency.Length > 0)
                ? container.playerCurrency.Length
                : 4;
            var cur = new int[curLen];
            if (player.Currencies != null)
                Array.Copy(player.Currencies, cur, Math.Min(curLen, player.Currencies.Length));
            container.playerCurrency = cur;
            container.currentCurrency = curLen > 0 ? Math.Max(0, Math.Min(curLen - 1, player.CurrentCurrency)) : 0;

            int repLen = (container.playerReputation != null && container.playerReputation.Length > 0)
                ? container.playerReputation.Length
                : 4;
            var rep = new int[repLen];
            if (player.Reputation != null)
                Array.Copy(player.Reputation, rep, Math.Min(repLen, player.Reputation.Length));
            container.playerReputation = rep;
            container.food = player.Food;
            container.water = player.Water;
            container.sleep = player.Sleep;
            container.vitamins = player.Vitamins;
            container.protein = player.Protein;
            container.alcohol = player.Alcohol;

            var vesselSceneMap = new Dictionary<Guid, int>();
            ApplyBootstrapObjectsAndPlayer(container, bootstrap, player, vesselSceneMap);

            var rebuiltPrefabs = new List<SavePrefabData>(bootstrap.Items.Count);
            for (int i = 0; i < bootstrap.Items.Count; i++)
            {
                ItemRecord item = bootstrap.Items[i];
                int parentObj = 0;
                if (item.Placement == ItemPlacementKind.VesselDeck &&
                    vesselSceneMap.TryGetValue(item.VesselId, out int vScene))
                    parentObj = vScene;

                rebuiltPrefabs.Add(new SavePrefabData(
                    item.LocalPos,
                    item.LocalRot,
                    item.PrefabIndex,
                    true,
                    item.Nailed,
                    item.Health,
                    item.Amount,
                    item.Placement == ItemPlacementKind.PlayerBelt ? (int)item.SlotKey : -1,
                    0,
                    -1,
                    parentObj,
                    0,
                    unchecked((int)item.ItemId)));
            }
            container.savedPrefabs = rebuiltPrefabs;
            return container;
        }

        public static byte[] SynthesizeSaveBytes(byte[] templateBytes, JoinBootstrapData bootstrap)
        {
            SaveContainer container = SynthesizeSaveContainer(templateBytes, bootstrap);
            return SerializeContainer(container);
        }

        private static byte[] SerializeContainer(SaveContainer container)
        {
            using (var ms = new MemoryStream(4096))
            {
                new BinaryFormatter().Serialize(ms, container);
                return ms.ToArray();
            }
        }

        private static SaveObjectData TakeUnusedObject(Dictionary<int, List<SaveObjectData>> byScene, int sceneKey, HashSet<SaveObjectData> usedObjs)
        {
            if (!byScene.TryGetValue(sceneKey, out List<SaveObjectData> bucket))
                return null;
            for (int i = 0; i < bucket.Count; i++)
            {
                SaveObjectData candidate = bucket[i];
                if (!usedObjs.Contains(candidate))
                    return candidate;
            }
            return null;
        }

        private static void ApplyBootstrapObjectsAndPlayer(
            SaveContainer container,
            JoinBootstrapData bootstrap,
            PlayerRecord player,
            Dictionary<Guid, int> vesselSceneMap)
        {
            if (container.savedObjects == null)
                container.savedObjects = new List<SaveObjectData>();

            var objsBySceneIndex = new Dictionary<int, List<SaveObjectData>>();
            var usedObjs = new HashSet<SaveObjectData>();
            SaveObjectData playerObj = null;
            for (int i = 0; i < container.savedObjects.Count; i++)
            {
                SaveObjectData existingObj = container.savedObjects[i];
                if (existingObj == null || existingObj.sceneIndex < 0) continue;
                if (existingObj.sceneIndex == 0 && playerObj == null)
                    playerObj = existingObj;
                if (!objsBySceneIndex.TryGetValue(existingObj.sceneIndex, out List<SaveObjectData> bucket))
                {
                    bucket = new List<SaveObjectData>();
                    objsBySceneIndex[existingObj.sceneIndex] = bucket;
                }
                bucket.Add(existingObj);
            }

            for (int i = 0; i < bootstrap.Vessels.Count; i++)
            {
                VesselRecord vr = bootstrap.Vessels[i];
                SaveObjectData obj = null;
                if (vr.PrefabIndex > 0)
                    obj = TakeUnusedObject(objsBySceneIndex, vr.PrefabIndex, usedObjs);
                if (obj == null && vr.BoatIndex > 0)
                    obj = TakeUnusedObject(objsBySceneIndex, vr.BoatIndex, usedObjs);

                if (obj != null)
                {
                    usedObjs.Add(obj);
                    obj.position = vr.RealPos;
                    obj.rotation = vr.Rot;
                    obj.extraSetting = true;
                    obj.extraValue = vr.WaterLevel;
                    obj.extraValue1 = vr.HullDamage;
                    obj.extraValue2 = vr.Oakum;
                    vesselSceneMap[vr.VesselId] = obj.sceneIndex;
                }
                else
                {
                    int sceneIdx = vr.BoatIndex > 0 ? vr.BoatIndex : vr.PrefabIndex;
                    if (sceneIdx > 0)
                    {
                        var created = new SaveObjectData(
                            vr.RealPos,
                            vr.Rot,
                            Quaternion.identity,
                            sceneIdx,
                            true,
                            vr.WaterLevel,
                            vr.HullDamage,
                            vr.Oakum,
                            null,
                            null,
                            null);
                        container.savedObjects.Add(created);
                        usedObjs.Add(created);
                        vesselSceneMap[vr.VesselId] = sceneIdx;
                    }
                }
            }

            Vector3 spawnPos = player != null ? player.SupportPos : Vector3.zero;
            Quaternion spawnRot = player != null ? player.SupportRot : Quaternion.identity;
            if (player != null && player.SupportKind == SupportAnchorKind.Vessel)
            {
                for (int i = 0; i < bootstrap.Vessels.Count; i++)
                {
                    VesselRecord vr = bootstrap.Vessels[i];
                    if (vr.VesselId == player.SupportVesselId || (player.SupportBoatIndex > 0 && vr.BoatIndex == player.SupportBoatIndex))
                    {
                        spawnPos = vr.RealPos + new Vector3(0f, 2f, 0f);
                        spawnRot = vr.Rot;
                        break;
                    }
                }
            }

            if (spawnPos != Vector3.zero || playerObj == null)
            {
                if (playerObj != null)
                {
                    if (spawnPos != Vector3.zero)
                    {
                        playerObj.position = spawnPos;
                        playerObj.rotation = spawnRot;
                    }
                }
                else
                {
                    container.savedObjects.Insert(0, new SaveObjectData(
                        spawnPos,
                        spawnRot,
                        Quaternion.identity,
                        0,
                        false,
                        0f,
                        0f,
                        0f,
                        null,
                        null,
                        null));
                }
            }
        }

        internal static SaveContainer DeserializeOrCreateTemplate(byte[] templateBytes)
        {
            if (templateBytes != null && templateBytes.Length > 0)
            {
                string prefix = Encoding.UTF8.GetString(templateBytes, 0, Math.Min(NeutralTemplateMarker.Length, templateBytes.Length));
                if (!prefix.StartsWith(NeutralTemplateMarker, StringComparison.Ordinal))
                {
                    try
                    {
                        using (var ms = new MemoryStream(templateBytes, false))
                        {
                            if (new BinaryFormatter().Deserialize(ms) is SaveContainer sc)
                                return EnsureLoadSafeFields(sc);
                        }
                    }
                    catch { }
                }
            }

            SaveContainer captured = null;
            try
            {
                captured = TryCaptureLiveSceneTemplate();
            }
            catch { }

            return EnsureLoadSafeFields(captured ?? CreateBlankSaveContainer());
        }

        private static SaveContainer CreateBlankSaveContainer()
        {
            try
            {
                if (PlayerGold.currency == null)
                    PlayerGold.currency = new int[4];
                return new SaveContainer();
            }
            catch
            {
                return (SaveContainer)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(SaveContainer));
            }
        }

        private static SaveContainer EnsureLoadSafeFields(SaveContainer sc)
        {
            if (sc.savedObjects == null) sc.savedObjects = new List<SaveObjectData>();
            if (sc.savedPrefabs == null) sc.savedPrefabs = new List<SavePrefabData>();
            if (sc.charts == null) sc.charts = new List<ChartData>();
            if (sc.savedMissions == null) sc.savedMissions = new SaveMissionData[5];
            if (sc.loggedMissions == null) sc.loggedMissions = new LoggedMission[10];
            if (sc.dayLogs == null) sc.dayLogs = new DaySheet[21];
            if (sc.tradeReceipts == null) sc.tradeReceipts = new TradeReceipt[7];
            if (sc.portDemands == null) sc.portDemands = new int[0][];
            if (sc.playerCurrency == null || sc.playerCurrency.Length == 0) sc.playerCurrency = new int[4];
            if (sc.playerReputation == null || sc.playerReputation.Length == 0) sc.playerReputation = new int[4];
            if (sc.modData == null) sc.modData = new Dictionary<string, string>();
            if (sc.gameVersion < 1) sc.gameVersion = 1;
            // SaveLoadManager.LoadGame iterates currencyDayLogs[0..3] without inner null checks when currencyDayLogs != null.
            if (sc.currencyDayLogs != null)
            {
                for (int i = 0; i < sc.currencyDayLogs.Length; i++)
                {
                    if (sc.currencyDayLogs[i] == null)
                    {
                        sc.currencyDayLogs = null;
                        break;
                    }
                }
            }
            return sc;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static SaveContainer TryCaptureLiveSceneTemplate()
        {
            if (SaveLoadManager.instance == null)
                return null;

            var sc = CreateBlankSaveContainer();
            sc.gameVersion = 1;
            sc.lastVisitedPort = -1;
            sc.day = 1;
            sc.time = 10f;
            sc.food = 100f;
            sc.water = 100f;
            sc.sleep = 100f;
            sc.vitamins = 1f;
            sc.protein = 1f;
            sc.savedObjects = new List<SaveObjectData>();
            sc.savedPrefabs = new List<SavePrefabData>();
            sc.modData = new Dictionary<string, string>();

            if (CurrencyMarket.instance != null && CurrencyMarket.instance.currentPrices != null)
                sc.currencyRates = (float[])CurrencyMarket.instance.currentPrices.Clone();

            Vector3 offset = FloatingOriginManager.instance != null
                ? FloatingOriginManager.instance.outCurrentOffset
                : Vector3.zero;

            SaveableObject[] objects = SaveLoadManager.instance.GetCurrentObjects();
            if (objects != null)
            {
                for (int i = 0; i < objects.Length; i++)
                {
                    SaveableObject obj = objects[i];
                    if (obj == null) continue;
                    SaveBoatCustomizationData cust = obj.customization != null ? obj.customization.GetData() : null;
                    // Start unowned in the neutral template; SynthesizeSaveContainer activates only server-owned vessels.
                    bool extra = cust != null ? false : obj.extraSetting;
                    if (obj.GetComponent<PickupableBoatMooringRope>() != null)
                        extra = false;
                    sc.savedObjects.Add(new SaveObjectData(
                        obj.transform.position - offset,
                        obj.transform.rotation,
                        Quaternion.identity,
                        obj.sceneIndex,
                        extra,
                        0f,
                        0f,
                        0f,
                        null,
                        null,
                        cust));
                }
            }

            if (Port.ports != null)
            {
                int portLen = Port.ports.Length;
                sc.portDemands = new int[portLen][];
                sc.marketsSupply = new float[portLen][];
                sc.marketsKnownPrices = new PriceReport[portLen][];
                sc.missionWarehouses = new int[portLen][];
                for (int i = 0; i < portLen; i++)
                {
                    Port p = Port.ports[i];
                    if (p == null) continue;
                    if (p.island != null)
                        sc.portDemands[i] = p.island.GetDemandSaveData();
                    IslandMarket m = p.GetComponent<IslandMarket>();
                    if (m != null)
                    {
                        sc.marketsSupply[i] = m.currentSupply;
                        sc.marketsKnownPrices[i] = m.knownPrices;
                    }
                    IslandMissionOffice office = p.GetComponent<IslandMissionOffice>();
                    if (office != null)
                        sc.missionWarehouses[i] = office.GetData();
                }
            }

            if (DayLogs.instance != null && DayLogs.instance.dayLogs != null && sc.currencyDayLogs != null)
            {
                int len = Math.Min(sc.currencyDayLogs.Length, DayLogs.instance.dayLogs.Length);
                for (int i = 0; i < len; i++)
                {
                    if (DayLogs.instance.dayLogs[i] != null)
                        sc.currencyDayLogs[i] = DayLogs.instance.dayLogs[i].GetSaveData();
                }
            }

            return sc;
        }

        public static Guid DeriveWorldGuid(string worldId) => TradeWorldIdentity.Derive(worldId);

        public void Reset()
        {
            _templateChunks.Clear();
            _bootstrapChunks.Clear();
            _expectedTemplateSha = "";
            _bootstrapSessionId = 0UL;
            _bootstrapBaselineTick = 0L;
            _bootstrapTotalBytes = 0;
            _bootstrapChunkCount = 0;
            _bootstrapRawBytes = 0;
            _bootstrapCrc32 = 0u;
            BootstrapReady = false;
            LastBootstrap = null;
            LastSynthesizedSaveBytes = null;
            AppliedBaselineTick = 0L;
            LastError = "";
        }

        private static string SanitizeSha(string sha)
        {
            if (string.IsNullOrEmpty(sha)) return "empty";
            var sb = new StringBuilder(sha.Length);
            for (int i = 0; i < sha.Length; i++)
            {
                char c = sha[i];
                sb.Append(char.IsLetterOrDigit(c) ? c : '_');
            }
            return sb.ToString();
        }
    }
}
