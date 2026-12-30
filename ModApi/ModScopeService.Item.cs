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
			bool ReadItem(uint item, bool explicitInterest);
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

			private bool TryObserve(uint item, out ModItemScopeView view, out GameObject body)
			{
				view = default; body = null;
				var coop = CoopBehaviour.Instance;
				if (!IsReady || coop == null || coop.Dedicated == null || !_owner.Authority.IsBubbleLeader || coop.Items == null ||
					!_owner.Entities.TryGetItem(item, out body) || body == null || _owner.Entities.GetItemSupportBoat(item) != BoatLocator.NoBoat ||
					!coop.Dedicated.TryReadModItemView(_owner.ModId, item, out view) ||
					coop.Items.GetTrackedRevision((int) item) != view.Revision) return false;
				var prefab = body.GetComponent<SaveablePrefab>();
				if (prefab == null || prefab.instanceId != (int) item || prefab.prefabIndex < 0) return false;
				view.Prefab = prefab.prefabIndex;
				return view.Valid;
			}

			private bool GalleyHand(uint item, out bool self)
			{
				self = false;
				if (_owner.ModId != GalleyScopedItem.ModId) return false;
				var coop = CoopBehaviour.Instance;
				return coop?.Items != null && coop.Dedicated != null &&
					coop.Items.TryGalleyHandAuthority(item, coop.Dedicated.ItemLedger, out self);
			}
			public bool RetainsItem(uint item) => GalleyHand(item, out _) || _shore.Contains(item) || _owner.Entities.GetItemSupportBoat(item) != BoatLocator.NoBoat;

			public bool ReadItem(uint item, bool explicitInterest)
			{
				if (GalleyHand(item, out bool self)) { _shore.Forget(item); return self; }
				ushort support = _owner.Entities.GetItemSupportBoat(item);
				if (support != BoatLocator.NoBoat)
				{
					_shore.Forget(item);
					return _owner.Entities.TryGetItem(item, out _) && SimulatesBoat(support);
				}
				if (!TryObserve(item, out var view, out var body)) { _shore.Forget(item); return false; }
				return _shore.Read(view, body, explicitInterest, Clock.ElapsedMilliseconds, frame => Send(frame.Pack()));
			}

			public void AcceptItem(ModItemScopeFrame frame)
			{
				if (!TryObserve(frame.View.Item, out var view, out var body)) { _shore.Forget(frame.View.Item); return; }
				_shore.Receive(frame, view, body, Clock.ElapsedMilliseconds, response => Send(response.Pack()));
			}
		}
	}
}

namespace SailwindCoop.Runtime
{
	public sealed partial class DedicatedClientSession
	{
		// Read-only view for this one mod-owned item. The ordinary admission still
		// owns the immutable join ticket; no mod can manufacture or change it.
		internal bool TryReadModItemView(uint modId, uint item, out ModItemScopeView view)
		{
			view = default;
			var coop = CoopBehaviour.Instance;
			if (_disposed || !HasPublishedWorldSession || coop == null || !ReferenceEquals(coop.Dedicated, this) ||
				!SupportsScopedAuthorityV1 || !MatchesScopedSession(_scopedJoin) || !IsConnected || _serverPeer == null ||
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
