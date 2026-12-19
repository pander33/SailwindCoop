using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public static partial class ItemPatches
    {
        private static bool _wallPreviewBound, _wallReleaseBound, _wallInputsInstalled;
        internal static bool NativeConsumeCustodyInputReady { get; private set; }
        internal static bool NativeWallHooksInstalled => _wallInputsInstalled && _wallPreviewBound && _wallReleaseBound;

        private static void InstallNativeWallInputs(Harmony harmony, PatchHookCatalog hooks)
        {
            _wallInputsInstalled = false;
            NativeConsumeCustodyInputReady = false;
            bool releaseInstalled = TryPatch(harmony, hooks, typeof(GoPointer), "LateUpdate", Type.EmptyTypes,
                transpilerName: nameof(BindNativeWallRelease));
            NativeConsumeCustodyInputReady &= releaseInstalled;
            // The held-item fence is independent of whether native wall placement
            // was qualified. Only the wall projection needs these additional hooks.
            if (!DedicatedClientSession.NativeWallUnityQualified || !NativeLampHooksInstalled ||
                !NativeLampClientQualification.ValidatedInIsolatedNativeGame ||
                !NativeLampClientQualification.MatchesPinnedAssembly()) return;
            _wallInputsInstalled = releaseInstalled && _wallReleaseBound && TryPatch(harmony, hooks, typeof(ShipItem), "Update", Type.EmptyTypes,
                transpilerName: nameof(BindNativeWallPreview)) && _wallPreviewBound;
            if (!_wallInputsInstalled)
                WarnPatch("[ItemPatches] Native wall input sites not verified. Wall capability unavailable.");
        }

        // 1.0.3: only the successful wall preview reaches SetUpTargeter.
        // Consume RaycastHit V_1 there, not a reconstruction in a later frame.
        private static IEnumerable<CodeInstruction> BindNativeWallPreview(IEnumerable<CodeInstruction> instructions,
            MethodBase original)
        {
            _wallPreviewBound = false;
            var code = new List<CodeInstruction>(instructions);
            var locals = original?.GetMethodBody()?.LocalVariables;
            var setup = AccessTools.DeclaredMethod(typeof(ShipItem), "SetUpTargeter",
                new[] { typeof(Vector3), typeof(Quaternion), typeof(Mesh) });
            var flag = AccessTools.DeclaredField(typeof(ShipItem), "inRangeOfWall");
            var callback = AccessTools.DeclaredMethod(typeof(ItemPatches), nameof(OnNativeWallPreview));
            int call = setup == null ? -1 : code.FindIndex(i => i.Calls(setup));
            if (locals == null || locals.Count < 2 || locals[1].LocalType != typeof(RaycastHit) ||
                flag == null || callback == null || call < 10 || code.FindIndex(call + 1, i => i.Calls(setup)) >= 0 ||
                code[call - 10].opcode != OpCodes.Ldc_I4_1 || code[call - 9].opcode != OpCodes.Stfld ||
                !Equals(code[call - 9].operand, flag)) return code;
            for (int i = call - 10; i <= call; i++)
                if (code[i].blocks.Count != 0 || code[i].labels.Count != 0) return code;
            code.InsertRange(call + 1, new[] { new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldloc_1), new CodeInstruction(OpCodes.Call, callback) });
            _wallPreviewBound = true;
            return code;
        }

        // The F-release path has already checked collisions and loaded its
        // physical body. The two other OnDrop sites (click and non-ship item)
        // are not placements. If a placement is captured, skip the native
        // write and optional throw, landing on the native throw-power reset.
        private static IEnumerable<CodeInstruction> BindNativeWallRelease(IEnumerable<CodeInstruction> instructions)
        {
            _wallReleaseBound = false;
            NativeConsumeCustodyInputReady = false;
            var code = new List<CodeInstruction>(instructions);
            var drop = AccessTools.DeclaredMethod(typeof(PickupableItem), "OnDrop", Type.EmptyTypes);
            var clear = AccessTools.DeclaredMethod(typeof(GoPointer), "DropItem", Type.EmptyTypes);
            var held = AccessTools.DeclaredField(typeof(GoPointer), "heldItem");
            var power = AccessTools.DeclaredField(typeof(GoPointer), "currentThrowPower");
            var delay = AccessTools.DeclaredField(typeof(GoPointer), "throwDelay");
            var callback = AccessTools.DeclaredMethod(typeof(ItemPatches), nameof(OnNativeWallRelease));
            var interact = AccessTools.DeclaredMethod(typeof(GoPointer), "MainButtonDown", Type.EmptyTypes);
            var checkedInteract = AccessTools.DeclaredMethod(typeof(ItemPatches), nameof(CheckedHeldItemInteraction));
            if (drop == null || clear == null || held == null || power == null || delay == null || callback == null)
                return code;
            int call = code.FindIndex(i => i.Calls(drop));
            if (call < 3 || call + 7 >= code.Count || code.FindAll(i => i.Calls(drop)).Count != 3 ||
                (code[call - 3].opcode != OpCodes.Stloc_S && code[call - 3].opcode != OpCodes.Stloc) ||
                code[call - 2].opcode != OpCodes.Ldarg_0 || code[call - 1].opcode != OpCodes.Ldfld ||
                !Equals(code[call - 1].operand, held) || code[call + 1].opcode != OpCodes.Ldarg_0 ||
                !code[call + 2].Calls(clear) || code[call + 3].opcode != OpCodes.Ldarg_0 ||
                !Equals(code[call + 4].operand, power) || code[call + 5].opcode != OpCodes.Ldarg_0 ||
                !Equals(code[call + 6].operand, delay) ||
                (code[call + 7].opcode != OpCodes.Ble_Un_S && code[call + 7].opcode != OpCodes.Ble_Un) ||
                !(code[call + 7].operand is Label reset)) return code;
            int target = code.FindIndex(call + 8, i => i.labels.Contains(reset));
            if (target < 0 || target + 2 >= code.Count || code[target].opcode != OpCodes.Ldarg_0 ||
                code[target + 1].opcode != OpCodes.Ldc_R4 || !Equals(code[target + 1].operand, 0f) ||
                code[target + 2].opcode != OpCodes.Stfld || !Equals(code[target + 2].operand, power)) return code;
            for (int i = call - 2; i < target; i++)
                if (code[i].blocks.Count != 0 || code[i].labels.Count != 0) return code;
            code.InsertRange(call - 2, new[] { new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call, callback), new CodeInstruction(OpCodes.Brtrue, reset) });
            _wallReleaseBound = true;
            if (interact == null || checkedInteract == null || code.FindAll(i => i.Calls(interact)).Count != 1) return code;
            int click = code.FindIndex(i => i.Calls(interact));
            if (click + 1 >= code.Count || (code[click + 1].opcode != OpCodes.Brfalse_S &&
                code[click + 1].opcode != OpCodes.Brfalse) || code[click + 1].labels.Count != 0 ||
                code[click + 1].blocks.Count != 0) return code;
            // Belt and crate writes occur inside OnItemClick and OnActivate,
            // respectively. Gate before *either* dispatch, preserving AltHeld
            // soup animation and the rest of the pointer.
            code.InsertRange(click + 1, new[] { new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call, checkedInteract) });
            NativeConsumeCustodyInputReady = true;
            return code;
        }

        private static void OnNativeWallPreview(ShipItem item, RaycastHit hit)
        {
            try { ItemSync.Instance?.CaptureNativeWallPreview(item, hit); }
            catch (Exception e) { WarnPatch("[ItemPatches] Wall preview unavailable: " + e.Message); }
        }

        private static bool CheckedHeldItemInteraction(bool down, GoPointer pointer) =>
            down && !NativeConsumptionPatches.BlocksPendingItem(pointer?.GetHeldItem() as ShipItem);

        private static bool OnNativeWallRelease(GoPointer pointer)
        {
            if (NativeConsumptionPatches.BlocksPendingItem(pointer?.GetHeldItem() as ShipItem)) return true;
            if (!_wallInputsInstalled) return false;
            try { return ItemSync.Instance?.TakeNativeWallRelease(pointer) == true; }
            catch (Exception e)
            {
                WarnPatch("[ItemPatches] Wall release not confirmed: " + e.Message);
                return CoopBehaviour.Instance?.Dedicated?.UsesNativeWalls == true;
            }
        }
    }
}
