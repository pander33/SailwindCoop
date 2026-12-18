using System;
using System.Security.Cryptography;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class OfficeStateSync
    {
        private Guid _wageRequest, _wageTicket;
        private byte[] _wageBasis;
        private OfficeWagesRequest _wageRequestDebt, _wageStageDebt;
        private float _wageRetryAt;
        private int? _officeMidnight;

        internal bool OfficeWagesPending => _wageTicket != Guid.Empty;

        internal bool DeferOfficeMidnight(int day)
        {
            if (!OfficeWagesPending) return false;
            _officeMidnight = day;
            return true;
        }

        private string RequestOfficeWageReceipt(OfficeWagesRequest debt)
        {
            if (_wageRequest != Guid.Empty) return "A clerk payment is awaiting server confirmation.";
            var request = Guid.NewGuid();
            if (!SessionGateway.SendOfficeWages(OfficeWagesReceipt.Request(request, debt)))
                return "The server is not ready to pay the clerk.";
            _wageRequest = request;
            _wageRequestDebt = debt;
            _wageRetryAt = Time.unscaledTime + 10f;
            return "Clerk payment requested.";
        }

        private void TickWageReceipts()
        {
            if (_wageRequest != Guid.Empty && Time.unscaledTime >= _wageRetryAt)
            {
                // Retry the same id, not a new payment. A lost acknowledgement is
                // recovered from the canonical receipt without running EO twice.
                _wageRetryAt = Time.unscaledTime + 10f;
                SessionGateway.SendOfficeWages(OfficeWagesReceipt.Request(_wageRequest, _wageRequestDebt));
            }
            if (_wageTicket == Guid.Empty && _officeMidnight.HasValue &&
                SessionGateway.IsEconomyAuthority(_net) && GameState.playing && !GameState.currentlyLoading &&
                ApplyPending())
            {
                int midnight = _officeMidnight.Value;
                _officeMidnight = null;
                EconomyOverhaulCompat.ResumeOfficeMidnight(midnight);
            }
        }

        internal void ReceiveWagesReceipt(WorldAdminEnvelopeMsg msg, NetPeer peer)
        {
            if (!SessionGateway.IsDedicatedPlaying || !SessionGateway.IsServerPushInDedicated(_net, peer) ||
                !SessionGateway.HasRemoteModFeature(_net, OfficeWagesReceipt.Feature)) return;
            if (OfficeWagesReceipt.TryOrder(msg, out Guid ticket, out var debt))
            {
                if (!SessionGateway.IsEconomyAuthority(_net)) return;
                if (OfficeWagesPending) return; // the server serializes tickets
                if (!GameState.playing || GameState.currentlyLoading || !ApplyPending())
                {
                    SessionGateway.SendOfficeWages(OfficeWagesReceipt.Proposal(ticket, null, null));
                    return;
                }
                if (_officeMidnight.HasValue)
                {
                    int pendingMidnight = _officeMidnight.Value;
                    _officeMidnight = null;
                    EconomyOverhaulCompat.ResumeOfficeMidnight(pendingMidnight);
                }
                if (!EconomyOverhaulCompat.TryStageOfficeWages(debt, out var basis, out var after))
                {
                    SessionGateway.SendOfficeWages(OfficeWagesReceipt.Proposal(ticket, null, null));
                    return;
                }
                // A proposal cannot establish its own basis. The server captures
                // the canonical office at admission and compares it at commit.
                if (!Same(basis, _sent))
                {
                    PublishOfficeState();
                    SessionGateway.SendOfficeWages(OfficeWagesReceipt.Proposal(ticket, null, null));
                    return;
                }
                using var sha = SHA256.Create();
                if (SessionGateway.SendOfficeWages(OfficeWagesReceipt.Proposal(ticket, sha.ComputeHash(basis), after)))
                {
                    _wageTicket = ticket;
                    _wageBasis = basis;
                    _wageStageDebt = debt;
                }
                return;
            }
            if (!OfficeWagesReceipt.TryResult(msg, out Guid result, out byte status, out var state)) return;
            if (result == _wageRequest && state == null)
            {
                _wageRequest = Guid.Empty;
                NotificationUi.instance?.ShowNotification(status == OfficeWagesReceipt.Settled
                    ? "The clerk was paid from the office treasury."
                    : status == OfficeWagesReceipt.Busy ? "The office is busy. Try again."
                    : "The clerk payment was not accepted. Check the current debt and treasury.");
                return;
            }
            if (result != _wageTicket) return;
            var prior = _wageBasis;
            var wage = _wageStageDebt;
            var midnight = _officeMidnight;
            ClearWagePreview();
            if (!SessionGateway.IsEconomyAuthority(_net)) return;
            if (status == OfficeWagesReceipt.Settled && state != null)
            {
                _sent = state;
                // Office activity after staging is not part of the confirmed debt.
                // Keep those changes if the same fully funded native debt is still
                // payable locally (e.g. another office earned money from a trader).
                if (GameState.playing && !GameState.currentlyLoading &&
                    !Same(prior, Read()) && EconomyOverhaulCompat.PayOfficeWages(wage))
                    PublishOfficeState();
                else
                {
                    _pending = state;
                    if (GameState.playing && !GameState.currentlyLoading) ApplyPending();
                }
            }
            if (midnight.HasValue)
            {
                if (GameState.playing && !GameState.currentlyLoading && ApplyPending())
                    EconomyOverhaulCompat.ResumeOfficeMidnight(midnight.Value);
                else
                    _officeMidnight = midnight;
            }
        }

        private void ClearWagePreview()
        {
            _wageTicket = Guid.Empty;
            _wageBasis = null;
            _officeMidnight = null;
        }

        private void ClearWageReceipts()
        {
            _wageRequest = Guid.Empty;
            _wageRetryAt = 0f;
            ClearWagePreview();
        }
    }
}