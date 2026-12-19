using System;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
	internal sealed class DeckChartWal : IWalRecordHandler
	{
		private readonly WalTransactionService tx;
		internal DeckChartWal(WalTransactionService tx) { this.tx = tx; }
		public WalOpKind OpKind => WalOpKind.DeckChart;
		internal bool Update(Guid actor, DurableChartSnapshot.Witness w, ulong prior, ChartMark[] rows, out ulong operation)
		{
			operation = 0;
			lock (tx.SyncRoot)
			{
				var db = tx.Database;
				if (prior == 0 || prior == ulong.MaxValue || !db.Players.ContainsKey(actor) ||
					tx.Wal?.CanWriteDurableFeature(DurableWorldFeatures.DeckCharts) != true ||
					DurableChartCheckpoint.Read(db, w.Item, w.Prefab, out var rev, out _) != DurableChartCheckpoint.ReadStatus.Available || rev != prior ||
					!DurableChartSnapshot.TryEncode(w, prior + 1, rows, out var facts) ||
					!DurableChartCheckpoint.TryStage(db, w, w.Prefab, prior + 1, rows, out var bytes)) return false;
				var record = new WalRecord
				{
					OperationId = checked(Math.Max(db.LastOperationId, tx.Wal.LastOperationId) + 1),
					PlayerId = actor,
					OpKind = (ushort) OpKind,
					UtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
					Facts = facts,
					Receipt = Array.Empty<byte>()
				};
				tx.Wal.AppendAndApply(record, id => { db.Sidecars[DurableChartCheckpoint.Sidecar] = bytes; tx.AdvanceOpLocked(id); });
				operation = record.OperationId;
				return true;
			}
		}
		public void ApplyReplay(WalRecord r)
		{
			var db = tx.Database;
			if ((db.RequiredDurableFeatures & DurableWorldFeatures.DeckCharts) == 0 || r.UtcMs <= 0 || r.ClientRequestGuid != Guid.Empty ||
				(r.Receipt?.Length ?? 0) != 0 || !db.Players.ContainsKey(r.PlayerId) ||
				!DurableChartSnapshot.TryDecode(r.Facts, out var w, out var rev, out var rows) || rev <= 1 || !DeckChartWire.Native(w.Prefab) ||
				!DurableChartCheckpoint.TryStage(db, w, w.Prefab, rev, rows, out var bytes, true))
				throw new InvalidDataException("Invalid committed public deck chart operation.");
			db.Sidecars[DurableChartCheckpoint.Sidecar] = bytes;
		}
	}
}
