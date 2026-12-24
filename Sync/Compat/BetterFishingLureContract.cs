using System;
using System.Reflection;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace SailwindCoop.Sync
{
    // BetterFishing's native AttachHookType prefix owns the entire mutation;
    // interception of just its coroutine cannot prevent changes to rod state.
    internal static class BetterFishingLureContract
    {
        // Unlike the removed Classic prefab check, this pin is used specifically to qualify
        // the production typed slot IDs and native mesh/material assets of SwapLureV1.
        internal static bool IsQualifiedToolsBundle(string path)
        {
            if(string.IsNullOrEmpty(path)||!File.Exists(path))return false;
            using(var file=File.OpenRead(path))using(var sha=SHA256.Create())
                return file.Length==23089847&&BitConverter.ToString(sha.ComputeHash(file)).Replace("-","")=="456D5DD1EA7365A547E9C63EEF35F599C5658EB523D68F10B64CAD5A53E5985E";
        }
        // Bounded global send cadence must not starve later rods. Never-sent projections
        // precede retries; thereafter choose the least recently acknowledged attempt.
        internal static uint NextProjectionAck(IEnumerable<uint> rods,IReadOnlyDictionary<uint,float> sent,float now,float retryAfter)
        {
            uint next=0;float oldest=float.PositiveInfinity;bool unsent=false;
            foreach(uint id in rods)
            {
                if(id==0)continue;
                if(!sent.TryGetValue(id,out float last))
                {if(!unsent||id<next){next=id;unsent=true;}continue;}
                if(unsent||now-last<retryAfter)continue;
                if(next==0||last<oldest||last==oldest&&id<next){next=id;oldest=last;}
            }
            return next;
        }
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