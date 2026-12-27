using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    // Keep vanilla's intake formula, sound mixing and audio thresholds. Replace only
    // the two inputs which don't represent a replicated boat in the original game.
    internal static class BoatWaterHooks
    {
        internal static void Install(Harmony harmony)
        {
            bool intake = Patch(harmony, typeof(BoatDamage), "UpdateWaterAndDrag", nameof(Intake));
            bool audio = Patch(harmony, typeof(BoatDamageWater), "UpdateAudio", nameof(Audio));
            bool start = PatchPostfix(harmony, typeof(BoatDamage), "Start", nameof(PostDamageStart));
            PatchHealth.Report("BoatWater", (intake ? 1 : 0) + (audio ? 1 : 0) + (start ? 1 : 0), 3);
        }

        private static bool Patch(Harmony harmony, Type type, string method, string hook)
        {
            try
            {
                harmony.Patch(AccessTools.Method(type, method, Type.EmptyTypes),
                    transpiler: new HarmonyMethod(typeof(BoatWaterHooks), hook));
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[BoatWater] " + method + ": " + ex.Message);
                return false;
            }
        }

        private static bool PatchPostfix(Harmony harmony, Type type, string method, string hook)
        {
            try
            {
                harmony.Patch(AccessTools.Method(type, method, Type.EmptyTypes),
                    postfix: new HarmonyMethod(typeof(BoatWaterHooks), hook));
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[BoatWater] " + method + ": " + ex.Message);
                return false;
            }
        }

        private static void PostDamageStart(BoatDamage __instance)
        {
            try
            {
                if (__instance == null || !__instance.sunk) return;
                BoatDamageSync.SyncRestoredSunkBuoyancy(__instance);
            }
            catch (Exception ex) { Warn(ex); }
        }

        private static IEnumerable<CodeInstruction> Intake(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var field = AccessTools.Field(typeof(GameState), nameof(GameState.lastBoat));
            int index = code.FindIndex(i => i.opcode == OpCodes.Ldsfld && Equals(i.operand, field));
            if (field?.FieldType != typeof(Transform) || index < 0 ||
                code.FindIndex(index + 1, i => i.opcode == OpCodes.Ldsfld && Equals(i.operand, field)) >= 0)
                throw new InvalidOperationException("Unexpected lastBoat access");
            // Keep the original load (including all branch targets). No global state is changed.
            code.Insert(index + 1, new CodeInstruction(OpCodes.Ldarg_0));
            code.Insert(index + 2, new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(BoatWaterHooks), nameof(IntakeBoat))));
            return code;
        }

        private static Transform IntakeBoat(Transform lastBoat, BoatDamage damage)
        {
            try
            {
                if (damage == null) return lastBoat;
                bool connected = SessionGateway.IsGameplayConnected();
                var runtime = CoopBehaviour.Instance;
                bool drives = connected && runtime?.Boats?.Drives(damage.transform) == true;
                bool leader = connected && runtime?.Authority?.HasBubbleAssignment == true && runtime.Authority.IsBubbleLeader;
                var body = leader && !drives ? damage.GetComponent<Rigidbody>() : null;
                bool dynamic = body != null && !body.isKinematic;
                bool canAuthor = dynamic && BoatActivityPatches.CanAuthorBodyPhysics(runtime, body);
                return BoatPresentation.AllowWaterIntake(connected, lastBoat == damage.transform, drives, leader, dynamic, canAuthor)
                    ? damage.transform
                    : null;
            }
            catch (Exception ex) { Warn(ex); }
            return lastBoat;
        }

        private static IEnumerable<CodeInstruction> Audio(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            MethodInfo getter = AccessTools.PropertyGetter(typeof(Rigidbody), nameof(Rigidbody.angularVelocity));
            var reads = code.FindAll(i => (i.opcode == OpCodes.Call || i.opcode == OpCodes.Callvirt) && Equals(i.operand, getter));
            if (getter == null || reads.Count != 1) throw new InvalidOperationException("Unexpected angularVelocity access");
            reads[0].opcode = OpCodes.Call;
            reads[0].operand = AccessTools.Method(typeof(BoatWaterHooks), nameof(SloshVelocity));
            return code;
        }

        private sealed class Sample
        {
            public int Frame = -1;
            public bool Paused;
            public Quaternion Rotation;
            public Vector3 Position;
        }

        private static readonly ConditionalWeakTable<Rigidbody, Sample> Samples = new ConditionalWeakTable<Rigidbody, Sample>();
        private static CoopLog.Repeat _errors;
        private static void Warn(Exception ex)
        {
            try { Plugin.Logger?.ReportError("[BoatWater] Could not resolve boat input", ex, ref _errors); } catch { }
        }

        // UpdateAudio reads only the magnitude. Never write a velocity to the frozen joint.
        private static Vector3 SloshVelocity(Rigidbody body)
        {
            try
            {
                if (body == null) return Vector3.zero;
                if (!body.isKinematic || !SessionGateway.IsGameplayConnected()) return body.angularVelocity;
                var tr = body.transform;
                var damage = tr.GetComponent<BoatDamageWater>()?.damage;
                if (damage == null || CoopBehaviour.Instance?.Boats?.Drives(damage.transform) != true)
                    return body.angularVelocity;
                var prev = Samples.GetOrCreateValue(body);
                Quaternion rotation = tr.rotation;
                Vector3 position = tr.position;
                bool paused = Time.timeScale == 0f || CoopBehaviour.Instance?.WorldGameplayPaused == true;
                float speed = 0f;
                if (BoatPresentation.AllowSloshSample(paused, prev.Paused, prev.Frame, Time.frameCount))
                {
                    Quaternion delta = rotation * Quaternion.Inverse(prev.Rotation);
                    speed = BoatPresentation.AngularSpeed(new Vector3(delta.x, delta.y, delta.z).magnitude,
                        delta.w, Time.deltaTime, (position - prev.Position).sqrMagnitude);
                }
                prev.Frame = Time.frameCount;
                prev.Paused = paused;
                prev.Rotation = rotation;
                prev.Position = position;
                return Vector3.right * speed;
            }
            catch (Exception ex) { Warn(ex); return Vector3.zero; }
        }
    }
}
