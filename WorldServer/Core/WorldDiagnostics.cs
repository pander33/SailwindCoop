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

        private sealed class PendingRemoval
        {
            internal ItemRecord Item;
            internal uint Neighbour; // an equal item that already lay in the same place
            internal string Leader, Cause;
            internal float Distance;
            internal long Until;
        }

        private readonly List<PendingRemoval> _pendingRemovals = new List<PendingRemoval>();
        private readonly Dictionary<ushort, string> _boatLeaders = new Dictionary<ushort, string>();
        private long _nextDiagnosticsMs;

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
            _pendingRemovals.Add(new PendingRemoval
            {
                Item = item.Clone(), Neighbour = LiveTwin(item, 0u)?.ItemId ?? 0u, Leader = SanitizeForLog(leader?.PlayerName), Distance = distance, Cause = cause, Until = ClockMs + RemovalVerdictMs,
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
            if (cause == null)
            {
                Database.Items.TryGetValue(item.ItemId, out ItemRecord now);
                if (now != null && now.Placement != ItemPlacementKind.Tombstone) cause = "returned";
                else if (!string.IsNullOrEmpty(now?.TombstoneReason) && now.TombstoneReason != "BubbleDespawn") cause = now.TombstoneReason;
                else if (gone.Cause != null) cause = gone.Cause;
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
            };
            if (item.ParentItemId != 0) row["crate"] = item.ParentItemId;
            if (item.OwnerPlayerId != Guid.Empty) row["ownerId"] = item.OwnerPlayerId.ToString("N");
            if (gone.Distance >= 0f) row["leaderDistance"] = (int)gone.Distance;
            if (twin != null) row["newItemId"] = twin.ItemId;
            if (cause == "duplicate") row["otherItemId"] = gone.Neighbour;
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

        private void NotePrepareTimeout(ushort boat, WorldClientSession candidate, bool yields)
        {
            Diagnostics?.Append(new Row
            {
                ["kind"] = "boat_prepare_timeout", ["boat"] = (int)boat, ["playerId"] = candidate.PlayerId.ToString("N"),
                ["name"] = SanitizeForLog(candidate.PlayerName), ["next"] = yields ? "another leader" : "offers paused",
            });
        }

        internal void TickDiagnostics(long clockMs)
        {
            if (Diagnostics == null || clockMs < _nextDiagnosticsMs) return;
            _nextDiagnosticsMs = clockMs + HistoryIntervalMs;
            while (_pendingRemovals.Count > 0 && _pendingRemovals[0].Until <= clockMs) CloseRemoval(0, null);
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
