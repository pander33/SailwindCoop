using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
	// Bounded by explicit client interest, not by the size of the map or item roster.
	internal sealed class ModItemScopeSubscriptions
	{
		internal delegate bool ReadLife(ModItemScopeView view, out uint life);
		private sealed class Row { internal ModItemScopeFrame Last; internal long Seen; }
		private readonly Dictionary<uint, Dictionary<ulong, Row>> _byActor = new Dictionary<uint, Dictionary<ulong, Row>>();
		private ulong _nextTicket;
		internal int Count { get; private set; }

		private static ulong Key(ModItemScopeView v) => ((ulong) v.Mod << 32) | v.Item;
		internal void RemovePeer(uint actor)
		{
			if (_byActor.TryGetValue(actor, out var rows)) { Count -= rows.Count; _byActor.Remove(actor); }
		}
		private void Retire(Row row, Action<ModItemScopeFrame> send)
		{
			var f = row.Last; var rows = _byActor[f.View.Actor];
			rows.Remove(Key(f.View)); if (rows.Count == 0) _byActor.Remove(f.View.Actor);
			Count--; send(f.Reply(ModItemScopePhase.Withdraw, f.Ticket, f.Life));
		}

		internal void Step(long now, ReadLife read, Action<ModItemScopeFrame> send)
		{
			if (Count == 0) return;
			foreach (var rows in _byActor.Values.ToArray())
				foreach (var row in rows.Values.ToArray())
					if (now - row.Seen >= ModItemScopeFrame.ServerExpiryMs || !read(row.Last.View, out var life) || life != row.Last.Life)
						Retire(row, send);
		}

		internal void Receive(ModItemScopeFrame f, long now, ReadLife read, Action<ModItemScopeFrame> send)
		{
			if (!f.Requested) return;
			var v = f.View; var key = Key(v); Row row = null;
			if (_byActor.TryGetValue(v.Actor, out var rows)) rows.TryGetValue(key, out row);
			if (row != null && (!row.Last.View.Same(v) || row.Last.Interest != f.Interest))
			{
				if (f.Phase != ModItemScopePhase.Watch || f.Interest <= row.Last.Interest) return;
				// Do not let an old, different route release a currently valid observer.
				if (!read(v, out _)) return;
				Retire(row, send); row = null; _byActor.TryGetValue(v.Actor, out rows);
			}
			if (!read(v, out var life) || life == 0 || row != null &&
				(row.Last.Life != life || now - row.Seen >= ModItemScopeFrame.ServerExpiryMs))
			{
				if (row != null) Retire(row, send);
				return;
			}
			if (f.Phase == ModItemScopePhase.Watch)
			{
				if (row == null)
				{
					if (Count >= ModItemScopeFrame.Total || rows?.Count >= ModItemScopeFrame.PerPeer || _nextTicket == ulong.MaxValue) return;
					if (rows == null) _byActor.Add(v.Actor, rows = new Dictionary<ulong, Row>());
					row = new Row { Last = f.Reply(ModItemScopePhase.Offer, ++_nextTicket, life) };
					rows.Add(key, row); Count++;
				}
				else
				{
					if (f.Sequence <= row.Last.Sequence) return;
					row.Last = f.Reply(ModItemScopePhase.Offer, row.Last.Ticket, life);
				}
			}
			else
			{
				if (row == null || row.Last.Ticket != f.Ticket || row.Last.Life != f.Life ||
					f.Sequence < row.Last.Sequence || f.Sequence == row.Last.Sequence && row.Last.Phase != ModItemScopePhase.Offer) return;
				row.Last = f.Reply(ModItemScopePhase.Grant, row.Last.Ticket, life);
			}
			row.Seen = now; send(row.Last);
		}
	}

	public sealed partial class WorldServerHost
	{
		private readonly Stopwatch _modItemClock = Stopwatch.StartNew();
		private bool TryReadModItemLife(ModItemScopeView v, out uint life)
		{
			life = 0;
			if (!_sessionsByNetId.TryGetValue(v.Actor, out var s) || s.Stage != PeerJoinStage.Playing ||
				!s.ScopedGrantSent || s.ScopedResnapshotSent || !s.ScopedJoin.IsValid || !s.ScopedJoin.Equals(v.Join) ||
				s.Routing.BubbleId != v.Bubble || s.Routing.BubbleEpoch != v.Epoch || !s.Routing.IsBubbleLeader ||
				!ModScopeWire.IsScopeAware(s.ModApis, v.Mod) || !Array.Exists(s.EffectiveModApis, e => e != null && e.ModId == v.Mod &&
					(e.NegotiatedFlags & ModScopeWire.ScopesNegotiated) != 0) ||
				!Database.Items.TryGetValue(v.Item, out var item) || item.Placement == ItemPlacementKind.Tombstone ||
				item.ItemRevision != v.Revision || item.PrefabIndex != v.Prefab || item.LifecycleRevision == 0 ||
				ItemAuthority(v.Mod, v.Item, shoreOnly: true) != v.Actor) return false;
			life = item.LifecycleRevision;
			return true;
		}

		private void SendModItemProof(ModItemScopeFrame f)
		{
			if (_sessionsByNetId.TryGetValue(f.View.Actor, out var s) && s.Stage == PeerJoinStage.Playing && s.ScopedJoin.Equals(f.View.Join))
				_transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, f.Pack());
		}
	}
}
