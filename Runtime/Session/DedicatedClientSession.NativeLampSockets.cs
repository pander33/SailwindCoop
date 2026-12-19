using System;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private bool _nativeLampAdvertised, _nativeLampModeConfirmed, _nativeWallMode;
        private readonly NativeFittingProjection _nativeFittings = new NativeFittingProjection();
        // This is a separate release gate: pinned IL, isolated fixtures and
        // lamp acceptance alone cannot qualify the native wall hit pipeline.
        internal static readonly bool NativeWallUnityQualified = false;
        internal static bool NativeWallAdapterReady => NativeWallUnityQualified && ItemPatches.NativeWallHooksInstalled;
        internal bool UsesNativeWalls => UsesNativeLampSockets && _nativeWallMode && NativeWallAdapterReady;
        internal bool NeedsNativeEndpoint(uint item) => UsesNativeWalls && _nativeFittings.HasPending(item);
        internal bool TryGetNativeFitting(uint item, out NativeFittingSeed seed)
        {
            seed = default;
            return UsesNativeWalls && _nativeFittings.TryGet(item, out seed);
        }
        private uint _nativeLampBubble, _nativeLampEpoch;
        private readonly NativeLampSocketProjection _nativeLampProjection = new NativeLampSocketProjection();
        private readonly NativeLampLocalRequest _nativeLampLocalRequest = new NativeLampLocalRequest();

        internal bool UsesNativeLampSockets => SupportsScopedAuthorityV1 && _nativeLampAdvertised && _nativeLampModeConfirmed;

        // The vessel manifest is a deck list, not a fitting list. Its negative
        // reconciliation may run only once the current logical graph is known,
        // without waiting for any Unity endpoint or handover to finish.
        internal bool CanReconcileNativeFixtureDeck => !UsesNativeLampSockets ||
            _scopedJoin.IsValid && _authority.HasBubbleAssignment &&
            _nativeLampBubble == _authority.ActiveBubbleId && _nativeLampEpoch == _authority.ActiveBubbleEpoch &&
            _nativeLampProjection.HasCompleteLogicalCut && (!UsesNativeWalls || _nativeFittings.HasCompleteLogicalCut);

        internal bool GuardsNativeLampPlacement(uint item) =>
            UsesNativeLampSockets && (_nativeLampProjection.GuardsLegacyPlacement(item) ||
                UsesNativeWalls && _nativeFittings.Guards(item));

        internal bool RestageNativeLampLocalEviction(uint item) =>
            UsesNativeLampSockets && (_nativeLampProjection.RestageLocalEviction(item) |
                (UsesNativeWalls && _nativeFittings.Restage(item)));

        private void ResetNativeLampMode()
        {
            _nativeLampAdvertised = _nativeLampModeConfirmed = _nativeWallMode = false;
            _nativeFittings.Reset(default, 0, 0);
            _wallQuery = _wallHand = default; _wallPollAfter = _wallHandUntil = 0;
            _wallRequest = Guid.Empty;
            _nativeLampBubble = _nativeLampEpoch = 0;
            _nativeLampProjection.Reset(default, 0, 0);
            _nativeLampLocalRequest.Clear();
        }

        private bool TryNativeLampMode(BubbleControlEnvelopeMsg env, byte channel)
        {
            bool walls = NativeLampSocketWire.TryMode(env, fromServer: true, out var key, walls: true);
            if (!walls && !NativeLampSocketWire.TryMode(env, fromServer: true, out key)) return false;
            if (walls && !NativeWallAdapterReady || !_nativeLampAdvertised || !SupportsScopedAuthorityV1 ||
                !NativeLampClientQualification.CanAdvertise || channel != PeerExt.BulkStateChannel ||
                State != DedicatedClientState.LoadingBootstrap || !_scopedJoin.Equals(key))
            {
                EndLink("native-lamp-unqualified", "This world needs a verified native lamp build. No scene changes were accepted.");
                return true;
            }
            _nativeWallMode = walls;
            _nativeLampModeConfirmed = true;
            Send(NativeLampSocketWire.Mode(key, confirmed: true, walls: walls), DeliveryMethod.ReliableOrdered);
            return true;
        }

        private bool HandleNativeLampDelivery(BubbleControlEnvelopeMsg env)
        {
            if (!UsesNativeLampSockets || !_scopedJoin.IsValid) return false;
            uint bubble = _authority.ActiveBubbleId, epoch = _authority.ActiveBubbleEpoch;
            if (bubble == 0 || epoch == 0) return false;
            if (UsesNativeWalls && NativeWallWire.TryHand(env, true, out var recipient, out var hand))
            {
                if (_joinCommitted && _scopedJoin.Equals(recipient) && bubble == hand.Bubble && epoch == hand.Epoch &&
                    _wallQuery.Matches(hand.WithLifecycle(0)))
                {
                    _wallHand = hand;
                    _wallHandUntil = Time.unscaledTime + 2f;
                }
                return true;
            }
            if (UsesNativeWalls && NativeWallWire.TryEvidence(env, true, out var wallLease,
                out var wallActor, out var wallRequest, out var wallChange))
            {
                if (_joinCommitted && _authority.TryGetActiveScopedLease(wallLease.Boat, out var active) &&
                    NativeFittingProjection.MatchesLease(active, wallLease, _scopedJoin) &&
                    wallLease.Bubble == bubble && wallLease.Epoch == epoch &&
                    ItemSync.Instance?.WitnessNativeWall(wallChange, wallActor, wallRequest) == true)
                {
                    _nativeLampProjection.NoteWitness(wallLease.Boat, Time.unscaledTime);
                    Send(NativeWallWire.Evidence(false, wallLease, wallActor, wallRequest, wallChange), DeliveryMethod.ReliableOrdered);
                }
                return true;
            }
            if (NativeLampSocketWire.TryProbe(env, out var lease, out uint actor, out Guid request, out var change))
            {
                if (_joinCommitted && _authority.TryGetActiveScopedLease(lease.Boat, out var active) &&
                    NativeFittingProjection.MatchesLease(active, lease, _scopedJoin) &&
                    lease.Bubble == bubble && lease.Epoch == epoch &&
                    ItemSync.Instance?.WitnessNativeLampSocket(lease, actor, change) == true)
                {
                    _nativeLampProjection.NoteWitness(lease.Boat, Time.unscaledTime);
                    Send(NativeLampSocketWire.Witness(lease, actor, request, change), DeliveryMethod.ReliableOrdered);
                }
                return true;
            }
            if (NativeLampSocketWire.TryOutcome(env, _scopedJoin, applied: false, out var refused))
            {
                if (_wallRequest == refused) _wallRequest = Guid.Empty;
                if (_nativeLampLocalRequest.Refuse(refused)) Plugin.Logger?.LogInfo("[Dedicated] Native lamp fitting was not confirmed.");
                return true;
            }
            if (NativeLampSocketWire.TryOutcome(env, _scopedJoin, applied: true, out _))
                return true; // Receipt is not a replay of a historic native click.

            if (_nativeLampBubble != bubble || _nativeLampEpoch != epoch)
            {
                _nativeLampLocalRequest.Expire(_scopedJoin, bubble, epoch, Time.unscaledTime);
                _nativeLampBubble = bubble;
                _nativeLampEpoch = epoch;
                _nativeLampProjection.Reset(_scopedJoin, bubble, epoch);
                _nativeFittings.Reset(_scopedJoin, bubble, epoch);
                _wallRequest = Guid.Empty;
            }
            if (UsesNativeWalls && env.Payload != null && env.Payload.Length >= 2 &&
                (env.Payload[1] == (byte)NativeSocketPacketKind.FixtureSnapshot ||
                 env.Payload[1] == (byte)NativeSocketPacketKind.FixtureDelta))
            {
                if (!_nativeFittings.Stage(env, env.Payload[1] == (byte)NativeSocketPacketKind.FixtureSnapshot))
                {
                    EndLink("native-fixture-cut", "Native fitting evidence changed. Rejoin for a fresh view.");
                    return false;
                }
                return true;
            }
            bool snapshot = NativeLampSocketWire.TryDelivery(env, true, _scopedJoin, bubble, epoch,
                out ulong snapshotCut, out ushort part, out ushort parts, out _);
            if (!snapshot && !NativeLampSocketWire.TryDelivery(env, false, _scopedJoin, bubble, epoch,
                out _, out _, out _, out _))
                return true; // An already replaced scope must not cause another reset.
            var result = _nativeLampProjection.Receive(env, snapshot, out _);
            if (result == NativeSocketStageResult.NeedSnapshot ||
                snapshot && result == NativeSocketStageResult.Rejected && !_nativeLampProjection.HasCompleteLogicalCut)
                EndLink("native-lamp-scope-lost", "Native fitting changes could not catch up. Rejoin to recover.");
            bool staged = result == NativeSocketStageResult.Staged || result == NativeSocketStageResult.Duplicate;
            if (staged && !snapshot && UsesNativeWalls &&
                NativeLampSocketWire.TryDelivery(env, false, _scopedJoin, bubble, epoch, out _, out _, out _, out var changes))
                _nativeFittings.RetireLamp(changes[0]);
            if (staged && snapshot && part + 1 == parts && _nativeLampProjection.IsReady)
            {
                if (UsesNativeWalls && !_nativeFittings.Commit(snapshotCut, _nativeLampProjection.Bindings))
                {
                    EndLink("native-fixture-graph", "Native fitting endpoints could not be verified. Rejoin for a fresh view.");
                    return false;
                }
                Send(NativeLampSocketWire.BaselineApplied(_scopedJoin, bubble, epoch, snapshotCut), DeliveryMethod.ReliableOrdered);
            }
            return staged;
        }

        internal void PumpNativeLampProjection()
        {
            if (!UsesNativeLampSockets || !_joinCommitted) return;
            if (_nativeLampLocalRequest.Expire(_scopedJoin, _authority.ActiveBubbleId, _authority.ActiveBubbleEpoch, Time.unscaledTime))
                Plugin.Logger?.LogInfo("[Dedicated] Native fitting result no longer belongs to the current hand scope.");
            if (_nativeLampBubble != _authority.ActiveBubbleId || _nativeLampEpoch != _authority.ActiveBubbleEpoch ||
                ItemSync.Instance == null) return;
            var items = ItemSync.Instance;
            if (UsesNativeWalls && !_nativeFittings.Pump(items.ProjectNativeFitting, Time.unscaledTime))
            {
                EndLink("native-fitting-replaced", "Native fitting identity changed or a pending release timed out. Rejoin for a fresh view.");
                return;
            }
            if (_nativeLampProjection.Tick(items.NativeLampChildReady, items.NativeLampParentReady, items.ProjectNativeLampSocket, Time.unscaledTime))
                EndLink("native-lamp-endpoint-lost", "A native fitting could not be restored. Rejoin for a fresh view.");
        }

        internal bool BlocksNativeFittingRefit(ushort boat, uint generation, bool localPayment)
        {
            if (!UsesNativeLampSockets) return false;
            if (!_joinCommitted || State != DedicatedClientState.Playing || boat == 0 || boat == BoatLocator.NoBoat ||
                generation == 0 || BoatGenerationBook.Session.Get(boat) != generation ||
                _nativeLampBubble != _authority.ActiveBubbleId || _nativeLampEpoch != _authority.ActiveBubbleEpoch ||
                _nativeLampProjection.BlocksRefit(boat) || UsesNativeWalls && _nativeFittings.BlocksRefit(boat))
                return true;
            if (_authority.IsBubbleLeader && (!_authority.TryGetActiveScopedLease(boat, out var lease) ||
                lease.Generation != generation)) return true;
            // A relayed order already has the server's mutually exclusive
            // reservation. Only a new local payment needs the in-flight fence.
            return localPayment && (_nativeLampLocalRequest.BlocksRefit(boat) ||
                WallActionPending && _wallIntent.Basis.Boat == boat ||
                _nativeLampProjection.WitnessPending(boat, Time.unscaledTime));
        }

        internal bool NativeLampBoatReadyForGrant(ushort boat)
        {
            if (!UsesNativeLampSockets) return true;
            return _nativeLampBubble == _authority.ActiveBubbleId && _nativeLampEpoch == _authority.ActiveBubbleEpoch &&
                (!_nativeWallMode || !_nativeFittings.Requires(boat)) && !_nativeLampProjection.NeedsNativeBoat(boat);
        }

        private NativeWallBasis _wallQuery, _wallHand;
        private float _wallPollAfter, _wallHandUntil;
        internal bool TryWallHand(ushort boat, int id, int prefab, uint revision, out NativeWallBasis basis)
        {
            basis = default;
            if (!UsesNativeWalls || !_joinCommitted || State != DedicatedClientState.Playing ||
                !_nativeFittings.IsReady || _nativeLampBubble != _authority.ActiveBubbleId ||
                _nativeLampEpoch != _authority.ActiveBubbleEpoch ||
                !Bubbles.TryGetKnownVesselState(boat, out var vessel) || vessel == null ||
                BoatGenerationBook.Session.Get(boat) != vessel.Generation) return false;
            var query = new NativeWallBasis(_scopedJoin.Session, _scopedJoin.WorldEpoch, vessel.VesselId,
                boat, vessel.Generation, _nativeLampBubble, _nativeLampEpoch, id, prefab, revision, 0);
            float now = Time.unscaledTime;
            if (now < _wallHandUntil && _wallHand.IsValid && _wallHand.WithLifecycle(0).Matches(query))
            {
                basis = _wallHand;
                return true;
            }
            if (now >= _wallPollAfter && query.HasIdentity)
            {
                _wallPollAfter = now + .5f;
                _wallQuery = query;
                Send(NativeWallWire.Hand(false, _scopedJoin, query), DeliveryMethod.ReliableOrdered);
            }
            return false;
        }

        internal bool WallActionPending => UsesNativeWalls && _wallRequest != Guid.Empty &&
            _wallIntent.Basis.Bubble == _authority.ActiveBubbleId && _wallIntent.Basis.Epoch == _authority.ActiveBubbleEpoch &&
            Time.unscaledTime < _wallUntil;

        private Guid _wallRequest;
        private NativeWallChange _wallIntent;
        private float _wallUntil;

        internal bool RequestNativeWall(NativeWallChange change)
        {
            var b = change.Basis;
            if (!UsesNativeWalls || !_joinCommitted || State != DedicatedClientState.Playing ||
                !_nativeFittings.IsReady || !NativeWallFacts.IsValid(change) ||
                b.Session != _scopedJoin.Session || b.World != _scopedJoin.WorldEpoch ||
                b.Bubble != _nativeLampBubble || b.Epoch != _nativeLampEpoch ||
                b.Bubble != _authority.ActiveBubbleId || b.Epoch != _authority.ActiveBubbleEpoch ||
                !Bubbles.TryGetKnownVesselState(b.Boat, out var vessel) || vessel.VesselId != b.Vessel ||
                vessel.Generation != b.Generation || BoatGenerationBook.Session.Get(b.Boat) != b.Generation ||
                _wallRequest != Guid.Empty && Time.unscaledTime < _wallUntil) return false;
            _wallRequest = Guid.NewGuid();
            _wallIntent = change;
            _wallUntil = Time.unscaledTime + 6f;
            _wallHand = _wallQuery = default;
            Send(NativeWallWire.Intent(_scopedJoin, _wallRequest, change), DeliveryMethod.ReliableOrdered);
            return true;
        }

        internal bool ConfirmsLocalWall(Guid request, NativeWallChange change) =>
            request != Guid.Empty && request == _wallRequest && Time.unscaledTime < _wallUntil &&
            NativeWallFacts.Equal(NativeWallFacts.Encode(_wallIntent), NativeWallFacts.Encode(change));

        internal bool HasWallAction(NativeFittingSeed seed)
        {
            var b = _wallIntent.Basis;
            return _wallRequest != Guid.Empty && Time.unscaledTime < _wallUntil &&
                b.Session == _scopedJoin.Session && b.World == _scopedJoin.WorldEpoch &&
                b.Bubble == _nativeLampBubble && b.Epoch == _nativeLampEpoch &&
                b.Vessel == seed.Vessel && b.Generation == seed.Generation && b.Boat == seed.Boat &&
                b.Item == seed.Item && b.Prefab == seed.Prefab && seed.Revision == b.Revision + 1 &&
                seed.Life == b.Lifecycle + 1 && seed.Pose.Matches(_wallIntent.Pose) &&
                (_wallIntent.Action == NativeWallAction.Place ? seed.Kind == NativeFittingKind.Wall :
                    seed.Kind == NativeFittingKind.Hand);
        }

        internal void NoteNativeWallProjected(NativeFittingSeed seed)
        {
            if (HasWallAction(seed)) _wallRequest = Guid.Empty;
        }

        internal bool RequestNativeLampSocket(NativeLampSocketAction action, uint item, uint hook, ushort boat)
        {
            if (!UsesNativeLampSockets || !_joinCommitted || State != DedicatedClientState.Playing ||
                !_nativeLampProjection.IsReady || _nativeLampBubble != _authority.ActiveBubbleId ||
                _nativeLampEpoch != _authority.ActiveBubbleEpoch ||
                !Bubbles.TryGetKnownVesselState(boat, out var vessel) ||
                BoatGenerationBook.Session.Get(boat) != vessel.Generation)
                return false;
            var intent = new NativeLampSocketIntent(_scopedJoin, Guid.NewGuid(), vessel.VesselId, action,
                boat, vessel.Generation, _nativeLampBubble, _nativeLampEpoch, item, hook);
            if (!_nativeLampLocalRequest.Start(intent, Time.unscaledTime)) return false;
            Send(NativeLampSocketWire.Intent(intent), DeliveryMethod.ReliableOrdered);
            return true;
        }

        internal bool TryGetNativeLampBinding(uint item, out NativeLampSocketBinding row)
        {
            row = default;
            return UsesNativeLampSockets && _nativeLampProjection.TryGet(item, out row);
        }

        internal bool HasNativeLampLocalAction(NativeLampSocketBinding row, NativeLampSocketAction action) =>
            _nativeLampLocalRequest.Matches(row, action, _scopedJoin, _authority.ActiveBubbleId, _authority.ActiveBubbleEpoch, Time.unscaledTime);

        internal void NoteNativeLampProjected(NativeLampSocketBinding row) =>
            _nativeLampLocalRequest.Complete(row, _scopedJoin, _authority.ActiveBubbleId, _authority.ActiveBubbleEpoch, Time.unscaledTime);
    }
}
