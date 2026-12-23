namespace SailwindCoop.Runtime
{
	// Pure picking rules shared with RuntimeSmoke. The surface angle, clearance and its use by
	// another game mechanic are deliberately not placement criteria.
	internal static class DicePlacementRules
	{
		internal const float Reach = 3f;
		internal const int IgnoreRaycast = 2;
		private const int PointerMask = -604165;
		internal const int Mask = PointerMask | (1 << IgnoreRaycast);

		internal static bool IsPointable(int layer, bool nativeDock)
			=> layer >= 0 && layer < 32 && ((PointerMask & (1 << layer)) != 0 || (layer == IgnoreRaycast && nativeDock));

		// The endpoints of the render ray, not just its unit direction, were mapped to the walk frame.
		internal static float RenderDistance(float physicsHit, float physicsReach)
			=> physicsReach > 0f ? physicsHit / physicsReach * Reach : float.PositiveInfinity;

		internal static bool Prefer(float distance, float best, bool sameHullRenderTwin)
			=> distance >= 0f && distance <= Reach && (distance < best || (sameHullRenderTwin && distance == best));
	}
}
