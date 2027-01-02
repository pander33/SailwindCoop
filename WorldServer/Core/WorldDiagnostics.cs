using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace SailwindCoop.WorldServer
{
    // Rare events for investigating a player's report: why an item disappeared and who simulated a ship.
    // They have their own file, so they cannot push ships and players out of the history the panel shows.
    public sealed partial class WorldServerHost
    {
        // A payment for a sold item is accepted for 30 s after its removal.
        internal const long RemovalVerdictMs = 35000L;
        private const int MaxPendingRemovals = 500;
        private const float FarFromLeader = 1000f; // the game unloads a ship and its deck beyond this

        private sealed class OperationRemovalEvidence
        {
            internal uint ItemId;
            internal uint BubbleId, BubbleEpoch;
            internal uint OperationId;
            internal Guid ActorId;
            internal string ActorName, Cause;
            internal int[] CreatedPrefabs;
            internal long ExpiresAtMs;
        }

        private sealed class PendingRemoval
        {
            internal ItemRecord Item;
            internal uint Neighbour; // an equal item that already lay in the same place
            internal uint BubbleId, BubbleEpoch;
            internal string Leader, Cause;
            internal float Distance;
            internal long Until, RemovedUtcMs;
            internal OperationRemovalEvidence Operation;
        }

        private readonly List<PendingRemoval> _pendingRemovals = new List<PendingRemoval>();
        private readonly List<OperationRemovalEvidence> _recentOperationEvidence = new List<OperationRemovalEvidence>();
        private readonly Dictionary<ushort, string> _boatLeaders = new Dictionary<ushort, string>();
        private long _nextDiagnosticsMs;

        private static bool IsFoodSlicePrefab(int prefab) => prefab == 45 || (prefab >= 342 && prefab <= 369);

        private void NoteOperationConsumed(ActiveBubble bubble, WorldClientSession leader, ItemOperationResultMsg result)
        {
            if (Diagnostics == null || bubble == null || result == null ||
                result.Status != ItemOperationBody.Applied ||
                result.Consumed == null || result.Consumed.Length == 0)
                return;

            WorldClientSession actor = leader;
            if (result.Actor != 0u && _sessionsByNetId.TryGetValue(result.Actor, out var resolved) && resolved != null)
                actor = resolved;
            Guid actorId = actor != null ? actor.PlayerId : Guid.Empty;
            string actorName = SanitizeForLog(actor?.PlayerName);

            bool hasFoodSlice = false;
            var createdPrefabs = new List<int>(4);
            if (result.Created != null)
            {
                for (int i = 0; i < result.Created.Length; i++)
                {
                    var state = result.Created[i]?.State;
                    if (state == null) continue;
                    int p = state.PrefabIndex;
                    if (IsFoodSlicePrefab(p)) hasFoodSlice = true;
                    if (p > 0 && createdPrefabs.Count < 4 && !createdPrefabs.Contains(p))
                        createdPrefabs.Add(p);
                }
            }

            bool hasSoupPot = false;
            if (!hasFoodSlice && (result.Created == null || result.Created.Length == 0) && result.Changed != null)
            {
                for (int i = 0; i < result.Changed.Length; i++)
                {
                    var st = result.Changed[i];
                    if (st == null) continue;
                    if (NativeSoupSlice.IsPot(st.PrefabIndex) ||
                        (st.InstanceId > 0 && Database.Items.TryGetValue((uint)st.InstanceId, out var chRec) &&
                         chRec != null && NativeSoupSlice.IsPot(chRec.PrefabIndex)))
                    {
                        hasSoupPot = true;
                        break;
                    }
                }
            }

            string opCause = hasFoodSlice ? "food_sliced" : (hasSoupPot ? "soup_ingredient" : "operation_consumed");
            int[] prefabsArr = createdPrefabs.Count > 0 ? createdPrefabs.ToArray() : Array.Empty<int>();
            long expiresAt = ClockMs + RemovalVerdictMs + 10_000L;

            for (int i = 0; i < result.Consumed.Length; i++)
            {
                int rawId = result.Consumed[i];
                if (rawId <= 0) continue;
                uint itemId = (uint)rawId;
                var ev = new OperationRemovalEvidence
                {
                    ItemId = itemId,
                    BubbleId = bubble.BubbleId,
                    BubbleEpoch = bubble.BubbleEpoch,
                    OperationId = result.OperationId,
                    ActorId = actorId,
                    ActorName = actorName,
                    Cause = opCause,
                    CreatedPrefabs = prefabsArr,
                    ExpiresAtMs = expiresAt,
                };

                int pendingAt = _pendingRemovals.FindLastIndex(p =>
                    p.Item.ItemId == itemId && p.BubbleId == bubble.BubbleId &&
                    p.BubbleEpoch == bubble.BubbleEpoch && p.Operation == null);
                if (pendingAt >= 0)
                {
                    _pendingRemovals[pendingAt].Operation = ev;
                    continue;
                }

                for (int j = _recentOperationEvidence.Count - 1; j >= 0; j--)
                {
                    if (_recentOperationEvidence[j].ItemId == itemId || _recentOperationEvidence[j].ExpiresAtMs <= ClockMs)
                        _recentOperationEvidence.RemoveAt(j);
                }
                if (_recentOperationEvidence.Count >= MaxPendingRemovals)
                    _recentOperationEvidence.RemoveAt(0);
                _recentOperationEvidence.Add(ev);
            }
        }

        private OperationRemovalEvidence TakeOperationEvidence(uint itemId, uint bubbleId, uint bubbleEpoch)
        {
            for (int i = _recentOperationEvidence.Count - 1; i >= 0; i--)
            {
                var ev = _recentOperationEvidence[i];
                if (ev.ExpiresAtMs <= ClockMs)
                {
                    _recentOperationEvidence.RemoveAt(i);
                    continue;
                }
                if (ev.ItemId == itemId && ev.BubbleId == bubbleId && ev.BubbleEpoch == bubbleEpoch)
                {
                    _recentOperationEvidence.RemoveAt(i);
                    return ev;
                }
            }
            return null;
        }

        /// <summary>Set by the dedicated server only. Not part of the world.</summary>
        internal WorldEventHistory Diagnostics { get; set; }

        /// <summary>Call before the row becomes a tombstone. The cause is known only after the payment window.</summary>
        private void NoteLeaderRemoval(ActiveBubble bubble, ItemRecord item, WorldClientSession leader, string cause)
        {
            if (Diagnostics == null || item.Placement == ItemPlacementKind.Tombstone) return;
            int earlier = _pendingRemovals.FindIndex(p => p.Item.ItemId == item.ItemId);
            if (earlier >= 0) CloseRemoval(earlier, null); // the item is live, so this writes "returned"
            if (_pendingRemovals.Count >= MaxPendingRemovals) CloseRemoval(0, null);
            if (leader == null) _sessionsByNetId.TryGetValue(bubble.LeaderNetId, out leader);
            float distance = -1f;
            if (leader != null)
            {
                bool known = true;
                Vector3 at = item.LocalPos;
                if (item.VesselId != Guid.Empty)
                {
                    known = Database.Vessels.TryGetValue(item.VesselId, out VesselRecord ship) && ship != null;
                    if (known) at = ship.RealPos;
                }
                else known = item.Placement == ItemPlacementKind.WorldShore;
                if (known) distance = (leader.Routing.RealPos - at).magnitude;
            }
            uint bubbleId = bubble?.BubbleId ?? 0u;
            uint bubbleEpoch = bubble?.BubbleEpoch ?? 0u;
            OperationRemovalEvidence opEvidence = bubble != null ? TakeOperationEvidence(item.ItemId, bubbleId, bubbleEpoch) : null;
            _pendingRemovals.Add(new PendingRemoval
            {
                Item = item.Clone(), Neighbour = LiveTwin(item, 0u)?.ItemId ?? 0u,
                BubbleId = bubbleId, BubbleEpoch = bubbleEpoch,
                Leader = SanitizeForLog(leader?.PlayerName), Distance = distance, Cause = cause,
                Until = ClockMs + RemovalVerdictMs, RemovedUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Operation = opEvidence,
            });
        }

        private void NoteItemsSold(ItemRecord[] rows, WorldClientSession seller)
        {
            if (Diagnostics == null) return;
            foreach (ItemRecord row in rows)
            {
                int at = _pendingRemovals.FindIndex(p => p.Item.ItemId == row.ItemId);
                if (at >= 0) CloseRemoval(at, "sold", seller.PlayerId, seller.PlayerName);
            }
        }

        private void CloseRemoval(int index, string cause, Guid player = default, string playerName = null)
        {
            PendingRemoval gone = _pendingRemovals[index];
            _pendingRemovals.RemoveAt(index);
            ItemRecord item = gone.Item;
            ItemRecord twin = null;
            bool usedOperation = false;
            if (cause == null)
            {
                Database.Items.TryGetValue(item.ItemId, out ItemRecord now);
                if (now != null && now.Placement != ItemPlacementKind.Tombstone) cause = "returned";
                else if (!string.IsNullOrEmpty(now?.TombstoneReason) && now.TombstoneReason != "BubbleDespawn") cause = now.TombstoneReason;
                else if (gone.Cause != null) cause = gone.Cause;
                else if (gone.Operation != null) { cause = gone.Operation.Cause; usedOperation = true; }
                else if ((twin = LiveTwin(item, gone.Neighbour)) != null) cause = "replaced";
                else if (Database.Items.TryGetValue(gone.Neighbour, out ItemRecord other) && other != null && other.Placement != ItemPlacementKind.Tombstone) cause = "duplicate";
                else if (item.MissionIndex >= 0) cause = "mission_cargo";
                else if (gone.Distance > FarFromLeader) cause = "far_from_leader";
                else cause = "unknown";
            }
            var row = new Row
            {
                ["kind"] = "item_removed", ["cause"] = cause, ["itemId"] = item.ItemId, ["prefab"] = item.PrefabIndex,
                ["amount"] = Math.Round(item.Amount, 2), ["place"] = item.Placement.ToString(), ["leader"] = gone.Leader,
                ["removedUtcMs"] = gone.RemovedUtcMs,
            };
            if (item.ParentItemId != 0) row["crate"] = item.ParentItemId;
            if (item.OwnerPlayerId != Guid.Empty) row["ownerId"] = item.OwnerPlayerId.ToString("N");
            if (gone.Distance >= 0f) row["leaderDistance"] = (int)gone.Distance;
            if (twin != null) row["newItemId"] = twin.ItemId;
            if (cause == "duplicate") row["otherItemId"] = gone.Neighbour;
            if (usedOperation && gone.Operation != null)
            {
                row["opId"] = gone.Operation.OperationId;
                if (!string.IsNullOrEmpty(gone.Operation.ActorName)) row["actor"] = gone.Operation.ActorName;
                if (gone.Operation.ActorId != Guid.Empty) row["actorId"] = gone.Operation.ActorId.ToString("N");
                if (gone.Operation.CreatedPrefabs != null && gone.Operation.CreatedPrefabs.Length > 0)
                    row["createdPrefabs"] = gone.Operation.CreatedPrefabs;
            }
            if (player != Guid.Empty) { row["playerId"] = player.ToString("N"); row["name"] = SanitizeForLog(playerName); }
            if (item.VesselId != Guid.Empty && Database.Vessels.TryGetValue(item.VesselId, out VesselRecord ship) && ship != null) row["boat"] = (int)ship.BoatIndex;
            Diagnostics.Append(row);
        }

        private ItemRecord LiveTwin(ItemRecord item, uint except) => item.ParentItemId != 0 ||
            (item.Placement != ItemPlacementKind.VesselDeck && item.Placement != ItemPlacementKind.WorldShore) ? null
            : Database.Items.Values.FirstOrDefault(i => i != null && i.ItemId != item.ItemId && i.ItemId != except && i.PrefabIndex == item.PrefabIndex &&
                i.Placement == item.Placement && i.VesselId == item.VesselId && i.ParentItemId == 0 && (i.LocalPos - item.LocalPos).magnitude < .15f);

        private void NoteLeaders(List<BubbleTransition> transitions)
        {
            if (Diagnostics == null) return;
            foreach (BubbleTransition tr in transitions)
            {
                _sessionsByNetId.TryGetValue(tr.LeaderNetId, out WorldClientSession session);
                string leader = tr.LeaderNetId == 0u ? "" : SanitizeForLog(session?.PlayerName) + " (NetId=" + tr.LeaderNetId.ToString(CultureInfo.InvariantCulture) + ")";
                foreach (ushort boat in tr.SimulatedBoatIndices) NoteBoatLeader(boat, leader, tr.BubbleId, tr.BubbleEpoch, tr.Reason.ToString());
            }
        }

        /// <summary>An empty leader means that nobody simulates the ship.</summary>
        private void NoteBoatLeader(ushort boat, string leader, uint bubble, uint epoch, string reason)
        {
            if (Diagnostics == null) return;
            if (!_boatLeaders.TryGetValue(boat, out string before)) before = "";
            if (before == leader) return;
            _boatLeaders[boat] = leader;
            Diagnostics.Append(new Row
            {
                ["kind"] = "boat_leader", ["boat"] = (int)boat, ["from"] = before, ["to"] = leader,
                ["bubble"] = bubble, ["epoch"] = epoch, ["reason"] = reason,
            });
        }

        private void NotePrepareTimeout(PendingHandover handover, WorldClientSession candidate, bool yields,
            int attempts, long backoffMs, int suppressed)
        {
            if (Diagnostics == null || handover == null || candidate == null) return;
            var row = new Row
            {
                ["kind"] = "boat_prepare_timeout",
                ["boat"] = (int)handover.BoatIndex,
                ["playerId"] = candidate.PlayerId.ToString("N"),
                ["name"] = SanitizeForLog(candidate.PlayerName),
                ["next"] = yields ? "another leader" : "offers paused",
                ["transfer"] = handover.HandoverId,
                ["generation"] = handover.ScopedOffer?.Generation ?? handover.OfferedSnapshot?.Generation ?? 0u,
                ["bubble"] = handover.NewBubbleId,
                ["epoch"] = handover.NewEpoch,
                ["dispatch"] = string.IsNullOrEmpty(handover.LastPrepareDispatch) ? "not_sent" : handover.LastPrepareDispatch,
                ["dispatchCount"] = handover.PrepareDispatchCount,
                ["anyReady"] = handover.AnyReadyReceived,
                ["attempts"] = attempts,
                ["backoffSec"] = (int)(backoffMs / 1000L),
            };
            if (suppressed > 0) row["suppressed"] = suppressed;
            if (!string.IsNullOrEmpty(handover.LastReadyReject)) row["readyReject"] = handover.LastReadyReject;
            Diagnostics.Append(row);
        }

        internal void TickDiagnostics(long clockMs)
        {
            if (Diagnostics == null || clockMs < _nextDiagnosticsMs) return;
            _nextDiagnosticsMs = clockMs + HistoryIntervalMs;
            while (_pendingRemovals.Count > 0 && _pendingRemovals[0].Until <= clockMs) CloseRemoval(0, null);
            for (int i = _recentOperationEvidence.Count - 1; i >= 0; i--)
                if (_recentOperationEvidence[i].ExpiresAtMs <= clockMs)
                    _recentOperationEvidence.RemoveAt(i);
            Diagnostics.Flush();
        }

        private void CloseDiagnostics()
        {
            if (Diagnostics == null) return;
            while (_pendingRemovals.Count > 0) CloseRemoval(0, null);
            Diagnostics.Dispose();
        }
    }
}
