using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    /// <summary>Crates of one mission handed in one after another: the server settles ordinary
    /// crates of the same mission one at a time, so each waits for the previous receipt.</summary>
    internal sealed class StagedHandInQueue<T>
    {
        // Longer than the server's own position check and one round trip through the leader.
        private const float ReplySeconds = 10f;
        private readonly Queue<T> _crates = new Queue<T>();
        private uint _request;
        private float _until;

        internal bool Busy(float now) => _request != 0 && now < _until;
        internal bool Owns(uint request) => request != 0 && request == _request;

        /// <summary><paramref name="send"/> returns the request number, or 0 to skip the crate.
        /// False when no crate could be sent.</summary>
        internal bool Start(IEnumerable<T> crates, float now, Func<T, uint> send)
        {
            Clear();
            foreach (T crate in crates) _crates.Enqueue(crate);
            return SendNext(now, send);
        }

        internal void Settle(bool delivered, float now, Func<T, uint> send)
        {
            _request = 0;
            if (delivered) SendNext(now, send);
            else _crates.Clear();
        }

        internal void Clear()
        {
            _request = 0;
            _crates.Clear();
        }

        private bool SendNext(float now, Func<T, uint> send)
        {
            while (_crates.Count > 0)
            {
                uint request = send(_crates.Dequeue());
                if (request == 0) continue;
                _request = request;
                _until = now + ReplySeconds;
                return true;
            }
            return false;
        }
    }
}
