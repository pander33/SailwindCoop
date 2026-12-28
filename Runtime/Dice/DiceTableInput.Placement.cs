using System.Linq;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
	public sealed partial class DiceTableInput
	{
		private struct PlacementHit
		{
			public RaycastHit Hit;
			public float Distance;
			// Null for the render/world ray; otherwise these are a matched hull and its walk copy.
			public Transform Hull, Walk;
		}

		private bool Placement(Ray ray, out Transform boat, out Vector3 local, out ushort index)
		{
			boat = null; local = default; index = BoatLocator.NoBoat;
			placementFailure = "Aim at a surface within 3 metres.";
			const float reach = DicePlacementRules.Reach;
			var best = new PlacementHit { Distance = float.PositiveInfinity };
			if (FirstPointedHit(ray, reach, null, out var worldHit))
			{
				best.Hit = worldHit;
				best.Distance = worldHit.distance;
			}

			// currentBoat/debugOutCurrentBoat can point to a passing boat. Only the verified pair
			// describes the deck the player is actually on, even when that hull's pivot is far away.
			LocalEmbark.TryGetFrame(out Transform embarked, out Transform walk);
			ConsiderWalk(ray, embarked, walk, ref best);
			// A reachable neighbouring deck may only have geometry on its detached physics copy.
			// The coarse hull search radius matches sitting; it never extends the 3 m pointing ray.
			var boats = BoatLocator.FindAllBoats();
			for (int i = 0; i < boats.Count; i++)
			{
				var hull = boats[i];
				if (hull == null || hull == embarked || !hull.gameObject.activeInHierarchy ||
					(hull.position - ray.origin).sqrMagnitude > 45f * 45f) continue;
				for (int j = 0; j < hull.childCount; j++)
				{
					var marker = hull.GetChild(j).GetComponent<BoatEmbarkCollider>();
					if (marker != null) ConsiderWalk(ray, hull, marker.walkCollider, ref best);
				}
			}

			if (best.Hit.collider == null) return false;
			bool unregisteredBoat = false;
			boat = best.Walk != null ? best.Hull : RenderHull(best.Hit.collider, embarked, out unregisteredBoat);
			if (unregisteredBoat || (boat != null && (index = BoatLocator.IndexOf(boat)) == BoatLocator.NoBoat))
			{
				placementFailure = "A dice table cannot be synced on this boat.";
				return false;
			}
			ushort target = index;
			var mine = MyTable();
			if (boat != null && sync.Tables.Any(t => t != mine && t.State.BoatIndex == target))
			{
				placementFailure = "This boat already has a dice table.";
				return false;
			}
			// A walk collider describes the hit hull, which can be a secondary embark frame.
			Vector3 point = best.Walk != null
				? boat.TransformPoint(best.Walk.InverseTransformPoint(best.Hit.point))
				: best.Hit.point;
			boat = BoatLocator.FindByIndex(index);
			local = boat != null ? boat.InverseTransformPoint(point) : CoordSpace.LocalToReal(point);
			return true;
		}

		private void ConsiderWalk(Ray ray, Transform hull, Transform walk, ref PlacementHit best)
		{
			if (hull == null || walk == null || walk == hull || !walk.gameObject.activeInHierarchy) return;
			Vector3 start = walk.TransformPoint(hull.InverseTransformPoint(ray.origin));
			Vector3 end = walk.TransformPoint(hull.InverseTransformPoint(ray.GetPoint(DicePlacementRules.Reach)));
			Vector3 segment = end - start;
			float length = segment.magnitude;
			if (length <= 0f || !FirstPointedHit(new Ray(start, segment / length), length, walk, out var hit)) return;
			float distance = DicePlacementRules.RenderDistance(hit.distance, length);
			bool ownRenderTwin = best.Walk == null && best.Hit.collider != null && best.Hit.collider.transform.IsChildOf(hull);
			if (!DicePlacementRules.Prefer(distance, best.Distance, ownRenderTwin)) return;
			best = new PlacementHit { Hit = hit, Distance = distance, Hull = hull, Walk = walk };
		}

		private bool FirstPointedHit(Ray ray, float reach, Transform walk, out RaycastHit nearest)
		{
			nearest = default;
			var hits = placementHits;
			int n = Physics.RaycastNonAlloc(ray.origin, ray.direction, hits, reach, DicePlacementRules.Mask, QueryTriggerInteraction.Ignore);
			// A full non-alloc buffer need not contain the nearest hit. Never pick an arbitrary farther collider.
			if (n == hits.Length)
			{
				hits = Physics.RaycastAll(ray.origin, ray.direction, reach, DicePlacementRules.Mask, QueryTriggerInteraction.Ignore);
				n = hits.Length;
			}
			float min = float.PositiveInfinity;
			for (int i = 0; i < n; i++)
			{
				var hit = hits[i]; var col = hit.collider;
				if (col == null || hit.distance >= min) continue;
				int layer = col.gameObject.layer;
				if (!DicePlacementRules.IsPointable(layer, layer == DicePlacementRules.IgnoreRaycast &&
					col.GetComponentInParent<DockPushCol>() != null)) continue;
				if (walk != null && !col.transform.IsChildOf(walk))
				{
					// A loose item's physics body may not be a child of the walk copy.
					var item = PointedItem(col);
					if (item == null || item.currentWalkCol != walk) continue;
				}
				nearest = hit;
				min = hit.distance;
			}
			return nearest.collider != null;
		}

		private static ShipItem PointedItem(Collider col)
		{
			var item = col.GetComponentInParent<ShipItem>();
			if (item != null) return item;
			var body = col.GetComponentInParent<ItemRigidbody>();
			return body != null ? body.GetShipItem() : null;
		}

		private static Transform RenderHull(Collider col, Transform embarked, out bool unregisteredBoat)
		{
			unregisteredBoat = false;
			for (var p = col.transform; p != null; p = p.parent)
			{
				if (BoatLocator.IndexOf(p) != BoatLocator.NoBoat) { unregisteredBoat = false; return p; }
				if (p == embarked || p.CompareTag("Boat") || p.CompareTag("WalkColBoat")) unregisteredBoat = true;
			}
			// Detached item bodies can still have an explicit boat association.
			var item = PointedItem(col);
			if (item != null && item.currentActualBoat != null)
			{
				unregisteredBoat = false;
				return item.currentActualBoat;
			}
			// A vessel without a usable hull id cannot be pinned to the shore instead.
			if (!unregisteredBoat) unregisteredBoat = col.GetComponentInParent<Crest.BoatProbes>() != null;
			return null;
		}
	}
}
