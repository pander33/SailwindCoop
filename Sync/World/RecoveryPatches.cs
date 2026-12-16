using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// The game's recovery (passed out, the Recover button, the world border) in a session. The
    /// boat is the host's: a host's recovery takes it to the port with whoever is aboard, a
    /// client's recovery leaves it alone. On Dedicated, recovery is coordinated with WorldServer
    /// across bubbles. The fee is paid by the player who is recovered.
    /// </summary>
    internal static class RecoveryPatches
    {
        private static float _share = -1f;
        private static FieldInfo _boatRecovered;
        private static MethodInfo _mFindLastVisitedPort;
        // The recovery in progress. The game's two coroutines run inside Run, which stops stepping
        // them once this has moved on: a recovery ended from outside does nothing more.
        private static int _generation;
        private static uint _nextDedicatedRequestId = 1u;
        private static uint _pendingDedicatedRequestId;
        private static ushort _incidentBoat;
        private static Guid _incidentVessel;
        private static bool _dedicatedBoatResolved;
        private static bool _sentDedicatedRequest;
        private static float _dedicatedWaitDeadline;
        private static int _dedicatedStepsPastReset;

        public static void Apply(Harmony harmony)
        {
            int patched = 0;
            PatchGuard.Run(() => { harmony.Patch(AccessTools.Method(typeof(Recovery), "RecoverPlayer"),
                prefix: new HarmonyMethod(typeof(RecoveryPatches), nameof(PreRecover)),
                postfix: new HarmonyMethod(typeof(RecoveryPatches), nameof(PostRecover))); patched++; }, Report);
            PatchGuard.Run(() => { harmony.Patch(AccessTools.Method(typeof(Recovery), "DoRecoverPlayer"),
                postfix: new HarmonyMethod(typeof(RecoveryPatches), nameof(PostRecoverSteps))); patched++; }, Report);
            PatchGuard.Run(() => { harmony.Patch(AccessTools.Method(typeof(Recovery), "RecoverBoat"),
                prefix: new HarmonyMethod(typeof(RecoveryPatches), nameof(PreRecoverBoat)),
                postfix: new HarmonyMethod(typeof(RecoveryPatches), nameof(PostRecoverBoat))); patched++; }, Report);
            PatchGuard.Run(() => { harmony.Patch(AccessTools.Method(typeof(DayLog), "LogRecovery"),
                prefix: new HarmonyMethod(typeof(RecoveryPatches), nameof(PreLogFee))); patched++; }, Report);
            _boatRecovered = AccessTools.Field(typeof(Recovery), "boatRecovered");
            _mFindLastVisitedPort = AccessTools.Method(typeof(Recovery), "FindLastVisitedPort", Type.EmptyTypes);
            if (_boatRecovered != null) patched++;
            else Plugin.Logger.LogWarning("[RecoveryPatches] Recovery.boatRecovered not found: a client's recovery runs the game's boat step on its own copy");
            PatchHealth.Report("Recovery", patched, 5, patched + "/5");
        }

        private static void Report(Exception error) => Plugin.Logger.LogWarning("[RecoveryPatches] " + error.Message);

        private static bool InSession
        {
            get
            {
                CoopBehaviour coop = CoopBehaviour.Instance;
                var net = coop != null ? coop.Net : null;
                return SessionGateway.IsGameplayConnected(net);
            }
        }

        private static bool Client
        {
            get
            {
                CoopBehaviour coop = CoopBehaviour.Instance;
                return InSession && SessionGateway.IsP2PClientOrDedicated(coop != null ? coop.Net : null);
            }
        }

        private static bool HostWithCrew
        {
            get
            {
                CoopBehaviour coop = CoopBehaviour.Instance;
                var net = coop != null ? coop.Net : null;
                return InSession && SessionGateway.IsP2PHost(net) && net.PeerCount > 0;
            }
        }

        /// <summary>
        /// Ends the recovery in progress for good: what is left of the game's coroutines (the fee,
        /// giving control back, clearing the flag) will not run later, over whatever the player is
        /// doing then.
        /// </summary>
        internal static void Cancel()
        {
            _generation++;
            _share = -1f;
            _pendingDedicatedRequestId = 0u;
            _dedicatedBoatResolved = false;
            _sentDedicatedRequest = false;
            _dedicatedWaitDeadline = 0f;
            _dedicatedStepsPastReset = 0;
            try { _boatRecovered?.SetValue(null, true); } catch { }
        }

        internal static void CleanupAbortedRecoveryState(bool restoreWorldState)
        {
            GameState.recovering = false;
            var sleepInst = global::Sleep.instance;
            if (sleepInst != null && sleepInst.recoveryText != null)
                sleepInst.recoveryText.text = "";
            if (restoreWorldState && GameState.playing && !GameState.currentlyLoading)
            {
                var coop = CoopBehaviour.Instance;
                if (coop != null)
                {
                    if (coop.Sleep != null) coop.Sleep.EndSoloSleepForRejoin();
                    if (GameState.inBed == null)
                    {
                        bool menuHolds = (coop.GameMenu != null && coop.GameMenu.WorldMenuOpen) ||
                                         (GameState.inCursorMenu && !coop.CoopMenuOpen);
                        MouseLook.ToggleMouseLook(!menuHolds);
                        if (coop.HostPause != null) coop.HostPause.RestoreControlWhenReady();
                    }
                }
            }
        }

        /// <summary>Moves on with every recovery the game starts and with every <see cref="Cancel"/>:
        /// who took <c>GameState.recovering</c> for itself can tell that the flag is no longer its own.</summary>
        internal static int Generation => _generation;

        // The game works the fee's share out where the player passed out, before it moves him.
        private static void PreRecover()
        {
            _share = -1f;
            // A recovery still under way would share the game's one boat flag with the new one.
            _generation++;
            _pendingDedicatedRequestId = 0u;
            _dedicatedBoatResolved = false;
            _sentDedicatedRequest = false;
            _dedicatedWaitDeadline = 0f;
            _dedicatedStepsPastReset = 0;
            _incidentBoat = 0;
            _incidentVessel = Guid.Empty;
            PatchGuard.Run(() => { if (Client) _share = Recovery.GetRecoveryPercentageCost() * 0.01f; }, Report);
            // Capture before vanilla recovery or our own disembark clears the occupied hull.
            if (SessionGateway.IsDedicatedActive)
                PatchGuard.Run(CaptureIncidentVessel, Report);
        }

        // The recovery waits for its boat step at the end. On P2P client has no boat step; on Dedicated
        // DedicatedWait / Run waits on server confirmation or 4s safety timeout.
        private static void PostRecover()
            => PatchGuard.Run(() =>
            {
                if (Client && !SessionGateway.IsDedicatedActive)
                    _boatRecovered?.SetValue(null, true);
            }, Report);

        internal static void NotifyDedicatedRecoveryResolved(uint requestId)
        {
            if (requestId != 0u && requestId == _pendingDedicatedRequestId)
            {
                _pendingDedicatedRequestId = 0u;
                _dedicatedBoatResolved = true;
                try { _boatRecovered?.SetValue(null, true); } catch { }
            }
        }

        private static void PostRecoverSteps(ref IEnumerator __result)
        {
            IEnumerator steps = __result;
            PatchGuard.Run(() => { if (steps != null) steps = Run(steps, _generation, false); }, Report);
            __result = steps;
        }

        // On P2P client and Dedicated client alike, vanilla RecoverBoat would run only locally without
        // server bubble coordination. On Dedicated we send RecoverVesselRequestMsg instead.
        private static bool PreRecoverBoat(RecoveryPort __0, ref IEnumerator __result)
        {
            bool skip = false;
            bool dedicated = false;
            PatchGuard.Run(() => {
                if (!Client || _boatRecovered == null) return;
                dedicated = SessionGateway.IsDedicatedActive;
                if (dedicated)
                {
                    RecoveryPort port = __0 != null ? __0 : ResolveRecoveryPort();
                    ForceDisembarkAndPlacePlayer(port);
                    SendDedicatedRecoveryRequest(port);
                    skip = true;
                    return;
                }
                _boatRecovered.SetValue(null, true);
                skip = true;
            }, Report);
            if (!skip) return true;
            __result = dedicated ? WaitDedicatedRecovery(_generation) : Nothing();
            return false;
        }

        private static void PostRecoverBoat(ref IEnumerator __result)
        {
            IEnumerator steps = __result;
            PatchGuard.Run(() => { if (steps != null && InSession && !SessionGateway.IsDedicatedActive) steps = Run(steps, _generation, true); }, Report);
            __result = steps;
        }

        /// <summary>Steps one of the game's recovery coroutines while its recovery is the current one.</summary>
        private static IEnumerator Run(IEnumerator steps, int mine, bool boat)
        {
            bool failed = false;
            while (mine == _generation)
            {
                bool more;
                try { more = steps.MoveNext(); }
                catch (Exception error)
                {
                    // The game would stop here and leave the recovery waiting for this step for ever.
                    if (!boat) throw;
                    Plugin.Logger.LogWarning("[RecoveryPatches] the game's boat step failed: " + error);
                    failed = true;
                    break;
                }
                if (!more) break;
                if (!boat && SessionGateway.IsDedicatedActive)
                {
                    PatchGuard.Run(() =>
                    {
                        if (PlayerNeeds.water >= 99.9f && PlayerNeeds.sleep >= 99.9f)
                        {
                            _dedicatedStepsPastReset++;
                            // Vanilla DoRecoverPlayer yields: WaitForEndOfFrame (74), WaitForSeconds(0.5f) (76), WaitForEndOfFrame (84),
                            // then calls RecoverBoat (or logs no boat) and proceeds.
                            if (!_sentDedicatedRequest && _dedicatedStepsPastReset >= 4)
                            {
                                RecoveryPort port = ResolveRecoveryPort();
                                ForceDisembarkAndPlacePlayer(port);
                                SendDedicatedRecoveryRequest(port);
                            }
                        }
                        if (_sentDedicatedRequest && (_dedicatedBoatResolved || Time.realtimeSinceStartup >= _dedicatedWaitDeadline))
                            _boatRecovered?.SetValue(null, true);
                    }, Report);
                }
                yield return steps.Current;
            }

            if (mine != _generation) yield break;
            if (!boat)
            {
                PatchGuard.Run(() =>
                {
                    if (SessionGateway.IsDedicatedActive && !_sentDedicatedRequest)
                    {
                        RecoveryPort port = ResolveRecoveryPort();
                        ForceDisembarkAndPlacePlayer(port);
                        SendDedicatedRecoveryRequest(port);
                    }
                    _boatRecovered?.SetValue(null, true);
                    var coop = CoopBehaviour.Instance;
                    if (coop != null && coop.Dedicated != null)
                        coop.Dedicated.FlushCharacterState(force: true);
                }, Report);
                yield break;
            }
            PatchGuard.Run(() => {
                if (failed) _boatRecovered?.SetValue(null, true);
                // The host's boat stands in the port now, with whoever was aboard.
                if (!HostWithCrew) return;
                Plugin.Logger.LogInfo("[Recovery] host boat recovered: settling the world and resending the boats' state");
                SettleMovedBoat();
            }, Report);
        }

        private static IEnumerator WaitDedicatedRecovery(int mine)
        {
            while (mine == _generation && !_dedicatedBoatResolved && Time.realtimeSinceStartup < _dedicatedWaitDeadline)
                yield return null;
            if (mine == _generation)
            {
                _dedicatedBoatResolved = true;
                try { _boatRecovered?.SetValue(null, true); } catch { }
            }
        }

        private static RecoveryPort ResolveRecoveryPort()
        {
            try { return _mFindLastVisitedPort?.Invoke(null, null) as RecoveryPort; }
            catch { return null; }
        }

        private static void ForceDisembarkAndPlacePlayer(RecoveryPort port)
        {
            DynamicBoatCloneManager.EvacuateAndDisembarkVessel(
                0,
                null,
                null,
                forceDisembarkAll: true,
                placeLocalPos: port != null ? (Vector3?)port.transform.position : null,
                placeRot: port != null ? (Quaternion?)port.transform.rotation : null);
        }

        /// <summary>Dedicated admin debug teleport: place the local player only after
        /// the server moves the vessel (or confirms the on-foot position).</summary>
        internal static void DebugPrepareTeleport(RecoveryPort port)
        {
            if (port == null) return;
            _generation++;
            _pendingDedicatedRequestId = 0u;
            _dedicatedBoatResolved = false;
            _sentDedicatedRequest = false;
            _dedicatedWaitDeadline = 0f;
            _dedicatedStepsPastReset = 0;
            _share = -1f;
            ForceDisembarkAndPlacePlayer(port);
        }

        private static void SendDedicatedRecoveryRequest(RecoveryPort port)
        {
            if (_sentDedicatedRequest) return;
            _sentDedicatedRequest = true;
            var coop = CoopBehaviour.Instance;
            var ded = coop != null ? coop.Dedicated : null;
            if (ded == null || !ded.IsActive)
            {
                _dedicatedBoatResolved = true;
                _boatRecovered?.SetValue(null, true);
                return;
            }

            ushort boatIndex = ResolveCandidateRecoveryBoatIndex(ded);
            ushort destPortIndex = ushort.MaxValue;
            if (port != null && port.parentPort != null)
            {
                destPortIndex = (ushort)Math.Max(0, port.parentPort.portIndex);
            }
            else if (CoordSpace.Ready && Refs.ovrController != null)
            {
                Vector3 realPos = CoordSpace.LocalToReal(Refs.ovrController.transform.position);
                if (WorldPortCatalog.FindNearestPort(realPos, out PortCatalogEntry nearest, out _))
                    destPortIndex = (ushort)Math.Max(0, nearest.PortIndex);
            }

            if (_nextDedicatedRequestId == 0u || _nextDedicatedRequestId >= 0x80000000u) _nextDedicatedRequestId = 1u;
            uint reqId = _nextDedicatedRequestId++;
            if (_nextDedicatedRequestId == 0u || _nextDedicatedRequestId >= 0x80000000u) _nextDedicatedRequestId = 1u;
            _pendingDedicatedRequestId = reqId;
            _dedicatedBoatResolved = false;
            _dedicatedWaitDeadline = Time.realtimeSinceStartup + 4f;

            ded.Send(new RecoverVesselRequestMsg
            {
                Mode = boatIndex > 0 ? RecoverVesselRequestMsg.ModePlayerAndVessel : RecoverVesselRequestMsg.ModePlayerOnly,
                BoatIndex = boatIndex,
                DestinationPortIndex = destPortIndex,
                ClientRequestId = reqId,
            }, DeliveryMethod.ReliableOrdered);
        }

        private static void CaptureIncidentVessel()
        {
            var ded = CoopBehaviour.Instance?.Dedicated;
            if (ded == null || !ded.IsActive) return;
            Transform aboard = LocalEmbark.Hull();
            Transform candidate = aboard != null ? aboard : GameState.lastOwnedBoat;
            if (candidate == null) return;
            // Last-owned can be a root rather than the embark hull. Never substitute
            // another registered boat, and don't drag a distant ship to a stranded sailor.
            if (aboard == null && (Refs.ovrController == null ||
                (candidate.position - Refs.ovrController.transform.position).sqrMagnitude > 250f * 250f))
                return;
            ushort index = BoatLocator.IndexOf(candidate);
            if (index == BoatLocator.NoBoat)
            {
                SaveableObject root = candidate.GetComponentInParent<SaveableObject>();
                if (root == null || root.sceneIndex <= 0 || root.sceneIndex >= BoatLocator.NoBoat) return;
                index = (ushort)root.sceneIndex;
            }
            if (!ded.TryGetBoatOwner(index, out BoatCrewOwnerDto owner) || owner.VesselId == Guid.Empty) return;
            _incidentBoat = owner.BoatIndex;
            _incidentVessel = owner.VesselId;
        }

        private static ushort ResolveCandidateRecoveryBoatIndex(DedicatedClientSession ded)
        {
            var roster = ded.LatestCrewRoster;
            if (_incidentBoat == 0 || roster == null ||
                !ded.TryGetBoatOwner(_incidentBoat, out BoatCrewOwnerDto owner) ||
                owner.VesselId != _incidentVessel || owner.BoatIndex != _incidentBoat ||
                !ded.CanInteractWithBoat(_incidentBoat) ||
                (roster.CrewMode != 1 && (owner.OwnerCrewId == Guid.Empty || owner.OwnerCrewId != roster.CrewId)))
                return 0;
            return _incidentBoat;
        }

        /// <summary>Host, after its boat was put somewhere else in one move (the game's recovery,
        /// the Debug teleport): the origin a client ends on, every change-only stream again, and
        /// the 1.5 s hold of the world.</summary>
        internal static void SettleMovedBoat()
        {
            OriginCatchUp.AlignToLoadedOffset();
            CoopBehaviour.Instance.ResendBoatState();
            OriginCatchUp.SettleHost();
        }

        private static void PreLogFee(DayLog __instance, ref int price)
        {
            int paid = price;
            PatchGuard.Run(() => {
                var wallet = WalletSync.Instance;
                if (_share < 0f || !Client || wallet == null || !wallet.Shared || DayLogs.instance == null) return;
                int currency = Array.IndexOf(DayLogs.instance.dayLogs, __instance);
                paid = -wallet.MoveFeeToOwn(currency, -paid, _share);
            }, Report);
            price = paid;
        }

        private static IEnumerator Nothing() { yield break; }
    }
}
