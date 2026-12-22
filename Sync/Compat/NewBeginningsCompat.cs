using System;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Releases New Beginnings' OffshoreHold on the host when a remote guest boards the held
    /// starter boat while the host is still ashore.
    /// </summary>
    internal static class NewBeginningsCompat
    {
        public const string Guid = "com.skeptic043.sailwind.newbeginnings";
        private const float CheckIntervalSeconds = 0.25f;

        public static bool Ready { get => _adapterReady && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _adapterReady = value; }
        private static bool _adapterReady;

        private static MethodInfo _tryGetHold;
        private static MethodInfo _removeActive;
        private static readonly object[] TryGetArgs = new object[4];
        private static float _nextCheckAt;
        private static CoopLog.Repeat _faults;

        public static void Install()
        {
            _adapterReady = false;
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info?.Instance == null)
                return;

            var holdType = info.Instance.GetType().Assembly.GetType("NewBeginnings.OffshoreHold", true);
            _tryGetHold = AccessTools.Method(holdType, "TryGetHold");
            _removeActive = AccessTools.Method(holdType, "RemoveActive", Type.EmptyTypes);
            if (_tryGetHold == null || _removeActive == null)
                throw new MissingMemberException("New Beginnings OffshoreHold API changed.");

            _adapterReady = true;
            Plugin.Logger.LogInfo("[NewBeginningsCompat] Ready for New Beginnings " + info.Metadata.Version);
        }

        public static void Tick()
        {
            if (!Ready) return;
            var coop = CoopBehaviour.Instance;
            if (coop == null || !coop.PlayingCoop || !SessionGateway.IsHostOrBubbleLeader()) return;

            float now = Time.unscaledTime;
            if (now < _nextCheckAt) return;
            _nextCheckAt = now + CheckIntervalSeconds;

            try
            {
                Rigidbody heldBody = null;
                try
                {
                    Array.Clear(TryGetArgs, 0, TryGetArgs.Length);
                    if (!(_tryGetHold.Invoke(null, TryGetArgs) is true))
                        return;
                    heldBody = TryGetArgs[0] as Rigidbody;
                }
                finally
                {
                    Array.Clear(TryGetArgs, 0, TryGetArgs.Length);
                }

                if (heldBody == null) return;
                var players = coop.Players;
                if (players == null) return;

                ushort matchedId = BoatLocator.IndexOf(heldBody.transform);
                bool boarded = matchedId != BoatLocator.NoBoat && players.AnyRemoteOnBoat(matchedId);
                if (!boarded)
                {
                    int childCount = heldBody.transform.childCount;
                    for (int i = 0; i < childCount; i++)
                    {
                        ushort childId = BoatLocator.IndexOf(heldBody.transform.GetChild(i));
                        if (childId != BoatLocator.NoBoat && players.AnyRemoteOnBoat(childId))
                        {
                            matchedId = childId;
                            boarded = true;
                            break;
                        }
                    }
                }

                if (boarded && SessionGateway.SimulatesBoat(matchedId))
                {
                    _removeActive.Invoke(null, null);
                    Plugin.Logger.LogInfo("[NewBeginningsCompat] Released offshore hold because a crewmate boarded boat #" + matchedId);
                }
            }
            catch (Exception e) { Warn("check offshore hold", e); }
        }

        public static void Reset()
        {
            _nextCheckAt = 0f;
            Array.Clear(TryGetArgs, 0, TryGetArgs.Length);
        }

        private static void Warn(string action, Exception e)
            => Plugin.Logger.ReportError("[NewBeginningsCompat] Could not " + action, e.InnerException ?? e, ref _faults);
    }
}
