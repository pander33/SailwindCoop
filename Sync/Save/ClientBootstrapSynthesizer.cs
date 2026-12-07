using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization.Formatters.Binary;
using System.Text;
using BepInEx;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;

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

        public string TemplatePathFor(string sha256)
        {
            string safe = SanitizeSha(sha256);
            return Path.Combine(CacheRootDir, safe + ".save");
        }

        public bool HasCachedTemplate(string sha256, out byte[] bytes)
        {
            bytes = null;
            if (string.IsNullOrEmpty(sha256)) return false;
            string path = TemplatePathFor(sha256);
            if (!File.Exists(path)) return false;
            try
            {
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
                if (!string.Equals(sentCachedSha, _expectedTemplateSha, StringComparison.OrdinalIgnoreCase))
                {
                    send(new TemplateRequestMsg
                    {
                        TemplateSha256 = _expectedTemplateSha,
                        ResumeChunkIndex = -1,
                    }, DeliveryMethod.ReliableOrdered);
                }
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
            if (msg == null || msg.ChunkIndex < 0) return;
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
                return false;
            }

            byte[] packed = new byte[_bootstrapTotalBytes];
            int offset = 0;
            for (int i = 0; i < _bootstrapChunkCount; i++)
            {
                if (!_bootstrapChunks.TryGetValue(i, out byte[] chunk) || offset + chunk.Length > packed.Length)
                {
                    LastError = "Invalid bootstrap chunk #" + i;
                    return false;
                }
                Buffer.BlockCopy(chunk, 0, packed, offset, chunk.Length);
                offset += chunk.Length;
            }
            _bootstrapChunks.Clear();

            byte[] raw = packed.Length < _bootstrapRawBytes
                ? SaveCompression.Unpack(packed, _bootstrapRawBytes)
                : packed;

            if (Crc32.Compute(raw) != _bootstrapCrc32)
            {
                LastError = "Bootstrap CRC-32 mismatch";
                return false;
            }

            JoinBootstrapData decoded = JoinBootstrapCodec.Decode(raw);
            LastBootstrap = decoded;

            byte[] synthesized = SynthesizeSaveBytes(_cachedTemplateBytes, decoded);
            try
            {
                int slot = CoopSettingsLogic.ClampSaveSlot(coopSlot);
                string slotPath = SaveSlots.GetSlotSavePath(slot);
                AtomicSaveFile.Write(slotPath, s => s.Write(synthesized, 0, synthesized.Length));
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Bootstrap] Slot staging skipped (non-game test or IO error): " + e.Message);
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

        public static SaveContainer SynthesizeSaveContainer(byte[] templateBytes, JoinBootstrapData bootstrap)
        {
            SaveContainer container = DeserializeOrCreateTemplate(templateBytes);
            if (bootstrap == null) return container;

            container.day = bootstrap.GameDay;
            container.time = bootstrap.TimeOfDay;

            PlayerRecord player = bootstrap.Player ?? new PlayerRecord();
            container.playerGold = 0;
            container.playerCurrency = (int[])(player.Currencies ?? new int[4]).Clone();
            container.currentCurrency = player.CurrentCurrency;
            container.playerReputation = (int[])(player.Reputation ?? new int[8]).Clone();
            container.food = player.Food;
            container.water = player.Water;
            container.sleep = player.Sleep;
            container.vitamins = player.Vitamins;
            container.protein = player.Protein;
            container.alcohol = player.Alcohol;

            var vesselSceneMap = new Dictionary<Guid, int>();
            if (container.savedObjects != null)
            {
                for (int i = 0; i < bootstrap.Vessels.Count && i < container.savedObjects.Count; i++)
                {
                    VesselRecord vr = bootstrap.Vessels[i];
                    SaveObjectData obj = container.savedObjects[i];
                    if (obj == null) continue;
                    obj.position = vr.RealPos;
                    obj.rotation = vr.Rot;
                    vesselSceneMap[vr.VesselId] = obj.sceneIndex;
                }
            }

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
            using (var ms = new MemoryStream(4096))
            {
                new BinaryFormatter().Serialize(ms, container);
                return ms.ToArray();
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
                                return sc;
                        }
                    }
                    catch { }
                }
            }

            return new SaveContainer
            {
                savedObjects = new List<SaveObjectData>(),
                savedPrefabs = new List<SavePrefabData>(),
                modData = new Dictionary<string, string>(),
            };
        }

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
