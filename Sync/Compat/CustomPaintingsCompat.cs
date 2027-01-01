using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using BepInEx.Bootstrap;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Shares Custom Paintings state (fit, border, rotation, filter, original art, host random picks)
    /// and transfers content-addressed, downscaled images over Channel 3.
    /// Also attaches PaintingPicture at runtime to paintings bought live after scene load.
    /// </summary>
    internal static class CustomPaintingsCompat
    {
        public const string Guid = "com.skeptic043.sailwind.custompaintings";

        private const float AttachScanSeconds = 0.5f;
        private const float RequestTimeoutSeconds = 10f;
        private const int MaxRequestAttempts = 4;

        private const int MaxChunksPerTick = 4;
        private const int MaxConcurrentInbound = 8;
        private const int MaxResidentImages = 128;
        private const long MaxResidentImageBytes = 32L * 1024 * 1024;
        private const int MaxImageSide = 1024;
        private const int DirectCopyThresholdBytes = 200 * 1024;
        private const int MaxSourceFileBytes = 32 * 1024 * 1024;

        public static bool Ready { get => _adapterReady && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _adapterReady = value; }
        private static bool _adapterReady;

        private static bool Active => Ready && CoopBehaviour.Instance?.PlayingCoop == true &&
            SessionGateway.HasRemoteModFeature(ModFeatures.CustomPaintings);
        private static bool IsGuestWorld => Ready &&
            SessionGateway.IsBubbleMember() &&
            SessionGateway.HasRemoteModFeature(ModFeatures.CustomPaintings);
        private static bool CanReceive => Active ||
            (Ready && SessionGateway.CanReceiveModState() && SessionGateway.HasRemoteModFeature(ModFeatures.CustomPaintings));

        private static Type _pictureType;
        private static Type _fitModeType;
        private static Type _filterType;
        private static PropertyInfo _storeProp;
        private static FieldInfo _recordsField;
        private static MethodInfo _storeSet;
        private static MethodInfo _storeRemove;
        private static FieldInfo _recInstanceId;
        private static FieldInfo _recPrefabIndex;
        private static FieldInfo _recPath;
        private static PropertyInfo _recFitMode;
        private static PropertyInfo _recBg;
        private static PropertyInfo _recRot;
        private static PropertyInfo _recFilter;

        private static MethodInfo _isPainting;
        private static MethodInfo _initPicture;
        private static MethodInfo _choose;
        private static MethodInfo _chooseOriginal;
        private static PropertyInfo _picPath;
        private static PropertyInfo _picMode;
        private static PropertyInfo _picBg;
        private static PropertyInfo _picRot;
        private static PropertyInfo _picFilter;
        private static PropertyInfo _picInstanceId;
        private static PropertyInfo _picIsRandom;
        private static PropertyInfo _pickerInstance;
        private static PropertyInfo _pickerIsOpen;
        private static MethodInfo _pickerClose;
        private static FieldInfo _pickerTargets;
        private static FieldInfo _pickerButtonWidths;
        private static FieldInfo _pickerOwnedMaterials;
        private static FieldInfo _pickerHovered;
        private static PropertyInfo _randomInstance;
        private static MethodInfo _randomReset;

        private sealed class CachedImage
        {
            public string Hex;
            public byte[] Hash;
            public PaintingImageFormat Format;
            public string CachePath;
            public long WriteTicks;
            public byte[] Bytes;
        }

        private sealed class PathStamp
        {
            public long Length;
            public long WriteTicks;
            public string Hex;
            public byte[] Hash;
            public PaintingImageFormat Format;
        }

        private sealed class TrackedPainting
        {
            public PaintingStateMsg State;
            public string HashHex;
            public bool Applied;
            public bool StoreUpdated;
        }

        private sealed class OutboundTransfer
        {
            public NetPeer Target;
            public byte[] Hash;
            public string Hex;
            public PaintingImageFormat Format;
            public byte[] Bytes;
            public int NextChunk;
            public int ChunkCount;
        }

        private sealed class InboundTransfer
        {
            public string Hex;
            public PaintingImageFormat Format;
            public int TotalBytes;
            public ushort ChunkCount;
            public byte[] Buffer;
            public bool[] Received;
            public int ReceivedCount;
            public float LastActivity;
        }

        private static bool _applyingRemote;
        private static bool _dedicatedHostSeeded;
        private static float _nextAttachScan;
        private static float _nextRetryApply;
        private static int _retryCursor;

        private static readonly List<ShipItem> AttachScanScratch = new List<ShipItem>(128);

        private static readonly PaintingHotCache<CachedImage> ImagesByHash =
            new PaintingHotCache<CachedImage>(MaxResidentImages, MaxResidentImageBytes);
        // A stamp is a lookup hint, not a second owner of the encoded image bytes.
        private static readonly PaintingHotCache<PathStamp> PathCache =
            new PaintingHotCache<PathStamp>(MaxResidentImages, MaxResidentImages);
        private static readonly Dictionary<int, TrackedPainting> Paintings = new Dictionary<int, TrackedPainting>();
        private static readonly Dictionary<string, float> PendingRequests =
            new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, int> RequestAttempts =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, float> RequestRetryAfter =
            new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, InboundTransfer> InboundTransfers =
            new Dictionary<string, InboundTransfer>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<OutboundTransfer> OutboundTransfers = new List<OutboundTransfer>();
        private static readonly List<int> PendingApplyIds = new List<int>();
        private static readonly List<string> ExpiredKeys = new List<string>();
        private static CoopLog.Repeat _faults;
        private static CoopLog.Repeat _cacheFaults;

        private static string CacheDir => Path.Combine(BepInEx.Paths.CachePath, "SailwindCoop", "Paintings");

        public static void Install(Harmony harmony)
        {
            _adapterReady = false;
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info?.Instance == null)
                return;

            var pluginType = info.Instance.GetType();
            var asm = pluginType.Assembly;
            _pictureType = asm.GetType("CustomPaintings.PaintingPicture", true);
            var storeType = asm.GetType("CustomPaintings.PictureStore", true);
            var recordType = asm.GetType("CustomPaintings.PictureRecord", true);
            var randomType = asm.GetType("CustomPaintings.RandomPictures", true);
            _fitModeType = asm.GetType("CustomPaintings.FitMode", true);
            _filterType = asm.GetType("CustomPaintings.PictureFilter", true);

            _storeProp = AccessTools.Property(pluginType, "Store");
            _recordsField = AccessTools.Field(storeType, "records");
            _storeSet = AccessTools.Method(storeType, "Set");
            _storeRemove = AccessTools.Method(storeType, "Remove", new[] { typeof(int) });

            _recInstanceId = AccessTools.Field(recordType, "InstanceId");
            _recPrefabIndex = AccessTools.Field(recordType, "PrefabIndex");
            _recPath = AccessTools.Field(recordType, "Path");
            _recFitMode = AccessTools.Property(recordType, "FitMode");
            _recBg = AccessTools.Property(recordType, "BackgroundColor");
            _recRot = AccessTools.Property(recordType, "TurnDegrees");
            _recFilter = AccessTools.Property(recordType, "FilterKind");

            _isPainting = AccessTools.Method(_pictureType, "IsPainting", new[] { typeof(ShipItem) });
            _initPicture = AccessTools.Method(_pictureType, "Init", new[] { typeof(ShipItem) });
            _choose = AccessTools.Method(_pictureType, "Choose");
            _chooseOriginal = AccessTools.Method(_pictureType, "ChooseOriginal");
            _picPath = AccessTools.Property(_pictureType, "Path");
            _picMode = AccessTools.Property(_pictureType, "Mode");
            _picBg = AccessTools.Property(_pictureType, "Background");
            _picRot = AccessTools.Property(_pictureType, "Rotation");
            _picFilter = AccessTools.Property(_pictureType, "Filter");
            _picInstanceId = AccessTools.Property(_pictureType, "InstanceId");
            _picIsRandom = AccessTools.Property(_pictureType, "IsRandom");

            var setFit = AccessTools.Method(_pictureType, "SetFit");
            var chooseRandom = AccessTools.Method(_pictureType, "ChooseRandom");
            var showRandom = AccessTools.Method(_pictureType, "ShowRandom", new[] { typeof(string) });
            var stopRandom = AccessTools.Method(_pictureType, "StopRandom");
            var reqRandom = AccessTools.Method(randomType, "Request");
            var tickRandom = AccessTools.Method(randomType, "Tick");

            var pickerType = asm.GetType("CustomPaintings.PicturePicker", false);
            _pickerInstance = pickerType != null ? AccessTools.Property(pickerType, "Instance") : null;
            _pickerIsOpen = pickerType != null ? AccessTools.Property(pickerType, "IsOpen") : null;
            _pickerClose = pickerType != null ? AccessTools.Method(pickerType, "Close", Type.EmptyTypes) : null;
            _pickerTargets = pickerType != null ? AccessTools.Field(pickerType, "targets") : null;
            _pickerButtonWidths = pickerType != null ? AccessTools.Field(pickerType, "buttonWidths") : null;
            _pickerOwnedMaterials = pickerType != null ? AccessTools.Field(pickerType, "ownedMaterials") : null;
            _pickerHovered = pickerType != null ? AccessTools.Field(pickerType, "hovered") : null;
            var pickerBuild = pickerType != null ? AccessTools.Method(pickerType, "Build", Type.EmptyTypes) : null;
            _randomInstance = AccessTools.Property(randomType, "Instance");
            _randomReset = AccessTools.Method(randomType, "Reset", Type.EmptyTypes);

            if (_storeProp == null || _recordsField == null || _storeSet == null || _storeRemove == null ||
                _recInstanceId == null || _recPrefabIndex == null || _recPath == null || _recFitMode == null ||
                _recBg == null || _recRot == null || _recFilter == null ||
                _isPainting == null || _initPicture == null || _choose == null || _chooseOriginal == null ||
                _picPath == null || _picMode == null || _picBg == null || _picRot == null ||
                _picFilter == null || _picInstanceId == null ||
                setFit == null || showRandom == null || stopRandom == null || reqRandom == null || tickRandom == null)
                throw new MissingMemberException("Custom Paintings API contract changed.");

            var self = typeof(CustomPaintingsCompat);
            harmony.Patch(reqRandom, prefix: new HarmonyMethod(self, nameof(PreGuestRandom)));
            harmony.Patch(tickRandom, prefix: new HarmonyMethod(self, nameof(PreGuestRandom)));
            if (chooseRandom != null)
                harmony.Patch(chooseRandom, prefix: new HarmonyMethod(self, nameof(PreGuestRandom)));
            if (pickerBuild != null)
                harmony.Patch(pickerBuild, prefix: new HarmonyMethod(self, nameof(PrePickerBuild)));
            harmony.Patch(_choose, postfix: new HarmonyMethod(self, nameof(AfterLocalChange)));
            harmony.Patch(setFit, postfix: new HarmonyMethod(self, nameof(AfterLocalChange)));
            harmony.Patch(stopRandom, postfix: new HarmonyMethod(self, nameof(AfterLocalChange)));
            harmony.Patch(showRandom,
                prefix: new HarmonyMethod(self, nameof(PreGuestRandom)),
                postfix: new HarmonyMethod(self, nameof(AfterHostRandomPick)));
            harmony.Patch(_chooseOriginal, postfix: new HarmonyMethod(self, nameof(AfterLocalCleared)));

            _adapterReady = true;
            Plugin.Logger.LogInfo("[CustomPaintingsCompat] Ready for Custom Paintings " + info.Metadata.Version);
        }

        private static bool PreGuestRandom()
        {
            try
            {
                if (IsGuestWorld) return false;
                if (Ready && SessionGateway.IsDedicatedActive && !SessionGateway.IsBubbleLeader() &&
                    SessionGateway.HasRemoteModFeature(ModFeatures.CustomPaintings))
                    return false;
            }
            catch (Exception e) { Warn("suppress guest random painting", e); }
            return true;
        }

        private static void PrePickerBuild(object __instance)
        {
            if (__instance == null) return;
            try
            {
                _pickerHovered?.SetValue(__instance, null);
                (_pickerTargets?.GetValue(__instance) as IList)?.Clear();
                (_pickerButtonWidths?.GetValue(__instance) as IDictionary)?.Clear();
                if (_pickerOwnedMaterials?.GetValue(__instance) is IList mats)
                {
                    for (int i = 0; i < mats.Count; i++)
                        if (mats[i] is UnityEngine.Object mat && mat != null)
                            UnityEngine.Object.Destroy(mat);
                    mats.Clear();
                }
            }
            catch (Exception e) { Warn("clear stale picture picker state before rebuild", e); }
        }

        private static void AfterLocalChange(Component __instance)
        {
            try
            {
                if (_applyingRemote || !Active || __instance == null) return;
                PublishPictureFromComponent(__instance);
            }
            catch (Exception e) { Warn("publish painting change", e); }
        }

        private static void AfterHostRandomPick(Component __instance)
        {
            try
            {
                if (_applyingRemote || !SessionGateway.IsBubbleLeader() || !Active || __instance == null) return;
                PublishPictureFromComponent(__instance);
            }
            catch (Exception e) { Warn("publish random painting pick", e); }
        }

        private static void AfterLocalCleared(Component __instance)
        {
            try
            {
                if (_applyingRemote || !Active || __instance == null) return;
                var saveable = __instance.GetComponent<SaveablePrefab>();
                int instanceId = saveable != null ? saveable.instanceId : (int)_picInstanceId.GetValue(__instance, null);
                int prefabIndex = saveable != null ? saveable.prefabIndex : 0;
                if (instanceId <= 0) return;

                var msg = new PaintingStateMsg
                {
                    InstanceId = instanceId,
                    PrefabIndex = prefabIndex,
                    HasPicture = false,
                };
                Paintings[instanceId] = new TrackedPainting { State = msg, Applied = true, StoreUpdated = true };
                SessionGateway.SendMod(msg, ModFeatures.CustomPaintings, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Warn("publish cleared painting", e); }
        }

        private static void PublishPictureFromComponent(Component picture)
        {
            var saveable = picture.GetComponent<SaveablePrefab>();
            int instanceId = saveable != null ? saveable.instanceId : (int)_picInstanceId.GetValue(picture, null);
            int prefabIndex = saveable != null ? saveable.prefabIndex : 0;
            if (instanceId <= 0) return;

            string path = _picPath.GetValue(picture, null) as string;
            if (string.IsNullOrEmpty(path)) return;
            if (!TryPrepareLocalImage(path, out CachedImage image)) return;

            var msg = new PaintingStateMsg
            {
                InstanceId = instanceId,
                PrefabIndex = prefabIndex,
                HasPicture = true,
                ImageHash = CopyHash(image.Hash),
                Format = image.Format,
                FitMode = ClampFitMode((int)_picMode.GetValue(picture, null)),
                Background = ClipBg(_picBg.GetValue(picture, null) as string),
                Rotation = SnapRotation((int)_picRot.GetValue(picture, null)),
                Filter = ClampFilter((int)_picFilter.GetValue(picture, null)),
            };

            Paintings[instanceId] = new TrackedPainting { State = msg, HashHex = image.Hex, Applied = true };
            SessionGateway.SendMod(msg, ModFeatures.CustomPaintings, DeliveryMethod.ReliableOrdered);
        }

        public static void TickIdle()
        {
            if (!Ready || !GameState.playing || GameState.currentlyLoading) return;
            ScanAndAttachRuntimePaintings();
        }

        public static void Tick()
        {
            if (!Ready) return;
            ScanAndAttachRuntimePaintings();
            if (!Active) return;

            SeedEmbeddedHostPaintings();
            TickTransfers();
            RetryPendingApplies();
        }

        private static void ScanAndAttachRuntimePaintings()
        {
            float now = Time.unscaledTime;
            if (now < _nextAttachScan) return;
            _nextAttachScan = now + AttachScanSeconds;

            ShipItemRegistry.Snapshot(AttachScanScratch);
            for (int i = 0; i < AttachScanScratch.Count; i++)
            {
                var item = AttachScanScratch[i];
                if (item == null || item.GetComponent(_pictureType) != null) continue;
                EnsureAttached(item);
            }
        }

        private static Component EnsureAttached(ShipItem item)
        {
            if (item == null) return null;
            var existing = item.GetComponent(_pictureType);
            if (existing != null) return existing;
            if (!(bool)_isPainting.Invoke(null, new object[] { item })) return null;
            var added = item.gameObject.AddComponent(_pictureType);
            _initPicture.Invoke(added, new object[] { item });
            return added;
        }

        public static void OnState(PaintingStateMsg msg, NetPeer fromPeer)
        {
            try
            {
                if (!CanReceive || msg.InstanceId <= 0) return;
                if (!msg.HasPicture)
                {
                    var clearEntry = new TrackedPainting { State = msg, Applied = false };
                    Paintings[msg.InstanceId] = clearEntry;
                    ApplyState(clearEntry, null);
                    return;
                }

                string guestHex = HashToHex(msg.ImageHash);
                RequestAttempts.Remove(guestHex);
                RequestRetryAfter.Remove(guestHex);
                var entry = new TrackedPainting
                {
                    State = msg,
                    HashHex = guestHex,
                    Applied = false,
                };
                Paintings[msg.InstanceId] = entry;

                if (TryResolveCachedImage(msg.ImageHash, guestHex, msg.Format, out CachedImage localCached))
                    ApplyState(entry, localCached.CachePath);
                else
                    RequestImage(msg.ImageHash, guestHex);
            }
            catch (Exception e) { Warn("receive painting state", e); }
        }

        public static void OnImageRequest(PaintingImageRequestMsg msg, NetPeer fromPeer)
        {
            try
            {
                if (!CanReceive || fromPeer == null) return;
                string hex = HashToHex(msg.ImageHash);
                if (!TryResolveCachedImage(msg.ImageHash, hex, PaintingImageFormat.Jpg, out CachedImage image) &&
                    !TryResolveCachedImage(msg.ImageHash, hex, PaintingImageFormat.Png, out image))
                    return;
                EnqueueOutboundImage(fromPeer, image);
            }
            catch (Exception e) { Warn("handle picture request", e); }
        }

        public static void OnImageChunk(PaintingImageChunkMsg msg, NetPeer fromPeer)
        {
            try
            {
                if (!CanReceive || fromPeer == null) return;
                string hex = HashToHex(msg.ImageHash);
                if (TryResolveCachedImage(msg.ImageHash, hex, msg.Format, out _)) return;

                int expectedChunks = (msg.TotalBytes + PaintingImageChunkMsg.ChunkSize - 1) / PaintingImageChunkMsg.ChunkSize;
                if (expectedChunks != msg.ChunkCount || msg.ChunkIndex >= msg.ChunkCount) return;

                int offset = msg.ChunkIndex * PaintingImageChunkMsg.ChunkSize;
                int expectedLen = Math.Min(PaintingImageChunkMsg.ChunkSize, msg.TotalBytes - offset);
                if (expectedLen <= 0 || msg.Data == null || msg.Data.Length != expectedLen) return;

                float now = Time.unscaledTime;
                if (!InboundTransfers.TryGetValue(hex, out InboundTransfer transfer))
                {
                    PruneExpiredInbound(now);
                    if (InboundTransfers.Count >= MaxConcurrentInbound) return;
                    transfer = new InboundTransfer
                    {
                        Hex = hex,
                        Format = msg.Format,
                        TotalBytes = msg.TotalBytes,
                        ChunkCount = msg.ChunkCount,
                        Buffer = new byte[msg.TotalBytes],
                        Received = new bool[msg.ChunkCount],
                    };
                    InboundTransfers[hex] = transfer;
                }
                else if (transfer.TotalBytes != msg.TotalBytes || transfer.ChunkCount != msg.ChunkCount || transfer.Format != msg.Format)
                {
                    InboundTransfers.Remove(hex);
                    return;
                }

                transfer.LastActivity = now;
                if (!transfer.Received[msg.ChunkIndex])
                {
                    transfer.Received[msg.ChunkIndex] = true;
                    Buffer.BlockCopy(msg.Data, 0, transfer.Buffer, offset, expectedLen);
                    transfer.ReceivedCount++;
                }

                if (transfer.ReceivedCount < transfer.ChunkCount) return;

                InboundTransfers.Remove(hex);
                PendingRequests.Remove(hex);
                RequestAttempts.Remove(hex);
                RequestRetryAfter.Remove(hex);

                byte[] actualHash = ComputeSha256(transfer.Buffer);
                if (!HashesEqual(actualHash, msg.ImageHash))
                {
                    Plugin.Logger.LogWarning("[CustomPaintingsCompat] Discarded corrupted picture transfer " + hex.Substring(0, 8));
                    return;
                }

                CachedImage cached = SaveBytesToCache(actualHash, hex, transfer.Format, transfer.Buffer);
                if (cached == null) return;

                ApplyWaitingHash(hex, cached);
            }
            catch (Exception e) { Warn("receive picture chunk", e); }
        }

        private static bool TryBuildStoreRecordMessage(object rec, out PaintingStateMsg msg, out CachedImage img)
        {
            msg = null;
            img = null;
            if (rec == null) return false;
            int id = (int)_recInstanceId.GetValue(rec);
            int prefabIndex = (int)_recPrefabIndex.GetValue(rec);
            string path = _recPath.GetValue(rec) as string;
            if (id <= 0 || string.IsNullOrEmpty(path)) return false;
            if (!TryPrepareLocalImage(path, out img)) return false;

            msg = new PaintingStateMsg
            {
                InstanceId = id,
                PrefabIndex = prefabIndex,
                HasPicture = true,
                ImageHash = CopyHash(img.Hash),
                Format = img.Format,
                FitMode = ClampFitMode((int)_recFitMode.GetValue(rec, null)),
                Background = ClipBg(_recBg.GetValue(rec, null) as string),
                Rotation = SnapRotation((int)_recRot.GetValue(rec, null)),
                Filter = ClampFilter((int)_recFilter.GetValue(rec, null)),
            };
            return true;
        }

        private static void SeedEmbeddedHostPaintings()
        {
            if (_dedicatedHostSeeded) return;
            var coop = CoopBehaviour.Instance;
            if (coop?.Dedicated?.HasPublishedWorldSession != true) return;
            // In Dedicated and standard Embedded co-op slots (IsInOwnHostedBubbleWorld == false),
            // WorldServer owns the painting baseline for both leaders and members; strip stale
            // local Solo PictureStore records and unbaselined local paintings on first tick.
            if (!coop.IsInOwnHostedBubbleWorld)
            {
                _dedicatedHostSeeded = true;
                ClearUnbaselinedLocalPaintings();
                // LoadGame resets Custom Paintings' PictureStore; re-populate any cached
                // baseline records that arrived during WaitingCatchUp for unloaded boats.
                foreach (var entry in Paintings.Values)
                    entry.StoreUpdated = false;
                return;
            }
            if (!SessionGateway.IsBubbleLeader()) return;
            _dedicatedHostSeeded = true;
            try
            {
                object store = _storeProp.GetValue(null, null);
                if (store != null && _recordsField.GetValue(store) is IDictionary records)
                {
                    foreach (DictionaryEntry de in records)
                    {
                        if (!TryBuildStoreRecordMessage(de.Value, out PaintingStateMsg msg, out CachedImage img)) continue;
                        if (Paintings.ContainsKey(msg.InstanceId)) continue;
                        Paintings[msg.InstanceId] = new TrackedPainting { State = msg, HashHex = img.Hex, Applied = true };
                        SessionGateway.SendMod(msg, ModFeatures.CustomPaintings, DeliveryMethod.ReliableOrdered);
                    }
                }
                ShipItemRegistry.Snapshot(AttachScanScratch);
                for (int i = 0; i < AttachScanScratch.Count; i++)
                {
                    var item = AttachScanScratch[i];
                    if (item == null || !item.sold) continue;
                    var pic = item.GetComponent(_pictureType);
                    if (pic == null) continue;
                    var saveable = pic.GetComponent<SaveablePrefab>();
                    int instanceId = saveable != null ? saveable.instanceId : (int)_picInstanceId.GetValue(pic, null);
                    if (instanceId <= 0 || Paintings.ContainsKey(instanceId)) continue;
                    PublishPictureFromComponent(pic);
                }
            }
            catch (Exception e) { Warn("seed initial paintings", e); }
        }

        private static void ClearUnbaselinedLocalPaintings()
        {
            try
            {
                object store = _storeProp.GetValue(null, null);
                if (store != null && _recordsField.GetValue(store) is IDictionary records)
                {
                    var staleIds = new List<object>();
                    foreach (DictionaryEntry de in records)
                    {
                        int id = de.Key is int k ? k : 0;
                        if (id <= 0 || !Paintings.ContainsKey(id))
                            staleIds.Add(de.Key);
                    }
                    for (int i = 0; i < staleIds.Count; i++)
                        records.Remove(staleIds[i]);
                }

                ShipItemRegistry.Snapshot(AttachScanScratch);
                for (int i = 0; i < AttachScanScratch.Count; i++)
                {
                    var item = AttachScanScratch[i];
                    if (item == null || !item.sold) continue;
                    var pic = item.GetComponent(_pictureType);
                    if (pic == null) continue;
                    var saveable = pic.GetComponent<SaveablePrefab>();
                    int instanceId = saveable != null ? saveable.instanceId : (int)_picInstanceId.GetValue(pic, null);
                    if (instanceId <= 0 || Paintings.ContainsKey(instanceId)) continue;
                    string path = _picPath.GetValue(pic, null) as string;
                    bool isRandom = _picIsRandom != null && _picIsRandom.GetValue(pic, null) is bool r && r;
                    if (string.IsNullOrEmpty(path) && !isRandom) continue;
                    _applyingRemote = true;
                    try { _chooseOriginal.Invoke(pic, null); }
                    finally { _applyingRemote = false; }
                }
            }
            catch (Exception e) { Warn("clear unbaselined local paintings", e); }
        }

        public static void Reset()
        {
            _applyingRemote = false;
            _dedicatedHostSeeded = false;
            Paintings.Clear();
            PendingRequests.Clear();
            RequestAttempts.Clear();
            RequestRetryAfter.Clear();
            InboundTransfers.Clear();
            OutboundTransfers.Clear();
            PendingApplyIds.Clear();
            ExpiredKeys.Clear();
            ImagesByHash.Clear();
            PathCache.Clear();
            _retryCursor = 0;
            _nextRetryApply = 0f;
            if (_adapterReady) CloseModUiAndResetRandom();
        }

        private static void CloseModUiAndResetRandom()
        {
            try
            {
                if (_pickerInstance != null && _pickerClose != null)
                {
                    object picker = _pickerInstance.GetValue(null, null);
                    if (picker != null && !(picker is UnityEngine.Object puo && puo == null))
                    {
                        bool isOpen = _pickerIsOpen == null || (_pickerIsOpen.GetValue(picker, null) is bool b && b);
                        bool pendingReturn = !isOpen && GameState.wasInSettingsMenu;
                        var coop = CoopBehaviour.Instance;
                        bool liveScene = GameState.playing && !GameState.currentlyLoading && coop?.LeavingWorld != true;
                        if (isOpen)
                            _pickerClose.Invoke(picker, null);
                        // PicturePicker.Close() schedules ReturnControl() which re-locks the cursor
                        // 2 frames later; stop any pending ReturnControl() when we are closing,
                        // leaving the scene, or taking over an in-flight ReturnControl() directly.
                        if ((isOpen || pendingReturn || !liveScene) && picker is MonoBehaviour mb && mb != null)
                            mb.StopAllCoroutines();
                        if (isOpen || pendingReturn)
                        {
                            GameState.wasInSettingsMenu = false;
                            if (liveScene)
                            {
                                if (coop?.ModalOverlayOpen != true && coop?.GameMenu?.WorldMenuOpen != true)
                                    MouseLook.ToggleMouseLookAndCursor(true);
                                coop?.HostPause?.RestoreControlWhenReady();
                            }
                        }
                    }
                }
            }
            catch (Exception e) { Warn("close picture picker on reset", e); }

            try
            {
                if (_randomInstance != null && _randomReset != null)
                {
                    object rand = _randomInstance.GetValue(null, null);
                    if (rand != null && !(rand is UnityEngine.Object ruo && ruo == null))
                        _randomReset.Invoke(rand, null);
                }
            }
            catch (Exception e) { Warn("reset random pictures", e); }
        }

        private static void TickTransfers()
        {
            float now = Time.unscaledTime;
            PruneExpiredInbound(now);

            int sent = 0;
            int idx = 0;
            while (idx < OutboundTransfers.Count && sent < MaxChunksPerTick)
            {
                var xfer = OutboundTransfers[idx];
                if (!SessionGateway.IsDedicatedPlaying || xfer.Target == null ||
                    xfer.Target.ConnectionState != ConnectionState.Connected)
                {
                    OutboundTransfers.RemoveAt(idx);
                    continue;
                }

                int offset = xfer.NextChunk * PaintingImageChunkMsg.ChunkSize;
                int len = Math.Min(PaintingImageChunkMsg.ChunkSize, xfer.Bytes.Length - offset);
                var slice = new byte[len];
                Buffer.BlockCopy(xfer.Bytes, offset, slice, 0, len);

                var chunkMsg = new PaintingImageChunkMsg
                {
                    ImageHash = CopyHash(xfer.Hash),
                    Format = xfer.Format,
                    TotalBytes = xfer.Bytes.Length,
                    ChunkIndex = (ushort)xfer.NextChunk,
                    ChunkCount = (ushort)xfer.ChunkCount,
                    Data = slice,
                };
                SessionGateway.SendMod(chunkMsg, ModFeatures.CustomPaintings, DeliveryMethod.ReliableOrdered);

                xfer.NextChunk++;
                sent++;
                if (xfer.NextChunk >= xfer.ChunkCount)
                    OutboundTransfers.RemoveAt(idx);
                else
                    idx++;
            }
        }

        private static void RetryPendingApplies()
        {
            if (Paintings.Count == 0) return;
            float now = Time.unscaledTime;
            if (now < _nextRetryApply) return;
            _nextRetryApply = now + AttachScanSeconds;

            PendingApplyIds.Clear();
            foreach (var kv in Paintings)
                if (!kv.Value.Applied) PendingApplyIds.Add(kv.Key);
            if (PendingApplyIds.Count == 0) return;

            int count = PendingApplyIds.Count;
            int start = _retryCursor % count;
            _retryCursor = (start + 1) % count;

            for (int step = 0; step < count; step++)
            {
                int id = PendingApplyIds[(start + step) % count];
                if (!Paintings.TryGetValue(id, out TrackedPainting entry) || entry.Applied) continue;
                if (!entry.State.HasPicture)
                    ApplyState(entry, null);
                else if (TryResolveCachedImage(entry.State.ImageHash, entry.HashHex, entry.State.Format, out CachedImage cached))
                    ApplyState(entry, cached.CachePath);
                else
                    RequestMissingImage(entry);
            }
        }

        private static void ApplyWaitingHash(string hex, CachedImage cached)
        {
            PendingApplyIds.Clear();
            foreach (var kv in Paintings)
                if (kv.Value.State.HasPicture && string.Equals(kv.Value.HashHex, hex, StringComparison.OrdinalIgnoreCase))
                    PendingApplyIds.Add(kv.Key);

            for (int i = 0; i < PendingApplyIds.Count; i++)
            {
                if (!Paintings.TryGetValue(PendingApplyIds[i], out TrackedPainting entry)) continue;
                ApplyState(entry, cached.CachePath);
            }
        }

        private static void ApplyState(TrackedPainting tracked, string cachedPath)
        {
            PaintingStateMsg msg = tracked.State;
            if (msg == null || msg.InstanceId <= 0) return;

            ShipItem item = ItemSync.Instance?.FindByInstanceId(msg.InstanceId);
            if (item == null)
            {
                // Persist into PictureStore for unloaded/cached boat paintings once the world
                // scene is live (LoadGame resets PictureStore before HasPublishedWorldSession).
                bool sceneLive = !SessionGateway.IsDedicatedActive ||
                    CoopBehaviour.Instance?.Dedicated?.HasPublishedWorldSession == true;
                if (sceneLive && !tracked.StoreUpdated)
                {
                    UpdateStoreOnly(msg, cachedPath);
                    tracked.StoreUpdated = true;
                }
                return;
            }

            if (!item.sold) return;
            Component pic = EnsureAttached(item);
            if (pic == null) return;

            _applyingRemote = true;
            try
            {
                if (!msg.HasPicture)
                {
                    _chooseOriginal.Invoke(pic, null);
                }
                else
                {
                    object fitObj = Enum.ToObject(_fitModeType, (int)msg.FitMode);
                    object filterObj = Enum.ToObject(_filterType, (int)msg.Filter);
                    _choose.Invoke(pic, new object[]
                    {
                        cachedPath,
                        fitObj,
                        msg.Background ?? "#000000",
                        (int)msg.Rotation,
                        filterObj,
                    });
                }
                tracked.Applied = true;
            }
            finally
            {
                _applyingRemote = false;
            }
        }

        private static void UpdateStoreOnly(PaintingStateMsg msg, string cachedPath)
        {
            object store = _storeProp.GetValue(null, null);
            if (store == null) return;
            if (!msg.HasPicture)
            {
                _storeRemove.Invoke(store, new object[] { msg.InstanceId });
                return;
            }
            if (string.IsNullOrEmpty(cachedPath) || msg.PrefabIndex <= 0) return;
            object fitObj = Enum.ToObject(_fitModeType, (int)msg.FitMode);
            object filterObj = Enum.ToObject(_filterType, (int)msg.Filter);
            _storeSet.Invoke(store, new object[]
            {
                msg.InstanceId,
                msg.PrefabIndex,
                cachedPath,
                fitObj,
                msg.Background ?? "#000000",
                (int)msg.Rotation,
                null,
                null,
                0,
                filterObj,
            });
        }

        private static void RequestMissingImage(TrackedPainting entry)
        {
            if (entry?.State == null || !entry.State.HasPicture || string.IsNullOrEmpty(entry.HashHex)) return;
            RequestImage(entry.State.ImageHash, entry.HashHex);
        }

        private static void RequestImage(byte[] hash, string hex)
        {
            if (!CanReceive)
                return;
            if (!SessionGateway.IsGameplayConnected())
                return;
            if (SessionGateway.IsDedicatedActive && CoopBehaviour.Instance?.Dedicated?.HasPublishedWorldSession != true)
                return;
            float now = Time.unscaledTime;
            if (InboundTransfers.ContainsKey(hex)) return;
            PruneExpiredRequests(now);
            if (RequestAttempts.TryGetValue(hex, out int attempts) && attempts >= MaxRequestAttempts)
                return;
            if (RequestRetryAfter.TryGetValue(hex, out float retryAfter) && now < retryAfter)
                return;
            if (PendingRequests.ContainsKey(hex) || Math.Max(PendingRequests.Count, InboundTransfers.Count) >= MaxConcurrentInbound)
                return;
            PendingRequests[hex] = now;
            var req = new PaintingImageRequestMsg { ImageHash = CopyHash(hash) };
            SessionGateway.SendMod(req, ModFeatures.CustomPaintings, DeliveryMethod.ReliableOrdered);
        }

        private static void RecordRequestBackoff(string key, float now)
        {
            int tries = RequestAttempts.TryGetValue(key, out int prev) ? prev + 1 : 1;
            RequestAttempts[key] = tries;
            RequestRetryAfter[key] = now + RequestTimeoutSeconds * Math.Min(8, 1 << Math.Min(tries, 3));
        }

        private static void PruneExpiredRequests(float now)
        {
            if (PendingRequests.Count == 0) return;
            ExpiredKeys.Clear();
            foreach (var kv in PendingRequests)
                if (!InboundTransfers.ContainsKey(kv.Key) && now - kv.Value >= RequestTimeoutSeconds)
                    ExpiredKeys.Add(kv.Key);
            for (int i = 0; i < ExpiredKeys.Count; i++)
            {
                string key = ExpiredKeys[i];
                PendingRequests.Remove(key);
                RecordRequestBackoff(key, now);
            }
        }

        private static void EnqueueOutboundImage(NetPeer peer, CachedImage image)
        {
            for (int i = 0; i < OutboundTransfers.Count; i++)
            {
                var existing = OutboundTransfers[i];
                if (ReferenceEquals(existing.Target, peer) && string.Equals(existing.Hex, image.Hex, StringComparison.OrdinalIgnoreCase))
                    return;
            }
            int chunkCount = (image.Bytes.Length + PaintingImageChunkMsg.ChunkSize - 1) / PaintingImageChunkMsg.ChunkSize;
            OutboundTransfers.Add(new OutboundTransfer
            {
                Target = peer,
                Hash = CopyHash(image.Hash),
                Hex = image.Hex,
                Format = image.Format,
                Bytes = image.Bytes,
                NextChunk = 0,
                ChunkCount = chunkCount,
            });
        }

        private static void PruneExpiredInbound(float now)
        {
            if (InboundTransfers.Count == 0) return;
            ExpiredKeys.Clear();
            foreach (var kv in InboundTransfers)
                if (now - kv.Value.LastActivity > RequestTimeoutSeconds * 2f)
                    ExpiredKeys.Add(kv.Key);
            for (int i = 0; i < ExpiredKeys.Count; i++)
            {
                string key = ExpiredKeys[i];
                InboundTransfers.Remove(key);
                PendingRequests.Remove(key);
                RecordRequestBackoff(key, now);
            }
        }

        private static bool TryPrepareLocalImage(string sourcePath, out CachedImage image)
        {
            image = null;
            string fullPath;
            try { fullPath = Path.GetFullPath(sourcePath); }
            catch { return false; }

            var fi = new FileInfo(fullPath);
            if (!fi.Exists || fi.Length <= 0 || fi.Length > MaxSourceFileBytes) return false;

            if (TryGetPreparedSource(fullPath, fi, out image)) return true;

            byte[] raw = File.ReadAllBytes(fullPath);
            if (raw == null || raw.Length == 0) return false;

            string cacheDirFull = Path.GetFullPath(CacheDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            byte[] encoded = raw;
            PaintingImageFormat format = fullPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                ? PaintingImageFormat.Png : PaintingImageFormat.Jpg;
            if (!(fullPath.StartsWith(cacheDirFull, StringComparison.OrdinalIgnoreCase) && raw.Length <= PaintingImageChunkMsg.MaxImageBytes) &&
                !TryEncodeSource(fullPath, raw, out encoded, out format))
                return false;
            if (encoded == null || encoded.Length == 0 || encoded.Length > PaintingImageChunkMsg.MaxImageBytes)
                return false;

            // The chosen file may have been renamed or edited, even under CacheDir.
            // Never advertise a hash backed only by its old name or a hot cache entry.
            byte[] hash = ComputeSha256(encoded);
            image = SaveBytesToCache(hash, HashToHex(hash), format, encoded);
            if (image == null) return false;
            RememberSource(fullPath, fi, image);
            return true;
        }

        private static bool TryEncodeSource(string fullPath, byte[] raw, out byte[] encoded, out PaintingImageFormat format)
        {
            encoded = null;
            format = PaintingImageFormat.Jpg;
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                if (!ImageConversion.LoadImage(tex, raw)) return false;
                int w = tex.width, h = tex.height;
                if (w <= 0 || h <= 0) return false;

                bool isPng = fullPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
                bool isJpg = fullPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                             fullPath.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase);

                if ((isPng || isJpg) && w <= MaxImageSide && h <= MaxImageSide && raw.Length <= DirectCopyThresholdBytes)
                {
                    encoded = raw;
                    format = isPng ? PaintingImageFormat.Png : PaintingImageFormat.Jpg;
                }
                else
                {
                    encoded = EncodeResizedJpg(tex, w, h, MaxImageSide, 85);
                    if (encoded != null && encoded.Length > PaintingImageChunkMsg.MaxImageBytes)
                        encoded = EncodeResizedJpg(tex, w, h, MaxImageSide, 65);
                    if (encoded != null && encoded.Length > PaintingImageChunkMsg.MaxImageBytes)
                        encoded = EncodeResizedJpg(tex, w, h, 768, 45);
                    format = PaintingImageFormat.Jpg;
                }
            }
            finally
            {
                UnityEngine.Object.Destroy(tex);
            }

            return true;
        }

        private static bool TryGetPreparedSource(string path, FileInfo file, out CachedImage image)
        {
            image = null;
            return PathCache.TryGetValue(path, out PathStamp stamp) &&
                stamp.Length == file.Length && stamp.WriteTicks == file.LastWriteTimeUtc.Ticks &&
                TryResolveCachedImage(stamp.Hash, stamp.Hex, stamp.Format, out image);
        }

        private static void RememberSource(string path, FileInfo file, CachedImage image)
        {
            PathCache.Put(path, new PathStamp
            {
                Length = file.Length, WriteTicks = file.LastWriteTimeUtc.Ticks,
                Hex = image.Hex, Hash = image.Hash, Format = image.Format,
            }, 1);
        }

        private static byte[] EncodeResizedJpg(Texture2D source, int srcWidth, int srcHeight, int maxSide, int quality)
        {
            long longest = Math.Max(srcWidth, srcHeight);
            long side = Math.Min(longest, maxSide);
            int targetW = (int)Math.Max(4, srcWidth * side / longest / 4 * 4);
            int targetH = (int)Math.Max(4, srcHeight * side / longest / 4 * 4);

            RenderTexture prev = RenderTexture.active;
            RenderTexture step = null, final = null;
            Texture2D copy = null;
            try
            {
                Texture current = source;
                int w = srcWidth, h = srcHeight;
                while (w / 2 >= targetW && h / 2 >= targetH)
                {
                    w /= 2;
                    h /= 2;
                    var next = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                    next.filterMode = FilterMode.Bilinear;
                    Graphics.Blit(current, next);
                    if (step != null) RenderTexture.ReleaseTemporary(step);
                    current = step = next;
                }
                if (step != null && w == targetW && h == targetH)
                {
                    final = step;
                    step = null;
                }
                else
                {
                    final = RenderTexture.GetTemporary(targetW, targetH, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                    Graphics.Blit(current, final);
                }

                RenderTexture.active = final;
                copy = new Texture2D(targetW, targetH, TextureFormat.RGB24, false);
                copy.ReadPixels(new Rect(0, 0, targetW, targetH), 0, 0, false);
                copy.Apply(false, false);
                return ImageConversion.EncodeToJPG(copy, quality);
            }
            finally
            {
                RenderTexture.active = prev;
                if (step != null) RenderTexture.ReleaseTemporary(step);
                if (final != null) RenderTexture.ReleaseTemporary(final);
                if (copy != null) UnityEngine.Object.Destroy(copy);
            }
        }

        private static bool TryResolveCachedImage(byte[] hash, string hex, PaintingImageFormat format, out CachedImage image)
        {
            if (ImagesByHash.TryGetValue(hex, out image))
            {
                var file = new FileInfo(image.CachePath);
                if (file.Exists && file.Length == image.Bytes.Length && file.LastWriteTimeUtc.Ticks == image.WriteTicks)
                    return true;
                ImagesByHash.Remove(hex);
                // A manual edit can leave the old hash in the file name. Keep the edit and
                // give this still-hot frame a verified path for its own original bytes.
                image = SaveBytesToCache(image.Hash, image.Hex, image.Format, image.Bytes);
                return true;
            }

            string name = hex + ExtensionFor(format);
            return TryReadAsset(Path.Combine(CacheDir, name), hash, hex, format, out image) ||
                   TryReadAsset(Path.Combine(CacheDir, "assets-v1", name), hash, hex, format, out image);
        }

        private static bool TryReadAsset(string path, byte[] hash, string hex, PaintingImageFormat format, out CachedImage image)
        {
            image = null;
            var file = new FileInfo(path);
            if (!file.Exists || file.Length <= 0 || file.Length > PaintingImageChunkMsg.MaxImageBytes) return false;
            byte[] bytes = File.ReadAllBytes(path);
            if (!HashesEqual(ComputeSha256(bytes), hash)) return false;
            image = RememberImage(path, hash, hex, format, bytes, file.LastWriteTimeUtc.Ticks);
            return true;
        }

        private static CachedImage RememberImage(string path, byte[] hash, string hex, PaintingImageFormat format, byte[] bytes, long? writeTicks = null)
        {
            var image = new CachedImage { Hex = hex, Hash = CopyHash(hash), Format = format, CachePath = path,
                WriteTicks = writeTicks ?? File.GetLastWriteTimeUtc(path).Ticks, Bytes = bytes };
            ImagesByHash.Put(hex, image, bytes.Length);
            return image;
        }

        private static CachedImage SaveBytesToCache(byte[] hash, string hex, PaintingImageFormat format, byte[] bytes)
        {
            // These paths escape into the native mod's PictureStore and may be the only copy
            // in a different save or game process. Unlike resident byte buffers, the final
            // files are assets: there is no complete cross-save owner list on this client.
            string name = hex + ExtensionFor(format);
            string legacy = Path.Combine(CacheDir, name);
            string assets = Path.Combine(CacheDir, "assets-v1");
            string canonical = Path.Combine(assets, name);
            Directory.CreateDirectory(CacheDir);
            if (InstallAsset(legacy, bytes))
                return RememberImage(legacy, hash, hex, format, bytes);
            // A user may have edited the flat file in place. Never replace or delete
            // that artwork. Only a name collision needs the second, resolvable location.
            Directory.CreateDirectory(assets);
            if (InstallAsset(canonical, bytes))
                return RememberImage(canonical, hash, hex, format, bytes);
            throw new InvalidDataException("Both painting asset paths contain other data.");
        }

        private static bool ContainsPayload(string path, byte[] bytes)
        {
            var file = new FileInfo(path);
            return file.Exists && file.Length == bytes.Length && HashesEqual(File.ReadAllBytes(path), bytes);
        }

        private static bool InstallAsset(string path, byte[] bytes)
        {
            if (File.Exists(path)) return ContainsPayload(path, bytes);
            string scratch = path + "." + System.Guid.NewGuid().ToString("N") + ".tmp";
            bool ownsScratch = false;
            try
            {
                using (var stream = new FileStream(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownsScratch = true;
                    stream.Write(bytes, 0, bytes.Length);
                }
                try { File.Move(scratch, path); }
                catch (IOException) when (File.Exists(path)) { return ContainsPayload(path, bytes); }
                ownsScratch = false; // renamed atomically: no temporary file remains
                return true;
            }
            finally
            {
                // A concurrent client may still be writing its own temporary file.
                // Never sweep the shared directory for *.tmp or historical hash names.
                if (ownsScratch)
                    try { File.Delete(scratch); }
                    catch (Exception e) { Plugin.Logger?.ReportError("[CustomPaintingsCompat] Could not remove own temporary file", e.GetType().Name, ref _cacheFaults); }
            }
        }

        private static string ExtensionFor(PaintingImageFormat format)
            => format == PaintingImageFormat.Png ? ".png" : ".jpg";

        private static byte[] ComputeSha256(byte[] data)
        {
            using (var sha = SHA256.Create())
                return sha.ComputeHash(data);
        }

        private static string HashToHex(byte[] hash)
        {
            if (hash == null || hash.Length == 0) return "";
            var sb = new StringBuilder(hash.Length * 2);
            for (int i = 0; i < hash.Length; i++)
                sb.Append(hash[i].ToString("x2"));
            return sb.ToString();
        }

        private static bool HashesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        private static byte[] CopyHash(byte[] src)
        {
            var copy = new byte[PaintingStateMsg.HashBytes];
            if (src != null && src.Length == PaintingStateMsg.HashBytes)
                Buffer.BlockCopy(src, 0, copy, 0, PaintingStateMsg.HashBytes);
            return copy;
        }

        private static byte ClampFitMode(int value)
            => (byte)(value < 0 ? 0 : (value > 2 ? 2 : value));

        private static byte ClampFilter(int value)
            => (byte)(value < 0 ? 0 : (value > 2 ? 2 : value));

        private static short SnapRotation(int degrees)
        {
            int quarters = (int)Math.Round(degrees / 90.0) % 4;
            return (short)(((quarters + 4) % 4) * 90);
        }

        private static string ClipBg(string bg)
        {
            if (string.IsNullOrEmpty(bg)) return "#000000";
            return bg.Length <= PaintingStateMsg.MaxBackgroundChars ? bg : bg.Substring(0, PaintingStateMsg.MaxBackgroundChars);
        }

        private static void Warn(string action, Exception e)
            => Plugin.Logger.ReportError("[CustomPaintingsCompat] Could not " + action, e.InnerException ?? e, ref _faults);
    }
}
