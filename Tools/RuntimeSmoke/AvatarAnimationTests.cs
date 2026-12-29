using System;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;

namespace SailwindCoop.RuntimeSmoke
{
    internal static class AvatarAnimationTests
    {
        public static void Run(Action<string, Action> test, Action<bool, string> assert)
        {
            test("Delayed consumable sounds cannot bind to an incompatible held item or an empty hand", () =>
            {
                foreach (AvatarActionOverlays.HeldPropRole role in Enum.GetValues(typeof(AvatarActionOverlays.HeldPropRole)))
                {
                    assert(AvatarActionOverlays.MatchesHeldAction(AvatarActionOverlays.KindPipeInhale, role) ==
                        (role == AvatarActionOverlays.HeldPropRole.Pipe), "pipe admission " + role);
                    assert(AvatarActionOverlays.MatchesHeldAction(AvatarActionOverlays.KindDrink, role) ==
                        (role == AvatarActionOverlays.HeldPropRole.Bottle || role == AvatarActionOverlays.HeldPropRole.Soup), "drink admission " + role);
                    assert(AvatarActionOverlays.MatchesHeldAction(AvatarActionOverlays.KindElixir, role) ==
                        (role == AvatarActionOverlays.HeldPropRole.Elixir), "elixir admission " + role);
                    assert(AvatarActionOverlays.MatchesHeldAction(AvatarActionOverlays.KindEatLoop, role) ==
                        (role == AvatarActionOverlays.HeldPropRole.Food), "eat admission " + role);
                    assert(AvatarActionOverlays.MatchesHeldAction(AvatarActionOverlays.KindPour, role) ==
                        (role == AvatarActionOverlays.HeldPropRole.Bottle), "pour admission " + role);
                    assert(AvatarActionOverlays.MatchesHeldAction(AvatarActionOverlays.KindKnifeCut, role) ==
                        (role == AvatarActionOverlays.HeldPropRole.Knife), "knife admission " + role);
                    assert(AvatarActionOverlays.MatchesHeldAction(AvatarActionOverlays.KindRodCast, role) ==
                        (role == AvatarActionOverlays.HeldPropRole.Rod), "cast admission " + role);
                    assert(AvatarActionOverlays.MatchesHeldAction(AvatarActionOverlays.KindRiggingClimb, role), "independent gesture");
                }
            });
            test("A player one metre away is aimed at from face to belt, not only at eye level", () =>
            {
                // Measured in game: soles 1.65 m below the eye, head joint level with it.
                var feet = new AvatarPoseMath.Vec3(0f, -1.65f, 1f);
                var head = new AvatarPoseMath.Vec3(0f, 0.02f, 1f);
                float Aim(float pitchDown, float yaw, out float distance)
                {
                    double p = pitchDown * Math.PI / 180, y = yaw * Math.PI / 180;
                    var look = new AvatarPoseMath.Vec3((float)(Math.Sin(y) * Math.Cos(p)), (float)-Math.Sin(p), (float)(Math.Cos(y) * Math.Cos(p)));
                    return AvatarPoseMath.AimAngleToBody(look, feet, head, out distance);
                }
                foreach (float pitch in new[] { 0f, 16f, 31f, 45f })
                    assert(Aim(pitch, 0f, out _) < 0.1f && Aim(pitch, 10f, out _) < 10.1f, "missed the body at pitch " + pitch);
                assert(Aim(16f, 40f, out _) > 25f && Aim(0f, 180f, out _) > 25f && Aim(-40f, 0f, out _) > 25f, "aimed past the body");
                Aim(31f, 0f, out float near);
                assert(Math.Abs(near - 1f) < 1e-3f, "distance is not to the nearest part of the body: " + near);
                var point = AvatarPoseMath.AimAngleToBody(new AvatarPoseMath.Vec3(0f, 0f, 1f), head, head, out _);
                assert(point < 2f, "a zero length body broke the angle: " + point);
                // Horizontal (lying/swimming) body: interior stationary point hits the torso, looking away misses.
                var lieFeet = new AvatarPoseMath.Vec3(-0.8f, -0.5f, 1f);
                var lieHead = new AvatarPoseMath.Vec3(0.8f, -0.5f, 1f);
                float lieHit = AvatarPoseMath.AimAngleToBody(new AvatarPoseMath.Vec3(0f, -0.5f, 1f), lieFeet, lieHead, out float lieDist);
                float lieMiss = AvatarPoseMath.AimAngleToBody(new AvatarPoseMath.Vec3(0f, 1f, 0f), lieFeet, lieHead, out _);
                assert(lieHit < 0.1f && Math.Abs(lieDist - (float)Math.Sqrt(1.25)) < 1e-3f && lieMiss > 90f,
                    "horizontal body aim failed: hit=" + lieHit + " dist=" + lieDist + " miss=" + lieMiss);
                // Eye directly on the body axis (overlapping players): finite, non-matching angle and zero distance.
                float overlap = AvatarPoseMath.AimAngleToBody(
                    new AvatarPoseMath.Vec3(0f, 0f, 1f),
                    new AvatarPoseMath.Vec3(0f, -1.65f, 0f),
                    new AvatarPoseMath.Vec3(0f, 0.02f, 0f), out float overlapDist);
                assert(!float.IsNaN(overlap) && overlap > 89f && overlapDist < 1e-3f,
                    "overlapping body broke aim: angle=" + overlap + " dist=" + overlapDist);
            });
            test("A money handoff must aim at a point of the body within reach", () =>
            {
                var feet = new AvatarPoseMath.Vec3(0f, -1.7f, 2.95f);
                var head = new AvatarPoseMath.Vec3(0f, 0.1f, 2.95f);
                float above = AvatarPoseMath.AimAngleToBody(new AvatarPoseMath.Vec3(0f, -1.1f, 1f), feet, head, 3f, out float distance);
                assert(distance < 3f && above > 25f, "a far foot supplied the aim while the near torso supplied reach: angle=" + above + " distance=" + distance);
                float near = AvatarPoseMath.AimAngleToBody(new AvatarPoseMath.Vec3(0f, -0.18f, 1f), feet, head, 3f, out _);
                assert(near < 1f, "the reachable part of the torso must still be selectable");
                var a = new AvatarPoseMath.Vec3(0f, -1f, 3f);
                var b = new AvatarPoseMath.Vec3(0f, 1f, 3f);
                assert(AvatarPoseMath.AimAngleToBody(new AvatarPoseMath.Vec3(0f, 0f, 1f), a, b, 3f, out _) < 1f,
                    "both endpoints can be outside reach while the middle touches the sphere");

                using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
                var player = plugin.MainModule.Types.Single(type => type.Name == "PlayerSync");
                var aim = player.Methods.Single(method => method.Name == "TryAimedRemote").Body.Instructions.Single(
                    ins => ins.Operand is MethodReference call && call.Name == "AimAngleToRemote");
                var body = player.Methods.Single(method => method.Name == "AimAngleToRemote").Body.Instructions.Single(
                    ins => ins.Operand is MethodReference call && call.Name == "AimAngleToBody");
                assert(aim.Previous.OpCode.Code == Mono.Cecil.Cil.Code.Ldarg_1 &&
                    body.Previous.Previous.OpCode.Code == Mono.Cecil.Cil.Code.Ldarg_3 &&
                    ((MethodReference)body.Operand).Parameters.Count == 5,
                    "live player selection must forward its own maxDistance to the range-limited body test");
            });
            test("Of two players in line the nearer one is aimed at, not the one behind", () =>
            {
                assert(AvatarPoseMath.AimsBetter(5.7f, 1f, 2f, 2.8f) && !AvatarPoseMath.AimsBetter(2f, 2.8f, 5.7f, 1f), "the player behind won");
                assert(AvatarPoseMath.AimsBetter(1f, 2.8f, 22f, 1f) && !AvatarPoseMath.AimsBetter(22f, 1f, 1f, 2.8f), "a look past the nearer player was ignored");
                assert(AvatarPoseMath.AimsBetter(18f, 2f, 21f, 2f) && !AvatarPoseMath.AimsBetter(21f, 2f, 18f, 2f), "side by side the closer to the axis wins");
            });
            test("Native cargo contacts widen with stock shape and remain bounded for sculpture and unknown cargo", () =>
            {
                var small = AvatarPoseMath.CargoHalfGrip(1.056f / 2);
                var large = AvatarPoseMath.CargoHalfGrip(1.270f / 2);
                var sculpture = AvatarPoseMath.CargoHalfGrip(1.508f / 2);
                assert(small > .22f && large > small && sculpture > large && sculpture <= .44f, "wrong crate span");
                assert(AvatarPoseMath.CargoHalfGrip(float.NaN) == 0 && AvatarPoseMath.CargoHalfGrip(float.PositiveInfinity) == 0 &&
                       AvatarPoseMath.CargoHalfGrip(0f) == 0, "invalid dimensions skipped fallback");
            });
            test("Native consumable contact follows the prop and does not rewrite its transform", () =>
            {
                using (var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
                {
                    var p = asm.MainModule.GetType("SailwindCoop.Sync.NativePropContact");
                    var grip = p.Methods.Single(m => m.Name == "TryGrip");
                    var calls = grip.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().ToArray();
                    assert(calls.Any(m => m.Name == "get_center") && calls.Any(m => m.Name == "HeldItemOf") &&
                           !calls.Any(m => m.Name.StartsWith("set_") || m.Name == "SetPositionAndRotation"), "not a read-only contact solve");
                    var remotes = asm.MainModule.GetType("SailwindCoop.Sync.PlayerSync").Methods.Single(m => m.Name == "PlayRemoteActionSound");
                    var order = remotes.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().Select(m => m.Name).ToList();
                    assert(order.IndexOf("Play") >= 0 && order.IndexOf("MatchesHeldAction") > order.IndexOf("Play") &&
                           order.IndexOf("Notify") > order.IndexOf("MatchesHeldAction"), "admission must gate animation, not audio");
                }
            });
            test("AvatarPoseMath.ExtractPlanarVelocity recovers 360-degree forward/back/strafe and guards unlatched world-frame boat drift", () =>
            {
                AvatarPoseMath.ExtractPlanarVelocity(true, 2.5f, 0f, -2.5f, isBoatFrame: true, out float backFwd, out float backStr);
                assert(Math.Abs(backFwd - (-2.5f)) < 1e-4f && Math.Abs(backStr) < 1e-4f, "backward walk velocity not recovered");

                AvatarPoseMath.ExtractPlanarVelocity(true, 2.0f, 1.6f, 1.2f, isBoatFrame: true, out float diagFwd, out float diagStr);
                assert(Math.Abs(diagFwd - 1.2f) < 1e-3f && Math.Abs(diagStr - 1.6f) < 1e-3f, "diagonal strafe velocity distorted");

                // Unlatched world-frame fallback on a fast boat (planar Vel = 9 m/s, deck MoveSpeed = 1.5 m/s) -> safe pure forward
                AvatarPoseMath.ExtractPlanarVelocity(true, 1.5f, 8.0f, 4.0f, isBoatFrame: false, out float safeFwd, out float safeStr);
                assert(Math.Abs(safeFwd - 1.5f) < 1e-4f && Math.Abs(safeStr) < 1e-4f,
                    "unlatched world-frame ship drift leaked into strafe direction");
            });

            test("AvatarPoseMath gait transitions cleanly across idle, walk, run, backward, strafe, and turn-in-place", () =>
            {
                var state = default(AvatarPoseMath.LocomotionState);
                var inp = new AvatarPoseMath.LocomotionInputs
                {
                    Grounded = true,
                    HipHeightM = 0.92f,
                    ThighLenM = 0.42f,
                    ShinLenM = 0.42f,
                };

                // Idle breathing pitches spine sagittally without NaNs
                var idle = AvatarPoseMath.Evaluate(ref state, in inp, 1f / 60f, 1f / 60f);
                AssertFinitePose(in idle, assert, "idle");

                // Walk forward -> triggers both left and right footstep contacts
                inp.ForwardMps = 2.0f;
                int leftSteps = 0, rightSteps = 0;
                AvatarPoseMath.FullBodyPose walkPeak = default;
                float maxWalkElbow = 0f;
                for (int i = 0; i < 120; i++)
                {
                    inp.TimeSec += 1f / 60f;
                    walkPeak = AvatarPoseMath.Evaluate(ref state, in inp, 1f / 60f, 1f / 60f);
                    AssertFinitePose(in walkPeak, assert, "walk");
                    if (state.SteppedLeft) leftSteps++;
                    if (state.SteppedRight) rightSteps++;
                    maxWalkElbow = Math.Max(maxWalkElbow, Math.Abs(walkPeak.ForearmL.Pitch));
                }
                assert(leftSteps >= 2 && rightSteps >= 2, $"expected alternating footstep triggers during walk (L={leftSteps}, R={rightSteps})");

                // Sprint run -> higher forward spine lean & stronger pumped elbow flexion than walk
                inp.ForwardMps = 4.8f;
                float maxRunElbow = 0f;
                float avgRunSpinePitch = 0f;
                for (int i = 0; i < 90; i++)
                {
                    inp.TimeSec += 1f / 60f;
                    var runPose = AvatarPoseMath.Evaluate(ref state, in inp, 1f / 60f, 1f / 60f);
                    AssertFinitePose(in runPose, assert, "run");
                    maxRunElbow = Math.Max(maxRunElbow, Math.Abs(runPose.ForearmL.Pitch));
                    if (i >= 30) avgRunSpinePitch += (runPose.Spine1.Pitch + runPose.Spine2.Pitch);
                }
                avgRunSpinePitch /= 60f;
                assert(maxRunElbow > maxWalkElbow + 25f, $"run elbow flexion ({maxRunElbow:F1}) should exceed walk ({maxWalkElbow:F1})");
                assert(avgRunSpinePitch > 6.5f, $"run should lean torso forward ({avgRunSpinePitch:F1} deg)");

                // Backward walk reverses phase progression cleanly
                inp.ForwardMps = -1.8f;
                inp.StrafeMps = 0f;
                for (int i = 0; i < 30; i++) AvatarPoseMath.Evaluate(ref state, in inp, 1f / 60f, 1f / 60f);
                float phaseBefore = state.Phase;
                AvatarPoseMath.Evaluate(ref state, in inp, 1f / 60f, 1f / 60f);
                float backwardDelta = AvatarPoseMath.RepeatTwoPi(phaseBefore - state.Phase);
                assert(backwardDelta > 0.01f && backwardDelta < 0.5f, "backward walk did not reverse gait phase");

                // Diagonal right strafe twists pelvis right (+Yaw) while counter-twisting spine left (-Yaw)
                inp.ForwardMps = 1.2f;
                inp.StrafeMps = 1.8f;
                float sumHipYaw = 0f, sumSpineCounter = 0f;
                for (int i = 0; i < 90; i++)
                {
                    inp.TimeSec += 1f / 60f;
                    var strPose = AvatarPoseMath.Evaluate(ref state, in inp, 1f / 60f, 1f / 60f);
                    if (i >= 30)
                    {
                        sumHipYaw += strPose.Hips.Yaw;
                        sumSpineCounter += (strPose.Spine1.Yaw + strPose.Spine2.Yaw);
                    }
                }
                assert(sumHipYaw / 60f > 10f && sumSpineCounter / 60f < -8f,
                    "diagonal strafe did not twist pelvis with counter-rotated chest");

                // Stationary turn-in-place produces alternating foot shuffle lift
                inp.ForwardMps = 0f;
                inp.StrafeMps = 0f;
                inp.TurnNorm = 0.75f;
                float maxShuffleKnee = 0f;
                for (int i = 0; i < 90; i++)
                {
                    inp.TimeSec += 1f / 60f;
                    var turnPose = AvatarPoseMath.Evaluate(ref state, in inp, 1f / 60f, 1f / 60f);
                    if (i >= 30) maxShuffleKnee = Math.Max(maxShuffleKnee, turnPose.ShinL.Pitch);
                }
                assert(maxShuffleKnee > 8f, $"turn-in-place did not lift feet ({maxShuffleKnee:F1} deg)");

                // Paused game (dt = 0, poseDt = 0) freezes gait phase and never triggers footsteps
                inp.ForwardMps = 2.4f;
                inp.TurnNorm = 0f;
                AvatarPoseMath.Evaluate(ref state, in inp, 1f / 60f, 1f / 60f);
                float pausedPhase = state.Phase;
                for (int i = 0; i < 120; i++)
                {
                    var pausedPose = AvatarPoseMath.Evaluate(ref state, in inp, 0f, 0f);
                    AssertFinitePose(in pausedPose, assert, "paused");
                    assert(!state.SteppedLeft && !state.SteppedRight, "paused frame triggered a footstep");
                }
                assert(Math.Abs(state.Phase - pausedPhase) < 1e-6f, "paused frame drifted gait phase");
                float twoPi = (float)(Math.PI * 2.0);
                assert(AvatarPoseMath.RepeatTwoPi(-1e-8f) < twoPi && AvatarPoseMath.RepeatTwoPi(-1e-8f) == 0f,
                    "RepeatTwoPi(-1e-8f) must wrap into [0, TwoPi) without returning TwoPi");
            });

            test("AvatarPoseMath crouch keeps soles flat on deck and sit/lean/lie/knockdown produce valid postures", () =>
            {
                var state = default(AvatarPoseMath.LocomotionState);
                var inp = new AvatarPoseMath.LocomotionInputs
                {
                    Grounded = true,
                    TargetCrouch = 1f,
                    HipHeightM = 0.92f,
                    ThighLenM = 0.42f,
                    ShinLenM = 0.42f,
                };
                state.Snap(in inp);
                var crouch = AvatarPoseMath.Evaluate(ref state, in inp, 1f / 60f, 1f / 60f);
                float netFootWorldPitchL = crouch.ThighL.Pitch + crouch.ShinL.Pitch + crouch.FootL.Pitch;
                float netFootWorldPitchR = crouch.ThighR.Pitch + crouch.ShinR.Pitch + crouch.FootR.Pitch;
                assert(Math.Abs(netFootWorldPitchL) < 0.5f && Math.Abs(netFootWorldPitchR) < 0.5f,
                    $"crouched soles should stay parallel to deck (net pitch L={netFootWorldPitchL:F2}, R={netFootWorldPitchR:F2})");
                assert(crouch.RootOffset.Y < -0.30f && crouch.RootOffset.Y > -0.45f,
                    $"unexpected crouch drop {crouch.RootOffset.Y:F3} m");

                // Sit drop matches SitGeometry.ComputeSitDrop
                inp.TargetCrouch = 0f;
                inp.TargetSit = 1f;
                state.Snap(in inp);
                var deck = AvatarPoseMath.Evaluate(ref state, in inp, 1f / 60f, 1f / 60f);
                assert(deck.RootOffset.Y > -0.75f && deck.RootOffset.Y < -0.65f &&
                       deck.ThighL.Pitch + deck.ShinL.Pitch < -35f &&
                       deck.ThighR.Pitch + deck.ShinR.Pitch < -35f,
                    "deck seat needs thigh clearance and shins extending forward");
                inp.TargetSitLedge = 1f;
                state.Snap(in inp);
                var sitLedge = AvatarPoseMath.Evaluate(ref state, in inp, 1f / 60f, 1f / 60f);
                float expectedDrop = SitGeometry.ComputeSitDrop(0.92f);
                assert(Math.Abs(sitLedge.RootOffset.Y - (-expectedDrop)) < 0.02f,
                    $"seated root drop {sitLedge.RootOffset.Y:F3} did not match SitGeometry {-expectedDrop:F3}");

                // StepSignal knockdown code preserves Ground() == StepGround.None for wire backwards compatibility
                byte kdBits = StepSignal.PackKnockdown(inWater: false);
                assert(StepSignal.IsKnockedDown(kdBits), "PackKnockdown should decode as knocked down");
                assert(StepSignal.Ground(kdBits) == StepGround.None, "PackKnockdown must decode as StepGround.None for step audio & old peers");

                inp.Lying = true;
                inp.KnockedDown = false;
                var bedPose = AvatarPoseMath.Evaluate(ref state, in inp, 1f / 60f, 1f / 60f);
                inp.KnockedDown = true;
                var kdPose = AvatarPoseMath.Evaluate(ref state, in inp, 1f / 60f, 1f / 60f);
                assert(Math.Abs(kdPose.UpperArmR.Roll) > Math.Abs(bedPose.UpperArmR.Roll) + 25f,
                    "knockdown pose should sprawl arms wider than peaceful bed sleep");

                // Smooth wake-up blend (Lying=false, LyingBlend=0.5) interpolates between lying and standing
                inp.Lying = false;
                inp.TargetSit = 0f;
                inp.TargetSitLedge = 0f;
                inp.LyingBlend = 0.5f;
                state.Snap(in inp);
                var halfWake = AvatarPoseMath.Evaluate(ref state, in inp, 1f / 60f, 1f / 60f);
                AssertFinitePose(in halfWake, assert, "halfWake");
                assert(Math.Abs(halfWake.UpperArmR.Roll) > 10f && Math.Abs(halfWake.UpperArmR.Roll) < Math.Abs(kdPose.UpperArmR.Roll) - 5f,
                    "LyingBlend=0.5 should smoothly blend limbs between lying and standing");
            });

            test("AvatarPoseMath swimming, airborne jump, landing spring, and sea-legs counter-lean behave physically", () =>
            {
                // Deep-water treading vs active swimming + dive pitch
                var swimState = default(AvatarPoseMath.LocomotionState);
                var swimInp = new AvatarPoseMath.LocomotionInputs
                {
                    InWater = true,
                    Grounded = false,
                    ForwardMps = 0f,
                };
                swimState.Snap(in swimInp);
                var tread = AvatarPoseMath.Evaluate(ref swimState, in swimInp, 1f / 60f, 1f / 60f);
                assert(tread.BodyPitchDeg >= 8f && tread.BodyPitchDeg <= 20f, $"unexpected tread body pitch {tread.BodyPitchDeg:F1}");

                swimInp.ForwardMps = 2.0f;
                swimState.Snap(in swimInp);
                var swimSurface = AvatarPoseMath.Evaluate(ref swimState, in swimInp, 1f / 60f, 1f / 60f);
                assert(swimSurface.BodyPitchDeg > 55f, $"active swimming should pitch horizontally ({swimSurface.BodyPitchDeg:F1})");
                assert(swimSurface.Neck.Pitch + swimSurface.Head.Pitch < -40f, "swimmer head should counter-pitch up to see ahead");

                swimInp.LookPitchDeg = -35f; // diving downward
                swimState.Snap(in swimInp);
                var swimDive = AvatarPoseMath.Evaluate(ref swimState, in swimInp, 1f / 60f, 1f / 60f);
                assert(swimDive.BodyPitchDeg > swimSurface.BodyPitchDeg + 8f, "diving downward should steepen forward swim pitch");

                // Backward swimming stays upright rather than pitching face-down forward
                swimInp.ForwardMps = -1.6f;
                swimInp.LookPitchDeg = 0f;
                swimState.Snap(in swimInp);
                var swimBack = AvatarPoseMath.Evaluate(ref swimState, in swimInp, 1f / 60f, 1f / 60f);
                assert(swimBack.BodyPitchDeg < 20f, $"backward swim should stay upright, got pitch={swimBack.BodyPitchDeg:F1}");

                // Airborne jump -> touchdown landing spring compression -> critically damped return to 0
                var jumpState = default(AvatarPoseMath.LocomotionState);
                var jumpInp = new AvatarPoseMath.LocomotionInputs { Grounded = true };
                jumpState.Snap(in jumpInp);

                jumpInp.Grounded = false;
                jumpInp.VerticalMps = -2.8f;
                for (int i = 0; i < 15; i++)
                    AvatarPoseMath.Evaluate(ref jumpState, in jumpInp, 1f / 60f, 1f / 60f);
                assert(jumpState.AirBlend > 0.6f, "airborne pose did not engage during fall");

                jumpInp.Grounded = true;
                jumpInp.VerticalMps = 0f;
                float peakDrop = 0f;
                for (int i = 0; i < 40; i++)
                {
                    var landPose = AvatarPoseMath.Evaluate(ref jumpState, in jumpInp, 1f / 60f, 1f / 60f);
                    AssertFinitePose(in landPose, assert, "landing");
                    if (i == 0)
                        assert(!jumpState.SteppedLeft && !jumpState.SteppedRight,
                            "landing touchdown must not synthesize phase step on top of StepCadence landing");
                    peakDrop = Math.Max(peakDrop, jumpState.LandingPos);
                }
                assert(peakDrop > 0.025f && peakDrop <= 0.16f, $"landing spring did not compress on impact (peak={peakDrop:F3} m)");
                assert(jumpState.LandingPos < 0.002f, $"landing spring did not settle cleanly ({jumpState.LandingPos:F4} m)");

                // Snap resets LastAirVertMps so stale pre-reactivation fall velocity never leaks into a small hop
                jumpState.LastAirVertMps = -5.5f;
                jumpState.Snap(in jumpInp);
                assert(jumpState.LastAirVertMps == 0f, "LocomotionState.Snap must reset LastAirVertMps");

                // Sea-legs: positive deck roll produces negative spine counter-roll
                var seaState = default(AvatarPoseMath.LocomotionState);
                var seaInp = new AvatarPoseMath.LocomotionInputs { Grounded = true, DeckRollDeg = 14f, DeckPitchDeg = 10f };
                seaState.Snap(in seaInp);
                var seaPose = AvatarPoseMath.Evaluate(ref seaState, in seaInp, 1f / 60f, 1f / 60f);
                assert(seaPose.Spine1.Roll + seaPose.Spine2.Roll < -3.0f, "sea-legs did not counter-lean against deck roll");
                assert(seaPose.Spine1.Pitch + seaPose.Spine2.Pitch < -2.0f, "sea-legs did not counter-lean against deck pitch");
            });

            test("AvatarPoseMath.ComputeWheelRimGrips is C0-continuous, symmetric at neutral 0 deg, periodic mod 3960 deg, and never drops both hands", () =>
            {
                AvatarPoseMath.ComputeWheelRimGrips(0f, out float r0, out float l0, out float rLift0, out float lLift0);
                assert(rLift0 == 0f && lLift0 == 0f, $"both hands should grip rim firmly at neutral 0 deg (rLift={rLift0}, lLift={lLift0})");
                assert(Math.Abs(r0 + l0) < 0.01f && r0 > 45f && r0 < 65f, $"expected symmetric 10-and-2 grip at 0 deg (R={r0:F1}, L={l0:F1})");

                for (float sample = -180f; sample <= 180f; sample += 17.5f)
                {
                    AvatarPoseMath.ComputeWheelRimGrips(sample, out float ra, out float la, out float rla, out float lla);
                    AvatarPoseMath.ComputeWheelRimGrips(sample + 3960f, out float rb, out float lb, out float rlb, out float llb);
                    assert(Math.Abs(ra - rb) < 1e-3f && Math.Abs(la - lb) < 1e-3f &&
                           Math.Abs(rla - rlb) < 1e-4f && Math.Abs(lla - llb) < 1e-4f,
                        $"3960-deg LCM wheel wrap seam mismatch at {sample} deg");
                }

                AvatarPoseMath.ComputeWheelRimGrips(-720f, out float prevR, out float prevL, out _, out _);
                for (float deg = -719.5f; deg <= 720f; deg += 0.5f)
                {
                    AvatarPoseMath.ComputeWheelRimGrips(deg, out float r, out float l, out float rLift, out float lLift);
                    assert(Math.Abs(r - prevR) < 2.6f, $"right wheel hand jumped discontinuously at {deg} deg ({prevR:F1} -> {r:F1})");
                    assert(Math.Abs(l - prevL) < 2.6f, $"left wheel hand jumped discontinuously at {deg} deg ({prevL:F1} -> {l:F1})");
                    assert(r > l + 35f, $"helmsman hands crossed over at {deg} deg (R={r:F1}, L={l:F1})");
                    assert(!(rLift > 0.01f && lLift > 0.01f), $"both hands released the steering wheel simultaneously at {deg} deg");
                    prevR = r;
                    prevL = l;
                }

                // Adaptive arm pole stays finite and shifts forward/upward on overhead reaches
                var lowPole = AvatarPoseMath.ComputeAdaptiveArmPole(1f, 0.1f, -0.8f, 0.4f);
                var highPole = AvatarPoseMath.ComputeAdaptiveArmPole(1f, 0.1f, 0.9f, 0.2f);
                assert(highPole.Z > lowPole.Z + 0.4f && highPole.Y > lowPole.Y + 0.4f,
                    "adaptive arm pole did not shift forward/upward for overhead target");
            });

            test("Local and remote quadrants solve two hands against the item without moving its root", () =>
            {
                using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
                {
                    var effects = plugin.MainModule.GetType("SailwindCoop.Sync.AvatarBodyEffects");
                    var restore = effects.Methods.Single(m => m.Name == "RestoreEyePoseInternal");
                    var restoreOps = restore.Body.Instructions.Select(i => i.Operand).ToArray();
                    assert(restoreOps.OfType<MethodReference>().Any(m => m.Name == "HeldItemOf") &&
                           restoreOps.OfType<MethodReference>().Any(m => m.Name == "GetHeldItem") &&
                           restoreOps.OfType<FieldReference>().Any(v => v.Name == "_presentedLocalPos") &&
                           restoreOps.OfType<FieldReference>().Any(v => v.Name == "_presentedLocalRot"),
                        "presentation cleanup must check holder identity and the pose it wrote before restoring");
                    var late = effects.Methods.Single(m => m.Name == "LateTickHeldItems");
                    var grips = effects.Methods.Single(m => m.Name == "ApplyQuadrantGrips");
                    var calls = grips.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().ToArray();
                    assert(late.Body.Instructions.Count(i => i.Operand is MethodReference m && m.Name == grips.Name) == 2,
                        "the local and remote quadrant paths must share the same held-root grip solver");
                    assert(calls.Count(m => m.Name == "SetTarget") == 2 &&
                           calls.Any(m => m.Name == "get_position") && calls.Any(m => m.Name == "get_rotation") &&
                           !calls.Any(m => m.Name.StartsWith("set_") || m.Name == "SaveEyePose"),
                        "the quadrant grip solver must read the prop and write only the two IK targets");
                    assert(!late.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "SaveEyePose"),
                        "neither quadrant nor raised spyglass should override the world item's root pose");
                }
            });

            test("Spyglass visual pose uses its eye end, clears the head throughout raise, and leaves the item root alone", () =>
            {
                const float clearance = 0.15f;
                // Extents measured from PrefabsDirectory 160/161/162 and the active barrel
                // meshes; native zoom shifts the configured moving parts by -partsMovement..0.
                var stock = new[]
                {
                    new { rear = -.853901f, frontAtMin = .002866f, frontAtMax = .802866f, radius = .160414f },
                    new { rear = -.483901f, frontAtMin = .101372f, frontAtMax = .501372f, radius = .112977f },
                    new { rear = -.363901f, frontAtMin = .109295f, frontAtMax = .409295f, radius = .081826f }
                };
                foreach (var mesh in stock)
                {
                    float oldNear = .21f + mesh.rear; // previous code positioned the root at most .21m ahead
                    assert(oldNear < 0f, "the regression geometry must cross the head plane in the old pose");
                    foreach (float front in new[] { mesh.frontAtMin, mesh.frontAtMax })
                    {
                        float halfLength = (front - mesh.rear) * .5f;
                        var centerFromRear = new AvatarPoseMath.Vec3(0f, 0f, halfLength);
                        var extent = new AvatarPoseMath.Vec3(mesh.radius, mesh.radius, halfLength);
                        float nearAligned = clearance + AvatarPoseMath.SpyglassNearestProjection(
                            centerFromRear, extent, new AvatarPoseMath.Vec3(0f, 0f, 1f));
                        assert(Math.Abs(nearAligned - clearance) < .0001f, "eyepiece moved when zoom changed");
                        const float sin45 = .70710678f;
                        float nearAngled = .14f + AvatarPoseMath.SpyglassNearestProjection(
                            centerFromRear, extent, new AvatarPoseMath.Vec3(sin45, 0f, sin45));
                        assert(Math.Abs(nearAngled - (.14f - sin45 * mesh.radius)) < .0001f,
                            "turning a barrel did not account for its radial silhouette");
                        float midTarget = clearance; // start already clears the established near plane
                        float correction = AvatarPoseMath.SpyglassClearanceCorrection(.35f, nearAngled, clearance, .5f);
                        assert(Math.Abs(nearAngled + correction - midTarget) < .0001f,
                            "barrel clipped through the clearance plane during raise");
                    }
                }
                assert(AvatarPoseMath.SpyglassClearanceCorrection(.03f, .03f, clearance, 0f) == 0f,
                    "lowered pose snapped away from its baseline");
                float mid = AvatarPoseMath.SpyglassClearanceCorrection(.35f, -.12f, clearance, .5f);
                assert(Math.Abs(mid - .27f) < .0001f, "rear sweep clipped through the head mid-transition");
                assert(AvatarPoseMath.SpyglassClearanceCorrection(.35f, .22f, clearance, 1f) == 0f,
                    "a valid pose was unnecessarily moved");
                using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
                {
                    var effects = plugin.MainModule.GetType("SailwindCoop.Sync.AvatarBodyEffects");
                    var method = effects.Methods.Single(m => m.Name == "ApplyRemoteSpyglass");
                    var calls = method.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().ToArray();
                    assert(calls.Any(m => m.Name == "TryGetGeometry") && calls.Any(m => m.Name == "SetPositionAndRotation") &&
                           calls.Any(m => m.Name == "SpyglassClearanceCorrection") && calls.Count(m => m.Name == "SetTarget") == 2 &&
                           !calls.Any(m => m.Name == "SaveEyePose" || m.Name == "get_transform"),
                        "remote presentation must use the mesh geometry and write only the model and its two hand grips");
                }
            });

            test("Held prop action ends on drop or replacement, not on ordinary avatar gestures", () =>
            {
                var ov = new AvatarActionOverlays();
                ov.ObserveHeldItem(71);
                ov.Notify(AvatarActionOverlays.KindEatLoop, 1, 0, 0f);
                assert(!ov.ObserveHeldItem(71) && ov.Evaluate(.2f, 0f, 0f, false, false, out var eat)
                    && eat.Kind == AvatarActionOverlays.KindEatLoop, "same prop lost its action");
                assert(ov.ObserveHeldItem(72) && !ov.Evaluate(.21f, 0f, 0f, false, false, out _),
                    "old food action moved the replacement prop");
                ov.Notify(AvatarActionOverlays.KindDrink, 0, 0, 1f);
                assert(ov.ObserveHeldItem(0) && !ov.Evaluate(1.1f, 0f, 0f, false, false, out _),
                    "dropped prop kept its drink pose");
                ov.Notify(AvatarActionOverlays.KindRiggingClimb, 0, 0, 2f);
                ov.ObserveHeldItem(73);
                ov.ObserveHeldItem(0);
                assert(ov.Evaluate(2.3f, 0f, 0f, false, false, out var climb) && climb.HasClimbLegs,
                    "changing prop cancelled an independent climbing gesture");
                assert(AvatarPoseMath.HeldOverlayReturnWeight(0f) == 1f &&
                       Math.Abs(AvatarPoseMath.HeldOverlayReturnWeight(.09f) - .5f) < .001f &&
                       AvatarPoseMath.HeldOverlayReturnWeight(.18f) == 0f &&
                       AvatarPoseMath.HeldOverlayReturnWeight(10f) == 0f,
                    "an unreachable base grip retained a displacement after the return window");
            });

            test("AvatarActionOverlays drives one-shots, sustained eating/pipe/reel loops, and alternating rigging climb steps", () =>
            {
                var ov = new AvatarActionOverlays();

                ov.Notify(AvatarActionOverlays.KindDrink, 0, 0, 10.0f);
                assert(ov.Evaluate(10.5f, 0f, 0f, lying: false, emoteActive: false, out var drink) &&
                       drink.Active && drink.RightHand && drink.OverridesHeldItem && drink.HasRightWrist && drink.HeadAdd.Pitch < -8f,
                    "Drink overlay did not raise right hand to mouth with OverridesHeldItem and tilt head back");
                assert(!ov.Evaluate(10.5f, 0f, 0f, lying: true, emoteActive: false, out _),
                    "Overlays must stay off while lying");
                assert(!ov.Evaluate(12.0f, 0f, 0f, lying: false, emoteActive: false, out _),
                    "Drink one-shot did not expire after duration");

                // Pipe inhale loop cancelled immediately by PipeExhale one-shot
                ov.Notify(AvatarActionOverlays.KindPipeInhale, 1, 0, 20.0f);
                assert(ov.Evaluate(21.0f, 0f, 0f, false, false, out var inhale) && inhale.RightHand, "PipeInhale loop not active");
                ov.Notify(AvatarActionOverlays.KindPipeExhale, 0, 30, 21.2f);
                assert(ov.Evaluate(21.5f, 0f, 0f, false, false, out var exhale) && exhale.HeadAdd.Pitch < -2f, "PipeExhale did not replace inhale");
                assert(!ov.Evaluate(24.0f, 0f, 0f, false, false, out _), "PipeInhale remained stuck after PipeExhale finished");

                // Rigging climb alternates leading knee lift on consecutive steps
                ov.Notify(AvatarActionOverlays.KindRiggingClimb, 0, 0, 30.0f);
                assert(ov.Evaluate(30.34f, 0f, 0f, false, false, out var climb1) && climb1.HasClimbLegs, "first climb step missing");
                ov.Notify(AvatarActionOverlays.KindRiggingClimb, 0, 0, 31.0f);
                assert(ov.Evaluate(31.34f, 0f, 0f, false, false, out var climb2) && climb2.HasClimbLegs, "second climb step missing");
                assert((climb1.ShinLAdd.Pitch > 10f) != (climb2.ShinLAdd.Pitch > 10f),
                    "consecutive RiggingClimb events did not alternate left/right leg lift");

                // BroomSweep adds torso/head sway while leaving both hands anchored to the 3D broom shaft
                ov.Notify(AvatarActionOverlays.KindBroomSweep, 0, 0, 40.0f);
                assert(ov.Evaluate(40.2f, 0f, 0f, false, false, out var sweep) &&
                       sweep.Active && !sweep.LeftHand && !sweep.RightHand && Math.Abs(sweep.SpineAdd.Yaw) > 2f,
                    "BroomSweep should drive torso/head sway without detaching hands from the 3D broom");

                // Tool & eating overlays carry 1-handed props; yawn wrist ramps smoothly from 0 at start
                ov.Notify(AvatarActionOverlays.KindAxeSwing, 0, 0, 50.0f);
                assert(ov.Evaluate(50.25f, 0f, 0f, false, false, out var axe) && axe.RightHand && axe.OverridesHeldItem,
                    "AxeSwing must set OverridesHeldItem so held axe swings with the arm");
                ov.Notify(AvatarActionOverlays.KindEatLoop, 1, 0, 60.0f);
                assert(ov.Evaluate(60.2f, 0f, 0f, false, false, out var eat) && eat.RightHand && eat.OverridesHeldItem,
                    "EatLoop must set OverridesHeldItem so held food rises to mouth");
                ov.Notify(AvatarActionOverlays.KindSleepBreath, 0, 0, 70.0f);
                assert(ov.Evaluate(70.001f, 0f, 0f, false, false, out var yawnStart) && Math.Abs(yawnStart.RightWrist.Yaw) < 1f,
                    "Awake yawn wrist must ramp smoothly from 0 deg at start");

                // Tool overlays populate wrist orientations and swing rotation deltas
                ov.Notify(AvatarActionOverlays.KindAxeSwing, 0, 0, 80.0f);
                assert(ov.Evaluate(80.30f, 0f, 0f, false, false, out var axeSwing) &&
                       axeSwing.HasRightWrist && Math.Abs(axeSwing.HeldItemRotDelta.Pitch) > 10f,
                    "AxeSwing must emit HeldItemRotDelta for held tool pitch swing");
                ov.Notify(AvatarActionOverlays.KindKnifeCut, 0, 0, 82.0f);
                assert(ov.Evaluate(82.12f, 0f, 0f, false, false, out var knife) &&
                       knife.HasRightWrist && Math.Abs(knife.HeldItemRotDelta.Pitch) > 4f,
                    "KnifeCut must set wrist orientation and tool rotation");
                ov.Notify(AvatarActionOverlays.KindOakumCaulk, 0, 0, 84.0f);
                assert(ov.Evaluate(84.26f, 0f, 0f, false, false, out var oakum) &&
                       oakum.HasRightWrist && Math.Abs(oakum.HeldItemRotDelta.Pitch) > 5f,
                    "OakumCaulk must set wrist orientation and tool rotation");
                ov.Notify(AvatarActionOverlays.KindRodCast, 0, 0, 86.0f);
                assert(ov.Evaluate(86.42f, 0f, 0f, false, false, out var cast) &&
                       cast.HasRightWrist && Math.Abs(cast.HeldItemRotDelta.Pitch) > 8f,
                    "RodCast must set wrist orientation and rod pitch swing");
                assert(ov.Evaluate(86.675f, 0f, 0f, false, false, out var castEnd) &&
                       Math.Abs(castEnd.HeldItemRotDelta.Pitch) < 2f,
                    $"RodCast must recover smoothly near 0 at end of cast (got {castEnd.HeldItemRotDelta.Pitch:F1} deg)");
                ov.Notify(AvatarActionOverlays.KindRiggingClimb, 0, 0, 88.0f);
                assert(ov.Evaluate(88.34f, 0f, 0f, false, false, out var climbWrists) &&
                       climbWrists.HasRightWrist && climbWrists.HasLeftWrist,
                    "RiggingClimb must orient both wrists on rope rungs");
            });

            test("Anatomical joint clamps cap crouch-walk knee/ankle stacking, emote lower-body stays grounded, and arm IK uses twist-free plane frames", () =>
            {
                // Crouch-walk must never hyperflex knees (> 128 deg) or ankles (< -56 deg)
                var st = default(AvatarPoseMath.LocomotionState);
                var inp = new AvatarPoseMath.LocomotionInputs
                {
                    Grounded = true,
                    TargetCrouch = 1f,
                    ForwardMps = 2.6f,
                    LookPitchDeg = 55f,
                    HipHeightM = 0.92f,
                    ThighLenM = 0.42f,
                    ShinLenM = 0.42f,
                };
                st.Snap(in inp);
                for (int i = 0; i < 120; i++)
                {
                    inp.TimeSec += 1f / 60f;
                    var p = AvatarPoseMath.Evaluate(ref st, in inp, 1f / 60f, 1f / 60f);
                    AssertFinitePose(in p, assert, "crouch-walk");
                    assert(p.ShinL.Pitch >= 0f && p.ShinL.Pitch <= 128.01f &&
                           p.ShinR.Pitch >= 0f && p.ShinR.Pitch <= 128.01f,
                        $"crouch-walk knee exceeded anatomical clamp (L={p.ShinL.Pitch:F1}, R={p.ShinR.Pitch:F1})");
                    assert(p.FootL.Pitch >= -56.01f && p.FootL.Pitch <= 48.01f &&
                           p.FootR.Pitch >= -56.01f && p.FootR.Pitch <= 48.01f,
                        $"crouch-walk ankle exceeded anatomical clamp (L={p.FootL.Pitch:F1}, R={p.FootR.Pitch:F1})");
                }

                // ApplyEmoteLowerBody shifts weight and keeps soles flat when standing, and is a no-op when standMask == 0
                AvatarPoseMath.FullBodyPose stand = default;
                AvatarPoseMath.ApplyEmoteLowerBody(ref stand, -0.02f, 0.3f, new AvatarPoseMath.BoneEuler(0f, 4f, 2f), 1f);
                assert(Math.Abs(stand.RootOffset.X - (-0.02f)) < 1e-4f && stand.RootOffset.Y < -0.005f,
                    "emote lower-body did not shift weight and soften knees");
                float netSole = stand.ThighL.Pitch + stand.ShinL.Pitch + stand.FootL.Pitch;
                assert(Math.Abs(netSole) < 1e-3f, $"emote knee bounce tilted sole off deck (net={netSole:F2})");

                AvatarPoseMath.FullBodyPose seated = default;
                AvatarPoseMath.ApplyEmoteLowerBody(ref seated, -0.02f, 0.3f, new AvatarPoseMath.BoneEuler(0f, 4f, 2f), 0f);
                assert(seated.RootOffset.X == 0f && seated.ShinL.Pitch == 0f, "emote lower-body leaked when standMask == 0");

                using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
                {
                    var ik = plugin.MainModule.GetType("SailwindCoop.Sync.AvatarArmIk");
                    var solve = ik.Methods.Single(m => m.Name == "SolveArmKinematics");
                    var calls = solve.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().Select(m => m.Name).ToArray();
                    assert(calls.Contains("LookRotation") && calls.Contains("AngleAxis"),
                        "AvatarArmIk.SolveArmKinematics must use plane-aligned LookRotation + forearm AngleAxis pronation split");
                }
            });

            test("AvatarEmoteMath dances, stances, gestures, beat-sync lockstep, wheel pages, and cancellation rules hold", () =>
            {
                // 1. Wheel pages: 2 full pages, no duplicates, no empty labels
                assert(AvatarEmoteMath.WheelPages.Length == 2 &&
                       AvatarEmoteMath.WheelPageTitles.Length == 2, "expected 2 wheel pages");
                var seen = new System.Collections.Generic.HashSet<EmoteId>();
                for (int p = 0; p < AvatarEmoteMath.WheelPages.Length; p++)
                {
                    var page = AvatarEmoteMath.WheelPages[p];
                    assert(page.Length == 12, $"page {p} expected 12 sectors, got {page.Length}");
                    foreach (var id in page)
                    {
                        assert(id != EmoteId.None, "None in wheel page");
                        assert(seen.Add(id), "duplicate emote across wheel pages: " + id);
                        assert(!string.IsNullOrEmpty(AvatarEmoteMath.Label(id)), "missing label for " + id);
                    }
                }

                // 2. Every animated EmoteId evaluates cleanly across its full curve and stays inside anatomical clamps
                EmoteId[] allAnimated =
                {
                    EmoteId.Wave, EmoteId.LandHo, EmoteId.Salute, EmoteId.ComeHere, EmoteId.Clap,
                    EmoteId.Shrug, EmoteId.Hooray, EmoteId.Point, EmoteId.Offer, EmoteId.Cheers,
                    EmoteId.SeaJig, EmoteId.TavernStomp, EmoteId.Sway, EmoteId.Nod, EmoteId.HeadShake,
                    EmoteId.Facepalm, EmoteId.WipeBrow, EmoteId.Bow, EmoteId.HatTip,
                    EmoteId.CrossedArms, EmoteId.HandsOnHips, EmoteId.Squats,
                };
                foreach (var id in allAnimated)
                {
                    float dur = AvatarEmoteMath.Duration(id);
                    assert(AvatarEmoteMath.Evaluate(id, 0.58f, 580L, 0f, 0f, true, 0.42f, 0.42f, out var busy) &&
                           !busy.Right && !busy.HasRightWrist, "gesture stole occupied right hand: " + id);
                    if (id == EmoteId.Wave || id == EmoteId.Offer)
                        assert(busy.Left, "one-handed gesture must switch to free hand");
                    if (id == EmoteId.Cheers)
                        assert(busy.Toast > 0.95f, "toast must carry the held cup through the clink");
                    assert(dur > 0f, "zero duration for " + id);
                    float sampleSpan = Math.Min(dur * 0.95f, 3.0f);
                    for (int step = 0; step < 30; step++)
                    {
                        float elapsed = 0.05f + sampleSpan * (step / 29f);
                        long tickMs = 10_000_000_000L + (long)(elapsed * 1000f);
                        bool ok = AvatarEmoteMath.Evaluate(id, elapsed, tickMs, 5f, 0.4f, false, 0.42f, 0.42f, out var ep);
                        assert(ok, "Evaluate returned false for " + id);
                        assert(!float.IsNaN(ep.RightArm.X) && !float.IsNaN(ep.LeftArm.X) &&
                               !float.IsNaN(ep.SpineAdd.Pitch) && !float.IsNaN(ep.HeadAdd.Yaw) &&
                               !float.IsNaN(ep.RootOffsetY), "NaN in emote " + id);

                        AvatarPoseMath.FullBodyPose full = default;
                        AvatarPoseMath.ApplyEmoteLowerBody(ref full, ep.WeightShiftX, ep.KneeBounce, in ep.HipsAdd, 1f);
                        if (ep.HasFullLegs)
                        {
                            var legs = new AvatarPoseMath.EmoteFullLegsPose
                            {
                                Active = true, Weight = ep.FullLegsWeight,
                                RootOffsetY = ep.RootOffsetY, RootOffsetZ = ep.RootOffsetZ,
                                ThighL = ep.ThighL, ThighR = ep.ThighR,
                                ShinL = ep.ShinL, ShinR = ep.ShinR,
                                FootL = ep.FootL, FootR = ep.FootR,
                            };
                            AvatarPoseMath.ApplyEmoteFullLegs(ref full, in legs, 1f);
                        }
                        AvatarPoseMath.ClampAnatomicalJoints(ref full);
                        AssertFinitePose(in full, assert, "emote:" + id);
                    }
                }

                // 3. Beat-synced dances produce identical poses for two crewmates with different start times
                //    even after 115+ days of continuous Dedicated WorldServer uptime (10_000_000_000 ms).
                long largeServerTick = 10_000_000_420L;
                foreach (var dance in new[] { EmoteId.SeaJig, EmoteId.TavernStomp, EmoteId.Sway, EmoteId.Squats })
                {
                    assert(AvatarEmoteMath.IsLooping(dance) && AvatarEmoteMath.IsBeatSynced(dance), dance + " flags");
                    assert(AvatarEmoteMath.Evaluate(dance, 1.5f, largeServerTick, 0f, 0f, false, 0.42f, 0.42f, out var pA), "pA");
                    assert(AvatarEmoteMath.Evaluate(dance, 4.83f, largeServerTick, 0f, 0f, false, 0.42f, 0.42f, out var pB), "pB");
                    assert(Math.Abs(pA.RootOffsetY - pB.RootOffsetY) < 1e-4f &&
                           Math.Abs(pA.ThighL.Pitch - pB.ThighL.Pitch) < 1e-3f &&
                           Math.Abs(pA.SpineAdd.Roll - pB.SpineAdd.Roll) < 1e-3f,
                        "beat-sync drift between two crewmates for " + dance);
                }

                // 4. YieldRightToHeldItem keeps mug/lantern in right hand during SeaJig and Sway; Nod/HeadShake take zero hands
                assert(AvatarEmoteMath.Evaluate(EmoteId.SeaJig, 1.0f, 1000L, 0f, 0f, rightHandBusy: true, 0.42f, 0.42f, out var jigHeld) &&
                       !jigHeld.Right && jigHeld.Left, "SeaJig must yield right hand when holding item");
                assert(AvatarEmoteMath.Evaluate(EmoteId.Sway, 1.0f, 1000L, 0f, 0f, rightHandBusy: true, 0.42f, 0.42f, out var swayHeld) &&
                       !swayHeld.Right && swayHeld.Left, "Sway must yield right hand when holding item");
                assert(AvatarEmoteMath.Evaluate(EmoteId.Nod, 0.33f, 1000L, 0f, 0f, false, 0.42f, 0.42f, out var nod) &&
                       !nod.Right && !nod.Left && nod.HeadAdd.Pitch > 12f, "Nod must animate head without taking hands");
                assert(AvatarEmoteMath.Evaluate(EmoteId.HeadShake, 0.4f, 1000L, 0f, 0f, false, 0.42f, 0.42f, out var shake) &&
                       !shake.Right && !shake.Left && Math.Abs(shake.HeadAdd.Yaw) > 5f, "HeadShake must animate head without taking hands");

                // 5. Dance rhythm pulse detection fires steps and claps
                int jigSteps = 0, stompSteps = 0, stompClaps = 0;
                float prev = 0f;
                for (int i = 1; i <= 100; i++)
                {
                    float cur = (i % 100) / 100f;
                    AvatarEmoteMath.DetectDanceRhythmPulses(EmoteId.SeaJig, prev, cur, out bool js, out _);
                    if (js) jigSteps++;
                    AvatarEmoteMath.DetectDanceRhythmPulses(EmoteId.TavernStomp, prev, cur, out bool ts, out bool tc);
                    if (ts) stompSteps++;
                    if (tc) stompClaps++;
                    prev = cur;
                }
                assert(jigSteps == 4, $"SeaJig expected 4 steps per bar, got {jigSteps}");
                assert(stompSteps == 2 && stompClaps == 2, $"TavernStomp expected 2 stomps + 2 claps per bar, got {stompSteps}/{stompClaps}");

                // 6. Cancellation rules
                assert(!AvatarEmoteMath.ShouldCancelEmote(EmoteId.Nod, 0.5f, 3.0f, sittingOrLeaning: true, false, false, false, true),
                    "Nod must work while walking or sitting");
                assert(!AvatarEmoteMath.ShouldCancelEmote(EmoteId.HeadShake, 0.5f, 3.0f, sittingOrLeaning: true, false, false, false, true),
                    "HeadShake must work while walking or sitting");
                assert(AvatarEmoteMath.ShouldCancelEmote(EmoteId.SeaJig, 1.0f, 1.5f, false, false, false, false, true),
                    "SeaJig must cancel on walking");
                assert(AvatarEmoteMath.ShouldCancelEmote(EmoteId.CrossedArms, 1.0f, 0f, sittingOrLeaning: true, false, false, false, true),
                    "CrossedArms must cancel on sitting");
                assert(!AvatarEmoteMath.IsLoopingRaw((byte)EmoteId.Wave) && AvatarEmoteMath.IsLoopingRaw((byte)EmoteId.SeaJig),
                    "IsLoopingRaw must separate one-shots from looping dances for keepalive throttling");

                // 7. Full-leg RootOffsetY is unscaled by FullLegsWeight so ApplyEmoteFullLegs blends linearly (not quadratically)
                bool okHalf = AvatarEmoteMath.Evaluate(EmoteId.Squats, 0.14f, 800L, 0f, 0f, false, 0.42f, 0.42f, out var sqHalf);
                bool okFull = AvatarEmoteMath.Evaluate(EmoteId.Squats, 1.00f, 800L, 0f, 0f, false, 0.42f, 0.42f, out var sqFull);
                assert(okHalf && okFull, "Squats fade-in check");
                assert(sqHalf.FullLegsWeight > 0.2f && sqHalf.FullLegsWeight < 0.8f &&
                       Math.Abs(sqHalf.RootOffsetY - sqFull.RootOffsetY) < 1e-4f,
                    $"Squats RootOffsetY must be full-weight target before ApplyEmoteFullLegs blend (half={sqHalf.RootOffsetY:F4}, full={sqFull.RootOffsetY:F4})");

                // 8. Wrist pronation/supination sign contract (+Yaw turns right palm inward/-lBack, -Yaw turns left palm inward)
                bool okFp = AvatarEmoteMath.Evaluate(EmoteId.Facepalm, 1.0f, 1000L, 0f, 0f, false, 0.42f, 0.42f, out var fpPose);
                bool okBow = AvatarEmoteMath.Evaluate(EmoteId.Bow, 1.0f, 1000L, 0f, 0f, false, 0.42f, 0.42f, out var bowPose);
                bool okCross = AvatarEmoteMath.Evaluate(EmoteId.CrossedArms, 1.0f, 1000L, 0f, 0f, false, 0.42f, 0.42f, out var crossPose);
                bool okHips = AvatarEmoteMath.Evaluate(EmoteId.HandsOnHips, 1.0f, 1000L, 0f, 0f, false, 0.42f, 0.42f, out var hipsPose);
                assert(okFp && fpPose.RightWrist.Yaw > 50f, $"Facepalm right palm must face forehead (+Yaw, got {fpPose.RightWrist.Yaw:F1})");
                assert(okBow && bowPose.RightWrist.Yaw > 40f, $"Bow right palm must face chest (+Yaw, got {bowPose.RightWrist.Yaw:F1})");
                assert(okCross && crossPose.RightWrist.Yaw > 20f && crossPose.LeftWrist.Yaw < -20f,
                    $"CrossedArms palms must face inward (R={crossPose.RightWrist.Yaw:F1}, L={crossPose.LeftWrist.Yaw:F1})");
                assert(okHips && hipsPose.RightWrist.Yaw > 20f && hipsPose.LeftWrist.Yaw < -20f,
                    $"HandsOnHips palms must face waist (R={hipsPose.RightWrist.Yaw:F1}, L={hipsPose.LeftWrist.Yaw:F1})");
            });

            test("Ambient idle fidgets, cold shiver, storm brace, and dice table overlays behave safely", () =>
            {
                // Idle fidget activates after 10 s standing still and stays finite
                var st = default(AvatarPoseMath.LocomotionState);
                var inp = new AvatarPoseMath.LocomotionInputs
                {
                    Grounded = true,
                    HipHeightM = 0.92f,
                    ThighLenM = 0.42f,
                    ShinLenM = 0.42f,
                    TimeSec = 0f,
                };
                st.Snap(in inp);
                for (int i = 0; i < 800; i++)
                {
                    inp.TimeSec += 1f / 30f;
                    var p = AvatarPoseMath.Evaluate(ref st, in inp, 1f / 30f, 1f / 30f);
                    AssertFinitePose(in p, assert, "idle-fidget");
                }
                assert(st.IdleStillSec > 15f, "IdleStillSec did not accumulate while standing still");

                // Heavy cargo / chart lean suppresses idle fidget accumulation
                inp.CarryHeavy = 1f;
                for (int i = 0; i < 15; i++)
                {
                    inp.TimeSec += 1f / 30f;
                    AvatarPoseMath.Evaluate(ref st, in inp, 1f / 30f, 1f / 30f);
                }
                assert(st.IdleStillSec == 0f, "IdleStillSec must reset when carrying heavy cargo");
                inp.CarryHeavy = 0f;

                // Cold shiver + storm brace bend posture cleanly without NaNs
                inp.ChillFactor = 0.9f;
                inp.StormBrace = 0.9f;
                AvatarPoseMath.FullBodyPose weatherPose = default;
                for (int i = 0; i < 60; i++)
                {
                    inp.TimeSec += 1f / 30f;
                    weatherPose = AvatarPoseMath.Evaluate(ref st, in inp, 1f / 30f, 1f / 30f);
                    AssertFinitePose(in weatherPose, assert, "weather");
                }
                assert(weatherPose.Spine1.Pitch > 3f, $"expected forward cold/storm hunch (got Spine1.Pitch={weatherPose.Spine1.Pitch:F1})");

                // Dice overlays (shake, win, lose)
                var ov = new AvatarActionOverlays();
                ov.Notify(AvatarActionOverlays.KindDiceShake, 0, 0, 10f);
                assert(ov.Evaluate(10.3f, 0f, 0f, false, false, out var shake) && shake.Active && shake.RightHand, "DiceShake active");
                assert(!ov.Evaluate(10.3f, 0f, 0f, false, emoteActive: true, out _), "DiceShake must yield to explicit emote");

                ov.Notify(AvatarActionOverlays.KindDiceWin, 0, 0, 20f);
                assert(ov.Evaluate(20.5f, 0f, 0f, false, false, out var win) && win.Active && win.RightHand && win.LeftHand, "DiceWin both hands");

                ov.Notify(AvatarActionOverlays.KindDiceLose, 0, 0, 30f);
                assert(ov.Evaluate(30.5f, 0f, 0f, false, false, out var lose) && lose.Active && lose.RightHand && lose.HeadAdd.Pitch > 4f, "DiceLose pose");
            });
        }

        private static void AssertFinitePose(in AvatarPoseMath.FullBodyPose p, Action<bool, string> assert, string label)
        {
            assert(!float.IsNaN(p.RootOffset.X) && !float.IsNaN(p.RootOffset.Y) && !float.IsNaN(p.RootOffset.Z) &&
                   !float.IsNaN(p.BodyPitchDeg) && !float.IsNaN(p.Hips.Pitch) && !float.IsNaN(p.Spine1.Pitch) &&
                   !float.IsNaN(p.Head.Yaw) && !float.IsNaN(p.ThighL.Pitch) && !float.IsNaN(p.ShinL.Pitch) &&
                   !float.IsNaN(p.FootL.Pitch) && !float.IsNaN(p.UpperArmR.Pitch) && !float.IsNaN(p.ForearmR.Pitch),
                "NaN detected in FullBodyPose (" + label + ")");
        }
    }
}
