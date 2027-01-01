using System;
using System.Diagnostics;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.ModApi
{
	internal static partial class ModApiRuntime
	{
		internal interface ModScopePortView
		{
			bool ReadItem(uint item, bool explicitInterest, out bool retain);
			bool RetainsItem(uint item);
			void ResetItems();
			void PruneItems();
			void AcceptItem(ModItemScopeFrame frame);
		}

		private sealed partial class ModScopePort : ModScopePortView
		{
			private readonly ModItemScopeClient _shore = new ModItemScopeClient();
			private static readonly Stopwatch Clock = Stopwatch.StartNew();

			public void ResetItems() => _shore.Reset();
			public void PruneItems() => _shore.Prune(Clock.ElapsedMilliseconds);

			// A native item and its holder can outlive the published grant. Capture both
			// sides of the projection from the same owner for this query, never for a later tick.
			private static bool TryCaptureItemProjection(out ItemSync items, out DedicatedClientSession session)
			{
				items = TryGetPublishedModWorld(out var owner, out session) ? owner.Items : null;
				return items != null;
			}

			private bool TryObserve(ItemSync items, DedicatedClientSession session, uint item,
				out ModItemScopeView view, out GameObject body)
			{
				view = default; body = null;
				if (!session.TryReadModItemView(_owner.ModId, item, out view) ||
					!ModEntityService.TryGetProjectedItem(items, item, out body) ||
					items.GetTrackedRevision((int)item) != view.Revision) return false;
				var prefab = body.GetComponent<SaveablePrefab>();
				if (prefab == null || prefab.instanceId != (int) item || prefab.prefabIndex < 0) return false;
				view.Prefab = prefab.prefabIndex;
				return view.Valid;
			}

			private bool GalleyHand(ItemSync items, DedicatedClientSession session, uint item, out bool self)
			{
				self = false;
				return _owner.ModId == GalleyScopedItem.ModId &&
					items.TryGalleyHandAuthority(item, session.ItemLedger, out self);
			}
			public bool RetainsItem(uint item) =>
				TryCaptureItemProjection(out var items, out var session) &&
				(GalleyHand(items, session, item, out _) || _shore.Contains(item) ||
				 items.GetTrackedItemSupportBoat(item) != BoatLocator.NoBoat);

			public bool ReadItem(uint item, bool explicitInterest, out bool retain)
			{
				retain = false;
				if (!TryCaptureItemProjection(out var items, out var session)) { _shore.Forget(item); return false; }
				if (GalleyHand(items, session, item, out bool self)) { retain = true; _shore.Forget(item); return self; }
				ushort support = items.GetTrackedItemSupportBoat(item);
				if (support != BoatLocator.NoBoat)
				{
					retain = true;
					_shore.Forget(item);
					return ModEntityService.TryGetProjectedItem(items, item, out _) && session.AuthorityInternal?.SimulatesBoat(support) == true;
				}
				if (!TryObserve(items, session, item, out var view, out var body)) { _shore.Forget(item); return false; }
				bool owns = _shore.Read(view, body, explicitInterest, Clock.ElapsedMilliseconds, frame => Send(frame.Pack()));
				// Only actual shore watches consume the network budget. Hand/deck watches
				// are retained even on another player's scope, so ownership changes can notify.
				retain = _shore.Contains(item);
				return owns;
			}

			public void AcceptItem(ModItemScopeFrame frame)
			{
				uint item = frame.View.Item;
				if (!IsReady || !TryCaptureItemProjection(out var items, out var session) ||
					GalleyHand(items, session, item, out _) || items.GetTrackedItemSupportBoat(item) != BoatLocator.NoBoat ||
					!TryObserve(items, session, item, out var view, out var body)) { _shore.Forget(item); return; }
				_shore.Receive(frame, view, body, Clock.ElapsedMilliseconds, response => Send(response.Pack()));
			}
		}
	}
}

namespace SailwindCoop.Runtime
{
	public sealed partial class DedicatedClientSession
	{
		// In p158 the terminal stop path can keep Playing/_joinCommitted temporarily
		// while it clears scoped negotiation. Only gameplay authority requires this fence;
		// a terminal synchronization/receipt can still use the existing transport.
		internal bool HasLiveModAuthorityWorld => !_stopping && !_disposed && HasPublishedWorldSession && IsConnected;

		// Read-only view for this one mod-owned item. The ordinary admission still
		// owns the immutable join ticket; no mod can manufacture or change it.
		internal bool TryReadModItemView(uint modId, uint item, out ModItemScopeView view)
		{
			view = default;
			var coop = CoopBehaviour.Instance;
			if (!HasLiveModAuthorityWorld || coop == null || !ReferenceEquals(coop.Dedicated, this) ||
				!SupportsScopedAuthorityV1 || !MatchesScopedSession(_scopedJoin) || _serverPeer == null ||
				!GameState.playing || GameState.currentlyLoading || !_authority.HasBubbleAssignment || !_authority.IsBubbleLeader ||
				!ItemLedger.TryGet(item, out var known) || known.IsTombstone || known.Revision == 0 || item == 0 || item > int.MaxValue) return false;
			view = new ModItemScopeView
			{
				Join = _scopedJoin,
				Actor = AssignedNetId,
				Bubble = _authority.ActiveBubbleId,
				Epoch = _authority.ActiveBubbleEpoch,
				Mod = modId,
				Item = item,
				Revision = known.Revision
			};
			return true;
		}
	}
}
