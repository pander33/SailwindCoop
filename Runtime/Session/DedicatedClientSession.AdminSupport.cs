using System;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;
using K = SailwindCoop.Net.AdminSupportWire.Kind;
using RK = SailwindCoop.Net.SupportReportWire.Kind;
using Ack = SailwindCoop.Net.SupportReportWire.AckCode;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        // Time without progress, not for the whole archive: a slow uplink may need minutes for 2 MB.
        // Below the server's 60 s idle limit.
        private const float SupportReportStallSec = 45f;

        private enum SupportReportPhase : byte { Idle, Collecting, SendingChunks, WaitingAck }

        private long _supportHelloTicket = long.MinValue;
        private int _supportHelloAttempts;
        private float _supportHelloAt;
        private readonly AdminSupportPresentation _supportPresentation = new AdminSupportPresentation();

        private SupportReportPhase _supportReportPhase;
        private Guid _supportReportId;
        private string _supportReportDesc = "";
        private byte[] _supportReportBytes;
        private int _supportReportOffset;
        private ushort _supportReportNextChunk;
        private ushort _supportReportTotalChunks;
        private float _supportReportDeadline;
        private long _supportReportJoinTicket = long.MinValue;
        private string _supportReportStatus = "";
        private int _supportReportSeq;
        private Guid _supportHistoryRequestId;
        private float _supportHistoryDeadline;
        private float _supportHistoryCooldownUntil;
        private long _supportHistoryJoinTicket = long.MinValue;
#if !THUNDERSTORE
        private sealed class SupportCollectSlot
        {
            internal SupportLogCollector.BundleResult Result;
            internal volatile bool Done;
        }
        private SupportCollectSlot _supportCollectSlot;
