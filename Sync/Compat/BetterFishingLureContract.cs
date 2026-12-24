using System;
using System.Reflection;

namespace SailwindCoop.Sync
{
    // BetterFishing's native AttachHookType prefix owns the entire mutation;
    // interception of just its coroutine cannot prevent changes to rod state.
    internal static class BetterFishingLureContract
    {
        internal static bool IsOuterPrefix(MethodInfo method, Type held, Type rod, Type visual)
        {
            if (method == null || !method.IsStatic || method.IsGenericMethod || method.ReturnType != typeof(bool)) return false;
            var args = method.GetParameters();
            return args.Length == 4 && args[0].ParameterType == held && args[1].ParameterType == rod &&
                args[2].ParameterType == visual && args[3].ParameterType == typeof(bool).MakeByRefType();
        }
        internal static bool BlockMutation(bool adapterMayRun, bool inServerSceneOrTransition) =>
            adapterMayRun && inServerSceneOrTransition;

        internal static bool AllowNativeOrFailClosed(Func<bool> guarded, Action<Exception> report)
        {
            try { return guarded(); }
            catch (Exception error)
            {
                try { report?.Invoke(error); } catch { } // logging cannot restore a destructive native path
                return false;
            }
        }
        internal static bool SuppressOuterMutation(ref bool nativeResult, ref bool prefixResult)
        {
            // The vendor method is itself a Harmony prefix. Its false return
            // skips the original game's AttachHookType; true would permit it.
            nativeResult = true;
            prefixResult = false;
            return false;
        }
    }
}