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
        private const byte LegacyVersion = 2;
        private const byte PrivateWalletVersion = 3;
        private const byte OpenOwnerVersion = 4;
        // T08 only: the exact private owner support anchor is the initial spawn.
        private const byte HostResumeVersion = 5;

        private sealed class Pending
        {
            public PlayerRecord Profile;
            public bool RestoreProfile;
            public bool PrivateWallet;
            // A save import or a fresh World Pack without a named owner.
            public bool OpenOwner;
            public bool HostResume;
            public Guid PendingAssetCrewId;
            public readonly List<MissionEntry> Journal = new List<MissionEntry>(5);
        }

        internal enum FreshSpawnKind { None, RestoreProfile, RestoreProfileAndVessels }

        internal static bool HasPending(WorldDatabase db) => db.Sidecars.ContainsKey(Key);

        // Separate the private, first-spawn claim from the already-consumed
        // legacy public spawn currency. The caller must independently verify
        // MayClaimPrivateImport on the authenticated session.
        internal static FreshSpawnKind ReadFreshOrdinarySpawn(WorldDatabase db, Guid playerId)
        {
            if (db.IsNewWorld || playerId == Guid.Empty) return FreshSpawnKind.None;
            var pending = Read(db);
            if (pending == null || !pending.PrivateWallet || !pending.RestoreProfile || pending.HostResume ||
                (pending.Profile.PlayerId != Guid.Empty && pending.Profile.PlayerId != playerId) ||
                pending.PendingAssetCrewId == Guid.Empty ||
                !db.Crews.TryGetValue(pending.PendingAssetCrewId, out var escrow) ||
                escrow.MemberPlayerIds.Count != 0 || escrow.LeaderPlayerId != Guid.Empty || escrow.IsGlobalSingleCrew)
                return FreshSpawnKind.None;

            // Match the exact custody that ReleaseAssets will transfer in the
            // existing spawn WAL. No escrow vessel means a real starter may still be needed.
            foreach (var vessel in db.Vessels.Values)
                if (vessel != null && vessel.OwnerCrewId == escrow.CrewId && vessel.OriginalOwnerPlayerId == escrow.CrewId)
                    return FreshSpawnKind.RestoreProfileAndVessels;
            return FreshSpawnKind.RestoreProfile;
        }

        // The crew without members that holds the imported boats and houses until their owner joins, or Guid.Empty.
        internal static Guid PendingAssetCrew(WorldDatabase db) =>
            (HasPending(db) ? Read(db) : null)?.PendingAssetCrewId ?? Guid.Empty;

        internal static IReadOnlyList<MissionEntry> PendingMissions(WorldDatabase db) =>
            (HasPending(db) ? Read(db) : null)?.Journal ?? new List<MissionEntry>();

        internal static void Capture(WorldDatabase db, PlayerRecord imported, IReadOnlyList<MissionEntry> missions,
            bool privateWallet = false, Guid pendingAssetCrewId = default, bool openOwner = false, bool hostResume = false)
            => Store(db, imported, restoreProfile: true, missions, privateWallet, pendingAssetCrewId, openOwner, hostResume);

        internal static void OpenToFirstOwner(WorldDatabase db, Guid pendingAssetCrewId)
        {
            var pending = Read(db) ?? throw new InvalidDataException("The import has no owner state.");
            Store(db, pending.Profile, restoreProfile: true, pending.Journal, privateWallet: true, pendingAssetCrewId, openOwner: true);
        }

        // Before the first claim any player may be offered an open import; after
        // a partial claim only its recorded recipient may collect the remainder.
        internal static bool IsOpenTo(WorldDatabase db, Guid playerId, out bool alreadyBound)
        {
            alreadyBound = false;
            if (playerId == Guid.Empty || !HasPending(db)) return false;
            var pending = Read(db);
            if (pending == null || !pending.OpenOwner) return false;
            alreadyBound = pending.Profile.PlayerId != Guid.Empty;
            return !alreadyBound || pending.Profile.PlayerId == playerId;
        }

        private static void Store(WorldDatabase db, PlayerRecord imported, bool restoreProfile,
            IReadOnlyList<MissionEntry> missions, bool privateWallet, Guid pendingAssetCrewId, bool openOwner, bool hostResume = false)
        {
            if (hostResume && (!privateWallet || openOwner || !restoreProfile || imported.PlayerId == Guid.Empty))
                throw new InvalidDataException("Hosting resume requires a fresh, bound private owner import.");
            using (var stream = new MemoryStream(512))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(hostResume ? HostResumeVersion : openOwner ? OpenOwnerVersion : privateWallet ? PrivateWalletVersion : LegacyVersion);
                writer.Write(restoreProfile);
                if (privateWallet) writer.Write(pendingAssetCrewId.ToByteArray());
                WorldDatabase.WritePlayer(writer, imported, version: 5);
                int count = Math.Min(5, missions?.Count ?? 0);
                writer.Write((byte)count);
                for (int i = 0; i < count; i++) WorldDatabase.WriteSavedMission(writer, missions[i]);
                db.Sidecars[Key] = stream.ToArray();
            }
        }

        internal static bool IsFreshBoundPrivateTransfer(WorldDatabase db, Guid recipient)
        {
            if (recipient == Guid.Empty || db.Players.Count != 0) return false;
            var pending = Read(db);
            return pending != null && pending.PrivateWallet && pending.RestoreProfile && pending.Profile.PlayerId == recipient &&
                (!pending.HostResume || TryReadHostResume(db, recipient, out _));
        }

        // A transfer can preserve an already-recorded recipient, never choose
        // one. A present but unbound carrier is not the same as no remainder.
        internal static Guid? ReadPendingPrivateRecipientForTransfer(WorldDatabase db)
        {
            if (!HasPending(db)) return null;
            var pending = Read(db);
            if (pending == null || !pending.PrivateWallet || pending.Profile.PlayerId == Guid.Empty)
                throw new InvalidDataException("The private import has no verified checkpoint recipient. Confirm its binding before transfer.");
            return pending.Profile.PlayerId;
        }

        private static Pending Read(WorldDatabase db, PlayerRecord owner, CrewRecord crew)
        {
            if (owner == null || owner.PlayerId == Guid.Empty || crew == null) return null;
            var pending = Read(db);
            return pending != null && (pending.Profile.PlayerId == Guid.Empty || pending.Profile.PlayerId == owner.PlayerId)
                ? pending : null;
        }

        private static Pending Read(WorldDatabase db)
        {
            if (!db.Sidecars.TryGetValue(Key, out byte[] bytes) ||
                bytes == null || bytes.Length == 0 || bytes.Length > 4096)
                return null;

            try
            {
                using (var stream = new MemoryStream(bytes, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    byte version = reader.ReadByte();
                    if (version != 1 && version != LegacyVersion && version != PrivateWalletVersion &&
                        version != OpenOwnerVersion && version != HostResumeVersion) return null;
                    var pending = new Pending
                    {
                        RestoreProfile = version == 1 || reader.ReadBoolean(),
                        PrivateWallet = version == PrivateWalletVersion || version == OpenOwnerVersion || version == HostResumeVersion,
                        HostResume = version == HostResumeVersion,
                        OpenOwner = version == OpenOwnerVersion,
                    };
                    if (pending.PrivateWallet) pending.PendingAssetCrewId = new Guid(reader.ReadBytes(16));
                    pending.Profile = WorldDatabase.ReadPlayer(reader, version: 5);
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

        // Recognize even a malformed v5 carrier so a failed read cannot silently spawn at a dock.
        internal static bool HasHostResume(WorldDatabase db) =>
            db.Sidecars.TryGetValue(Key, out var bytes) && bytes != null && bytes.Length > 0 && bytes[0] == HostResumeVersion;

        internal static bool TryReadHostResume(WorldDatabase db, Guid playerId, out PlayerRecord profile)
        {
            profile = null;
            var pending = Read(db);
            if (pending == null || !pending.HostResume || !pending.RestoreProfile || db.IsNewWorld ||
                playerId == Guid.Empty || pending.Profile.PlayerId != playerId || pending.OpenOwner ||
                pending.PendingAssetCrewId == Guid.Empty || !db.Crews.TryGetValue(pending.PendingAssetCrewId, out var escrow) ||
                escrow.MemberPlayerIds.Count != 0 || escrow.LeaderPlayerId != Guid.Empty || escrow.IsGlobalSingleCrew)
                return false;
            var p = pending.Profile;
            float norm = p.SupportRot.x * p.SupportRot.x + p.SupportRot.y * p.SupportRot.y +
                p.SupportRot.z * p.SupportRot.z + p.SupportRot.w * p.SupportRot.w;
            if (!WorldServerHost.IsFinite(p.SupportRot) || !WorldServerHost.IsReasonablePos(p.SupportPos) ||
                p.SupportPos == UnityEngine.Vector3.zero || norm < .5f || norm > 1.5f) return false;
            if (p.SupportKind == SupportAnchorKind.Vessel)
            {
                if (p.SupportPos.sqrMagnitude >= 10000f || p.SupportVesselId == Guid.Empty ||
                    !db.Vessels.TryGetValue(p.SupportVesselId, out var vessel) || vessel.IsStored ||
                    vessel.BoatIndex != p.SupportBoatIndex || vessel.OwnerCrewId != pending.PendingAssetCrewId ||
                    vessel.OriginalOwnerPlayerId != pending.PendingAssetCrewId)
                    return false;
            }
            else if (p.SupportKind != SupportAnchorKind.Shore || p.SupportVesselId != Guid.Empty || p.SupportBoatIndex != 0)
                return false;
            profile = p;
            return true;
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
            if (pending.RestoreProfile || pending.PendingAssetCrewId != Guid.Empty || (pending.PrivateWallet &&
                CanRestoreWallet(pending.Profile.Currencies, PrivateWallet(owner, crew)))) return true;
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
            if (pending.PendingAssetCrewId != Guid.Empty)
                ReleaseAssets(db, owner, crew, pending.PendingAssetCrewId);
            bool retainedBalance = pending.PrivateWallet && ApplyPrivateWallet(imported.Currencies, PrivateWallet(owner, crew));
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
            if (unresolved.Count != 0 || retainedBelt || retainedBalance)
                Store(db, imported, restoreProfile: false, unresolved, pending.PrivateWallet, Guid.Empty, pending.OpenOwner);
            else
                db.Sidecars.Remove(Key);
        }

        private static void ReleaseAssets(WorldDatabase db, PlayerRecord owner, CrewRecord crew, Guid escrowId)
        {
            if (escrowId == crew.CrewId ||
                !db.Crews.TryGetValue(escrowId, out var escrow) || escrow.MemberPlayerIds.Count != 0 ||
                escrow.LeaderPlayerId != Guid.Empty || escrow.IsGlobalSingleCrew)
                return;
            foreach (VesselRecord vessel in db.Vessels.Values)
            {
                if (vessel == null || vessel.OwnerCrewId != escrowId || vessel.OriginalOwnerPlayerId != escrowId)
                    continue;
                vessel.OwnerCrewId = crew.CrewId;
                vessel.OriginalOwnerPlayerId = owner.PlayerId;
                vessel.PrivateControls = false;
                if (!crew.OwnedVesselIds.Contains(vessel.VesselId)) crew.OwnedVesselIds.Add(vessel.VesselId);
            }
            bool housesChanged = false;
            foreach (ushort house in new List<ushort>(db.OwnedHouses.Keys))
            {
                if (db.OwnedHouses[house] != escrowId) continue;
                db.OwnedHouses[house] = crew.CrewId;
                db.OwnedHouseOriginalBuyers[house] = owner.PlayerId;
                housesChanged = true;
            }
            if (housesChanged) db.PersistHousesSidecar();
            db.Crews.Remove(escrowId);
        }

        private static int[] PrivateWallet(PlayerRecord owner, CrewRecord crew)
            => crew.UseSharedTreasury &&
               (crew.IsGlobalSingleCrew || crew.IsExplicitTeam || crew.MemberPlayerIds.Count > 1)
                ? owner.PersonalReserve // Never credit or debit the team's active balance.
                : owner.Currencies;

        private static bool CanRestoreWallet(int[] pending, int[] wallet)
        {
            if (wallet == null) return false;
            for (int i = 0; i < Math.Min(pending.Length, wallet.Length); i++)
                if ((pending[i] > 0 && wallet[i] < int.MaxValue) ||
                    (pending[i] < 0 && wallet[i] > int.MinValue))
                    return true;
            return false;
        }

        private static bool ApplyPrivateWallet(int[] pending, int[] wallet)
        {
            bool remaining = false;
            for (int i = 0; i < pending.Length; i++)
            {
                if (wallet != null && i < wallet.Length)
                {
                    long next = Math.Max((long)int.MinValue, Math.Min((long)int.MaxValue, (long)wallet[i] + pending[i]));
                    pending[i] = (int)(pending[i] - (next - wallet[i]));
                    wallet[i] = (int)next;
                }
                remaining |= pending[i] != 0;
            }
            return remaining;
        }

        internal static float FiniteOr(float value, float fallback)
            => float.IsNaN(value) || float.IsInfinity(value) ? fallback : value;
    }
}
