using System;
using System.Collections.Generic;
using System.Net;
using System.Runtime.InteropServices;

namespace SailwindCoop.Net
{
    // One connected, nonblocking SDK connection. The transport owner (not this adapter) owns native
    // callbacks and handle lifetime. Neither identifier is a WorldServer player ID or admission proof.
    internal interface IEmbeddedRelayPeer
    {
        ulong Account { get; }
        uint Handle { get; }
        bool TrySendUnreliable(byte[] datagram);
    }

    // One exclusive loopback endpoint connected only to the owner's already-bound WorldServer.
    internal interface IEmbeddedWorldDatagrams : IDisposable
    {
        IPEndPoint LocalEndpoint { get; }
        bool TrySend(byte[] datagram);
        // true means one datagram was consumed; an oversize one can be reported with length zero.
        bool TryRead(byte[] buffer, out int length);
    }

    // Each queue belongs to exactly one direction of one generation. Drop the newest on saturation.
    // No reliable retries, fragmentation, or protocol envelopes here: LiteNetLib owns all three.
    internal sealed class EmbeddedRelayQueue
    {
        internal const int MaxPackets = 64;
        internal const int MaxBytes = 32 * 1024;
        internal const int MaxAgeMs = 2000;
        // For the last flush before a close. It goes out reliably: a slow link has little time for it,
        // and the other side reads a limited number of packets after the end of the connection.
        internal const int MaxDepartureBytes = 64 * 1024;
        internal const int MaxDeparturePackets = 128;
        // Longer than this between two pumps, and the port holds a backlog of old repeats.
        internal const int PauseMs = 250;
        private const int MaxReads = 1 << 16; // Only a port that never runs dry reaches it.
        private readonly Queue<Entry> _queue = new Queue<Entry>();
        private int _bytes;

        private struct Entry
        {
            internal long At;
            internal byte[] Payload;
        }

        internal bool Add(byte[] source, IntPtr borrowed, int length, long now)
        {
            if (length <= 0 || length > DatagramTunnel.MaxDatagram ||
                (source == null ? borrowed == IntPtr.Zero : length > source.Length)) return false;
            Expire(now);
            if (_queue.Count >= MaxPackets || length > MaxBytes - _bytes) return false;
            var payload = new byte[length];
            if (source != null) Buffer.BlockCopy(source, 0, payload, 0, length);
            else Marshal.Copy(borrowed, payload, 0, length);
            _queue.Enqueue(new Entry { At = now, Payload = payload });
            _bytes += length;
            return true;
        }

        // Takes over everything that still waits in the port. A long backlog loses its oldest packets:
        // the farewell and the current state come last.
        internal void AddAll(IEmbeddedWorldDatagrams port, byte[] scratch, long now, int maxPackets, int maxBytes)
        {
            for (int i = 0; i < MaxReads && port.TryRead(scratch, out int length); i++)
            {
                if (length <= 0 || length > DatagramTunnel.MaxDatagram) continue;
                while (_queue.Count != 0 && (_queue.Count >= maxPackets || length > maxBytes - _bytes)) Pop();
                var payload = new byte[length];
                Buffer.BlockCopy(scratch, 0, payload, 0, length);
                _queue.Enqueue(new Entry { At = now, Payload = payload });
                _bytes += length;
            }
        }

        internal byte[] Take(long now)
        {
            Expire(now);
            return _queue.Count == 0 ? null : Pop();
        }

        private byte[] Pop()
        {
            var bytes = _queue.Dequeue().Payload;
            _bytes -= bytes.Length;
            return bytes;
        }

        private void Expire(long now)
        {
            while (_queue.Count != 0 && now - _queue.Peek().At >= MaxAgeMs) Pop();
        }

        internal void Clear() { _queue.Clear(); _bytes = 0; }
    }
}
