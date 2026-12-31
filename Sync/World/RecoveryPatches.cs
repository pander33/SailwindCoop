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
    /// WorldServer coordinates vessel recovery across bubbles. Only the recovered
    /// player pays the fee. Solo retains the game's own vessel recovery.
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
        private static bool _wasAboardAtStart;
        private static bool _boatWasSunkAtStart;
        private static bool _passingOutInPlace;
        private static bool _passOutChangedControl;
        private static bool _fadeOwnedByRecovery;
        private static Coroutine _passOutCoroutine;
        private static bool _dedicatedBoatResolved;
        private static bool _dedicatedRecoverySucceeded;
        private static bool _sentDedicatedRequest;
        private static float _dedicatedWaitDeadline;
        private static int _dedicatedStepsPastReset;
        private static string _nativeRescuePatchOwner;
        private static bool _patchedNativeRescueEntry, _patchedNativeRescueSteps, _patchedNativeRescueBoat;

        internal static bool PassingOutInPlace => _passingOutInPlace;

        // A foreign Harmony entry may bypass the receipt boundary. Do not claim compatibility
        // just because a method with the same name exists on the installed build.
        internal static bool NativeRescuePrefixReady => _patchedNativeRescueEntry && _patchedNativeRescueSteps &&
            _patchedNativeRescueBoat && OwnRecoveryHooksOnly("RecoverPlayer") && OwnRecoveryHooksOnly("DoRecoverPlayer") &&
            OwnRecoveryHooksOnly("RecoverBoat");

        private static bool OwnRecoveryHooksOnly(string method)
        {
            var original = AccessTools.Method(typeof(Recovery), method);
            var info = original == null ? null : Harmony.GetPatchInfo(original);
            if (info == null) return false;
            foreach (string owner in info.Owners)
                if (!string.Equals(owner, _nativeRescuePatchOwner, StringComparison.Ordinal)) return false;
            return true;
        }

        private static DedicatedClientSession NativeRecoverySession
        {
            get
            {
                var ded = CoopBehaviour.Instance?.Dedicated;
                return ded?.SupportsNativeRescueV2 == true ? ded : null;
            }
        }

        internal static bool CanApplyNativeRescue => GameState.playing && !GameState.currentlyLoading && CoordSpace.Ready &&
            Refs.ovrController != null && Refs.observerMirror != null && Refs.shiftingWorld != null;

        internal static void HoldNativeRescueControls()
        {
            GameState.recovering = true;
            _share = -1f;
            Refs.SetPlayerControl(false);
            MouseLook.ToggleMouseLook(false);
            var sleep = global::Sleep.instance;
            if (sleep != null && sleep.recoveryText != null)
                sleep.recoveryText.text = "Waiting for server recovery...";
        }

        internal static void ReleaseNativeRescueControls()
        {
            CleanupAbortedRecoveryState(restoreWorldState: true);
            var coop = CoopBehaviour.Instance;
            if (GameState.playing && !GameState.currentlyLoading && GameState.inBed == null &&
                (coop == null || !coop.WorldGameplayPaused && !coop.CoopMenuOpen &&
                    (coop.GameMenu == null || !coop.GameMenu.WorldMenuOpen)) &&
                !GameState.inCursorMenu)
                Refs.SetPlayerControl(true);
        }

        internal static bool TryProjectNativeRescue(NativeRescueWire.ResultBody result)
        {
            if (result == null || !CanApplyNativeRescue ||
                !NativeRecoveryCatalog.TryKnown(result.Port, out var surveyed) ||
                (result.Pos - surveyed.RealPos).sqrMagnitude > 0.1f * 0.1f ||
                Quaternion.Angle(result.Rot, surveyed.Rotation) > 0.5f)
                return false;
            RecoveryPort match = null;
            foreach (var port in UnityEngine.Object.FindObjectsOfType<RecoveryPort>())
            {
                if (port == null || !port.isActiveAndEnabled || port.parentPort == null || port.parentPort.portIndex != result.Port)
                    continue;
                if (match != null) return false; // Multiple live sites cannot be resolved by enumeration order.
                match = port;
            }
            if (match == null || (CoordSpace.LocalToReal(match.transform.position) - surveyed.RealPos).sqrMagnitude > 1f ||
                Quaternion.Angle(match.transform.rotation, surveyed.Rotation) > 1f)
                return false;

            Transform priorHull = LocalEmbark.Hull();
            if (priorHull != null)
            {
                ushort priorBoat = BoatLocator.IndexOf(priorHull);
                if (priorBoat != 0 && priorBoat != BoatLocator.NoBoat) ShipyardSync.ReleaseControls(priorBoat);
            }
            DynamicBoatCloneManager.ProjectNativeRescueShore(CoordSpace.RealToLocal(result.Pos), result.Rot);
            if ((CoordSpace.LocalToReal(Refs.ovrController.transform.position) - result.Pos).sqrMagnitude > 1f)
                return false;
            GameState.lastVisitedPort = match.parentPort;
            PlayerNeeds.food = PlayerNeeds.foodDebt = PlayerNeeds.water = PlayerNeeds.sleep =
                PlayerNeeds.sleepDebt = PlayerNeeds.vitamins = PlayerNeeds.protein = 100f;
            // Pure journal/audio only. Neither native recovery coroutine nor private fee
            // redirection runs after this authoritative operation.
            _share = -1f;
            try
            {
                var logs = DayLogs.instance;
                if (logs != null && logs.dayLogs != null)
                    for (int i = 0; i < result.Debits.Length && i < logs.dayLogs.Length; i++)
                        if (result.Debits[i] != 0 && logs.dayLogs[i] != null) logs.dayLogs[i].LogRecovery(-result.Debits[i]);
                UISoundPlayer.instance?.PlayGoldSound();
            }
            catch (Exception ex) { Plugin.Logger?.LogWarning("[Native rescue] Result journal: " + ex.Message); }
            return true;
        }

        public static void Apply(Harmony harmony)
        {
            int patched = 0;
            _nativeRescuePatchOwner = harmony.Id;
            PatchGuard.Run(() => { harmony.Patch(AccessTools.Method(typeof(Recovery), "RecoverPlayer"),
                prefix: new HarmonyMethod(typeof(RecoveryPatches), nameof(PreRecover))); _patchedNativeRescueEntry = true; patched++; }, Report);
            PatchGuard.Run(() => { harmony.Patch(AccessTools.Method(typeof(Recovery), "DoRecoverPlayer"),
                prefix: new HarmonyMethod(typeof(RecoveryPatches), nameof(PreRecoverSteps)),
                postfix: new HarmonyMethod(typeof(RecoveryPatches), nameof(PostRecoverSteps))); _patchedNativeRescueSteps = true; patched++; }, Report);
            PatchGuard.Run(() => { harmony.Patch(AccessTools.Method(typeof(Recovery), "RecoverBoat"),
                prefix: new HarmonyMethod(typeof(RecoveryPatches), nameof(PreRecoverBoat))); _patchedNativeRescueBoat = true; patched++; }, Report);
            PatchGuard.Run(() => { harmony.Patch(AccessTools.Method(typeof(DayLog), "LogRecovery"),
                prefix: new HarmonyMethod(typeof(RecoveryPatches), nameof(PreLogFee))); patched++; }, Report);
            PatchGuard.Run(() => { harmony.Patch(AccessTools.Method(typeof(Recovery), "GetCargoLossChance"),
                postfix: new HarmonyMethod(typeof(RecoveryPatches), nameof(PostCargoLossChance))); patched++; }, Report);
            _boatRecovered = AccessTools.Field(typeof(Recovery), "boatRecovered");
            _mFindLastVisitedPort = AccessTools.Method(typeof(Recovery), "FindLastVisitedPort", Type.EmptyTypes);
            if (_boatRecovered != null) patched++;
            else Plugin.Logger.LogWarning("[RecoveryPatches] Recovery.boatRecovered not found: a client's recovery runs the game's boat step on its own copy");
            PatchHealth.Report("Recovery", patched, 6, patched + "/6");
        }

        private static void Report(Exception error) => Plugin.Logger.LogWarning("[RecoveryPatches] " + error.Message);

        private static bool Client => SessionGateway.IsDedicatedPlaying;

        // The game destroys part of the goods of a sinking boat by chance. A shared world keeps all of
        // them: they stay in the boat's cache and return to its deck with everything else.
        private static void PostCargoLossChance(ref float __result)
        {
            try { __result = PassOutPolicy.SunkCargoLossChance(SessionGateway.IsDedicatedActive, __result); }
            catch (Exception error) { Report(error); }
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
            _dedicatedRecoverySucceeded = false;
            _sentDedicatedRequest = false;
            _dedicatedWaitDeadline = 0f;
            _dedicatedStepsPastReset = 0;
            _wasAboardAtStart = false;
            _boatWasSunkAtStart = false;
            if (_passOutCoroutine != null)
            {
                var coop = CoopBehaviour.Instance;
                if (coop != null)
                {
                    try { coop.StopCoroutine(_passOutCoroutine); } catch { }
                }
                _passOutCoroutine = null;
            }
            bool hadPassOut = _passingOutInPlace;
            bool restorePassOutControl = _passOutChangedControl;
            bool clearFade = _fadeOwnedByRecovery;
            _passingOutInPlace = false;
            _passOutChangedControl = false;
            _fadeOwnedByRecovery = false;
            if (hadPassOut || clearFade)
            {
                try
                {
                    var sleepInst = global::Sleep.instance;
                    if (sleepInst != null && sleepInst.recoveryText != null)
                        sleepInst.recoveryText.text = "";
                }
                catch { }
                if (clearFade)
                    ResetScreenFadeImmediate();
                if (restorePassOutControl && GameState.playing && !GameState.currentlyLoading && GameState.inBed == null)
                {
                    var coop = CoopBehaviour.Instance;
                    bool menuHolds = coop != null && (coop.WorldGameplayPaused || coop.CoopMenuOpen ||
                        (coop.GameMenu != null && coop.GameMenu.WorldMenuOpen) || GameState.inCursorMenu);
                    if (!menuHolds)
                    {
                        MouseLook.ToggleMouseLook(true);
                        Refs.SetPlayerControl(true);
                    }
                }
            }
            try { _boatRecovered?.SetValue(null, true); } catch { }
        }

        internal static void CleanupAbortedRecoveryState(bool restoreWorldState)
        {
            GameState.recovering = false;
            _fadeOwnedByRecovery = false;
            var sleepInst = global::Sleep.instance;
            if (sleepInst != null && sleepInst.recoveryText != null)
                sleepInst.recoveryText.text = "";
            if (restoreWorldState && GameState.playing && !GameState.currentlyLoading)
            {
                var coop = CoopBehaviour.Instance;
                if (coop != null)
                {
                    if (coop.Sleep != null) coop.Sleep.EndSoloSleepForRejoin();
                    if (!GameState.sleeping && coop.Sleep?.ClientAsleep != true)
                        ResetScreenFadeImmediate();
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
        private static bool PreRecover(RecoveryReason __0)
        {
            var native = NativeRecoverySession;
            if (native != null)
            {
                // Refuse the entire original entry, not just RecoverBoat: DoRecoverPlayer
                // moves the avatar, resets needs and charges a fee before/after that step.
                _incidentBoat = 0;
                _incidentVessel = Guid.Empty;
                PatchGuard.Run(() => CaptureIncidentVessel(__0), Report);
                ushort boat = ResolveCandidateRecoveryBoatIndex(native);
                try
                {
                    native.BeginNativeRescue(__0, boat == 0 ? Guid.Empty : _incidentVessel, boat,
                        boat == 0 ? 0u : BoatGenerationBook.Session.Get(boat));
                }
                catch (Exception ex) { Report(ex); }
                if (ForcedHandDropPolicy.ShouldDropOnPreRecover(SessionGateway.IsConnected(), hasNativeSession: true,
                    nativeRescueStarted: native.HoldsNativeRescueWallet))
                    PatchGuard.Run(DropHeldForRecovery, Report);
                // The native menu sets recovering before calling us. A refused start /
                // status-only rejoin must not strand that flag or its input capture.
                if (!native.HoldsNativeRescueWallet && GameState.recovering)
                    PatchGuard.Run(ReleaseNativeRescueControls, Report);
                return false;
            }
            if (Client && SafeTryStartInPlaceBoatPassOut(__0))
                return false;
            _share = -1f;
            // A recovery still under way would share the game's one boat flag with the new one.
            _generation++;
            _pendingDedicatedRequestId = 0u;
            _dedicatedBoatResolved = false;
            _dedicatedRecoverySucceeded = false;
            _sentDedicatedRequest = false;
            _dedicatedWaitDeadline = 0f;
            _dedicatedStepsPastReset = 0;
            _incidentBoat = 0;
            _incidentVessel = Guid.Empty;
            _wasAboardAtStart = false;
            _boatWasSunkAtStart = false;
            PatchGuard.Run(() => { if (Client) _share = Recovery.GetRecoveryPercentageCost() * 0.01f; }, Report);
            // Capture before vanilla recovery or our own disembark clears the occupied hull.
            if (SessionGateway.IsDedicatedActive)
                PatchGuard.Run(() => CaptureIncidentVessel(__0), Report);
            if (ForcedHandDropPolicy.ShouldDropOnPreRecover(SessionGateway.IsConnected(), hasNativeSession: false,
                nativeRescueStarted: false))
                PatchGuard.Run(DropHeldForRecovery, Report);
            return true;
        }

        private static bool SafeTryStartInPlaceBoatPassOut(RecoveryReason reason)
        {
            try { return TryStartInPlaceBoatPassOut(reason); }
            catch (Exception ex) { Report(ex); return false; }
        }

        private static bool TryStartInPlaceBoatPassOut(RecoveryReason reason)
        {
            if (_passingOutInPlace)
            {
                if (PassOutPolicy.IsNeedsPassOut(reason))
                    return true;
                // Explicit menu Recover Boat or WorldBorder supersedes an in-progress deck pass-out.
                StopInPlacePassOutCoroutine();
                return false;
            }
            var coop = CoopBehaviour.Instance;
            if (coop == null || !GameState.playing || GameState.currentlyLoading) return false;
            bool passOutToPort = coop.Dedicated?.LatestCrewRoster?.PassOutRecoverToPort ?? false;
            Transform aboardHull = LocalEmbark.Hull();
            bool sunk = aboardHull != null && IsVesselSunk(aboardHull);
            if (PassOutPolicy.Decide(reason, passOutToPort, aboardHull != null, sunk) != PassOutOutcome.WakeInPlaceOnBoat)
                return false;

            int myGen = _generation;
            _passOutCoroutine = coop.StartCoroutine(PassOutOnBoatRoutine(reason, myGen));
            return true;
        }

        private static void StopInPlacePassOutCoroutine()
        {
            if (_passOutCoroutine != null)
            {
                var coop = CoopBehaviour.Instance;
                if (coop != null)
                {
                    try { coop.StopCoroutine(_passOutCoroutine); } catch { }
                }
                _passOutCoroutine = null;
            }
            _passingOutInPlace = false;
            _passOutChangedControl = false;
        }

        private static IEnumerator PassOutOnBoatRoutine(RecoveryReason reason, int myGen)
        {
            _passingOutInPlace = true;
            // Do NOT set GameState.recovering: BoatHorizon would freeze the hull kinematic for everyone aboard.
            bool changedControl = false;
            bool fadedBackIn = false;
            int feePct = 2;
            try
            {
                try { feePct = PassOutPolicy.ComputeOnBoatPassOutFeePercent(Recovery.GetRecoveryPercentageCost()); }
                catch { feePct = 2; }

                PatchGuard.Run(ReleasePassOutControlsOnly, Report);
                if (GameState.inBed != null)
                {
                    try { global::Sleep.instance?.LeaveBed(); } catch { }
                }
                CoopBehaviour.Instance?.Sleep?.CancelForPassOut();
                try { PlayerNeedsUI.instance?.CloseNeedsUI(); } catch { }
                MouseLook.ToggleMouseLook(false);
                Refs.SetPlayerControl(false);
                changedControl = true;
                _passOutChangedControl = true;
                _fadeOwnedByRecovery = true;

                // Fade to black over 1.5s while the boat keeps sailing cleanly underneath.
                yield return FadeScreenRealtime(1f, 1.5f);
                if (myGen != _generation || !GameState.playing || GameState.currentlyLoading) yield break;

                var sleepInst = global::Sleep.instance;
                if (sleepInst != null && sleepInst.recoveryText != null)
                    sleepInst.recoveryText.text = FormatPassOutBanner(reason, onBoat: true);

                yield return new WaitForSecondsRealtime(2.5f);
                if (myGen != _generation || !GameState.playing || GameState.currentlyLoading) yield break;

                PassOutPolicy.ApplyWakeSurvivalFloor(
                    ref PlayerNeeds.water,
                    ref PlayerNeeds.food,
                    ref PlayerNeeds.foodDebt,
                    ref PlayerNeeds.vitamins,
                    ref PlayerNeeds.protein,
                    ref PlayerNeeds.sleep,
                    ref PlayerNeeds.sleepDebt);

                bool chargedFee = false;
                PatchGuard.Run(() => chargedFee = ChargePersonalRecoveryFee(feePct * 0.01f), Report);

                if (sleepInst != null && sleepInst.recoveryText != null)
                    sleepInst.recoveryText.text = "";

                var coop = CoopBehaviour.Instance;
                if (coop != null)
                {
                    coop.Dedicated?.FlushCharacterState(force: true);
                    string toast = chargedFee
                        ? "You woke up on deck (-" + feePct + "% fee). Eat or drink soon."
                        : "You woke up on deck. Eat or drink soon.";
                    coop.ShowToast(toast, 5f);
                }

                yield return FadeScreenRealtime(0f, 1.5f);
                fadedBackIn = true;
            }
            finally
            {
                _passingOutInPlace = false;
                _passOutChangedControl = false;
                _passOutCoroutine = null;
                if (!fadedBackIn && _fadeOwnedByRecovery && !GameState.recovering &&
                    !GameState.sleeping && CoopBehaviour.Instance?.Sleep?.ClientAsleep != true)
                    ResetScreenFadeImmediate();
                _fadeOwnedByRecovery = false;
                try
                {
                    var sleepInst = global::Sleep.instance;
                    if (sleepInst != null && sleepInst.recoveryText != null)
                        sleepInst.recoveryText.text = "";
                }
                catch { }
                if (changedControl && GameState.playing && !GameState.currentlyLoading && GameState.inBed == null)
                {
                    var coop = CoopBehaviour.Instance;
                    bool menuHolds = coop != null && (coop.WorldGameplayPaused || coop.CoopMenuOpen ||
                        (coop.GameMenu != null && coop.GameMenu.WorldMenuOpen) || GameState.inCursorMenu);
                    if (!menuHolds)
                    {
                        MouseLook.ToggleMouseLook(true);
                        Refs.SetPlayerControl(true);
                    }
                }
            }
        }

        private static void ResetScreenFadeImmediate()
        {
            try
            {
                OVRScreenFade fade = Camera.main != null ? Camera.main.GetComponent<OVRScreenFade>() : null;
                if (fade != null) fade.SetFadeLevel(0f);
                Blackout.currentAlpha = 0f;
            }
            catch { }
        }

        private static IEnumerator FadeScreenRealtime(float targetAlpha, float durationSec)
        {
            OVRScreenFade fade = null;
            try { fade = Camera.main != null ? Camera.main.GetComponent<OVRScreenFade>() : null; } catch { }
            if (fade == null || durationSec <= 0f)
            {
                if (fade != null) fade.SetFadeLevel(targetAlpha);
                Blackout.currentAlpha = targetAlpha;
                yield break;
            }
            float start = fade.currentAlpha;
            for (float t = 0f; t < durationSec && fade != null; t += Time.unscaledDeltaTime)
            {
                float alpha = Mathf.Lerp(start, targetAlpha, t / durationSec);
                fade.SetFadeLevel(alpha);
                Blackout.currentAlpha = alpha;
                yield return null;
            }
            if (fade != null)
            {
                fade.SetFadeLevel(targetAlpha);
                Blackout.currentAlpha = targetAlpha;
            }
        }

        private static string FormatPassOutBanner(RecoveryReason reason, bool onBoat)
        {
            string suffix = onBoat ? "\n\nrecovering on board..." : "\n\nrecovering...";
            switch (reason)
            {
                case RecoveryReason.water: return "You passed out from thirst." + suffix;
                case RecoveryReason.food: return "You passed out from hunger." + suffix;
                case RecoveryReason.vitamins: return "You passed out from scurvy." + suffix;
                case RecoveryReason.protein: return "You passed out from malnutrition." + suffix;
                default: return "\n\n\nrecovering...";
            }
        }

        private static void ReleasePassOutControlsOnly()
        {
            Transform hull = LocalEmbark.Hull();
            if (hull != null)
            {
                ushort idx = BoatLocator.IndexOf(hull);
                if (idx != 0 && idx != BoatLocator.NoBoat) ShipyardSync.ReleaseControls(idx);
            }
            using (InteractionContext.Begin(InteractionSource.LocalInput))
            {
                foreach (var pointer in UnityEngine.Object.FindObjectsOfType<GoPointer>())
                {
                    if (pointer == null) continue;
                    foreach (string name in new[] { "clickedButton", "stickyClickedButton" })
                    {
                        var button = ItemComponents.Read<GoPointerButton>(pointer, name);
                        if (button == null) continue;
                        try { button.OnUnactivate(); button.OnUnactivate(pointer); button.Unclick(); button.UnStickyClick(); } catch { }
                        ItemComponents.Set(pointer, name, null);
                    }
                }
            }
        }

        private static bool ChargePersonalRecoveryFee(float share)
        {
            if (share <= 0f || PlayerGold.currency == null) return false;
            float savedShare = _share;
            _share = -1f; // Prevent PreLogFee from double-moving fees we already route to personal wallet.
            bool chargedAny = false;
            try
            {
                var wallet = WalletSync.Instance;
                var logs = DayLogs.instance;
                bool sharedDedicated = Client && wallet != null && wallet.Shared;
                for (int i = 0; i < PlayerGold.currency.Length; i++)
                {
                    int fee;
                    if (sharedDedicated)
                    {
                        fee = wallet.MoveFeeToOwn(i, 0, share);
                    }
                    else
                    {
                        int balance = Math.Max(0, PlayerGold.currency[i]);
                        fee = Mathf.RoundToInt(balance * share);
                        PlayerGold.currency[i] -= fee;
                    }
                    if (fee > 0)
                    {
                        chargedAny = true;
                        if (logs != null && logs.dayLogs != null && i < logs.dayLogs.Length && logs.dayLogs[i] != null)
                            logs.dayLogs[i].LogRecovery(-fee);
                    }
                }
                if (chargedAny)
                    UISoundPlayer.instance?.PlayGoldSound();
            }
            finally
            {
                _share = savedShare;
            }
            return chargedAny;
        }

        private static bool IsVesselSunk(Transform hullOrBody)
        {
            if (hullOrBody == null) return false;
            try
            {
                Transform body = BoatSync.ResolveSaveableBody(hullOrBody) ?? hullOrBody;
                BoatDamage dmg = body.GetComponent<BoatDamage>() ?? hullOrBody.GetComponentInChildren<BoatDamage>(true);
                return dmg != null && dmg.sunk;
            }
            catch { return false; }
        }


        internal static void NotifyDedicatedRecoveryResolved(uint requestId, bool succeeded = true)
        {
            if (requestId != 0u && requestId == _pendingDedicatedRequestId)
            {
                _pendingDedicatedRequestId = 0u;
                _dedicatedBoatResolved = true;
                _dedicatedRecoverySucceeded = succeeded;
                try { _boatRecovered?.SetValue(null, true); } catch { }
            }
        }

        private static bool PreRecoverSteps(RecoveryReason __0, ref IEnumerator __result)
        {
            if (NativeRecoverySession != null)
            {
                __result = Nothing();
                return false;
            }
            if (Client)
            {
                // Run dedicated/embedded port recovery directly so vanilla DoRecoverPlayer never
                // moves observerMirror 15km away before the boat relocates (which triggered
                // BoatLocalItems.CacheItemsOnOutOfRange) or silently skips cloned boats when
                // GameState.lastOwnedBoat is null.
                __result = RunDedicatedRecoveryRoutine(__0, _generation);
                return false;
            }
            return true;
        }

        private static IEnumerator RunDedicatedRecoveryRoutine(RecoveryReason reason, int mine)
        {
            bool fadedBackIn = false;
            try
            {
                GameState.recovering = true;
                try { _boatRecovered?.SetValue(null, false); } catch { }
                PatchGuard.Run(ReleasePassOutControlsOnly, Report);
                if (GameState.inBed != null)
                {
                    try { global::Sleep.instance?.LeaveBed(); } catch { }
                }
                CoopBehaviour.Instance?.Sleep?.CancelForPassOut();
                try { PlayerNeedsUI.instance?.CloseNeedsUI(); } catch { }
                MouseLook.ToggleMouseLook(false);
                Refs.SetPlayerControl(false);
                _fadeOwnedByRecovery = true;

                // Fade directly in unscaled realtime instead of Sleep.FallAsleep() so SleepSync
                // never hijacks recovery sleep or stalls behind Time.timeScale == 0 / night warp.
                yield return FadeScreenRealtime(1f, 1.5f);
                if (mine != _generation || !GameState.playing || GameState.currentlyLoading) yield break;

                var sleepInst = global::Sleep.instance;
                if (sleepInst != null && sleepInst.recoveryText != null)
                    sleepInst.recoveryText.text = FormatPassOutBanner(reason, onBoat: false);

                yield return new WaitForSecondsRealtime(0.2f);
                if (mine != _generation || !GameState.playing || GameState.currentlyLoading) yield break;

                RecoveryPort port = ResolveRecoveryPort();
                PatchGuard.Run(() => SendDedicatedRecoveryRequest(port), Report);

                // Wait for the server reply AND VesselRelocationRunner (origin shift + scene load + settle).
                while (mine == _generation && !_dedicatedBoatResolved && Time.realtimeSinceStartup < _dedicatedWaitDeadline)
                    yield return null;
                if (mine != _generation || !GameState.playing || GameState.currentlyLoading) yield break;

                float sceneUntil = Time.realtimeSinceStartup + 10f;
                while (GameState.loadingScenes > 0 && Time.realtimeSinceStartup < sceneUntil && mine == _generation)
                    yield return new WaitForEndOfFrame();
                if (mine != _generation || !GameState.playing || GameState.currentlyLoading) yield break;

                if (_dedicatedBoatResolved && _dedicatedRecoverySucceeded)
                {
                    PlayerNeeds.water = 100f;
                    PlayerNeeds.food = 100f;
                    PlayerNeeds.foodDebt = 100f;
                    PlayerNeeds.sleepDebt = 100f;
                    PlayerNeeds.sleep = 100f;
                    PlayerNeeds.vitamins = 100f;
                    PlayerNeeds.protein = 100f;

                    float feeShare = _share >= 0f ? _share : 0.05f;
                    PatchGuard.Run(() => ChargePersonalRecoveryFee(feeShare), Report);
                }

                if (sleepInst != null && sleepInst.recoveryText != null)
                    sleepInst.recoveryText.text = "";

                try { _boatRecovered?.SetValue(null, true); } catch { }
                var coop = CoopBehaviour.Instance;
                if (coop != null)
                {
                    coop.Dedicated?.FlushCharacterState(force: true);
                }

                yield return FadeScreenRealtime(0f, 1.5f);
                fadedBackIn = true;
            }
            finally
            {
                if (mine == _generation)
                {
                    try { _boatRecovered?.SetValue(null, true); } catch { }
                    GameState.recovering = false;
                    if (!fadedBackIn && _fadeOwnedByRecovery &&
                        !GameState.sleeping && CoopBehaviour.Instance?.Sleep?.ClientAsleep != true)
                        ResetScreenFadeImmediate();
                    _fadeOwnedByRecovery = false;
                    try
                    {
                        var sleepInst = global::Sleep.instance;
                        if (sleepInst != null && sleepInst.recoveryText != null)
                            sleepInst.recoveryText.text = "";
                    }
                    catch { }
                    if (GameState.playing && !GameState.currentlyLoading && GameState.inBed == null)
                    {
                        var coop = CoopBehaviour.Instance;
                        bool menuHolds = coop != null && (coop.WorldGameplayPaused || coop.CoopMenuOpen ||
                            (coop.GameMenu != null && coop.GameMenu.WorldMenuOpen) || GameState.inCursorMenu);
                        if (!menuHolds)
                        {
                            MouseLook.ToggleMouseLook(true);
                            Refs.SetPlayerControl(true);
                        }
                    }
                }
            }
        }

        private static void PostRecoverSteps(ref IEnumerator __result)
        {
            if (NativeRecoverySession != null) return;
            IEnumerator steps = __result;
            PatchGuard.Run(() => { if (steps != null) steps = Run(steps, _generation); }, Report);
            __result = steps;
        }

        private static bool PreRecoverBoat(RecoveryPort __0, ref IEnumerator __result)
        {
            if (NativeRecoverySession != null) { __result = Nothing(); return false; }
            if (!Client || _boatRecovered == null) return true;
            PatchGuard.Run(() =>
            {
                RecoveryPort port = __0 != null ? __0 : ResolveRecoveryPort();
                ForceDisembarkAndPlacePlayer(port);
                SendDedicatedRecoveryRequest(port);
            }, Report);
            __result = WaitDedicatedRecovery(_generation);
            return false;
        }

        private static IEnumerator Run(IEnumerator steps, int mine)
        {
            while (mine == _generation && steps.MoveNext())
            {
                if (SessionGateway.IsDedicatedActive)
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

        private static void DropHeldForRecovery()
            => ForcedHandDrop.DropAllLocalHeld(notifyNetwork: true);

        private static void ForceDisembarkAndPlacePlayer(RecoveryPort port)
        {
            DynamicBoatCloneManager.EvacuateAndDisembarkVessel(
                0,
                null,
                null,
                forceDisembarkAll: true,
                placeLocalPos: port != null ? (Vector3?)port.transform.position : null,
                placeRot: port != null ? (Quaternion?)port.transform.rotation : null,
                notifyNetwork: true);
        }

        /// <summary>Dedicated admin debug teleport: place the local player only after
        /// the server moves the vessel (or confirms the on-foot position).</summary>
        internal static void DebugPrepareTeleport(RecoveryPort port)
        {
            if (port == null) return;
            _generation++;
            _pendingDedicatedRequestId = 0u;
            _dedicatedBoatResolved = false;
            _dedicatedRecoverySucceeded = false;
            _sentDedicatedRequest = false;
            _dedicatedWaitDeadline = 0f;
            _dedicatedStepsPastReset = 0;
            _share = -1f;
            if (SessionGateway.IsConnected())
                PatchGuard.Run(DropHeldForRecovery, Report);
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
            _dedicatedRecoverySucceeded = false;
            _dedicatedWaitDeadline = Time.realtimeSinceStartup + 35f;

            Transform curAboard = LocalEmbark.Hull();
            bool stillAboard = _wasAboardAtStart && !_boatWasSunkAtStart &&
                curAboard != null && BoatLocator.IndexOf(curAboard) == boatIndex &&
                !IsVesselSunk(curAboard);
            byte mode = boatIndex == 0
                ? RecoverVesselRequestMsg.ModePlayerOnly
                : (stillAboard
                    ? RecoverVesselRequestMsg.ModePlayerAndVesselAboard
                    : RecoverVesselRequestMsg.ModePlayerAndVessel);

            ded.Send(new RecoverVesselRequestMsg
            {
                Mode = mode,
                BoatIndex = boatIndex,
                DestinationPortIndex = destPortIndex,
                ClientRequestId = reqId,
            }, DeliveryMethod.ReliableOrdered);
        }

        private static void CaptureIncidentVessel(RecoveryReason reason)
        {
            var ded = CoopBehaviour.Instance?.Dedicated;
            if (ded == null || !ded.IsActive) return;
            Transform aboard = LocalEmbark.Hull();
            if (aboard != null)
            {
                _wasAboardAtStart = true;
                _boatWasSunkAtStart = IsVesselSunk(aboard);
                TryBindIncidentVessel(ded, aboard);
                return;
            }

            // Needs pass-out off-boat (on land or swimming) recovers only the player, never dragging a boat.
            if (PassOutPolicy.IsNeedsPassOut(reason))
                return;

            // Explicit menu Recover Boat or WorldBorder: try lastOwnedBoat first, then closest owned crew boat
            // (cloned boats often do not populate vanilla GameState.lastOwnedBoat).
            if (GameState.lastOwnedBoat != null && TryBindIncidentVessel(ded, GameState.lastOwnedBoat))
            {
                _boatWasSunkAtStart = IsVesselSunk(GameState.lastOwnedBoat);
                return;
            }

            var roster = ded.LatestCrewRoster;
            if (roster?.BoatOwners == null) return;
            Vector3 playerPos = Refs.observerMirror != null ? Refs.observerMirror.transform.position
                : (Refs.ovrController != null ? Refs.ovrController.transform.position : Vector3.zero);
            float bestDistSq = float.MaxValue;
            BoatCrewOwnerDto bestOwner = null;
            Transform bestHull = null;
            for (int i = 0; i < roster.BoatOwners.Length; i++)
            {
                BoatCrewOwnerDto b = roster.BoatOwners[i];
                if (b == null || b.BoatIndex == 0 || b.VesselId == Guid.Empty) continue;
                // The same rule as CanInteractWithBoat, without searching the whole list again for every boat.
                if (roster.CrewMode != 1 && (b.OwnerCrewId == Guid.Empty || b.OwnerCrewId != roster.CrewId ||
                    (b.PrivateControls && !b.IsPersonalOwner))) continue;
                Transform hull = BoatLocator.FindByIndex(b.BoatIndex);
                float distSq = hull != null ? (hull.position - playerPos).sqrMagnitude : float.MaxValue * 0.5f;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    bestOwner = b;
                    bestHull = hull;
                }
            }
            if (bestOwner != null)
            {
                _incidentBoat = bestOwner.BoatIndex;
                _incidentVessel = bestOwner.VesselId;
                _boatWasSunkAtStart = bestHull != null && IsVesselSunk(bestHull);
            }
        }

        private static bool TryBindIncidentVessel(DedicatedClientSession ded, Transform candidate)
        {
            if (candidate == null) return false;
            ushort index = BoatLocator.IndexOf(candidate);
            if (index == BoatLocator.NoBoat)
            {
                SaveableObject root = candidate.GetComponentInParent<SaveableObject>();
                if (root == null || root.sceneIndex <= 0 || root.sceneIndex >= BoatLocator.NoBoat) return false;
                index = (ushort)root.sceneIndex;
            }
            if (!ded.TryGetBoatOwner(index, out BoatCrewOwnerDto owner) || owner.VesselId == Guid.Empty) return false;
            _incidentBoat = owner.BoatIndex;
            _incidentVessel = owner.VesselId;
            return true;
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
