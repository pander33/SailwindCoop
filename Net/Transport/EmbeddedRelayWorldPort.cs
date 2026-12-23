using System;
using System.Net;
using System.Net.Sockets;

namespace SailwindCoop.Net
{
    // Private to one Embedded relay generation on either side. Unlike the Classic tunnel,
    // this socket never changes its selected local WorldServer or LiteNetLib client endpoint.
    internal sealed class EmbeddedRelayWorldPort : IEmbeddedWorldDatagrams
    {
        private readonly Socket _socket;
        public IPEndPoint LocalEndpoint { get; }

        internal EmbeddedRelayWorldPort(int boundPeerPort)
        {
            if (boundPeerPort < 1 || boundPeerPort > 65535) throw new ArgumentOutOfRangeException(nameof(boundPeerPort));
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                _socket.ExclusiveAddressUse = true;
                // While the main thread saves the world, nobody reads this socket. A full buffer
                // would drop the newest packet, and at a stop that is the farewell.
                _socket.ReceiveBufferSize = 1 << 20;
                _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                _socket.Connect(new IPEndPoint(IPAddress.Loopback, boundPeerPort));
                _socket.Blocking = false;
                LocalEndpoint = (IPEndPoint)_socket.LocalEndPoint;
            }
            catch { _socket.Dispose(); throw; }
        }

        public bool TrySend(byte[] bytes)
        {
            try { return _socket.Send(bytes, 0, bytes.Length, SocketFlags.None) == bytes.Length; }
            catch (SocketException e) when (Transient(e.SocketErrorCode)) { return false; }
        }

        public bool TryRead(byte[] buffer, out int length)
        {
            length = 0;
            try { length = _socket.Receive(buffer, 0, buffer.Length, SocketFlags.None); return true; }
            // Windows consumes the oversized datagram with WSAEMSGSIZE. On truncating platforms the
            // caller's MTU+1 scratch buffer distinguishes a truncated packet from a legal full one.
            catch (SocketException e) when (e.SocketErrorCode == SocketError.MessageSize) { return true; }
            catch (SocketException e) when (Transient(e.SocketErrorCode)) { return false; }
        }

        private static bool Transient(SocketError e) => e == SocketError.WouldBlock || e == SocketError.TryAgain ||
            e == SocketError.NoBufferSpaceAvailable || e == SocketError.ConnectionReset || e == SocketError.ConnectionRefused;
        public void Dispose() => _socket.Dispose();
    }
}
