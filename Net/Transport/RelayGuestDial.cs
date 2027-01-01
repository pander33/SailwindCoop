#if EMBEDDED_HOST
using System;
using System.Diagnostics;
using SailwindCoop.Runtime;

namespace SailwindCoop.Net
{
    // Owns one outgoing Relay connection for one guest attempt. The session keeps the ordinary join.
    // This object only reports the state of its own connection and carries datagrams.
    internal sealed class RelayGuestDial : IDisposable
    {
        private readonly IRelaySockets _sockets;
        private readonly DedicatedClientSession _session;
        private readonly EmbeddedRelayClient.Attempt _attempt;
        private readonly ulong _account;
        private readonly RelayDatagram _sink;
        private readonly Stopwatch _connecting = Stopwatch.StartNew();
        // Steam normally ends a hopeless attempt earlier.
        internal long ConnectTimeoutMs = 30000;
        // The last data still has to pass the local tunnel and the LiteNetLib receive thread.
        private const long FinalDeliveryMs = 500;
        private EmbeddedRelayClient.Binding _binding;
        private uint _handle;
        private long _stamp;
        private RelayLinkInfo? _unclaimed;
        private int _finalBatches;
        private Stopwatch _finalDelivery;
        private bool _ending, _departing, _closed;

        private RelayGuestDial(IRelaySockets sockets, DedicatedClientSession session,
            EmbeddedRelayClient.Attempt attempt, ulong account)
        {
            _sockets = sockets;
            _session = session;
            _attempt = attempt;
            _account = account;
            _sink = (data, length) =>
            { if (!_closed) _session.ReceiveEmbeddedRelayDatagram(_binding, this, _handle, data, length); };
        }

        // Takes over the sockets, also on failure.
        internal static RelayGuestDial Open(IRelaySockets sockets, DedicatedClientSession session,
            EmbeddedRelayClient.Attempt attempt, ulong account)
        {
            if (sockets == null) return null;
            RelayGuestDial candidate = null;
            bool opened = false;
            try
            {
                if (session == null || attempt?.Target.IsValid != true || account == 0 ||
                    attempt.Target.Account == account || sockets.Account != account) return null;
                candidate = new RelayGuestDial(sockets, session, attempt, account);
                candidate._handle = sockets.Dial(attempt.Target.Account, attempt.Target.VirtualPort);
                if (candidate._handle == 0) return null;
                // Keep the original unclaimed dial observation only until its stamp is installed.
                // A failed stamp may still have installed our value, or the handle may be gone.
                if (!sockets.TryInfo(candidate._handle, out var info) || info.Listen != 0 || info.Stamp > 0)
                    return null;
                candidate._unclaimed = info;
                candidate._stamp = RelaySockets.NextStamp();
                if (!sockets.TryStamp(candidate._handle, candidate._stamp)) return null;
                candidate._unclaimed = null;
                opened = true;
                return candidate;
            }
            finally
            {
                if (!opened)
                {
                    if (candidate != null) candidate.Dispose();
                    else sockets.Dispose();
                }
            }
        }

        // False means that this connection is over. The session decides about a reconnect.
        internal bool Poll()
        {
            if (_closed || !_sockets.Alive) return false;
            ulong account = _sockets.Account;
            if (account != 0 && account != _account) return false; // A sign-out alone does not end the connection.
            if (!_sockets.TryInfo(_handle, out var info) || !RelaySockets.MatchesStamp(info, 0, _stamp))
            {
                _handle = 0; // It no longer names our connection, so there is nothing to close.
                return false;
            }
            if (info.Link == RelayLink.Connecting)
                return _binding == null && _connecting.ElapsedMilliseconds < ConnectTimeoutMs;
            if (info.Link == RelayLink.Ended)
            {
                // The host says why it stops right before it closes.
                _ending = true;
                if (_binding == null) return false;
                if (_finalBatches++ < RelaySockets.MaxFinalBatches && _sockets.Receive(_handle, _stamp, _sink) > 0) return !_closed;
                _finalDelivery = _finalDelivery ?? Stopwatch.StartNew();
                return !_closed && _finalDelivery.ElapsedMilliseconds < FinalDeliveryMs;
            }
            if (_binding == null && (info.Account != _attempt.Target.Account ||
                !_session.TryCompleteEmbeddedRelayBind(_attempt, this, _handle, info.Account,
                    () => !_closed && _sockets.Alive, Send, out _binding))) return false;
            return !_closed && _sockets.Receive(_handle, _stamp, _sink) >= 0 && !_closed;
        }

        // The player leaves. A close with linger waits only for reliable data.
        internal void BeginDeparture() => _departing = true;

        private EmbeddedRelaySendResult Send(byte[] datagram, int length)
        {
            if (_closed || !_sockets.Alive || (_departing &&
                (!_sockets.TryInfo(_handle, out var info) || !RelaySockets.MatchesStamp(info, 0, _stamp))))
                return EmbeddedRelaySendResult.ConnectionLost;
            // Poll observes the end of the connection after the last received data.
            return !_ending && _sockets.Send(_handle, datagram, length, _departing) == EmbeddedRelaySendResult.Sent
                ? EmbeddedRelaySendResult.Sent : EmbeddedRelaySendResult.Dropped;
        }

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            if (_departing && _binding != null) RelaySockets.NoteLastData();
            uint handle = _handle;
            _handle = 0;
            try { RelaySockets.CloseOwned(_sockets, handle, 0, _stamp, _unclaimed); }
            catch (Exception) { }
            finally { _sockets.Dispose(); }
        }
    }
}
#endif
