using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Client state machine for Freeze -> Snapshot -> Commit vessel handovers between
    /// old and new BubbleLeaders, waiting for BoatLocalItems.SafeToEnableBoatPhysics().
    /// </summary>
    public sealed partial class VesselHandoverClient
    {
        private const float MaxItemsWaitSec = 3.0f;
        private const int MaxWaitReports = 4;

        private sealed class PendingTakeover
        {
            public VesselHandoverSnapshotMsg Snapshot;
            public Action<INetMessage, DeliveryMethod> Send;
            public uint BubbleId;
            public uint Generation;
            public float WaitElapsed, RetryAt;
            public bool CommitSent;
            public int WaitReports;
            public string ReportedWait;
            public Transform ReconciledBoat;
            public ItemSync.HandoverDeckEvidence ReconciledDeck;
            public float NextReconcileRetryAt;
            public Rigidbody StagedScopedBody;
            public ScopedLease? ScopedOffer;
            public bool ScopedGrant;
            public float ScopedGrantedAt;
            public float NextGrantedRigCheck;
            public Action LostScopedProjection;
            public PaidVesselClientProof Paid;
            public BubbleControlEnvelopeMsg LastPaidCheckpoint;
        }

        // Only a signed scoped Freeze while the original grant is still
        // active can create this small outgoing snapshot witness.
        private sealed class PaidShipyardFinal
        {
            internal ShipyardOrderWire.OutgoingFinalScope Scope;
            internal LocalScopedVesselLease Source;
            internal Transform Hull;
            internal Rigidbody Body;
            internal uint Generation;
            internal bool Repair;
        }

        private readonly Dictionary<ushort, PaidShipyardFinal> _paidShipyardFinals =
            new Dictionary<ushort, PaidShipyardFinal>();
        private readonly HashSet<ushort> _continuingPierPreviewBoats = new HashSet<ushort>();
        private readonly Dictionary<ushort, float> _frozenAtByBoat = new Dictionary<ushort, float>();

        private readonly CoopSessionContext _authority;
        private readonly BoatSync _boats;
        private readonly BubbleClientController _bubbles;
        private readonly List<PendingTakeover> _pendingTakeovers = new List<PendingTakeover>();

        public VesselHandoverClient(CoopSessionContext authority, BoatSync boats, BubbleClientController bubbles = null)
        {
            _authority = authority ?? throw new ArgumentNullException(nameof(authority));
            _boats = boats;
            _bubbles = bubbles;
        }

        internal void MarkContinuingPierPreview(ushort boatIndex)
        {
            if (boatIndex != 0) _continuingPierPreviewBoats.Add(boatIndex);
        }

        internal void ClearContinuingPierPreview(ushort boatIndex) => _continuingPierPreviewBoats.Remove(boatIndex);

        internal void ClearAllContinuingPierPreviews() => _continuingPierPreviewBoats.Clear();

        internal bool ShouldPreservePierPreviewOnFreeze(VesselHandoverFreezeMsg freeze, bool hasPaidCut) =>
            freeze != null && !hasPaidCut && _authority.LocalNetId != 0u && _authority.IsBubbleLeader &&
            freeze.NewLeaderNetId == _authority.LocalNetId && freeze.NewBubbleId == _authority.ActiveBubbleId;

        public void OnFreeze(VesselHandoverFreezeMsg freeze, long serverTick, Action<INetMessage, DeliveryMethod> sendReliable)
        {
            if (freeze == null || sendReliable == null || freeze.BoatIndices == null) return;

            for (int i = 0; i < freeze.BoatIndices.Length; i++)
            {
                ushort boatIndex = freeze.BoatIndices[i];
                // A server-directed reacquire can keep the same bubble epoch.
                // Discard the old staged body before capturing another Final;
                // it must not apply late, even if the new hull is not ready.
                for (int p = _pendingTakeovers.Count - 1; p >= 0; p--)
                {
                    var previous = _pendingTakeovers[p].ScopedOffer;
                    if (previous.HasValue && previous.Value.Boat == boatIndex &&
                        previous.Value.Transfer != freeze.HandoverId)
                        _pendingTakeovers.RemoveAt(p);
                }
                Transform boat = _boats != null ? _boats.GetBoatByIndex(boatIndex) : BoatLocator.FindByIndex(boatIndex);
                if (boat == null)
                {
                    Plugin.Logger?.LogWarning("[Handover] Cannot freeze missing boat #" + boatIndex);
                    continue;
                }

                var paid = CaptureOutgoingPaidShipyardFinal(freeze, boatIndex, boat);
                float[] committedPreviewRopes = null;
                bool preservePierPreview = ShouldPreservePierPreviewOnFreeze(freeze, paid != null) &&
                    !ShipyardSync.HasPendingPaidShipyardProjection(boatIndex) &&
                    ShipyardSync.TryGetLocalPierPreviewRopeLengths(boatIndex, out committedPreviewRopes);
                // Closing a valid preview schedules two rebuild frames. Before
                // capturing Final, resolve any queued exact holder payment on this body.
                if (preservePierPreview)
                {
                    _continuingPierPreviewBoats.Add(boatIndex);
                }
                else
                {
                    _continuingPierPreviewBoats.Remove(boatIndex);
                    if (!ShipyardSync.CloseForHandover(boatIndex))
                    {
                        Plugin.Logger?.LogWarning("[Handover] Shipyard not released for boat #" + boatIndex +
                            "; waiting for server fallback");
                        continue;
                    }
                }
                bool paidCutReady = ShipyardSync.PreparePaidShipyardCutForFinal(boatIndex, boat);
                uint generation = BoatGenerationBook.Session.Get(boatIndex);
                bool needsPaidFinal = !paidCutReady || (paid != null && generation < paid.Generation);
                if (needsPaidFinal && paid == null)
                {
                    Plugin.Logger?.LogWarning("[Handover] Paid shipyard cut not ready for boat #" + boatIndex +
                        "; waiting for the scoped source retry.");
                    continue;
                }
                Vector3 realPos = CoordSpace.LocalToReal(boat.position);
                Quaternion rot = boat.rotation;
                Vector3 linVel = Vector3.zero;
                Vector3 angVel = Vector3.zero;
                if (_boats != null && !_boats.FreezeForHandover(boatIndex, out realPos, out rot, out linVel, out angVel))
                    continue;
                if (!_frozenAtByBoat.ContainsKey(boatIndex))
                    _frozenAtByBoat[boatIndex] = SafeUnscaledTime();

                BubbleClientController.CaptureBoatSubsystems(
                    boat,
                    out float[] ropes,
                    out float rudderInput,
                    out bool wheelLocked,
                    out AnchorSnapshotDto anchor,
                    out BoatDamageDto damage,
                    includeAnchorPose: true);
                if (preservePierPreview && committedPreviewRopes != null)
                    ropes = (float[])committedPreviewRopes.Clone();
                // A paid repair clears flooding only when projecting a predecessor. The
                // current generation may already have taken fresh damage since the repair.
                bool projectingRepair = needsPaidFinal && paid.Repair && generation != paid.Generation;
                if (needsPaidFinal && (!MatchesOutgoingPaidShipyardFinal(paid, freeze, boatIndex, boat) ||
                    !ShipyardOrderWire.TryProjectOutgoingPaidFinal(generation, paid.Generation, paid.Repair, damage, out generation)))
                    continue; // never send a predecessor or a different body

                // A missing component on one Unity item must not strand a frozen hull.
                DeckItemPoseDto[] liveItems = Array.Empty<DeckItemPoseDto>();
                try
                {
                    if (ItemSync.Instance != null) liveItems = ItemSync.Instance.CaptureHandoverDeckItems(boat);
                }
                catch (Exception e)
                {
                    Plugin.Logger?.LogWarning("[Handover] Cannot capture deck of boat #" + boatIndex + ": " + e.Message);
                }

                var snapshot = new VesselHandoverSnapshotMsg
                {
                    HandoverId = freeze.HandoverId,
                    NewEpoch = freeze.NewEpoch,
                    BoatIndex = boatIndex,
                    Generation = generation,
                    Tick = serverTick,
                    RealPos = realPos,
                    Rot = rot,
                    LinearVel = linVel,
                    AngularVel = angVel,
                    RopeLengths = ropes,
                    RudderInput = rudderInput,
                    WheelLocked = wheelLocked,
                    Anchor = anchor,
                    Moorings = BubbleClientController.CaptureBoatMoorings(boatIndex, boat),
                    Damage = damage,
                    LiveItems = liveItems,
                };

                if (!projectingRepair) BoatDamageSync.CaptureFlooding(boat, snapshot);
                sendReliable(snapshot, DeliveryMethod.ReliableOrdered);
                Plugin.Logger?.LogInfo("[Handover] Froze boat #" + boatIndex +
                    " HandoverId=" + freeze.HandoverId + " NewEpoch=" + freeze.NewEpoch);
            }
        }

        private PaidShipyardFinal CaptureOutgoingPaidShipyardFinal(VesselHandoverFreezeMsg freeze, ushort boat,
            Transform hull)
        {
            _paidShipyardFinals.TryGetValue(boat, out var saved);
            if (saved != null && MatchesOutgoingPaidShipyardFinal(saved, freeze, boat, hull)) return saved;

            var dedicated = CoopBehaviour.Instance?.Dedicated;
            if (dedicated?.SupportsScopedAuthorityV1 != true ||
                (saved == null && _paidShipyardFinals.Count >= VesselHandoverFreezeMsg.MaxBoats) ||
                hull != BoatLocator.FindByIndex(boat) || !CoordSpace.Ready ||
                !ShipyardSync.TryGetOutgoingPaidShipyardCut(boat, out var reply, out var source))
                return null;

            // A truly new active source can have a second, legitimate transfer
            // before the previous witness expires. Its grant must be different;
            // a retry or replacement body cannot rearm the old source.
            if (saved != null && (!source.SupersedesPaidShipyardSource(saved.Source, saved.Generation) ||
                saved.Scope.Addresses(freeze, boat, dedicated.WorldEpoch))) return null;

            Rigidbody body = BoatSync.FindBody(hull);
            if (body == null) return null;
            var scope = new ShipyardOrderWire.OutgoingFinalScope(freeze, boat, reply.Epoch, Time.realtimeSinceStartup);
            if (!scope.Matches(freeze, boat, dedicated.WorldEpoch, Time.realtimeSinceStartup)) return null;
            var captured = new PaidShipyardFinal
            { Scope = scope, Source = source, Hull = hull, Body = body, Generation = reply.Generation, Repair = reply.Repair };
            _paidShipyardFinals[boat] = captured;
            return captured;
        }

        private void RetireOutgoingPaidShipyardFinal(LocalScopedVesselLease activated)
        {
            if (_paidShipyardFinals.TryGetValue(activated.Boat, out var saved) &&
                activated.SupersedesPaidShipyardSource(saved.Source, saved.Generation) &&
                _authority.TryGetActiveScopedLease(activated.Boat, out var live) && live.EqualsLease(activated))
                _paidShipyardFinals.Remove(activated.Boat);
        }

        private bool MatchesOutgoingPaidShipyardFinal(PaidShipyardFinal paid, VesselHandoverFreezeMsg freeze, ushort boat,
            Transform hull)
        {
            var dedicated = CoopBehaviour.Instance?.Dedicated;
            if (paid == null || dedicated?.SupportsScopedAuthorityV1 != true ||
                !paid.Scope.Matches(freeze, boat, dedicated.WorldEpoch, Time.realtimeSinceStartup) || !CoordSpace.Ready ||
                hull == null || paid.Hull != hull || hull != BoatLocator.FindByIndex(boat) ||
                paid.Body == null || paid.Body != BoatSync.FindBody(hull) ||
                _bubbles == null || !_bubbles.TryGetKnownVesselState(boat, out var state) || state?.VesselId != paid.Source.Vessel)
                return false;
            // Revocation is expected; a later active grant has its own source
            // and cannot be substituted for the captured outgoing transfer.
            return !_authority.TryGetActiveScopedLease(boat, out _) ||
                _authority.TryMatchPaidShipyardLease(paid.Source, paid.Generation, out _);
        }

        private static bool UsesDeckFence => Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsDeckHandoverFence == true;

        public void OnSnapshot(VesselHandoverSnapshotMsg snapshot, Action<INetMessage, DeliveryMethod> sendReliable)
        {
            QueueSnapshot(snapshot, sendReliable, null, null);
        }

        internal void OnScopedSnapshot(VesselHandoverSnapshotMsg snapshot, ScopedLease offer,
            Action<INetMessage, DeliveryMethod> sendReliable, Action lostProjection, PaidVesselProofWire.Offer paid = null)
        {
            if (!offer.MatchesSnapshot(snapshot) || !MatchesScopedRoute(offer) ||
                (paid != null && !paid.Cut.Lease.Equals(offer))) return;
            QueueSnapshot(snapshot, sendReliable, offer, lostProjection, paid);
        }

        private bool MatchesScopedRoute(ScopedLease offer) => _authority.ActiveBubbleId == offer.Bubble &&
            _authority.ActiveBubbleEpoch == offer.Epoch && _authority.IsScopedLeasePending(offer.Boat) &&
            _authority.CanApplyVesselHandover(offer.Boat, offer.Epoch);

        private void QueueSnapshot(VesselHandoverSnapshotMsg snapshot, Action<INetMessage, DeliveryMethod> sendReliable,
            ScopedLease? offer, Action lostProjection, PaidVesselProofWire.Offer paid = null)
        {
            if (snapshot == null || sendReliable == null) return;
            if (!_authority.CanApplyVesselHandover(snapshot.BoatIndex, snapshot.NewEpoch) ||
                ((UsesDeckFence || paid != null) && _bubbles?.IsHandoverAwaitingSnapshot(snapshot.BoatIndex) != true))
                return;

            // Older senders can omit the generation. Pin those poses to the current
            // layout at receipt; they must never survive a subsequent refit.
            uint generation = snapshot.Generation != 0u
                ? snapshot.Generation : BoatGenerationBook.Session.Get(snapshot.BoatIndex);
            if (BoatGenerationBook.Session.Compare(snapshot.BoatIndex, generation) == GenerationOrder.Past)
                return;

            // Duplicate delivery must not extend an existing wait indefinitely.
            for (int i = 0; i < _pendingTakeovers.Count; i++)
            {
                var old = _pendingTakeovers[i];
                if (old.Snapshot.BoatIndex != snapshot.BoatIndex) continue;
                if (old.BubbleId == _authority.ActiveBubbleId &&
                    (old.Snapshot.NewEpoch > snapshot.NewEpoch ||
                     (old.Snapshot.NewEpoch == snapshot.NewEpoch && old.Snapshot.HandoverId == snapshot.HandoverId &&
                      old.Generation == generation)))
                {
                    if (offer.HasValue && old.ScopedOffer.HasValue && old.ScopedOffer.Value.Equals(offer.Value) &&
                        old.CommitSent && !old.ScopedGrant)
                    {
                        if (old.Paid == null && paid == null && RigReadyForHandover(old, old.ReconciledBoat, false))
                            sendReliable(ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, offer.Value), DeliveryMethod.ReliableOrdered);
                        else if (old.Paid?.Offer.Same(paid) == true && old.LastPaidCheckpoint != null &&
                            PaidBodyStillCurrent(old, old.ReconciledBoat, old.StagedScopedBody) &&
                            RigReadyForHandover(old, old.ReconciledBoat, false))
                            sendReliable(old.LastPaidCheckpoint, DeliveryMethod.ReliableOrdered);
                    }
                    return;
                }
                _pendingTakeovers.RemoveAt(i);
                break;
            }
            _bubbles?.NotifyHandoverSnapshot(snapshot.BoatIndex);
            _pendingTakeovers.Add(new PendingTakeover
            {
                Snapshot = snapshot,
                Send = sendReliable,
                BubbleId = _authority.ActiveBubbleId,
                Generation = generation,
                WaitElapsed = 0f,
                ScopedOffer = offer,
                Paid = paid == null ? null : new PaidVesselClientProof(paid),
                LostScopedProjection = lostProjection,
            });
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void ExpireOutgoingPaidShipyardFinals()
        {
            float now = Time.realtimeSinceStartup;
            List<ushort> expired = null;
            foreach (var entry in _paidShipyardFinals)
                if (now >= entry.Value.Scope.ExpiresAt)
                    (expired ??= new List<ushort>()).Add(entry.Key);
            if (expired != null)
                foreach (ushort boat in expired) _paidShipyardFinals.Remove(boat);
        }

        public void Tick(float dt, long serverTick)
        {
            if (_paidShipyardFinals.Count != 0) ExpireOutgoingPaidShipyardFinals();
            if (_pendingTakeovers.Count == 0) return;

            for (int i = _pendingTakeovers.Count - 1; i >= 0; i--)
            {
                if (i >= _pendingTakeovers.Count) break; // A lost projection can tear down the session.
                PendingTakeover item = _pendingTakeovers[i];
                ushort boatIndex = item.Snapshot.BoatIndex;
                if (item.BubbleId != _authority.ActiveBubbleId ||
                    (UsesDeckFence && _bubbles?.IsHandoverAwaitingSnapshot(boatIndex) != true) ||
                    !_authority.CanApplyVesselHandover(boatIndex, item.Snapshot.NewEpoch) ||
                    (item.ScopedOffer.HasValue && !MatchesScopedRoute(item.ScopedOffer.Value)) ||
                    BoatGenerationBook.Session.Compare(boatIndex, item.Generation) == GenerationOrder.Past)
                {
                    _pendingTakeovers.RemoveAt(i);
                    continue;
                }
                TickInWorld(i, item, boatIndex, dt, serverTick);
            }
        }

        private bool ShipyardProofExpected(ushort boat)
        {
            return _bubbles != null && _bubbles.TryGetKnownVesselState(boat, out var state) && state != null &&
                DynamicBoatCloneManager.RequiresShipyardProof(state.HasCustomRig, state.ModRig);
        }

        private bool RigReadyForHandover(PendingTakeover item, Transform hull, bool repair)
        {
            if (_bubbles == null || !_bubbles.TryGetKnownVesselState(item.Snapshot.BoatIndex, out var manifest) || manifest == null)
                return !item.ScopedOffer.HasValue && !UsesDeckFence; // Older offers need not carry a manifest.
            if (!DynamicBoatCloneManager.RequiresShipyardProof(manifest.HasCustomRig, manifest.ModRig)) return true;
            return manifest.Generation == item.Generation &&
                (!item.ScopedOffer.HasValue || item.ScopedOffer.Value.Vessel == manifest.VesselId) &&
                DynamicBoatCloneManager.RigReadyForAuthority(manifest, hull, repair);
        }

        // Keep native scene and Unity clock calls out of the route/layout invalidation path.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void TickInWorld(int i, PendingTakeover item, ushort boatIndex, float dt, long serverTick)
        {
            if (!GameState.playing || GameState.currentlyLoading || !CoordSpace.Ready)
                return;
            if (GameState.recovering || GameState.loadingScenes > 0 || VesselRelocationRunner.IsRelocatingBoat(boatIndex))
            {
                if (item.ScopedGrant) item.ScopedGrantedAt = Time.unscaledTime;
                return;
            }
            item.WaitElapsed += dt;
            if (item.ScopedGrant)
            {
                TryActivateScopedLease(i, item);
                return;
            }
            if (item.CommitSent)
            {
                if (item.Paid != null && !PaidBodyStillCurrent(item, item.ReconciledBoat, item.StagedScopedBody))
                {
                    _pendingTakeovers.RemoveAt(i);
                    item.LostScopedProjection?.Invoke();
                }
                return;
            }
            if (Time.unscaledTime < item.RetryAt) return;
            item.RetryAt = Time.unscaledTime + (item.WaitReports != 0 ? 1f : 0.25f);

            bool preservePierPreview = item.ScopedOffer.HasValue && item.Paid == null &&
                !ShipyardProofExpected(boatIndex) && _continuingPierPreviewBoats.Contains(boatIndex) && ShipyardSync.IsLocalPierPreview(boatIndex);
            bool closed = preservePierPreview || ShipyardSync.CloseForHandover(boatIndex);
            // Closing the editor can install a deferred refit synchronously.
            GenerationOrder order = BoatGenerationBook.Session.Compare(boatIndex, item.Generation);
            if (order == GenerationOrder.Past)
            {
                _pendingTakeovers.RemoveAt(i);
                return;
            }
            Transform boat = item.ScopedOffer.HasValue ? BoatLocator.FindByIndex(boatIndex) :
                _boats != null ? _boats.GetBoatByIndex(boatIndex) : BoatLocator.FindByIndex(boatIndex);
            var items = ItemSync.Instance;
            bool strict = UsesDeckFence || item.Paid != null;
            bool grace = item.WaitElapsed < MaxItemsWaitSec;
            // Preserve short-circuit order. Staging and cargo checks can change the scene.
            string wait = null;
            if (!closed) wait = "hull shipyard still open";
            else if (!preservePierPreview && ShipyardSync.Suspended(boatIndex)) wait = "hull shipyard suspended";
            else if (order != GenerationOrder.Current && !ShipyardProofExpected(boatIndex)) wait = "hull generation";
            else if (boat == null) wait = "hull missing";
            else if (strict && BoatSync.FindBody(boat) == null) wait = "hull rigidbody";
            else if (item.ScopedOffer.HasValue && !EnsureStagingHold(boatIndex, boat)) wait = "hull staging hold";
            else if (!RigReadyForHandover(item, boat, true)) wait = "complete shipyard rig";
            else if (BoatGenerationBook.Session.Compare(boatIndex, item.Generation) != GenerationOrder.Current) wait = "hull generation";
            else if ((strict || grace) && BoatSync.WaitingForCargo(boat)) wait = "hull cargo unpack";
            else if (strict)
            {
                if (items == null) wait = "reconcile missing ItemSync";
                else if (item.ReconciledBoat != boat)
                {
                    if (_bubbles == null || !_bubbles.TryGetKnownVesselState(boatIndex, out var manifest) || manifest == null)
                        wait = "reconcile missing manifest";
                    else if (manifest.Generation != item.Generation) wait = "reconcile manifest generation";
                    else if (items.ReconcileHandoverDeck(boatIndex, boat, manifest.DeckItems, item.Snapshot.LiveItems,
                        out item.ReconciledDeck, out var reason))
                    {
                        item.ReconciledBoat = boat;
                        item.NextReconcileRetryAt = Time.unscaledTime + 2f;
                    }
                    else wait = "reconcile " + reason;
                }
                if (wait == null && !items.HandoverDeckReady(boat, item.Snapshot.LiveItems, item.ReconciledDeck, out var failure))
                {
                    wait = "deck-ready " + failure;
                    // Selectively retry deck reconciliation when cached evidence becomes stale,
                    // without mutating an already-applied paid body and forcing re-staging afterwards.
                    if (item.Paid?.HasAppliedBody != true && Time.unscaledTime >= item.NextReconcileRetryAt)
                    {
                        item.NextReconcileRetryAt = Time.unscaledTime + 2f;
                        item.ReconciledBoat = null;
                        item.StagedScopedBody = null;
                    }
                }
            }
            if (wait != null)
            {
                if (!strict && !grace)
                    _pendingTakeovers.RemoveAt(i); // Legacy servers expire rather than renew the proposal.
                else ReportWait(item, wait);
                return;
            }

            if (item.ScopedOffer.HasValue)
            {
                var offer = item.ScopedOffer.Value;
                Rigidbody body = BoatSync.FindBody(boat);
                if (body == null || _bubbles == null || !_bubbles.TryGetKnownVesselState(boatIndex, out var current) ||
                    current == null || current.VesselId != offer.Vessel || current.Generation != offer.Generation)
                {
                    ReportWait(item, "hull scoped vessel or generation");
                    return;
                }
                if (item.StagedScopedBody != body)
                {
                    if (item.Paid?.HasAppliedBody == true)
                    {
                        _pendingTakeovers.RemoveAt(i);
                        item.LostScopedProjection?.Invoke(); // A different Unity body must receive a fresh cut.
                        return;
                    }
                    if (!ApplyTakeover(item.Snapshot, boat, out var failure, staged: true, preservePierPreview: preservePierPreview) ||
                        BoatSync.FindBody(boat) != body || !body.isKinematic)
                    {
                        ReportWait(item, failure ?? "hull staging body changed");
                        return;
                    }
                    item.StagedScopedBody = body;
                }
                else if (!body.isKinematic)
                {
                    ReportWait(item, "hull lost kinematic hold");
                    return;
                }
                if (!RigReadyForHandover(item, boat, false))
                {
                    ReportWait(item, "changed staged shipyard rig");
                    return;
                }
                var native = SailwindCoop.Runtime.CoopBehaviour.Instance?.Dedicated;
                if (native != null && !native.NativeLampBoatReadyForGrant(boatIndex))
                {
                    ReportWait(item, "native lamp projection");
                    return;
                }
                if (item.Paid != null)
                {
                    TickStagedPaidProof(item, boat, body, offer, serverTick);
                    return; // Never send ordinary LeaseReady as paid body evidence.
                }
                item.CommitSent = true;
                item.Send(ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, offer), DeliveryMethod.ReliableOrdered);
                return;
            }

            if (ApplyTakeover(item.Snapshot, boat, out var applyFailure))
            {
                item.CommitSent = true;
                item.Send(new VesselHandoverCommitMsg
                {
                    HandoverId = item.Snapshot.HandoverId,
                    NewEpoch = item.Snapshot.NewEpoch,
                    BoatIndex = boatIndex,
                    EngagedAtTick = serverTick,
                }, DeliveryMethod.ReliableOrdered);
                if (!strict) FinishDeckTakeover(i, item.Snapshot);
                Plugin.Logger?.LogInfo("[Handover] Promotion staged for boat #" + boatIndex +
                    " HandoverId=" + item.Snapshot.HandoverId + " Epoch=" + item.Snapshot.NewEpoch);
            }
            else ReportWait(item, applyFailure);
        }

        private static void ReportWait(PendingTakeover item, string reason)
        {
            // A later gate can block after the first one clears. Name each new blocker, but never flood the log.
            if (item.WaitElapsed < MaxItemsWaitSec || item.WaitReports >= MaxWaitReports || item.ReportedWait == reason) return;
            item.WaitReports++;
            item.ReportedWait = reason;
            Plugin.Logger?.LogWarning("[Handover] Still waiting for authoritative hull and deck of boat #" +
                item.Snapshot.BoatIndex + " (" + reason + "; Transfer=" + item.Snapshot.HandoverId +
                " Gen=" + item.Generation + "); item simulation remains frozen.");
        }

        private bool EnsureStagingHold(ushort index, Transform hull)
        {
            if (_boats == null || !_authority.IsScopedLeasePending(index)) return false;
            var body = BoatSync.FindBody(hull);
            if (body == null) return false;
            var holds = VesselBodyHoldTable.Instance;
            if (holds.IsPinnedForStaging(body, index) && _boats.GetBoatByIndex(index) == hull &&
                _boats.DrivesBody(body)) return true;

            // Assignment can precede the hull or its Rigidbody. Rebind the actual
            // BoatSync owner before asking BoatLocalItems to unpack at distance.
            if (_boats.GetBoatByIndex(index) != hull || !_boats.DrivesBody(body))
                _boats.DisengageSlave(index);
            return _boats.FreezeForHandover(index, out _, out _, out _, out _) &&
                _boats.GetBoatByIndex(index) == hull && BoatSync.FindBody(hull) == body &&
                holds.IsPinnedForStaging(body, index);
        }

        public void OnCommit(VesselHandoverCommitMsg commit)
        {
            if (commit == null || !_authority.CanApplyVesselHandover(commit.BoatIndex, commit.NewEpoch)) return;
            for (int i = _pendingTakeovers.Count - 1; i >= 0; i--)
            {
                var item = _pendingTakeovers[i];
                var snapshot = item.Snapshot;
                if (snapshot.BoatIndex != commit.BoatIndex) continue;
                if (!item.CommitSent || item.BubbleId != _authority.ActiveBubbleId ||
                    snapshot.HandoverId != commit.HandoverId || snapshot.NewEpoch != commit.NewEpoch ||
                    BoatGenerationBook.Session.Compare(commit.BoatIndex, item.Generation) != GenerationOrder.Current) return;
                FinishDeckTakeover(i, snapshot);
                Plugin.Logger?.LogInfo("[Handover] Committed boat #" + commit.BoatIndex +
                    " HandoverId=" + commit.HandoverId + " Epoch=" + commit.NewEpoch);
                return;
            }
        }

        private void FinishDeckTakeover(int pendingIndex, VesselHandoverSnapshotMsg snapshot)
        {
            _continuingPierPreviewBoats.Remove(snapshot.BoatIndex);
            _frozenAtByBoat.Remove(snapshot.BoatIndex);
            _pendingTakeovers.RemoveAt(pendingIndex);
            _bubbles?.NotifyHandoverPromoted(snapshot.BoatIndex);
            Transform boat = _boats != null ? _boats.GetBoatByIndex(snapshot.BoatIndex) :
                BoatLocator.FindByIndex(snapshot.BoatIndex);
            ItemSync.Instance?.ReleaseHandoverDeckItems(boat, snapshot.LiveItems);
        }

        internal bool NoteScopedGrant(ScopedLease grant)
        {
            if (!MatchesScopedRoute(grant)) return false;
            foreach (var item in _pendingTakeovers)
            {
                if (!item.CommitSent || !item.ScopedOffer.HasValue || !item.ScopedOffer.Value.Equals(grant)) continue;
                if (item.Paid != null && !PaidBodyStillCurrent(item, item.ReconciledBoat, item.StagedScopedBody))
                    continue;
                if (!item.ScopedGrant) item.ScopedGrantedAt = Time.unscaledTime;
                item.ScopedGrant = true;
                return true;
            }
            return false;
        }

        private void TryActivateScopedLease(int pendingIndex, PendingTakeover item)
        {
            var offer = item.ScopedOffer.Value;
            var boat = _boats?.GetBoatByIndex(offer.Boat);
            bool preservePierPreview = item.Paid == null &&
                !ShipyardProofExpected(offer.Boat) && _continuingPierPreviewBoats.Contains(offer.Boat) && ShipyardSync.IsLocalPierPreview(offer.Boat);
            if (MatchesScopedRoute(offer) && boat != null && boat == item.ReconciledBoat &&
                BoatGenerationBook.Session.Compare(offer.Boat, offer.Generation) == GenerationOrder.Current &&
                _bubbles != null && _bubbles.TryGetKnownVesselState(offer.Boat, out var manifest) &&
                manifest.VesselId == offer.Vessel && manifest.Generation == offer.Generation &&
                item.StagedScopedBody != null && BoatSync.FindBody(boat) == item.StagedScopedBody &&
                (item.Paid == null || PaidBodyStillCurrent(item, boat, item.StagedScopedBody)) &&
                (preservePierPreview || !ShipyardSync.Suspended(offer.Boat)) && boat == BoatLocator.FindByIndex(offer.Boat) &&
                VesselBodyHoldTable.Instance.IsPinnedForStaging(item.StagedScopedBody, offer.Boat) &&
                !BoatSync.WaitingForCargo(boat) && Time.unscaledTime >= item.NextGrantedRigCheck &&
                RigReadyForHandover(item, boat, false))
            {
                var snap = item.Snapshot;
                if (_boats.TryPromoteScopedHandover(offer.Boat, boat, item.StagedScopedBody, snap, holdPierPreview: preservePierPreview))
                {
                    int heldMs = ComputeHeldMs(offer.Boat, item.WaitElapsed);
                    var activated = new LocalScopedVesselLease(offer.Vessel, offer.Boat,
                        offer.Generation, offer.Bubble, offer.Epoch, offer.Transfer, offer.SampleTick);
                    _authority.RecordActivatedScopedLease(activated);
                    RetireOutgoingPaidShipyardFinal(activated);
                    ApplyTakeoverMoorings(snap, boat);
                    FinishDeckTakeover(pendingIndex, snap);
                    _bubbles?.Lifecycle.NotifyLeaseActivated(offer.Boat, offer.Bubble, offer.Epoch, _authority.LocalNetId);
                    Plugin.Logger?.LogInfo("[Handover] Activated scoped controls for boat #" + offer.Boat +
                        " Transfer=" + offer.Transfer + " Epoch=" + offer.Epoch + " Generation=" + offer.Generation +
                        " HeldMs=" + heldMs);
                    SailwindCoop.ModApi.ModApiRuntime.OnDedicatedScopedVesselActivated(_authority, activated);
                    return;
                }
            }

            if (Time.unscaledTime >= item.NextGrantedRigCheck)
                item.NextGrantedRigCheck = Time.unscaledTime + 0.25f;
            // Never enable a replacement Unity object from an already-issued
            // grant. Failure leaves this lease frozen and backs out of the session.
            if (Time.unscaledTime - item.ScopedGrantedAt >= MaxItemsWaitSec)
            {
                _pendingTakeovers.RemoveAt(pendingIndex);
                item.LostScopedProjection?.Invoke();
            }
        }

        private bool ApplyTakeover(VesselHandoverSnapshotMsg snap, Transform boat, out string reason, bool staged = false,
            bool preservePierPreview = false)
        {
            reason = "hull pose";
            if (staged)
            {
                if (_boats == null || !_boats.StageScopedHandoverPose(snap.BoatIndex, snap)) return false;
            }
            else if (_boats != null && !_boats.PromoteToDynamicLeader(snap.BoatIndex, snap.RealPos, snap.Rot, snap.LinearVel, snap.AngularVel))
                return false;
            if (!preservePierPreview)
                BubbleClientController.ApplyBoatSubsystems(boat, snap.RopeLengths, snap.RudderInput, snap.WheelLocked, snap.Anchor, snap.Damage, staged: staged, live: snap);
            try
            {
                if (ItemSync.Instance?.ApplyHandoverDeckItems(boat, snap.LiveItems, out reason) == false && UsesDeckFence)
                    return false;
            }
            catch (Exception e)
            {
                reason = "apply deck " + e.Message;
                return false;
            }
            reason = null;
            if (!staged)
                AnchorSync.Instance?.InvalidateHull(snap.BoatIndex);
            BoatDamageSync.Instance?.InvalidateHull(snap.BoatIndex);
            ControlsSync.Instance?.InvalidateHull(snap.BoatIndex);
            if (!staged)
                ApplyTakeoverMoorings(snap, boat);

            return true;
        }

        private void ApplyTakeoverMoorings(VesselHandoverSnapshotMsg snap, Transform boat)
        {
            MooringSync.Instance?.InvalidateHull(snap.BoatIndex);
            MooringSync.Instance?.ApplyHandoverMoorings(snap.BoatIndex, snap.Moorings);
            if (_bubbles != null && _bubbles.TryGetKnownVesselState(snap.BoatIndex, out VesselManifestDto manifest) &&
                manifest != null && manifest.NeedsInitialDockMooring)
            {
                Vector3 delta = snap.RealPos - manifest.RealPos;
                bool atManifestBerth = delta.x * delta.x + delta.z * delta.z <= 9f;
                bool unmooredAndStill = (snap.Moorings == null || snap.Moorings.Length == 0) &&
                    snap.Anchor?.Set != true && snap.LinearVel.sqrMagnitude <= 1f;
                if (unmooredAndStill && atManifestBerth)
                {
                    _bubbles.RecordInitialDockAttempt(snap.BoatIndex,
                        MooringSync.Instance?.ApplyInitialStarterDockMooring(snap.BoatIndex, boat, manifest.RealPos) == true);
                }
                else
                {
                    _bubbles.ClearNeedsInitialDockMooring(snap.BoatIndex);
                }
            }
        }

        internal bool HasPendingVesselHandover => _pendingTakeovers.Count != 0;

        internal bool HasRetainedSnapshot(ushort boatIndex)
        {
            foreach (var item in _pendingTakeovers)
                if (item.Snapshot.BoatIndex == boatIndex && item.BubbleId == _authority.ActiveBubbleId &&
                    _authority.CanApplyVesselHandover(boatIndex, item.Snapshot.NewEpoch)) return true;
            return false;
        }

        public bool IsHandoverAwaitingSnapshot(ushort boatIndex)
        {
            if (_bubbles != null && _bubbles.IsHandoverAwaitingSnapshot(boatIndex))
                return true;
            for (int i = 0; i < _pendingTakeovers.Count; i++)
            {
                if (_pendingTakeovers[i].Snapshot != null && _pendingTakeovers[i].Snapshot.BoatIndex == boatIndex)
                    return true;
            }
            return false;
        }

        private static float SafeUnscaledTime()
        {
            try { return Time.unscaledTime; }
            catch { return 0f; }
        }

        private int ComputeHeldMs(ushort boat, float waitElapsed)
        {
            float heldSec = Math.Max(0f, waitElapsed);
            float now = SafeUnscaledTime();
            if (now > 0f)
            {
                if (_frozenAtByBoat.TryGetValue(boat, out float frozenAt) && frozenAt > 0f)
                    heldSec = Math.Max(heldSec, now - frozenAt);
                if (_bubbles != null && _bubbles.TryGetHandoverHoldStartedAt(boat, out float assignedAt) && assignedAt > 0f)
                    heldSec = Math.Max(heldSec, now - assignedAt);
            }
            return (int)Math.Round(heldSec * 1000f);
        }

        internal void ClearFrozenTimestamp(ushort boatIndex) => _frozenAtByBoat.Remove(boatIndex);

        internal void CancelVessel(ushort boatIndex)
        {
            _paidShipyardFinals.Remove(boatIndex);
            _continuingPierPreviewBoats.Remove(boatIndex);
            _frozenAtByBoat.Remove(boatIndex);
            _pendingTakeovers.RemoveAll(item => item.Snapshot.BoatIndex == boatIndex);
            _bubbles?.NotifyHandoverCommitted(boatIndex);
        }

        public void Clear()
        {
            _paidShipyardFinals.Clear();
            _continuingPierPreviewBoats.Clear();
            _frozenAtByBoat.Clear();
            _pendingTakeovers.Clear();
        }
    }
}
