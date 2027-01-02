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
        // Separate from the optional, prunable ephemeral state. An empty set of active timers
        // is not a request to import the old neutral template again.
        private const string ForageSeedMarker = "world_forage_seed_v1";

        // A single, exact world-baseline flag contains no item identity. Keep the
        // proof validation in its owner so other subsystems never need a prefix allowlist.
        internal static bool IsForageSeedMetadata(string key, byte[] payload) =>
            key == ForageSeedMarker && payload?.Length == 1 && payload[0] == 1;
        private const uint EphemeralWorldSidecarV1 = 0x45504831u; // EPH1
        private const int MaxEphemeralShop = 256;
        private const int MaxEphemeralForage = 8192;
        private const int MaxEphemeralDoors = ushort.MaxValue + 1;
        private const int MaxEphemeralBytes = 16 + MaxEphemeralShop * 20 + MaxEphemeralForage * 12 + MaxEphemeralDoors * 3;
        private bool _preserveUnreadableEphemeralSidecar;
        private bool _forageMigrationDeferred, _ephemeralCapacityWarning;

        private static bool HasEphemeralSidecarRoom(WorldDatabase db, int additional)
        {
            // The normal checkpoint capture also materializes the Mod API store after
            // the ephemeral callback. Leave its slot available for legacy/raw inputs.
            int modApi = db.Sidecars.ContainsKey(ModStateStore.SidecarKey) ? 0 : 1;
            return CheckpointWriter.HasSidecarRoom(db, additional + modApi);
        }

        private void SaveEphemeralWorldSidecar() => SaveEphemeralWorldSidecarTo(Database);

        private void SaveEphemeralWorldSidecarTo(WorldDatabase target, bool requireCompleteForExport = false)
        {
            if (_preserveUnreadableEphemeralSidecar) return;
            if (_forageMigrationDeferred)
            {
                // A full pack cannot record the migration proof. Keep the old source and
                // exact EPH1 evidence (including expired rows) together until a cold reopen
                // with space can represent both. Do not silently publish an incomplete slot.
                if (requireCompleteForExport)
                    throw new InvalidDataException("World forage migration is deferred by checkpoint capacity. Free sidecar space and restart before exporting the solo save.");
                WarnEphemeralCapacity("[Save] Legacy forage migration deferred: the checkpoint has no room for its state and proof. Existing source and ephemeral sidecars are preserved; temporary shop, forage and door updates are not durable until space is freed and the world reopened.");
                return;
            }
            long logicMs = CurrentLogicMs();
            PruneRecentShopTaken(logicMs);
            double gameHours = ModStateStore.TotalGameHours(target.GameDay, target.TimeOfDay);
            var forage = _forageRespawnHours.Where(p => p.Value > gameHours).OrderBy(p => p.Key).ToArray();
            if (_recentShopTaken.Count == 0 && forage.Length == 0 && _houseDoorStates.Count == 0)
            {
                target.Sidecars.Remove(EphemeralWorldSidecarKey);
                return;
            }

            if (!target.Sidecars.ContainsKey(EphemeralWorldSidecarKey) && !HasEphemeralSidecarRoom(target, 1))
            {
                // This new optional row cannot fit without discarding other durable data.
                // Keep gameplay state in memory and leave ordinary checkpoints usable.
                if (requireCompleteForExport)
                    throw new InvalidDataException("World forage state cannot fit into the full checkpoint. The vanilla save was not replaced.");
                WarnEphemeralCapacity("[Save] Checkpoint sidecar capacity is full; new shop, forage and door state is only in memory until a slot is freed.");
                return;
            }
            _ephemeralCapacityWarning = false;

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
                target.Sidecars[EphemeralWorldSidecarKey] = stream.ToArray();
            }
        }

        private void WarnEphemeralCapacity(string message)
        {
            // Startup may load the world before a log sink is attached; let the
            // first ordinary checkpoint report the warning in that case.
            if (_ephemeralCapacityWarning || LogSink == null) return;
            EmitLog(message);
            _ephemeralCapacityWarning = true;
        }

        private bool LoadEphemeralWorldSidecar()
        {
            Database.Sidecars.TryGetValue(EphemeralWorldSidecarKey, out byte[] bytes);
            if (!TryDecodeEphemeral(bytes, CurrentLogicMs(), out var shop, out var forage, out var doors))
            {
                // Neither a newer format nor a damaged body is an authoritative empty
                // record. Preserve the bytes on both checkpoints and detached exports.
                _preserveUnreadableEphemeralSidecar = true;
                return false;
            }

            // Before the seed marker existed, imports retained their native cooldowns in the
            // neutral template. Existing server records are newer evidence, even expired rows.
            bool migrated = false;
            if (!Database.Sidecars.ContainsKey(ForageSeedMarker) &&
                TryReadNativeForageBaseline(Checkpoints.TemplateBytes, out var baseline))
            {
                int additional = Database.Sidecars.ContainsKey(EphemeralWorldSidecarKey) ? 1 : 2;
                int missing = baseline.Keys.Count(index => !forage.ContainsKey(index));
                bool fits = missing <= MaxEphemeralForage - forage.Count &&
                    HasEphemeralSidecarRoom(Database, additional);
                if (fits)
                {
                    Database.Sidecars[ForageSeedMarker] = new byte[] { 1 };
                    migrated = baseline.Count != 0;
                }
                else if (baseline.Count != 0)
                {
                    _forageMigrationDeferred = true;
                    WarnEphemeralCapacity("[Save] Legacy forage migration deferred: the checkpoint has no room for its state and proof. Existing source and ephemeral sidecars are preserved; temporary shop, forage and door updates are not durable until space is freed and the world reopened.");
                }
                // A proven empty template can establish the same baseline again without
                // allocating a marker, leaving the last available slot for actual state.
                foreach (var spot in baseline)
                {
                    if (forage.Count >= MaxEphemeralForage) break;
                    if (!forage.ContainsKey(spot.Key)) forage.Add(spot.Key, spot.Value);
                }
            }

            double gameHours = ModStateStore.TotalGameHours(Database.GameDay, Database.TimeOfDay);
            int secretDays = Config?.SecretItemRespawnDays ?? 0;
            // Publish only after the whole bounded blob has been validated.
            _recentShopTaken.AddRange(shop);
            foreach (var spot in forage)
            {
                double until = spot.Value;
                if (double.IsPositiveInfinity(until) && secretDays > 0 && !_forageMigrationDeferred)
                {
                    until = gameHours + secretDays * 24.0;
                    migrated = true; // persist a converted permanent timer before the game becomes available
                }
                if (until > gameHours)
                    _forageRespawnHours.Add(spot.Key, until);
            }
            foreach (var door in doors) _houseDoorStates.Add(door.Key, door.Value);
            return migrated;
        }

        // Raw absolute timers, including expired entries. Both startup and native export
        // use the same bounded decoder, rather than deserializing the game on the server.
        private static bool TryDecodeEphemeral(byte[] bytes, long logicMs,
            out List<RecentShopTakenEntry> shop, out Dictionary<int, double> forage,
            out Dictionary<ushort, bool> doors)
        {
            shop = new List<RecentShopTakenEntry>();
            forage = new Dictionary<int, double>();
            doors = new Dictionary<ushort, bool>();
            if (bytes == null) return true;
            if (bytes.Length < sizeof(uint) || bytes.Length > MaxEphemeralBytes) return false;
            try
            {
                using var stream = new MemoryStream(bytes, writable: false);
                using var reader = new BinaryReader(stream);
                if (reader.ReadUInt32() != EphemeralWorldSidecarV1) return false;
                int shopCount = ReadEphemeralCount(reader, MaxEphemeralShop, 20);
                shop.Capacity = shopCount;
                for (int i = 0; i < shopCount; i++)
                {
                    int remaining = reader.ReadInt32();
                    int prefab = reader.ReadInt32();
                    var pos = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                    if (remaining <= 0 || remaining > ShopTakenMsg.RespawnMs || !IsFiniteInternal(pos))
                        return false;
                    shop.Add(new RecentShopTakenEntry { ExpiresAtLogicMs = logicMs + remaining, PrefabIndex = prefab, Pos = pos });
                }

                int forageCount = ReadEphemeralCount(reader, MaxEphemeralForage, 12);
                int previousSpot = 0;
                for (int i = 0; i < forageCount; i++)
                {
                    int index = reader.ReadInt32();
                    double until = reader.ReadDouble();
                    if (index < 0 || (i > 0 && index <= previousSpot) ||
                        double.IsNaN(until) || double.IsNegativeInfinity(until))
                        return false;
                    previousSpot = index;
                    forage.Add(index, until);
                }

                int doorCount = ReadEphemeralCount(reader, MaxEphemeralDoors, 3);
                int previousDoor = -1;
                for (int i = 0; i < doorCount; i++)
                {
                    ushort index = reader.ReadUInt16();
                    byte open = reader.ReadByte();
                    if (index <= previousDoor || open > 1) return false;
                    previousDoor = index;
                    doors.Add(index, open == 1);
                }
                return stream.Position == stream.Length;
            }
            catch (IOException)
            {
                // Older or damaged optional state must not prevent a valid world from loading.
                return false;
            }
        }

        private static int ReadEphemeralCount(BinaryReader reader, int maxCount, int entryLength)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > maxCount || (long)count * entryLength > reader.BaseStream.Length - reader.BaseStream.Position)
                throw new EndOfStreamException("Invalid ephemeral sidecar length.");
            return count;
        }

        // Vanilla ItemSpawners.cooldowns uses -5f for unused slots, <= 0.1f for >300 m polling,
        // > 0.1f for active forage timers, and -999f (<= -10f) for taken one-time/secret spots.
        private static void MergeNativeForage(Dictionary<int, double> forage, float[] cooldowns, double sourceHours)
        {
            if (cooldowns == null) return;
            for (int i = 0; i < cooldowns.Length && forage.Count < MaxEphemeralForage; i++)
            {
                if (forage.ContainsKey(i)) continue;
                float cd = cooldowns[i];
                if (float.IsNaN(cd) || float.IsInfinity(cd)) continue;
                if (cd <= -10f)
                    forage.Add(i, double.PositiveInfinity);
                else if (cd > 0.1f && cd <= ServerConfig.MaxSecretItemRespawnDays * 24f)
                    forage.Add(i, sourceHours + cd);
            }
        }

        private static bool TryReadNativeForageBaseline(byte[] template, out Dictionary<int, double> baseline)
        {
            baseline = new Dictionary<int, double>();
            if (CheckpointWriter.IsBlankNeutralTemplate(template)) return true;
            if (!VanillaSaveImporter.TryParse(template, out var source, out _) || !source.HasReadableForageBaseline)
                return false;
            MergeNativeForage(baseline, source.ItemSpawnerCooldowns, ModStateStore.TotalGameHours(source.GameDay, source.TimeOfDay));
            return true;
        }

        internal static void SeedForageIntoEphemeralSidecar(WorldDatabase db, float[] itemSpawnerCooldowns)
        {
            if (db == null || db.Sidecars.ContainsKey(ForageSeedMarker) ||
                db.Sidecars.ContainsKey(EphemeralWorldSidecarKey)) return;
            var forage = new Dictionary<int, double>();
            MergeNativeForage(forage, itemSpawnerCooldowns, ModStateStore.TotalGameHours(db.GameDay, db.TimeOfDay));
            if (!HasEphemeralSidecarRoom(db, 2))
            {
                if (forage.Count != 0)
                    throw new InvalidDataException("The imported forage timers and baseline proof cannot fit into the checkpoint.");
                return; // the neutral empty template is sufficient evidence
            }
            db.Sidecars[ForageSeedMarker] = new byte[] { 1 };
            if (forage.Count == 0) return;

            using (var stream = new MemoryStream(16 + forage.Count * 12))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(EphemeralWorldSidecarV1);
                writer.Write(0); // shop count
                writer.Write(forage.Count);
                foreach (var spot in forage.OrderBy(p => p.Key))
                {
                    writer.Write(spot.Key);
                    writer.Write(spot.Value);
                }
                writer.Write(0); // door count
                writer.Flush();
                db.Sidecars[EphemeralWorldSidecarKey] = stream.ToArray();
            }
        }

        internal static float[] ProjectForageCooldownsForNativeSave(WorldDatabase db, float[] nativeCooldowns, byte[] template = null)
        {
            if (db == null) return nativeCooldowns;
            db.Sidecars.TryGetValue(EphemeralWorldSidecarKey, out var bytes);
            bool authoritative = db.Sidecars.TryGetValue(ForageSeedMarker, out var proof);
            if (authoritative && !IsForageSeedMetadata(ForageSeedMarker, proof))
                throw new InvalidDataException("World forage baseline proof could not be read. The vanilla save was not replaced.");
            if (!authoritative && TryReadNativeForageBaseline(template, out var baseline))
            {
                if (baseline.Count != 0)
                    throw new InvalidDataException("The imported forage baseline has not been migrated. The vanilla save was not replaced.");
                authoritative = true;
            }
            if (!authoritative && bytes == null) return nativeCooldowns;
            if (!TryDecodeEphemeral(bytes, 0L, out _, out var forage, out _))
                throw new InvalidDataException("World forage cooldowns could not be read. The vanilla save was not replaced.");

            double now = ModStateStore.TotalGameHours(db.GameDay, db.TimeOfDay);
            var result = nativeCooldowns == null ? null : (float[])nativeCooldowns.Clone();
            // The native layout (including unused -5f slots) still comes from the game,
            // not the server. Clear only persisted timers, leaving short polling/backoff alone.
            if (authoritative && result != null)
                for (int i = 0; i < result.Length; i++)
                {
                    float cd = result[i];
                    if (float.IsNaN(cd) || float.IsInfinity(cd) || cd > 0.1f || cd <= -10f)
                        result[i] = 0f;
                }
            foreach (var spot in forage)
            {
                if (result == null || spot.Key >= result.Length)
                {
                    if (spot.Value > now)
                        throw new InvalidDataException("The native save has no layout for an active world forage spot. The vanilla save was not replaced.");
                    continue;
                }
                result[spot.Key] = double.IsPositiveInfinity(spot.Value) ? -999f :
                    (float)Math.Max(0.0, spot.Value - now);
            }
            return result;
        }

        internal void PruneAndSyncForageRespawns(double nowHours, bool rebroadcastActive)
        {
            if (_forageRespawnHours.Count == 0) return;
            List<int> expired = null;
            foreach (var spot in _forageRespawnHours)
            {
                if (!double.IsPositiveInfinity(spot.Value) &&
                    (spot.Value <= nowHours || (float)(spot.Value - nowHours) <= 0f))
                    (expired ?? (expired = new List<int>())).Add(spot.Key);
            }
            if (expired != null)
            {
                for (int i = 0; i < expired.Count; i++)
                {
                    int spot = expired[i];
                    _forageRespawnHours.Remove(spot);
                    Sessions?.BroadcastToPlaying(PeerExt.InteractiveChannel, LiteNetLib.DeliveryMethod.ReliableOrdered,
                        new ForageTakenMsg { Spawner = spot, Cooldown = 0f });
                }
            }
            if (rebroadcastActive && _forageRespawnHours.Count > 0)
            {
                foreach (var spot in _forageRespawnHours)
                {
                    float remaining = double.IsPositiveInfinity(spot.Value) ? -999f : (float)(spot.Value - nowHours);
                    if (!double.IsPositiveInfinity(spot.Value) && remaining <= 0f) continue;
                    Sessions?.BroadcastToPlaying(PeerExt.InteractiveChannel, LiteNetLib.DeliveryMethod.ReliableOrdered,
                        new ForageTakenMsg { Spawner = spot.Key, Cooldown = remaining });
                }
            }
        }

        internal void MigratePermanentForageToDays(int days)
        {
            if (days <= 0 || _forageMigrationDeferred || _forageRespawnHours.Count == 0) return;
            List<int> permanent = null;
            foreach (var spot in _forageRespawnHours)
                if (double.IsPositiveInfinity(spot.Value))
                    (permanent ?? (permanent = new List<int>())).Add(spot.Key);
            if (permanent == null) return;
            double nowHours = ModStateStore.TotalGameHours(Database.GameDay, Database.TimeOfDay);
            double respawnHours = days * 24.0;
            for (int i = 0; i < permanent.Count; i++)
            {
                int spot = permanent[i];
                _forageRespawnHours[spot] = nowHours + respawnHours;
                Sessions?.BroadcastToPlaying(PeerExt.InteractiveChannel, LiteNetLib.DeliveryMethod.ReliableOrdered,
                    new ForageTakenMsg { Spawner = spot, Cooldown = (float)respawnHours });
            }
        }
    }
}
