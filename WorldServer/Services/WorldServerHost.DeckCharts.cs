using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using static SailwindCoop.Net.DeckChartWire;

namespace SailwindCoop.WorldServer
{
	public sealed partial class WorldServerHost
	{
		private readonly bool DeckChartsEnabled;
		private sealed class ChartSeed
		{
			internal Frame Header;
			internal readonly List<ChartMark> Rows = new List<ChartMark>();
			internal ushort Next;
			internal long Until;
		}
		// Only one incomplete seed per leader; its session, route, custody and revision bind every chunk.
		private readonly Dictionary<uint, ChartSeed> _deckSeeds = new Dictionary<uint, ChartSeed>();
		// Keep the refusal for later guest queries, scoped to this leader and item lifetime.
		private readonly Dictionary<uint, Frame> _oversizedCharts = new Dictionary<uint, Frame>();

		private void PruneOversizedCharts()
		{
			if (_oversizedCharts.Count == 0) return;
			List<uint> stale = null;
			foreach (var pair in _oversizedCharts)
			{
				var ov = pair.Value;
				if (!Database.Items.TryGetValue(pair.Key, out var it) || it == null ||
					it.Placement == ItemPlacementKind.Tombstone || it.LifecycleRevision != ov.Life ||
					!Clusterer.CurrentBubbles.TryGetValue(ov.Bubble, out var cb) ||
					cb.BubbleEpoch != ov.Epoch || cb.LeaderNetId != ov.Leader)
					(stale ?? (stale = new List<uint>())).Add(pair.Key);
			}
			if (stale != null)
				for (int i = 0; i < stale.Count; i++) _oversizedCharts.Remove(stale[i]);
		}
		private void ChartSend(WorldClientSession s, Frame f) => _transport.SendToPeer(s.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, f.Pack());
		private bool ChartRoute(WorldClientSession s, Frame f, out ActiveBubble b)
		{
			b = null;
			return s != null && !IsDraining && s.Stage == PeerJoinStage.Playing && !s.ScopedResnapshotSent && (!RequiresScopedAuthorityV1 || s.ScopedGrantSent) &&
				_onlineSessionByPlayerId.TryGetValue(s.PlayerId, out var bound) && bound == s.SessionId && f.World == Database.WorldEpoch &&
				s.Routing.BubbleId == f.Bubble && s.Routing.BubbleEpoch == f.Epoch &&
				Clusterer.CurrentBubbles.TryGetValue(f.Bubble, out b) && b.BubbleEpoch == f.Epoch && b.LeaderNetId == f.Leader &&
				b.MemberNetIds.Contains(s.NetId);
		}

		internal void RelayChartCursor(WorldClientSession s, ChartCursorMsg cursor, DeliveryMethod method)
		{
			cursor.ActorNetId = s.NetId;
			if (!DeckChartsEnabled) { if (cursor.DeckScope == null) BroadcastWithinBubbleInternal(s, PeerExt.InteractiveChannel, method, cursor); return; }
			if (!CanRelayDeckCursor(s, cursor) || !ChartRoute(s, cursor.DeckScope, out var b)) return;
			foreach (var id in b.MemberNetIds) if (id != s.NetId && _sessionsByNetId.TryGetValue(id, out var other) && ChartRoute(other, cursor.DeckScope, out _)) _transport.SendToPeer(other.SessionId, PeerExt.InteractiveChannel, method, cursor);
		}
		private bool CanRelayDeckCursor(WorldClientSession s, ChartCursorMsg cursor)
		{
			if (!DeckChartsEnabled) return cursor.DeckScope == null;
			var f = cursor.DeckScope;
			if (f == null || f.Item != (uint) cursor.InstanceId || f.Prefab != cursor.PrefabIndex || !ChartRoute(s, f, out var b) ||
				!Guid.TryParse(Database.WorldId, out var world) || !Database.Items.TryGetValue(f.Item, out var item) || item.UnpaidPurchase ||
				!Database.Vessels.TryGetValue(f.Vessel, out var vessel) || !IsItemInBubbleScope(item, b) ||
				IsDeckAuthorityPending(vessel.BoatIndex, f.Item) || Handovers.HasActiveHandover(vessel.BoatIndex) ||
				!_sessionsByNetId.TryGetValue(b.LeaderNetId, out var leader) || !ChartRoute(leader, f, out _) || !CanPublishScopedVessel(leader, vessel.BoatIndex)) return false;
			return new DurableChartSnapshot.Witness(world, f.World, f.Item, f.Prefab, f.Life, f.Vessel, f.Generation)
				.Matches(world, Database.WorldEpoch, f.Prefab, item, vessel);
		}