#endif

        internal bool SupportAvailable { get; private set; }
        internal bool SupportReportAvailable { get; private set; }
        internal bool SupportHistoryAvailable { get; private set; }
        internal bool SupportHasUnreadReply { get; private set; }
        internal bool SupportHistoryLoading { get; private set; }
        internal bool SupportHistoryLoaded { get; private set; }
        internal string SupportHistoryError { get; private set; } = "";
        internal SupportReportWire.HistoryTicket[] SupportHistoryTickets { get; private set; } = Array.Empty<SupportReportWire.HistoryTicket>();
        internal int SupportHistorySeq { get; private set; }
        internal int SupportReplyArrivalSeq { get; private set; }
        internal bool SupportHelpOpen => _supportPresentation.HelpOpen;
        internal bool SupportReportBusy => _supportReportPhase != SupportReportPhase.Idle;
        internal string SupportReportStatus => _supportReportStatus;
        internal int SupportReportSeq => _supportReportSeq;
        internal Guid SupportInvite => _supportPresentation.Invitation(Time.unscaledTime);
        internal string SupportInviteText => _supportPresentation.InvitationText(Time.unscaledTime);
        internal bool SupportInviteWaiting => _supportPresentation.WaitingForChoice(Time.unscaledTime);
        internal string SupportMessage => _supportPresentation.LastMessage;

        private void ResetAdminSupport()
        {
            _supportHelloTicket = long.MinValue;
            _supportHelloAt = 0;
            _supportHelloAttempts = 0;
            SupportAvailable = false;
            SupportReportAvailable = false;
            SupportHistoryAvailable = false;
            SupportHasUnreadReply = false;
            _supportPresentation.Reset();
            ResetSupportReportState();
            ResetSupportHistoryState();
            CoopBehaviour.Instance?.ClearAdminBanner();
        }

        private void ResetSupportHistoryState()
        {
            _supportHistoryRequestId = Guid.Empty;
            _supportHistoryDeadline = 0f;
            _supportHistoryCooldownUntil = 0f;
            _supportHistoryJoinTicket = long.MinValue;
            SupportHistoryLoading = false;
            SupportHistoryLoaded = false;
            SupportHistoryError = "";
            SupportHistoryTickets = Array.Empty<SupportReportWire.HistoryTicket>();
        }

        internal void MarkSupportRepliesRead() => SupportHasUnreadReply = false;

        internal bool RequestSupportHistory(bool bypassCooldown = false)
        {
            if (!SupportAvailable || !SupportHistoryAvailable || !HasPublishedWorldSession || !IsConnected ||
                _serverPeer?.ConnectionState != ConnectionState.Connected)
            {
                SupportHistoryLoading = false;
                SupportHistoryError = "Help history is not available right now.";
                SupportHistorySeq++;
                return false;
            }
            float now = Time.unscaledTime;
            if (SupportHistoryLoading && _supportHistoryRequestId != Guid.Empty && now < _supportHistoryDeadline)
                return true;
            if (!bypassCooldown && SupportHistoryLoaded && now < _supportHistoryCooldownUntil)
                return true;

            Guid reqId = Guid.NewGuid();
            var packet = SupportReportWire.PackHistoryRequest(reqId);
            if (!CanSendScopedMessage(packet))
            {
                SupportHistoryLoading = false;
                SupportHistoryError = "Could not request help history.";
                SupportHistorySeq++;
                return false;
            }
            _serverPeer.Send(Protocol.WriteShared(packet), PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);
            NetTrafficStats.RecordSend(packet.Type, packet.Payload.Length + 7);
            _supportHistoryRequestId = reqId;
            _supportHistoryJoinTicket = JoinTicket;
            _supportHistoryDeadline = now + 10f;
            _supportHistoryCooldownUntil = now + 1.2f;
            SupportHistoryLoading = true;
            SupportHistoryError = "";
            SupportHistorySeq++;
            return true;
        }

        private void ResetSupportReportState()
        {
            _supportReportPhase = SupportReportPhase.Idle;
            _supportReportId = Guid.Empty;
            _supportReportDesc = "";
            _supportReportBytes = null;
            _supportReportOffset = 0;
            _supportReportNextChunk = 0;
            _supportReportTotalChunks = 0;
            _supportReportDeadline = 0f;
            _supportReportJoinTicket = long.MinValue;
            _supportReportStatus = "";
#if !THUNDERSTORE
            _supportCollectSlot = null;
#endif
        }

        private void TickAdminSupport()
        {
            if (!SupportsAdminWorkbenchV1 || !HasPublishedWorldSession || !IsConnected) return;
            if (!SupportAvailable && _supportHelloAttempts < 3 && Time.realtimeSinceStartup >= _supportHelloAt)
            {
                // Probe via existing AWB1 query. Untouched older servers deny it without seeing a new envelope subtype.
                if (SendWorkbenchEnvelope(AdminSupportWire.Hello())) { _supportHelloTicket = JoinTicket; _supportHelloAttempts++; }
                _supportHelloAt = Time.realtimeSinceStartup + 2f;
            }
            float now = Time.unscaledTime;
            _supportPresentation.Expire(now);
            TickSupportReport(now);
            if (SupportHistoryLoading && (now >= _supportHistoryDeadline || _supportHistoryJoinTicket != JoinTicket))
            {
                SupportHistoryLoading = false;
                _supportHistoryRequestId = Guid.Empty;
                SupportHistoryError = "Help history request timed out. Try Refresh.";
                SupportHistorySeq++;
            }
        }

        internal bool SendSupport(K kind, Guid token = default)
        {
            if (!SupportAvailable || !HasPublishedWorldSession || !IsConnected ||
                _serverPeer?.ConnectionState != ConnectionState.Connected) return false;
            bool choice = kind == K.Accept || kind == K.Decline;
            if (choice)
            {
                if (token == Guid.Empty || token != SupportInvite || SupportInviteWaiting) return false;
            }
            else if ((kind != K.Help && kind != K.CancelHelp) || token != Guid.Empty) return false;
            var packet = AdminSupportWire.Pack(kind, token, "");
            if (!CanSendScopedMessage(packet)) return false;
            _serverPeer.Send(Protocol.WriteShared(packet), PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);
            NetTrafficStats.RecordSend(packet.Type, packet.Payload.Length + 7);
            if (choice) _supportPresentation.MarkChoiceSent(token, Time.unscaledTime);
            return true;
        }

        internal bool BeginSupportReport(CoopBehaviour coop, string rawDescription, out string error)
        {
            error = "";
            if (!SupportAvailable || !SupportReportAvailable || !HasPublishedWorldSession || !IsConnected ||
                _serverPeer?.ConnectionState != ConnectionState.Connected)
            {
                error = "Admin help is not available right now.";
                return false;
            }
            if (SupportHelpOpen)
            {
                error = "Help is already requested.";
                return false;
            }
            if (_supportReportPhase != SupportReportPhase.Idle)
            {
                error = "A help request is already being sent.";
                return false;
            }
            string desc = SupportReportWire.NormalizeDescription(rawDescription);
            if (!SupportReportWire.ValidDescription(desc))
            {
                error = "Please enter a plain-text description of your problem.";
                return false;
            }

            Guid id = Guid.NewGuid();
            _supportReportId = id;
            _supportReportDesc = desc;
            _supportReportBytes = null;
            _supportReportOffset = 0;
            _supportReportNextChunk = 0;
            _supportReportTotalChunks = 0;
            _supportReportJoinTicket = JoinTicket;
            // Full bounds the local log collection; Thunderstore has no collection and sends immediately.
            _supportReportDeadline = Time.unscaledTime + 30f;

#if !THUNDERSTORE
            var slot = new SupportCollectSlot();
            _supportCollectSlot = slot;
            _supportReportPhase = SupportReportPhase.Collecting;
            _supportReportStatus = "Collecting client logs...";
            SupportLogCollector.CollectAsync(coop, result =>
            {
                slot.Result = result;
                slot.Done = true;
            });
            return true;
#else
            _supportReportStatus = "Sending help request...";
            if (!SendSupportReportPacket(SupportReportWire.PackBegin(
                id, desc, Plugin.Edition, Plugin.Version, false, 0, null)))
            {
                ResetSupportReportState();
                error = "Could not send help request.";
                return false;
            }
            _supportReportPhase = SupportReportPhase.WaitingAck;
            return true;
#endif
        }

        private void TickSupportReport(float now)
        {
            if (_supportReportPhase == SupportReportPhase.Idle) return;
            if (!SupportAvailable || !HasPublishedWorldSession || !IsConnected ||
                _serverPeer?.ConnectionState != ConnectionState.Connected || _supportReportJoinTicket != JoinTicket)
            {
                ResetSupportReportState();
                return;
            }

            if (now >= _supportReportDeadline)
            {
                ResetSupportReportState();
                _supportReportSeq++;
                _supportReportStatus = "Help request timed out. Please try again.";
                CoopBehaviour.Instance?.ShowToast(_supportReportStatus, 8f);
                return;
            }

#if !THUNDERSTORE
            if (_supportReportPhase == SupportReportPhase.Collecting)
            {
                var slot = _supportCollectSlot;
                if (slot == null || !slot.Done) return;
                _supportCollectSlot = null;
                var bundle = slot.Result;

                bool hasLogs = bundle != null && bundle.ZipBytes != null && bundle.ZipBytes.Length > 0 &&
                    bundle.ZipBytes.Length <= SupportReportWire.MaxBundleBytes &&
                    bundle.Sha256 != null && bundle.Sha256.Length == SupportReportWire.Sha256Bytes;

                if (!hasLogs && bundle != null && !string.IsNullOrEmpty(bundle.Error))
                    Plugin.Logger?.LogWarning("[AdminSupport] Proceeding without log archive: " + bundle.Error);

                var begin = SupportReportWire.PackBegin(
                    _supportReportId,
                    _supportReportDesc,
                    Plugin.Edition,
                    Plugin.Version,
                    hasLogs,
                    hasLogs ? bundle.ZipBytes.Length : 0,
                    hasLogs ? bundle.Sha256 : null);

                if (!SendSupportReportPacket(begin))
                {
                    ResetSupportReportState();
                    _supportReportSeq++;
                    _supportReportStatus = "Could not send help request.";
                    CoopBehaviour.Instance?.ShowToast(_supportReportStatus, 8f);
                    return;
                }

                if (hasLogs)
                {
                    _supportReportBytes = bundle.ZipBytes;
                    _supportReportOffset = 0;
                    _supportReportNextChunk = 0;
                    _supportReportTotalChunks = SupportReportWire.ComputeChunkCount(bundle.ZipBytes.Length);
                    _supportReportPhase = SupportReportPhase.SendingChunks;
                    _supportReportStatus = "Sending client logs (0%)...";
                    _supportReportDeadline = now + SupportReportStallSec;
                }
                else
                {
                    WaitForSupportReportAck(now);
                }
                return;
            }
#endif

            if (_supportReportPhase == SupportReportPhase.SendingChunks)
            {
                const int ChunksPerTick = 4;
                const int MaxReliableQueue = 24;
                for (int sent = 0; sent < ChunksPerTick && _supportReportNextChunk < _supportReportTotalChunks; sent++)
                {
                    if (_serverPeer.GetPacketsCountInReliableQueue(PeerExt.FileTransferChannel, true) >= MaxReliableQueue)
                        break;

                    int remaining = _supportReportBytes.Length - _supportReportOffset;
                    int count = Math.Min(SupportReportWire.MaxChunkBytes, remaining);
                    var chunk = SupportReportWire.PackChunk(_supportReportId, _supportReportNextChunk,
                        _supportReportBytes, _supportReportOffset, count);
                    if (!SendSupportReportPacket(chunk))
                    {
                        ResetSupportReportState();
                        _supportReportSeq++;
                        _supportReportStatus = "Connection interrupted while sending logs.";
                        CoopBehaviour.Instance?.ShowToast(_supportReportStatus, 8f);
                        return;
                    }
                    _supportReportOffset += count;
                    _supportReportNextChunk++;
                    _supportReportDeadline = now + SupportReportStallSec;
                }

                int pct = _supportReportTotalChunks > 0
                    ? Math.Min(100, (_supportReportNextChunk * 100) / _supportReportTotalChunks)
                    : 100;
                if (_supportReportNextChunk >= _supportReportTotalChunks)
                {
                    _supportReportBytes = null;
                    WaitForSupportReportAck(now);
                }
                else
                {
                    _supportReportStatus = "Sending client logs (" + pct + "%)...";
                }
            }
        }

        // A successfully queued Begin or final chunk starts its own network wait.
        // Do not charge a slow local archive attempt against a text-only fallback.
        private void WaitForSupportReportAck(float now)
        {
            _supportReportPhase = SupportReportPhase.WaitingAck;
            _supportReportStatus = "Waiting for server confirmation...";
            _supportReportDeadline = now + SupportReportStallSec;
        }

        private bool SendSupportReportPacket(WorldAdminEnvelopeMsg packet)
        {
            if (_serverPeer?.ConnectionState != ConnectionState.Connected || !CanSendScopedMessage(packet))
                return false;
            _serverPeer.Send(Protocol.WriteShared(packet), PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered);
            NetTrafficStats.RecordSend(packet.Type, packet.Payload.Length + 7);
            return true;
        }

        private void ReceiveSupportReport(WorldAdminEnvelopeMsg packet)
        {
            if (!SupportReportWire.TryRead(packet, out var frame)) return;
            if (frame.Type == RK.Ready)
            {
                if (_supportHelloTicket == JoinTicket) SupportReportAvailable = true;
                return;
            }
            if (frame.Type == RK.HistoryReady)
            {
                if (_supportHelloTicket == JoinTicket) SupportHistoryAvailable = true;
                return;
            }
            if (frame.Type == RK.HistoryResponse)
            {
                if (!SupportAvailable || frame.ReportId == Guid.Empty || frame.ReportId != _supportHistoryRequestId)
                    return;
                SupportHistoryLoading = false;
                SupportHistoryLoaded = true;
                _supportHistoryRequestId = Guid.Empty;
                SupportHistoryError = "";
                SupportHistoryTickets = frame.Tickets ?? Array.Empty<SupportReportWire.HistoryTicket>();
                SupportHistorySeq++;
                return;
            }
            if (!SupportAvailable || frame.Type != RK.Ack) return;
            if (_supportReportPhase == SupportReportPhase.Idle || frame.ReportId != _supportReportId) return;

            string msg = string.IsNullOrWhiteSpace(frame.Message)
                ? (frame.Status == Ack.Accepted ? "Help request sent to server admins." : "Help request was not accepted.")
                : frame.Message;

            ResetSupportReportState();
            _supportReportSeq++;
            _supportReportStatus = msg;
            // Accepted reports are already announced by the preceding K.HelpOpen frame on InteractiveChannel;
            // avoid showing two duplicate toasts back-to-back.
            if (frame.Status != Ack.Accepted || !SupportHelpOpen)
                CoopBehaviour.Instance?.ShowToast(msg, 8f);
        }

        private void ReceiveAdminSupport(WorldAdminEnvelopeMsg packet)
        {
            if (!AdminSupportWire.TryRead(packet, out var frame)) return;
            if (frame.Type == K.Ready)
            {
                if (frame.Token == Guid.Empty && frame.Text.Length == 0 && _supportHelloTicket == JoinTicket) SupportAvailable = true;
                return;
            }
            if (!SupportAvailable) return;
            string toast = _supportPresentation.Observe(frame, Time.unscaledTime);
            // Admin notices, warnings and invitations render as a prominent center-screen banner;
            // routine help/result acknowledgements stay in the compact top-right toast queue.
            if (string.IsNullOrEmpty(toast)) return;
            if (frame.Type == K.Warning)
                CoopBehaviour.Instance?.ShowAdminBanner("ADMIN WARNING", frame.Text, isWarning: true, lifetimeSec: 12f);
            else if (frame.Type == K.Notice)
            {
                if (SupportHistoryAvailable && !string.IsNullOrEmpty(frame.Text) &&
                    (frame.Text.StartsWith("Admin: ", StringComparison.Ordinal) ||
                     frame.Text.StartsWith("[1/", StringComparison.Ordinal)))
                {
                    SupportHasUnreadReply = true;
                    SupportReplyArrivalSeq++;
                }
                CoopBehaviour.Instance?.ShowAdminBanner("ADMIN MESSAGE", frame.Text, isWarning: false, lifetimeSec: 10f);
            }
            else if (frame.Type == K.Invite)
                CoopBehaviour.Instance?.ShowAdminBanner("ADMIN INVITATION", toast, isWarning: false, lifetimeSec: 12f);
            else
                CoopBehaviour.Instance?.ShowToast(toast, 8f);
        }
    }
}
