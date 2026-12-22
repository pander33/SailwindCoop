using System;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
	// Private item view proof inside 103/105. Zero cannot be an API mod id in the
	// old scene request, and peers without this opt-in never receive item replies.
	internal enum ModItemScopePhase : byte { Watch = 1, Ack, Offer, Grant, Withdraw }

	internal struct ModItemScopeView
	{
		internal ScopedJoinKey Join;
		internal uint Actor, Bubble, Epoch, Mod, Item, Revision;
		internal int Prefab;

		internal bool Valid => Join.IsValid && Actor != 0 && Bubble != 0 && Epoch != 0 && Mod != 0 &&
			Item != 0 && Item <= int.MaxValue && Prefab >= 0 && Revision != 0;
		internal bool Same(ModItemScopeView other) => Join.Equals(other.Join) && Actor == other.Actor &&
			Bubble == other.Bubble && Epoch == other.Epoch && Mod == other.Mod && Item == other.Item &&
			Prefab == other.Prefab && Revision == other.Revision;
	}

	internal struct ModItemScopeFrame
	{
		internal ModItemScopePhase Phase;
		internal ModItemScopeView View;
		internal ulong Interest, Sequence, Ticket;
		internal uint Life;

		internal const int LeaseMs = 3000, RenewMs = 1000, InterestMs = 8000, ServerExpiryMs = 4500;
		internal const int PerMod = 24, PerPeer = 48, Total = 256;
		// Exact size: sentinel/type/phase 6, scoped join 52, observation 28,
		// interest/sequence/ticket 24, lifecycle 4.
		internal const int Bytes = 114;
		internal bool Requested => Phase == ModItemScopePhase.Watch || Phase == ModItemScopePhase.Ack;
		private bool Valid => View.Valid && Interest != 0 && Sequence != 0 &&
			(Phase == ModItemScopePhase.Watch ? Ticket == 0 && Life == 0 :
			Phase >= ModItemScopePhase.Ack && Phase <= ModItemScopePhase.Withdraw && Ticket != 0 && Life != 0);
		internal ModItemScopeFrame Reply(ModItemScopePhase phase, ulong ticket, uint life) =>
			new ModItemScopeFrame { Phase = phase, View = View, Interest = Interest, Sequence = Sequence, Ticket = ticket, Life = life };

		internal BubbleControlEnvelopeMsg Pack()
		{
			var w = new NetDataWriter();
			w.Put(0u); w.Put((byte) ModStateScope.Item); w.Put((byte) Phase); View.Join.Write(w);
			w.Put(View.Actor); w.Put(View.Bubble); w.Put(View.Epoch); w.Put(View.Mod); w.Put(View.Item);
			w.Put(View.Prefab); w.Put(View.Revision); w.Put(Interest); w.Put(Sequence); w.Put(Ticket); w.Put(Life);
			return new BubbleControlEnvelopeMsg
			{
				SubType = (ushort) (Requested ? ModBubbleControlSubType.SceneAuthorityRequest :
				ModBubbleControlSubType.ScopeAuthorityChanged),
				Payload = w.CopyData()
			};
		}

		internal static bool TryRead(byte[] payload, bool request, out ModItemScopeFrame f)
		{
			f = default;
			if (payload == null || payload.Length != Bytes) return false;
			var r = new NetDataReader(payload);
			if (r.GetUInt() != 0u || r.GetByte() != (byte) ModStateScope.Item) return false;
			f.Phase = (ModItemScopePhase) r.GetByte();
			f.View = new ModItemScopeView
			{
				Join = ScopedJoinKey.Read(r),
				Actor = r.GetUInt(),
				Bubble = r.GetUInt(),
				Epoch = r.GetUInt(),
				Mod = r.GetUInt(),
				Item = r.GetUInt(),
				Prefab = r.GetInt(),
				Revision = r.GetUInt()
			};
			f.Interest = r.GetULong(); f.Sequence = r.GetULong(); f.Ticket = r.GetULong(); f.Life = r.GetUInt();
			return r.EndOfData && f.Valid && f.Requested == request;
		}
	}
}
