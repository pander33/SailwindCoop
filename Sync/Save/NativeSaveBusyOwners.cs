using System.Runtime.CompilerServices;

namespace SailwindCoop.Sync
{
    // SaveLoadManager may survive a scene change. Recovery can release busy
    // only for the most recently started iterator on that same manager.
    // Unity binds and advances these iterators serially on its main thread.
    internal sealed class NativeSaveBusyOwners
    {
        private sealed class Registration
        {
            internal readonly object Manager;
            internal readonly long Sequence;
            internal Registration(object manager, long sequence) { Manager = manager; Sequence = sequence; }
        }

        private sealed class ManagerHead
        {
            internal long LatestStarted;
            internal Registration Active;
        }

        private readonly ConditionalWeakTable<object, Registration> _byIterator =
            new ConditionalWeakTable<object, Registration>();
        private readonly ConditionalWeakTable<object, ManagerHead> _managerHeads =
            new ConditionalWeakTable<object, ManagerHead>();
        private long _nextSequence;

        internal bool IsBound(object iterator) => _byIterator.TryGetValue(iterator, out _);

        internal void Bind(object iterator, object manager)
        {
            if (!IsBound(iterator)) _byIterator.Add(iterator, new Registration(manager, ++_nextSequence));
        }

        internal bool HasManager(object iterator) =>
            _byIterator.TryGetValue(iterator, out var registration) && registration.Manager != null;

        internal bool Start(object iterator)
        {
            if (!_byIterator.TryGetValue(iterator, out var registration) || registration.Manager == null)
                return false;
            var head = _managerHeads.GetValue(registration.Manager, _ => new ManagerHead());
            if (registration.Sequence <= head.LatestStarted)
                return ReferenceEquals(head.Active, registration);

            head.LatestStarted = registration.Sequence;
            head.Active = registration;
            return true;
        }

        internal object Retire(object iterator)
        {
            if (!_byIterator.TryGetValue(iterator, out var registration) || registration.Manager == null ||
                !_managerHeads.TryGetValue(registration.Manager, out var head) ||
                !ReferenceEquals(head.Active, registration)) return null;

            // Keep the latest-started sequence even after completion. A
            // delayed first MoveNext must not resurrect an earlier binding.
            head.Active = null;
            return registration.Manager;
        }
    }
}
