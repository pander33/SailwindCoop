using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private const string EphemeralWorldSidecarKey = "world_ephemeral";
        private const uint EphemeralWorldSidecarV1 = 0x45504831u; // EPH1
        private const int MaxEphemeralShop = 256;
        private const int MaxEphemeralForage = 8192;
        private const int MaxEphemeralDoors = ushort.MaxValue + 1;
        private const int MaxEphemeralBytes = 16 + MaxEphemeralShop * 20 + MaxEphemeralForage * 12 + MaxEphemeralDoors * 3;
        private bool _preserveUnknownEphemeralVersion;

        private void SaveEphemeralWorldSidecar()
        {
            if (_preserveUnknownEphemeralVersion) return;
            long logicMs = CurrentLogicMs();
            PruneRecentShopTaken(logicMs);
            double gameHours = ModStateStore.TotalGameHours(Database.GameDay, Database.TimeOfDay);
            var forage = _forageRespawnHours.Where(p => p.Value > gameHours).OrderBy(p => p.Key).ToArray();
            if (_recentShopTaken.Count == 0 && forage.Length == 0 && _houseDoorStates.Count == 0)
            {
                Database.Sidecars.Remove(EphemeralWorldSidecarKey);
                return;
            }

            using (var stream = new MemoryStream(16 + _recentShopTaken.Count * 20 + forage.Length * 12 + _houseDoorStates.Count * 3))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(EphemeralWorldSidecarV1);
                // Oldest first: the same order used for eviction on overflow.
                writer.Write(_recentShopTaken.Count);
                foreach (var shop in _recentShopTaken)
                {
                    writer.Write((int)Math.Min(ShopTakenMsg.RespawnMs, shop.ExpiresAtLogicMs - logicMs));
                    writer.Write(shop.PrefabIndex);
                    writer.Write(shop.Pos.x);
                    writer.Write(shop.Pos.y);
                    writer.Write(shop.Pos.z);
                }
                writer.Write(forage.Length);
                foreach (var spot in forage)
                {
                    writer.Write(spot.Key);
                    writer.Write(spot.Value);
                }
                writer.Write(_houseDoorStates.Count);
                foreach (var door in _houseDoorStates.OrderBy(p => p.Key))
                {
                    writer.Write(door.Key);
                    writer.Write((byte)(door.Value ? 1 : 0));
                }
                writer.Flush();
                Database.Sidecars[EphemeralWorldSidecarKey] = stream.ToArray();
            }
        }

        private void LoadEphemeralWorldSidecar()
        {
            if (!Database.Sidecars.TryGetValue(EphemeralWorldSidecarKey, out byte[] bytes) ||
                bytes == null || bytes.Length < sizeof(uint))
                return;

            try
            {
                using (var stream = new MemoryStream(bytes, writable: false))
                using (var reader = new BinaryReader(stream))
                {
                    if (reader.ReadUInt32() != EphemeralWorldSidecarV1)
                    {
                        // Ignore a newer optional format without destroying it on a later save.
                        _preserveUnknownEphemeralVersion = true;
                        return;
                    }
                    if (bytes.Length > MaxEphemeralBytes) return;
                    long logicMs = CurrentLogicMs();
                    double gameHours = ModStateStore.TotalGameHours(Database.GameDay, Database.TimeOfDay);
                    int shopCount = ReadEphemeralCount(reader, MaxEphemeralShop, 20);
                    var shop = new List<RecentShopTakenEntry>(shopCount);
                    for (int i = 0; i < shopCount; i++)
                    {
                        int remaining = reader.ReadInt32();
                        int prefab = reader.ReadInt32();
                        var pos = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                        if (remaining <= 0 || remaining > ShopTakenMsg.RespawnMs || !IsFiniteInternal(pos))
                            return;
                        shop.Add(new RecentShopTakenEntry { ExpiresAtLogicMs = logicMs + remaining, PrefabIndex = prefab, Pos = pos });
                    }

                    int forageCount = ReadEphemeralCount(reader, MaxEphemeralForage, 12);
                    var forage = new Dictionary<int, double>(forageCount);
                    int previousSpot = 0;
                    for (int i = 0; i < forageCount; i++)
                    {
                        int index = reader.ReadInt32();
                        double until = reader.ReadDouble();
                        if ((i > 0 && index <= previousSpot) || double.IsNaN(until) || double.IsNegativeInfinity(until))
                            return;
                        previousSpot = index;
                        if (until > gameHours)
                            forage.Add(index, until);
                    }

                    int doorCount = ReadEphemeralCount(reader, MaxEphemeralDoors, 3);
                    var doors = new Dictionary<ushort, bool>(doorCount);
                    int previousDoor = -1;
                    for (int i = 0; i < doorCount; i++)
                    {
                        ushort index = reader.ReadUInt16();
                        byte open = reader.ReadByte();
                        if (index <= previousDoor || open > 1)
                            return;
                        previousDoor = index;
                        doors.Add(index, open == 1);
                    }
                    if (stream.Position != stream.Length) return;

                    // Publish only after the whole bounded blob has been validated.
                    _recentShopTaken.AddRange(shop);
                    foreach (var spot in forage) _forageRespawnHours.Add(spot.Key, spot.Value);
                    foreach (var door in doors) _houseDoorStates.Add(door.Key, door.Value);
                }
            }
            catch (IOException)
            {
                // Older or damaged optional state must not prevent a valid world from loading.
            }
        }

        private static int ReadEphemeralCount(BinaryReader reader, int maxCount, int entryLength)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > maxCount || (long)count * entryLength > reader.BaseStream.Length - reader.BaseStream.Position)
                throw new EndOfStreamException("Invalid ephemeral sidecar length.");
            return count;
        }
    }
}
