using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private readonly ScopedJoinRefreshGate<PendingModBaseline> _scopedRefreshGate =
            new ScopedJoinRefreshGate<PendingModBaseline>();
        private ScopedJoinFence? _scopedRefreshFence;
        private JoinBootstrapData _scopedRefreshSnapshot;

        private void ResetScopedRefresh()
        {
            _scopedRefreshGate.Reset();
            _refreshDoors.Clear();
            _refreshDoorCount = 0;
            _scopedRefreshFence = null;
            _scopedRefreshSnapshot = null;
        }

        private void ArmScopedRefreshGate(ScopedJoinFence initialFence)
        {
            _scopedRefreshFence = null;
            _scopedRefreshSnapshot = null;
            _scopedRefreshGate.ArmInitial(
                initialFence.Key.Subscription,
                initialFence.Interactive,
                initialFence.Market,
                initialFence.Bulk,
                _scopedAfter);
            _scopedAfter.Clear();
        }

        private void HandleScopedJoinRefresh(BubbleControlEnvelopeMsg env)
        {
            if (State != DedicatedClientState.WaitingLiveGrant || !_scopedFence.HasValue)
                return;
            if (!ScopedAuthorityWire.TryFence(env, out var refreshFence))
            {
                EndLink("scoped-refresh-invalid", "Could not decode the dedicated world refresh.");
                return;
            }
            var initial = _scopedFence.Value;
            if (!_scopedJoin.Equals(refreshFence.Key) ||
                refreshFence.Bubble != initial.Bubble ||
                refreshFence.Epoch != initial.Epoch)
            {
                RequireFreshScopedBootstrap("scoped-refresh-route", "The world changed during load. Rejoin for a fresh snapshot.");
                return;
            }
            if (!_scopedRefreshGate.OnRefreshFence(
                refreshFence.Key.Subscription,
                refreshFence.Interactive,
                refreshFence.Market,
                refreshFence.Bulk,
                RenewScopedLiveGrantWait,
                out string error))
            {
                EndLink("scoped-refresh-invalid", string.IsNullOrEmpty(error) ? "Could not apply the dedicated world refresh." : error);
                return;
            }
            _scopedRefreshFence = refreshFence;
            if (_scopedRefreshGate.IsReadyToApplyRefresh)
                FinishScopedRefresh();
        }

        private bool RenewScopedLiveGrantWait() => _joinAttempt.RenewLiveGrantWait(JoinTicket);

        private void HandleScopedRefreshBarrier(byte channel, CatchUpBarrierMsg marker)
        {
            if (State != DedicatedClientState.WaitingLiveGrant || !_scopedFence.HasValue)
                return;
            if (!_scopedRefreshGate.OnBarrier(channel, marker.SubscriptionId, marker.ChannelIndex, marker.Seq, out string error))
            {
                EndLink("scoped-refresh-barrier", string.IsNullOrEmpty(error) ? "Could not apply the dedicated world snapshot." : error);
                return;
            }
            if (_scopedRefreshGate.IsReadyToApplyRefresh)
                FinishScopedRefresh();
        }

        private void HandleScopedLiveGranted(BubbleControlEnvelopeMsg env)
        {
            if (State != DedicatedClientState.WaitingLiveGrant || !_scopedFence.HasValue)
                return;
            if (!ScopedAuthorityWire.TryFence(env, out var fence))
            {
                EndLink("scoped-refresh-grant", "Could not decode the dedicated world live grant.");
                return;
            }
            var initial = _scopedFence.Value;
            if (!_scopedJoin.Equals(fence.Key) || fence.Bubble != initial.Bubble || fence.Epoch != initial.Epoch)
            {
                EndLink("scoped-refresh-grant", "Dedicated world live grant did not match the active join.");
                return;
            }
            if (!_scopedRefreshGate.OnLiveGrant(
                fence.Key.Subscription,
                fence.Interactive,
                fence.Market,
                fence.Bulk,
                out bool applyNormal,
                out bool applyRefresh,
                out string error))
            {
                EndLink("scoped-refresh-grant", string.IsNullOrEmpty(error) ? "Could not apply the dedicated world snapshot." : error);
                return;
            }
            if (applyNormal)
                FinishScopedGrant();
            else if (applyRefresh)
                FinishScopedRefresh();
        }

        private void HandleScopedRefreshBootstrapBegin(JoinBootstrapBeginMsg jbBegin)
        {
            if (!_scopedJoin.IsValid || jbBegin.SessionId != _scopedJoin.Session || jbBegin.BaselineTick < _scopedJoin.Tick)
            {
                _scopedRefreshGate.OnSnapshotFailed("Invalid world bootstrap header.");
                EndLink("invalid-world-transfer", "Invalid world bootstrap header.");
                return;
            }
            if (!_scopedRefreshGate.OnSnapshotBegin(out string gateError))
            {
                EndLink("invalid-world-transfer", gateError);
                return;
            }
            if (!Bootstrap.OnJoinRefreshBegin(jbBegin))
            {
                _scopedRefreshGate.OnSnapshotFailed(Bootstrap.LastError);
                StopOnTransferError();
            }
        }

        private void HandleScopedRefreshBootstrapChunk(JoinBootstrapChunkMsg jbChunk)
        {
            if (!Bootstrap.OnJoinRefreshChunk(jbChunk))
            {
                _scopedRefreshGate.OnSnapshotFailed(Bootstrap.LastError);
                StopOnTransferError();
            }
        }

        private void HandleScopedRefreshBootstrapEnd(JoinBootstrapEndMsg jbEnd)
        {
            if (!_scopedJoin.IsValid || jbEnd.SessionId != _scopedJoin.Session)
            {
                _scopedRefreshGate.OnSnapshotFailed("The server bootstrap did not match its advertised scope.");
                EndLink("scoped-bootstrap-mismatch", "The server bootstrap did not match its advertised scope.");
                return;
            }
            if (!Bootstrap.OnJoinRefreshEnd(jbEnd, out var decoded) || decoded?.Player?.PlayerId != PlayerId)
            {
                string detail = string.IsNullOrEmpty(Bootstrap.LastError)
                    ? "Failed to initialize dedicated world bootstrap."
                    : Bootstrap.LastError;
                _scopedRefreshGate.OnSnapshotFailed(detail);
                LastError = detail;
                EndLink("bootstrap-failed", detail);
                return;
            }
            if (!_scopedRefreshGate.OnSnapshotComplete(out string gateError))
            {
                EndLink("bootstrap-failed", gateError);
                return;
            }
            _scopedRefreshSnapshot = decoded;
            if (_scopedRefreshGate.IsReadyToApplyRefresh)
                FinishScopedRefresh();
        }

        private void FinishScopedRefresh()
        {
            long ticket = JoinTicket;
            if (!_scopedRefreshGate.IsReadyToApplyRefresh || !_scopedRefreshFence.HasValue || _scopedRefreshSnapshot == null)
                return;
            if (!_joinAttempt.AcceptLiveGrant(ticket))
                return;
            var refresh = _scopedRefreshSnapshot;
            var previous = Bootstrap.LastBootstrap;
            _scopedRefreshSnapshot = null;
            _scopedLiveReceived = true;
            bool wasInPlace = InPlaceReconnectMode;
            try
            {
                _projectingScopedJoin = true;
                State = DedicatedClientState.Playing;
                // Rule 8: messages from before the new barriers -> refreshed snapshot -> messages after them.
                if (!ReplayScoped(ticket, _scopedRefreshGate.BeforeBarriers)) return;
                var plan = ApplyScopedRefreshSnapshot(previous, refresh);
                if (!IsCurrentJoin(ticket)) return;
                var deferredPostGrant = new List<PendingModBaseline>();
                if (!ReplayScoped(ticket, _scopedRefreshGate.AfterBarriers, deferredPostGrant)) return;
                if (plan.Added.Count > 0 || plan.Changed.Count > 0)
                {
                    Bubbles.ApplyBootstrapSailState();
                    ApplyAddedBoatSailStates(plan);
                }
                _scopedBufferedBytes = 0;
                _joinCommitted = true;
                _projectingScopedJoin = false;
                if (!ReplayPostGrantScoped(ticket, deferredPostGrant)) return;
                RestoreBootstrapMushroom();
                if (!IsCurrentJoin(ticket)) return;
                CoopBehaviour.Instance?.Items?.QueueColdBootstrapBeltRepair(this);
            }
            catch (Exception ex) { FailScopedProjection(ticket, ex); return; }
            finally { if (JoinTicket == ticket) _projectingScopedJoin = false; }

            var ready = _joinAttempt.End(ticket, DedicatedJoinOutcome.Ready, "");
            if (!ready.HasValue) return;
            Telemetry.MarkCatchUpComplete(ticket);
            Telemetry.MarkPublishedPlaying(ticket);
            _lastScopedRun = _scopedJoin.Run;
#if EMBEDDED_OWNER_UNITY_QA
            ObservePrivateQaPublishedJoin(ticket);
#endif
            ClearInPlaceJoin();
            PublishTradeReceipts(ticket);
            ReportJoinResult(ready);
            CompletePublishedLegacyGuestPersonalSource(ticket);
            if (!IsPublishedJoin(ticket)) return;
            CoopBehaviour.Instance?.Items?.FlushDeferredDedicatedBeltConsumes();
            if (wasInPlace) OnInPlaceReconnectCompleted?.Invoke(this);
            if (!IsPublishedJoin(ticket)) return;
            SailwindCoop.ModApi.ModApiRuntime.OnDedicatedCatchUpComplete(WorldId, AssignedNetId, PlayerId, bootstrap: null);
            if (!IsPublishedJoin(ticket)) return;
            Modules.NotifyWorldLoaded();
            Plugin.Logger?.LogInfo("[Dedicated] Scoped join refresh granted and applied (NetId=" + AssignedNetId + ")");
        }

        private static bool IsLiveWater(PendingModBaseline entry) =>
            entry.Message is WorldAdminEnvelopeMsg water &&
            (entry.Channel == PeerExt.MarketChannel &&
                (water.SubType == NativeWaterCommitWire.CommitSubtype || water.SubType == NativeWaterCommitWire.DetachedSubtype) ||
             entry.Channel == PeerExt.InteractiveChannel && water.SubType == NativeWaterCommitWire.IntentSubtype);

        // Server sends the public scroll route status and bit on the same ordered lane
        // as LiveGranted. The grant may overtake the bulk refresh snapshot.
        internal bool CanReceivePublicScrollPresentation =>
            !_stopping && SupportsWorldContentScrollPresentation && HasPublishedWorldSession && IsConnected;

        private void HandleWorldContentScrollPresentationPacket(ItemRequestMsg msg, LiteNetLib.NetPeer peer,
            byte channel, LiteNetLib.DeliveryMethod method, int packetBytes)
        {
            if (!SupportsWorldContentScrollPresentation || msg == null || msg.Action != ItemAction.ScrollPresentation ||
                msg.IsInteraction || !IsServerPeer(peer) || channel != PeerExt.InteractiveChannel ||
                method != LiteNetLib.DeliveryMethod.ReliableOrdered) return;
            if (CanReceivePublicScrollPresentation)
            {
                DispatchWorldContentScrollPresentation(msg, peer);
                return;
            }
            if (SupportsScopedAuthorityV1 && !_joinCommitted && _joinAttempt.Pending &&
                State == DedicatedClientState.WaitingLiveGrant && _scopedRefreshGate.RefreshGrantReceived &&
                _scopedRefreshGate.AfterBarrier(channel))
                BufferScopedJoinPacket(msg.Type, msg, peer, channel, packetBytes);
        }

        // Visual-only receipts use the committed connection, not the global input
        // gate: a warm rejoin has not yet fired OnInPlaceReconnectCompleted here.
        private void DispatchWorldContentScrollPresentation(ItemRequestMsg msg, LiteNetLib.NetPeer peer)
        {
            if (!CanReceivePublicScrollPresentation || msg == null || msg.Action != ItemAction.ScrollPresentation ||
                msg.IsInteraction || !IsServerPeer(peer) || Bubbles.CurrentEnvelopeSenderNetId != 0u) return;
            var coop = CoopBehaviour.Instance;
            if (ReferenceEquals(coop?.Dedicated, this))
                coop.Items?.ReceiveWorldContentScrollPresentation(msg, peer);
        }

        private static bool IsPostGrantScopedPacket(PendingModBaseline entry)
        {
            if (IsLiveWater(entry)) return true;
            if (entry.Channel == PeerExt.InteractiveChannel && entry.Message is ItemRequestMsg scroll &&
                scroll.Action == ItemAction.ScrollPresentation && !scroll.IsInteraction) return true;
            var msg = entry.Message;
            if (msg is VesselHandoverSnapshotMsg) return true;
            if (msg is WorldAdminEnvelopeMsg admin && admin.SubType == DeckChartWire.Subtype) return true;
            if (msg is BubbleControlEnvelopeMsg env)
            {
                if (PaidVesselProofWire.IsSubtype(env.SubType)) return true;
                if (ScopedAuthorityWire.IsScoped(env.SubType))
                {
                    var op = (ScopedAuthorityOp)env.SubType;
                    return op == ScopedAuthorityOp.LeasePrepare || op == ScopedAuthorityOp.LeaseGranted;
                }
            }
            return false;
        }

        private bool ReplayPostGrantScoped(long ticket, List<PendingModBaseline> deferredPostGrant)
        {
            for (int i = 0; i < deferredPostGrant.Count; i++)
            {
                if (!IsCurrentJoin(ticket)) return false;
                var entry = deferredPostGrant[i];
                if (entry.Message is ItemRequestMsg scroll && scroll.Action == ItemAction.ScrollPresentation &&
                    entry.Channel == PeerExt.InteractiveChannel)
                {
                    DispatchWorldContentScrollPresentation(scroll, entry.Peer);
                }
                else if (IsLiveWater(entry))
                {
                    ReceiveNativeWater((WorldAdminEnvelopeMsg)entry.Message);
                }
                else if (entry.Message is BubbleControlEnvelopeMsg paid && PaidVesselProofWire.IsSubtype(paid.SubType))
                {
                    ReceiveStagedPaidVesselOffer(paid);
                }
                else if (entry.Message is BubbleControlEnvelopeMsg env && ScopedAuthorityWire.IsScoped(env.SubType))
                {
                    HandleScopedControl(env, PeerExt.InteractiveChannel);
                }
                else if (entry.Message is WorldAdminEnvelopeMsg chartMsg && chartMsg.SubType == DeckChartWire.Subtype)
                {
                    if (DeckCharts && DeckChartWire.Read(chartMsg, out var chart))
                        ChartSync.Instance?.ReceiveDeckChart(chart);
                }
                else
                {
                    HandleMessage(entry.Type, entry.Message, entry.Peer);
                }
            }
            deferredPostGrant.Clear();
            return IsCurrentJoin(ticket);
        }

        private void ApplyAddedBoatSailStates(JoinRefreshPlan plan)
        {
            for (int i = 0; i < plan.Added.Count; i++)
            {
                ushort boatIndex = plan.Added[i];
                if (Bubbles.TryGetKnownVesselState(boatIndex, out var manifest) && manifest != null)
                    BubbleClientController.ApplyManifestReefState(BoatLocator.FindByIndex(boatIndex), manifest, newlyCreated: true);
            }
        }

        private static void RequireRefreshScene(bool reposition)
        {
            if (!GameState.playing || GameState.currentlyLoading || SaveLoadManager.instance == null ||
                !CoordSpace.Ready || !SessionGateway.IsDedicatedActive || CoopBehaviour.Instance?.Items == null ||
                (reposition && Refs.charController == null && Refs.ovrController == null))
                throw new InvalidOperationException("The loaded scene is unavailable for join refresh.");
        }

        private void ConsumeRefreshedSpawnGrant()
        {
            // The reconnect callback would otherwise start a second teleport to the pre-refresh hull.
            if (InPlaceReconnectMode) PendingSpawnGrant = null;
        }

        private JoinRefreshPlan ApplyScopedRefreshSnapshot(JoinBootstrapData previous, JoinBootstrapData refresh)
        {
            var plan = JoinRefreshPlan.Build(
                ConvertBoatsForRefreshPlan(previous?.Vessels),
                ConvertBoatsForRefreshPlan(refresh.Vessels));
            bool repositionPlayer = ShouldRepositionPlayerAfterRefresh(previous, refresh, plan);

            RequireRefreshScene(repositionPlayer);
            var items = CoopBehaviour.Instance.Items;
            ItemDedicatedBridge.SeedFromBootstrap(ItemLedger, refresh);
            items.SeedServerBeltIds(refresh.Items, PlayerId);
            DynamicBoatCloneManager.ReconcileJoinRefreshInPlace(refresh.Vessels, plan);
            if (repositionPlayer)
            {
                if (!ClientBootstrapSynthesizer.TryResolveFreshJoinSpawnPose(refresh, out Vector3 worldPos, out Quaternion worldRot, out _))
                    throw new InvalidOperationException("Cannot resolve refreshed player support.");
                DynamicBoatCloneManager.EvacuateAndDisembarkVessel(
                    0, null, null, forceDisembarkAll: true, placeLocalPos: CoordSpace.RealToLocal(worldPos), placeRot: worldRot, notifyNetwork: false);
                ConsumeRefreshedSpawnGrant();
            }
            ApplyBootstrapPlayerInPlace(refresh.Player, strict: true);
            items.ReconcileDedicatedBootstrapItemsInPlace(refresh.Items, refresh.Vessels, PlayerId);
            Bootstrap.AcceptRefreshBootstrap(refresh);

            for (int i = 0; i < plan.Removed.Count; i++)
            {
                ushort removedBoat = plan.Removed[i];
                Bubbles.RemoveVessel(removedBoat);
                BoatGenerationBook.Session.Set(removedBoat, 0u);
            }
            Bubbles.RegisterBootstrapVessels(refresh);

            Guid crew = LatestCrewRoster?.CrewId ?? refresh.Player?.CrewId ?? Guid.Empty;
            HouseOwnershipSync.ApplyFromBootstrap(refresh, crew);
            SailwindCoop.ModApi.ModApiRuntime.SeedDedicatedBootstrapVessels(refresh);
            // Resolve moves first so removing a vacated index keeps the GUID's revisions.
            foreach (ushort removedBoat in plan.Removed)
                SailwindCoop.ModApi.ModApiRuntime.OnDedicatedVesselRemoved(removedBoat, Guid.Empty);
            return plan;
        }

        private static bool ShouldRepositionPlayerAfterRefresh(JoinBootstrapData previous, JoinBootstrapData refresh, JoinRefreshPlan plan)
        {
            var prevPlayer = previous?.Player;
            if (prevPlayer == null || prevPlayer.SupportKind != SupportAnchorKind.Vessel)
                return false;

            ushort prevBoat = prevPlayer.SupportBoatIndex;
            if (prevBoat != 0 && (plan.IsRemoved(prevBoat) || plan.IsMovedOnly(prevBoat) || plan.NeedsRebuild(prevBoat)))
                return true;

            if (refresh?.Vessels != null)
            {
                bool found = false;
                for (int i = 0; i < refresh.Vessels.Count; i++)
                {
                    var v = refresh.Vessels[i];
                    if (v != null &&
                        ((prevPlayer.SupportVesselId != Guid.Empty && v.VesselId == prevPlayer.SupportVesselId) ||
                         (prevBoat != 0 && v.BoatIndex == prevBoat)))
                    {
                        found = true;
                        break;
                    }
                }
                if (!found) return true;
            }
            else
            {
                return true;
            }

            var nextPlayer = refresh.Player;
            if (nextPlayer != null &&
                (nextPlayer.SupportKind != SupportAnchorKind.Vessel ||
                 nextPlayer.SupportVesselId != prevPlayer.SupportVesselId ||
                 nextPlayer.SupportBoatIndex != prevPlayer.SupportBoatIndex))
            {
                return true;
            }
            return false;
        }

        private static JoinRefreshBoatState[] ConvertBoatsForRefreshPlan(IList<VesselRecord> vessels)
        {
            if (vessels == null || vessels.Count == 0)
                return Array.Empty<JoinRefreshBoatState>();
            var list = new JoinRefreshBoatState[vessels.Count];
            for (int i = 0; i < vessels.Count; i++)
            {
                var vr = vessels[i];
                if (vr == null) continue;
                var sails = vr.Sails != null && vr.Sails.Length > 0
                    ? new JoinRefreshSailState[vr.Sails.Length]
                    : Array.Empty<JoinRefreshSailState>();
                for (int s = 0; s < sails.Length; s++)
                {
                    var sc = vr.Sails[s];
                    sails[s] = new JoinRefreshSailState(
                        sc.Prefab, sc.Mast, sc.Height, sc.MinAngle, sc.MaxAngle,
                        sc.Health, sc.Color, sc.ScaleY, sc.ScaleZ);
                }
                var moorings = vr.Moorings != null && vr.Moorings.Count > 0
                    ? new JoinRefreshMooringState[vr.Moorings.Count]
                    : Array.Empty<JoinRefreshMooringState>();
                for (int m = 0; m < moorings.Length; m++)
                {
                    var ml = vr.Moorings[m];
                    if (ml == null) continue;
                    moorings[m] = new JoinRefreshMooringState(
                        ml.MooringIndex, ml.IsVesselTarget, ml.TargetDockId, ml.TargetBoatIndex,
                        ml.TargetCleatIndex, ml.SpringLength, ml.IsActive,
                        ml.TargetRealPos.x, ml.TargetRealPos.y, ml.TargetRealPos.z);
                }
                list[i] = new JoinRefreshBoatState
                {
                    BoatIndex = vr.BoatIndex,
                    VesselId = vr.VesselId,
                    PrefabIndex = vr.PrefabIndex,
                    Generation = vr.Generation,
                    OwnerCrewId = vr.OwnerCrewId,
                    HasCustomRig = vr.HasCustomRig,
                    PartLayout = vr.PartLayout ?? Array.Empty<int>(),
                    HullColors = vr.HullColors ?? Array.Empty<int>(),
                    Sails = sails,
                    ModRig = vr.ModRig ?? "",
                    HullDamage = vr.HullDamage,
                    WaterLevel = vr.WaterLevel,
                    Oakum = vr.Oakum,
                    AnchorSet = vr.AnchorSet,
                    AnchorHeld = vr.AnchorHeld,
                    AnchorLength = vr.AnchorLength,
                    RopeLengths = vr.RopeLengths ?? Array.Empty<float>(),
                    RudderInput = vr.RudderInput,
                    WheelLocked = vr.WheelLocked,
                    Moorings = moorings,
                    NeedsInitialDockMooring = vr.NeedsInitialDockMooring,
                    CustomName = vr.CustomName ?? "",
                    PurchasePriceGold = vr.PurchasePriceGold,
                    StarterSetPending = vr.StarterSetPending,
                    PosX = vr.RealPos.x,
                    PosY = vr.RealPos.y,
                    PosZ = vr.RealPos.z,
                    RotX = vr.Rot.x,
                    RotY = vr.Rot.y,
                    RotZ = vr.Rot.z,
                    RotW = vr.Rot.w,
                };
            }
            return list;
        }
    }
}
