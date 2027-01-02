using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public static partial class ItemPatches
    {
        internal static bool NativeDeckRangeBound => _nativeDeckRangeBound;
        private static bool _nativeDeckRangeBound;

        private static void InstallNativeDeckRange(Harmony harmony)
        {
            _nativeDeckRangeBound = false;
            try
            {
                var target = AccessTools.DeclaredMethod(typeof(ItemRigidbody), "FixedUpdate", Type.EmptyTypes);
                var transpiler = Callback(nameof(BindNativeDeckRange));
                transpiler.after = new[] { EconomyOverhaulCompat.Guid };
                harmony.Patch(target, transpiler: transpiler);
            }
            catch (Exception ex)
            {
                _nativeDeckRangeBound = false;
                WarnPatch("[ItemPatches] Could not bind deck item distance; keeping native range: " + ex.Message);
            }
        }

        // Only replace the true value written by the actual camera-distance branch.
        // Leave both stores, the conditional, native jitter and any later removal (including EO) alone.
        private static IEnumerable<CodeInstruction> BindNativeDeckRange(IEnumerable<CodeInstruction> instructions)
        {
            _nativeDeckRangeBound = false;
            var code = new List<CodeInstruction>(instructions);
            var camera = AccessTools.PropertyGetter(typeof(Camera), nameof(Camera.main));
            var transform = AccessTools.PropertyGetter(typeof(Component), nameof(Component.transform));
            var position = AccessTools.PropertyGetter(typeof(Transform), nameof(Transform.position));
            var item = AccessTools.Field(typeof(ItemRigidbody), "item");
            var distance = AccessTools.Method(typeof(Vector3), nameof(Vector3.Distance), new[]{typeof(Vector3),typeof(Vector3)});
            var range = AccessTools.Field(typeof(ItemRigidbody), "outOfRange");
            var timer = AccessTools.Field(typeof(ItemRigidbody), "distanceCheckTimer");
            var random = AccessTools.Method(typeof(UnityEngine.Random), nameof(UnityEngine.Random.Range), new[]{typeof(float),typeof(float)});
            bool Branch(int at, OpCode longCode, OpCode shortCode) => code[at].opcode == longCode || code[at].opcode == shortCode;
            int site = -1;
            for (int i = 0; i + 21 < code.Count; i++)
            {
                if (!code[i].Calls(camera) || !code[i+1].Calls(transform) || !code[i+2].Calls(position) ||
                    code[i+3].opcode != OpCodes.Ldarg_0 || !code[i+4].LoadsField(item) ||
                    !code[i+5].Calls(transform) || !code[i+6].Calls(position) || !code[i+7].Calls(distance) ||
                    code[i+8].opcode != OpCodes.Ldc_R4 || !Equals(code[i+8].operand,800f) ||
                    !Branch(i+9,OpCodes.Ble_Un,OpCodes.Ble_Un_S) || code[i+10].opcode != OpCodes.Ldarg_0 ||
                    code[i+11].opcode != OpCodes.Ldc_I4_1 || !code[i+12].StoresField(range) ||
                    !Branch(i+13,OpCodes.Br,OpCodes.Br_S) || code[i+14].opcode != OpCodes.Ldarg_0 ||
                    code[i+15].opcode != OpCodes.Ldc_I4_0 || !code[i+16].StoresField(range) ||
                    code[i+17].opcode != OpCodes.Ldarg_0 || !Equals(code[i+18].operand,5f) ||
                    !Equals(code[i+19].operand,8f) || !code[i+20].Calls(random) || !code[i+21].StoresField(timer))
                    continue;
                if (site != -1 || !(code[i+9].operand is Label near) || !code[i+14].labels.Contains(near) ||
                    !(code[i+13].operand is Label finish) || !code[i+17].labels.Contains(finish) ||
                    code[i+11].labels.Count != 0 || code[i+11].blocks.Count != 0 ||
                    code[i+12].labels.Count != 0 || code[i+12].blocks.Count != 0)
                    return code;
                site = i+11;
            }
            if (site < 0)
            {
                WarnPatch("[ItemPatches] Native deck distance site not recognized; keeping native range.");
                return code;
            }
            code[site] = new CodeInstruction(OpCodes.Ldarg_0);
            code.Insert(site+1, new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(ItemPatches),nameof(UseNativeFarRange))));
            _nativeDeckRangeBound = true;
            return code;
        }

        private static bool UseNativeFarRange(ItemRigidbody proxy)
        {
            try { return !_nativeDeckRangeBound || proxy == null || !ItemSync.LooseSimulatedDeck(proxy.GetShipItem(), proxy, out _); }
            catch { return true; }
        }
    }
}