		private bool PublishChartCheckpoint(byte[] staged)
		{
			lock (WalTx.SyncRoot)
			{
				if (WriteAndPruneCheckpoint(adminBaseline: true,
					prepareSnapshot: db => db.Sidecars[DurableChartCheckpoint.Sidecar] = staged) == null) return false;
				Database.Sidecars[DurableChartCheckpoint.Sidecar] = staged;
				return true;
			}
		}

		internal void HandleDeckChart(WorldClientSession s, WorldAdminEnvelopeMsg msg)
		{
			if (!DeckChartsEnabled || !DeckChartWire.Read(msg, out var f) || !ChartRoute(s, f, out var b)) return;
			var deny = f.Copy(Kind.Denied);
			deny.Vessel = Guid.Empty; deny.Life = deny.Generation = 0; deny.Revision = 0; deny.Chunk = 0; deny.Chunks = 1; deny.Marks = Array.Empty<ChartMark>();
			if (!Guid.TryParse(Database.WorldId, out var world) || !Database.Items.TryGetValue(f.Item, out var item) || item.UnpaidPurchase ||
				!Database.Vessels.TryGetValue(item.VesselId, out var v) || !IsItemInBubbleScope(item, b) ||
				!_sessionsByNetId.TryGetValue(b.LeaderNetId, out var leader) || !ChartRoute(leader, f, out _) ||
				IsDeckAuthorityPending(v.BoatIndex, f.Item) || Handovers.HasActiveHandover(v.BoatIndex) || !CanPublishScopedVessel(leader, v.BoatIndex))
			{ if (f.Op == Kind.Query) ChartSend(s, deny); return; }
			var w = new DurableChartSnapshot.Witness(world, Database.WorldEpoch, f.Item, f.Prefab, item.LifecycleRevision, v.VesselId, v.Generation);
			if (!w.Matches(world, Database.WorldEpoch, f.Prefab, item, v))
			{ if (f.Op == Kind.Query) ChartSend(s, deny); return; }
			var stamp = f.Copy(Kind.State); stamp.Vessel = v.VesselId; stamp.Generation = v.Generation; stamp.Life = item.LifecycleRevision;
			stamp.Chunk = 0; stamp.Chunks = 1; stamp.Marks = Array.Empty<ChartMark>();
			var status = DurableChartCheckpoint.Read(Database, f.Item, f.Prefab, out var prev, out var rows);
			if (f.Op == Kind.Query && s == leader && status == DurableChartCheckpoint.ReadStatus.StaleOrPrivate &&
				f.Vessel == w.Vessel && f.Generation == w.VesselGeneration &&
				DurableChartCheckpoint.TryRebind(Database, w, out var rebound) && PublishChartCheckpoint(rebound))
				status = DurableChartCheckpoint.Read(Database, f.Item, f.Prefab, out prev, out rows);
			stamp.Revision = prev;
			if (_oversizedCharts.TryGetValue(f.Item, out var oversized) &&
				(status != DurableChartCheckpoint.ReadStatus.Missing || !stamp.Witness(oversized)))
			{
				_oversizedCharts.Remove(f.Item);
				oversized = null;
			}
			if (f.Op == Kind.Oversized && s == leader && stamp.Witness(f) &&
				status == DurableChartCheckpoint.ReadStatus.Missing && f.Revision == 0)
			{
				PruneOversizedCharts();
				if (_oversizedCharts.Count < 256 || _oversizedCharts.ContainsKey(f.Item))
					_oversizedCharts[f.Item] = stamp.Copy(Kind.Oversized);
				var reply = stamp.Copy(Kind.Oversized);
				foreach (var id in b.MemberNetIds)
					if (_sessionsByNetId.TryGetValue(id, out var member) && ChartRoute(member, stamp, out _))
						ChartSend(member, reply);
				return;
			}
			if (f.Op == Kind.Query)
			{
				if (status == DurableChartCheckpoint.ReadStatus.Available)
				{
					if (f.Revision != prev || !stamp.Witness(f)) SendRows(stamp, rows, p => ChartSend(s, p));
				}
				else if (oversized != null && s != leader) ChartSend(s, oversized);
				else if (status == DurableChartCheckpoint.ReadStatus.Missing && s == leader) ChartSend(s, stamp.Copy(Kind.New));
				else ChartSend(s, deny);
				return;
			}
			if (!stamp.Witness(f)) return;
			if (f.Op == Kind.Seed && s == leader && status == DurableChartCheckpoint.ReadStatus.Missing && f.Revision == 0)
			{
				long now = CurrentLogicMs();
				if (f.Chunk == 0)
				{
					foreach (var id in _deckSeeds.Where(pair => pair.Value.Until <= now).Select(pair => pair.Key).ToArray()) _deckSeeds.Remove(id);
					if (_deckSeeds.Count >= 64 && !_deckSeeds.ContainsKey(s.SessionId)) return;
					_deckSeeds[s.SessionId] = new ChartSeed { Header = f, Until = now + 8000 };
				}
				if (!_deckSeeds.TryGetValue(s.SessionId, out var a) || a.Until <= now || !a.Header.Witness(f) ||
					a.Header.Chunks != f.Chunks || a.Next != f.Chunk) return;
				a.Rows.AddRange(f.Marks);
				if (++a.Next != f.Chunks) return;
				_deckSeeds.Remove(s.SessionId);
				rows = a.Rows.ToArray();
				if (!DurableChartCheckpoint.TryStage(Database, w, f.Prefab, 1, rows, out var staged))
				{
					ChartSend(s, stamp.Copy(Kind.Unavailable));
					return;
				}
				// Seed includes the exact live item in the checkpoint, even if its drop/creation
				// has not yet been checkpointed. Don't mutate the live document before publication.
				if (!PublishChartCheckpoint(staged)) return;
				stamp.Revision = 1;
			}
			else
			{
				if (status != DurableChartCheckpoint.ReadStatus.Available) return;
				if (f.Revision != prev) { SendRows(stamp, rows, p => ChartSend(s, p)); return; }
				if (f.Op == Kind.Edit && s != leader) { ChartSend(leader, f); return; }
				if (f.Op != Kind.Propose || s != leader) return;
				var m = f.Marks[0]; var changed = new List<ChartMark>(rows);
				int ix = changed.FindIndex(x => x.Id == m.Id);
				if (f.Remove) { if (ix < 0) return; changed.RemoveAt(ix); }
				else if (ix < 0)
				{
					if (changed.Count >= DurableChartSnapshot.MaxMarks) return;
					uint order = changed.Count == 0 ? 0 : changed.Max(x => x.Order);
					if (order == uint.MaxValue) return;
					m.Order = order + 1; changed.Add(m);
				}
				else { m.Order = changed[ix].Order; changed[ix] = m; }
				rows = changed.ToArray();
				if (!new DeckChartWal(WalTx).Update(s.PlayerId, w, prev, rows, out ulong operation)) return;
				// Chart documents are queried only after live grant, never in the bootstrap.
				Economy.ObserveProjectedJoinWrite(operation);
				stamp.Revision = prev + 1;
			}
			foreach (var id in b.MemberNetIds)
				if (_sessionsByNetId.TryGetValue(id, out var receiver) && ChartRoute(receiver, stamp, out _))
					SendRows(stamp, rows, p => ChartSend(receiver, p));
		}
	}
}
