using System;
using System.Collections;

namespace SailwindCoop.Sync
{
    // Binds only the deferred MoorTo inside this iterator. Direct native
    // loads, remote projection and other calls do not inherit its authority.
    internal sealed class NativeMooringThrowFence : IEnumerator, IDisposable
    {
        [ThreadStatic] private static NativeMooringThrowFence _running;
        private readonly IEnumerator _native;
        private readonly object _rope, _dock;
        private readonly Func<bool> _scopeCurrent, _dockAllowed;
        private readonly Action _refused;
        private readonly bool _remote;

        internal NativeMooringThrowFence(IEnumerator native, object rope, object dock,
            Func<bool> scopeCurrent, Func<bool> dockAllowed, Action refused, bool remote)
        {
            _native = native; _rope = rope; _dock = dock;
            _scopeCurrent = scopeCurrent; _dockAllowed = dockAllowed; _refused = refused; _remote = remote;
        }

        internal bool IsFor(object dock) => ReferenceEquals(_dock, dock);
        internal bool ScopeCurrent { get { try { return _scopeCurrent(); } catch { return false; } } }

        internal static bool AllowsMoor(object rope, object dock)
        {
            var current = _running;
            if (current == null || !ReferenceEquals(current._rope, rope) || !current.IsFor(dock)) return true;
            bool allowed;
            try { allowed = current.ScopeCurrent && current._dockAllowed(); }
            catch { allowed = false; }
            if (!allowed)
            {
                try { current._refused?.Invoke(); }
                catch { } // An unsuccessful cleanup cannot authorize the native mutation.
            }
            // On a follower the original trigger was already suppressed. The
            // pending throw requests the authoritative Moor followed by Drop.
            return allowed && !current._remote;
        }

        public object Current => _native.Current;
        public bool MoveNext()
        {
            var previous = _running;
            _running = this;
            try { return _native.MoveNext(); }
            finally { _running = previous; }
        }

        public void Reset() => _native.Reset();
        public void Dispose() => (_native as IDisposable)?.Dispose();
    }
}
