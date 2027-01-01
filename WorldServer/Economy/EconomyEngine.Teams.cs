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
            bool team = shared != null || HostCrewRecord.UsesCrewItemAccess(_db, buyer.CrewId) ||
                (mission && _db.Crews.TryGetValue(buyer.CrewId, out CrewRecord crew) &&
                (crew.IsExplicitTeam || crew.IsGlobalSingleCrew));
            SetAccess(item, team ? ItemAccessMode.Crew : ItemAccessMode.Personal, team ? buyer.CrewId : buyerId);
        }

        private static void SetAccess(ItemRecord item, ItemAccessMode mode, Guid owner)
            => ItemAccessPolicyEngine.SetAccess(item, mode, owner);

        internal bool CanUse(PlayerRecord player, ItemRecord item)
            => ItemAccessPolicyEngine.CanUse(player, item);

        internal bool CanDeliverCargo(PlayerRecord actor, ItemRecord item, int prefab, int port)
            => ItemAccessPolicyEngine.CanDeliverCargo(_db, actor, item, prefab, port);

        // EO, not a server-side outright sale, must settle collateral first.
        internal Func<uint, bool> CollateralLocked;
        internal bool CanSellCargo(PlayerRecord seller, ItemRecord item, bool requireSettledTrade = false)
            => item != null && !BlocksNativeSocketItem(item.ItemId) &&
                ItemAccessPolicyEngine.CanSellCargo(_db, OwnershipPolicy, seller, item, CollateralLocked, requireSettledTrade);

        internal bool ChangeAccess(PlayerRecord actor, uint id, ItemAccessMode mode, Guid recipient, long now)
        {
            lock (_txLock)
            {
                if (!_db.Items.TryGetValue(id, out ItemRecord item) || item.Placement == ItemPlacementKind.Tombstone ||
                    item.AccessMode == ItemAccessMode.Public || !CanUse(actor, item) || !CanSellCargo(actor, item, requireSettledTrade: true) ||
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
            foreach (var item in _db.Items.Values)
            {
                if (item.Placement == ItemPlacementKind.Tombstone) continue;
                bool teamItem = item.OwnerCrewId == crew.CrewId;
                if (cargo.Contains(item.ItemId) || (item.MissionIndex >= 0 &&
                    (teamItem || (!crew.IsExplicitTeam && item.OwnerPlayerId == lastMember)) &&
                    (ReadFreight(_db, crew.CrewId, item.MissionIndex)?.Items.Contains(item.ItemId) ?? true)))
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
            foreach (var entry in crew.SavedMissions) _db.Sidecars.Remove(FreightKey(crew.CrewId, entry.MissionIndex));
            crew.SavedMissions.Clear();
        }
    }
}
