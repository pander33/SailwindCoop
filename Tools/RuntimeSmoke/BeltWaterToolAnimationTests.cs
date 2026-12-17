using System;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;

namespace SailwindCoop.RuntimeSmoke
{
    internal static class BeltWaterToolAnimationTests
    {
        private static bool Calls(MethodDefinition m, string name)
            => m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);

        public static void Run(Action<string, Action> test, Action<bool, string> assert)
        {
            test("Folded stock scopes remain compact in all belt slots without replacing native item state", () =>
            {
                // Sailwind 1.0.3 prefab 160/161/162 mesh spans at native zoom=0.
                foreach (float span in new[] { .856767f, .585273f, .473196f })
                {
                    float scale = AvatarPoseMath.CompactBeltSpyglassScale(span, .7f);
                    assert(scale <= .7f && span * scale <= .34001f && span * scale > .32f,
                        "the folded visual copy is not within the compact size envelope");
                    double radialSpan = span * scale * Math.Cos(82 * Math.PI / 180);
                    assert(radialSpan < .048, "it can still protrude radially along the belt");
                }
                using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
                {
                    var belt = plugin.MainModule.GetType("SailwindCoop.Sync.PlayerBelt");
                    var build = belt.Methods.Single(m => m.Name == "Build");
                    var fill = belt.Methods.Single(m => m.Name == "Fill");
                    var fold = belt.Methods.Single(m => m.Name == "SpyglassRetractionOffset");
                    assert(Calls(build, fold.Name) && Calls(build, "ExtendModelBounds") &&
                           Calls(fill, "CompactBeltSpyglassScale") && Calls(fold, "IsChildOf"),
                        "the live mesh-only belt path does not fold the telescoping sections and then size the copy");
                    assert(!Calls(build, "OnEnterInventory") && !Calls(build, "UpdateCapsuleCol") &&
                           !Calls(fold, "set_localPosition"),
                        "the belt copy must never mutate the prefab or apply native gameplay inventory hooks");
                }
            });
            test("Oar and fishing grips follow their visual carriers, not root axis guesses", () =>
            {
                using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
                {
                    var type = plugin.MainModule.GetType("SailwindCoop.Sync.ItemToolGrips");
                    var oar = type.Methods.Single(m => m.Name == "TryOar");
                    var rod = type.Methods.Single(m => m.Name == "TryRodHandle");
                    var crank = type.Methods.Single(m => m.Name == "TryRodCrank");
                    var hands = plugin.MainModule.GetType("SailwindCoop.Sync.LocalHandProbe");
                    var body = plugin.MainModule.GetType("SailwindCoop.Sync.AvatarBodyEffects");
                    var sample = hands.Methods.Single(m => m.Name == "SampleHands");
                    var lateOar = body.Methods.Single(m => m.Name == "TickRemoteOar");
                    var lateRod = body.Methods.Single(m => m.Name == "ApplyRodGrips");
                    assert(oar.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "waterPos") &&
                           oar.Body.Instructions.Count(i => i.Operand is MethodReference m && m.Name == "TransformPoint") == 2 &&
                           Calls(sample, oar.Name) && Calls(lateOar, oar.Name),
                        "both actor and observer must use the water-position mesh anchor for the oar");
                    assert(Calls(sample, rod.Name) && Calls(lateRod, rod.Name) && Calls(lateRod, crank.Name) &&
                           Calls(rod, "TransformPoint") && Calls(crank, "TransformPoint") &&
                           !Calls(lateRod, "ApplyOverlayHeldItemShift"),
                        "rod hand contact and reel crank must stay on the visual rig without moving its root");
                }
            });
        }
    }
}
