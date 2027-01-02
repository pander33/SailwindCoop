using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Server-side validation, prefab filtering, sidecar marking, WAL serialization and application
    /// for one-time 0.14.x guest character imports during a player's first spawn in a world.
    /// </summary>
    public static class LegacyCharacterImport
    {
        public const string SidecarPrefix = "legacy.character.v1.";
        private const byte MarkerVersion = 1;
        private const byte WalPayloadVersion = 1;

        public static string SidecarKey(Guid playerId)
            => SidecarPrefix + playerId.ToString("N");

        public static bool IsReservedSidecar(string key)
            => key != null && key.StartsWith(SidecarPrefix, StringComparison.OrdinalIgnoreCase);

        public static bool HasImported(WorldDatabase db, Guid playerId)
            => db != null && playerId != Guid.Empty && db.Sidecars.ContainsKey(SidecarKey(playerId));

        public static bool IsKnownVanillaPrefab(int prefabIndex)
            => prefabIndex > 0 && (PortableItemCatalog103.ItemType(prefabIndex) != null || prefabIndex == 59 || prefabIndex == 169);

        public static bool IsKnownPrefab(int prefabIndex, ItemCatalogService itemCatalog, Func<int, bool> isExtraKnownPrefab = null)
        {
            if (prefabIndex <= 0) return false;
            // A catalog entry is a display/stock definition, not an attestation of native Kemy slots.
            if (KemyNavigationWire.IsPrefab(prefabIndex)) return isExtraKnownPrefab?.Invoke(prefabIndex) == true;
            if (IsKnownVanillaPrefab(prefabIndex)) return true;
            if (itemCatalog != null && itemCatalog.TryGetItem(prefabIndex, out _)) return true;
            return isExtraKnownPrefab != null && isExtraKnownPrefab(prefabIndex);
        }

        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        public static bool Validate(LegacyCharacterImportDto dto, out string error)
        {
            error = "";
            if (dto == null) { error = "Missing legacy character payload."; return false; }
            if (dto.ProfileDigest == null || dto.ProfileDigest.Length != LegacyCharacterImportDto.DigestBytes)
            {
                error = "Invalid profile digest.";
                return false;
            }
            if (dto.Currencies == null || dto.Currencies.Length != LegacyCharacterImportDto.CurrencyCount)
            {
                error = "Invalid currencies array.";
                return false;
            }
            if (dto.CurrentCurrency >= LegacyCharacterImportDto.CurrencyCount)
            {
                error = "Invalid current currency.";
                return false;
            }
            if (dto.Reputation != null && dto.Reputation.Length > LegacyCharacterImportDto.MaxReputationCount)
            {
                error = "Invalid reputation length.";
                return false;
            }
            if (!IsFinite(dto.Food) || !IsFinite(dto.FoodDebt) || !IsFinite(dto.Water) ||
                !IsFinite(dto.Sleep) || !IsFinite(dto.SleepDebt) || !IsFinite(dto.Vitamins) ||
                !IsFinite(dto.Protein) || !IsFinite(dto.Alcohol) ||
                !IsFinite(dto.TobaccoWhite) || !IsFinite(dto.TobaccoGreen) ||
                !IsFinite(dto.TobaccoBlack) || !IsFinite(dto.TobaccoBrown))
            {
                error = "Non-finite character needs or tobacco value.";
                return false;
            }
            if (dto.BeltItems != null)
            {
                if (dto.BeltItems.Length > LegacyCharacterImportDto.MaxBeltItems)
                {
                    error = "Too many belt items.";
                    return false;
                }
                int seenSlots = 0;
                for (int i = 0; i < dto.BeltItems.Length; i++)
                {
                    LegacyBeltItemDto item = dto.BeltItems[i];
                    if (item == null || item.Slot >= LegacyCharacterImportDto.MaxBeltItems)
                    {
                        error = "Invalid belt slot.";
                        return false;
                    }
                    int bit = 1 << item.Slot;
                    if ((seenSlots & bit) != 0)
                    {
                        error = "Duplicate belt slot.";
                        return false;
                    }
                    seenSlots |= bit;
                    if (item.PrefabIndex <= 0 || item.DaysInStorage < 0)
                    {
                        error = "Invalid belt item prefab or storage age.";
                        return false;
                    }
                    if (!IsFinite(item.Health) || !IsFinite(item.Amount))
                    {
                        error = "Non-finite belt item health or amount.";
                        return false;
                    }
                    if (item.ExtraValues == null || item.ExtraValues.Length != LegacyBeltItemDto.ExtraCount)
                    {
                        error = "Invalid belt item extra values.";
                        return false;
                    }
                    for (int e = 0; e < LegacyBeltItemDto.ExtraCount; e++)
                    {
                        if (!IsFinite(item.ExtraValues[e]))
                        {
                            error = "Non-finite belt item extra value.";
                            return false;
                        }
                    }
                }
            }
            return true;
        }

        public static byte[] EncodeMarker(byte[] profileDigest, string worldId)
        {
            if (profileDigest == null || profileDigest.Length != LegacyCharacterImportDto.DigestBytes)
                throw new InvalidDataException("Invalid profile digest for legacy import marker.");
            byte[] worldBytes = Encoding.UTF8.GetBytes(worldId ?? "");
            if (worldBytes.Length > 256)
                throw new InvalidDataException("WorldId too long for legacy import marker.");
            using var ms = new MemoryStream(1 + LegacyCharacterImportDto.DigestBytes + 2 + worldBytes.Length);
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(MarkerVersion);
            bw.Write(profileDigest, 0, LegacyCharacterImportDto.DigestBytes);
            bw.Write((ushort)worldBytes.Length);
            bw.Write(worldBytes);
            return ms.ToArray();
        }

        public static bool TryDecodeMarker(byte[] raw, out byte[] profileDigest, out string worldId)
        {
            profileDigest = null;
            worldId = "";
            if (raw == null || raw.Length < 1 + LegacyCharacterImportDto.DigestBytes + 2)
                return false;
            try
            {
                using var ms = new MemoryStream(raw, writable: false);
                using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
                if (br.ReadByte() != MarkerVersion) return false;
                byte[] digest = br.ReadBytes(LegacyCharacterImportDto.DigestBytes);
                if (digest.Length != LegacyCharacterImportDto.DigestBytes) return false;
                ushort worldLen = br.ReadUInt16();
                if (worldLen > 256 || ms.Length - ms.Position != worldLen) return false;
                string wid = Encoding.UTF8.GetString(br.ReadBytes(worldLen));
                profileDigest = digest;
                worldId = wid;
                return true;
            }
            catch
            {
                return false;
            }
        }

        // Purely prepares ItemRecords with fresh ids peeked sequentially without mutating db.
        internal static bool TryPrepareBeltItems(
            WorldDatabase db,
            Guid playerId,
            LegacyCharacterImportDto dto,
            Vector3 spawnPos,
            Quaternion spawnRot,
            SupportAnchorKind supportKind,
            Guid supportVesselId,
            string sceneKey,
            long nowUtcMs,
            ItemCatalogService itemCatalog,
            Func<int, bool> isExtraKnownPrefab,
            out List<ItemRecord> prepared)
        {
            prepared = new List<ItemRecord>(LegacyCharacterImportDto.MaxBeltItems);
            if (dto.BeltItems == null || dto.BeltItems.Length == 0)
                return true;

            uint nextId = db.NextItemId == 0 ? 1u : db.NextItemId;
            var usedIds = new HashSet<uint>();
            var sorted = new List<LegacyBeltItemDto>(dto.BeltItems);
            sorted.Sort((a, b) => a.Slot.CompareTo(b.Slot));

            for (int i = 0; i < sorted.Count; i++)
            {
                LegacyBeltItemDto src = sorted[i];
                if (src == null) continue;
                if (!db.AllowsPrefab(src.PrefabIndex) &&
                    !(KemyNavigationWire.IsPrefab(src.PrefabIndex) && isExtraKnownPrefab?.Invoke(src.PrefabIndex) == true))
                    return false;
                if (!IsKnownPrefab(src.PrefabIndex, itemCatalog, isExtraKnownPrefab))
                    continue;
                if (CoopGuideScrollPolicy.IsGuide(src.PrefabIndex, src.Amount))
                    continue;

                while (nextId == 0 || db.Items.ContainsKey(nextId) || !usedIds.Add(nextId))
                {
                    if (nextId >= int.MaxValue) return false;
                    nextId++;
                }
                if (nextId > int.MaxValue) return false;

                prepared.Add(new ItemRecord
                {
                    ItemId = nextId,
                    PrefabIndex = src.PrefabIndex,
                    OwnerPlayerId = playerId,
                    OwnerCrewId = Guid.Empty,
                    AccessMode = ItemAccessMode.Personal,
                    MissionIndex = -1,
                    IsSold = src.IsSold,
                    DaysInStorage = src.DaysInStorage,
                    Placement = ItemPlacementKind.PlayerBelt,
                    VesselId = Guid.Empty,
                    ParentItemId = 0u,
                    HolderPlayerId = playerId,
                    SlotKey = src.Slot,
                    SceneKey = "",
                    LocalPos = spawnPos,
                    LocalRot = spawnRot,
                    Nailed = src.IsNailed,
                    Health = src.Health,
                    Amount = src.Amount,
                    ExtraValues = (float[])src.ExtraValues.Clone(),
                    LastConfirmedKind = supportKind,
                    LastConfirmedVesselId = supportVesselId,
                    LastConfirmedSceneKey = sceneKey ?? "",
                    LastConfirmedPos = spawnPos,
                    LastConfirmedRot = spawnRot,
                    LastTickUtcMs = nowUtcMs,
                });
                nextId++;
            }
            return true;
        }

        internal static void WriteWalPayload(BinaryWriter bw, LegacyCharacterImportDto dto, string worldId, IReadOnlyList<ItemRecord> beltItems)
        {
            bw.Write(WalPayloadVersion);
            bw.Write(dto.ProfileDigest, 0, LegacyCharacterImportDto.DigestBytes);
            bw.Write(worldId ?? "");
            for (int i = 0; i < LegacyCharacterImportDto.CurrencyCount; i++)
                bw.Write(dto.Currencies[i]);
            bw.Write(dto.CurrentCurrency);
            int[] rep = dto.Reputation ?? Array.Empty<int>();
            bw.Write((byte)rep.Length);
            for (int i = 0; i < rep.Length; i++)
                bw.Write(rep[i]);
            bw.Write(dto.Food);
            bw.Write(dto.FoodDebt);
            bw.Write(dto.Water);
            bw.Write(dto.Sleep);
            bw.Write(dto.SleepDebt);
            bw.Write(dto.Vitamins);
            bw.Write(dto.Protein);
            bw.Write(dto.Alcohol);
            bw.Write(dto.TobaccoWhite);
            bw.Write(dto.TobaccoGreen);
            bw.Write(dto.TobaccoBlack);
            bw.Write(dto.TobaccoBrown);
            int count = beltItems?.Count ?? 0;
            bw.Write((byte)count);
            for (int i = 0; i < count; i++)
                WorldDatabase.WriteItem(bw, beltItems[i], 7);
        }

        internal static void ReadWalPayload(BinaryReader br, out LegacyCharacterImportDto dto, out string worldId, out List<ItemRecord> beltItems)
        {
            byte version = br.ReadByte();
            if (version != WalPayloadVersion)
                throw new InvalidDataException("Unsupported legacy character import WAL version.");
            byte[] digest = br.ReadBytes(LegacyCharacterImportDto.DigestBytes);
            if (digest.Length != LegacyCharacterImportDto.DigestBytes)
                throw new InvalidDataException("Truncated legacy character digest in WAL.");
            worldId = br.ReadString();
            var cur = new int[LegacyCharacterImportDto.CurrencyCount];
            for (int i = 0; i < LegacyCharacterImportDto.CurrencyCount; i++) cur[i] = br.ReadInt32();
            byte currentCur = br.ReadByte();
            byte repLen = br.ReadByte();
            if (repLen > LegacyCharacterImportDto.MaxReputationCount)
                throw new InvalidDataException("Invalid legacy reputation length in WAL.");
            var rep = repLen == 0 ? Array.Empty<int>() : new int[repLen];
            for (int i = 0; i < repLen; i++) rep[i] = br.ReadInt32();

            dto = new LegacyCharacterImportDto
            {
                ProfileDigest = digest,
                Currencies = cur,
                CurrentCurrency = currentCur,
                Reputation = rep,
                Food = br.ReadSingle(),
                FoodDebt = br.ReadSingle(),
                Water = br.ReadSingle(),
                Sleep = br.ReadSingle(),
                SleepDebt = br.ReadSingle(),
                Vitamins = br.ReadSingle(),
                Protein = br.ReadSingle(),
                Alcohol = br.ReadSingle(),
                TobaccoWhite = br.ReadSingle(),
                TobaccoGreen = br.ReadSingle(),
                TobaccoBlack = br.ReadSingle(),
                TobaccoBrown = br.ReadSingle(),
            };
            if (!Validate(dto, out string err))
                throw new InvalidDataException("Invalid legacy character WAL record: " + err);

            byte beltCount = br.ReadByte();
            if (beltCount > LegacyCharacterImportDto.MaxBeltItems)
                throw new InvalidDataException("Invalid legacy belt item count in WAL.");
            beltItems = new List<ItemRecord>(beltCount);
            for (int i = 0; i < beltCount; i++)
                beltItems.Add(WorldDatabase.ReadItem(br, 7));
        }

        internal static void ApplyToPlayer(
            WorldDatabase db,
            PlayerRecord pr,
            LegacyCharacterImportDto dto,
            IReadOnlyList<ItemRecord> beltItems,
            byte[] markerBytes,
            bool isSingle)
        {
            if (db == null || pr == null || dto == null) return;
            pr.CurrentCurrency = Math.Max(0, Math.Min(3, (int)dto.CurrentCurrency));
            pr.Reputation = new int[8];
            if (dto.Reputation != null)
                Array.Copy(dto.Reputation, pr.Reputation, Math.Min(pr.Reputation.Length, dto.Reputation.Length));
            pr.Food = dto.Food;
            pr.FoodDebt = dto.FoodDebt;
            pr.Water = dto.Water;
            pr.Sleep = dto.Sleep;
            pr.SleepDebt = dto.SleepDebt;
            pr.Vitamins = dto.Vitamins;
            pr.Protein = dto.Protein;
            pr.Alcohol = dto.Alcohol;
            pr.Tobacco = dto.TobaccoWhite;
            pr.TobaccoGreen = dto.TobaccoGreen;
            pr.TobaccoBlack = dto.TobaccoBlack;
            pr.TobaccoBrown = dto.TobaccoBrown;

            if (isSingle)
            {
                pr.Currencies = new int[4];
                pr.PersonalReserve = (int[])dto.Currencies.Clone();
            }

            if (pr.BeltItemIds == null || pr.BeltItemIds.Length != 5)
                pr.BeltItemIds = new uint[5];
            if (beltItems != null)
            {
                for (int i = 0; i < beltItems.Count; i++)
                {
                    ItemRecord item = beltItems[i];
                    if (item == null || item.ItemId == 0 || item.SlotKey >= 5) continue;
                    db.Items[item.ItemId] = item;
                    if (item.ItemId >= db.NextItemId)
                        db.NextItemId = item.ItemId + 1u;
                    pr.BeltItemIds[item.SlotKey] = item.ItemId;
                }
            }

            if (markerBytes != null && markerBytes.Length > 0)
                db.Sidecars[SidecarKey(pr.PlayerId)] = markerBytes;
        }
    }
}
