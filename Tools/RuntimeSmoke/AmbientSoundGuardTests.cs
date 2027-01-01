using System;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;

namespace SailwindCoop.RuntimeSmoke
{
    internal static class AmbientSoundGuardTests
    {
        public static void Run(Action<string, Action> test, Action<bool, string> assert)
        {
            test("AmbientSoundGuardMath catches zero-dt steps, near-zero wind, and non-finite audio state", () =>
            {
                assert(AmbientSoundGuardMath.IsFinite(0f) && AmbientSoundGuardMath.IsFinite(-12.5f), "finite float");
                assert(!AmbientSoundGuardMath.IsFinite(float.NaN) &&
                       !AmbientSoundGuardMath.IsFinite(float.PositiveInfinity) &&
                       !AmbientSoundGuardMath.IsFinite(float.NegativeInfinity), "non-finite float");
                assert(AmbientSoundGuardMath.IsFinite3(1f, -2f, 3f) &&
                       !AmbientSoundGuardMath.IsFinite3(1f, float.NaN, 3f) &&
                       !AmbientSoundGuardMath.IsFiniteQuat(0f, 0f, 0f, float.PositiveInfinity), "vector/quaternion finiteness");

                assert(AmbientSoundGuardMath.ShouldSkipZeroDeltaStep(1f, 0f), "unpause zero-dt frame must be skipped");
                assert(!AmbientSoundGuardMath.ShouldSkipZeroDeltaStep(0f, 0f), "paused frame is not a zero-step anomaly");
                assert(!AmbientSoundGuardMath.ShouldSkipZeroDeltaStep(1f, 0.016f), "normal frame must run");

                assert(AmbientSoundGuardMath.ShouldSkipTimedAudioStep(0f, 0.016f) &&
                       AmbientSoundGuardMath.ShouldSkipTimedAudioStep(1f, 0f) &&
                       AmbientSoundGuardMath.ShouldSkipTimedAudioStep(1f, float.NaN) &&
                       !AmbientSoundGuardMath.ShouldSkipTimedAudioStep(1f, 0.016f), "timed audio step gate");

                assert(AmbientSoundGuardMath.ShouldSkipWinchUpdate(true, 0f) &&
                       AmbientSoundGuardMath.ShouldSkipWinchUpdate(true, -0.01f) &&
                       AmbientSoundGuardMath.ShouldSkipWinchUpdate(true, float.NaN) &&
                       !AmbientSoundGuardMath.ShouldSkipWinchUpdate(true, 0.016f) &&
                       !AmbientSoundGuardMath.ShouldSkipWinchUpdate(false, 0f) &&
                       !AmbientSoundGuardMath.ShouldSkipWinchUpdate(false, float.NaN),
                    "winch update dt gate must only skip sticky-click divide-by-zero");

                assert(AmbientSoundGuardMath.FadeWaveVolumeInCalmWind(0f, 0.05f, 0.016f, 1f) == 0f,
                    "calm-wind fade must not unmute fog-muted wave audio below minVolume");
                float calmStep = AmbientSoundGuardMath.FadeWaveVolumeInCalmWind(0.8f, 0.05f, 0.1f, 2f);
                assert(calmStep < 0.8f && calmStep > 0.05f, "calm-wind fade decays active wave volume toward minVolume");
                assert(Math.Abs(AmbientSoundGuardMath.FadeWaveVolumeInCalmWind(0.8f, 0.05f, 5f, 2f) - 0.05f) < 1e-6f,
                    "calm-wind fade clamps cleanly at minVolume");
                assert(Math.Abs(AmbientSoundGuardMath.FadeWaveVolumeInCalmWind(float.NaN, 0.05f, 0.016f, 1f) - 0.05f) < 1e-6f,
                    "calm-wind fade heals NaN volume");

                assert(!AmbientSoundGuardMath.IsWindSpeedSafeForWaveSound(0f, 0f, 0f), "zero wind must be guarded");
                assert(!AmbientSoundGuardMath.IsWindSpeedSafeForWaveSound(0.001f, 0f, 0f), "near-zero wind must be guarded");
                assert(!AmbientSoundGuardMath.IsWindSpeedSafeForWaveSound(float.NaN, 1f, 0f), "NaN wind must be guarded");
                assert(!AmbientSoundGuardMath.IsWindSpeedSafeForWaveSound(1e25f, 0f, 0f), "overflowing wind sqrMagnitude must be guarded");
                assert(AmbientSoundGuardMath.IsWindSpeedSafeForWaveSound(0.5f, 0f, 0f), "normal wind must pass");

                assert(Math.Abs(AmbientSoundGuardMath.SanitizeFinite(0.42f, 0.05f, out bool okBroken) - 0.42f) < 1e-6f && !okBroken,
                    "finite sanitize must preserve value");
                assert(Math.Abs(AmbientSoundGuardMath.SanitizeFinite(float.NaN, 0.05f, out bool nanBroken) - 0.05f) < 1e-6f && nanBroken,
                    "NaN sanitize must restore fallback");
                assert(Math.Abs(AmbientSoundGuardMath.SanitizePitch(0.5f, 0.01f, 1f, out bool pitchOk) - 0.5f) < 1e-6f && !pitchOk,
                    "valid pitch preserved");
                assert(Math.Abs(AmbientSoundGuardMath.SanitizePitch(0f, 0.01f, 1f, out bool zeroPitch) - 1f) < 1e-6f && zeroPitch,
                    "sub-min pitch sanitized");
                assert(Math.Abs(AmbientSoundGuardMath.SanitizePitch(float.PositiveInfinity, 0.01f, 1f, out bool infPitch) - 1f) < 1e-6f && infPitch,
                    "infinite pitch sanitized");

                assert(AmbientSoundGuardMath.ShouldReleaseWinchAudio(true, float.NaN, 1.5f) &&
                       AmbientSoundGuardMath.ShouldReleaseWinchAudio(true, 0.5f, float.NegativeInfinity) &&
                       !AmbientSoundGuardMath.ShouldReleaseWinchAudio(true, 0.5f, 1.5f) &&
                       !AmbientSoundGuardMath.ShouldReleaseWinchAudio(false, float.NaN, float.NaN),
                    "winch audio release rule");
            });

            test("AmbientSoundGuardMath validates env wind snapshots and heals poisoned previous wind via snap", () =>
            {
                assert(AmbientSoundGuardMath.IsEnvWindSnapshotValid(3f, 0f, -2f, 2f, 0f, -1f, 0f, 0f, 0f, 1f),
                    "valid env wind snapshot");
                assert(!AmbientSoundGuardMath.IsEnvWindSnapshotValid(float.NaN, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 0f, 1f),
                    "NaN wind rejected");
                assert(!AmbientSoundGuardMath.IsEnvWindSnapshotValid(1f, 0f, 0f, 1f, float.PositiveInfinity, 0f, 0f, 0f, 0f, 1f),
                    "infinite base wind rejected");
                assert(!AmbientSoundGuardMath.IsEnvWindSnapshotValid(1f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 0f, float.NaN),
                    "NaN wind rotation rejected");

                assert(!AmbientSoundGuardMath.ShouldSnapWind(true, 15f, 90f, true, true, true),
                    "small wind change with finite state interpolates");
                assert(AmbientSoundGuardMath.ShouldSnapWind(false, 5f, 90f, true, true, true),
                    "first target snaps");
                assert(AmbientSoundGuardMath.ShouldSnapWind(true, 120f, 90f, true, true, true),
                    "large turn snaps");
                assert(AmbientSoundGuardMath.ShouldSnapWind(true, 5f, 90f, false, true, true),
                    "poisoned previous wind must snap to avoid Lerp(NaN, finite, t)");
                assert(AmbientSoundGuardMath.ShouldSnapWind(true, 5f, 90f, true, false, true),
                    "poisoned previous base wind must snap");
                assert(AmbientSoundGuardMath.ShouldSnapWind(true, 5f, 90f, true, true, false),
                    "poisoned previous rotation must snap");
            });

            test("AmbientSoundGuardMath restarts only active stopped looping sources after loading and unpause", () =>
            {
                assert(AmbientSoundGuardMath.ShouldRestartLoopingSource(true, true, true, true, false),
                    "stopped active looping source with clip must restart");
                assert(!AmbientSoundGuardMath.ShouldRestartLoopingSource(true, true, true, true, true),
                    "already playing source does not restart");
                assert(!AmbientSoundGuardMath.ShouldRestartLoopingSource(false, true, true, true, false),
                    "disabled source must not restart");
                assert(!AmbientSoundGuardMath.ShouldRestartLoopingSource(true, false, true, true, false),
                    "inactive hierarchy source must not restart");
                assert(!AmbientSoundGuardMath.ShouldRestartLoopingSource(true, true, false, true, false),
                    "clipless source must not restart");
                assert(!AmbientSoundGuardMath.ShouldRestartLoopingSource(true, true, true, false, false),
                    "non-looping source must not restart");

                assert(AmbientSoundGuardMath.ShouldRunAudioResetRecovery(true, false, false), "ready to recover");
                assert(!AmbientSoundGuardMath.ShouldRunAudioResetRecovery(false, false, false), "no pending reset");
                assert(!AmbientSoundGuardMath.ShouldRunAudioResetRecovery(true, true, false), "defer while loading");
                assert(!AmbientSoundGuardMath.ShouldRunAudioResetRecovery(true, false, true), "defer while listener paused");
            });

            test("AmbientSoundGuardMath rescues stuck sleep mixer snapshot without overriding normal vanilla wake", () =>
            {
                bool sawSleep = false;

                // Normal awake gameplay: never restores, even if another mod disables OutlineEffect.
                assert(!AmbientSoundGuardMath.ShouldRestoreSleepAudioAfterUpdate(false, false, true, true, ref sawSleep),
                    "awake gameplay should not trigger recovery");
                assert(!AmbientSoundGuardMath.ShouldRestoreSleepAudioAfterUpdate(false, false, true, false, ref sawSleep),
                    "third-party OutlineEffect disable outside sleep must not trigger sleep audio recovery");

                // Normal sleep -> vanilla wakes up and re-enables outline: do not override vanilla's 10s fade.
                assert(!AmbientSoundGuardMath.ShouldRestoreSleepAudioAfterUpdate(true, false, true, false, ref sawSleep),
                    "while sleeping do not restore");
                assert(sawSleep, "sleep state recorded");
                assert(!AmbientSoundGuardMath.ShouldRestoreSleepAudioAfterUpdate(false, false, true, true, ref sawSleep),
                    "normal vanilla wake already re-enabled outline");
                assert(!sawSleep, "sleep flag cleared after wake");

                // Interrupted sleep (e.g., cursor menu open or !eyesFullyClosed): vanilla missed SetOutlineAndSounds(true).
                assert(!AmbientSoundGuardMath.ShouldRestoreSleepAudioAfterUpdate(true, false, true, false, ref sawSleep),
                    "sleeping with hidden UI");
                assert(AmbientSoundGuardMath.ShouldRestoreSleepAudioAfterUpdate(false, false, true, false, ref sawSleep),
                    "stuck sleep snapshot must be restored immediately");
                assert(!AmbientSoundGuardMath.ShouldRestoreSleepAudioAfterUpdate(false, false, true, true, ref sawSleep),
                    "after restore outline is enabled so it does not repeat");

                // Recovery exit where outline stayed disabled.
                assert(!AmbientSoundGuardMath.ShouldRestoreSleepAudioAfterUpdate(false, true, true, false, ref sawSleep),
                    "recovering");
                assert(AmbientSoundGuardMath.ShouldRestoreSleepAudioAfterUpdate(false, false, true, false, ref sawSleep),
                    "stuck recovery snapshot must be restored");

                // Null outline fallback fires once after sleep ends.
                assert(!AmbientSoundGuardMath.ShouldRestoreSleepAudioAfterUpdate(true, false, false, false, ref sawSleep),
                    "sleeping without outline reference");
                assert(AmbientSoundGuardMath.ShouldRestoreSleepAudioAfterUpdate(false, false, false, false, ref sawSleep),
                    "fallback restore fires once");
                assert(!AmbientSoundGuardMath.ShouldRestoreSleepAudioAfterUpdate(false, false, false, false, ref sawSleep),
                    "fallback restore does not repeat");
            });

            test("A saturated winch pool does not rescan all audio owners every frame", () =>
            {
                int count = 0, pool = 0;
                float at = float.NegativeInfinity;
                for (int frame = 0; frame < 120; frame++)
                    for (int winch = 0; winch < 4; winch++)
                        if (AmbientSoundGuardMath.MayInspectWinchOwners(10, frame / 120f, ref pool, ref at)) count++;
                assert(count == 4, "480 exhausted requests in one second triggered " + count + " scene-wide scans; expected 4");
                assert(AmbientSoundGuardMath.MayInspectWinchOwners(11, 0.9f, ref pool, ref at), "a replacement pool must scan immediately");
                assert(AmbientSoundGuardMath.MayInspectWinchOwners(11, 0.1f, ref pool, ref at), "clock reset must not postpone recovery");
                assert(AmbientSoundGuardMath.MayInspectWinchOwners(11, 0.35f, ref pool, ref at), "a newly orphaned slot must be retryable after a quarter-second");

                using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
                var hook = plugin.MainModule.Types.Single(type => type.Name == "WindSoundPatches").Methods.Single(m => m.Name == "PostGetFreeAudio");
                var calls = hook.Body.Instructions.Where(i => i.Operand is MethodReference).ToArray();
                var budget = calls.Single(i => ((MethodReference)i.Operand).Name == "MayInspectWinchOwners");
                var scans = calls.Where(i => ((MethodReference)i.Operand).Name == "FindObjectsOfType").ToArray();
                assert(scans.Length == 2 && scans.All(i => i.Offset > budget.Offset) &&
                    calls.Any(i => i.Offset < budget.Offset && ((MethodReference)i.Operand).Name == "ResetPoolSlot") &&
                    hook.Body.Instructions.Any(i => i.Offset < budget.Offset && i.OpCode.Code == Mono.Cecil.Cil.Code.Ret),
                    "a free or damaged slot must be handled without throttling; only global owner scans wait");
                // Read the cooldown value from the actual successful-reclaim block: removing the
                // assignment must make the second request at the same timestamp fail this test.
                var reclaim = calls.Single(i => i.Offset > budget.Offset && ((MethodReference)i.Operand).Name == "ResetPoolSlot");
                var returnedSlot = hook.Body.Instructions.SkipWhile(i => i != reclaim)
                    .TakeWhile(i => i.OpCode.FlowControl == Mono.Cecil.Cil.FlowControl.Next || i.OpCode.FlowControl == Mono.Cecil.Cil.FlowControl.Call).ToArray();
                var reset = returnedSlot.SingleOrDefault(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stsfld &&
                    i.Operand is FieldReference field && field.Name == "_winchOwnersAt");
                assert(reset != null && returnedSlot.Any(i => i.Offset < reset.Offset && i.OpCode.Code == Mono.Cecil.Cil.Code.Stind_Ref) &&
                    reset.Previous.Operand is float, "successful orphan recovery must release the scan budget when returning the slot");
                at = (float)reset.Previous.Operand;
                assert(AmbientSoundGuardMath.MayInspectWinchOwners(11, 0.35f, ref pool, ref at),
                    "a second orphaned slot must be recoverable immediately after the first");
            });

            test("Wind route handoff stops the previous producer interpolation", () => Program.WithRuntimeAssembly(asm =>
            {
                const System.Reflection.BindingFlags Instance = System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic;
                var envType = asm.GetType("SailwindCoop.Sync.EnvironmentSync", true);
                var env = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(envType);
                void Set(string name, object value) => envType.GetField(name, Instance).SetValue(env, value);
                object Get(string name) => envType.GetField(name, Instance).GetValue(env);
                Set("_snapshotTick", 123L);
                Set("_pauseRevision", 7u);
                Set("_haveWindTarget", true);
                Set("_windT", 0.25f);
                Set("_windDisabled", true);
                envType.GetMethod("OnDedicatedProducerChanged", Instance).Invoke(env, null);
                assert((long)Get("_snapshotTick") == long.MinValue, "new producer may start with a lower tick");
                assert(!(bool)Get("_haveWindTarget") && (float)Get("_windT") == 1f,
                    "stop advancing the old producer wind; first valid new sample must snap");
                assert((bool)Get("_windDisabled") && (uint)Get("_pauseRevision") == 7u,
                    "route changes do not resume native Wind or reset the server-global pause fence");
            }));

            test("Ambient sound guards are wired across WindSoundPatches, CoopBehaviour, EnvironmentSync, and boat clones", () =>
            {
                using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
                {
                    MethodDefinition Find(string fullType, string method)
                        => plugin.MainModule.Types.Single(t => t.FullName == fullType).Methods.Single(m => m.Name == method);
                    bool Calls(MethodDefinition m, string name)
                        => m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);

                    var apply = Find("SailwindCoop.Sync.WindSoundPatches", "Apply");
                    assert(Calls(apply, "add_OnAudioConfigurationChanged"),
                        "WindSoundPatches.Apply must subscribe to AudioSettings.OnAudioConfigurationChanged");

                    var shutdown = Find("SailwindCoop.Sync.WindSoundPatches", "Shutdown");
                    assert(Calls(shutdown, "remove_OnAudioConfigurationChanged"),
                        "WindSoundPatches.Shutdown must unsubscribe from AudioSettings.OnAudioConfigurationChanged");

                    var coopUpdate = Find("SailwindCoop.Runtime.CoopBehaviour", "Update");
                    var coopDestroy = Find("SailwindCoop.Runtime.CoopBehaviour", "OnDestroy");
                    var coopReload = Find("SailwindCoop.Runtime.CoopBehaviour", "ReloadGameScenes");
                    assert(coopUpdate.Body.Instructions.Any(i => i.Operand is MethodReference m &&
                        m.DeclaringType.FullName == "SailwindCoop.Sync.WindSoundPatches" && m.Name == "Tick"),
                        "CoopBehaviour.Update must pump WindSoundPatches.Tick");
                    assert(coopDestroy.Body.Instructions.Any(i => i.Operand is MethodReference m &&
                        m.DeclaringType.FullName == "SailwindCoop.Sync.WindSoundPatches" && m.Name == "Shutdown"),
                        "CoopBehaviour.OnDestroy must call WindSoundPatches.Shutdown");
                    assert(coopReload.Body.Instructions.Any(i => i.Operand is MethodReference m &&
                        m.DeclaringType.FullName == "SailwindCoop.Sync.WindSoundPatches" && m.Name == "ResetAudioMixersIfIdle"),
                        "CoopBehaviour.ReloadGameScenes must reset stuck audio mixers");

                    var envOnState = Find("SailwindCoop.Sync.EnvironmentSync", "OnEnvState");
                    assert(Calls(envOnState, "IsEnvWindSnapshotValid") && Calls(envOnState, "ShouldSnapWind"),
                        "EnvironmentSync.OnEnvState must validate and snap poisoned wind snapshots");

                    var evacuate = Find("SailwindCoop.Sync.DynamicBoatCloneManager", "EvacuateVesselCore");
                    assert(Calls(evacuate, "ResetAudioMixersIfIdle"),
                        "EvacuateVesselCore must reset audio mixers when clearing sleep/indoors");
                    assert(Calls(evacuate, "ReleaseWinchAudioUnder"),
                        "EvacuateVesselCore must release WinchAudioPlayer slots for hidden or destroyed vessels");
                }
            });
        }
    }
}
