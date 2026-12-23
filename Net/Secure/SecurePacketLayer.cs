using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Layers;

namespace SailwindCoop.Net.Secure
{
    // Encrypts every datagram of an address once its keys are installed. Runs on LiteNetLib threads:
    // no Unity calls and no logging here.
    internal sealed class SecurePacketLayer : PacketLayerBase
    {
        internal const long SilenceBeforePeerNotFoundMs = 3000;
        internal const long RetiredKeyLifetimeMs = 10000;

        // LiteNetLib PacketProperty values, internal in the library.
        private const byte Channeled = 1, Ack = 2, Ping = 3, Pong = 4, ConnectRequest = 5, ConnectAccept = 6,
            Disconnect = 7, Unconnected = 8, Broadcast = 11, Merged = 12, ShutdownOk = 13, PeerNotFound = 14, InvalidProtocol = 15;
        private const byte LoginChannel = PeerExt.InteractiveChannel * 4 + (byte)DeliveryMethod.ReliableOrdered;

        private sealed class Entry
        {
            internal SecureSession Session;
            internal volatile bool Confirmed;
            internal long LastSealedMs;
            internal long RetiredAtMs = -1;
        }

        private sealed class EndpointComparer : IEqualityComparer<IPEndPoint>
        {
            // LiteNetLib passes a NetPeer on send and an IPEndPoint on receive; their hash codes differ.
            public bool Equals(IPEndPoint a, IPEndPoint b) => a.Port == b.Port && a.Address.Equals(b.Address);
            public int GetHashCode(IPEndPoint value) => value.Address.GetHashCode() * 397 ^ value.Port;
        }

        private readonly ConcurrentDictionary<IPEndPoint, Entry> _entries =
            new ConcurrentDictionary<IPEndPoint, Entry>(new EndpointComparer());
        private readonly bool _isServer;
        private readonly Func<long> _nowMs;

        internal SecurePacketLayer(bool isServer, Func<long> nowMs) : base(SecureSession.Overhead)
        {
            _isServer = isServer;
            _nowMs = nowMs ?? throw new ArgumentNullException(nameof(nowMs));
        }

        internal void Install(IPEndPoint remote, SecureSession session)
        {
            RemoveExpired();
            _entries[new IPEndPoint(remote.Address, remote.Port)] =
                new Entry { Session = session ?? throw new ArgumentNullException(nameof(session)) };
        }

        internal bool IsConfirmed(IPEndPoint remote) => TryGet(remote, out Entry entry) && entry.Confirmed;

        // The keys stay for a while: LiteNetLib repeats its disconnect packet after the peer is gone.
        internal void Retire(IPEndPoint remote)
        {
            RemoveExpired();
            if (_entries.TryGetValue(remote, out Entry entry)) Interlocked.CompareExchange(ref entry.RetiredAtMs, _nowMs(), -1);
        }

        public override void ProcessInboundPacket(ref IPEndPoint endPoint, ref byte[] data, ref int length)
        {
            if (length <= 0) return;
            bool hasKeys = TryGet(endPoint, out Entry entry);
            if (data[0] == SecureSession.FrameMarker)
            {
                if (hasKeys)
                {
                    if (!entry.Session.TryOpen(data, ref length))
                    {
                        length = 0;
                        return;
                    }
                    Interlocked.Exchange(ref entry.LastSealedMs, _nowMs());
                    entry.Confirmed = true;
                }
                else if (_isServer && length >= 2)
                {
                    // The server restarted and lost the keys. LiteNetLib answers this with PeerNotFound.
                    data[0] = PeerNotFound;
                    data[1] = 0;
                    length = 2;
                }
                else length = 0;
                return;
            }

            if (hasKeys && Interlocked.Read(ref entry.RetiredAtMs) >= 0)
            {
                if ((data[0] & 0x1F) == ConnectRequest) _entries.TryRemove(endPoint, out _);
                else length = 0;
                return;
            }
            if (hasKeys && entry.Confirmed)
            {
                bool serverForgotUs = !_isServer && length == 2 && data[0] == PeerNotFound && data[1] == 1 &&
                    _nowMs() - Interlocked.Read(ref entry.LastSealedMs) >= SilenceBeforePeerNotFoundMs;
                if (!serverForgotUs) length = 0;
                return;
            }
            if (!IsLoginPacket(data, 0, length, true)) length = 0;
        }

        public override void ProcessOutBoundPacket(ref IPEndPoint endPoint, ref byte[] data, ref int offset, ref int length)
        {
            if (endPoint == null || !TryGet(endPoint, out Entry entry)) return;
            if (!_isServer && (data[offset] & 0x1F) == ConnectRequest)
            {
                _entries.TryRemove(endPoint, out _); // a new connection to the same server
                return;
            }
            if (!_isServer && !entry.Confirmed) return;
            if (offset != 0)
            {
                Buffer.BlockCopy(data, offset, data, 0, length);
                offset = 0;
            }
            entry.Session.Seal(data, ref length);
        }

        // Only what the login needs may arrive open. LiteNetLib keeps a reliable packet with a future number
        // and releases it later, so one planted before login would be read as if it came from the player.
        private bool IsLoginPacket(byte[] data, int start, int size, bool allowMerged)
        {
            if (size < 1) return false;
            switch (data[start] & 0x1F)
            {
                case Channeled:
                    return size >= 4 && (data[start] & 0x80) == 0 && data[start + 3] == LoginChannel &&
                        (data[start + 1] | data[start + 2] << 8) <= (_isServer ? 1 : 0);
                case Merged:
                    if (!allowMerged) return false;
                    for (int at = start + 1, end = start + size; at < end;)
                    {
                        if (end - at < 2) return false;
                        int part = data[at] | data[at + 1] << 8;
                        at += 2;
                        if (part > end - at || !IsLoginPacket(data, at, part, false)) return false;
                        at += part;
                    }
                    return true;
                case Ack:
                case Ping:
                case Pong:
                case ConnectRequest:
                case ConnectAccept:
                case Disconnect:
                case Unconnected:
                case Broadcast:
                case ShutdownOk:
                case PeerNotFound:
                case InvalidProtocol:
                    return true;
                default:
                    return false;
            }
        }

        private bool TryGet(IPEndPoint remote, out Entry entry) =>
            _entries.TryGetValue(remote, out entry) && !IsExpired(entry, _nowMs());

        private static bool IsExpired(Entry entry, long nowMs)
        {
            long retiredAt = Interlocked.Read(ref entry.RetiredAtMs);
            return retiredAt >= 0 && nowMs - retiredAt >= RetiredKeyLifetimeMs;
        }

        private void RemoveExpired()
        {
            long nowMs = _nowMs();
            foreach (var pair in _entries)
                if (IsExpired(pair.Value, nowMs)) _entries.TryRemove(pair.Key, out _);
        }
    }
}
