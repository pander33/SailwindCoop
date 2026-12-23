using System;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Runtime;

internal static class DicePlacementTests
{
	private static void Check(bool value, string why) { if (!value) throw new Exception(why); }

	internal static void Run(Action<string, Action> test)
	{
		test("dice placement accepts solid pier colliders without enabling unrelated hidden layers", () =>
		{
			const int oldMask = -604165;
			Check((DicePlacementRules.Mask ^ oldMask) == (1 << 2), "only Ignore Raycast is added to the query");
			for (int layer = 0; layer < 32; layer++)
			{
				bool ordinary = (oldMask & (1 << layer)) != 0;
				Check(DicePlacementRules.IsPointable(layer, false) == ordinary, "ordinary layer " + layer);
				Check(DicePlacementRules.IsPointable(layer, true) == (ordinary || layer == 2), "dock layer " + layer);
			}
		});
		test("dice placement compares nearest hits from deck and shore in render metres", () =>
		{
			const float missing = float.PositiveInfinity;
			// Translation and rotation don't change ray fractions. Even a differently scaled walk
			// segment must be compared in visible metres, not its own physics units.
			float deck = DicePlacementRules.RenderDistance(4f, 6f);
			Check(deck == 2f && DicePlacementRules.Prefer(deck, missing, false), "deck hit in range");
			Check(!DicePlacementRules.Prefer(deck, 1.25f, false), "nearer pier or cargo wins");
			Check(DicePlacementRules.Prefer(deck, 2.5f, false), "nearer deck wins from shore");
			Check(DicePlacementRules.Prefer(deck, deck, true) && !DicePlacementRules.Prefer(deck, deck, false),
				"only prefer the walk twin on a tie with its own rendered hull");
			Check(DicePlacementRules.Prefer(3f, missing, false) && !DicePlacementRules.Prefer(3.001f, missing, true) &&
				!DicePlacementRules.Prefer(-1f, missing, false) && !DicePlacementRules.Prefer(float.NaN, missing, true) &&
				!DicePlacementRules.Prefer(missing, missing, true) && !DicePlacementRules.Prefer(DicePlacementRules.RenderDistance(0f, 0f), missing, true),
				"no floating table, degenerate ray or extension beyond the original 3 metres");
		});
		test("dice placement asks for a real hit, not a level floor, four feet or empty clearance", () =>
		{
			// Inspect actual game wiring without instantiating any Unity scene/collider.
			using (var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
			{
				var input = asm.MainModule.Types.Single(t => t.Name == "DiceTableInput");
				MethodReference[] Calls(string method) => input.Methods.Single(m => m.Name == method).Body.Instructions
					.Select(i => i.Operand).OfType<MethodReference>().ToArray();
				var place = Calls("Placement");
				var walk = Calls("ConsiderWalk");
				var probe = Calls("FirstPointedHit");
				bool Has(MethodReference[] calls, string type, string name) =>
					calls.Any(c => c.DeclaringType.Name == type && c.Name == name);
				Check(Has(place, "LocalEmbark", "TryGetFrame") && Has(place, "DiceTableInput", "RenderHull") &&
					Has(place, "BoatLocator", "IndexOf") && Has(place, "CoordSpace", "LocalToReal") &&
					Has(place, "Transform", "InverseTransformPoint"), "use verified hull/walk pair or stable shore coordinates");
				Check(Has(place, "DiceTableInput", "FirstPointedHit") && Has(place, "DiceTableInput", "ConsiderWalk") &&
					Has(walk, "Transform", "InverseTransformPoint") && Has(walk, "Transform", "TransformPoint") &&
					Has(walk, "DiceTableInput", "FirstPointedHit") && Has(walk, "DicePlacementRules", "RenderDistance"),
					"check the pointed segment in both frames, including a rotated or translated deck");
				Check(Has(probe, "Physics", "RaycastNonAlloc") && Has(probe, "Physics", "RaycastAll") &&
					Has(probe, "DicePlacementRules", "IsPointable"), "cast for a physical surface, including full hit buffers");
				var all = place.Concat(walk).Concat(probe).ToArray();
				Check(!all.Any(c => c.Name == "get_normal" || c.Name.StartsWith("OverlapBox", StringComparison.Ordinal) ||
					c is GenericInstanceMethod g && g.GenericArguments.Any(a => a.Name == "GoPointerButton")),
					"slopes, ledges, pointed-at controls and clutter do not veto placement");
			}
		});
	}
}
