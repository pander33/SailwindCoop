using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Crest;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Separates Crest's wave phase evaluation time T from OceanRenderer.CurrentTime's monotonic
    /// render-update guard (ShapeGerstnerBatched.UpdateData).
    ///
    /// Audits all five sites in ShapeGerstnerBatched before patching; if any signature or call
    /// count differs from the expected Crest build, installs zero patches and reports the reason
    /// so CrestWaterSync degrades cleanly to its legacy path.
    /// </summary>
    internal static class CrestWaveClockPatches
    {
        private static readonly MethodInfo OceanCurrentTimeGetter =
            AccessTools.PropertyGetter(typeof(OceanRenderer), nameof(OceanRenderer.CurrentTime));
        private static readonly MethodInfo ResolveWaveTimeMethod =
            AccessTools.Method(typeof(CrestWaterSync), nameof(CrestWaterSync.ResolveWaveEvaluationTime),
                new[] { typeof(OceanRenderer) });

        internal static bool Installed { get; private set; }
        internal static string AuditFailureReason { get; private set; } = "";

        internal static void Apply(Harmony harmony)
        {
            Installed = false;
            AuditFailureReason = "";
            var hooks = new PatchHookCatalog();

            if (OceanCurrentTimeGetter == null || ResolveWaveTimeMethod == null)
            {
                AuditFailureReason = "missing-clock-accessor";
                hooks.InspectType(null, "Crest.OceanRenderer.get_CurrentTime");
                PatchHealth.Report("CrestWaveClock", hooks);
                return;
            }

            MethodInfo updateData = AccessTools.Method(typeof(ShapeGerstnerBatched), "UpdateData", Type.EmptyTypes);
            MethodInfo updateBatch = AccessTools.Method(typeof(ShapeGerstnerBatched), "UpdateBatch",
                new[] { typeof(int), typeof(int), typeof(int), typeof(ShapeGerstnerBatched.GerstnerBatch) });
            MethodInfo getSurfaceVel = AccessTools.Method(typeof(ShapeGerstnerBatched), nameof(ShapeGerstnerBatched.GetSurfaceVelocity),
                new[] { typeof(Vector3).MakeByRefType(), typeof(float), typeof(Vector3).MakeByRefType() });
            MethodInfo sampleNormal = AccessTools.Method(typeof(ShapeGerstnerBatched), nameof(ShapeGerstnerBatched.SampleNormal),
                new[] { typeof(Vector3).MakeByRefType(), typeof(float), typeof(Vector3).MakeByRefType() });
            MethodInfo sampleDisp = AccessTools.Method(typeof(ShapeGerstnerBatched), nameof(ShapeGerstnerBatched.SampleDisplacement),
                new[] { typeof(Vector3).MakeByRefType(), typeof(float), typeof(Vector3).MakeByRefType() });

            int updateDataCalls = CountCurrentTimeCalls(updateData);
            if (updateData == null || updateDataCalls != 2)
            {
                AuditFailureReason = "UpdateData-calls=" + updateDataCalls;
                Plugin.Logger?.LogWarning("[CrestWaveClock] Audit failed (" + AuditFailureReason + "); keeping native clock.");
                hooks.InspectType(null, "Crest.ShapeGerstnerBatched.UpdateData");
                PatchHealth.Report("CrestWaveClock", hooks);
                return;
            }

            var targets = new[] { updateBatch, getSurfaceVel, sampleNormal, sampleDisp };
            var names = new[] { "UpdateBatch(4)", "GetSurfaceVelocity", "SampleNormal", "SampleDisplacement" };
            for (int i = 0; i < targets.Length; i++)
            {
                int calls = CountCurrentTimeCalls(targets[i]);
                if (targets[i] == null || calls != 1)
                {
                    AuditFailureReason = names[i] + "-calls=" + calls;
                    Plugin.Logger?.LogWarning("[CrestWaveClock] Audit failed (" + AuditFailureReason + "); keeping native clock.");
                    hooks.InspectType(null, "Crest.ShapeGerstnerBatched." + names[i]);
                    PatchHealth.Report("CrestWaveClock", hooks);
                    return;
                }
            }

            var transpiler = new HarmonyMethod(typeof(CrestWaveClockPatches), nameof(ReplaceCurrentTimeTranspiler));
            var patched = new List<MethodInfo>(targets.Length);
            try
            {
                for (int i = 0; i < targets.Length; i++)
                {
                    harmony.Patch(targets[i], transpiler: transpiler);
                    patched.Add(targets[i]);
                }
                Installed = true;
                Plugin.Logger?.LogInfo("[CrestWaveClock] Installed wave evaluation clock separation on 4 ShapeGerstnerBatched methods.");
            }
            catch (Exception ex)
            {
                AuditFailureReason = "patch-exception:" + ex.GetType().Name;
                Plugin.Logger?.LogWarning("[CrestWaveClock] Patch failed, rolling back: " + ex.Message);
                for (int i = 0; i < patched.Count; i++)
                {
                    try { harmony.Unpatch(patched[i], HarmonyPatchType.Transpiler, harmony.Id); } catch { }
                }
                hooks.InspectType(null, "Crest.ShapeGerstnerBatched.WaveClock");
            }
            PatchHealth.Report("CrestWaveClock", hooks);
        }

        private static int CountCurrentTimeCalls(MethodInfo method)
        {
            if (method == null) return -1;
            try
            {
                var instructions = PatchProcessor.GetOriginalInstructions(method);
                if (instructions == null) return -1;
                int count = 0;
                for (int i = 0; i < instructions.Count; i++)
                {
                    var ins = instructions[i];
                    if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt) &&
                        Equals(ins.operand, OceanCurrentTimeGetter))
                        count++;
                }
                return count;
            }
            catch { return -1; }
        }

        private static IEnumerable<CodeInstruction> ReplaceCurrentTimeTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            int replaced = 0;
            foreach (var ins in instructions)
            {
                if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt) &&
                    Equals(ins.operand, OceanCurrentTimeGetter))
                {
                    replaced++;
                    var call = new CodeInstruction(OpCodes.Call, ResolveWaveTimeMethod);
                    call.labels.AddRange(ins.labels);
                    call.blocks.AddRange(ins.blocks);
                    yield return call;
                }
                else
                {
                    yield return ins;
                }
            }
            if (replaced != 1)
                throw new InvalidOperationException("Expected exactly 1 OceanRenderer.CurrentTime call, found " + replaced);
        }
    }
}
