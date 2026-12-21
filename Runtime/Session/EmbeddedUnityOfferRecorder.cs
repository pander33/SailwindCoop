#if EMBEDDED_OWNER_UNITY_QA
using System;

namespace SailwindCoop.Runtime
{
    // Private diagnostic only. At most one immutable record per generation.
    // Arm exists only during the synchronous ordinary send; late/stale sends
    // and later different peers never replace the returned-call description.
    // Some LiteNetLib send calls return without enqueueing. This records neither
    // queueing, packet transmission, nor receipt.
    internal sealed class EmbeddedUnityOfferRecorder
    {
        internal sealed class Offer
        {
            internal readonly object Ticket, Peer, Session;
            internal readonly uint SessionId;
            internal readonly Guid Run;
            internal readonly string World;
            internal readonly ulong Epoch;
            internal readonly EmbeddedUnityOfferDescriptor Description;

            internal Offer(object ticket, object peer, object session, uint id, Guid run, string world, ulong epoch,
                EmbeddedUnityOfferDescriptor description)
            {
                Ticket = ticket; Peer = peer; Session = session; SessionId = id;
                Run = run; World = world; Epoch = epoch; Description = description;
            }
        }

        internal sealed class Arm : IDisposable
        {
            private readonly EmbeddedUnityOfferRecorder _owner;
            internal readonly Offer Value;
            internal readonly object Message;
            internal Arm(EmbeddedUnityOfferRecorder owner, Offer value, object message)
            { _owner = owner; Value = value; Message = message; }
            public void Dispose()
            {
                if (ReferenceEquals(_owner._arm, this)) _owner._arm = null;
            }
        }

        private Func<bool> _fresh;
        private Arm _arm;
        private Offer _returnedCall;
        private bool _closed;

        internal EmbeddedUnityOfferRecorder(Func<bool> fresh) =>
            _fresh = fresh ?? throw new ArgumentNullException(nameof(fresh));

        internal bool IsObservable()
        {
            var fresh = _fresh;
            if (_closed || fresh == null) return false;
            try
            {
                if (fresh()) return !_closed && ReferenceEquals(fresh, _fresh);
            }
            catch (Exception) { }
            Close();
            return false;
        }

        internal Arm TryArm(Offer value, object message)
        {
            if (!IsObservable() || _arm != null || _returnedCall != null || value?.Ticket == null ||
                value.Peer == null || value.Session == null || value.SessionId == 0u ||
                value.Run == Guid.Empty || string.IsNullOrEmpty(value.World) || value.Epoch == 0UL ||
                value.Description == null || message == null) return null;
            return _arm = new Arm(this, value, message);
        }

        internal Arm FindArm(object peer, uint session, object message) =>
            IsObservable() && _arm != null && ReferenceEquals(_arm.Value.Peer, peer) &&
            session == _arm.Value.SessionId && ReferenceEquals(_arm.Message, message) ? _arm : null;

        internal void ObserveSendReturned(Arm arm, object peer, byte[] bytes, int length)
        {
            if (IsObservable() && arm != null && ReferenceEquals(_arm, arm) && _returnedCall == null &&
                ReferenceEquals(arm.Value.Peer, peer) && arm.Value.Description.MatchesSerialized(bytes, length))
                _returnedCall = arm.Value;
        }

        internal Offer Read(object ticket, object peer, object session, uint id, Guid run, string world, ulong epoch)
        {
            if (!IsObservable()) return null;
            var record = _returnedCall;
            return record != null && ReferenceEquals(ticket, record.Ticket) &&
                ReferenceEquals(peer, record.Peer) && ReferenceEquals(session, record.Session) &&
                id == record.SessionId && run == record.Run && epoch == record.Epoch &&
                string.Equals(world, record.World, StringComparison.Ordinal) ? record : null;
        }

        internal void ObserveDisconnected(object peer)
        {
            if (peer != null && (ReferenceEquals(peer, _arm?.Value.Peer) || ReferenceEquals(peer, _returnedCall?.Peer)))
                Close();
        }

        internal void Close()
        {
            _closed = true;
            _fresh = null;
            _arm = null;
            _returnedCall = null;
        }
    }
}
#endif
