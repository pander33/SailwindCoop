using System;
using System.Threading;

namespace SailwindCoop.Net.Secure
{
    // Keys, counters and the replay window of one connection. LiteNetLib calls it from several threads.
    // Frame: [0x1F][counter, 8 bytes LE][ciphertext][tag, 16 bytes].
    internal sealed class SecureSession
    {
        internal const byte FrameMarker = 0x1F; // LiteNetLib packet properties end at 17
        internal const int Overhead = 25;
        internal const int HeaderLength = 9;
        internal const int WindowSize = 1024;

        private static readonly byte[] NoAad = new byte[0];
        [ThreadStatic] private static byte[] _nonce;

        private readonly byte[] _sendKey;
        private readonly byte[] _receiveKey;
        private readonly object _receiveLock = new object();
        private readonly bool[] _seen = new bool[WindowSize];
        private long _sent;
        private long _newest;

        internal SecureSession(byte[] sendKey, byte[] receiveKey)
        {
            if (sendKey == null || sendKey.Length != 32 || receiveKey == null || receiveKey.Length != 32)
                throw new ArgumentException("Session keys must be 32 bytes.");
            _sendKey = sendKey;
            _receiveKey = receiveKey;
        }

        // The buffer must have Overhead spare bytes after the data, which starts at 0.
        internal void Seal(byte[] buffer, ref int length)
        {
            if (length > buffer.Length - Overhead) throw new ArgumentException("No room for the encrypted frame.");
            long counter = Interlocked.Increment(ref _sent);
            Buffer.BlockCopy(buffer, 0, buffer, HeaderLength, length);
            buffer[0] = FrameMarker;
            for (int i = 0; i < 8; i++) buffer[1 + i] = (byte)(counter >> (8 * i));
            ChaCha20Poly1305Managed.Seal(_sendKey, Nonce(buffer), NoAad, buffer, HeaderLength, length);
            length += Overhead;
        }

        internal bool TryOpen(byte[] buffer, ref int length)
        {
            if (length < Overhead || length > buffer.Length || buffer[0] != FrameMarker) return false;
            long counter = 0;
            for (int i = 0; i < 8; i++) counter |= (long)buffer[1 + i] << (8 * i);
            if (counter <= 0) return false;
            int count = length - Overhead;
            lock (_receiveLock)
            {
                if (counter <= _newest - WindowSize || counter <= _newest && _seen[counter % WindowSize]) return false;
                if (!ChaCha20Poly1305Managed.TryOpen(_receiveKey, Nonce(buffer), NoAad, buffer, HeaderLength, count)) return false;
                if (counter > _newest)
                {
                    if (counter - _newest >= WindowSize) Array.Clear(_seen, 0, WindowSize);
                    else for (long i = _newest + 1; i < counter; i++) _seen[i % WindowSize] = false;
                    _newest = counter;
                }
                _seen[counter % WindowSize] = true;
            }
            Buffer.BlockCopy(buffer, HeaderLength, buffer, 0, count);
            length = count;
            return true;
        }

        private static byte[] Nonce(byte[] frame)
        {
            byte[] nonce = _nonce ?? (_nonce = new byte[ChaCha20Poly1305Managed.NonceLength]);
            Buffer.BlockCopy(frame, 1, nonce, 4, 8);
            return nonce;
        }
    }
}
