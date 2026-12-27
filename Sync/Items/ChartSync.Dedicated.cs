using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;
using static SailwindCoop.Net.DeckChartWire;

namespace SailwindCoop.Sync
{
	public sealed partial class ChartSync
	{
		private static bool DeckMode => SessionGateway.IsDedicatedPlaying && CoopBehaviour.Instance?.Dedicated?.DeckCharts == true;
		private sealed class DeckRoute
		{
			internal Frame Accepted, Partial, Oversized;
			internal bool Requested, ForceSnapshot;
			internal ushort Next;
			internal readonly List<ChartMark> Rows = new List<ChartMark>();
			internal readonly Queue<KeyValuePair<ChartAction, ChartMark>> Edits = new Queue<KeyValuePair<ChartAction, ChartMark>>();
			internal float QueryAt;
			internal DeckChartEditRetry Retry;
		}
		private float _deckWaitNoticeAt;
		private void DeckWaitNotice() { if (Time.unscaledTime >= _deckWaitNoticeAt) { _deckWaitNoticeAt = Time.unscaledTime + 2f; CoopBehaviour.Notice("Waiting for the server to confirm this public deck chart."); } }
		private bool LocalDeck(Document doc, out Frame route)
		{
			route = null;
			var coop = CoopBehaviour.Instance; var d = coop?.Dedicated;
			if (!DeckMode || doc?.Map == null || !DeckChartWire.Native(doc.Prefab) || !ItemOwnership.IsPublicOrdinary(doc.Id) ||
				coop.Authority?.HasBubbleAssignment != true || !ItemSync.Instance.TryPublicDeckChart(MapRootOf(doc.Map), doc.Id, out ushort boat) ||
				!d.Bubbles.TryGetKnownVesselState(boat, out var v) || v == null || v.Generation == 0 || v.VesselId == Guid.Empty) return false;
			route = new Frame
			{
				World = d.WorldEpoch,
				Bubble = coop.Authority.ActiveBubbleId,
				Epoch = coop.Authority.ActiveBubbleEpoch,
				Leader = coop.Authority.LeaderNetId,
				Item = (uint) doc.Id,
				Prefab = doc.Prefab,
				Vessel = v.VesselId,
				Generation = v.Generation
			};
			return true;
		}
		private static void Emit(Frame f) => CoopBehaviour.Instance?.Dedicated?.SendMarketEnvelope(f.Pack());
		private static bool LocalWitness(Frame actual, Frame received) => actual.Scope(received) && actual.Vessel == received.Vessel && actual.Generation == received.Generation;
		private static void OversizedNotice() => CoopBehaviour.Notice(
			"Deck chart exceeds 4096 marks. Local view only. Other players may see different marks.");
		private void PollDeck(Document doc)
		{
			if (!LocalDeck(doc, out var current)) { doc.Deck = null; return; }
			var st = doc.Deck ?? (doc.Deck = new DeckRoute());
			if (st.Oversized != null && LocalWitness(current, st.Oversized)) return;
			if (st.Oversized != null || (st.Accepted != null && !LocalWitness(current, st.Accepted))) doc.Deck = st = new DeckRoute();
			float now = Time.unscaledTime;
			if (now >= st.QueryAt)
			{
				var query = (st.Accepted ?? current).Copy(Kind.Query);
				if (st.ForceSnapshot) { query.Revision = 0; st.ForceSnapshot = false; }
				query.Marks = Array.Empty<ChartMark>(); query.Chunk = 0; query.Chunks = 1;
				st.QueryAt = now + (st.Accepted == null ? 1f : 5f); st.Requested = true; Emit(query);
			}
			if (st.Accepted == null || st.Edits.Count == 0) return;
			var retry = st.Retry.Next(now);
			if (retry == DeckChartEditRetry.Step.Expired)
			{
				// Don't let an unconfirmed edit hold all later edits forever.
				// Ask for canonical state rather than treating timeout as refusal.
				st.Edits.Dequeue();
				st.Retry = default;
				st.ForceSnapshot = true;
				st.QueryAt = now;
				CoopBehaviour.Notice("A deck chart edit was not confirmed by the server.");
				return;
			}
			if (retry != DeckChartEditRetry.Step.Send) return;
			var edit = st.Edits.Peek(); var f = st.Accepted.Copy(current.Leader == SessionGateway.LocalNetId() ? Kind.Propose : Kind.Edit);
			f.Marks = new[] { edit.Value }; f.Remove = edit.Key == ChartAction.Remove; f.Chunk = 0; f.Chunks = 1; Emit(f);
		}
		internal void ReceiveDeckChart(Frame f)
		{
			if (!DeckMode || !_documents.TryGetValue((int) f.Item, out var doc) || !LocalDeck(doc, out var local) || !local.Scope(f)) return;
			var st = doc.Deck ?? (doc.Deck = new DeckRoute());
			if (f.Op == Kind.Denied) { doc.Deck = new DeckRoute { QueryAt = Time.unscaledTime + 1 }; return; }
			if (!LocalWitness(local, f) || f.Life == 0) return;
			if (f.Op == Kind.Oversized && st.Accepted == null)
			{
				if (st.Oversized == null) OversizedNotice();
				doc.Deck = new DeckRoute { Oversized = f };
				return;
			}
			if (f.Op == Kind.Unavailable)
			{
				st.QueryAt = Time.unscaledTime + 60f;
				st.Requested = false;
				CoopBehaviour.Notice("The server could not save this chart. Check chart storage capacity.");
				return;
			}
			bool leader = f.Leader == SessionGateway.LocalNetId();
			if (f.Op == Kind.New && leader && f.Revision == 0 && st.Requested && st.Accepted == null)
			{
				// Capture actual native chart, never substitute "not loaded" with an empty document.
				var map = doc.Map;
				if (map == null || map.chartData == null || (map.chartData.lines == null && map.chartData.points == null)) return;
				var original = Capture(map);
				if (original.Count > DeckChartWire.MaxMarks)
				{
					Emit(f.Copy(Kind.Oversized));
					return;
				}
				var seed = original.Values.ToArray();
				for (int i = 0; i < seed.Length; ++i) { seed[i].Id = (uint) i + 1; seed[i].Order = (uint) i + 1; }
				SendRows(f.Copy(Kind.Seed), seed, Emit); return;
			}
			if (f.Op == Kind.Edit && leader && st.Accepted != null && f.Witness(st.Accepted) && f.Revision == st.Accepted.Revision)
			{ Emit(f.Copy(Kind.Propose)); return; }
			if (f.Op != Kind.State || f.Revision == 0 || (st.Accepted != null && f.Witness(st.Accepted) && f.Revision < st.Accepted.Revision)) return;
			if (f.Chunk == 0) { st.Partial = f; st.Next = 0; st.Rows.Clear(); }
			var p = st.Partial;
			if (p == null || !p.Witness(f) || p.Revision != f.Revision || p.Chunks != f.Chunks || st.Next != f.Chunk) return;
			st.Rows.AddRange(f.Marks);
			if (++st.Next != f.Chunks) return;
			var rows = st.Rows.ToArray(); st.Rows.Clear(); st.Partial = null;
			if (!HasUniqueMarkIds(rows)) return;
			// A new leader or a pre-existing checkpoint can supply a smaller snapshot.
			// Never project it over an oversized native original, including on guests.
			if (st.Accepted == null && Capture(doc.Map).Count > DeckChartWire.MaxMarks)
			{
				if (st.Oversized == null) OversizedNotice();
				doc.Deck = new DeckRoute { Oversized = f.Copy(Kind.Oversized) };
				return;
			}
			if (st.Accepted != null && !f.Witness(st.Accepted))
			{
				st.Edits.Clear();
				st.Retry = default;
			}
			st.Oversized = null;
			st.Accepted = f.Copy(Kind.State); st.Accepted.Chunk = 0; st.Accepted.Chunks = 1; st.Accepted.Marks = Array.Empty<ChartMark>();
			doc.Marks.Clear(); foreach (var row in rows) doc.Marks.Add(row.Id, row);
			if (st.Edits.Count > 0)
			{
				var edit = st.Edits.Peek(); bool exists = doc.Marks.TryGetValue(edit.Value.Id, out var committed);
				if (edit.Key == ChartAction.Remove ? !exists : exists && Same(edit.Value, committed))
				{
					st.Edits.Dequeue();
					st.Retry = default;
				}
			}
			Replace(doc, rows);
			LastAction = "server chart " + doc.Id + " revision=" + f.Revision + " marks=" + rows.Length;
		}
	}
}
