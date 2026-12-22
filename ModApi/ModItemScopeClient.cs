using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;

namespace SailwindCoop.ModApi
{
	// One small reader per negotiated mod. A read expresses interest; it does not
	// grant anything. Only an offer acknowledged on the same live replica followed
	// by a current server confirmation can make its predicate true.
	internal sealed class ModItemScopeClient
	{
		private sealed class Entry
		{
			internal object Body;
			internal ModItemScopeFrame Frame;
			internal long Used, Sent, ValidUntil;
			internal bool Waiting;
			internal ulong Ticket;
			internal uint Life;
		}

		private readonly Dictionary<uint, Entry> _items = new Dictionary<uint, Entry>();
		private ulong _nextInterest;
		internal void Reset() => _items.Clear();
		internal void Forget(uint id) => _items.Remove(id);
		internal int Count => _items.Count;
		internal bool Contains(uint id) => _items.ContainsKey(id);
		internal void Prune(long now)
		{
			if (_items.Count == 0) return;
			foreach (var id in _items.Where(p => now - p.Value.Used >= ModItemScopeFrame.InterestMs).Select(p => p.Key).ToArray())
				_items.Remove(id);
		}

		internal bool Read(ModItemScopeView view, object body, bool explicitInterest, long now, Action<ModItemScopeFrame> send)
		{
			if (!view.Valid || body == null || send == null) return false;
			_items.TryGetValue(view.Item, out var e);
			if (e != null && (!ReferenceEquals(body, e.Body) || !view.Same(e.Frame.View) || now - e.Used >= ModItemScopeFrame.InterestMs))
			{ _items.Remove(view.Item); e = null; }
			if (e == null)
			{
				if (!explicitInterest || _nextInterest == ulong.MaxValue) return false;
				if (_items.Count >= ModItemScopeFrame.PerMod) { Prune(now); if (_items.Count >= ModItemScopeFrame.PerMod) return false; }
				e = new Entry
				{
					Body = body,
					Sent = now - ModItemScopeFrame.RenewMs,
					Used = now,
					Frame = new ModItemScopeFrame { View = view, Interest = ++_nextInterest }
				};
				_items.Add(view.Item, e);
			}
			if (explicitInterest) e.Used = now;
			// An in-flight WATCH/ACK needs the whole bounded request window. Polling a slow
			// connection faster than its RTT must not supersede each reply before it arrives.
			if (now - e.Sent >= (e.Waiting ? ModItemScopeFrame.LeaseMs : ModItemScopeFrame.RenewMs))
			{
				if (e.Frame.Sequence == ulong.MaxValue) { Forget(view.Item); return false; }
				e.Sent = now; e.Frame.Sequence++; e.Waiting = true;
				// A lost/aged confirmation restarts the exchange, never extends a cached grant.
				if (e.ValidUntil <= now) { e.Ticket = 0; e.Life = 0; }
				e.Frame = e.Frame.Reply(e.Ticket == 0 ? ModItemScopePhase.Watch : ModItemScopePhase.Ack, e.Ticket, e.Life);
				send(e.Frame);
			}
			return e.ValidUntil > now;
		}

		internal void Receive(ModItemScopeFrame incoming, ModItemScopeView current, object body, long now, Action<ModItemScopeFrame> send)
		{
			if (incoming.Requested || !current.Same(incoming.View) || !_items.TryGetValue(current.Item, out var e) ||
				!ReferenceEquals(e.Body, body) || !current.Same(e.Frame.View) || e.Frame.Interest != incoming.Interest) return;
			if (incoming.Phase == ModItemScopePhase.Withdraw)
			{
				// In-flight renewal cannot hide withdrawal of the active generation.
				if (e.Ticket == incoming.Ticket && e.Life == incoming.Life)
				{ e.Ticket = 0; e.Life = 0; e.ValidUntil = 0; e.Waiting = false; }
				return;
			}
			if (e.Frame.Sequence != incoming.Sequence || now - e.Sent >= ModItemScopeFrame.LeaseMs ||
				now - e.Used >= ModItemScopeFrame.InterestMs) return;
			if (incoming.Phase == ModItemScopePhase.Offer && e.Frame.Phase == ModItemScopePhase.Watch)
			{
				e.ValidUntil = 0; e.Ticket = incoming.Ticket; e.Life = incoming.Life;
				e.Frame = incoming.Reply(ModItemScopePhase.Ack, e.Ticket, e.Life);
				send(e.Frame);
			}
			else if (incoming.Phase == ModItemScopePhase.Grant && e.Frame.Phase == ModItemScopePhase.Ack &&
				e.Ticket == incoming.Ticket && e.Life == incoming.Life)
			{
				e.ValidUntil = e.Sent + ModItemScopeFrame.LeaseMs; e.Waiting = false;
			}
		}
	}
}
