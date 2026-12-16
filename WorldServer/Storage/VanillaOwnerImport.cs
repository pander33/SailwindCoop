using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Private import state. It is not a profile and must never be broadcast to
    // the first client merely because they receive the legacy public-world grant.
    internal static class VanillaOwnerImport
    {
        private const string Key = "vanilla_owner";
        private const byte Version = 2;

        private sealed class Pending
        {
            public PlayerRecord Profile;
            public bool RestoreProfile;
            public readonly List<MissionEntry> Journal = new List<MissionEntry>(5);
        }

        internal static bool HasPending(WorldDatabase db) => db.Sidecars.ContainsKey(Key);

        internal static void Capture(WorldDatabase db, PlayerRecord imported, IReadOnlyList<MissionEntry> missions)
            => Store(db, imported, restoreProfile: true, missions);

        private static void Store(WorldDatabase db, PlayerRecord imported, bool restoreProfile, IReadOnlyList<MissionEntry> missions)
        {
            using (var stream = new MemoryStream(512))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(Version);
                writer.Write(restoreProfile);
                WorldDatabase.WritePlayer(writer, imported, version: 5);
                int count = Math.Min(5, missions?.Count ?? 0);
                writer.Write((byte)count);
                for (int i = 0; i < count; i++) WorldDatabase.WriteSavedMission(writer, missions[i]);
                db.Sidecars[Key] = stream.ToArray();
            }
        }

        private static Pending Read(WorldDatabase db, PlayerRecord owner, CrewRecord crew)
        {
            if (owner == null || owner.PlayerId == Guid.Empty || crew == null ||
                !db.Sidecars.TryGetValue(Key, out byte[] bytes) ||
                bytes == null || bytes.Length == 0 || bytes.Length > 4096)
                return null;

            try
            {
                using (var stream = new MemoryStream(bytes, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    byte version = reader.ReadByte();
                    if (version != 1 && version != Version) return null;
                    var pending = new Pending { RestoreProfile = version == 1 || reader.ReadBoolean() };
                    pending.Profile = WorldDatabase.ReadPlayer(reader, version: 5);
                    if (pending.Profile.PlayerId != Guid.Empty && pending.Profile.PlayerId != owner.PlayerId)
                        return null;
                    int count = reader.ReadByte();
                    if (count > 5) return null;
                    for (int i = 0; i < count; i++)
                    {
                        MissionEntry mission = WorldDatabase.ReadSavedMission(reader);
                        if (mission.MissionIndex >= 5) return null;
                        pending.Journal.Add(mission);
                    }
                    return stream.Position == stream.Length ? pending : null;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is ArgumentException)
            {
                return null;
            }
        }

        private static bool CanRestoreJournal(PlayerRecord owner, CrewRecord crew)
            => !crew.IsGlobalSingleCrew && crew.MemberPlayerIds.Count == 1 && crew.MemberPlayerIds[0] == owner.PlayerId;

        private static int MissionAt(CrewRecord crew, byte slot)
            => crew.SavedMissions?.FindIndex(m => m.MissionIndex == slot) ?? -1;

        private static bool CanRestoreBelt(WorldDatabase db, PlayerRecord owner, PlayerRecord profile, int slot, out ItemRecord item)
        {
            item = null;
            uint id = profile.BeltItemIds[slot];
            return id != 0 && slot < owner.BeltItemIds.Length && owner.BeltItemIds[slot] == 0 &&
                   db.Items.TryGetValue(id, out item) && item.Placement == ItemPlacementKind.PlayerBelt &&
                   item.HolderPlayerId == Guid.Empty && item.SlotKey == slot;
        }

        internal static bool CanApply(WorldDatabase db, PlayerRecord owner, CrewRecord crew)
        {
            Pending pending = Read(db, owner, crew);
            if (pending == null) return false;
            if (pending.RestoreProfile) return true;
            if (CanRestoreJournal(owner, crew))
            {
                foreach (MissionEntry mission in pending.Journal)
                {
                    int slot = MissionAt(crew, mission.MissionIndex);
                    if (slot < 0 || crew.SavedMissions[slot].Equals(mission)) return true;
                }
            }
            for (int slot = 0; slot < pending.Profile.BeltItemIds.Length; slot++)
                if (CanRestoreBelt(db, owner, pending.Profile, slot, out _)) return true;
            return false;
        }

        internal static void Apply(WorldDatabase db, PlayerRecord owner, CrewRecord crew)
        {
            Pending pending = Read(db, owner, crew);
            if (pending == null) return;
            PlayerRecord imported = pending.Profile;
            if (pending.RestoreProfile)
            {
                owner.Food = imported.Food;
                owner.FoodDebt = imported.FoodDebt;
                owner.Water = imported.Water;
                owner.Sleep = imported.Sleep;
                owner.SleepDebt = imported.SleepDebt;
                owner.Vitamins = imported.Vitamins;
                owner.Protein = imported.Protein;
                owner.Alcohol = imported.Alcohol;
                owner.Tobacco = imported.Tobacco;
                owner.TobaccoGreen = imported.TobaccoGreen;
                owner.TobaccoBlack = imported.TobaccoBlack;
                owner.TobaccoBrown = imported.TobaccoBrown;
                owner.LastVisitedPort = imported.LastVisitedPort;
                owner.CurrentCurrency = imported.CurrentCurrency;
                owner.Reputation = imported.Reputation;
                // v1 worlds also stored part of this reputation in the public
                // spawn template. Never reissue it when the private payload clears.
                if (db.ImportedPlayerReputation != null)
                    Array.Clear(db.ImportedPlayerReputation, 0, db.ImportedPlayerReputation.Length);
                db.PersistSpawnSidecar();
            }
            imported.PlayerId = owner.PlayerId;
            var unresolved = new List<MissionEntry>(5);
            bool canRestoreJournal = CanRestoreJournal(owner, crew);
            foreach (MissionEntry mission in pending.Journal)
            {
                if (!canRestoreJournal)
                {
                    unresolved.Add(mission);
                    continue;
                }
                int slot = MissionAt(crew, mission.MissionIndex);
                if (slot < 0)
                    (crew.SavedMissions ?? (crew.SavedMissions = new List<MissionEntry>(5))).Add(mission);
                else if (!crew.SavedMissions[slot].Equals(mission))
                    unresolved.Add(mission);
            }

            bool retainedBelt = false;
            for (int slot = 0; slot < imported.BeltItemIds.Length; slot++)
            {
                if (imported.BeltItemIds[slot] == 0) continue;
                if (!CanRestoreBelt(db, owner, imported, slot, out ItemRecord item))
                {
                    retainedBelt = true;
                    continue;
                }
                item.HolderPlayerId = owner.PlayerId;
                item.AccessMode = ItemAccessMode.Personal;
                item.OwnerPlayerId = owner.PlayerId;
                owner.BeltItemIds[slot] = imported.BeltItemIds[slot];
                imported.BeltItemIds[slot] = 0;
            }
            if (unresolved.Count != 0 || retainedBelt)
                Store(db, imported, restoreProfile: false, unresolved);
            else
                db.Sidecars.Remove(Key);
        }

        internal static float FiniteOr(float value, float fallback)
            => float.IsNaN(value) || float.IsInfinity(value) ? fallback : value;
    }
}
