using System;
using System.Collections;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Unified, physics-safe vessel &amp; player relocation runner shared by Recovery Boat,
    /// vanilla-dock Pass-Out, and F8 Debug Teleport.
    ///
    /// Follows vanilla <c>Recovery.RecoverBoat</c>'s staged recipe under <c>GameState.recovering</c>
    /// (kinematic hull + frozen deck items + instant FloatingOriginManager shift + scene load wait +
    /// post-settle <c>RigidbodySafetyMonitor.ResetSafeState</c>) so neither the boat nor its cargo
    /// breaks or snaps back on Sailwind 1.0.7.
    /// </summary>
    internal static class VesselRelocationRunner
    {
        private const float SceneWaitSec = 25f;
        private const float CargoWaitSec = 5f;

        private static int _generation;
        private static bool _active;
        private static ushort _activeBoatIndex;
        private static Coroutine _activeCoroutine;
        private static bool _tookRecoveringFlag;
        private static int _tookRecoveringGen;
        private static uint _pendingRecoveryRequestId;
        private static CharacterController _disabledCc;
        private static FieldInfo _fHorizonHeight;
        private static FieldInfo _fBoatPhysicsPaused;
        private static PropertyInfo _pBoatPhysicsPaused;
        private static bool _boatPhysicsPausedLookedUp;
        private static Type _tBoatPhysicsSwitcher;

        internal static bool IsRelocating => _active;

        internal static bool IsRelocatingBoat(ushort boatIndex) =>
            _active && (_activeBoatIndex == 0 || _activeBoatIndex == boatIndex);

        internal static void SupersedeBoat(ushort boatIndex)
        {
            if (boatIndex != 0 && boatIndex == _activeBoatIndex) Cancel();
        }

        internal static void Cancel()
        {
            _generation++;
            _activeBoatIndex = 0;
            if (_activeCoroutine != null)
            {
                var coop = CoopBehaviour.Instance;
                if (coop != null)
                {
                    try { coop.StopCoroutine(_activeCoroutine); } catch { }
                }
                _activeCoroutine = null;
            }
            _active = false;
            // Unity's StopCoroutine does not execute IEnumerator finally blocks, so restore
            // any held CharacterController, GameState.recovering flag, or recovery request here.
            if (_disabledCc != null)
            {
                try { _disabledCc.enabled = true; } catch { }
                _disabledCc = null;
            }
            if (_pendingRecoveryRequestId != 0u)
            {
                uint reqId = _pendingRecoveryRequestId;
                _pendingRecoveryRequestId = 0u;
                RecoveryPatches.NotifyDedicatedRecoveryResolved(reqId, succeeded: false);
            }
            if (_tookRecoveringFlag)
            {
                int takenGen = _tookRecoveringGen;
                _tookRecoveringFlag = false;
                if (takenGen == RecoveryPatches.Generation)
                    GameState.recovering = false;
            }
        }

        internal static float HorizonLift(Transform t)
        {
            try
            {
                var horizon = t != null ? t.GetComponentInParent<IslandHorizon>() : null;
                if (horizon == null) return 0f;
                if (_fHorizonHeight == null)
                    _fHorizonHeight = typeof(IslandHorizon).GetField("initialHeight", BindingFlags.NonPublic | BindingFlags.Instance);
                if (_fHorizonHeight == null) return 0f;
                return (float)_fHorizonHeight.GetValue(horizon) - horizon.transform.localPosition.y;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[VesselRelocation] island height: " + e.Message);
                return 0f;
            }
        }

        internal static RecoveryPort FindRecoveryPortByIndex(int portIndex)
        {
            if (portIndex < 0) return null;
            try
            {
                RecoveryPort inactiveMatch = null;
                foreach (var rp in Resources.FindObjectsOfTypeAll<RecoveryPort>())
                {
                    if (rp == null || !rp.gameObject.scene.IsValid() || rp.parentPort == null) continue;
                    if (rp.parentPort.portIndex != portIndex) continue;
                    if (rp.gameObject.activeInHierarchy) return rp;
                    if (inactiveMatch == null) inactiveMatch = rp;
                }
                return inactiveMatch;
            }
            catch { return null; }
        }

        internal static bool CanSimulateBoatForRelocation(CoopBehaviour coop, ushort boatIndex, uint targetGeneration)
        {
            if (!SessionGateway.IsConnected()) return true;
            if (!SessionGateway.SimulatesBoat(boatIndex)) return false;
            if (coop?.Authority?.IsScopedLeasePending(boatIndex) == true) return false;
            if (targetGeneration != 0u && coop?.Dedicated?.SupportsScopedAuthorityV1 == true)
            {
                if (coop.Authority == null ||
                    !coop.Authority.TryGetActiveScopedLease(boatIndex, out var lease) ||
                    lease.Generation < targetGeneration)
                    return false;
            }
            return true;
        }

        internal static void StartVesselRelocation(
            CoopBehaviour coop,
            ushort boatIndex,
            Vector3 targetRealPos,
            Quaternion targetRot,
            VesselRelocationPlan plan,
            bool usedPierBerth,
            short destinationPortIndex,
            bool anchorSet,
            float anchorLength,
            uint recoveryRequestId = 0u,
            RecoveryPort explicitRecoveryPort = null,
            Action<bool, string> onDone = null,
            uint targetGeneration = 0u)
        {
            if (!plan.RideWithVessel) return;
            if (coop == null)
            {
                if (recoveryRequestId != 0u) RecoveryPatches.NotifyDedicatedRecoveryResolved(recoveryRequestId, succeeded: false);
                onDone?.Invoke(false, "co-op runtime missing");
                return;
            }

            Cancel();
            int myGen = ++_generation;
            _active = true;
            _activeBoatIndex = boatIndex;
            _activeCoroutine = coop.StartCoroutine(RelocateVesselRoutine(
                coop, myGen, boatIndex, targetRealPos, targetRot,
                plan, usedPierBerth, destinationPortIndex,
                anchorSet, anchorLength,
                recoveryRequestId, explicitRecoveryPort, onDone, targetGeneration));
        }

        internal static void StartPlayerOnlyRelocation(
            CoopBehaviour coop,
            RecoveryPort recoveryPort,
            Port barePort,
            Vector3? fallbackRealPos,
            uint recoveryRequestId = 0u,
            short destinationPortIndex = -1,
            Action<bool, string> onDone = null)
        {
            if (coop == null)
            {
                if (recoveryRequestId != 0u) RecoveryPatches.NotifyDedicatedRecoveryResolved(recoveryRequestId, succeeded: false);
                onDone?.Invoke(false, "co-op runtime missing");
                return;
            }

            Cancel();
            int myGen = ++_generation;
            _active = true;
            _activeCoroutine = coop.StartCoroutine(RelocatePlayerOnlyRoutine(
                coop, myGen, recoveryPort, barePort, fallbackRealPos, recoveryRequestId, destinationPortIndex, onDone));
        }

        private static bool StillValid(int myGen, int recoveryGen)
            => myGen == _generation && recoveryGen == RecoveryPatches.Generation &&
               GameState.playing && !GameState.currentlyLoading && CoordSpace.Ready;

        private static IEnumerator RelocateVesselRoutine(
            CoopBehaviour coop,
            int myGen,
            ushort boatIndex,
            Vector3 targetRealPos,
            Quaternion targetRot,
            VesselRelocationPlan plan,
            bool usedPierBerth,
            short destinationPortIndex,
            bool anchorSet,
            float anchorLength,
            uint recoveryRequestId,
            RecoveryPort explicitRecoveryPort,
            Action<bool, string> onDone,
            uint targetGeneration)
        {
            bool tookRecoveringFlag = !GameState.recovering;
            int recoveryGen = RecoveryPatches.Generation;
            GameState.recovering = true;
            _tookRecoveringFlag = tookRecoveringFlag;
            _tookRecoveringGen = recoveryGen;
            _pendingRecoveryRequestId = recoveryRequestId;
            Transform body = null;
            Transform hull = null;
            bool completed = false;
            string statusMessage = "relocation cancelled";

            try
            {
                hull = BoatLocator.FindByIndex(boatIndex);
                Transform resolvedBody = hull != null ? BoatSync.ResolveSaveableBody(hull) : null;
                body = resolvedBody != null ? resolvedBody : hull;

                RecoveryPort rp = explicitRecoveryPort != null
                    ? explicitRecoveryPort
                    : FindRecoveryPortByIndex(destinationPortIndex);

                if (body == null)
                {
                    statusMessage = "vessel not loaded locally";
                    yield break;
                }

                // 1. Release controls, unmoor, reset anchor, and prepare kinematic freeze.
                ShipyardSync.ReleaseControls(boatIndex);
                ReleasePointerControls();
                DynamicBoatCloneManager.DropHeldItemsForVessel(body, null, forceAll: false, notifyNetwork: true);

                // Offline F8 moves have no lifecycle dispatch to release incoming tow lines.
                if (!SessionGateway.IsConnected())
                    MooringSync.ReleaseIncomingMoorings(boatIndex, body);
                coop.Mooring?.UnmoorAll(boatIndex, hull);
                BoatMooringRopes ropes = body.GetComponent<BoatMooringRopes>() ?? hull.GetComponentInChildren<BoatMooringRopes>(true);
                RopeControllerAnchor anchorCtrl = ropes != null ? ropes.GetAnchorController() : null;
                if (anchorCtrl == null) anchorCtrl = hull.GetComponentInChildren<RopeControllerAnchor>(true);
                if (ropes != null)
                {
                    using (InteractionContext.Begin(InteractionSource.RemoteApply))
                    {
                        try { ropes.UnmoorAllRopes(); } catch { }
                    }
                }
                if (anchorCtrl != null)
                {
                    using (InteractionContext.Begin(InteractionSource.RemoteApply))
                    {
                        try { anchorCtrl.ResetAnchor(); } catch { }
                    }
                }

                BoatDamage dmg = body.GetComponent<BoatDamage>() ?? hull.GetComponentInChildren<BoatDamage>(true);
                bool wasSunk = dmg != null && dmg.sunk;
                ApplyWater(coop, boatIndex, dmg, plan);

                // If the boat was previously sunk, do not leave player inside a sunken deck before restore.
                bool placeAshore = plan.PlaceAshore(wasSunk);

                Rigidbody rb = body.GetComponent<Rigidbody>();
                if (rb != null)
                {
                    if (!rb.isKinematic)
                    {
                        rb.velocity = Vector3.zero;
                        rb.angularVelocity = Vector3.zero;
                    }
                    rb.isKinematic = true;
                }
                if (rb == null || !VesselBodyHoldTable.Instance.IsHeld(rb))
                    ClearBoatPhysicsPaused(body, hull, enableSwitcher: false);
                KeepHorizonClose(body, hull);

                // Let BoatHorizon, ItemRigidbody (all deck items -> kinematic), and RigidbodySafetyMonitor observe kinematic state.
                yield return new WaitForFixedUpdate();
                yield return new WaitForFixedUpdate();
                yield return new WaitForEndOfFrame();
                yield return new WaitForEndOfFrame();
                if (!StillValid(myGen, recoveryGen) || body == null) yield break;

                // 2. Move the boat (and player if disembarking ashore) while kinematic under GameState.recovering.
                if (placeAshore)
                    PlacePlayerOnShore(rp, null, targetRealPos);

                Vector3 localPos = CoordSpace.RealToLocal(targetRealPos);
                if (SessionGateway.DrivesRemoteBoat(boatIndex))
                    coop.Boats?.SnapSlavedVesselImmediate(boatIndex, targetRealPos, targetRot);
                ApplyKinematicBodyPose(body, rb, hull, localPos, targetRot);
                KeepHorizonClose(body, hull);

                // Wait for FloatingOriginManager instant shift to catch up to the new coordinates.
                yield return new WaitForFixedUpdate();
                yield return new WaitForFixedUpdate();
                yield return new WaitForEndOfFrame();
                yield return new WaitForEndOfFrame();
                if (!StillValid(myGen, recoveryGen) || body == null) yield break;

                // 3. Vanilla sunk-boat item cache restore while boat is still kinematic.
                if (wasSunk && dmg != null)
                {
                    try
                    {
                        Quaternion sinkRot = dmg.GetSinkRotation();
                        if (!BoatPresentation.IsValidQuaternion(sinkRot.x, sinkRot.y, sinkRot.z, sinkRot.w))
                            sinkRot = targetRot;
                        ApplyKinematicBodyPose(body, rb, hull, CoordSpace.RealToLocal(targetRealPos), sinkRot);
                        PrepareCachedCargo(body, hull);
                    }
                    catch (Exception e) { Plugin.Logger?.LogWarning("[VesselRelocation] sunk item restore: " + e.Message); }

                    yield return new WaitForFixedUpdate();
                    yield return new WaitForFixedUpdate();
                    yield return new WaitForEndOfFrame();
                    yield return new WaitForEndOfFrame();
                    if (!StillValid(myGen, recoveryGen) || body == null) yield break;
                }

                // 4. Re-apply exact post-origin-shift pose + mooring/anchor.
                Vector3 postShiftLocal = CoordSpace.RealToLocal(targetRealPos);
                ApplyKinematicBodyPose(body, rb, hull, postShiftLocal, targetRot);
                KeepHorizonClose(body, hull);

                // Wait for island streaming scenes & BoatLocalItems unpacking before mooring/unfreezing.
                float sceneUntil = Time.realtimeSinceStartup + SceneWaitSec;
                while (GameState.loadingScenes > 0 && Time.realtimeSinceStartup < sceneUntil && StillValid(myGen, recoveryGen))
                {
                    KeepHorizonClose(body, hull);
                    yield return new WaitForEndOfFrame();
                }
                if (!StillValid(myGen, recoveryGen) || body == null) yield break;

                float cargoUntil = Time.realtimeSinceStartup + CargoWaitSec;
                while (hull != null && BoatSync.WaitingForCargo(hull) && Time.realtimeSinceStartup < cargoUntil && StillValid(myGen, recoveryGen))
                {
                    KeepHorizonClose(body, hull);
                    yield return new WaitForFixedUpdate();
                }
                if (!StillValid(myGen, recoveryGen) || body == null) yield break;

                // 5. Final exact snap after island horizon has risen, then moor or anchor.
                if (rp == null && destinationPortIndex >= 0)
                    rp = FindRecoveryPortByIndex(destinationPortIndex);
                Vector3 finalLocal = CoordSpace.RealToLocal(targetRealPos);
                if (SessionGateway.DrivesRemoteBoat(boatIndex))
                    coop.Boats?.SnapSlavedVesselImmediate(boatIndex, targetRealPos, targetRot);
                ApplyKinematicBodyPose(body, rb, hull, finalLocal, targetRot);
                KeepHorizonClose(body, hull);

                bool weSimulateForMooring = CanSimulateBoatForRelocation(coop, boatIndex, targetGeneration);
                if (weSimulateForMooring)
                {
                    AnchorSync.Instance?.InvalidateHull(boatIndex);
                    MooringSync.Instance?.InvalidateHull(boatIndex);
                }
                FinishMooring(coop, body, hull, boatIndex, targetRealPos, weSimulateForMooring && usedPierBerth,
                    ropes, anchorCtrl, anchorSet, anchorLength, rp, targetGeneration);

                if (placeAshore)
                    PlacePlayerOnShore(rp, null, targetRealPos);

                Physics.SyncTransforms();

                yield return new WaitForFixedUpdate();
                yield return new WaitForFixedUpdate();
                if (!StillValid(myGen, recoveryGen) || body == null) yield break;

                // 6. Align origin for bubble members, resend boat state, and hold settle window if needed.
                if (coop.Authority == null || !SessionGateway.IsConnected() || coop.Authority.SimulatesBoat(boatIndex))
                {
                    bool scopedMode = coop.Dedicated?.Bubbles?.ScopedAuthorityEnabled == true ||
                        coop.Dedicated?.SupportsScopedAuthorityV1 == true;
                    bool cancelledLegacyHandover = false;
                    if (!scopedMode && coop.Dedicated?.Handovers?.IsHandoverAwaitingSnapshot(boatIndex) == true)
                    {
                        coop.Dedicated.Handovers.CancelVessel(boatIndex);
                        coop.Boats?.DisengageSlave(boatIndex);
                        coop.Items?.ReleaseHandoverDeckItems(hull, null);
                        cancelledLegacyHandover = true;
                    }
                    if (!weSimulateForMooring)
                    {
                        AnchorSync.Instance?.InvalidateHull(boatIndex);
                        bool preserveMooring = (coop.Mooring?.HasPendingInitialOrHandoverMooring(boatIndex) == true) ||
                            HasAttachedLine(ropes);
                        if (!preserveMooring)
                            MooringSync.Instance?.InvalidateHull(boatIndex);
                        if (cancelledLegacyHandover && !preserveMooring && usedPierBerth &&
                            CanSimulateBoatForRelocation(coop, boatIndex, targetGeneration))
                        {
                            FinishMooring(coop, body, hull, boatIndex, targetRealPos, true,
                                ropes, anchorCtrl, anchorSet, anchorLength, rp, targetGeneration);
                        }
                    }
                    RecoveryPatches.SettleMovedBoat();
                    while (coop.Pause != null && coop.Pause.Settling && StillValid(myGen, recoveryGen))
                        yield return null;
                }

                completed = true;
                statusMessage = placeAshore ? "vessel relocated (ashore)" : "vessel relocated (aboard)";
                Plugin.Logger?.LogInfo("[VesselRelocation] boat #" + boatIndex + " done (" + statusMessage + ")");
            }
            finally
            {
                if (myGen == _generation)
                {
                    _active = false;
                    _activeCoroutine = null;
                    _tookRecoveringFlag = false;
                    _pendingRecoveryRequestId = 0u;
                }
                if (recoveryRequestId != 0u)
                    RecoveryPatches.NotifyDedicatedRecoveryResolved(recoveryRequestId, succeeded: completed);
                if (tookRecoveringFlag && recoveryGen == RecoveryPatches.Generation)
                    GameState.recovering = false;
            }

            // 7. After GameState.recovering clears, wait for BoatHorizon to unfreeze physics and reset RigidbodySafetyMonitor
            //    so Sailwind 1.0.7 never flags the relocation delta as a physics glitch and snaps the hull back.
            if (completed && body != null && myGen == _generation && GameState.playing && !GameState.currentlyLoading)
            {
                float hardCap = Time.realtimeSinceStartup + 18f;
                float unfreezeUntil = Time.realtimeSinceStartup + 5f;
                while (GameState.recovering && Time.realtimeSinceStartup < unfreezeUntil && myGen == _generation)
                {
                    if (GameState.loadingScenes > 0)
                        unfreezeUntil = Mathf.Min(hardCap, Time.realtimeSinceStartup + 5f);
                    yield return null;
                }

                KeepHorizonClose(body, hull);
                Rigidbody preRb = body.GetComponent<Rigidbody>();
                bool weSimulatePre = CanSimulateBoatForRelocation(coop, boatIndex, targetGeneration);
                bool heldByActiveRemoteOrStagingPre = preRb != null &&
                    (VesselBodyHoldTable.Instance.IsHeldBy(preRb, BodyHoldOwner.Staging) ||
                     VesselBodyHoldTable.Instance.IsHeldBy(preRb, BodyHoldOwner.Slaved) ||
                     VesselBodyHoldTable.Instance.IsHeldBy(preRb, BodyHoldOwner.HorizonRemote));
                if (weSimulatePre && !heldByActiveRemoteOrStagingPre && preRb != null && VesselBodyHoldTable.Instance.IsHeld(preRb))
                {
                    // Release any stale HorizonIdle hold BEFORE BoatHorizon.Update() runs on the next frame.
                    VesselBodyHoldTable.Instance.ReleaseForPromotion(preRb);
                    preRb.interpolation = RigidbodyInterpolation.Interpolate;
                }
                // Yield one Update frame first so BoatHorizon.Update() observes GameState.recovering == false
                // and releases isKinematic before we clear residual velocities and reset the safety monitor.
                yield return null;
                yield return new WaitForFixedUpdate();
                if (body != null && myGen == _generation && GameState.playing && !GameState.currentlyLoading)
                {
                    Rigidbody postRb = body.GetComponent<Rigidbody>();
                    bool weSimulate = CanSimulateBoatForRelocation(coop, boatIndex, targetGeneration);
                    bool heldByActiveRemoteOrStaging = postRb != null &&
                        (VesselBodyHoldTable.Instance.IsHeldBy(postRb, BodyHoldOwner.Staging) ||
                         VesselBodyHoldTable.Instance.IsHeldBy(postRb, BodyHoldOwner.Slaved) ||
                         VesselBodyHoldTable.Instance.IsHeldBy(postRb, BodyHoldOwner.HorizonRemote));
                    if (weSimulate && !heldByActiveRemoteOrStaging)
                    {
                        if (postRb != null && VesselBodyHoldTable.Instance.IsHeld(postRb))
                        {
                            VesselBodyHoldTable.Instance.ReleaseForPromotion(postRb);
                            postRb.interpolation = RigidbodyInterpolation.Interpolate;
                        }
                        ClearBoatPhysicsPaused(body, hull, enableSwitcher: true);
                        KeepHorizonClose(body, hull);
                        if (postRb != null && !postRb.isKinematic)
                        {
                            postRb.velocity = Vector3.zero;
                            postRb.angularVelocity = Vector3.zero;
                        }
                        BoatSync.ResetSafetyMonitor(body);
                        if (postRb != null && !postRb.isKinematic)
                            MooringSpringRebinder.RebindForBody(postRb);
                        Physics.SyncTransforms();
                        if (coop.Mooring?.HasPendingInitialOrHandoverMooring(boatIndex) != true)
                            coop.Dedicated?.Bubbles?.RequestImmediateCheckpoint();
                    }
                    coop.Dedicated?.FlushCharacterState(force: true);
                }
            }

            if (myGen == _generation) _activeBoatIndex = 0;
            onDone?.Invoke(completed, statusMessage);
        }

        // Native AnyRopeMoored also counts the old anchor, and assumes that
        // every slot is populated even before BoatMooringRopes.Start.
        private static bool HasAttachedLine(BoatMooringRopes ropes)
        {
            if (ropes == null || ropes.ropes == null) return false;
            foreach (var rope in ropes.ropes)
            {
                if (rope == null || !rope.IsMoored()) continue;
                var spring = MooringSync.GetMooredSpring(rope);
                if (spring != null && spring.connectedBody != null && spring.connectedBody == rope.GetBoatRigidbody())
                    return true;
            }
            return false;
        }

        internal static void FinishMooring(CoopBehaviour coop, Transform body, Transform hull, ushort boatIndex,
            Vector3 targetRealPos, bool usePier, BoatMooringRopes ropes, RopeControllerAnchor anchorCtrl,
            bool anchorSet, float anchorLength, RecoveryPort rp, uint targetGeneration = 0u)
        {
            bool connected = SessionGateway.IsConnected();
            bool liveSim = CanSimulateBoatForRelocation(coop, boatIndex, targetGeneration);
            bool stagedAnchor = connected && !liveSim;
            if (!usePier || !liveSim)
            {
                ApplyTargetAnchor(body, hull, boatIndex, anchorCtrl, anchorSet, anchorLength, staged: stagedAnchor);
                return;
            }

            bool identifiedServerBerth = connected && ModApi.ModApiRuntime.TryIdentifyServerBerth(targetRealPos, out _);
            bool moored = false;
            bool pendingRetry = false;
            if (connected && coop.Mooring != null && identifiedServerBerth && ropes != null)
            {
                try
                {
                    coop.Mooring.ApplyInitialStarterDockMooring(boatIndex, hull, targetRealPos);
                    moored = HasAttachedLine(ropes);
                    pendingRetry = !moored && coop.Mooring.HasPendingInitialOrHandoverMooring(boatIndex);
                }
                catch (Exception e) { Plugin.Logger?.LogWarning("[VesselRelocation] mooring to surveyed berth: " + e.Message); }
            }

            RelocationMooringOutcome outcome = VesselRelocationMooringPolicy.Resolve(
                usePier, hasRopes: ropes != null, connected, identifiedServerBerth, moored, pendingRetry);
            if (outcome == RelocationMooringOutcome.KeepAnchorStowed)
            {
                ApplyTargetAnchor(body, hull, boatIndex, anchorCtrl, anchorSet: false, anchorLength: 0f, staged: stagedAnchor);
                coop.Dedicated?.Bubbles?.MarkColdWakeupMooringHandled(boatIndex, fallbackAnchor: false);
                return;
            }

            if (outcome == RelocationMooringOutcome.TryRecoveryPortFallback &&
                rp != null && (rp.mooringFront != null || rp.mooringBack != null))
            {
                try
                {
                    var rb = BoatSync.FindBody(body);
                    // Recheck after the first attachment. With no free rope the
                    // native method reuses slot zero and leaves its old spring live.
                    if (BoatCloneMooringAnchorBinder.CanAttach(ropes, rp.mooringFront, rb))
                        ropes.MoorClosestRope(rp.mooringFront);
                    if (BoatCloneMooringAnchorBinder.CanAttach(ropes, rp.mooringBack, rb))
                        ropes.MoorClosestRope(rp.mooringBack);
                }
                catch (Exception e) { Plugin.Logger?.LogWarning("[VesselRelocation] mooring to RecoveryPort: " + e.Message); }
                moored = HasAttachedLine(ropes);
            }

            if (moored)
                ApplyTargetAnchor(body, hull, boatIndex, anchorCtrl, anchorSet: false, anchorLength: 0f, staged: stagedAnchor);
            else
                ApplyTargetAnchor(body, hull, boatIndex, anchorCtrl, anchorSet: true, anchorLength: 0.35f, staged: stagedAnchor);
            coop.Dedicated?.Bubbles?.ClearNeedsInitialDockMooring(boatIndex);
            coop.Dedicated?.Bubbles?.MarkColdWakeupMooringHandled(boatIndex, fallbackAnchor: !moored);
        }

        // BoatLocalItems.Update unpacks only on a kinematic body once the island is
        // loaded. BoatHorizon holds that hull until SafeToEnableBoatPhysics succeeds.
        internal static void PrepareCachedCargo(Transform body, Transform hull)
        {
            var items = body.GetComponent<BoatLocalItems>() ?? hull.GetComponentInChildren<BoatLocalItems>(true);
            if (items == null || !items.HasLocalItems()) return;
            var rb = body.GetComponent<Rigidbody>();
            if (rb != null) rb.isKinematic = true;
            items.SetItemsLoaded(false);
        }

        internal static void ApplyWater(CoopBehaviour coop, ushort boatIndex, BoatDamage damage, VesselRelocationPlan plan)
        {
            // A local debug move has no manifest and preserves water on an afloat hull.
            if (!plan.TryGetWater(damage != null && damage.sunk, out float water)) return;
            if (damage != null)
            {
                damage.waterLevel = water;
                BoatDamageSync.ResetFlooding(damage.transform, damage);
                damage.enabled = true;
            }
            coop.Damage?.ResetRemoteWaterLevel(boatIndex, water);
        }

        private static IEnumerator RelocatePlayerOnlyRoutine(
            CoopBehaviour coop,
            int myGen,
            RecoveryPort rp,
            Port barePort,
            Vector3? fallbackRealPos,
            uint recoveryRequestId,
            short destinationPortIndex,
            Action<bool, string> onDone)
        {
            bool tookRecoveringFlag = !GameState.recovering;
            int recoveryGen = RecoveryPatches.Generation;
            GameState.recovering = true;
            _tookRecoveringFlag = tookRecoveringFlag;
            _tookRecoveringGen = recoveryGen;
            _pendingRecoveryRequestId = recoveryRequestId;
            bool completed = false;
            string statusMessage = "teleport cancelled";

            try
            {
                if (SessionGateway.IsConnected())
                    ForcedHandDrop.DropAllLocalHeld(notifyNetwork: true);
                ReleasePointerControls();

                PlacePlayerOnShore(rp, barePort, fallbackRealPos);

                // Wait for instant FloatingOriginManager shift.
                yield return new WaitForFixedUpdate();
                yield return new WaitForFixedUpdate();
                yield return new WaitForEndOfFrame();
                yield return new WaitForEndOfFrame();
                if (!StillValid(myGen, recoveryGen)) yield break;

                // Wait for island streaming scenes so the pier collider exists before releasing CharacterController.
                float sceneUntil = Time.realtimeSinceStartup + SceneWaitSec;
                CharacterController cc = Refs.charController;
                bool disabledCc = false;
                if (cc != null && cc.enabled)
                {
                    cc.enabled = false;
                    disabledCc = true;
                    _disabledCc = cc;
                }
                try
                {
                    while (GameState.loadingScenes > 0 && Time.realtimeSinceStartup < sceneUntil && StillValid(myGen, recoveryGen))
                        yield return new WaitForEndOfFrame();
                    if (!StillValid(myGen, recoveryGen)) yield break;

                    if (rp == null && destinationPortIndex >= 0)
                        rp = FindRecoveryPortByIndex(destinationPortIndex);

                    // Re-snap player height now that IslandHorizon has risen and pier colliders are active.
                    PlacePlayerOnShore(rp, barePort, fallbackRealPos);
                }
                finally
                {
                    if (disabledCc && cc != null) cc.enabled = true;
                    if (_disabledCc == cc) _disabledCc = null;
                }

                Physics.SyncTransforms();
                OriginCatchUp.AlignToLoadedOffset();
                completed = true;
                statusMessage = "player relocated (on foot)";
                Plugin.Logger?.LogInfo("[VesselRelocation] player-only relocation done");
            }
            finally
            {
                if (myGen == _generation)
                {
                    _active = false;
                    _activeCoroutine = null;
                    _tookRecoveringFlag = false;
                    _pendingRecoveryRequestId = 0u;
                }
                if (recoveryRequestId != 0u)
                    RecoveryPatches.NotifyDedicatedRecoveryResolved(recoveryRequestId, succeeded: completed);
                if (tookRecoveringFlag && recoveryGen == RecoveryPatches.Generation)
                    GameState.recovering = false;
            }

            if (completed && myGen == _generation && GameState.playing && !GameState.currentlyLoading)
                coop.Dedicated?.FlushCharacterState(force: true);

            onDone?.Invoke(completed, statusMessage);
        }

        private static void PlacePlayerOnShore(RecoveryPort rp, Port barePort, Vector3? fallbackRealPos)
        {
            Vector3 targetPos;
            Quaternion? targetRot = null;
            if (rp != null)
            {
                targetPos = rp.transform.position + Vector3.up * (HorizonLift(rp.transform) + 0.5f);
                targetRot = rp.transform.rotation;
            }
            else if (barePort != null)
            {
                targetPos = barePort.transform.position + Vector3.up * (HorizonLift(barePort.transform) + 1f);
            }
            else if (fallbackRealPos.HasValue && CoordSpace.Ready)
            {
                targetPos = CoordSpace.RealToLocal(fallbackRealPos.Value) + Vector3.up * 1f;
            }
            else
            {
                return;
            }

            DynamicBoatCloneManager.EvacuateAndDisembarkVessel(
                0,
                null,
                null,
                forceDisembarkAll: true,
                placeLocalPos: targetPos,
                placeRot: targetRot,
                notifyNetwork: true);
        }

        private static void ApplyKinematicBodyPose(Transform body, Rigidbody rb, Transform hull, Vector3 localPos, Quaternion rot)
        {
            if (body == null) return;
            if (rb != null)
            {
                rb.position = localPos;
                rb.rotation = rot;
                if (!rb.isKinematic)
                {
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                }
            }
            body.SetPositionAndRotation(localPos, rot);
            if (hull != null)
                BoatSync.SnapDetachedAnchorIfStretched(hull, body);
            BoatSync.ResetSafetyMonitor(body);
            Physics.SyncTransforms();
        }

        private static void ApplyTargetAnchor(Transform body, Transform hull, ushort boatIndex, RopeControllerAnchor anchorCtrl, bool anchorSet, float anchorLength, bool staged = false)
        {
            SaveableObject so = body.GetComponent<SaveableObject>();
            if (so == null && SaveLoadManager.instance != null)
                so = SaveLoadManager.instance.GetObject(boatIndex);
            Anchor anc = anchorCtrl != null && anchorCtrl.joint != null ? anchorCtrl.joint.GetComponent<Anchor>() : null;
            if (anc == null && so != null && so.anchor != null)
                anc = so.anchor.GetComponent<Anchor>();
            if (anc == null)
                anc = body.GetComponentInChildren<Anchor>(true);
            AnchorSync.ApplyAuthoritativeAnchorState(body, anc, anchorCtrl, anchorSet, Mathf.Clamp01(anchorLength), staged: staged);
        }

        private static void KeepHorizonClose(Transform body, Transform hull)
        {
            try
            {
                BoatHorizon horizon = (hull != null ? hull.GetComponentInChildren<BoatHorizon>(true) : null)
                    ?? (body != null ? body.GetComponentInChildren<BoatHorizon>(true) : null);
                if (horizon != null)
                {
                    horizon.closeToPlayer = true;
                    NpcBoatPatches.ClearCooldown(horizon);
                }
            }
            catch { }
        }

        private static void ClearBoatPhysicsPaused(Transform body, Transform hull, bool enableSwitcher)
        {
            try
            {
                if (_tBoatPhysicsSwitcher == null)
                    _tBoatPhysicsSwitcher = Type.GetType("BoatPhysicsSwitcher, Assembly-CSharp");
                if (_tBoatPhysicsSwitcher == null) return;
                Component sw = (body != null ? body.GetComponent(_tBoatPhysicsSwitcher) : null)
                    ?? (hull != null ? hull.GetComponentInChildren(_tBoatPhysicsSwitcher, true) : null);
                if (sw == null) return;
                if (!_boatPhysicsPausedLookedUp)
                {
                    _boatPhysicsPausedLookedUp = true;
                    const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    foreach (string name in new[] { "physicsPaused", "paused", "isPaused", "PhysicsPaused" })
                    {
                        var f = _tBoatPhysicsSwitcher.GetField(name, flags);
                        if (f != null && f.FieldType == typeof(bool)) { _fBoatPhysicsPaused = f; break; }
                        var p = _tBoatPhysicsSwitcher.GetProperty(name, flags);
                        if (p != null && p.PropertyType == typeof(bool) && p.CanWrite) { _pBoatPhysicsPaused = p; break; }
                    }
                }
                if (_fBoatPhysicsPaused != null) _fBoatPhysicsPaused.SetValue(sw, false);
                else if (_pBoatPhysicsPaused != null) _pBoatPhysicsPaused.SetValue(sw, false, null);
                if (enableSwitcher && sw is Behaviour beh && !beh.enabled)
                    beh.enabled = true;
            }
            catch { }
        }

        private static void ReleasePointerControls()
        {
            try
            {
                using (InteractionContext.Begin(InteractionSource.LocalInput))
                {
                    foreach (var pointer in UnityEngine.Object.FindObjectsOfType<GoPointer>())
                    {
                        if (pointer == null) continue;
                        foreach (string name in new[] { "clickedButton", "stickyClickedButton" })
                        {
                            var button = ItemComponents.Read<GoPointerButton>(pointer, name);
                            if (button == null) continue;
                            try
                            {
                                button.OnUnactivate();
                                button.OnUnactivate(pointer);
                                button.Unclick();
                                button.UnStickyClick();
                            }
                            catch { }
                            ItemComponents.Set(pointer, name, null);
                        }
                    }
                }
            }
            catch { }
        }
    }
}
