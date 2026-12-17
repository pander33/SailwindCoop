using System;
using System.Collections;

namespace SailwindCoop.Sync
{
    // Stable Classic already sends a Moor request when the guest starts to throw.
    // 1.0.3 adds a direct MoorTo at the end of the animation, bypassing OnTriggerEnter.
    // Keep the visual frames, but only that guest iterator may not install a spring.
    internal sealed class NativeGuestMooringThrow : IEnumerator, IDisposable
    {
        [ThreadStatic] private static NativeGuestMooringThrow _running;
        private readonly IEnumerator _visual;
        private readonly object _rope, _dock;

        internal NativeGuestMooringThrow(IEnumerator visual, object rope, object dock)
        {
            _visual = visual;
            _rope = rope;
            _dock = dock;
        }

        internal static NativeGuestMooringThrow AtCommit(object rope, object dock)
        {
            var active = _running;
            return active != null && ReferenceEquals(active._rope, rope) && ReferenceEquals(active._dock, dock)
                ? active : null;
        }

        public object Current => _visual.Current;

        public bool MoveNext()
        {
            var previous = _running;
            _running = this;
            try { return _visual.MoveNext(); }
            finally { _running = previous; }
        }

        public void Reset() => _visual.Reset();
        public void Dispose() => (_visual as IDisposable)?.Dispose();
    }
}
