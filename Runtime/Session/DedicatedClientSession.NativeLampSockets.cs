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
        private bool _nativeLampAdvertised, _nativeLampModeConfirmed;
        private uint _nativeLampBubble, _nativeLampEpoch;
        private readonly NativeLampSocketProjection _nativeLampProjection = new NativeLampSocketProjection();
        private readonly NativeLampLocalRequest _nativeLampLocalRequest = new NativeLampLocalRequest();

        internal bool UsesNativeLampSockets => SupportsScopedAuthorityV1 && _nativeLampAdvertised && _nativeLampModeConfirmed;
        internal bool GuardsNativeLampPlacement(uint item) =>
            UsesNativeLampSockets && _nativeLampProjection.GuardsLegacyPlacement(item);

        internal bool RestageNativeLampLocalEviction(uint item) =>
            UsesNativeLampSockets && _nativeLampProjection.RestageLocalEviction(item);

        private void ResetNativeLampMode()
        {
            _nativeLampAdvertised = _nativeLampModeConfirmed = false;
            _nativeLampBubble = _nativeLampEpoch = 0;
            _nativeLampProjection.Reset(default, 0, 0);
            _nativeLampLocalRequest.Clear();
        }

        private bool TryNativeLampMode(BubbleControlEnvelopeMsg env, byte channel)
        {
            if (!NativeLampSocketWire.TryMode(env, fromServer: true, out var key)) return false;
            if (!_nativeLampAdvertised || !SupportsScopedAuthorityV1 ||
                !NativeLampClientQualification.CanAdvertise || channel != PeerExt.BulkStateChannel ||
                State != DedicatedClientState.LoadingBootstrap || !_scopedJoin.Equals(key))
            {
                EndLink("native-lamp-unqualified", "This world needs a verified native lamp build. No scene changes were accepted.");
                return true;
            }
            _nativeLampModeConfirmed = true;
            Send(NativeLampSocketWire.Mode(key, confirmed: true), DeliveryMethod.ReliableOrdered);
            return true;
        }

        private bool HandleNativeLampDelivery(BubbleControlEnvelopeMsg env)
        {
            if (!UsesNativeLampSockets || !_scopedJoin.IsValid) return false;
            uint bubble = _authority.ActiveBubbleId, epoch = _authority.ActiveBubbleEpoch;
            if (bubble == 0 || epoch == 0) return false;
            if (NativeLampSocketWire.TryProbe(env, out var lease, out uint actor, out Guid request, out var change))
            {
                if (_joinCommitted && _authority.TryGetActiveScopedLease(lease.Boat, out var active) && active.Equals(lease) &&
                    _scopedJoin.Equals(lease.Holder) && lease.Bubble == bubble && lease.Epoch == epoch &&
                    ItemSync.Instance?.WitnessNativeLampSocket(lease, actor, change) == true)
                    Send(NativeLampSocketWire.Witness(lease, actor, request, change), DeliveryMethod.ReliableOrdered);
                return true;
            }
            if (NativeLampSocketWire.TryOutcome(env, _scopedJoin, applied: false, out var refused))
            {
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
            }
            bool snapshot = NativeLampSocketWire.TryDelivery(env, true, _scopedJoin, bubble, epoch,
                out ulong snapshotCut, out ushort part, out ushort parts, out _);
            if (!snapshot && !NativeLampSocketWire.TryDelivery(env, false, _scopedJoin, bubble, epoch,
                out _, out _, out _, out _))
                return true; // An already replaced scope must not cause another reset.
            var result = _nativeLampProjection.Receive(env, snapshot, out _);
            if (result == NativeSocketStageResult.NeedSnapshot)
                EndLink("native-lamp-scope-lost", "Native fitting changes could not catch up. Rejoin to recover.");
            bool staged = result == NativeSocketStageResult.Staged || result == NativeSocketStageResult.Duplicate;
            if (staged && snapshot && part + 1 == parts && _nativeLampProjection.IsReady)
                Send(NativeLampSocketWire.BaselineApplied(_scopedJoin, bubble, epoch, snapshotCut), DeliveryMethod.ReliableOrdered);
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
            if (_nativeLampProjection.Tick(items.NativeLampChildReady, items.NativeLampParentReady, items.ProjectNativeLampSocket))
                EndLink("native-lamp-endpoint-lost", "A native fitting could not be restored. Rejoin for a fresh view.");
        }

        internal bool NativeLampBoatReadyForGrant(ushort boat)
        {
            if (!UsesNativeLampSockets) return true;
            return _nativeLampBubble == _authority.ActiveBubbleId && _nativeLampEpoch == _authority.ActiveBubbleEpoch &&
                !_nativeLampProjection.NeedsNativeBoat(boat);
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
