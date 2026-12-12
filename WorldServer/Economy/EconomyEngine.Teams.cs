using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        public ItemOwnershipPolicy OwnershipPolicy;
        internal readonly List<ItemRecord> ReassignedCargo = new List<ItemRecord>();
        internal readonly List<uint> CancelledCargo = new List<uint>();

        internal void AssignPurchase(ItemRecord item, Guid buyerId, bool mission)
        {
            if (!_db.Players.TryGetValue(buyerId, out PlayerRecord buyer)) return;
            ResolveActiveWallet(buyer, out CrewRecord shared);
            bool team = shared != null || (mission && _db.Crews.TryGetValue(buyer.CrewId, out CrewRecord crew) &&
                (crew.IsExplicitTeam || crew.IsGlobalSingleCrew));
            SetAccess(item, team ? ItemAccessMode.Crew : ItemAccessMode.Personal, team ? buyer.CrewId : buyerId);
        }

        private static void SetAccess(ItemRecord item, ItemAccessMode mode, Guid owner)
        {
            item.AccessMode = mode;
            item.OwnerPlayerId = mode == ItemAccessMode.Personal ? owner : Guid.Empty;
            item.OwnerCrewId = mode == ItemAccessMode.Crew ? owner : Guid.Empty;
        }

        internal bool CanUse(PlayerRecord player, ItemRecord item)
        {
            return item.AccessMode == ItemAccessMode.Public ||
                (item.AccessMode == ItemAccessMode.Personal && item.OwnerPlayerId == player.PlayerId) ||
                (item.AccessMode == ItemAccessMode.Crew && item.OwnerCrewId == player.CrewId);
        }

        internal bool CanDeliverCargo(PlayerRecord actor, ItemRecord item, int prefab, int port)
        {
            if (item.Placement == ItemPlacementKind.Tombstone || item.PrefabIndex != prefab ||
                !CanUse(actor, item) || !_db.Crews.TryGetValue(actor.CrewId, out var crew)) return false;
            // Imported worlds without a binding still rely on vanilla's journal checks.
            if (item.MissionIndex < 0) return item.AccessMode == ItemAccessMode.Public;
            foreach (var mission in crew.SavedMissions)
                if (mission.MissionIndex == item.MissionIndex)
                    return mission.GoodPrefabIndex == prefab && mission.DestinationPort == port &&
                           mission.DeliveredGoods < mission.GoodCount;
            return false;
        }

        internal bool CanSellCargo(PlayerRecord seller, ItemRecord item)
        {
            var pending = new Queue<ItemRecord>();
            var seen = new HashSet<uint>();
            pending.Enqueue(item);
            while (pending.Count > 0)
            {
                ItemRecord next = pending.Dequeue();
                if (!seen.Add(next.ItemId) || next.MissionIndex >= 0 ||
                    (OwnershipPolicy != ItemOwnershipPolicy.Open && !CanUse(seller, next))) return false;
                foreach (var contract in _db.Contracts.Values)
                    if (!contract.Completed && contract.CargoItemIds.Contains(next.ItemId)) return false;
                foreach (var child in _db.Items.Values)
                    if (child.ParentItemId == next.ItemId && child.Placement == ItemPlacementKind.Container)
                        pending.Enqueue(child);
            }
            return true;
        }

        internal bool ChangeAccess(PlayerRecord actor, uint id, ItemAccessMode mode, Guid recipient, long now)
        {
            lock (_txLock)
            {
                if (!_db.Items.TryGetValue(id, out ItemRecord item) || item.Placement == ItemPlacementKind.Tombstone ||
                    item.AccessMode == ItemAccessMode.Public || !CanUse(actor, item) || !CanSellCargo(actor, item) ||
                    !_db.Crews.TryGetValue(actor.CrewId, out CrewRecord crew) ||
                    (item.AccessMode == ItemAccessMode.Crew && crew.LeaderPlayerId != actor.PlayerId)) return false;
                if (mode == ItemAccessMode.Crew && (crew.IsExplicitTeam || crew.IsGlobalSingleCrew)) recipient = crew.CrewId;
                else if (mode == ItemAccessMode.Public) recipient = Guid.Empty;
                else if (mode != ItemAccessMode.Personal || !_db.Players.ContainsKey(recipient)) return false;
                if (item.AccessMode == mode &&
                    (mode == ItemAccessMode.Public ||
                     (mode == ItemAccessMode.Personal && item.OwnerPlayerId == recipient) ||
                     (mode == ItemAccessMode.Crew && item.OwnerCrewId == recipient)))
                    return false;
                CommitCrewMutation(actor.PlayerId, CrewMutationSubOp.ItemAccess, now, writer =>
                {
                    writer.Write(id);
                    writer.Write((byte)mode);
                    writer.Write(recipient.ToByteArray());
                }, () => ApplyAccess(id, mode, recipient));
                return true;
            }
        }

        private void ApplyAccess(uint id, ItemAccessMode mode, Guid recipient)
        {
            if (!_db.Items.TryGetValue(id, out ItemRecord root)) return;
            var pending = new Queue<ItemRecord>();
            var seen = new HashSet<uint>();
            pending.Enqueue(root);
            while (pending.Count > 0)
            {
                ItemRecord next = pending.Dequeue();
                if (!seen.Add(next.ItemId) || next.Placement == ItemPlacementKind.Tombstone) continue;
                SetAccess(next, mode, recipient);
                if (!_replayingWal) ReassignedCargo.Add(next);
                foreach (var child in _db.Items.Values)
                    if (child.ParentItemId == next.ItemId && child.Placement == ItemPlacementKind.Container &&
                        child.MissionIndex < 0)
                        pending.Enqueue(child);
            }
        }

        internal bool SetVesselAccess(PlayerRecord actor, Guid vesselId, bool restricted, long now)
        {
            lock (_txLock)
            {
                if (IsSingleCrewMode || !_db.Vessels.TryGetValue(vesselId, out var boat) ||
                    boat.OriginalOwnerPlayerId != actor.PlayerId || boat.OwnerCrewId != actor.CrewId ||
                    boat.IsStored || boat.PrivateControls == restricted) return false;
                CommitCrewMutation(actor.PlayerId, CrewMutationSubOp.VesselAccess, now, writer =>
                {
                    writer.Write(vesselId.ToByteArray());
                    writer.Write(restricted);
                }, () => boat.PrivateControls = restricted);
                return true;
            }
        }

        internal bool TeamAction(PlayerRecord actor, CrewActionRequestMsg req, long now)
        {
            lock (_txLock)
            {
                if (IsSingleCrewMode || !_db.Crews.TryGetValue(req.TargetCrewId, out CrewRecord team) ||
                    !team.IsExplicitTeam || team.IsGlobalSingleCrew) return false;
                bool leader = actor.CrewId == team.CrewId && actor.PlayerId == team.LeaderPlayerId;
                if (req.Action == CrewActionKind.SetJoinPolicy)
                {
                    if (!leader || req.CurrencyRegion > (byte)CrewJoinPolicy.ByRequest) return false;
                    CommitCrewMutation(actor.PlayerId, CrewMutationSubOp.TeamPolicy, now, writer =>
                    {
                        writer.Write(team.CrewId.ToByteArray());
                        writer.Write(req.CurrencyRegion);
                    }, () => ApplyPolicy(team.CrewId, (CrewJoinPolicy)req.CurrencyRegion));
                    return true;
                }
                bool request = req.Action == CrewActionKind.RequestJoinTeam;
                Guid applicant = request ? actor.PlayerId : req.TargetPlayerId;
                if (request)
                {
                    if (team.JoinPolicy != CrewJoinPolicy.ByRequest || team.PendingJoinRequests.Count >= 16 ||
                        team.PendingJoinRequests.Contains(applicant) || !_db.Crews.TryGetValue(actor.CrewId, out CrewRecord solo) ||
                        solo.IsExplicitTeam || team.MemberPlayerIds.Count >= CrewRosterStateMsg.MaxMembers) return false;
                }
                else if (!leader || !team.PendingJoinRequests.Contains(applicant)) return false;
                CommitCrewMutation(actor.PlayerId, CrewMutationSubOp.TeamApplication, now, writer =>
                {
                    writer.Write(team.CrewId.ToByteArray());
                    writer.Write(applicant.ToByteArray());
                    writer.Write(request);
                }, () => ApplyApplication(team.CrewId, applicant, request));
                return true;
            }
        }

        private void ApplyPolicy(Guid teamId, CrewJoinPolicy policy)
        {
            if (!_db.Crews.TryGetValue(teamId, out CrewRecord team)) return;
            team.JoinPolicy = policy;
            if (policy != CrewJoinPolicy.ByRequest) team.PendingJoinRequests.Clear();
        }

        private void ApplyApplication(Guid teamId, Guid applicant, bool add)
        {
            if (!_db.Crews.TryGetValue(teamId, out CrewRecord team)) return;
            team.PendingJoinRequests.Remove(applicant);
            if (add) team.PendingJoinRequests.Add(applicant);
        }

        private void ClearApplications(Guid playerId)
        {
            foreach (var team in _db.Crews.Values) team.PendingJoinRequests.Remove(playerId);
        }

        private void CloseCrewAssets(CrewRecord crew, Guid lastMember)
        {
            var cargo = new HashSet<uint>();
            foreach (Guid id in crew.ActiveContracts)
            {
                if (_db.Contracts.TryGetValue(id, out ContractRecord contract)) cargo.UnionWith(contract.CargoItemIds);
                _db.Contracts.Remove(id);
            }
            crew.ActiveContracts.Clear();
            crew.SavedMissions.Clear();
            foreach (var item in _db.Items.Values)
            {
                if (item.Placement == ItemPlacementKind.Tombstone) continue;
                bool teamItem = item.OwnerCrewId == crew.CrewId;
                if (cargo.Contains(item.ItemId) || (item.MissionIndex >= 0 &&
                    (teamItem || (!crew.IsExplicitTeam && item.OwnerPlayerId == lastMember))))
                {
                    item.Placement = ItemPlacementKind.Tombstone;
                    item.TombstoneReason = "solo_mission_cancelled_on_team_join";
                    item.LifecycleRevision++;
                    if (!_replayingWal) CancelledCargo.Add(item.ItemId);
                }
                else if (teamItem)
                {
                    SetAccess(item, ItemAccessMode.Personal, lastMember);
                    if (!_replayingWal) ReassignedCargo.Add(item);
                }
            }
        }
    }
}
