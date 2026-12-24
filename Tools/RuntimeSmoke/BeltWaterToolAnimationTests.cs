using System;
using System.Linq;
using System.IO;
using System.Reflection;
using Mono.Cecil.Cil;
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
            test("Belt lamp visual resolves the native flame field and keeps it separate from its light", () =>
            {
                string game = Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(AssemblyMetadataAttribute), false)
                    .Cast<AssemblyMetadataAttribute>().Single(x => x.Key == "GameDir").Value;
                using (var vanilla = AssemblyDefinition.ReadAssembly(Path.Combine(game, "Sailwind_Data", "Managed", "Assembly-CSharp.dll")))
                using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
                {
                    var lamp = vanilla.MainModule.GetType("ShipItemLight");
                    var set = lamp.Methods.Single(m => m.Name == "SetLight");
                    assert(lamp.Fields.Any(f => f.Name == "particles" && f.FieldType.FullName == "UnityEngine.ParticleSystem") &&
                        Calls(set, "get_emission") && Calls(set, "set_enabled"), "native lamp particle contract changed");
                    var belt = plugin.MainModule.GetType("SailwindCoop.Sync.PlayerBelt");
                    var fields = belt.Methods.Single(m => m.Name == "ResolveLampFields");
                    var build = belt.Methods.Single(m => m.Name == "Build");
                    var fill = belt.Methods.Single(m => m.Name == "Fill");
                    var flame = belt.Methods.Single(m => m.Name == "BuildFlame");
                    var setFlame = belt.Methods.Single(m => m.Name == "SetFlameLit");
                    assert(fields.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "particles") &&
                        Calls(build, flame.Name) && Calls(fill, setFlame.Name) && setFlame.Parameters.Count == 2 &&
                        setFlame.Parameters[1].Name == "lit" && Calls(fill, "set_enabled"),
                        "actual belt render path must apply the synchronized Lit bit to native flame independently of Light");
                    // The single branch for enableLights is the native Light assignment; the call
                    // controlling flame consumes Copy and Lit, never the local/remote role flag.
                    var instructions = fill.Body.Instructions;
                    int flameCall = instructions.ToList().FindIndex(i => i.Operand is MethodReference m && m.Name == setFlame.Name);
                    assert(flameCall >= 2 && instructions[flameCall - 1].OpCode.Name.StartsWith("ldloc") &&
                        instructions[flameCall - 2].OpCode.Name.StartsWith("ldloc"),
                        "flame control must receive the local variables Copy and Lit, not enableLights");
                }
            });
            test("Belt flame clones only a validated inactive visual subtree and does not carry gameplay or extra light", () =>
            {
                using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
                {
                    var belt = plugin.MainModule.GetType("SailwindCoop.Sync.PlayerBelt");
                    var build = belt.Methods.Single(m => m.Name == "BuildFlame");
                    var pure = belt.Methods.Single(m => m.Name == "IsPureFlame");
                    int Index(string name) => build.Body.Instructions.ToList().FindIndex(i => i.Operand is MethodReference m && m.Name == name);
                    assert(Index(pure.Name) >= 0 && Index(pure.Name) < Index("Instantiate") &&
                        Index("SetActive") < Index("Instantiate") && Calls(build, "PlaceLike") &&
                        Calls(pure, "get_subEmittersCount") && Calls(pure, "IsChildOf"),
                        "effect must be proven pure and staged inactive before cloning");
                    var permitted = pure.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldtoken && i.Operand is TypeReference)
                        .Select(i => ((TypeReference)i.Operand).FullName).OrderBy(n => n).ToArray();
                    // Read-only Unity assets inspection on Sailwind 1.0.6: the serialized ShipItemLight
                    // particles references of stock 110 (GO2797/PS6824, sharedassets1.assets), 114
                    // (GO1062/PS4845, sharedassets15.assets), 133 (GO3458/PS4757, sharedassets24.assets)
                    // all target a mixed Cube with these exact six components. The old three-type
                    // allowlist rejected every stock candle lantern; this fixture catches that regression.
                    var nativeCandleCube = new[] { "UnityEngine.Light", "UnityEngine.MeshFilter", "UnityEngine.MeshRenderer",
                        "UnityEngine.ParticleSystem", "UnityEngine.ParticleSystemRenderer", "UnityEngine.Transform" };
                    assert(permitted.SequenceEqual(nativeCandleCube),
                        "the stock candle Cube must be accepted while gameplay component types remain excluded");
                    var suppress = belt.Methods.Single(m => m.Name == "SuppressDuplicateFlamePresentation");
                    int activate = build.Body.Instructions.ToList().FindLastIndex(i => i.Operand is MethodReference m && m.Name == "SetActive");
                    assert(Index(suppress.Name) > Index("Instantiate") && Index(suppress.Name) < activate,
                        "stock mesh/light duplicates must be disabled on the inactive clone before activation");
                    var disabledTypes = suppress.Body.Instructions.Select(i => i.Operand).OfType<GenericInstanceMethod>()
                        .Where(m => m.Name == "GetComponentsInChildren").Select(m => m.GenericArguments.Single().FullName).OrderBy(n => n).ToArray();
                    assert(disabledTypes.SequenceEqual(new[] { "UnityEngine.Light", "UnityEngine.MeshRenderer" }) &&
                        suppress.Body.Instructions.Count(i => i.Operand is MethodReference m && m.Name == "set_enabled" && i.Previous.OpCode == OpCodes.Ldc_I4_0) == 2,
                        "only duplicate Light and MeshRenderer are disabled; ParticleSystemRenderer is retained");
                    assert(Calls(build, "get_lights") && Calls(build, "get_collision") && Calls(build, "get_trigger") &&
                        Calls(build, "set_playOnAwake") && Calls(build, "Stop") && !Calls(build, "SetLight"),
                        "visual clone must not affect fuel, emit another light or interact with gameplay");
                }
            });
            test("Belt flame toggles idempotently and teardown or slot replacement retires the effect", () =>
            {
                using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
                {
                    var belt = plugin.MainModule.GetType("SailwindCoop.Sync.PlayerBelt");
                    var set = belt.Methods.Single(m => m.Name == "SetFlameLit");
                    var fill = belt.Methods.Single(m => m.Name == "Fill");
                    var destroy = belt.Methods.Single(m => m.Name == "Destroy");
                    var clear = belt.Methods.Single(m => m.Name == "Clear");
                    var left = belt.Methods.Single(m => m.Name == "PlayerLeft");
                    var place = belt.Methods.Single(m => m.Name == "PlaceViewForAvatar");
                    int Index(string name) => set.Body.Instructions.ToList().FindIndex(i => i.Operand is MethodReference m && m.Name == name);
                    assert(Index("get_activeSelf") >= 0 && Index("get_activeSelf") < Index("get_emission") &&
                        Calls(set, "set_enabled") && Calls(set, "Play") && Calls(set, "Stop") && Calls(set, "SetActive"),
                        "same Lit snapshot must not restart the flame; off must stop and clear it");
                    assert(Calls(fill, "SetActive") && Calls(fill, "Destroy") && Calls(destroy, "SetActive") &&
                        Calls(destroy, "Destroy") && Calls(clear, destroy.Name) && Calls(left, destroy.Name) && Calls(place, destroy.Name),
                        "slot replacement, disconnect and avatar rebuild must retire the old effect before destruction");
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
