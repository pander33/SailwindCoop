using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization.Formatters.Binary;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// 1-click converter between Sailwind's vanilla SaveContainer (single-player / PeerHost)
    /// and a standalone WorldServer directory (template.save + config + initial checkpoint).
    /// </summary>
    public static class WorldPackExporter
    {
        public static GenerationManifest ExportSaveToWorldDirectory(
            byte[] sourceSaveBytes,
            string targetWorldDir,
            string worldName = null)
        {
            if (sourceSaveBytes == null || sourceSaveBytes.Length == 0)
                throw new ArgumentException("Source save bytes must not be empty.", nameof(sourceSaveBytes));
            if (string.IsNullOrWhiteSpace(targetWorldDir))
                throw new ArgumentException("Target world directory must not be empty.", nameof(targetWorldDir));

            SaveContainer source;
            using (var ms = new MemoryStream(sourceSaveBytes, false))
                source = (SaveContainer)new BinaryFormatter().Deserialize(ms);

            return ExportSaveContainerToWorldDirectory(source, sourceSaveBytes, targetWorldDir, worldName);
        }

        public static GenerationManifest ExportSaveContainerToWorldDirectory(
            SaveContainer source,
            byte[] rawSourceBytes,
            string targetWorldDir,
            string worldName = null)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (string.IsNullOrWhiteSpace(targetWorldDir))
                throw new ArgumentException("Target world directory must not be empty.", nameof(targetWorldDir));

            Directory.CreateDirectory(targetWorldDir);

            ServerConfig cfg = ServerConfig.LoadOrCreate(targetWorldDir);
            if (!string.IsNullOrWhiteSpace(worldName))
                cfg.WorldName = worldName.Trim();
            cfg.Save(Path.Combine(targetWorldDir, "server.config.json"));

            byte[] neutralTemplate = BuildNeutralTemplateBytes(rawSourceBytes, source);

            WorldDatabase db = WorldDatabase.CreateDefault(cfg.WorldId);
            db.GameDay = source.day;
            db.TimeOfDay = source.time;
            db.Vessels.Clear();
            db.VesselByBoatIndex.Clear();
            db.Items.Clear();

            var boatByScene = new Dictionary<int, Guid>();
            if (source.savedObjects != null)
            {
                bool anyCustomizationSeen = false;
                bool anyExtraSeen = false;
                for (int i = 0; i < source.savedObjects.Count; i++)
                {
                    SaveObjectData obj = source.savedObjects[i];
                    if (obj == null) continue;
                    if (obj.sceneIndex == 0)
                    {
                        db.DefaultSpawnPos = obj.position;
                        db.DefaultSpawnRot = obj.rotation;
                        continue;
                    }
                    if (obj.customization != null) anyCustomizationSeen = true;
                    if (obj.extraSetting) anyExtraSeen = true;
                }

                var reservedBoatIndices = new HashSet<ushort>();
                // Pass 1: reserve explicit positive scene indices of owned boats so fallback allocations cannot collide.
                for (int i = 0; i < source.savedObjects.Count; i++)
                {
                    SaveObjectData obj = source.savedObjects[i];
                    if (obj == null || obj.sceneIndex <= 0 || obj.sceneIndex >= ushort.MaxValue) continue;
                    bool isOwnedBoat = anyCustomizationSeen ? (obj.customization != null && obj.extraSetting)
                                     : anyExtraSeen ? obj.extraSetting
                                     : true;
                    if (isOwnedBoat)
                        reservedBoatIndices.Add((ushort)obj.sceneIndex);
                }

                var assignedDirect = new HashSet<ushort>();
                for (int i = 0; i < source.savedObjects.Count; i++)
                {
                    SaveObjectData obj = source.savedObjects[i];
                    if (obj == null || obj.sceneIndex <= 0 || obj.sceneIndex >= ushort.MaxValue) continue;
                    bool isOwnedBoat = anyCustomizationSeen ? (obj.customization != null && obj.extraSetting)
                                     : anyExtraSeen ? obj.extraSetting
                                     : true;
                    if (!isOwnedBoat) continue;

                    ushort boatIdx;
                    if (assignedDirect.Add((ushort)obj.sceneIndex))
                    {
                        boatIdx = (ushort)obj.sceneIndex;
                    }
                    else
                    {
                        int attempts = 0;
                        do
                        {
                            if (++attempts > ushort.MaxValue)
                                throw new InvalidOperationException("Exhausted boat indices while exporting save world.");
                            boatIdx = db.AllocateBoatIndex();
                        }
                        while (reservedBoatIndices.Contains(boatIdx) || db.VesselByBoatIndex.ContainsKey(boatIdx));
                        reservedBoatIndices.Add(boatIdx);
                    }

                    if (boatIdx >= db.NextBoatIndex)
                        db.NextBoatIndex = (ushort)Math.Min(ushort.MaxValue - 1, boatIdx + 1);
                    var vessel = new VesselRecord
                    {
                        VesselId = Guid.NewGuid(),
                        BoatIndex = boatIdx,
                        Generation = 1,
                        PrefabIndex = obj.sceneIndex,
                        RealPos = obj.position,
                        Rot = obj.rotation,
                        WaterLevel = obj.extraValue,
                        HullDamage = obj.extraValue1,
                        Oakum = obj.extraValue2,
                        SimState = VesselSimState.Parked,
                    };
                    db.Vessels[vessel.VesselId] = vessel;
                    db.VesselByBoatIndex[boatIdx] = vessel.VesselId;
                    if (!boatByScene.ContainsKey(obj.sceneIndex))
                        boatByScene[obj.sceneIndex] = vessel.VesselId;
                }
            }
            db.PersistSpawnSidecar();

            if (source.savedPrefabs != null)
            {
                for (int i = 0; i < source.savedPrefabs.Count; i++)
                {
                    SavePrefabData sp = source.savedPrefabs[i];
                    if (sp == null) continue;
                    uint itemId = sp.instanceId > 0 ? (uint)sp.instanceId : db.AllocateItemId();
                    if (itemId >= db.NextItemId) db.NextItemId = itemId + 1u;

                    Guid deckVesselId = Guid.Empty;
                    bool onDeck = sp.itemParentObject > 0 && boatByScene.TryGetValue(sp.itemParentObject, out deckVesselId);
                    ItemPlacementKind placement = CoopProfile.IsPersonalBelt(sp)
                        ? ItemPlacementKind.PlayerBelt
                        : (onDeck ? ItemPlacementKind.VesselDeck : ItemPlacementKind.WorldShore);

                    db.Items[itemId] = new ItemRecord
                    {
                        ItemId = itemId,
                        PrefabIndex = sp.prefabIndex,
                        Placement = placement,
                        VesselId = onDeck ? deckVesselId : Guid.Empty,
                        SlotKey = sp.inventorySlot >= 0 ? (byte)sp.inventorySlot : (byte)0,
                        LocalPos = sp.position,
                        LocalRot = sp.rotation,
                        Nailed = sp.isNailed,
                        Health = sp.itemHealth,
                        Amount = sp.itemAmount,
                        LastConfirmedKind = onDeck ? SupportAnchorKind.Vessel : SupportAnchorKind.Shore,
                        LastConfirmedVesselId = onDeck ? deckVesselId : Guid.Empty,
                        LastConfirmedPos = sp.position,
                        LastConfirmedRot = sp.rotation,
                    };
                }
            }

            using (var cp = new CheckpointWriter(targetWorldDir))
            {
                cp.AcquireWorldLock();
                cp.EnsureTemplate(neutralTemplate, overwrite: true);
                return cp.WriteCheckpoint(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
            }
        }

        public static void ExportWorldDirectoryToSave(string sourceWorldDir, string outputSavePath)
        {
            if (string.IsNullOrWhiteSpace(sourceWorldDir))
                throw new ArgumentException("Source world directory must not be empty.", nameof(sourceWorldDir));
            if (string.IsNullOrWhiteSpace(outputSavePath))
                throw new ArgumentException("Output save path must not be empty.", nameof(outputSavePath));

            using (var cp = new CheckpointWriter(sourceWorldDir))
            using (var wal = new WalJournal(sourceWorldDir))
            {
                cp.AcquireWorldLock();
                cp.EnsureTemplate();
                if (!cp.TryLoadLatestValid(out WorldDatabase db, out _, out GenerationManifest manifest))
                    throw new InvalidDataException("No valid checkpoint found in " + sourceWorldDir);

                var receipts = new ReceiptCache();
                var econ = new EconomyEngine(db, wal, receipts);
                wal.OpenAndScan(manifest.LastOperationId, out List<WalRecord> replay);
                for (int i = 0; i < replay.Count; i++)
                    econ.ApplyWalReplay(replay[i]);

                byte[] saveBytes = SynthesizeSaveBytesFromDatabase(db, cp.TemplateBytes, Guid.Empty);
                WriteSaveBytes(outputSavePath, saveBytes, preserveBackup: false);
            }
        }

        public static string ExportDatabaseToSave(
            WorldDatabase db,
            string targetSavePath = null,
            byte[] templateBytes = null,
            Guid playerId = default(Guid),
            bool preserveBackup = false)
        {
            if (db == null)
                throw new ArgumentNullException(nameof(db));

            string resolvedPath = ResolveTargetSavePath(targetSavePath);
            byte[] saveBytes = SynthesizeSaveBytesFromDatabase(db, templateBytes, playerId);
            WriteSaveBytes(resolvedPath, saveBytes, preserveBackup);
            return resolvedPath;
        }

        private static byte[] SynthesizeSaveBytesFromDatabase(WorldDatabase db, byte[] templateBytes, Guid targetPlayerId)
        {
            Guid player = targetPlayerId;
            if (player == Guid.Empty || !db.Players.ContainsKey(player))
            {
                player = Guid.Empty;
                foreach (Guid pid in db.Players.Keys)
                {
                    player = pid;
                    break;
                }
            }

            byte[] bootstrapRaw = db.BuildJoinBootstrapRaw(player, db.ServerTick, fullWorldExport: true);
            JoinBootstrapData bootstrap = JoinBootstrapCodec.Decode(bootstrapRaw);
            return ClientBootstrapSynthesizer.SynthesizeSaveBytes(templateBytes, bootstrap);
        }

        private static string ResolveTargetSavePath(string targetSavePath)
        {
            if (!string.IsNullOrWhiteSpace(targetSavePath))
            {
                string full = Path.GetFullPath(targetSavePath.Trim());
                if (string.IsNullOrEmpty(Path.GetFileName(full)))
                    throw new ArgumentException("Target save path must specify a file name.", nameof(targetSavePath));
                return full;
            }

            string resolved = TryResolveActiveSlotSavePath();
            if (string.IsNullOrWhiteSpace(resolved))
                throw new InvalidOperationException("No target save path provided and no valid active save slot is available.");
            return resolved;
        }

        private static string TryResolveActiveSlotSavePath()
        {
            try
            {
                return ResolveActiveSlotSavePathCore();
            }
            catch
            {
                return null;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string ResolveActiveSlotSavePathCore()
        {
            if (string.IsNullOrEmpty(UnityEngine.Application.persistentDataPath))
                return null;

            int slot = SaveSlots.currentSlot;
            if (slot < CoopSettingsLogic.MinSaveSlot || slot > CoopSettingsLogic.MaxVanillaSaveSlot)
                return null;

            return SaveSlots.GetSlotSavePath(slot);
        }

        private static void WriteSaveBytes(string outputSavePath, byte[] saveBytes, bool preserveBackup)
        {
            if (string.IsNullOrWhiteSpace(outputSavePath))
                throw new ArgumentException("Output save path must not be empty.", nameof(outputSavePath));
            if (saveBytes == null || saveBytes.Length == 0)
                throw new InvalidDataException("Synthesized save bytes must not be empty.");

            string dir = Path.GetDirectoryName(outputSavePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            AtomicSaveFile.Write(outputSavePath, s => s.Write(saveBytes, 0, saveBytes.Length), preserveBackup: preserveBackup);
        }

        private static byte[] BuildNeutralTemplateBytes(byte[] rawSourceBytes, SaveContainer source)
        {
            SaveContainer clone = ClientBootstrapSynthesizer.DeserializeOrCreateTemplate(rawSourceBytes);
            int curLen = (clone.playerCurrency != null && clone.playerCurrency.Length > 0) ? clone.playerCurrency.Length : 4;
            int repLen = (clone.playerReputation != null && clone.playerReputation.Length > 0) ? clone.playerReputation.Length : 4;
            clone.playerGold = 0;
            clone.playerCurrency = new int[curLen];
            clone.playerReputation = new int[repLen];
            if (clone.savedPrefabs != null)
                clone.savedPrefabs.RemoveAll(CoopProfile.IsPersonalBelt);

            using (var ms = new MemoryStream(4096))
            {
                new BinaryFormatter().Serialize(ms, clone);
                return ms.ToArray();
            }
        }
    }
}
