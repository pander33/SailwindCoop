using System;
using System.Collections.Generic;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
	// Private to negotiated 1.0.4 Dedicated worlds; no new legacy message number.
	internal static class DeckChartWire
	{
		internal const int MaxMarks = Rows * MaxChunks;
		internal const ushort Subtype = 180, Rows = 128, MaxChunks = 32;
		internal enum Kind : byte { Query, New, Seed, Edit, Propose, State, Denied, Unavailable, Oversized }
		internal sealed class Frame
		{
			internal Kind Op;
			internal ulong World, Revision;
			internal uint Bubble, Epoch, Leader, Item, Life, Generation;
			internal Guid Vessel;
			internal int Prefab;
			internal bool Remove;
			internal ushort Chunk, Chunks = 1;
			internal ChartMark[] Marks = Array.Empty<ChartMark>();
			internal Frame Copy(Kind op) { var f = (Frame) MemberwiseClone(); f.Op = op; return f; }
			internal bool Scope(Frame f) => f != null && World == f.World && Bubble == f.Bubble && Epoch == f.Epoch && Leader == f.Leader && Item == f.Item && Prefab == f.Prefab;
			internal bool Witness(Frame f) => Scope(f) && Life == f.Life && Vessel == f.Vessel && Generation == f.Generation;
			internal WorldAdminEnvelopeMsg Pack()
			{
				var w = new NetDataWriter();
				w.Put((byte) Op); w.Put(World); w.Put(Bubble); w.Put(Epoch); w.Put(Leader); w.Put(Item); w.Put(Prefab);
				w.Put(Life); BubbleWire.PutGuid(w, Vessel); w.Put(Generation); w.Put(Revision);
				w.Put(Remove); w.Put(Chunk); w.Put(Chunks); w.Put((ushort) Marks.Length);
				foreach (var m in Marks) m.Serialize(w);
				return new WorldAdminEnvelopeMsg { SubType = Subtype, Payload = w.CopyData() };
			}
		}
		internal static bool Native(int prefab) => prefab >= 115 && prefab <= 119;
		internal static bool Read(WorldAdminEnvelopeMsg msg, out Frame f)
		{
			f = null;
			const int header = 1 + 8 + 5 * 4 + 4 + 16 + 4 + 8 + 1 + 6;
			if (msg?.SubType != Subtype || msg.Payload == null || msg.Payload.Length < header || msg.Payload.Length > header + Rows * 33) return false;
			var r = new NetDataReader(msg.Payload);
			var h = new Frame
			{
				Op = (Kind) r.GetByte(),
				World = r.GetULong(),
				Bubble = r.GetUInt(),
				Epoch = r.GetUInt(),
				Leader = r.GetUInt(),
				Item = r.GetUInt(),
				Prefab = r.GetInt(),
				Life = r.GetUInt(),
				Vessel = BubbleWire.ReadGuid(r),
				Generation = r.GetUInt(),
				Revision = r.GetULong()
			};
			byte remove = r.GetByte(); h.Remove = remove == 1;
			h.Chunk = r.GetUShort(); h.Chunks = r.GetUShort(); int n = r.GetUShort();
			if ((byte) h.Op > (byte) Kind.Oversized || h.World == 0 || h.Bubble == 0 || h.Epoch == 0 || h.Leader == 0 ||
				h.Item == 0 || h.Item > int.MaxValue || !Native(h.Prefab) || remove > 1 || h.Chunks == 0 || h.Chunks > MaxChunks ||
				h.Chunk >= h.Chunks || n > Rows || r.AvailableBytes != n * 33 || (h.Chunk + 1 < h.Chunks && n != Rows) ||
				(h.Chunks > 1 && n == 0)) return false;
			if (h.Op == Kind.Edit || h.Op == Kind.Propose) { if (n != 1 || h.Chunks != 1 || h.Revision == 0) return false; }
			else if (h.Op != Kind.State && h.Op != Kind.Seed && (n != 0 || h.Chunks != 1)) return false;
			h.Marks = new ChartMark[n];
			for (int i = 0; i < n; ++i)
			{
				var m = new ChartMark(); m.Deserialize(r); if (m.Id == 0 || !Finite(m.X) || !Finite(m.Y) || !Finite(m.EndX) || !Finite(m.EndY)) return false;
				h.Marks[i] = m;
			}
			f = h; return true;
		}
		private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
		internal static bool HasUniqueMarkIds(ChartMark[] marks)
		{
			var ids = new HashSet<ulong>();
			foreach (var mark in marks)
				if (!ids.Add(mark.Id)) return false;
			return true;
		}

		internal static void SendRows(Frame f, ChartMark[] rows, Action<Frame> send)
		{
			if (rows == null || rows.Length > MaxMarks) return;
			int chunks = Math.Max(1, (rows.Length + Rows - 1) / Rows);
			for (int i = 0; i < chunks; ++i)
			{
				var part = f.Copy(f.Op); part.Chunk = (ushort) i; part.Chunks = (ushort) chunks;
				int n = Math.Min(Rows, rows.Length - i * Rows);
				part.Marks = new ChartMark[n]; Array.Copy(rows, i * Rows, part.Marks, 0, n); send(part);
			}
		}
	}
}
