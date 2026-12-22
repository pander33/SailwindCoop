using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.ModApi;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
	// Both clients use the shipping reader and ordinary scoped admission. The
	// "body" references replace Unity objects; world selection is the actual host.
	private static void TestModItemScopeProof(string root)
	{
		const uint item = 70111;
		var mod = V5ScopeMod();
		var cfg = new ServerConfig { WorldId = "mod-shore-scoped", Port = 0, RequireScopedAuthorityV1 = true, UseRealStarterWorld = false };
		var wire = new CapturingTransport();
		using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
		host.Tick(50);
		var record = host.Database.Items[item] = new ItemRecord { ItemId = item, PrefabIndex = 1, LocalPos = new Vector3(900f, 0f, 0f) };
		var idA = IdentityCrypto.GenerateIdentity(); var idB = IdentityCrypto.GenerateIdentity();
		void Join(uint sid, ClientIdentity id, float x)
		{
			var join = ScopedBegin(host, cfg, wire, sid, new Vector3(x, 0f, 0f), modApis: new[] { mod }, reuseIdentity: id);
			ScopedSceneReady(host, join); var fence = ScopedFence(wire, join);
			ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
			Assert(host.Sessions.ById[sid].Stage == PeerJoinStage.Playing && host.Sessions.ById[sid].ScopedGrantSent, "Ordinary scoped admission");
			Move(sid, x);
		}
		void Move(uint sid, float x) => ScopedSend(host, sid, new PlayerStateMsg
		{
			NetId = host.Sessions.ById[sid].NetId,
			Frame = CoordFrame.World,
			Pos = new Vector3(x, 0f, 0f),
			Rot = Quaternion.identity
		});
		long cluster = 100000;
		void Step(int n) { for (int i = 0; i < n; i++) host.StepClustering(cluster += 250, forceRun: true); }
		ModItemScopeView View(uint sid)
		{
			var s = host.Sessions.ById[sid]; return new ModItemScopeView
			{
				Join = s.ScopedJoin,
				Actor = s.NetId,
				Bubble = s.Routing.BubbleId,
				Epoch = s.Routing.BubbleEpoch,
				Mod = mod.ModId,
				Item = item,
				Prefab = record.PrefabIndex,
				Revision = record.ItemRevision
			};
		}
		var a = new ModItemScopeClient(); var b = new ModItemScopeClient(); object bodyA = new object(), bodyB = new object();
		long now = 0;
		var cursors = new Dictionary<uint, int>();
		void Submit(uint sid, ModItemScopeFrame f) => ScopedSend(host, sid, f.Pack());
		bool Read(ModItemScopeClient reader, uint sid, object body) => reader.Read(View(sid), body, true, now, f => Submit(sid, f));
		List<ModItemScopeFrame> Replies(uint sid)
		{
			cursors.TryGetValue(sid, out int from); var list = new List<ModItemScopeFrame>();
			for (int i = from; i < wire.Sent.Count; i++)
				if (wire.Sent[i].SessionId == sid && wire.Sent[i].Msg is BubbleControlEnvelopeMsg e &&
					e.SubType == (ushort) ModBubbleControlSubType.ScopeAuthorityChanged && ModItemScopeFrame.TryRead(e.Payload, false, out var f)) list.Add(f);
			cursors[sid] = wire.Sent.Count; return list;
		}
		ModItemScopeFrame Confirm(ModItemScopeClient reader, uint sid, object body)
		{
			var offer = Replies(sid).Single(x => x.Phase == ModItemScopePhase.Offer);
			Assert(!Read(reader, sid, body), "An offer alone never grants responsibility");
			reader.Receive(offer, View(sid), body, now, f => Submit(sid, f));
			var grant = Replies(sid).Single(x => x.Phase == ModItemScopePhase.Grant);
			Assert(!Read(reader, sid, body), "An acknowledged offer still awaits confirmation");
			reader.Receive(grant, View(sid), body, now, f => Submit(sid, f));
			Assert(Read(reader, sid, body), "Only a confirmation for the same live replica grants the item");
			return grant;
		}
		Join(70, idA, 0); Join(71, idB, 2000); Step(48);
		Assert(View(70).Bubble != View(71).Bubble && host.Sessions.ById[70].Routing.IsBubbleLeader && host.Sessions.ById[71].Routing.IsBubbleLeader,
			"Two ordinary scoped leaders within range of one shore item");
		Assert(Replies(70).Count + Replies(71).Count == 0, "No unsolicited item variant");
		Assert(!Read(a, 70, bodyA) && !Read(b, 71, bodyB) && Replies(71).Count == 0, "Only a requesting selected actor receives an offer");
		var first = Confirm(a, 70, bodyA);
		var frame = first.Pack().Payload;
		Assert(frame.Length == ModItemScopeFrame.Bytes && !ModItemScopeFrame.TryRead(frame.Take(frame.Length - 1).ToArray(), false, out _) &&
			!ModItemScopeFrame.TryRead(frame.Concat(new byte[] { 0 }).ToArray(), false, out _) && !ModItemScopeFrame.TryRead(frame, true, out _) &&
			!ModScopeWire.TryReadAuthorityChanged(frame, out _, out _, out _, out _) &&
			!ModScopeWire.TryReadSceneRequest(first.Reply(ModItemScopePhase.Watch, 0, 0).Pack().Payload, out _, out _, out _, out _, out _, out _),
			"Exact direction/length discriminates the item variant from old readers");
		Move(71, 1725); Step(8); now += ModItemScopeFrame.LeaseMs + 1;
		var withdrawn = Replies(70).Single(x => x.Phase == ModItemScopePhase.Withdraw);
		a.Receive(withdrawn, View(70), bodyA, now, f => Submit(70, f)); a.Receive(first, View(70), bodyA, now, f => Submit(70, f));
		Assert(!Read(a, 70, bodyA) && !Read(b, 71, bodyB), "Handover withdraws old grant; late prior grant cannot resurrect it");
		var second = Confirm(b, 71, bodyB);
		record.LifecycleRevision++; Step(1); // An ownership change can leave ItemRevision unchanged.
		var oldLife = Replies(71).Single(x => x.Phase == ModItemScopePhase.Withdraw);
		b.Receive(oldLife, View(71), bodyB, now, f => Submit(71, f));
		Assert(!Read(b, 71, bodyB), "Lifecycle changes withdraw the old grant independently of item revision");
		now += 1100; Assert(!Read(b, 71, bodyB), "Fresh generation starts unconfirmed");
		var fresh = Confirm(b, 71, bodyB);
		Assert(fresh.Life != second.Life && fresh.Ticket != second.Ticket, "New generation has an independent offer");
		bodyB = new object();
		Assert(!Read(b, 71, bodyB), "Same id and revision on a different native body cannot inherit the prior grant");
		fresh = Confirm(b, 71, bodyB);
		now += ModItemScopeFrame.LeaseMs + 1;
		b.Receive(fresh, View(71), bodyB, now, f => Submit(71, f));
		Assert(!Read(b, 71, bodyB), "Expired or delayed confirmation cannot extend authority");
		host.OnPeerDisconnected(71, "rejoin"); b.Reset(); Join(72, idB, 1725); Step(24); now += 1100;
		b.Receive(fresh, View(72), bodyB, now, f => Submit(72, f));
		Assert(!Read(b, 72, bodyB) && !View(72).Join.Equals(fresh.View.Join), "Same player and same native body still require the new scoped admission");
		var rejoin = Confirm(b, 72, bodyB);
		record.Placement = ItemPlacementKind.PlayerHand; record.HolderPlayerId = idB.PlayerId; Step(1);
		var hand = Replies(72).Single(x => x.Phase == ModItemScopePhase.Withdraw);
		b.Receive(hand, View(72), bodyB, now, f => Submit(72, f));
		Assert(!Read(b, 72, bodyB), "A shore proof does not transfer to another placement, even under the same leader");
		record.Placement = ItemPlacementKind.WorldShore; record.HolderPlayerId = Guid.Empty;
		now += 1100; Assert(!Read(b, 72, bodyB), "Returning to shore needs a fresh grant");
		rejoin = Confirm(b, 72, bodyB);
		record.Placement = ItemPlacementKind.Tombstone; Step(1);
		var removed = Replies(72).Single(x => x.Phase == ModItemScopePhase.Withdraw);
		b.Receive(removed, View(72), bodyB, now, f => Submit(72, f));
		Assert(!Read(b, 72, bodyB), "A removed item cannot keep authority");

		// Polling at frame rate must not cancel an in-flight handshake on a slow route.
		var slow = new ModItemScopeClient();
		var requests = new List<ModItemScopeFrame>();
		bool SlowRead(long t) => slow.Read(rejoin.View, bodyB, true, t, requests.Add);
		Assert(!SlowRead(0) && !SlowRead(1200) && requests.Count == 1, "A pending request has its full lease window");
		var delayed = requests[0].Reply(ModItemScopePhase.Offer, 93, 1);
		slow.Receive(delayed, rejoin.View, bodyB, 1300, requests.Add);
		Assert(!SlowRead(2200) && requests.Count == 2 && requests[1].Phase == ModItemScopePhase.Ack,
			"Keep the current offer and acknowledgement until the original request expires");
		slow.Receive(requests[1].Reply(ModItemScopePhase.Grant, 93, 1), rejoin.View, bodyB, 2400, requests.Add);
		Assert(SlowRead(2400) && !SlowRead(3001), "A slow confirmation is still bounded by the originating request");

		// Bounds are deterministic and independent of simulation speed or Unity time.
		var slots = new ModItemScopeSubscriptions(); var readerBook = new ModItemScopeClient(); var sample = rejoin.View;
		bool Alive(ModItemScopeView _, out uint life) { life = 1; return true; }
		void Watch(uint actor, uint k)
		{
			var v = sample; v.Actor = actor; v.Item = k;
			slots.Receive(new ModItemScopeFrame { Phase = ModItemScopePhase.Watch, View = v, Interest = k, Sequence = 1 }, 0, Alive, _ => { });
		}
		for (uint i = 1; i <= ModItemScopeFrame.PerPeer + 8; i++) Watch(1, i);
		Assert(slots.Count == ModItemScopeFrame.PerPeer, "Per-peer limit");
		for (uint actor = 2; actor < 10; actor++) for (uint i = 1; i <= ModItemScopeFrame.PerPeer; i++) Watch(actor, i);
		Assert(slots.Count == ModItemScopeFrame.Total, "Combined world limit"); slots.RemovePeer(1);
		Assert(slots.Count == ModItemScopeFrame.Total - ModItemScopeFrame.PerPeer, "Disconnect frees only that peer's slots");
		slots.Step(ModItemScopeFrame.ServerExpiryMs, Alive, _ => { }); Assert(slots.Count == 0, "Server expiry clears the entire inactive watch set");
		for (uint i = 1; i <= ModItemScopeFrame.PerMod + 5; i++) { var v = sample; v.Item = i; readerBook.Read(v, bodyB, true, 0, _ => { }); }
		Assert(readerBook.Count == ModItemScopeFrame.PerMod, "Local interest bounded");
		readerBook.Prune(ModItemScopeFrame.InterestMs); Assert(readerBook.Count == 0, "Local inactive interest expires");
	}
}
