using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        internal bool SupportsHandTransfers { get; private set; }
        private bool _offeredHandTransfers, _handJournalRead, _handJournalBlocked;
        private string _handJournalPath;
        private Guid _pendingHandTicket;
        private HandTransferWire.Control? _acceptedHandTerms;
        private int _handStatusChecks;
        private float _nextHandStatus;
        private bool HandTransferLive => SupportsHandTransfers && IsConnected && HasPublishedWorldSession;
        private const float HandStatusDelay = 4f;
        private const int HandStatusLimit = 3;

        internal bool SendHandOffer(MoneyOfferMsg msg)
        {
            if (msg == null || !msg.IsExact || !HandTransferLive) return false;
            ReadHandJournal();
            if (msg.Kind == MoneyOfferKind.OfferExact && (_handJournalBlocked || _pendingHandTicket != Guid.Empty))
                return false;
            return SendHandMessage(msg);
        }

        private bool SendHandMessage(INetMessage msg)
        {
            if (!HandTransferLive || !CanSendScopedMessage(msg)) return false;
            var w = Protocol.WriteShared(msg);
            _serverPeer.Send(w, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered);
            NetTrafficStats.RecordSend(msg.Type, w.Length);
            return true;
        }

        private bool TryReadHandTransferMessage(BubbleControlEnvelopeMsg env, NetPeer peer, byte channel,
            DeliveryMethod method, out HandTransferWire.Control control)
        {
            control = default;
            if (!HandTransferLive || !IsServerPeer(peer) || channel != PeerExt.MarketChannel ||
                method != DeliveryMethod.ReliableOrdered || !HandTransferWire.TryRead(env, true, out control) ||
                control.Epoch != WorldEpoch) return false;

            // This exact server result ends in-flight work even if local journal
            // cleanup fails. Unknown does not imply the old transfer was refused.
            if (control.Action == HandTransferWire.Kind.Result &&
                (control.Status == HandTransferWire.Outcome.Committed || control.Status == HandTransferWire.Outcome.Refused ||
                 control.Status == HandTransferWire.Outcome.Unknown))
                ObserveEmbeddedMutationSettled(ref _embeddedHandMutation, control.Ticket);
            return true;
        }

        private bool HandleHandTransferPacket(INetMessage msg, NetPeer peer, byte channel, DeliveryMethod method)
        {
            if (!(msg is BubbleControlEnvelopeMsg env) || env.SubType != HandTransferWire.Subtype) return false;
            if (!TryReadHandTransferMessage(env, peer, channel, method, out var control)) return true;
            ReadHandJournal();
            if (control.Action == HandTransferWire.Kind.Authorize)
            {
                // Packet callbacks run before the input update. Let HoldOffer check
                // the key, range, wheel and visible terms in that update before confirming.
                if (!_handJournalBlocked && _pendingHandTicket == Guid.Empty)
                    _acceptedHandTerms = control;
                return true;
            }

            if (_handJournalBlocked || _pendingHandTicket != control.Ticket) return true;
            switch (control.Status)
            {
                case HandTransferWire.Outcome.Committed:
                    CompleteHandStatus("Transfer completed.");
                    break;
                case HandTransferWire.Outcome.Refused:
                    CompleteHandStatus("Transfer refused. No money was taken for it.");
                    break;
                case HandTransferWire.Outcome.Unknown:
                    CompleteHandStatus("No transfer receipt was found. Check the balance before sending again.");
                    break;
                case HandTransferWire.Outcome.Conflict:
                case HandTransferWire.Outcome.Uncertain:
                case HandTransferWire.Outcome.Pending:
                    break; // Resume read-only status polling, never submit a new payment.
            }
            return true;
        }

        internal void ConfirmCurrentHandOffer(WalletSync wallet)
        {
            if (!_acceptedHandTerms.HasValue) return;
            var control = _acceptedHandTerms.Value;
            _acceptedHandTerms = null;
            if (!HandTransferLive || HoldsNativeRescueWallet || _handJournalBlocked || _pendingHandTicket != Guid.Empty ||
                control.Epoch != WorldEpoch || wallet?.CanConfirmHandTransfer(control) != true) return;

            // Ordered after prior native expenses and before any release/withdrawal
            // from a later input frame. Save the ticket before sending the only payment.
            wallet.FlushDedicatedDelta();
            try
            {
                using var journalLock = LockHandJournal();
                // Another process using the same profile may have published
                // a ticket since ReadHandJournal cached an empty journal.
                // Adopt it for read-only reconciliation; never overwrite it
                // or send the newly authorized payment.
                Guid saved = ReadHandTicket(_handJournalPath);
                if (saved != Guid.Empty)
                {
                    _pendingHandTicket = saved;
                    _nextHandStatus = Time.realtimeSinceStartup;
                    _handStatusChecks = 0;
                    CoopBehaviour.Instance?.ShowToast("This payment was not sent. Checking the previous transfer.", 5f);
                    return;
                }
                AtomicSaveFile.WriteNew(_handJournalPath, f =>
                {
                    f.WriteByte(HandTransferWire.Version);
                    byte[] bytes = control.Ticket.ToByteArray();
                    f.Write(bytes, 0, bytes.Length);
                });
            }
            catch (Exception ex)
            {
                _handJournalBlocked = true;
                Plugin.Logger?.LogWarning("[Hand transfer] Couldn't save status ticket: " + ex.Message);
                CoopBehaviour.Instance?.ShowToast("Money was not sent: transfer status could not be saved.", 5f);
                return;
            }

            _pendingHandTicket = control.Ticket;
            _nextHandStatus = Time.realtimeSinceStartup + HandStatusDelay;
            _handStatusChecks = 0;
            wallet.RetireConfirmedHandOffer();
            if (SendHandMessage(control.Confirm().Encode())) // never automatically repeat a payment
                ObserveEmbeddedMutationQueued(ref _embeddedHandMutation, control.Ticket);
        }

        private void CompleteHandStatus(string notice)
        {
            // The server sends current WalletState; this status never applies a debit or credit.
            Guid newerTicket = Guid.Empty;
            bool journalCleaned = false;
            try
            {
                using var journalLock = LockHandJournal();
                var saved = ReadHandTicket(_handJournalPath);
                if (saved == _pendingHandTicket) File.Delete(_handJournalPath);
                else newerTicket = saved; // Other local process already retired this ticket.
                journalCleaned = true;
            }
            catch (Exception ex)
            {
                _handJournalBlocked = true;
                Plugin.Logger?.LogWarning("[Hand transfer] Couldn't remove status ticket: " + ex.Message);
            }
            _pendingHandTicket = journalCleaned ? newerTicket : Guid.Empty;
            _handStatusChecks = 0;
            _nextHandStatus = Time.realtimeSinceStartup;
            CoopBehaviour.Instance?.ShowToast(notice, 6f);
        }

        private void ReadHandJournal()
        {
            if (_handJournalRead || !HandTransferLive) return;
            _handJournalRead = true;
            try
            {
                string key = ResolveIdentityKeyPath(out _);
                using var sha = SHA256.Create();
                // Actor and exact world, not a recycled in-session NetId.
                string scope = WorldId + "\n" + WorldEpoch + "\n" + PlayerId.ToString("N");
                _handJournalPath = Path.Combine(Path.GetDirectoryName(key),
                    "hand-status-" + IdentityCrypto.ToHex(sha.ComputeHash(Encoding.UTF8.GetBytes(scope))) + ".bin");
                using (var journalLock = LockHandJournal())
                    _pendingHandTicket = ReadHandTicket(_handJournalPath);
                _nextHandStatus = Time.realtimeSinceStartup;
            }
            catch (Exception ex)
            {
                _handJournalBlocked = true;
                Plugin.Logger?.LogWarning("[Hand transfer] Couldn't read saved ticket: " + ex.Message);
                CoopBehaviour.Instance?.ShowToast("Could not check the previous transfer. No new money was sent.", 6f);
            }
        }

        private FileStream LockHandJournal()
        {
            string lockPath = _handJournalPath + ".lock";
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException) when (attempt < 5)
                {
                    System.Threading.Thread.Sleep(25);
                }
            }
        }

        private static Guid ReadHandTicket(string path)
        {
            try
            {
                using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using var r = new BinaryReader(f);
                if (f.Length != 17 || r.ReadByte() != HandTransferWire.Version)
                    throw new InvalidDataException("Invalid hand transfer status ticket.");
                Guid ticket = new Guid(r.ReadBytes(16));
                if (ticket == Guid.Empty) throw new InvalidDataException("Missing hand transfer status ticket.");
                return ticket;
            }
            catch (FileNotFoundException) { return Guid.Empty; }
        }

        private void TickHandTransfer()
        {
            if (!HandTransferLive) return;
            ReadHandJournal();
            if (_handJournalBlocked || _pendingHandTicket == Guid.Empty || Time.realtimeSinceStartup < _nextHandStatus ||
                _handStatusChecks > HandStatusLimit) return;
            if (++_handStatusChecks > HandStatusLimit)
            {
                CoopBehaviour.Instance?.ShowToast("Transfer status not confirmed. Rejoin to check it before sending again.", 6f);
                return;
            }
            _nextHandStatus = Time.realtimeSinceStartup + HandStatusDelay;
            SendHandMessage(new HandTransferWire.Control(HandTransferWire.Kind.Status, WorldEpoch, _pendingHandTicket).Encode());
        }

        private void ResetHandTransfer()
        {
            SupportsHandTransfers = _offeredHandTransfers = _handJournalRead = _handJournalBlocked = false;
            _pendingHandTicket = Guid.Empty;
            _embeddedHandMutation = default;
            _acceptedHandTerms = null;
            _handJournalPath = null;
            _handStatusChecks = 0;
            _nextHandStatus = 0f;
        }
    }
}
