using System;
using System.Collections;

namespace SailwindCoop.Runtime
{
    // Observe the actual native iterator, not the network deadline or a Unity flag.
    internal sealed class NativeBootstrapLoadObserver : IEnumerator, IDisposable
    {
        private readonly IEnumerator _native;
        private readonly Action<Exception> _fault;
        private bool _finished;
        private bool _disposed;

        internal NativeBootstrapLoadObserver(IEnumerator native, Action<Exception> fault)
        {
            _native = native ?? throw new ArgumentNullException(nameof(native));
            _fault = fault ?? throw new ArgumentNullException(nameof(fault));
        }

        public object Current => _native.Current;
        public bool MoveNext()
        {
            if (_finished) return false;
            try
            {
                bool next = _native.MoveNext();
                if (!next) _finished = true;
                return next;
            }
            catch (Exception e)
            {
                _finished = true;
                try { _fault(e); }
                catch { /* Never replace the original native exception. */ }
                throw;
            }
        }

        public void Reset() => _native.Reset();
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = _finished = true;
            (_native as IDisposable)?.Dispose();
        }
    }
}