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

            _radioByBubble[sender.BubbleId] = CloneRadioState(msg);
            _latestRadioBubbleId = sender.BubbleId;
            BroadcastInBubble(transport, peers, sender, ModFeatures.SailwindRadio, msg);
            return true;
        }

        private bool HandlePaintingState(PaintingStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.CustomPaintings) == 0 || msg.InstanceId <= 0)
                return false;

            if (!msg.HasPicture)
            {
                if (_paintings.Count >= MaxEntriesPerMap && !_paintings.ContainsKey(msg.InstanceId))
                    return false;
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
                _paintings[msg.InstanceId] = ClonePaintingState(msg);
                SavePaintings();
                Broadcast(transport, peers, sender.NetId, ModFeatures.CustomPaintings, msg);
                return true;
            }

            if (!_pendingPaintingsByHash.TryGetValue(hex, out Dictionary<int, PendingPaintingEntry> pendingMap))
            {
                if (_pendingPaintingsByHash.Count >= MaxEntriesPerMap)
                    return false;
                pendingMap = new Dictionary<int, PendingPaintingEntry>();
                _pendingPaintingsByHash[hex] = pendingMap;
            }
            pendingMap[msg.InstanceId] = new PendingPaintingEntry
            {
                State = ClonePaintingState(msg),
                SourceNetId = sender.NetId,
            };

            if (!_inboundPaintingTransfers.ContainsKey(hex) && transport != null && sender.SessionId != 0u)
            {
                transport.SendToPeer(sender.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered,
                    new PaintingImageRequestMsg { ImageHash = (byte[])msg.ImageHash.Clone() });
            }
            return true;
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

            if (!_inboundPaintingTransfers.TryGetValue(hex, out InboundPaintingTransfer transfer))
            {
                if (_inboundPaintingTransfers.Count >= MaxConcurrentInboundPaintings)
                    EvictOldestInboundPaintingTransfer();
                transfer = new InboundPaintingTransfer
                {
                    Hex = hex,
                    Format = msg.Format,
                    TotalBytes = msg.TotalBytes,
                    ChunkCount = msg.ChunkCount,
                    Buffer = new byte[msg.TotalBytes],
                    Received = new bool[msg.ChunkCount],
                    Sequence = ++_paintingTransferSeq,
                };
                _inboundPaintingTransfers[hex] = transfer;
            }
            else if (transfer.TotalBytes != msg.TotalBytes || transfer.ChunkCount != msg.ChunkCount || transfer.Format != msg.Format)
            {
                _inboundPaintingTransfers.Remove(hex);
                return false;
            }

            transfer.Sequence = ++_paintingTransferSeq;
            if (!transfer.Received[msg.ChunkIndex])
            {
                transfer.Received[msg.ChunkIndex] = true;
                Buffer.BlockCopy(msg.Data, 0, transfer.Buffer, offset, expectedLen);
                transfer.ReceivedCount++;
            }

            if (transfer.ReceivedCount < transfer.ChunkCount)
                return true;

            _inboundPaintingTransfers.Remove(hex);
            byte[] actualHash = ComputeSha256(transfer.Buffer);
            if (!HashesEqual(actualHash, msg.ImageHash))
                return false;

            StorePaintingImage(new StoredPaintingImage
            {
                Hex = hex,
                Hash = actualHash,
                Format = transfer.Format,
                Bytes = transfer.Buffer,
            });
            PromotePendingPaintings(hex, transport, peers);
            return true;
        }

        private void PromotePendingPaintings(string hex, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!_pendingPaintingsByHash.TryGetValue(hex, out Dictionary<int, PendingPaintingEntry> pendingMap))
                return;
            _pendingPaintingsByHash.Remove(hex);
            bool any = false;
            foreach (var kv in pendingMap)
            {
                if (_paintings.Count >= MaxEntriesPerMap && !_paintings.ContainsKey(kv.Key))
                    continue;
                _paintings[kv.Key] = kv.Value.State;
                any = true;
                Broadcast(transport, peers, kv.Value.SourceNetId, ModFeatures.CustomPaintings, kv.Value.State);
            }
            if (any) SavePaintings();
        }

        private void StorePaintingImage(StoredPaintingImage image)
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
            SavePaintings();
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

        private void EvictOldestInboundPaintingTransfer()
        {
            string oldestKey = null;
            long oldestSeq = long.MaxValue;
            foreach (var kv in _inboundPaintingTransfers)
            {
                if (kv.Value.Sequence < oldestSeq)
                {
                    oldestSeq = kv.Value.Sequence;
                    oldestKey = kv.Key;
                }
            }
            if (oldestKey != null) _inboundPaintingTransfers.Remove(oldestKey);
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


        private void SavePaintings() => WriteSidecar(SidecarPaintings, w =>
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

        private void LoadPaintings() => ReadSidecar(SidecarPaintings, r =>
        {
            int stateCount = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < stateCount; i++)
            {
                int len = ReadBoundedCount(r, 1024);
                byte[] bytes = r.ReadBytes(len);
                var msg = new PaintingStateMsg();
                msg.Deserialize(new NetDataReader(bytes));
                if (msg.InstanceId > 0)
                    _paintings[msg.InstanceId] = msg;
            }
            int imageCount = ReadBoundedCount(r, MaxStoredPaintingImages);
            for (int i = 0; i < imageCount; i++)
            {
                int hashLen = ReadBoundedCount(r, PaintingImageChunkMsg.HashBytes);
                if (hashLen != PaintingImageChunkMsg.HashBytes)
                    throw new InvalidDataException("Invalid painting hash length.");
                byte[] hash = r.ReadBytes(hashLen);
                PaintingImageFormat fmt = (PaintingImageFormat)r.ReadByte();
                int dataLen = ReadBoundedCount(r, PaintingImageChunkMsg.MaxImageBytes);
                if (dataLen < 1)
                    throw new InvalidDataException("Empty painting image payload.");
                byte[] data = r.ReadBytes(dataLen);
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
