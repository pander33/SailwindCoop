using System;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        internal bool EnsureHostCrew(Guid ownerPlayerId, long nowUtcMs)
        {
            lock (_txLock)
            {
                var mark = HostCrewRecord.Read(_db);
                if (mark == null || mark.OwnerPlayerId != ownerPlayerId || IsSingleCrewMode ||
                    !_db.Players.TryGetValue(ownerPlayerId, out var owner) || !owner.HasCompletedInitialSpawn ||
                    !_db.Crews.TryGetValue(owner.CrewId, out var crew) || VanillaOwnerImport.HasPending(_db))
                    return false;
                if (mark.CrewId != Guid.Empty)
                    return mark.CrewId == owner.CrewId && crew.LeaderPlayerId == ownerPlayerId;
                if (crew.MemberPlayerIds.Count != 1 || crew.MemberPlayerIds[0] != ownerPlayerId)
                    return false;
                CommitCrewMutation(ownerPlayerId, CrewMutationSubOp.EnsureHostCrew, nowUtcMs, bw =>
                {
                    bw.Write(ownerPlayerId.ToByteArray());
                    bw.Write(crew.CrewId.ToByteArray());
                }, () => ApplyEnsureHostCrew(ownerPlayerId, crew.CrewId));
                return true;
            }
        }

        private void ApplyEnsureHostCrew(Guid owner, Guid crewId)
        {
            if (!_db.Crews.TryGetValue(crewId, out var crew)) return;
            PromoteToExplicitTeam(crew, owner);
            crew.LeaderPlayerId = owner;
            crew.UseSharedTreasury = false;
            foreach (var vessel in _db.Vessels.Values)
                if (vessel.OwnerCrewId == crewId)
                    vessel.PrivateControls = false;
            HostCrewRecord.Record(_db, owner, crewId);
            // Guests of the previous hosted world were in its host crew. Only saved facts are read, so replay is the same.
            if (!HostedGuestCarryover.TryReadMark(_db, out var carried)) return;
            foreach (Guid member in carried.HostCrewMembers)
                if (crew.MemberPlayerIds.Count < CrewRosterStateMsg.MaxMembers) ApplyJoinCrew(member, crewId, true);
        }

        private Guid HostCrewPurchaseOwner(Guid crewId) =>
            HostCrewRecord.ForCrew(_db, crewId)?.OwnerPlayerId ?? Guid.Empty;

        private void JoinHostCrewOnFirstSpawn(PlayerRecord player)
        {
            var mark = HostCrewRecord.Read(_db);
            if (mark == null || player.PlayerId == mark.OwnerPlayerId) return;
            if (!_db.Crews.TryGetValue(mark.CrewId, out var crew)) { player.StarterBoatGranted = true; return; }
            if (crew.MemberPlayerIds.Count < CrewRosterStateMsg.MaxMembers)
            {
                player.StarterBoatGranted = true; // the crew has a boat; a guest left solo may still claim one
                ApplyJoinCrew(player.PlayerId, crew.CrewId, true);
            }
            else if (!_replayingWal)
                Console.WriteLine("[HostCrew] Crew is full; " + player.PlayerId + " remains solo.");
        }
    }

    internal static class HostCrewMoney
    {
        internal const string NoDeposit = "The crew uses the owner's wallet. There is nothing to deposit.";

        private static int Add(int a, int b) => (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, (long)a + b));

        internal static void PutAside(PlayerRecord p)
        {
            for (int i = 0; i < 4; i++)
            {
                p.PersonalReserve[i] = Add(p.PersonalReserve[i], p.Currencies[i]);
                p.Currencies[i] = 0;
            }
        }

        internal static void Restore(PlayerRecord p)
        {
            for (int i = 0; i < 4; i++)
            {
                p.Currencies[i] = Add(p.Currencies[i], p.PersonalReserve[i]);
                p.PersonalReserve[i] = 0;
            }
        }

        internal static void Toggle(WorldDatabase db, HostCrewRecord mark, CrewRecord crew, bool enabled)
        {
            if (crew.UseSharedTreasury == enabled || !db.Players.TryGetValue(mark.OwnerPlayerId, out var owner)) return;
            if (enabled)
            {
                Restore(owner);
                for (int i = 0; i < 4; i++)
                {
                    crew.Treasury[i] = owner.Currencies[i];
                    owner.Currencies[i] = 0;
                }
            }
            else
            {
                for (int i = 0; i < 4; i++)
                {
                    owner.Currencies[i] = Add(crew.Treasury[i], Add(owner.Currencies[i], owner.PersonalReserve[i]));
                    crew.Treasury[i] = owner.PersonalReserve[i] = 0;
                }
            }
            foreach (var id in crew.MemberPlayerIds)
            {
                if (id == owner.PlayerId || !db.Players.TryGetValue(id, out var member)) continue;
                if (enabled) PutAside(member);
                else Restore(member);
            }
            crew.UseSharedTreasury = enabled;
        }

        internal static void Settle(WorldDatabase detached)
        {
            var mark = HostCrewRecord.Read(detached);
            if (mark != null && detached.Crews.TryGetValue(mark.CrewId, out var crew))
                Toggle(detached, mark, crew, false);
        }
    }
}