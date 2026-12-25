using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace SailwindCoop.Runtime
{
    // Semantic verification of freight ports/PortDudes and Solo-copy scene layout (Moorings,
    // GPButtonDockMooring names & world positions, SaveableObject indices, MooringSet bindings)
    // in level24. Resolves scripts by MonoScript (Assembly, Namespace, ClassName) — never whole-file SHA-256.
    internal static class NativeFreightScene
    {
        internal const string ContractDigest = "debcc47bf959fa81639834b8a92f216162381d26e4d39f5634007a7a8f886425";
        internal const string SoloCopyContractDigest = "5655fccdb14547180fcecd420642567b1a9a22a727679ebf46a8284ca9683f3f";

        private static readonly MonoScriptKey PortKey = new MonoScriptKey("Assembly-CSharp.dll", "", "Port");
        private static readonly MonoScriptKey PortDudeKey = new MonoScriptKey("Assembly-CSharp.dll", "", "PortDude");
        private static readonly MonoScriptKey MooringsKey = new MonoScriptKey("Assembly-CSharp.dll", "", "Moorings");
        private static readonly MonoScriptKey DockMooringKey = new MonoScriptKey("Assembly-CSharp.dll", "", "GPButtonDockMooring");
        private static readonly MonoScriptKey SaveableObjectKey = new MonoScriptKey("Assembly-CSharp.dll", "", "SaveableObject");
        private static readonly MonoScriptKey MooringSetKey = new MonoScriptKey("Assembly-CSharp.dll", "", "MooringSet");

        internal readonly struct Result
        {
            internal readonly string FreightDigest;
            internal readonly string SoloCopyDigest;
            internal bool FreightVerified => !string.IsNullOrEmpty(FreightDigest) &&
                string.Equals(FreightDigest, ContractDigest, StringComparison.OrdinalIgnoreCase);
            internal bool SoloCopyVerified => FreightVerified && !string.IsNullOrEmpty(SoloCopyDigest) &&
                string.Equals(SoloCopyDigest, SoloCopyContractDigest, StringComparison.OrdinalIgnoreCase);

            internal Result(string freightDigest, string soloCopyDigest)
            {
                FreightDigest = freightDigest ?? "";
                SoloCopyDigest = soloCopyDigest ?? "";
            }
        }

        internal static bool Verify(string dataPath, MonoScriptTable scripts = null)
            => Analyze(dataPath, scripts).FreightVerified;

        internal static Result Analyze(string dataPath, MonoScriptTable scripts = null)
        {
            try
            {
                var table = scripts ?? MonoScriptTable.Load(dataPath);
                using (var level = File.OpenRead(Path.Combine(dataPath, "level24")))
                    return Analyze(level, table);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
                e is InvalidDataException || e is ArgumentException || e is OverflowException)
            {
                return default;
            }
        }

        internal static string ComputeDigest(string dataPath, MonoScriptTable scripts = null)
            => Analyze(dataPath, scripts).FreightDigest;

        internal static string ComputeDigest(Stream level24, MonoScriptTable scripts)
            => Analyze(level24, scripts).FreightDigest;

        internal static Result Analyze(Stream level24, MonoScriptTable scripts)
        {
            if (scripts == null ||
                !scripts.TryResolve(PortKey, out long portScriptId) ||
                !scripts.TryResolve(PortDudeKey, out long dudeScriptId))
                return default;

            long mooringsScriptId = 0, dockScriptId = 0, saveableScriptId = 0, mooringSetScriptId = 0;
            bool hasSoloScripts =
                scripts.TryResolve(MooringsKey, out mooringsScriptId) &&
                scripts.TryResolve(DockMooringKey, out dockScriptId) &&
                scripts.TryResolve(SaveableObjectKey, out saveableScriptId) &&
                scripts.TryResolve(MooringSetKey, out mooringSetScriptId);

            var index = UnitySerializedFile.OpenByClasses(level24, new HashSet<int>
            {
                UnitySerializedFile.ClassGameObject,
                UnitySerializedFile.ClassTransform,
                UnitySerializedFile.ClassMonoBehaviour,
            });
            int ggmFileId = index.FindExternalFileId("globalgamemanagers.assets");
            if (ggmFileId <= 0) return default;

            var portsByPathId = new Dictionary<long, PortRecord>();
            var portsByIndex = new Dictionary<int, PortRecord>();
            var dudes = new List<DudeRecord>();

            var mooringsList = new List<MooringsRecord>();
            var docksByPathId = new Dictionary<long, DockRecord>();
            var saveables = new List<SaveableRecord>();
            var saveablesByGo = new Dictionary<long, int>();
            var saveablesByPathId = new HashSet<long>();
            var mooringSets = new List<MooringSetRecord>();
            bool soloSceneValid = hasSoloScripts;

            var header = new byte[28];
            foreach (var kv in index.Objects)
            {
                var obj = kv.Value;
                if (obj.Layout.Class != UnitySerializedFile.ClassMonoBehaviour) continue;
                if (!UnitySerializedFile.TryReadPrefix(level24, obj, header, 28)) continue;
                int scriptFileId = BitConverter.ToInt32(header, 16);
                if (scriptFileId != ggmFileId) continue;
                long scriptPathId = BitConverter.ToInt64(header, 20);

                if (scriptPathId == portScriptId)
                {
                    var raw = UnitySerializedFile.ReadRaw(level24, obj);
                    if (!TryParsePort(obj, raw, level24, index, out var port)) return default;
                    if (portsByIndex.ContainsKey(port.PortIndex)) return default;
                    portsByPathId[obj.PathId] = port;
                    portsByIndex[port.PortIndex] = port;
                }
                else if (scriptPathId == dudeScriptId)
                {
                    var raw = UnitySerializedFile.ReadRaw(level24, obj);
                    if (!TryParseDude(obj, raw, level24, index, out var dude)) return default;
                    dudes.Add(dude);
                }
                else if (soloSceneValid && scriptPathId == mooringsScriptId)
                {
                    var raw = UnitySerializedFile.ReadRaw(level24, obj);
                    if (!TryParseMoorings(obj, raw, out var m)) soloSceneValid = false;
                    else mooringsList.Add(m);
                }
                else if (soloSceneValid && scriptPathId == dockScriptId)
                {
                    int goFileId = BitConverter.ToInt32(header, 0);
                    long goPathId = BitConverter.ToInt64(header, 4);
                    int enabledOffset = 12;
                    if (goFileId != 0 ||
                        !UnitySerializedFile.TryReadAlignedBool(header, ref enabledOffset, out bool dockEnabled) ||
                        !TryReadGameObjectInfo(level24, index, goPathId, out string dockName, out var pos))
                        soloSceneValid = false;
                    else
                        docksByPathId[obj.PathId] = new DockRecord
                        {
                            LayoutHash = obj.Layout.Hash,
                            LayoutScript = obj.Layout.Script,
                            Enabled = dockEnabled,
                            Name = dockName,
                            WorldPos = pos,
                        };
                }
                else if (soloSceneValid && scriptPathId == saveableScriptId)
                {
                    var raw = UnitySerializedFile.ReadRaw(level24, obj);
                    if (!TryParseSaveable(obj, raw, out var s)) soloSceneValid = false;
                    else if (saveablesByGo.ContainsKey(s.GameObjectPathId)) soloSceneValid = false;
                    else
                    {
                        saveables.Add(s);
                        saveablesByGo[s.GameObjectPathId] = s.SceneIndex;
                        saveablesByPathId.Add(obj.PathId);
                    }
                }
                else if (soloSceneValid && scriptPathId == mooringSetScriptId)
                {
                    var raw = UnitySerializedFile.ReadRaw(level24, obj);
                    if (!TryParseMooringSet(obj, raw, level24, index, out var ms)) soloSceneValid = false;
                    else mooringSets.Add(ms);
                }
            }

            if (portsByIndex.Count == 0 || dudes.Count == 0) return default;

            foreach (var port in portsByIndex.Values)
            {
                port.DestinationIndices = new int[port.DestinationPathIds.Length];
                for (int i = 0; i < port.DestinationPathIds.Length; i++)
                {
                    if (!portsByPathId.TryGetValue(port.DestinationPathIds[i], out var target)) return default;
                    port.DestinationIndices[i] = target.PortIndex;
                }
            }

            foreach (var dude in dudes)
            {
                if (dude.PortFileId != 0 || !portsByPathId.TryGetValue(dude.PortPathId, out var target)) return default;
                dude.PortIndex = target.PortIndex;
            }

            string freightDigest = HashFreight(portsByIndex.Values, dudes);
            string soloCopyDigest = soloSceneValid
                ? HashSoloCopyScene(freightDigest, mooringsList, docksByPathId, saveables, saveablesByGo, saveablesByPathId, mooringSets)
                : "";
            return new Result(freightDigest, soloCopyDigest);
        }

        private static string HashFreight(IEnumerable<PortRecord> ports, List<DudeRecord> dudes)
        {
            var orderedPorts = ports.OrderBy(p => p.PortIndex).ToArray();
            var orderedDudes = dudes
                .OrderBy(d => d.PortIndex)
                .ThenBy(d => d.Enabled)
                .ThenBy(d => d.HasMissionTable)
                .ThenBy(d => d.WorldPos.X)
                .ThenBy(d => d.WorldPos.Y)
                .ThenBy(d => d.WorldPos.Z)
                .ToArray();

            using (var buffer = new MemoryStream())
            using (var w = new BinaryWriter(buffer, Encoding.UTF8, true))
            using (var sha = SHA256.Create())
            {
                w.Write("sailwind.native-freight-scene.v1");
                w.Write(orderedPorts.Length);
                foreach (var p in orderedPorts)
                {
                    w.Write(p.LayoutHash);
                    w.Write(p.LayoutScript);
                    w.Write(p.Enabled);
                    w.Write(p.PortIndex);
                    w.Write(p.HubPort);
                    w.Write(p.AlwaysUseWorldMap);
                    w.Write(p.PortName);
                    w.Write(p.Region);
                    w.Write(p.LocalMap);
                    w.Write(p.ProducedGoodCount);
                    w.Write(p.DestinationIndices.Length);
                    foreach (int dst in p.DestinationIndices) w.Write(dst);
                    w.Write(p.MissionCount);
                    w.Write(p.TeleportPlayer);
                    WriteVec3(w, p.WorldPos);
                }

                w.Write(orderedDudes.Length);
                foreach (var d in orderedDudes)
                {
                    w.Write(d.LayoutHash);
                    w.Write(d.LayoutScript);
                    w.Write(d.Enabled);
                    w.Write(d.PortIndex);
                    w.Write(d.HasMissionTable);
                    WriteVec3(w, d.WorldPos);
                }

                w.Flush();
                return BitConverter.ToString(sha.ComputeHash(buffer.ToArray())).Replace("-", "").ToLowerInvariant();
            }
        }

        private static string HashSoloCopyScene(string freightDigest, List<MooringsRecord> mooringsList,
            Dictionary<long, DockRecord> docksByPathId, List<SaveableRecord> saveables,
            Dictionary<long, int> saveablesByGo, HashSet<long> saveablesByPathId, List<MooringSetRecord> mooringSets)
        {
            if (string.IsNullOrEmpty(freightDigest) || mooringsList.Count != 1 || saveables.Count == 0 || mooringSets.Count == 0)
                return "";

            var moorings = mooringsList[0];
            using (var buffer = new MemoryStream())
            using (var w = new BinaryWriter(buffer, Encoding.UTF8, true))
            using (var sha = SHA256.Create())
            {
                w.Write("sailwind.native-solocopy-scene.v1");
                w.Write(freightDigest);
                w.Write(moorings.LayoutHash);
                w.Write(moorings.LayoutScript);
                w.Write(moorings.Enabled);
                w.Write(moorings.DockSlots.Length);
                w.Write(moorings.BoatRopeCount);
                for (int slot = 0; slot < moorings.DockSlots.Length; slot++)
                {
                    long dpid = moorings.DockSlots[slot];
                    w.Write(slot);
                    if (dpid == 0)
                    {
                        w.Write(false);
                        continue;
                    }
                    if (!docksByPathId.TryGetValue(dpid, out var dock)) return "";
                    w.Write(true);
                    w.Write(dock.LayoutHash);
                    w.Write(dock.LayoutScript);
                    w.Write(dock.Enabled);
                    w.Write(dock.Name);
                    WriteVec3(w, dock.WorldPos);
                }

                var orderedSaveables = saveables
                    .OrderBy(s => s.SceneIndex)
                    .ThenBy(s => s.Enabled)
                    .ThenBy(s => s.DontLoadPosition)
                    .ThenBy(s => s.ExtraSetting)
                    .ThenBy(s => s.ExtraValue)
                    .ThenBy(s => s.ExtraValue1)
                    .ThenBy(s => s.ExtraValue2)
                    .ThenBy(s => s.HasCustomization)
                    .ThenBy(s => s.HasLocalItems)
                    .ThenBy(s => s.HasDamage)
                    .ThenBy(s => s.HasAnchor)
                    .ToArray();
                w.Write(orderedSaveables.Length);
                foreach (var s in orderedSaveables)
                {
                    w.Write(s.LayoutHash);
                    w.Write(s.LayoutScript);
                    w.Write(s.Enabled);
                    w.Write(s.SceneIndex);
                    w.Write(s.DontLoadPosition);
                    w.Write(s.ExtraSetting);
                    w.Write(s.ExtraValue);
                    w.Write(s.ExtraValue1);
                    w.Write(s.ExtraValue2);
                    w.Write(s.HasCustomization);
                    w.Write(s.HasLocalItems);
                    w.Write(s.HasDamage);
                    w.Write(s.HasAnchor);
                }

                var resolvedSets = new List<ResolvedMooringSet>(mooringSets.Count);
                foreach (var ms in mooringSets)
                {
                    if (!saveablesByGo.TryGetValue(ms.ParentGameObjectPathId, out int parentScene)) return "";
                    for (int i = 0; i < ms.RopePathIds.Length; i++)
                        if (!saveablesByPathId.Contains(ms.RopePathIds[i])) return "";
                    resolvedSets.Add(new ResolvedMooringSet(ms, parentScene));
                }
                var orderedSets = resolvedSets
                    .OrderBy(x => x.ParentScene)
                    .ThenBy(x => x.Set.Enabled)
                    .ThenBy(x => x.Set.RopePathIds.Length)
                    .ToArray();
                w.Write(orderedSets.Length);
                foreach (var x in orderedSets)
                {
                    w.Write(x.Set.LayoutHash);
                    w.Write(x.Set.LayoutScript);
                    w.Write(x.Set.Enabled);
                    w.Write(x.ParentScene);
                    w.Write(x.Set.RopePathIds.Length);
                }

                w.Flush();
                return BitConverter.ToString(sha.ComputeHash(buffer.ToArray())).Replace("-", "").ToLowerInvariant();
            }
        }

        private static bool TryParsePort(UnitySerializedFile.Obj obj, byte[] raw, Stream level24,
            UnitySerializedFile index, out PortRecord port)
        {
            port = null;
            int offset = 0;
            if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out int goFileId, out long goPathId) || goFileId != 0)
                return false;
            if (!UnitySerializedFile.TryReadAlignedBool(raw, ref offset, out bool enabled)) return false;
            offset += 12; // m_Script (already verified)
            if (!UnitySerializedFile.TryReadAlignedString(raw, ref offset, 512, out _)) return false; // m_Name
            if (!UnitySerializedFile.TryReadInt32(raw, ref offset, out int portIndex)) return false;
            if (!UnitySerializedFile.TryReadAlignedBool(raw, ref offset, out bool hubPort)) return false;
            if (!UnitySerializedFile.TryReadAlignedBool(raw, ref offset, out bool alwaysWorld)) return false;
            if (!UnitySerializedFile.TryReadAlignedString(raw, ref offset, 512, out string portName)) return false;
            if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out _, out _)) return false; // localMapLocation
            if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out _, out _)) return false; // oceanMapLocation
            if (!UnitySerializedFile.TryReadInt32(raw, ref offset, out int region)) return false;
            if (!UnitySerializedFile.TryReadInt32(raw, ref offset, out int localMap)) return false;
            if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out _, out _)) return false; // island
            if (!UnitySerializedFile.TryReadInt32(raw, ref offset, out int producedCount) || producedCount < 0 || producedCount > 512)
                return false;
            for (int i = 0; i < producedCount; i++)
                if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out _, out _)) return false;
            if (!UnitySerializedFile.TryReadInt32(raw, ref offset, out int destCount) || destCount < 0 || destCount > 256)
                return false;
            var destPathIds = new long[destCount];
            for (int i = 0; i < destCount; i++)
            {
                if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out int dfid, out long dpid) || dfid != 0)
                    return false;
                destPathIds[i] = dpid;
            }
            if (!UnitySerializedFile.TryReadInt32(raw, ref offset, out int missionCount) || missionCount < 0 || missionCount > 256)
                return false;
            for (int i = 0; i < missionCount; i++)
                if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out _, out _)) return false;
            if (!UnitySerializedFile.TryReadAlignedBool(raw, ref offset, out bool teleportPlayer)) return false;
            if (offset != raw.Length) return false;
            if (!TryReadGameObjectInfo(level24, index, goPathId, out _, out var worldPos)) return false;

            port = new PortRecord
            {
                LayoutHash = obj.Layout.Hash,
                LayoutScript = obj.Layout.Script,
                Enabled = enabled,
                PortIndex = portIndex,
                HubPort = hubPort,
                AlwaysUseWorldMap = alwaysWorld,
                PortName = portName,
                Region = region,
                LocalMap = localMap,
                ProducedGoodCount = producedCount,
                DestinationPathIds = destPathIds,
                MissionCount = missionCount,
                TeleportPlayer = teleportPlayer,
                WorldPos = worldPos,
            };
            return true;
        }

        private static bool TryParseDude(UnitySerializedFile.Obj obj, byte[] raw, Stream level24,
            UnitySerializedFile index, out DudeRecord dude)
        {
            dude = null;
            int offset = 0;
            if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out int goFileId, out long goPathId) || goFileId != 0)
                return false;
            if (!UnitySerializedFile.TryReadAlignedBool(raw, ref offset, out bool enabled)) return false;
            offset += 12; // m_Script
            if (!UnitySerializedFile.TryReadAlignedString(raw, ref offset, 512, out _)) return false; // m_Name
            if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out int portFileId, out long portPathId)) return false;
            if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out int tableFileId, out long tablePathId)) return false;
            if (offset != raw.Length) return false;
            if (!TryReadGameObjectInfo(level24, index, goPathId, out _, out var worldPos)) return false;

            dude = new DudeRecord
            {
                LayoutHash = obj.Layout.Hash,
                LayoutScript = obj.Layout.Script,
                Enabled = enabled,
                PortFileId = portFileId,
                PortPathId = portPathId,
                HasMissionTable = tableFileId != 0 || tablePathId != 0,
                WorldPos = worldPos,
            };
            return true;
        }

        private static bool TryParseMoorings(UnitySerializedFile.Obj obj, byte[] raw, out MooringsRecord moorings)
        {
            moorings = null;
            int offset = 0;
            if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out int goFileId, out long goPathId) || goFileId != 0 || goPathId == 0)
                return false;
            if (!UnitySerializedFile.TryReadAlignedBool(raw, ref offset, out bool enabled)) return false;
            offset += 12; // m_Script
            if (!UnitySerializedFile.TryReadAlignedString(raw, ref offset, 512, out _)) return false; // m_Name
            if (!UnitySerializedFile.TryReadInt32(raw, ref offset, out int dockCount) || dockCount < 0 || dockCount > 4096)
                return false;
            var dockSlots = new long[dockCount];
            for (int i = 0; i < dockCount; i++)
            {
                if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out int dfid, out long dpid) || dfid != 0)
                    return false;
                dockSlots[i] = dpid;
            }
            if (!UnitySerializedFile.TryReadInt32(raw, ref offset, out int ropeCount) || ropeCount < 0 || ropeCount > 4096)
                return false;
            for (int i = 0; i < ropeCount; i++)
                if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out _, out _)) return false;
            if (offset != raw.Length) return false;

            moorings = new MooringsRecord
            {
                LayoutHash = obj.Layout.Hash,
                LayoutScript = obj.Layout.Script,
                Enabled = enabled,
                DockSlots = dockSlots,
                BoatRopeCount = ropeCount,
            };
            return true;
        }

        private static bool TryParseSaveable(UnitySerializedFile.Obj obj, byte[] raw, out SaveableRecord saveable)
        {
            saveable = null;
            int offset = 0;
            if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out int goFileId, out long goPathId) || goFileId != 0 || goPathId == 0)
                return false;
            if (!UnitySerializedFile.TryReadAlignedBool(raw, ref offset, out bool enabled)) return false;
            offset += 12; // m_Script
            if (!UnitySerializedFile.TryReadAlignedString(raw, ref offset, 512, out _)) return false; // m_Name
            if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out _, out _)) return false; // saveCleanable
            if (!UnitySerializedFile.TryReadInt32(raw, ref offset, out int extraCleanables) || extraCleanables < 0 || extraCleanables > 256)
                return false;
            for (int i = 0; i < extraCleanables; i++)
                if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out _, out _)) return false;
            if (!UnitySerializedFile.TryReadInt32(raw, ref offset, out int sceneIndex)) return false;
            if (!UnitySerializedFile.TryReadAlignedBool(raw, ref offset, out bool dontLoadPosition)) return false;
            if (!UnitySerializedFile.TryReadAlignedBool(raw, ref offset, out bool extraSetting)) return false;
            if (!TryReadFiniteSingle(raw, ref offset, out float ev0)) return false;
            if (!TryReadFiniteSingle(raw, ref offset, out float ev1)) return false;
            if (!TryReadFiniteSingle(raw, ref offset, out float ev2)) return false;
            if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out _, out _)) return false; // extraTexture
            if (!UnitySerializedFile.TryReadInt32(raw, ref offset, out int extraTextures) || extraTextures < 0 || extraTextures > 256)
                return false;
            for (int i = 0; i < extraTextures; i++)
                if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out _, out _)) return false;
            if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out int cFid, out long cPid)) return false;
            if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out int lFid, out long lPid)) return false;
            if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out int dFid, out long dPid)) return false;
            if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out int aFid, out long aPid)) return false;
            if (offset != raw.Length) return false;

            saveable = new SaveableRecord
            {
                LayoutHash = obj.Layout.Hash,
                LayoutScript = obj.Layout.Script,
                Enabled = enabled,
                GameObjectPathId = goPathId,
                SceneIndex = sceneIndex,
                DontLoadPosition = dontLoadPosition,
                ExtraSetting = extraSetting,
                ExtraValue = ev0,
                ExtraValue1 = ev1,
                ExtraValue2 = ev2,
                HasCustomization = cFid != 0 || cPid != 0,
                HasLocalItems = lFid != 0 || lPid != 0,
                HasDamage = dFid != 0 || dPid != 0,
                HasAnchor = aFid != 0 || aPid != 0,
            };
            return true;
        }

        private static bool TryParseMooringSet(UnitySerializedFile.Obj obj, byte[] raw, Stream level24,
            UnitySerializedFile index, out MooringSetRecord set)
        {
            set = null;
            int offset = 0;
            if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out int goFileId, out long goPathId) || goFileId != 0 || goPathId == 0)
                return false;
            if (!UnitySerializedFile.TryReadAlignedBool(raw, ref offset, out bool enabled)) return false;
            offset += 12; // m_Script
            if (!UnitySerializedFile.TryReadAlignedString(raw, ref offset, 512, out _)) return false; // m_Name
            if (!UnitySerializedFile.TryReadInt32(raw, ref offset, out int ropeCount) || ropeCount < 0 || ropeCount > 64)
                return false;
            var ropePathIds = new long[ropeCount];
            for (int i = 0; i < ropeCount; i++)
            {
                if (!UnitySerializedFile.TryReadPPtr(raw, ref offset, out int rfid, out long rpid) || rfid != 0 || rpid == 0)
                    return false;
                ropePathIds[i] = rpid;
            }
            if (offset != raw.Length) return false;
            if (!TryGetParentGameObject(level24, index, goPathId, out long parentGoPathId)) return false;

            set = new MooringSetRecord
            {
                LayoutHash = obj.Layout.Hash,
                LayoutScript = obj.Layout.Script,
                Enabled = enabled,
                ParentGameObjectPathId = parentGoPathId,
                RopePathIds = ropePathIds,
            };
            return true;
        }

        private static bool TryGetParentGameObject(Stream level24, UnitySerializedFile index,
            long gameObjectPathId, out long parentGameObjectPathId)
        {
            parentGameObjectPathId = 0;
            if (!index.TryGetObject(gameObjectPathId, out var goObj) ||
                goObj.Layout.Class != UnitySerializedFile.ClassGameObject)
                return false;
            var goRaw = UnitySerializedFile.ReadRaw(level24, goObj);
            int offset = 0;
            if (!UnitySerializedFile.TryReadInt32(goRaw, ref offset, out int compCount) || compCount < 1 || compCount > 256)
                return false;
            long transformId = 0;
            for (int i = 0; i < compCount; i++)
            {
                if (!UnitySerializedFile.TryReadPPtr(goRaw, ref offset, out int cfid, out long cpid)) return false;
                if (cfid == 0 && index.TryGetObject(cpid, out var comp) &&
                    comp.Layout.Class == UnitySerializedFile.ClassTransform)
                {
                    transformId = cpid;
                    break;
                }
            }
            if (transformId == 0 || !index.TryGetObject(transformId, out var trObj)) return false;
            var trRaw = UnitySerializedFile.ReadRaw(level24, trObj);
            int to = 52; // m_GameObject(12) + rot(16) + pos(12) + scale(12)
            if (!UnitySerializedFile.TryReadInt32(trRaw, ref to, out int childCount) || childCount < 0 || childCount > 4096)
                return false;
            to += childCount * 12;
            if (!UnitySerializedFile.TryReadPPtr(trRaw, ref to, out int ffid, out long fpid) || ffid != 0 || fpid == 0)
                return false;
            if (!index.TryGetObject(fpid, out var parentTrObj) || parentTrObj.Layout.Class != UnitySerializedFile.ClassTransform)
                return false;
            var parentTrRaw = UnitySerializedFile.ReadRaw(level24, parentTrObj);
            int pto = 0;
            if (!UnitySerializedFile.TryReadPPtr(parentTrRaw, ref pto, out int pGoFid, out long pGoPid) || pGoFid != 0 || pGoPid == 0)
                return false;
            parentGameObjectPathId = pGoPid;
            return true;
        }

        private static bool TryReadGameObjectInfo(Stream level24, UnitySerializedFile index,
            long gameObjectPathId, out string name, out Vec3 worldPos)
        {
            name = "";
            worldPos = default;
            if (!index.TryGetObject(gameObjectPathId, out var goObj) ||
                goObj.Layout.Class != UnitySerializedFile.ClassGameObject)
                return false;
            var goRaw = UnitySerializedFile.ReadRaw(level24, goObj);
            int offset = 0;
            if (!UnitySerializedFile.TryReadInt32(goRaw, ref offset, out int compCount) || compCount < 1 || compCount > 256)
                return false;
            long transformId = 0;
            for (int i = 0; i < compCount; i++)
            {
                if (!UnitySerializedFile.TryReadPPtr(goRaw, ref offset, out int cfid, out long cpid)) return false;
                if (transformId == 0 && cfid == 0 && index.TryGetObject(cpid, out var comp) &&
                    comp.Layout.Class == UnitySerializedFile.ClassTransform)
                    transformId = cpid;
            }
            if (transformId == 0) return false;
            if (!UnitySerializedFile.TryReadInt32(goRaw, ref offset, out _)) return false; // m_Layer
            if (!UnitySerializedFile.TryReadAlignedString(goRaw, ref offset, 512, out name)) return false; // m_Name

            var chain = new List<TransformData>(8);
            var visited = new HashSet<long>();
            long cur = transformId;
            while (cur != 0)
            {
                if (chain.Count >= 64 || !visited.Add(cur)) return false;
                if (!index.TryGetObject(cur, out var trObj) || trObj.Layout.Class != UnitySerializedFile.ClassTransform)
                    return false;
                var trRaw = UnitySerializedFile.ReadRaw(level24, trObj);
                int to = 12; // skip m_GameObject PPtr
                if (!TryReadQuat(trRaw, ref to, out var rot) ||
                    !TryReadVec3(trRaw, ref to, out var pos) ||
                    !TryReadVec3(trRaw, ref to, out var scl) ||
                    !UnitySerializedFile.TryReadInt32(trRaw, ref to, out int childCount) ||
                    childCount < 0 || childCount > 4096)
                    return false;
                to += childCount * 12;
                if (!UnitySerializedFile.TryReadPPtr(trRaw, ref to, out int ffid, out long fpid) || ffid != 0)
                    return false;
                chain.Add(new TransformData { Pos = pos, Rot = rot, Scale = scl });
                cur = fpid;
            }

            // Bottom-up TRS composition: exact even under non-uniform parent scale and rotation.
            var acc = chain[0].Pos;
            for (int i = 1; i < chain.Count; i++)
            {
                var parent = chain[i];
                var scaled = new Vec3(acc.X * parent.Scale.X, acc.Y * parent.Scale.Y, acc.Z * parent.Scale.Z);
                var rotated = Rotate(parent.Rot, scaled);
                acc = new Vec3(parent.Pos.X + rotated.X, parent.Pos.Y + rotated.Y, parent.Pos.Z + rotated.Z);
            }
            if (!IsFinite(acc.X) || !IsFinite(acc.Y) || !IsFinite(acc.Z)) return false;
            worldPos = new Vec3(CanonicalZero(acc.X), CanonicalZero(acc.Y), CanonicalZero(acc.Z));
            return true;
        }

        private static bool IsFinite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);
        private static float CanonicalZero(float f) => f == 0f ? 0f : f;

        private static bool TryReadFiniteSingle(byte[] raw, ref int offset, out float value)
        {
            if (!UnitySerializedFile.TryReadSingle(raw, ref offset, out value) || !IsFinite(value))
            {
                value = 0f;
                return false;
            }
            value = CanonicalZero(value);
            return true;
        }

        private static bool TryReadVec3(byte[] raw, ref int offset, out Vec3 v)
        {
            v = default;
            if (!TryReadFiniteSingle(raw, ref offset, out float x) ||
                !TryReadFiniteSingle(raw, ref offset, out float y) ||
                !TryReadFiniteSingle(raw, ref offset, out float z))
                return false;
            v = new Vec3(x, y, z);
            return true;
        }

        private static bool TryReadQuat(byte[] raw, ref int offset, out Quat q)
        {
            q = default;
            if (!TryReadFiniteSingle(raw, ref offset, out float x) ||
                !TryReadFiniteSingle(raw, ref offset, out float y) ||
                !TryReadFiniteSingle(raw, ref offset, out float z) ||
                !TryReadFiniteSingle(raw, ref offset, out float w))
                return false;
            q = new Quat(x, y, z, w);
            return true;
        }

        private static Vec3 Rotate(Quat q, Vec3 v)
        {
            float tx = 2f * (q.Y * v.Z - q.Z * v.Y);
            float ty = 2f * (q.Z * v.X - q.X * v.Z);
            float tz = 2f * (q.X * v.Y - q.Y * v.X);
            return new Vec3(
                v.X + q.W * tx + (q.Y * tz - q.Z * ty),
                v.Y + q.W * ty + (q.Z * tx - q.X * tz),
                v.Z + q.W * tz + (q.X * ty - q.Y * tx));
        }

        private static void WriteVec3(BinaryWriter w, Vec3 v)
        {
            w.Write(CanonicalZero(v.X));
            w.Write(CanonicalZero(v.Y));
            w.Write(CanonicalZero(v.Z));
        }

        private struct Vec3
        {
            internal readonly float X, Y, Z;
            internal Vec3(float x, float y, float z) { X = x; Y = y; Z = z; }
        }

        private struct Quat
        {
            internal readonly float X, Y, Z, W;
            internal Quat(float x, float y, float z, float w) { X = x; Y = y; Z = z; W = w; }
        }

        private struct TransformData
        {
            internal Vec3 Pos;
            internal Quat Rot;
            internal Vec3 Scale;
        }

        private sealed class PortRecord
        {
            internal byte[] LayoutHash, LayoutScript;
            internal bool Enabled, HubPort, AlwaysUseWorldMap, TeleportPlayer;
            internal int PortIndex, Region, LocalMap, ProducedGoodCount, MissionCount;
            internal string PortName;
            internal long[] DestinationPathIds;
            internal int[] DestinationIndices;
            internal Vec3 WorldPos;
        }

        private sealed class DudeRecord
        {
            internal byte[] LayoutHash, LayoutScript;
            internal bool Enabled, HasMissionTable;
            internal int PortFileId, PortIndex;
            internal long PortPathId;
            internal Vec3 WorldPos;
        }

        private sealed class MooringsRecord
        {
            internal byte[] LayoutHash, LayoutScript;
            internal bool Enabled;
            internal long[] DockSlots;
            internal int BoatRopeCount;
        }

        private sealed class DockRecord
        {
            internal byte[] LayoutHash, LayoutScript;
            internal bool Enabled;
            internal string Name;
            internal Vec3 WorldPos;
        }

        private sealed class SaveableRecord
        {
            internal byte[] LayoutHash, LayoutScript;
            internal bool Enabled;
            internal long GameObjectPathId;
            internal int SceneIndex;
            internal bool DontLoadPosition, ExtraSetting, HasCustomization, HasLocalItems, HasDamage, HasAnchor;
            internal float ExtraValue, ExtraValue1, ExtraValue2;
        }

        private readonly struct ResolvedMooringSet
        {
            internal readonly MooringSetRecord Set;
            internal readonly int ParentScene;
            internal ResolvedMooringSet(MooringSetRecord set, int parentScene) { Set = set; ParentScene = parentScene; }
        }

        private sealed class MooringSetRecord
        {
            internal byte[] LayoutHash, LayoutScript;
            internal bool Enabled;
            internal long ParentGameObjectPathId;
            internal long[] RopePathIds;
        }
    }
}
