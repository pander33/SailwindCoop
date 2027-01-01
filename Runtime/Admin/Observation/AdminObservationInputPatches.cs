using System;
using HarmonyLib;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    /// <summary>Suppress input, not physics/controller components. No static mouse/cursor/clock/collision flags to restore.</summary>
    internal static class AdminObservationInputPatches
    {
        internal static bool Ready { get; private set; }
        internal static void Apply(Harmony harmony)
        {
            Ready=false;
            var hooks=new PatchHookCatalog();
            foreach(string name in new[]{"GetKey","GetKeyDown","GetKeyUp"})
                hooks.Install(typeof(GameInput),name,new[]{typeof(InputName)},m=>harmony.Patch(m,prefix:new HarmonyMethod(typeof(AdminObservationInputPatches),nameof(Key))));
            foreach(string name in new[]{"GetPrimaryVertical","GetPrimaryHorizontal","GetSecondaryVertical","GetSecondaryHorizontal","GetScrollAxis"})
                hooks.Install(typeof(GameInput),name,Type.EmptyTypes,m=>harmony.Patch(m,prefix:new HarmonyMethod(typeof(AdminObservationInputPatches),nameof(Axis))));
            hooks.Install(typeof(MouseLook),"Update",Type.EmptyTypes,m=>harmony.Patch(m,prefix:new HarmonyMethod(typeof(AdminObservationInputPatches),nameof(Mouse))));
            hooks.Install(typeof(OVRPlayerController),nameof(OVRPlayerController.UpdateMovement),Type.EmptyTypes,m=>harmony.Patch(m,prefix:new HarmonyMethod(typeof(AdminObservationInputPatches),nameof(Movement))));
            PatchHealth.Report("Admin observer input",hooks);
            Ready=hooks.Installed==hooks.Total;
            if(!Ready)throw new InvalidOperationException(hooks.Detail);
        }
        private static bool Key(ref bool __result)
        { if(!AdminObservationController.BlocksGameplayInput)return true; __result=false;return false; }
        private static bool Axis(ref float __result)
        { if(!AdminObservationController.BlocksGameplayInput)return true; __result=0f;return false; }
        private static bool Mouse()=>CoopBehaviour.Instance?.AdminObservationInputBlocked != true; // physical flight keeps native first-person look
        private static bool Movement(OVRPlayerController __instance,ref Vector3 ___MoveThrottle)
        {
            if(!AdminObservationController.BlocksGameplayInput||__instance!=Refs.ovrController)return true;
            // Native UpdateController still applies gravity/collision. Never disable CharacterController.
            ___MoveThrottle.x=0; ___MoveThrottle.z=0;return false;
        }
    }
}
