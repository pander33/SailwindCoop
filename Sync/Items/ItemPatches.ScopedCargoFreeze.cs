using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace SailwindCoop.Sync
{
    public static partial class ItemPatches
    {
        private static bool _nativeScopedFreezeBound, _warnedScopedFreeze;
        internal static bool NativeScopedFreezeBound => _nativeScopedFreezeBound;

        private static void InstallNativeScopedCargoFreeze(Harmony harmony)
        {
            _nativeScopedFreezeBound = false;
            try
            {
                var update = AccessTools.DeclaredMethod(typeof(ItemRigidbody), "FixedUpdate", Type.EmptyTypes);
                if (update == null) { UnboundScopedFreeze(); return; }
                harmony.Patch(update, transpiler: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(ItemPatches),
                    nameof(BindNativeScopedCargoFreeze))) { after = new[] { EconomyOverhaulCompat.Guid } });
            }
            catch { _nativeScopedFreezeBound = false; UnboundScopedFreeze(); }
        }

        private static void UnboundScopedFreeze()
        {
            if (_warnedScopedFreeze) return;
            _warnedScopedFreeze = true;
            WarnPatch("[ItemPatches] Unrecognized native cargo freeze condition; preserving native bed and shipyard restrictions.");
        }

        // Rewrite only the two reads inside the native kinematic guard. Native sleep, mesh idling,
        // range/EO cleanup and every other caller of GameState remain untouched, including nested hooks.
        private static IEnumerable<CodeInstruction> BindNativeScopedCargoFreeze(IEnumerable<CodeInstruction> instructions)
        {
            _nativeScopedFreezeBound = false; // Harmony may rebuild the IL after another mod loads.
            var code = new List<CodeInstruction>(instructions);
            var playing = AccessTools.Field(typeof(GameState), nameof(GameState.playing));
            var recovering = AccessTools.Field(typeof(GameState), nameof(GameState.recovering));
            var sleeping = AccessTools.Field(typeof(GameState), nameof(GameState.sleeping));
            var bed = AccessTools.Field(typeof(GameState), nameof(GameState.inBed));
            var yard = AccessTools.Field(typeof(GameState), nameof(GameState.currentShipyard));
            var truth = AccessTools.DeclaredMethod(typeof(UnityEngine.Object), "op_Implicit", new[] { typeof(UnityEngine.Object) });
            bool Read(int i, FieldInfo f) => f != null && code[i].opcode == OpCodes.Ldsfld && Equals(code[i].operand, f);
            bool True(int i) => code[i].opcode == OpCodes.Brtrue_S || code[i].opcode == OpCodes.Brtrue;
            bool False(int i) => code[i].opcode == OpCodes.Brfalse_S || code[i].opcode == OpCodes.Brfalse;
            bool To(int i,int to) => code[i].operand is Label label && code[to].labels.Contains(label);
            int found = -1;
            for (int i = 0; truth != null && i+14 < code.Count; ++i)
            {
                if (!Read(i, playing) || !False(i+1) || !Read(i+2, recovering) || !True(i+3) ||
                    !Read(i+4, sleeping) || !True(i+5) || !Read(i+6, bed) || !code[i+7].Calls(truth) ||
                    !True(i+8) || !Read(i+9, yard) || !code[i+10].Calls(truth) || !False(i+11) ||
                    code[i+12].opcode != OpCodes.Ldc_I4_1 || code[i+13].opcode != OpCodes.Stloc_1 ||
                    !To(i+1,i+12) || !To(i+3,i+12) || !To(i+5,i+12) || !To(i+8,i+12) || !To(i+11,i+14))
                    continue;
                if (found >= 0) { UnboundScopedFreeze(); return code; } // ambiguous adjacent patch
                found = i;
            }
            if (found < 0) { UnboundScopedFreeze(); return code; }
            for (int i=found; i<found+12; ++i)
                if (code[i].blocks.Count != 0 || (i != found && code[i].labels.Count != 0))
                { UnboundScopedFreeze(); return code; }
            code[found+6] = new CodeInstruction(OpCodes.Ldarg_0);
            code[found+7] = new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(ItemPatches), nameof(NativeBedFreeze)));
            code[found+9] = new CodeInstruction(OpCodes.Ldarg_0);
            code[found+10] = new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(ItemPatches), nameof(NativeShipyardFreeze)));
            _nativeScopedFreezeBound = true;
            return code;
        }

        // A replaced/orphaned native proxy must never borrow the item's current physical witness.
        private static bool TryGetCurrentNativeFreezeItem(ItemRigidbody proxy, out ShipItem item)
        {
            item = proxy != null ? proxy.GetShipItem() : null;
            return item != null && item.itemRigidbodyC == proxy;
        }

        private static bool NativeBedFreeze(ItemRigidbody proxy)
        {
            return GameState.inBed && (!TryGetCurrentNativeFreezeItem(proxy, out var item) || ScopedCargoFreeze.BedFreeze(item));
        }

        private static bool NativeShipyardFreeze(ItemRigidbody proxy)
        {
            if (!ScopedCargoFreeze.HasLocalEditor) return false;
            return TryGetCurrentNativeFreezeItem(proxy, out var item)
                ? ScopedCargoFreeze.ShipyardFreeze(item)
                : GameState.currentShipyard != null;
        }
    }
}
