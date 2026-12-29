using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Guards vanilla <see cref="PlayerEmbarkerNew"/> against the failure modes that can strand
    /// a player in <c>_shifting world</c> while standing on a moving deck ("sliding off like on ice"):
    /// <list type="number">
    /// <item>Phantom <c>OnTriggerExit</c> fired when <c>FloatingOriginManager</c> shifts
    /// <c>_shifting world</c> by 512m or a boat snaps while <c>PlayerEmbarkerNewObserverCol</c>
    /// lags by one physics tick (at &lt;30 FPS vanilla immediately calls <c>PlayerDisembark()</c>).</item>
    /// <item>Stale <c>currentBoat</c>/<c>currentSmallCol</c> after brushing a passing boat's embark trigger
    /// (vanilla never handles <c>EmbarkColPlayer</c> exit and nulls <c>currentSmallCol</c> on exit).</item>
    /// <item>Spurious <c>PlayerDisembark()</c> when <c>observer embarker col</c> touches a non-land
    /// collider on deck (<c>Anchor</c>, <c>ItemRigidbody</c> on layer 2, <c>PickupableItem</c>/<c>ShipItem</c>
    /// on layers 18/20, <c>SailShadowCol</c> on layer 24, or boat/walkCol colliders missed by vanilla's
    /// parent-only checks).</item>
    /// <item>Missed <c>OnTriggerEnter</c> re-embark (<c>OnTriggerStay</c> gap) if the player was
    /// disembarked while already standing inside a boat's <c>EmbarkCol</c> over its <c>walkCol</c>.</item>
    /// </list>
    /// Preserves ship-to-ship stepping (keeps a neighboring boat as <c>currentBoat</c> while its
    /// embark trigger actively overlaps the observer) and normal disembark onto piers/land/water.
    /// </summary>
    internal static class PlayerEmbarkGuard
    {
        private const float BigTriggerContainMargin = 0.85f;
        private const float BigTriggerContainMarginSqr = BigTriggerContainMargin * BigTriggerContainMargin;
        private const float SmallTriggerStrictMargin = 0.15f;
        private const float SmallTriggerStrictMarginSqr = SmallTriggerStrictMargin * SmallTriggerStrictMargin;
        private const float PhantomInteriorToleranceSqr = 1e-4f;
        private const float BoatProximityMaxSqr = 120f * 120f;
        private const float OverlapScanIntervalSec = 0.25f;
        private const float SmallRepairIntervalSec = 0.25f;
        private const float RecoverCooldownSec = 0.25f;
        private const float DeckProbeRange = 2.6f;

        // Exclude Water (4), UI (5), WalkCols (8), Player (11), SmallItems (18),
        // ShipItemSubcollider (20), SailShadowCol (24), DisabledItemLayer (26).
        // Layer 2 (Ignore Raycast) is intentionally KEPT because vanilla DockPushCol moves pier/dock
        // colliders to layer 2 while unembarked, and ItemRigidbody cargo proxies live on layer 2.
        private const int DeckProbeMask = ~(
            (1 << EmbarkStabilityPolicy.WaterLayer) |
            (1 << 5) |
            (1 << EmbarkStabilityPolicy.WalkColsLayer) |
            (1 << EmbarkStabilityPolicy.PlayerLayer) |
            (1 << EmbarkStabilityPolicy.SmallItemsLayer) |
            (1 << EmbarkStabilityPolicy.ShipItemSubcolliderLayer) |
            (1 << EmbarkStabilityPolicy.SailShadowColLayer) |
            (1 << EmbarkStabilityPolicy.DisabledItemLayer));

        private static readonly AccessTools.FieldRef<PlayerEmbarkerNew, EmbarkBoat> RefCurrentBoat = InitFieldRef<PlayerEmbarkerNew, EmbarkBoat>("currentBoat");
        private static readonly AccessTools.FieldRef<PlayerEmbarkerNew, Collider> RefCurrentSmallCol = InitFieldRef<PlayerEmbarkerNew, Collider>("currentSmallCol");
        private static readonly AccessTools.FieldRef<PlayerEmbarkerNew, bool> RefEmbarked = InitFieldRef<PlayerEmbarkerNew, bool>("embarked");
        private static readonly AccessTools.FieldRef<PlayerEmbarkerNew, int> RefFrameDelay = InitFieldRef<PlayerEmbarkerNew, int>("frameDelay");
        private static readonly AccessTools.FieldRef<PlayerEmbarkerNew, CapsuleCollider> RefEmbCol = InitFieldRef<PlayerEmbarkerNew, CapsuleCollider>("col");
        private static readonly AccessTools.FieldRef<PlayerClimb, float> RefFallMomentum = InitFieldRef<PlayerClimb, float>("fallMomentum");

        private static readonly FieldInfo FieldCurrentBoat = AccessTools.Field(typeof(PlayerEmbarkerNew), "currentBoat");
        private static readonly FieldInfo FieldCurrentSmallCol = AccessTools.Field(typeof(PlayerEmbarkerNew), "currentSmallCol");
        private static readonly FieldInfo FieldEmbarked = AccessTools.Field(typeof(PlayerEmbarkerNew), "embarked");
        private static readonly FieldInfo FieldFrameDelay = AccessTools.Field(typeof(PlayerEmbarkerNew), "frameDelay");
        private static readonly FieldInfo FieldEmbCol = AccessTools.Field(typeof(PlayerEmbarkerNew), "col");
        private static readonly FieldInfo FieldFallMomentum = AccessTools.Field(typeof(PlayerClimb), "fallMomentum");

        private static readonly MethodInfo MethodTeleportToWalkCol = AccessTools.Method(typeof(PlayerEmbarkerNew), "TeleportToWalkCol", Type.EmptyTypes);
        private static readonly MethodInfo MethodTeleportToWorld = AccessTools.Method(typeof(PlayerEmbarkerNew), "TeleportToWorld", Type.EmptyTypes);
        private static readonly MethodInfo MethodPlayerEmbark = AccessTools.Method(typeof(PlayerEmbarkerNew), "PlayerEmbark", Type.EmptyTypes);

        private static readonly EmbarkMembershipTracker<Collider, Transform> Tracker =
            new EmbarkMembershipTracker<Collider, Transform>(
                isTriggerAlive: tr => tr != null,
                isBoatAlive: b => b != null);

        private static readonly Func<Collider, Transform, Vector3, bool> PruneAliveAndContainingBig =
            (tr, boat, obsPos) => IsTriggerAliveAndContaining(tr, boat, obsPos, strictSmall: false);
        private static readonly Func<Collider, Transform, bool> PruneAliveOnly =
            (tr, boat) => IsTriggerAlive(tr, boat);

        private static readonly Collider[] OverlapBuf = new Collider[64];
        private static readonly RaycastHit[] RayBuf = new RaycastHit[64];

        private static PlayerEmbarkerNew _trackedEmbarker;
        private static CoopLog.Repeat _patchErrors;
        private static float _nextSuppressLogAt;
        private static int _suppressLogSkipped;
        private static float _nextRecoverLogAt;
        private static int _recoverLogSkipped;

        private static float _nextOverlapScanAt;
        private static float _nextSmallRepairAt;
        private static float _nextRecoverAt;
        private static int _suppressHookDepth;

        private static AccessTools.FieldRef<TOwner, TField> InitFieldRef<TOwner, TField>(string name)
        {
            try { return AccessTools.FieldRefAccess<TOwner, TField>(name); }
            catch { return null; }
        }

        private static bool InCoop
        {
            get
            {
                var coop = CoopBehaviour.Instance;
                return coop != null && coop.PlayingCoop;
            }
        }

        private static bool CanUseEmbarkerReflection =>
            (RefCurrentBoat != null || FieldCurrentBoat != null) &&
            (RefCurrentSmallCol != null || FieldCurrentSmallCol != null) &&
            (RefEmbarked != null || FieldEmbarked != null) &&
            MethodTeleportToWalkCol != null && MethodPlayerEmbark != null;

        private static void Report(Exception error) =>
            Plugin.Logger?.ReportError("[EmbarkGuard]", error, ref _patchErrors);

        private static void EnsureEmbarkerInstance(PlayerEmbarkerNew emb)
        {
            if (emb == _trackedEmbarker) return;
            Reset();
            _trackedEmbarker = emb;
        }

        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            hooks.Install(typeof(PlayerEmbarkerNew), "ObserverTriggerEnter", new[] { typeof(Collider) }, m => harmony.Patch(m,
                prefix: Callback(nameof(PreObserverTriggerEnter))));
            hooks.Install(typeof(PlayerEmbarkerNew), "ObserverTriggerExit", new[] { typeof(Collider) }, m => harmony.Patch(m,
                prefix: Callback(nameof(PreObserverTriggerExit)),
                postfix: Callback(nameof(PostObserverTriggerExit))));
            hooks.Install(typeof(PlayerEmbarkerNew), "LateUpdate", Type.EmptyTypes, m => harmony.Patch(m,
                postfix: Callback(nameof(PostLateUpdate))));
            PatchHealth.Report("Player embark", hooks);
            Plugin.Logger?.LogInfo("[EmbarkGuard] " + hooks.Detail);
        }

        internal static void Reset()
        {
            _trackedEmbarker = null;
            Tracker.Clear();
            Array.Clear(OverlapBuf, 0, OverlapBuf.Length);
            Array.Clear(RayBuf, 0, RayBuf.Length);
            _nextOverlapScanAt = 0f;
            _nextSmallRepairAt = 0f;
            _nextRecoverAt = 0f;
            _nextSuppressLogAt = 0f;
            _suppressLogSkipped = 0;
            _nextRecoverLogAt = 0f;
            _recoverLogSkipped = 0;
            _suppressHookDepth = 0;
        }

        /// <summary>
        /// Synchronizes <c>currentSmallCol</c> and tracked trigger membership after a scripted
        /// <c>PlayerEmbark</c> (<see cref="BoatTeleport"/>, <see cref="PlayerSit"/>).
        /// Optional <paramref name="referenceWorldPos"/> lets callers (such as cross-frame sit)
        /// pass the target deck point before the player glides there.
        /// </summary>
        internal static void SyncAfterScriptedEmbark(
            PlayerEmbarkerNew emb,
            Transform hull,
            Transform walk,
            Vector3? referenceWorldPos = null)
        {
            if (!InCoop || emb == null || hull == null || walk == null || !CanUseEmbarkerReflection) return;
            try
            {
                EnsureEmbarkerInstance(emb);
                Vector3 probePos = referenceWorldPos.HasValue
                    ? referenceWorldPos.Value
                    : (emb.playerObserver != null ? emb.playerObserver.position : hull.position);

                FindContainingCollidersOnHull(
                    hull, probePos, strictSmall: false, exclude: null, out Collider bigCol, out Collider smallCol);

                Collider existingSmall = GetCurrentSmallCol(emb);
                if (smallCol != null)
                {
                    SetCurrentSmallCol(emb, smallCol);
                }
                else if (existingSmall != null && existingSmall.transform.parent == hull && IsTriggerAlive(existingSmall, hull))
                {
                    // Preserve an already-valid currentSmallCol on the target hull (e.g. set by PlayerSit.TrySwitchFrame).
                    smallCol = existingSmall;
                }
                else
                {
                    SetCurrentSmallCol(emb, null);
                }

                EmbarkBoat cur = GetCurrentBoat(emb);
                if (cur == null || cur.worldBoat != hull || cur.walkCol != walk)
                    SetCurrentBoat(emb, hull, walk, teleportIfUnembarked: false);
                else
                    emb.debugOutCurrentBoat = hull;

                Tracker.ReplaceWithSingle(bigCol, smallCol, hull);
                _nextRecoverAt = Time.unscaledTime + RecoverCooldownSec;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[EmbarkGuard] SyncAfterScriptedEmbark failed: " + e.Message);
            }
        }

        /// <summary>
        /// Clears stale trigger membership after a scripted <c>PlayerDisembark</c>.
        /// When <paramref name="clearCurrentBoat"/> is true, also clears <c>currentBoat</c>,
        /// <c>currentSmallCol</c>, and <c>debugOutCurrentBoat</c> (used when warping away from a boat).
        /// </summary>
        internal static void SyncAfterScriptedDisembark(PlayerEmbarkerNew emb, bool clearCurrentBoat = false)
        {
            if (!InCoop) return;
            try
            {
                if (emb != null) EnsureEmbarkerInstance(emb);
                Tracker.Clear();
                if (clearCurrentBoat && emb != null && CanUseEmbarkerReflection)
                    ClearCurrentBoatToWorld(emb);
                _nextRecoverAt = Time.unscaledTime + RecoverCooldownSec;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[EmbarkGuard] SyncAfterScriptedDisembark failed: " + e.Message);
            }
        }

        /// <summary>
        /// Scrubs references to a vessel being torn down/evacuated when the local player is NOT
        /// actually embarked on that vessel (e.g. a neighbor clone unloaded while sailing on another boat).
        /// </summary>
        internal static void OnVesselRemoved(PlayerEmbarkerNew emb, Transform body, Transform walkCol)
        {
            if (body == null && walkCol == null) return;
            try
            {
                if (emb != null) EnsureEmbarkerInstance(emb);
                Transform obs = emb != null ? emb.playerObserver : null;
                Vector3 obsPos = obs != null ? obs.position : Vector3.zero;
                bool hasObs = obs != null;

                Tracker.Prune((tr, boat) =>
                    IsTriggerAlive(tr, boat) &&
                    !IsUnderVessel(tr.transform, body, walkCol) &&
                    !IsUnderVessel(boat, body, walkCol) &&
                    (!hasObs || ColliderContainsPoint(tr, obsPos, strictSmall: false)));

                if (emb == null || !CanUseEmbarkerReflection) return;

                bool scrubbedSmall = false;
                Collider curSmall = GetCurrentSmallCol(emb);
                if (curSmall != null && IsUnderVessel(curSmall.transform, body, walkCol))
                {
                    scrubbedSmall = true;
                    Transform embarkedHull = LocalEmbark.Hull();
                    Transform preferredHull = (embarkedHull != null && !IsUnderVessel(embarkedHull, body, walkCol))
                        ? embarkedHull
                        : null;
                    if (Tracker.TryResolveSmall(preferredHull, out Collider fallbackSmall, out _))
                    {
                        SetCurrentSmallCol(emb, fallbackSmall);
                    }
                    else if (preferredHull != null && hasObs)
                    {
                        FindContainingCollidersOnHull(
                            preferredHull, obsPos, strictSmall: false, exclude: null, out _, out Collider found);
                        SetCurrentSmallCol(emb, found);
                    }
                    else
                    {
                        SetCurrentSmallCol(emb, null);
                    }
                }

                EmbarkBoat curBoat = GetCurrentBoat(emb);
                bool curBoatMatches = curBoat != null &&
                    ((curBoat.worldBoat != null && IsUnderVessel(curBoat.worldBoat, body, walkCol)) ||
                     (curBoat.walkCol != null && IsUnderVessel(curBoat.walkCol, body, walkCol)));
                bool debugMatches = emb.debugOutCurrentBoat != null && IsUnderVessel(emb.debugOutCurrentBoat, body, walkCol);

                if (curBoatMatches || debugMatches || scrubbedSmall)
                {
                    if (LocalEmbark.TryGetFrame(out Transform embarkedHull, out Transform embarkedWalk) &&
                        !IsUnderVessel(embarkedHull, body, walkCol) && !IsUnderVessel(embarkedWalk, body, walkCol))
                    {
                        if (curBoatMatches || debugMatches)
                            SetCurrentBoat(emb, embarkedHull, embarkedWalk, teleportIfUnembarked: false);
                    }
                    else if (curBoatMatches || debugMatches)
                    {
                        if (Tracker.TryResolveBoat(null, false, null, out Transform fbHull) &&
                            TryResolveWalkForBoat(fbHull, out Transform fbWalk))
                        {
                            SetCurrentBoat(emb, fbHull, fbWalk, teleportIfUnembarked: !IsEmbarked(emb));
                        }
                        else
                        {
                            ClearCurrentBoatToWorld(emb);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[EmbarkGuard] OnVesselRemoved failed: " + e.Message);
            }
        }

        private static HarmonyMethod Callback(string name) =>
            new HarmonyMethod(typeof(PlayerEmbarkGuard).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));

        private static bool PreObserverTriggerEnter(PlayerEmbarkerNew __instance, Collider other)
        {
            if(CoopBehaviour.Instance?.FreeBodyEmbarkLeased(__instance)==true)return false;
            try
            {
                if (_suppressHookDepth > 0 || !InCoop || __instance == null || other == null || !CanUseEmbarkerReflection)
                    return true;
                EnsureEmbarkerInstance(__instance);
                if (PlayerSit.Instance?.Sitting == true)
                    return true;

                bool isSmall = other.CompareTag("EmbarkCol");
                bool isBig = isSmall || other.CompareTag("EmbarkColPlayer");
                if (isBig)
                {
                    BoatEmbarkCollider bec = other.GetComponent<BoatEmbarkCollider>();
                    Transform hull = other.transform.parent;
                    if (bec == null || hull == null || bec.walkCollider == null ||
                        !bec.walkCollider.gameObject.activeInHierarchy || IsBoatSunk(bec))
                    {
                        // Never let vanilla NRE on a malformed trigger or switch currentBoat/currentSmallCol
                        // onto a sunk or deactivated boat.
                        return false;
                    }
                    Tracker.Enter(other, hull, isSmall);
                    return true;
                }

                if (!IsEmbarked(__instance))
                    return true;

                bool isAnchor = other.GetComponentInParent<Anchor>() != null;
                bool isPickupable = isAnchor || other.GetComponentInParent<PickupableItem>() != null;
                bool isItemRb = !isPickupable && other.GetComponentInParent<ItemRigidbody>() != null;
                bool isBoatOrWalkColTagged = other.CompareTag("Boat") || other.CompareTag("WalkColBoat");
                bool isUnderWalkColAncestor = HasWalkColAncestor(other.transform);

                if (EmbarkStabilityPolicy.ShouldSuppressSpuriousDisembark(
                        other.isTrigger,
                        other.gameObject.layer,
                        isAnchor,
                        isPickupable,
                        isItemRb,
                        isBoatOrWalkColTagged,
                        isUnderWalkColAncestor))
                {
                    if (Time.unscaledTime >= _nextSuppressLogAt)
                    {
                        int skipped = _suppressLogSkipped;
                        _suppressLogSkipped = 0;
                        _nextSuppressLogAt = Time.unscaledTime + 5f;
                        Plugin.Logger?.LogInfo("[EmbarkGuard] Suppressed spurious disembark on '" + other.name +
                            "' layer=" + other.gameObject.layer + " anchor=" + isAnchor +
                            " item=" + isPickupable + " itemRb=" + isItemRb +
                            " boatTag=" + isBoatOrWalkColTagged + " walkAnc=" + isUnderWalkColAncestor +
                            (skipped > 0 ? " (+" + skipped + " suppressed)" : ""));
                    }
                    else
                    {
                        _suppressLogSkipped++;
                    }
                    return false;
                }
            }
            catch (Exception e)
            {
                PatchGuard.Fail(Report, e);
            }
            return true;
        }

        private static bool PreObserverTriggerExit(PlayerEmbarkerNew __instance, Collider other, out Transform __state)
        {
            __state = null;
            if(CoopBehaviour.Instance?.FreeBodyEmbarkLeased(__instance)==true)return false;
            try
            {
                if (_suppressHookDepth > 0 || !InCoop || __instance == null || other == null || !CanUseEmbarkerReflection)
                    return true;
                EnsureEmbarkerInstance(__instance);

                bool isSmallTag = other.CompareTag("EmbarkCol");
                bool isEmbarkTag = isSmallTag || other.CompareTag("EmbarkColPlayer");
                Transform otherHull = isEmbarkTag ? other.transform.parent : null;
                Transform obs = __instance.playerObserver;

                // 1. Suppress phantom OnTriggerExit fired when FloatingOriginManager shifts _shifting world
                //    by 512m or a boat snaps while PlayerEmbarkerNewObserverCol still lags by a physics tick.
                //    On a real walk-out PhysX fires Exit only after full capsule separation (~0.3m outside),
                //    never while playerObserver.position is strictly interior to the trigger collider.
                if (isEmbarkTag && obs != null && otherHull != null &&
                    IsTriggerAlive(other, otherHull) &&
                    ColliderStrictlyContainsInterior(other, obs.position))
                {
                    Tracker.Enter(other, otherHull, isSmallTag);
                    return false;
                }

                // 2. While seated on a boat, PlayerSitPatches blocks ObserverTriggerEnter/OnTriggerEnter
                //    but does NOT block ObserverTriggerExit. Protect the seated player from losing
                //    currentSmallCol or suffering <30 FPS Low FPS disembark on own or foreign exits.
                bool sitting = PlayerSit.Instance?.Sitting == true;
                Transform embarkedHull = LocalEmbark.Hull();
                if (sitting)
                {
                    if (isEmbarkTag && embarkedHull != null && otherHull == embarkedHull)
                        return false;

                    Tracker.Exit(other, out Transform seatedExitedBoat, out _);
                    Transform seatedExitedHull = seatedExitedBoat != null ? seatedExitedBoat : otherHull;
                    Collider seatedCurSmall = GetCurrentSmallCol(__instance);
                    if (seatedCurSmall == other && embarkedHull != null && seatedExitedHull != embarkedHull)
                    {
                        if (Tracker.TryResolveSmall(embarkedHull, out Collider seatedFb, out _))
                            SetCurrentSmallCol(__instance, seatedFb);
                        else
                            SetCurrentSmallCol(__instance, null);
                    }
                    return true;
                }

                Transform exitedHull = null;
                if (Tracker.Exit(other, out Transform trackedBoat, out _))
                    exitedHull = trackedBoat;
                else if (isEmbarkTag)
                    exitedHull = otherHull;

                __state = exitedHull;
                if (exitedHull == null)
                    return true;

                if (obs != null)
                    Tracker.Prune(obs.position, PruneAliveAndContainingBig);
                else
                    Tracker.Prune(PruneAliveOnly);

                Collider curSmall = GetCurrentSmallCol(__instance);
                if (curSmall == other)
                {
                    if (Tracker.TryResolveSmall(embarkedHull, out Collider fallbackSmall, out _))
                    {
                        SetCurrentSmallCol(__instance, fallbackSmall);
                    }
                    else
                    {
                        Collider found = null;
                        if (embarkedHull != null && obs != null)
                        {
                            // Also handles multi-EmbarkCol ships (deck + cabin) when Enter on the remaining
                            // section was missed (e.g. spawn/teleport). Tight margin prevents re-matching edge exits.
                            FindContainingCollidersOnHull(
                                embarkedHull, obs.position, strictSmall: true, exclude: other, out _, out found);
                        }

                        if (found != null)
                        {
                            Tracker.Enter(found, embarkedHull, isSmall: true);
                            SetCurrentSmallCol(__instance, found);
                        }
                        else if (embarkedHull != null && exitedHull != embarkedHull)
                        {
                            // A foreign boat's EmbarkCol exited while we are embarked on embarkedHull:
                            // clear the stale foreign pointer BEFORE vanilla runs so vanilla cannot fire
                            // Low FPS disembark (<30 FPS) off embarkedHull when the neighbor sails away.
                            SetCurrentSmallCol(__instance, null);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                PatchGuard.Fail(Report, e);
            }
            return true;
        }

        private static void PostObserverTriggerExit(PlayerEmbarkerNew __instance, Collider other, Transform __state)
        {
            try
            {
                if (_suppressHookDepth > 0 || !InCoop || __instance == null || __state == null || !CanUseEmbarkerReflection)
                    return;
                if (PlayerSit.Instance?.Sitting == true)
                    return;

                EmbarkBoat cur = GetCurrentBoat(__instance);
                if (cur == null || cur.worldBoat != __state)
                    return;

                // If another trigger on the same boat still contains the observer (e.g. exited inner
                // EmbarkCol while still inside outer EmbarkColPlayer), keep targeting that boat.
                if (Tracker.ContainsBoat(__state))
                    return;

                bool embarked = IsEmbarked(__instance);
                LocalEmbark.TryGetFrame(out Transform embarkedHull, out Transform embarkedWalk);

                if (Tracker.TryResolveBoat(currentTarget: null, currentTargetStillActive: false, embarkedBoat: embarkedHull, out Transform fbHull))
                {
                    Transform fbWalk = (fbHull == embarkedHull && embarkedWalk != null)
                        ? embarkedWalk
                        : ResolveWalkForBoat(fbHull);
                    if (fbWalk != null)
                    {
                        SetCurrentBoat(__instance, fbHull, fbWalk, teleportIfUnembarked: !embarked);
                        return;
                    }
                }

                // Fallback when Enter for the remaining boat was missed (e.g. teleport/spawn).
                Transform obs = __instance.playerObserver;
                if (!embarked && obs != null &&
                    TryFindContainingBoat(obs.position, excludeBoat: __state,
                        out Transform ovHull, out Transform ovWalk, out Collider ovBig, out Collider ovSmall))
                {
                    if (ovBig != null) Tracker.Enter(ovBig, ovHull, isSmall: false);
                    if (ovSmall != null)
                    {
                        Tracker.Enter(ovSmall, ovHull, isSmall: true);
                        if (GetCurrentSmallCol(__instance) == null)
                            SetCurrentSmallCol(__instance, ovSmall);
                    }
                    SetCurrentBoat(__instance, ovHull, ovWalk, teleportIfUnembarked: true);
                    return;
                }

                // Left the last boat's outer embark zone while unembarked (e.g. walked ashore):
                // clear currentBoat so LateUpdate runs SyncToWorld instead of projecting against a far boat.
                if (!embarked)
                    ClearCurrentBoatToWorld(__instance);
            }
            catch (Exception e)
            {
                PatchGuard.Fail(Report, e);
            }
        }

        private static void PostLateUpdate(PlayerEmbarkerNew __instance)
        {
            if(CoopBehaviour.Instance?.FreeBodyEmbarkLeased(__instance)==true)return;
            try
            {
                if (_suppressHookDepth > 0 || !InCoop || __instance == null || !CanUseEmbarkerReflection)
                    return;
                EnsureEmbarkerInstance(__instance);
                if (!CanRunSteadyStateGuard(__instance))
                    return;

                Transform obs = __instance.playerObserver;
                if (obs == null) return;
                Vector3 obsPos = obs.position;

                bool embarked = IsEmbarked(__instance);
                EmbarkBoat cur = GetCurrentBoat(__instance);

                if (embarked)
                {
                    if (!LocalEmbark.TryGetFrame(out Transform embarkedHull, out Transform embarkedWalk))
                    {
                        // Repair vanilla desync where Shipyard.DischargeShip() clears GameState.currentBoat
                        // without calling PlayerDisembark() or clearing emb.embarked.
                        CharacterController ccCheck = Refs.charController;
                        if (GameState.currentBoat == null && ccCheck != null &&
                            __instance.shiftingWorld != null && ccCheck.transform.parent == __instance.shiftingWorld)
                        {
                            SetEmbarked(__instance, false);
                            embarked = false;
                        }
                        else
                        {
                            return;
                        }
                    }
                    else
                    {
                        // O(1) steady-state fast path when currentBoat already matches the embarked boat.
                        if (cur != null && cur.worldBoat == embarkedHull && cur.walkCol == embarkedWalk)
                        {
                            // Heal a lost, destroyed, disabled, or foreign-boat currentSmallCol.
                            // Bypass the 0.25s throttle when observerSwimming is true because vanilla's
                            // FixedUpdate disembarks after only 4 ticks (~0.08s) with currentSmallCol == null.
                            Collider curSmallFast = GetCurrentSmallCol(__instance);
                            bool smallNeedsHeal = curSmallFast == null ||
                                                  curSmallFast.transform.parent != embarkedHull ||
                                                  !IsTriggerAlive(curSmallFast, embarkedHull);
                            if (smallNeedsHeal && (PlayerSwimming.observerSwimming || Time.unscaledTime >= _nextSmallRepairAt))
                            {
                                _nextSmallRepairAt = Time.unscaledTime + SmallRepairIntervalSec;
                                FindContainingCollidersOnHull(
                                    embarkedHull, obsPos, strictSmall: true, exclude: null, out _, out Collider healed);
                                if (healed != null)
                                {
                                    Tracker.Enter(healed, embarkedHull, isSmall: true);
                                    SetCurrentSmallCol(__instance, healed);
                                }
                                else if (curSmallFast != null &&
                                         (curSmallFast.transform.parent != embarkedHull || !IsTriggerAlive(curSmallFast, embarkedHull)))
                                {
                                    SetCurrentSmallCol(__instance, null);
                                }
                            }
                            return;
                        }

                        // Preserve ship-to-ship stepping while the observer is genuinely inside neighbor B's trigger.
                        if (cur != null && cur.worldBoat != null && cur.walkCol != null &&
                            IsBoatStillContainingObserver(cur.worldBoat, obsPos))
                        {
                            return;
                        }

                        // Neighbor B is gone/sunk/far (including silent Destroy/SetActive(false) with no Exit).
                        if (cur != null && cur.worldBoat != null)
                            Tracker.RemoveBoat(cur.worldBoat);
                        SetCurrentBoat(__instance, embarkedHull, embarkedWalk, teleportIfUnembarked: false);

                        Collider curSmall = GetCurrentSmallCol(__instance);
                        if (curSmall == null || curSmall.transform.parent != embarkedHull ||
                            !IsTriggerAliveAndContaining(curSmall, embarkedHull, obsPos, strictSmall: false))
                        {
                            FindContainingCollidersOnHull(
                                embarkedHull, obsPos, strictSmall: true, exclude: null, out _, out Collider foundSmall);
                            if (foundSmall != null)
                            {
                                Tracker.Enter(foundSmall, embarkedHull, isSmall: true);
                                SetCurrentSmallCol(__instance, foundSmall);
                            }
                            else if (curSmall != null)
                            {
                                SetCurrentSmallCol(__instance, null);
                            }
                        }
                        return;
                    }
                }

                // Not embarked: guard against stale currentBoat and missed OnTriggerEnter (OnTriggerStay gap).
                if (GameState.currentBoat != null || GetFrameDelay(__instance) > 0 ||
                    PlayerSwimming.observerSwimming || PlayerSwimming.swimming)
                    return;

                Tracker.Prune(obsPos, PruneAliveAndContainingBig);

                Collider activeSmall = GetCurrentSmallCol(__instance);
                if (activeSmall != null && !IsTriggerAliveAndContaining(activeSmall, activeSmall.transform.parent, obsPos, strictSmall: false))
                {
                    activeSmall = null;
                    SetCurrentSmallCol(__instance, null);
                }

                // Cheap fast path while walking ashore far from any boat: avoid per-frame hull-child scans.
                if (cur == null && Tracker.BigCount == 0 && activeSmall == null && Time.unscaledTime < _nextOverlapScanAt)
                    return;

                bool curValid = cur != null && cur.worldBoat != null && cur.walkCol != null &&
                                IsBoatStillContainingObserver(cur.worldBoat, obsPos);

                if (!curValid)
                {
                    Transform repairHull = null;
                    Transform repairWalk = null;
                    Collider repairSmall = activeSmall;

                    if (activeSmall != null)
                    {
                        BoatEmbarkCollider bec = activeSmall.GetComponent<BoatEmbarkCollider>();
                        if (bec != null && bec.walkCollider != null && !IsBoatSunk(bec))
                        {
                            repairHull = activeSmall.transform.parent;
                            repairWalk = bec.walkCollider;
                            Tracker.Enter(activeSmall, repairHull, isSmall: true);
                        }
                    }

                    if (repairHull == null && Tracker.TryResolveBoat(null, false, null, out Transform trackedHull))
                    {
                        Transform trackedWalk = ResolveWalkForBoat(trackedHull);
                        if (trackedWalk != null)
                        {
                            repairHull = trackedHull;
                            repairWalk = trackedWalk;
                        }
                    }

                    if (repairHull == null && Time.unscaledTime >= _nextOverlapScanAt)
                    {
                        _nextOverlapScanAt = Time.unscaledTime + OverlapScanIntervalSec;
                        if (TryFindContainingBoat(obsPos, excludeBoat: null,
                                out Transform ovHull, out Transform ovWalk, out Collider ovBig, out Collider ovSmall))
                        {
                            repairHull = ovHull;
                            repairWalk = ovWalk;
                            if (ovBig != null) Tracker.Enter(ovBig, ovHull, isSmall: false);
                            if (ovSmall != null)
                            {
                                Tracker.Enter(ovSmall, ovHull, isSmall: true);
                                repairSmall = ovSmall;
                            }
                        }
                    }

                    if (repairHull != null && repairWalk != null)
                    {
                        if (repairSmall != null)
                            SetCurrentSmallCol(__instance, repairSmall);
                        SetCurrentBoat(__instance, repairHull, repairWalk, teleportIfUnembarked: true);
                        Physics.SyncTransforms();
                        cur = GetCurrentBoat(__instance);
                        curValid = cur != null && cur.worldBoat == repairHull;
                        activeSmall = repairSmall != null ? repairSmall : activeSmall;
                    }
                    else if (cur != null)
                    {
                        // Stale pointer to a distant/dead boat with no replacement boat containing the player.
                        ClearCurrentBoatToWorld(__instance);
                        return;
                    }
                }

                if (!curValid || cur == null || cur.worldBoat == null || cur.walkCol == null)
                    return;
                if (Time.unscaledTime < _nextRecoverAt)
                    return;

                CharacterController cc = Refs.charController;
                if (cc == null || !cc.enabled || cc.velocity.y > 0.5f)
                    return;
                if (Refs.ovrController != null && Refs.ovrController.jumping)
                    return;

                // Validate deck ownership FIRST (without mutating currentBoat/currentSmallCol on piers
                // or neighboring boats): identify the exact boat hull underfoot via CleanableObjectCollider,
                // embarked ShipItem/ItemRigidbody, or hull ancestry.
                ProbeDeckVsLand(__instance, obsPos, out Transform hitBoatHull, out bool hitLand);
                if (hitLand || hitBoatHull == null)
                    return;

                // Guard vanilla PlayerEmbark() which reads lastBoat.GetComponent<SaveableObject>().extraSetting.
                if (hitBoatHull.parent == null || hitBoatHull.parent.GetComponent<SaveableObject>() == null)
                    return;

                // Require the player to be strictly inside the underfoot boat's inner EmbarkCol.
                FindContainingCollidersOnHull(
                    hitBoatHull, obsPos, strictSmall: true, exclude: null, out Collider hitBig, out Collider strictSmall);
                if (strictSmall == null)
                    return;

                BoatEmbarkCollider strictBec = strictSmall.GetComponent<BoatEmbarkCollider>();
                if (strictBec == null || strictBec.walkCollider == null ||
                    !strictBec.walkCollider.gameObject.activeInHierarchy || IsBoatSunk(strictBec))
                    return;

                Transform targetWalk = strictBec.walkCollider;

                // Verify walkCol overlap in targetWalk space WITHOUT mutating emb.transform yet.
                if (!IsEmbarkerOverlappingWalkColAtPose(__instance, hitBoatHull, targetWalk))
                    return;

                // All guards passed: commit target boat, re-embark cleanly, and clear residual world-space
                // movement/fall inertia so it cannot push the player back off walkCol on the next frame.
                bool wasGrounded = cc.isGrounded;
                _nextRecoverAt = Time.unscaledTime + RecoverCooldownSec;
                _suppressHookDepth++;
                cc.enabled = false;
                try
                {
                    if (hitBig != null) Tracker.Enter(hitBig, hitBoatHull, isSmall: false);
                    Tracker.Enter(strictSmall, hitBoatHull, isSmall: true);
                    SetCurrentSmallCol(__instance, strictSmall);
                    SetCurrentBoatField(__instance, new EmbarkBoat(hitBoatHull, targetWalk));
                    __instance.debugOutCurrentBoat = hitBoatHull;
                    MethodTeleportToWalkCol.Invoke(__instance, null);
                    MethodPlayerEmbark.Invoke(__instance, null);
                }
                finally
                {
                    cc.enabled = true;
                    _suppressHookDepth--;
                }
                Physics.SyncTransforms();
                ResetResidualMovementInertia(cc.transform);

                if (Time.unscaledTime >= _nextRecoverLogAt)
                {
                    int skipped = _recoverLogSkipped;
                    _recoverLogSkipped = 0;
                    _nextRecoverLogAt = Time.unscaledTime + 2f;
                    Plugin.Logger?.LogInfo("[EmbarkGuard] Re-embarked stranded player on '" + hitBoatHull.name +
                        "' (grounded=" + wasGrounded + ")" +
                        (skipped > 0 ? " (+" + skipped + " repeats)" : ""));
                }
                else
                {
                    _recoverLogSkipped++;
                }
            }
            catch (Exception e)
            {
                PatchGuard.Fail(Report, e);
            }
        }

        private static bool CanRunSteadyStateGuard(PlayerEmbarkerNew emb)
        {
            if (!GameState.playing || GameState.currentlyLoading || GameState.justStarted || GameState.recovering) return false;
            if (CoordSpace.ShiftingThisFrame) return false;
            if (GameState.currentShipyard != null || GameState.inBed != null || GameState.sleeping) return false;
            if (GameState.justGotOutOfBed || GameState.justWokeUp) return false;
            if (SleepSync.Instance?.ClientAsleep == true) return false;
            if (RecoveryPatches.PassingOutInPlace || VesselRelocationRunner.IsRelocating) return false;
            if (PlayerSit.Instance?.Sitting == true) return false;
            var coop = CoopBehaviour.Instance;
            if (coop == null || coop.Teleport?.Busy == true) return false;
            if (coop.HostPause?.Frozen == true || coop.Pause?.Active == true) return false;
            if (coop.Knockdown?.Down == true) return false;
            return emb.playerObserver != null && emb.playerController != null;
        }

        private static void ResetResidualMovementInertia(Transform ctrl)
        {
            try { Refs.ovrController?.Stop(); } catch { }
            if (ctrl == null) return;
            try
            {
                PlayerClimb climb = ctrl.GetComponent<PlayerClimb>();
                if (climb != null)
                {
                    if (RefFallMomentum != null) RefFallMomentum(climb) = 0f;
                    else FieldFallMomentum?.SetValue(climb, 0f);
                }
            }
            catch { }
        }

        private static EmbarkBoat GetCurrentBoat(PlayerEmbarkerNew emb) =>
            RefCurrentBoat != null ? RefCurrentBoat(emb) : (FieldCurrentBoat?.GetValue(emb) as EmbarkBoat);

        private static void SetCurrentBoatField(PlayerEmbarkerNew emb, EmbarkBoat value)
        {
            if (RefCurrentBoat != null) RefCurrentBoat(emb) = value;
            else FieldCurrentBoat?.SetValue(emb, value);
        }

        private static Collider GetCurrentSmallCol(PlayerEmbarkerNew emb) =>
            RefCurrentSmallCol != null ? RefCurrentSmallCol(emb) : (FieldCurrentSmallCol?.GetValue(emb) as Collider);

        private static void SetCurrentSmallCol(PlayerEmbarkerNew emb, Collider value)
        {
            if (RefCurrentSmallCol != null) RefCurrentSmallCol(emb) = value;
            else FieldCurrentSmallCol?.SetValue(emb, value);
        }

        private static bool IsEmbarked(PlayerEmbarkerNew emb) =>
            RefEmbarked != null ? RefEmbarked(emb) : (FieldEmbarked != null && FieldEmbarked.GetValue(emb) is bool b && b);

        private static void SetEmbarked(PlayerEmbarkerNew emb, bool value)
        {
            if (RefEmbarked != null) RefEmbarked(emb) = value;
            else FieldEmbarked?.SetValue(emb, value);
        }

        private static int GetFrameDelay(PlayerEmbarkerNew emb) =>
            RefFrameDelay != null ? RefFrameDelay(emb) : (FieldFrameDelay != null && FieldFrameDelay.GetValue(emb) is int d ? d : 0);

        private static CapsuleCollider GetEmbarkerCollider(PlayerEmbarkerNew emb) =>
            RefEmbCol != null ? RefEmbCol(emb) : (FieldEmbCol?.GetValue(emb) as CapsuleCollider);

        private static void SetCurrentBoat(PlayerEmbarkerNew emb, Transform hull, Transform walk, bool teleportIfUnembarked)
        {
            SetCurrentBoatField(emb, new EmbarkBoat(hull, walk));
            emb.debugOutCurrentBoat = hull;
            if (teleportIfUnembarked)
            {
                _suppressHookDepth++;
                try { MethodTeleportToWalkCol.Invoke(emb, null); }
                finally { _suppressHookDepth--; }
            }
        }

        private static void ClearCurrentBoatToWorld(PlayerEmbarkerNew emb)
        {
            SetCurrentBoatField(emb, null);
            SetCurrentSmallCol(emb, null);
            emb.debugOutCurrentBoat = null;
            if (MethodTeleportToWorld != null && emb.playerObserver != null)
            {
                _suppressHookDepth++;
                try { MethodTeleportToWorld.Invoke(emb, null); }
                finally { _suppressHookDepth--; }
            }
        }

        private static bool IsBoatSunk(BoatEmbarkCollider bec)
        {
            if (bec == null) return true;
            BoatDamage damage = bec.GetComponentInParent<BoatDamage>();
            return damage != null && damage.sunk;
        }

        private static bool IsTriggerAlive(Collider col, Transform boat)
        {
            if (col == null || boat == null) return false;
            if (!col.enabled || !col.gameObject.activeInHierarchy || !boat.gameObject.activeInHierarchy) return false;
            BoatEmbarkCollider bec = col.GetComponent<BoatEmbarkCollider>();
            return bec != null && bec.walkCollider != null && bec.walkCollider.gameObject.activeInHierarchy && !IsBoatSunk(bec);
        }

        private static bool IsTriggerAliveAndContaining(Collider col, Transform boat, Vector3 worldPos, bool strictSmall)
        {
            return IsTriggerAlive(col, boat) && ColliderContainsPoint(col, worldPos, strictSmall);
        }

        /// <summary>
        /// True only when <paramref name="point"/> lies strictly inside <paramref name="col"/>
        /// (zero margin), used to identify phantom <c>OnTriggerExit</c> events caused by a 512m
        /// floating-origin shift or boat snap while <c>PlayerEmbarkerNewObserverCol</c> lags.
        /// </summary>
        private static bool ColliderStrictlyContainsInterior(Collider col, Vector3 point)
        {
            if (!col.bounds.Contains(point)) return false;

            if (col is MeshCollider mc)
            {
                if (mc.sharedMesh == null) return false;
                if (!mc.convex) return true;
            }

            Vector3 closest = col.ClosestPoint(point);
            return (closest - point).sqrMagnitude <= PhantomInteriorToleranceSqr;
        }

        private static bool ColliderContainsPoint(Collider col, Vector3 point, bool strictSmall)
        {
            float margin = strictSmall ? SmallTriggerStrictMargin : BigTriggerContainMargin;
            float marginSqr = strictSmall ? SmallTriggerStrictMarginSqr : BigTriggerContainMarginSqr;

            Bounds b = col.bounds;
            b.Expand(margin * 2f);
            if (!b.Contains(point)) return false;

            if (col is MeshCollider mc)
            {
                if (mc.sharedMesh == null) return false;
                if (!mc.convex)
                {
                    // For non-convex meshes, fall back to unexpanded AABB in strict mode so piers
                    // adjacent to diagonal hulls are not falsely treated as inside EmbarkCol.
                    return strictSmall ? col.bounds.Contains(point) : true;
                }
            }

            Vector3 closest = col.ClosestPoint(point);
            return (closest - point).sqrMagnitude <= marginSqr;
        }

        private static bool IsBoatStillContainingObserver(Transform hull, Vector3 obsPos)
        {
            if (hull == null || !hull.gameObject.activeInHierarchy) return false;
            if ((hull.position - obsPos).sqrMagnitude > BoatProximityMaxSqr) return false;
            FindContainingCollidersOnHull(hull, obsPos, strictSmall: false, exclude: null, out Collider bigCol, out Collider smallCol);
            return bigCol != null || smallCol != null;
        }

        /// <summary>
        /// Single-pass scan of a hull's <see cref="BoatEmbarkCollider"/> children that explicitly
        /// separates the outer <c>EmbarkColPlayer</c> (<paramref name="bigCol"/>) from the inner
        /// <c>EmbarkCol</c> (<paramref name="smallCol"/>).
        /// </summary>
        internal static bool ProvesAdminDeckPoint(Transform hull,Transform walk,Vector3 position,PlayerEmbarkerNew actual=null)
        {
            if(!CanUseEmbarkerReflection||hull==null||walk==null)return false;
            FindContainingCollidersOnHull(hull,position,strictSmall:true,exclude:null,out var big,out var small);
            if(big==null||small==null||!big.isTrigger||!small.isTrigger||
                big.GetComponent<BoatEmbarkCollider>()?.walkCollider!=walk||small.GetComponent<BoatEmbarkCollider>()?.walkCollider!=walk)
                return false;
            if(actual==null)return true;
            var frame=GetCurrentBoat(actual);
            var nativeSmall=GetCurrentSmallCol(actual);
            // Multiple strict overlapping inner triggers can be valid. Native
            // trigger processing owns the actual selection, not our enumeration order.
            return frame!=null&&frame.worldBoat==hull&&frame.walkCol==walk&&LocalEmbark.Hull()==hull&&
                nativeSmall!=null&&nativeSmall.transform.parent==hull&&nativeSmall.isTrigger&&IsTriggerAlive(nativeSmall,hull)&&
                nativeSmall.CompareTag("EmbarkCol")&&nativeSmall.GetComponent<BoatEmbarkCollider>()?.walkCollider==walk&&
                ColliderContainsPoint(nativeSmall,position,strictSmall:true);
        }
        private static void FindContainingCollidersOnHull(
            Transform hull,
            Vector3 worldPos,
            bool strictSmall,
            Collider exclude,
            out Collider bigCol,
            out Collider smallCol)
        {
            bigCol = null;
            smallCol = null;
            if (hull == null || !hull.gameObject.activeInHierarchy) return;

            int childCount = hull.childCount;
            for (int i = 0; i < childCount; i++)
            {
                Transform child = hull.GetChild(i);
                if (child == null || !child.gameObject.activeInHierarchy) continue;
                BoatEmbarkCollider bec = child.GetComponent<BoatEmbarkCollider>();
                if (bec == null || bec.walkCollider == null || !bec.walkCollider.gameObject.activeInHierarchy || IsBoatSunk(bec))
                    continue;
                Collider col = child.GetComponent<Collider>();
                if (col == null || col == exclude || !col.enabled) continue;

                if (smallCol == null && col.CompareTag("EmbarkCol"))
                {
                    if (ColliderContainsPoint(col, worldPos, strictSmall))
                        smallCol = col;
                }
                else if (bigCol == null && col.CompareTag("EmbarkColPlayer"))
                {
                    if (ColliderContainsPoint(col, worldPos, strictSmall: false))
                        bigCol = col;
                }

                if (bigCol != null && smallCol != null)
                    return;
            }
        }

        private static Transform ResolveWalkForBoat(Transform hull)
        {
            if (hull == null) return null;
            if (Tracker.TryGetMostRecentTriggerForBoat(hull, out Collider trigger) && trigger != null)
            {
                BoatEmbarkCollider bec = trigger.GetComponent<BoatEmbarkCollider>();
                if (bec != null && bec.walkCollider != null && bec.walkCollider.gameObject.activeInHierarchy)
                    return bec.walkCollider;
            }
            int childCount = hull.childCount;
            for (int i = 0; i < childCount; i++)
            {
                BoatEmbarkCollider bec = hull.GetChild(i).GetComponent<BoatEmbarkCollider>();
                if (bec != null && bec.walkCollider != null && bec.walkCollider.gameObject.activeInHierarchy)
                    return bec.walkCollider;
            }
            return null;
        }

        private static bool TryResolveWalkForBoat(Transform hull, out Transform walk)
        {
            walk = ResolveWalkForBoat(hull);
            return walk != null;
        }

        /// <summary>
        /// Finds a boat whose embark trigger contains <paramref name="obsPos"/> by scanning
        /// <see cref="BoatLocator.FindAllBoats"/> with a cheap distance pre-filter. Avoids
        /// PhysX <c>OverlapSphereNonAlloc</c> buffer saturation on cargo-heavy decks.
        /// </summary>
        private static bool TryFindContainingBoat(
            Vector3 obsPos,
            Transform excludeBoat,
            out Transform hull,
            out Transform walk,
            out Collider bigCol,
            out Collider smallCol)
        {
            hull = null;
            walk = null;
            bigCol = null;
            smallCol = null;

            List<Transform> boats = BoatLocator.FindAllBoats();
            if (boats == null) return false;

            for (int i = 0; i < boats.Count; i++)
            {
                Transform candidateHull = boats[i];
                if (candidateHull == null || candidateHull == excludeBoat || !candidateHull.gameObject.activeInHierarchy)
                    continue;
                if ((candidateHull.position - obsPos).sqrMagnitude > BoatProximityMaxSqr)
                    continue;

                FindContainingCollidersOnHull(
                    candidateHull, obsPos, strictSmall: false, exclude: null,
                    out Collider matchedBig, out Collider matchedSmall);

                if (matchedSmall != null)
                {
                    BoatEmbarkCollider bec = matchedSmall.GetComponent<BoatEmbarkCollider>();
                    if (bec != null && bec.walkCollider != null && bec.walkCollider.gameObject.activeInHierarchy && !IsBoatSunk(bec))
                    {
                        hull = candidateHull;
                        walk = bec.walkCollider;
                        smallCol = matchedSmall;
                        bigCol = matchedBig;
                        return true;
                    }
                }

                if (hull == null && matchedBig != null)
                {
                    BoatEmbarkCollider bec = matchedBig.GetComponent<BoatEmbarkCollider>();
                    if (bec != null && bec.walkCollider != null && bec.walkCollider.gameObject.activeInHierarchy && !IsBoatSunk(bec))
                    {
                        hull = candidateHull;
                        walk = bec.walkCollider;
                        bigCol = matchedBig;
                    }
                }
            }

            return hull != null && walk != null;
        }

        /// <summary>
        /// Evaluates whether the embarker capsule projected from <c>playerObserver</c> into
        /// <paramref name="targetWalkCol"/> space overlaps a collider belonging to
        /// <paramref name="targetWalkCol"/> — without mutating <c>emb.transform</c>.
        /// </summary>
        private static bool IsEmbarkerOverlappingWalkColAtPose(
            PlayerEmbarkerNew emb,
            Transform targetHull,
            Transform targetWalkCol)
        {
            if (emb == null || targetHull == null || targetWalkCol == null || emb.playerObserver == null)
                return false;
            CapsuleCollider cap = GetEmbarkerCollider(emb);
            if (cap == null) cap = emb.GetComponent<CapsuleCollider>();
            if (cap == null || !cap.enabled) return false;

            Transform obs = emb.playerObserver;
            Vector3 localPos = targetHull.InverseTransformPoint(obs.position);
            Quaternion localRot = Quaternion.Inverse(targetHull.rotation) * obs.rotation;
            Vector3 embPos = targetWalkCol.TransformPoint(localPos);
            Quaternion embRot = targetWalkCol.rotation * localRot;

            Vector3 lossy = emb.transform.lossyScale;
            float sx = Mathf.Abs(lossy.x);
            float sy = Mathf.Abs(lossy.y);
            float sz = Mathf.Abs(lossy.z);

            Vector3 axisDir;
            float heightScale, radiusScale;
            switch (cap.direction)
            {
                case 0:
                    axisDir = embRot * Vector3.right;
                    heightScale = sx;
                    radiusScale = Mathf.Max(sy, sz);
                    break;
                case 2:
                    axisDir = embRot * Vector3.forward;
                    heightScale = sz;
                    radiusScale = Mathf.Max(sx, sy);
                    break;
                default:
                    axisDir = embRot * Vector3.up;
                    heightScale = sy;
                    radiusScale = Mathf.Max(sx, sz);
                    break;
            }

            Vector3 scaledCenter = new Vector3(cap.center.x * sx, cap.center.y * sy, cap.center.z * sz);
            Vector3 center = embPos + embRot * scaledCenter;
            float radius = Mathf.Max(0.05f, cap.radius * radiusScale);
            float halfHeight = Mathf.Max(0f, cap.height * heightScale * 0.5f - radius);
            Vector3 offset = axisDir * halfHeight;
            Vector3 p0 = center + offset;
            Vector3 p1 = center - offset;

            int mask = 1 << EmbarkStabilityPolicy.WalkColsLayer;
            int count = Physics.OverlapCapsuleNonAlloc(p0, p1, radius, OverlapBuf, mask, QueryTriggerInteraction.Ignore);
            bool matched = false;

            if (count >= OverlapBuf.Length)
            {
                Array.Clear(OverlapBuf, 0, OverlapBuf.Length);
                Collider[] all = Physics.OverlapCapsule(p0, p1, radius, mask, QueryTriggerInteraction.Ignore);
                if (all != null)
                {
                    for (int i = 0; i < all.Length; i++)
                    {
                        if (all[i] != null && IsWalkColChild(all[i].transform, targetWalkCol))
                            return true;
                    }
                }
                return false;
            }

            for (int i = 0; i < count; i++)
            {
                Collider hit = OverlapBuf[i];
                OverlapBuf[i] = null;
                if (!matched && hit != null && IsWalkColChild(hit.transform, targetWalkCol))
                    matched = true;
            }
            return matched;
        }

        private static bool IsWalkColChild(Transform col, Transform expectedWalkCol)
        {
            for (Transform cur = col != null ? col.parent : null; cur != null; cur = cur.parent)
            {
                if (cur.gameObject.layer != EmbarkStabilityPolicy.WalkColsLayer) return false;
                if (cur.CompareTag("WalkColBoat")) return cur == expectedWalkCol;
            }
            return false;
        }

        private static bool HasWalkColAncestor(Transform col)
        {
            for (Transform cur = col != null ? col.parent : null; cur != null; cur = cur.parent)
            {
                if (cur.gameObject.layer == EmbarkStabilityPolicy.WalkColsLayer || cur.CompareTag("WalkColBoat"))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Probes directly beneath <paramref name="obsPos"/> to determine whether the player stands
        /// on a specific boat hull (<paramref name="hitBoatHull"/>) or on non-boat land/pier
        /// (<paramref name="hitLand"/>). Resolves exact boat identity so standing on Boat B or an
        /// NPC boat can never trigger recovery onto neighboring Boat A.
        /// </summary>
        private static void ProbeDeckVsLand(
            PlayerEmbarkerNew emb,
            Vector3 obsPos,
            out Transform hitBoatHull,
            out bool hitLand)
        {
            hitBoatHull = null;
            hitLand = false;

            Transform obs = emb.playerObserver;
            Transform ctrl = emb.playerController;
            Vector3 origin = obsPos + Vector3.up * 0.25f;
            int count = Physics.RaycastNonAlloc(origin, Vector3.down, RayBuf, DeckProbeRange, DeckProbeMask, QueryTriggerInteraction.Ignore);
            bool usedStaticBuf = count < RayBuf.Length;
            RaycastHit[] hits = usedStaticBuf
                ? RayBuf
                : Physics.RaycastAll(origin, Vector3.down, DeckProbeRange, DeckProbeMask, QueryTriggerInteraction.Ignore);
            if (!usedStaticBuf)
            {
                Array.Clear(RayBuf, 0, RayBuf.Length);
                count = hits != null ? hits.Length : 0;
            }
            if (count <= 0) return;

            float bestDist = float.MaxValue;
            Collider bestCol = null;
            Transform bestCargoBoat = null;
            bool bestWasCargo = false;

            try
            {
                for (int i = 0; i < count; i++)
                {
                    RaycastHit h = hits[i];
                    Collider c = h.collider;
                    if (c == null || c.isTrigger || h.distance >= bestDist) continue;
                    Transform ct = c.transform;
                    if ((obs != null && ct.IsChildOf(obs)) ||
                        (ctrl != null && ct.IsChildOf(ctrl)) ||
                        ct.IsChildOf(emb.transform))
                        continue;
                    if (c.GetComponentInParent<Anchor>() != null)
                        continue;

                    // Treat a ShipItem / ItemRigidbody (layer 2) embarked on a boat as that boat's deck cargo,
                    // while an unembarked crate on a pier counts as land (never pulls player onto a boat).
                    ShipItem item = c.GetComponentInParent<ShipItem>();
                    if (item == null)
                    {
                        ItemRigidbody irb = c.GetComponentInParent<ItemRigidbody>();
                        if (irb != null) item = irb.GetShipItem();
                    }
                    if (item != null)
                    {
                        bestDist = h.distance;
                        bestCol = c;
                        bestCargoBoat = item.currentActualBoat;
                        bestWasCargo = true;
                        continue;
                    }
                    if (c.GetComponentInParent<PickupableItem>() != null)
                        continue;

                    // Layer 2 (Ignore Raycast) carries DockPushCol piers when unembarked; skip unrelated
                    // layer-2 helper colliders while honoring docks/piers as land.
                    if (c.gameObject.layer == 2 && c.GetComponentInParent<DockPushCol>() == null)
                        continue;

                    bestDist = h.distance;
                    bestCol = c;
                    bestCargoBoat = null;
                    bestWasCargo = false;
                }
            }
            finally
            {
                if (usedStaticBuf)
                    Array.Clear(RayBuf, 0, Math.Min(count, RayBuf.Length));
            }

            if (bestCol == null) return;

            if (bestWasCargo)
            {
                if (bestCargoBoat != null) hitBoatHull = bestCargoBoat;
                else hitLand = true;
                return;
            }

            // Layer 12 HullPlayerCollider is unparented in world space, but HullPlayerCollider.Start()
            // attaches CleanableObjectCollider.parentCleanable pointing directly to its boat's mesh.
            if (bestCol.gameObject.layer == EmbarkStabilityPolicy.HullPlayerColliderLayer)
            {
                hitBoatHull = ResolvePlayerColliderHull(bestCol);
                return;
            }

            Transform resolvedHull = ResolveBoatHullFromTransform(bestCol.transform);
            if (resolvedHull != null)
                hitBoatHull = resolvedHull;
            else
                hitLand = true;
        }

        internal static Transform ResolvePlayerColliderHull(Collider collider)
        {
            if (collider == null) return null;
            var clean = collider.GetComponent<CleanableObjectCollider>();
            return ResolveBoatHullFromTransform(clean != null && clean.parentCleanable != null
                ? clean.parentCleanable.transform : collider.transform);
        }

        /// <summary>
        /// Walks up <paramref name="t"/> to find the specific Sailwind boat hull transform
        /// (a transform registered in <see cref="BoatLocator"/> or owning a <see cref="BoatEmbarkCollider"/>).
        /// Returns null for piers, terrain, and NPC boats that cannot be embarked.
        /// </summary>
        private static Transform ResolveBoatHullFromTransform(Transform t)
        {
            for (Transform cur = t; cur != null; cur = cur.parent)
            {
                if (BoatLocator.IndexOf(cur) != BoatLocator.NoBoat)
                    return cur;
                if (HasDirectEmbarkCollider(cur))
                    return cur;
            }
            return null;
        }

        private static bool HasDirectEmbarkCollider(Transform hull)
        {
            int childCount = hull.childCount;
            for (int i = 0; i < childCount; i++)
            {
                if (hull.GetChild(i).GetComponent<BoatEmbarkCollider>() != null)
                    return true;
            }
            return false;
        }

        private static bool IsUnderVessel(Transform target, Transform body, Transform walkCol)
        {
            if (target == null) return false;
            if (body != null && (target == body || target.IsChildOf(body))) return true;
            if (walkCol != null && (target == walkCol || target.IsChildOf(walkCol))) return true;
            return false;
        }
    }
}
