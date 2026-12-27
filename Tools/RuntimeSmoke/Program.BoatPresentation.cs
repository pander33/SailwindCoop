using System;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void VerifyBoatPresentation()
    {
        foreach (float dot in new[] { -1f, 0f, .01f, 1f })
        {
            float expected = dot > 0f ? 20f : -20f;
            Assert(BoatPresentation.OarTilt(dot, -1f) == expected &&
                   BoatPresentation.OarTilt(dot, 1f) == -expected, "oar side or 90-degree boundary inverted");
        }
        Assert(BoatPresentation.Decay(false, 1f, 1f) == 0f, "a rescued boat kept the sunk timer");
        Assert(BoatPresentation.Decay(true, .4f, .6f) == .6f, "an older packet raised the sinking water");
        Assert(BoatPresentation.Decay(true, .4f) == .4f, "a new leader lost sinking progress");
        Assert(BoatPresentation.Decay(true, 99f) == 1f && BoatPresentation.Decay(true, float.NaN) == 0f,
            "sinking clock not bounded");
        foreach (float dt in new[] { .01f, .04f, .125f })
        {
            double half = dt * .025;
            foreach (float sign in new[] { -1f, 1f })
                Assert(Math.Abs(BoatPresentation.AngularSpeed((float)Math.Sin(half), sign * (float)Math.Cos(half), dt, 0f)
                    - .05f) < 1e-5f, "bilge sound depends on frame rate or quaternion sign");
        }
        Assert(BoatPresentation.AngularSpeed(.01f, 1f, .02f, 100f) == 0f &&
               BoatPresentation.AngularSpeed(.01f, 1f, 0f, 0f) == 0f &&
               BoatPresentation.AngularSpeed(.01f, 1f, .5f, 0f) == 0f &&
               BoatPresentation.AngularSpeed(.707f, .707f, .02f, 0f) == 0f &&
               BoatPresentation.AngularSpeed(float.NaN, 1f, .02f, 0f) == 0f &&
               BoatPresentation.AngularSpeed(.01f, float.NaN, .02f, 0f) == 0f &&
               BoatPresentation.AngularSpeed(-0.01f, 1f, .02f, 0f) == 0f &&
               BoatPresentation.AngularSpeed(.01f, 1f, .02f, -1f) == 0f,
            "teleport, pause, NaN or discontinuity produced slosh");
        Assert(BoatPresentation.AllowSloshSample(false, false, 9, 10) &&
               !BoatPresentation.AllowSloshSample(true, false, 9, 10) &&
               !BoatPresentation.AllowSloshSample(false, true, 9, 10) &&
               !BoatPresentation.AllowSloshSample(false, false, -1, 0) &&
               !BoatPresentation.AllowSloshSample(false, false, 8, 10),
            "slosh sample must skip pause, post-pause frame and non-consecutive frames");

        // Water intake authority: vanilla Solo preserved, multiplayer blocks lastBoat bypass on
        // followers, non-leaders, frozen/staged bodies and unowned hulls, while allowing multi-boat leaders.
        Assert(BoatPresentation.AllowWaterIntake(false, true, false, false, false, false) &&
               !BoatPresentation.AllowWaterIntake(false, false, false, false, false, false),
            "Solo water intake must match vanilla lastBoat gate");
        Assert(!BoatPresentation.AllowWaterIntake(true, true, true, false, false, false) &&
               !BoatPresentation.AllowWaterIntake(true, true, false, false, true, false) &&
               !BoatPresentation.AllowWaterIntake(true, true, false, true, false, true) &&
               !BoatPresentation.AllowWaterIntake(true, true, false, true, true, false),
            "multiplayer lastBoat must not bypass leader, kinematic/staged, or authority checks");
        Assert(BoatPresentation.AllowWaterIntake(true, true, false, true, true, true) &&
               BoatPresentation.AllowWaterIntake(true, false, false, true, true, true),
            "leader must take water on both lastBoat and other authored active boats");

        // Sink rotation validity and buoyancy decay/recovery across sinking, handover and rescue.
        Assert(BoatPresentation.IsValidQuaternion(0f, 0f, 0f, 1f) &&
               BoatPresentation.IsValidQuaternion(0.1f, 0.2f, 0.3f, 0.927f) &&
               !BoatPresentation.IsValidQuaternion(0f, 0f, 0f, 0f) &&
               !BoatPresentation.IsValidQuaternion(float.NaN, 0f, 0f, 1f) &&
               !BoatPresentation.IsValidQuaternion(0f, float.PositiveInfinity, 0f, 1f),
            "sink rotation validator must reject degenerate or non-finite quaternions");
        Assert(Math.Abs(BoatPresentation.BuoyancyMultiplier(10f, 0f, false, 0f) - 10f) < 1e-5f &&
               Math.Abs(BoatPresentation.BuoyancyMultiplier(10f, 0.5f, false, 0f) - 10f) < 1e-5f &&
               Math.Abs(BoatPresentation.BuoyancyMultiplier(10f, 1f, false, 0f) - 6.6f) < 1e-4f &&
               Math.Abs(BoatPresentation.BuoyancyMultiplier(10f, 1f, true, 0f) - 6.6f) < 1e-4f &&
               Math.Abs(BoatPresentation.BuoyancyMultiplier(10f, 1f, true, 0.25f) - 3.3f) < 1e-4f &&
               BoatPresentation.BuoyancyMultiplier(10f, 1f, true, 0.5f) == 0f &&
               BoatPresentation.BuoyancyMultiplier(10f, 1f, true, 1f) == 0f &&
               BoatPresentation.BuoyancyMultiplier(0f, 1f, true, 0f) == 0f,
            "sunk/restored buoyancy curve must match vanilla without floating wrecks");

        // Coarse SunkTime publishing without ongoing traffic on settled wrecks.
        Assert(!BoatPresentation.DecayNeedsSend(false, 0f, 0.5f) &&
               !BoatPresentation.DecayNeedsSend(true, 0f, 0.2f) &&
               BoatPresentation.DecayNeedsSend(true, 0f, 0.25f) &&
               BoatPresentation.DecayNeedsSend(true, 0.9f, 1f) &&
               !BoatPresentation.DecayNeedsSend(true, 1f, 1f),
            "SunkTime send policy must send coarse steps + final 1.0 without constant wreck traffic");
    }

    private static void VerifyIdleWinches()
    {
        foreach (float phase in new[] { 0f, -160.12f, 71.53f, -119.87f })
        {
            var c = new CrankState();
            c.Bind(.180598f, phase);
            float pose = 0f;
            for (int i = 0; i < 160; i++)
            {
                float before = c.Angle;
                Assert(c.Advance(.180598f, false, c.Seen, .02f, 8f, out _) == CrankStep.Idle,
                    "phase correction produced rope movement");
                bool aligned = c.AlignIdle(phase, 8f, .02f, out pose);
                if (i < 17) Assert(!aligned, "turned on join");
                Assert(Math.Abs(pose - before) <= 3.601f, "idle phase snapped");
                c.Seen = WinchCrank.Fold(phase + pose);
            }
            Assert(Math.Abs(WinchCrank.Delta(c.Seen, WinchCrank.Turn(.180598f, 8f))) <= .051f,
                "same rope length produced different idle angles");
            float z = c.Seen;
            Assert(c.Advance(.180598f, true, z, .02f, 8f, out _) == CrankStep.Followed &&
                !c.AlignIdle(phase, 8f, .02f, out _) && c.Angle == pose, "regrab moved the crank");
            c.Advance(.9f, false, z, .02f, 8f, out _);
            Assert(!c.AlignIdle(phase, 8f, .02f, out _), "jump caused immediate correction");
        }
        VerifyWinchPhaseAndPause();
    }

    private static void VerifyWaterHookTargets(AssemblyDefinition plugin)
    {
        using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
        {
            var intake = game.MainModule.GetType("BoatDamage").Methods.Single(m => m.Name == "UpdateWaterAndDrag");
            Assert(intake.Body.Instructions.Count(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldsfld &&
                i.Operand is FieldReference f && f.DeclaringType.Name == "GameState" && f.Name == "lastBoat" &&
                f.FieldType.FullName == "UnityEngine.Transform") == 1, "intake gate no longer unique");
            var audio = game.MainModule.GetType("BoatDamageWater").Methods.Single(m => m.Name == "UpdateAudio");
            Assert(audio.Body.Instructions.Count(i => i.Operand is MethodReference m &&
                m.DeclaringType.Name == "Rigidbody" && m.Name == "get_angularVelocity") == 1,
                "native slosh no longer reads a single angular velocity");
        }
        MethodDefinition Find(string type, string name) =>
            plugin.MainModule.Types.Single(t => t.Name == type).Methods.Single(m => m.Name == name);
        bool Calls(MethodDefinition method, string target) =>
            method.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == target);
        Assert(Calls(Find("AnchorSync", "EnsureAnchorSeatedForSetState"), "ResolveSaveableBody") &&
               Calls(Find("AvatarBodyEffects", "ApplyRemoteOarSideTilt"), "ResolveSaveableBody"),
            "a 90-degree rotated hull must not supply the physical heading");
        Assert(Calls(Find("ControlsSync", "ApplyClient"), "set_localRotation") &&
               Calls(Find("ControlsSync", "DriveCranks"), "SetWinchAngle") &&
               Calls(Find("ControlsSync", "DriveCranks"), "AlignIdle"), "missing control or lastAngle writer");
        Assert(Calls(Find("BoatWaterHooks", "IntakeBoat"), "CanAuthorBodyPhysics") &&
               Calls(Find("BoatWaterHooks", "IntakeBoat"), "AllowWaterIntake") &&
               Calls(Find("BoatWaterHooks", "SloshVelocity"), "AllowSloshSample") &&
               Calls(Find("BoatWaterHooks", "SloshVelocity"), "AngularSpeed") &&
               Calls(Find("BoatWaterHooks", "PostDamageStart"), "SyncRestoredSunkBuoyancy"),
            "bilge hooks lost authority, slosh guard, or post-Start buoyancy hook");
        Assert(Calls(Find("ControlsSync", "RefreshNodes"), "CollectBoatHinges"),
            "ControlsSync.RefreshNodes must use CollectBoatHinges for sibling body hinges");
        Assert(Calls(Find("BoatLayout", "Hash"), "ResolveSaveableBody"),
            "a hinge beside the hull must not put scene objects above the body into the layout hash");
        var restore = Find("DynamicBoatCloneManager", "ApplyVesselAppearanceAndDamage");
        Assert(restore.Parameters.Any(p => p.Name == "rot" && p.ParameterType.Name == "Quaternion") &&
               Find("BoatDamageSync", "RestoreFlooding").Parameters.Any(p => p.ParameterType.Name == "Quaternion"),
            "a cold wreck must take its recorded rotation, because its pose is applied later");
        Assert(Calls(Find("BubbleClientController", "ApplyBoatSubsystems"), "RestoreFlooding") &&
               Calls(Find("BoatDamageSync", "RestoreFlooding"), "ApplySinkRotation") &&
               Calls(Find("BoatDamageSync", "RestoreFlooding"), "SyncBuoyancy") &&
               Calls(Find("BoatDamageSync", "OnDamageState"), "SetDecay") &&
               Calls(Find("BoatDamageSync", "OnDamageState"), "ApplySinkRotation") &&
               Calls(Find("BoatDamageSync", "OnDamageState"), "SyncBuoyancy") &&
               Calls(Find("BoatDamageSync", "SendSnapshot"), "DecayNeedsSend") &&
               Calls(Find("VesselRelocationRunner", "ApplyWater"), "ResetFlooding"),
            "handovers, live water, decay updates, and rescue must preserve sink rotation and buoyancy");
    }
}
