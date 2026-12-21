using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;
using Ex = SailwindCoop.WorldServer.ModStateStore.AtomicModCompassPurchase;

namespace SailwindCoop.Runtime
{
    internal enum M7NativeShelfBodyState
    {
        NoPublishedScope, UnsupportedNativeProfile, HooksUnavailable, NoMatchingLiveBody, StaleObservation, ObservedLocalBodyOnly,
    }

    // Structural evidence only. A matching survey row neither proves a live
    // Unity body nor authorizes a client to spend another player's money.
    internal static class M7NativeShelfBodyContract
    {
        internal readonly struct Scope
        {
            internal readonly ScopedJoinKey Join;
            internal readonly long Ticket;
            internal readonly uint ActorNet, Bubble, Epoch;

            internal Scope(ScopedJoinKey join, long ticket, uint actorNet, uint bubble, uint epoch)
            { Join = join; Ticket = ticket; ActorNet = actorNet; Bubble = bubble; Epoch = epoch; }

            internal bool Valid => Join.IsValid && Ticket > 0L && ActorNet != 0 && Bubble != 0 && Epoch != 0;
            internal bool StillCurrent(Scope current) => Valid && current.Valid && Join.Equals(current.Join) &&
                Ticket == current.Ticket && ActorNet == current.ActorNet && Bubble == current.Bubble && Epoch == current.Epoch;
        }

        // A genuine examined build is needed for this dormant lane; this is
        // not an admission condition or a ban on other game versions.
        internal static bool MatchesAuditedProfile(SailwindBuildProfile loaded) =>
            loaded != null && ReferenceEquals(loaded, SailwindBuildProfile.FindCatalog("1.0.5", "27539301", SailwindBuildProfile.Assembly105));

        internal static bool MatchesSurveyedBody(ushort site, int prefab, int spawnPrefab, int scene, string sceneName,
            int regionScene, int currency, Vector3 shelf, Vector3 spawn) =>
            site == Ex.Site && prefab == Ex.Prefab && spawnPrefab == prefab &&
            NativeCompassShelfBindings104.ContractPin != null && NativeCompassShelfBindings104.TryGet(site, out var surveyed) &&
            surveyed.Prefab == prefab && surveyed.SceneIndex == scene && surveyed.RegionScene == regionScene &&
            string.Equals(surveyed.Scene, sceneName, StringComparison.Ordinal) && surveyed.Currency == currency &&
            VanillaShelfSites.TryGet(site, out var expectedPrefab, out var exact) && expectedPrefab == prefab &&
            NativeShelfGeometry.Same(shelf, exact) && NativeShelfGeometry.Same(spawn, exact) &&
            NativeShelfGeometry.Same(shelf, spawn);
    }

    public sealed partial class DedicatedClientSession
    {
        // Dormant Unity-main-thread diagnostic. Neither ordinary checkout nor
        // Hello uses it. No price, packet, journal, hook, state or authority
        // changes follow even when the local body matches this observation.
        internal M7NativeShelfBodyState InspectM7NativeShelfBody(Shopkeeper keeper, ShipItem item)
        {
            var before = CurrentM7NativeShelfScope();
            return before.Valid
                ? InspectM7CurrentNativeShelfBody(keeper, item, before)
                : M7NativeShelfBodyState.NoPublishedScope;
        }

        // Do not JIT Unity internal calls just to decline an unbound scope
        // in a managed-only host. Native inspection needs the live player.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private M7NativeShelfBodyState InspectM7CurrentNativeShelfBody(Shopkeeper keeper, ShipItem item,
            M7NativeShelfBodyContract.Scope before)
        {
            if (!M7NativeShelfBodyContract.MatchesAuditedProfile(NativeSailwindBuild.ObservedExactProfile))
                return M7NativeShelfBodyState.UnsupportedNativeProfile;
            if (!ShopPatches.NativeShelfCheckoutReady || !NativeShelfCheckoutFieldsReady ||
                EconomyOverhaulCompat.Present || BetterTradeBookCompat.Present)
                return M7NativeShelfBodyState.HooksUnavailable;
            if (!CoordSpace.Ready || CoordSpace.ShiftingThisFrame)
                return M7NativeShelfBodyState.StaleObservation;

            var peer = _serverPeer;
            try
            {
                if (!TryReadNativeShelfBody(keeper, item, out var body, out _) ||
                    item.GetType() != typeof(ShipItemCompass) ||
                    !ShopSync.HasExactNativeShelfMembers(item, body.Area, body.Spawner) ||
                    body.Spawner.itemPrefab == null ||
                    !(body.Spawner.itemPrefab.GetComponent<SaveablePrefab>() is SaveablePrefab source) ||
                    source == null || !body.Spawner.gameObject.activeInHierarchy ||
                    !body.Area.gameObject.activeInHierarchy || !body.Region.gameObject.activeInHierarchy)
                    return M7NativeShelfBodyState.NoMatchingLiveBody;

                var scene = body.Spawner.gameObject.scene;
                var regionScene = body.Region.gameObject.scene;
                if (!scene.IsValid() || !scene.isLoaded || !regionScene.IsValid() || !regionScene.isLoaded ||
                    scene != body.Area.gameObject.scene || scene != keeper.gameObject.scene || scene != item.gameObject.scene ||
                    !M7NativeShelfBodyContract.MatchesSurveyedBody(body.Site, body.Prefab, source.prefabIndex,
                        scene.buildIndex, scene.name, regionScene.buildIndex, (int)body.Region.portRegion, body.Anchor, body.SpawnerAnchor))
                    return M7NativeShelfBodyState.NoMatchingLiveBody;

                // No retained reusable body token. A subsequent observation must
                // sample the current scene and members again under the new scope.
                return ReferenceEquals(peer, _serverPeer) && before.StillCurrent(CurrentM7NativeShelfScope()) &&
                    CoordSpace.Ready && !CoordSpace.ShiftingThisFrame &&
                    ShopSync.HasExactNativeShelfMembers(item, body.Area, body.Spawner)
                    ? M7NativeShelfBodyState.ObservedLocalBodyOnly : M7NativeShelfBodyState.StaleObservation;
            }
            catch (Exception ex) when (ex is MissingReferenceException || ex is TargetException ||
                ex is TargetInvocationException || ex is ArgumentException)
            {
                return M7NativeShelfBodyState.NoMatchingLiveBody;
            }
        }

        private M7NativeShelfBodyContract.Scope CurrentM7NativeShelfScope() =>
            !_disposed && HasPublishedWorldSession && ReferenceEquals(CoopBehaviour.Instance?.Dedicated, this) &&
            SupportsScopedAuthorityV1 && MatchesScopedSession(_scopedJoin) &&
            IsConnected && _serverPeer != null && GameState.playing && !GameState.currentlyLoading &&
            !HoldsNativeRescueWallet && _authority.HasBubbleAssignment && PlayerId != Guid.Empty
                ? new M7NativeShelfBodyContract.Scope(_scopedJoin, JoinTicket, AssignedNetId,
                    _authority.ActiveBubbleId, _authority.ActiveBubbleEpoch)
                : default;
    }
}
