using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        private bool HandleRadioState(RadioStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!sender.IsBubbleLeader || (sender.ModFeatures & ModFeatures.SailwindRadio) == 0 || sender.BubbleId == 0u)
                return false;

            _radioByBubble.Remove(0u);
            _radioByBubble[sender.BubbleId] = CloneRadioState(msg);
            _latestRadioBubbleId = sender.BubbleId;
            BroadcastInBubble(transport, peers, sender, ModFeatures.SailwindRadio, msg);
            return true;
        }

        private bool IsTombstonedPaintingItem(int instanceId) =>
            instanceId > 0 && _db != null &&
            _db.Items.TryGetValue((uint)instanceId, out var row) &&
            row != null && row.Placement == ItemPlacementKind.Tombstone;

        private bool PruneTombstonedPaintings()
        {
            if (_db == null || _db.Items.Count == 0)
                return false;
            bool changed = false;

            if (_paintings.Count > 0)
            {
                List<int> dead = null;
                foreach (int id in _paintings.Keys)
                {
                    if (!IsTombstonedPaintingItem(id)) continue;
                    if (dead == null) dead = new List<int>();
                    dead.Add(id);
                }
                if (dead != null)
                {
                    changed = true;
                    for (int i = 0; i < dead.Count; i++)
                    {
                        _paintings.Remove(dead[i]);
                        RemovePendingPainting(dead[i]);
                    }
                }
            }

            if (_pendingPaintingHashById.Count > 0)
            {
                List<int> deadPending = null;
                foreach (int id in _pendingPaintingHashById.Keys)
                {
                    if (!IsTombstonedPaintingItem(id)) continue;
                    if (deadPending == null) deadPending = new List<int>();
                    deadPending.Add(id);
                }
                if (deadPending != null)
                {
                    for (int i = 0; i < deadPending.Count; i++)
                        RemovePendingPainting(deadPending[i]);
                }
            }

            if (changed)
                PruneUnreferencedPaintingImages();
            return changed;
        }

        private void PruneUnreferencedPaintingImages()
        {
            if (_paintingImages.Count == 0) return;
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in _paintings.Values)
            {
                if (p.HasPicture && p.ImageHash != null && p.ImageHash.Length == PaintingImageChunkMsg.HashBytes)
                    referenced.Add(HashToHex(p.ImageHash));
            }
            for (int i = _paintingImageLru.Count - 1; i >= 0; i--)
            {
                string hex = _paintingImageLru[i];
                if (referenced.Contains(hex) || _pendingPaintingsByHash.ContainsKey(hex))
                    continue;
                _paintingImageLru.RemoveAt(i);
                if (_paintingImages.TryGetValue(hex, out StoredPaintingImage removed))
                {
                    _paintingImages.Remove(hex);
                    _paintingImageTotalBytes = Math.Max(0L, _paintingImageTotalBytes - removed.Bytes.Length);
                }
            }
        }

        private bool HasLivePendingEntry(PendingPaintingGroup group, long now)
        {
            foreach (var kv in group.Entries)
            {
                if (kv.Value.ExpiresAt <= now || IsTombstonedPaintingItem(kv.Key)) continue;
                if (_paintings.Count >= MaxEntriesPerMap && !_paintings.ContainsKey(kv.Key)) continue;
                return true;
            }
            return false;
        }

        private bool HandlePaintingState(PaintingStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.CustomPaintings) == 0 || msg.InstanceId <= 0 ||
                IsTombstonedPaintingItem(msg.InstanceId))
                return false;

            if (!msg.HasPicture)
            {
                if (_paintings.Count >= MaxEntriesPerMap && !_paintings.ContainsKey(msg.InstanceId))
                    return false;
                RemovePendingPainting(msg.InstanceId);
                _paintings[msg.InstanceId] = ClonePaintingState(msg);
                SavePaintings();
                Broadcast(transport, peers, sender.NetId, ModFeatures.CustomPaintings, msg);
                return true;
            }

            if (msg.ImageHash == null || msg.ImageHash.Length != PaintingImageChunkMsg.HashBytes)
                return false;

            string hex = HashToHex(msg.ImageHash);
            if (_paintingImages.TryGetValue(hex, out StoredPaintingImage existing))
            {
                TouchPaintingImageLru(hex);
                if (_paintings.Count >= MaxEntriesPerMap && !_paintings.ContainsKey(msg.InstanceId))
                    return false;
                RemovePendingPainting(msg.InstanceId);
                _paintings[msg.InstanceId] = ClonePaintingState(msg);
                SavePaintings();
                Broadcast(transport, peers, sender.NetId, ModFeatures.CustomPaintings, msg);
                return true;
            }

            SweepPendingPaintings(transport);
            bool alreadyPending = _pendingPaintingHashById.TryGetValue(msg.InstanceId, out string previousHash);
            if (!alreadyPending && _pendingPaintingHashById.Count >= MaxEntriesPerMap)
                return false;
            _pendingPaintingsByHash.TryGetValue(hex, out PendingPaintingGroup group);
            if (group != null && group.Entries.Count >= MaxPendingPaintingsPerHash && !group.Entries.ContainsKey(msg.InstanceId))
                return false;

            // One pending state per object. A delayed image must not undo newer changes.
            if (alreadyPending && previousHash != hex) RemovePendingPainting(msg.InstanceId);
            if (group == null)
                _pendingPaintingsByHash[hex] = group = new PendingPaintingGroup();
            long now = _paintingClockSeconds();
            // Repeated snapshots must not keep an exhausted request alive indefinitely.
            long expiresAt = group.Entries.TryGetValue(msg.InstanceId, out PendingPaintingEntry previous)
                ? previous.ExpiresAt : now + PendingPaintingLifetimeSeconds;
            group.Entries[msg.InstanceId] = new PendingPaintingEntry
            {
                State = ClonePaintingState(msg),
                SourceNetId = sender.NetId,
                SourceSessionId = sender.SessionId,
                ExpiresAt = expiresAt,
            };
            _pendingPaintingHashById[msg.InstanceId] = hex;
            RequestPendingImage(group, transport, now);
            return true;
        }

        private static long MonotonicPaintingClockSeconds()
            => System.Diagnostics.Stopwatch.GetTimestamp() / System.Diagnostics.Stopwatch.Frequency;

        private void StopPendingImage(string hex, PendingPaintingGroup group)
        {
            _inboundPaintingTransfers.Remove(hex);
            if (group.RequestedFromSessionId == 0u) return;
            group.RequestedFromNetId = 0u;
            group.RequestedFromSessionId = 0u;
            _activePaintingRequests--;
        }

        private bool RemovePendingPainting(int instanceId)
        {
            if (!_pendingPaintingHashById.TryGetValue(instanceId, out string hex)) return false;
            _pendingPaintingHashById.Remove(instanceId);
            var group = _pendingPaintingsByHash[hex];
            group.Entries.Remove(instanceId);
            if (group.Entries.Count != 0) return true;
            _pendingPaintingsByHash.Remove(hex);
            StopPendingImage(hex, group);
            return true;
        }

        private void RequestPendingImage(PendingPaintingGroup group, IWorldServerTransport transport, long now)
        {
            if (transport == null || group.RequestedFromSessionId != 0u || group.RetryAfter > now ||
                group.Requests >= MaxPaintingRequestsPerGroup || _activePaintingRequests >= MaxConcurrentInboundPaintings)
                return;

            // Prefer a source not tried yet; after that, rotate to the least-tried live source.
            PendingPaintingEntry source = null;
            int attempts = MaxPaintingRequestsPerSource;
            foreach (var entry in group.Entries.Values)
            {
                if (entry.ExpiresAt <= now || entry.SourceSessionId == 0u) continue;
                group.AttemptsBySession.TryGetValue(entry.SourceSessionId, out int tried);
                if (tried >= attempts) continue;
                source = entry;
                attempts = tried;
                if (attempts == 0) break;
            }
            if (source == null) return;

            group.AttemptsBySession[source.SourceSessionId] = attempts + 1;
            group.RequestedFromNetId = source.SourceNetId;
            group.RequestedFromSessionId = source.SourceSessionId;
            group.RetryAfter = now + PaintingRequestTimeoutSeconds;
            group.Requests++;
            _activePaintingRequests++;
            transport.SendToPeer(source.SourceSessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered,
                new PaintingImageRequestMsg { ImageHash = (byte[])source.State.ImageHash.Clone() });
        }

        private void SweepPendingPaintings(IWorldServerTransport transport, uint disconnected = 0)
        {
            if (_pendingPaintingsByHash.Count == 0) return;
            long now = _paintingClockSeconds();
            if (disconnected == 0 && now < _nextPaintingSweep) return;
            _nextPaintingSweep = now + 1;
            List<int> expired = null;
            foreach (var group in _pendingPaintingsByHash.Values)
                foreach (var item in group.Entries)
                    if (item.Value.ExpiresAt <= now || (disconnected != 0 && item.Value.SourceNetId == disconnected))
                    {
                        if (expired == null) expired = new List<int>();
                        expired.Add(item.Key);
                    }
            if (expired != null)
                foreach (int id in expired) RemovePendingPainting(id);

            foreach (var pair in _pendingPaintingsByHash)
            {
                var group = pair.Value;
                if (group.RequestedFromSessionId == 0u) continue;
                bool sourceLeft = disconnected != 0 && group.RequestedFromNetId == disconnected;
                if (!sourceLeft && group.RetryAfter > now) continue;
                StopPendingImage(pair.Key, group);
                if (sourceLeft) group.RetryAfter = now;
            }

            // Give waiting images a first opportunity before retrying previously requested images.
            if (transport == null) return;
            for (int pass = 0; pass < 2 && _activePaintingRequests < MaxConcurrentInboundPaintings; pass++)
            {
                foreach (var group in _pendingPaintingsByHash.Values)
                {
                    if ((group.Requests == 0) != (pass == 0)) continue;
                    RequestPendingImage(group, transport, now);
                    if (_activePaintingRequests >= MaxConcurrentInboundPaintings) break;
                }
            }
        }

        private bool HandlePaintingImageRequest(PaintingImageRequestMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport)
        {
            if ((sender.ModFeatures & ModFeatures.CustomPaintings) == 0 || msg.ImageHash == null ||
                msg.ImageHash.Length != PaintingImageChunkMsg.HashBytes || transport == null || sender.SessionId == 0u)
                return false;

            string hex = HashToHex(msg.ImageHash);
            if (!_paintingImages.TryGetValue(hex, out StoredPaintingImage img) || img.Bytes == null || img.Bytes.Length == 0)
                return true;

            TouchPaintingImageLru(hex);
            int chunkCount = (img.Bytes.Length + PaintingImageChunkMsg.ChunkSize - 1) / PaintingImageChunkMsg.ChunkSize;
            for (int c = 0; c < chunkCount; c++)
            {
                int offset = c * PaintingImageChunkMsg.ChunkSize;
                int len = Math.Min(PaintingImageChunkMsg.ChunkSize, img.Bytes.Length - offset);
                var data = new byte[len];
                Buffer.BlockCopy(img.Bytes, offset, data, 0, len);
                transport.SendToPeer(sender.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, new PaintingImageChunkMsg
                {
                    ImageHash = (byte[])img.Hash.Clone(),
                    Format = img.Format,
                    TotalBytes = img.Bytes.Length,
                    ChunkIndex = (ushort)c,
                    ChunkCount = (ushort)chunkCount,
                    Data = data,
                });
            }
            return true;
        }

        private bool HandlePaintingImageChunk(PaintingImageChunkMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.CustomPaintings) == 0 || msg.ImageHash == null ||
                msg.ImageHash.Length != PaintingImageChunkMsg.HashBytes || msg.TotalBytes < 1 ||
                msg.TotalBytes > PaintingImageChunkMsg.MaxImageBytes || msg.ChunkCount < 1 ||
                msg.ChunkCount > PaintingImageChunkMsg.MaxChunks || msg.ChunkIndex >= msg.ChunkCount)
                return false;

            int expectedChunks = (msg.TotalBytes + PaintingImageChunkMsg.ChunkSize - 1) / PaintingImageChunkMsg.ChunkSize;
            if (expectedChunks != msg.ChunkCount) return false;
            int offset = msg.ChunkIndex * PaintingImageChunkMsg.ChunkSize;
            int expectedLen = Math.Min(PaintingImageChunkMsg.ChunkSize, msg.TotalBytes - offset);
            if (expectedLen <= 0 || msg.Data == null || msg.Data.Length != expectedLen) return false;

            string hex = HashToHex(msg.ImageHash);
            if (_paintingImages.ContainsKey(hex))
            {
                TouchPaintingImageLru(hex);
                PromotePendingPaintings(hex, transport, peers);
                return true;
            }

            long now = _paintingClockSeconds();
            if (!_pendingPaintingsByHash.TryGetValue(hex, out PendingPaintingGroup pending) ||
                pending.RequestedFromSessionId == 0u || pending.RequestedFromSessionId != sender.SessionId ||
                pending.RequestedFromNetId != sender.NetId || pending.RetryAfter <= now)
                return false;

            if (!_inboundPaintingTransfers.TryGetValue(hex, out InboundPaintingTransfer transfer))
            {
                transfer = new InboundPaintingTransfer
                {
                    Format = msg.Format,
                    TotalBytes = msg.TotalBytes,
                    ChunkCount = msg.ChunkCount,
                    Buffer = new byte[msg.TotalBytes],
                    Received = new bool[msg.ChunkCount],
                };
                _inboundPaintingTransfers[hex] = transfer;
            }
            else if (transfer.TotalBytes != msg.TotalBytes || transfer.ChunkCount != msg.ChunkCount || transfer.Format != msg.Format)
            {
                StopPendingImage(hex, pending);
                return false;
            }

            if (!transfer.Received[msg.ChunkIndex])
            {
                transfer.Received[msg.ChunkIndex] = true;
                Buffer.BlockCopy(msg.Data, 0, transfer.Buffer, offset, expectedLen);
                transfer.ReceivedCount++;
                pending.RetryAfter = now + PaintingRequestTimeoutSeconds;
            }

            if (transfer.ReceivedCount < transfer.ChunkCount)
                return true;

            StopPendingImage(hex, pending);
            byte[] actualHash = ComputeSha256(transfer.Buffer);
            if (!HashesEqual(actualHash, msg.ImageHash))
                return false;

            if (!HasLivePendingEntry(pending, now))
            {
                _pendingPaintingsByHash.Remove(hex);
                foreach (int id in pending.Entries.Keys)
                    _pendingPaintingHashById.Remove(id);
                return false;
            }

            StorePaintingImage(new StoredPaintingImage
            {
                Hex = hex,
                Hash = actualHash,
                Format = transfer.Format,
                Bytes = transfer.Buffer,
            }, save: false);
            PromotePendingPaintings(hex, transport, peers, now);
            return true;
        }

        private void PromotePendingPaintings(string hex, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers, long? nowOverride = null)
        {
            if (!_pendingPaintingsByHash.TryGetValue(hex, out PendingPaintingGroup group))
                return;
            _pendingPaintingsByHash.Remove(hex);
            StopPendingImage(hex, group);
            bool any = false;
            long now = nowOverride ?? _paintingClockSeconds();
            foreach (var kv in group.Entries)
            {
                _pendingPaintingHashById.Remove(kv.Key);
                if (kv.Value.ExpiresAt <= now || IsTombstonedPaintingItem(kv.Key)) continue;
                if (_paintings.Count >= MaxEntriesPerMap && !_paintings.ContainsKey(kv.Key))
                    continue;
                _paintings[kv.Key] = kv.Value.State;
                any = true;
                Broadcast(transport, peers, kv.Value.SourceNetId, ModFeatures.CustomPaintings, kv.Value.State);
            }
            if (any) SavePaintings();
        }

        private void StorePaintingImage(StoredPaintingImage image, bool save = true)
        {
            if (_paintingImages.TryGetValue(image.Hex, out StoredPaintingImage existing))
            {
                _paintingImageTotalBytes -= existing.Bytes.Length;
                _paintingImageLru.Remove(image.Hex);
            }
            _paintingImages[image.Hex] = image;
            _paintingImageTotalBytes += image.Bytes.Length;
            _paintingImageLru.Add(image.Hex);
            EnforcePaintingImageBudget(protectedHex: image.Hex);
            if (save) SavePaintings();
        }

        private void TouchPaintingImageLru(string hex)
        {
            if (_paintingImageLru.Remove(hex))
                _paintingImageLru.Add(hex);
        }

        private void EnforcePaintingImageBudget(string protectedHex)
        {
            while ((_paintingImages.Count > MaxStoredPaintingImages || _paintingImageTotalBytes > MaxStoredPaintingTotalBytes) &&
                   _paintingImageLru.Count > 0)
            {
                int evictIdx = -1;
                for (int i = 0; i < _paintingImageLru.Count; i++)
                {
                    if (!string.Equals(_paintingImageLru[i], protectedHex, StringComparison.OrdinalIgnoreCase))
                    {
                        evictIdx = i;
                        break;
                    }
                }
                if (evictIdx < 0) break;
                string victim = _paintingImageLru[evictIdx];
                _paintingImageLru.RemoveAt(evictIdx);
                if (_paintingImages.TryGetValue(victim, out StoredPaintingImage removed))
                {
                    _paintingImages.Remove(victim);
                    _paintingImageTotalBytes = Math.Max(0L, _paintingImageTotalBytes - removed.Bytes.Length);
                }
            }
        }



        private static byte[] ComputeSha256(byte[] data)
        {
            using (var sha = SHA256.Create())
                return sha.ComputeHash(data);
        }

        private static string HashToHex(byte[] hash)
        {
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

        // Relay helpers


        private void SavePaintings()
        {
            PruneTombstonedPaintings();
            WriteSidecar(SidecarPaintings, w =>
            {
                w.Write(_paintings.Count);
                var writer = new NetDataWriter();
                foreach (var p in _paintings.Values)
                {
                    writer.Reset();
                    p.Serialize(writer);
                    w.Write(writer.Length);
                    w.Write(writer.Data, 0, writer.Length);
                }

                var referencedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in _paintings.Values)
                {
                    if (p.HasPicture && p.ImageHash != null && p.ImageHash.Length == PaintingImageChunkMsg.HashBytes)
                        referencedHashes.Add(HashToHex(p.ImageHash));
                }
                var toSave = new List<StoredPaintingImage>();
                foreach (string hex in _paintingImageLru)
                {
                    if (referencedHashes.Contains(hex) && _paintingImages.TryGetValue(hex, out StoredPaintingImage img))
                        toSave.Add(img);
                }
                w.Write(toSave.Count);
                for (int i = 0; i < toSave.Count; i++)
                {
                    StoredPaintingImage img = toSave[i];
                    w.Write(img.Hash.Length);
                    w.Write(img.Hash, 0, img.Hash.Length);
                    w.Write((byte)img.Format);
                    w.Write(img.Bytes.Length);
                    w.Write(img.Bytes, 0, img.Bytes.Length);
                }
            });
        }

        private void LoadPaintings() => ReadSidecar(SidecarPaintings, r =>
        {
            try
            {
                int stateCount = ReadBoundedCount(r, MaxEntriesPerMap);
                for (int i = 0; i < stateCount; i++)
                {
                    int len = ReadBoundedCount(r, 1024);
                    byte[] bytes = r.ReadBytes(len);
                    if (bytes.Length != len)
                        throw new EndOfStreamException("Truncated painting state entry.");
                    var msg = new PaintingStateMsg();
                    msg.Deserialize(new NetDataReader(bytes));
                    if (msg.InstanceId > 0 && !IsTombstonedPaintingItem(msg.InstanceId))
                        _paintings[msg.InstanceId] = msg;
                }
                int imageCount = ReadBoundedCount(r, MaxStoredPaintingImages);
                for (int i = 0; i < imageCount; i++)
                {
                    int hashLen = ReadBoundedCount(r, PaintingImageChunkMsg.HashBytes);
                    if (hashLen != PaintingImageChunkMsg.HashBytes)
                        throw new InvalidDataException("Invalid painting hash length.");
                    byte[] hash = r.ReadBytes(hashLen);
                    if (hash.Length != hashLen)
                        throw new EndOfStreamException("Truncated painting hash.");
                    byte fmtByte = r.ReadByte();
                    if (fmtByte > (byte)PaintingImageFormat.Png)
                        throw new InvalidDataException("Invalid painting image format.");
                    PaintingImageFormat fmt = (PaintingImageFormat)fmtByte;
                    int dataLen = ReadBoundedCount(r, PaintingImageChunkMsg.MaxImageBytes);
                    if (dataLen < 1)
                        throw new InvalidDataException("Empty painting image payload.");
                    byte[] data = r.ReadBytes(dataLen);
                    if (data.Length != dataLen)
                        throw new EndOfStreamException("Truncated painting image payload.");
                    byte[] actualHash = ComputeSha256(data);
                    if (!HashesEqual(actualHash, hash))
                        continue;
                    string hex = HashToHex(hash);
                    if (!_paintingImages.ContainsKey(hex))
                    {
                        _paintingImages[hex] = new StoredPaintingImage
                        {
                            Hex = hex,
                            Hash = hash,
                            Format = fmt,
                            Bytes = data,
                        };
                        _paintingImageTotalBytes += data.Length;
                        _paintingImageLru.Add(hex);
                    }
                }
            }
            finally
            {
                PruneUnreferencedPaintingImages();
                EnforcePaintingImageBudget(protectedHex: null);
            }
        });

        private static RadioStateMsg CloneRadioState(RadioStateMsg src)
        {
            var devices = new RadioDeviceEntry[src.Devices != null ? src.Devices.Length : 0];
            for (int i = 0; i < devices.Length; i++)
            {
                RadioDeviceEntry d = src.Devices[i];
                devices[i] = new RadioDeviceEntry
                {
                    InstanceId = d.InstanceId,
                    Flags = d.Flags,
                    Volume = d.Volume,
                    LocalVolume = d.LocalVolume,
                    Bass = d.Bass,
                    StackedKinds = d.StackedKinds != null ? (byte[])d.StackedKinds.Clone() : Array.Empty<byte>(),
                };
            }
            return new RadioStateMsg
            {
                ActiveRadioId = src.ActiveRadioId,
                Title = src.Title ?? "",
                Artist = src.Artist ?? "",
                Album = src.Album ?? "",
                Devices = devices,
            };
        }

        private static PaintingStateMsg ClonePaintingState(PaintingStateMsg src) => new PaintingStateMsg
        {
            InstanceId = src.InstanceId,
            PrefabIndex = src.PrefabIndex,
            HasPicture = src.HasPicture,
            ImageHash = src.ImageHash != null ? (byte[])src.ImageHash.Clone() : Array.Empty<byte>(),
            Format = src.Format,
            FitMode = src.FitMode,
            Background = src.Background ?? "",
            Rotation = src.Rotation,
            Filter = src.Filter,
        };

        // Small pure helpers


    }
}
