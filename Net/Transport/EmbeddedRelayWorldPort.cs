using System;
using System.Net;
using System.Net.Sockets;

namespace SailwindCoop.Net
{
    // Private to the owner-side carrier. Unlike the Classic tunnel, this socket never changes
    // guest or generation. Connect filters replies to the one already-selected local WorldServer.
    internal sealed class EmbeddedRelayWorldPort : IEmbeddedWorldDatagrams
    {
        private readonly Socket _socket;
        public IPEndPoint LocalEndpoint { get; }

        internal EmbeddedRelayWorldPort(int boundWorldPort)
        {
            if (boundWorldPort < 1 || boundWorldPort > 65535) throw new ArgumentOutOfRangeException(nameof(boundWorldPort));
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                _socket.ExclusiveAddressUse = true;
                _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                _socket.Connect(new IPEndPoint(IPAddress.Loopback, boundWorldPort));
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
