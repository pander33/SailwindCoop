using System;
using System.Collections.Generic;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Priority bucket for typed server event handlers. Lower numeric values run earlier.
    /// </summary>
    public enum ServerEventPriority : byte
    {
        First = 0,
        Normal = 1,
        Last = 2,
        Monitor = 3,
    }

    /// <summary>
    /// Single-threaded, priority-ordered, fault-isolated event bus with bounded re-entrancy
    /// and owner-scoped bulk unsubscription for server services and plugins.
    /// </summary>
    public sealed class ServerEventBus
    {
        public const int MaxEventDepth = 4;

        private sealed class Subscription : IDisposable
        {
            private ServerEventBus _bus;
            public readonly Type EventType;
            public readonly int Priority;
            public readonly long Sequence;
            public readonly string OwnerKey;
            public readonly Delegate Handler;
            public readonly Action<Exception> FaultHandler;
            public bool Disposed;

            public Subscription(
                ServerEventBus bus,
                Type eventType,
                int priority,
                long sequence,
                string ownerKey,
                Delegate handler,
                Action<Exception> faultHandler)
            {
                _bus = bus;
                EventType = eventType;
                Priority = priority;
                Sequence = sequence;
                OwnerKey = ownerKey ?? "";
                Handler = handler;
                FaultHandler = faultHandler;
            }

            public void Dispose()
            {
                if (Disposed) return;
                Disposed = true;
                ServerEventBus bus = _bus;
                _bus = null;
                bus?.RemoveSubscription(this);
            }
        }

        private readonly Dictionary<Type, List<Subscription>> _byType = new Dictionary<Type, List<Subscription>>();
        private readonly Action<string> _log;
        private long _nextSeq;
        private int _publishDepth;

        public ServerEventBus(Action<string> log = null)
        {
            _log = log;
        }

        public int CurrentDepth => _publishDepth;

        public IDisposable Subscribe<TEvent>(
            Action<TEvent> handler,
            ServerEventPriority priority = ServerEventPriority.Normal,
            string ownerKey = null,
            Action<Exception> faultHandler = null)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            Type eventType = typeof(TEvent);
            if (!_byType.TryGetValue(eventType, out List<Subscription> list))
            {
                list = new List<Subscription>();
                _byType[eventType] = list;
            }

            var sub = new Subscription(
                this,
                eventType,
                (int)priority,
                ++_nextSeq,
                ownerKey,
                handler,
                faultHandler);

            int insertAt = list.Count;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Priority > sub.Priority)
                {
                    insertAt = i;
                    break;
                }
            }
            list.Insert(insertAt, sub);
            return sub;
        }

        public void UnsubscribeOwner(string ownerKey)
        {
            if (string.IsNullOrEmpty(ownerKey)) return;
            foreach (List<Subscription> list in _byType.Values)
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(list[i].OwnerKey, ownerKey, StringComparison.OrdinalIgnoreCase))
                    {
                        list[i].Disposed = true;
                        list.RemoveAt(i);
                    }
                }
            }
        }

        public bool HasSubscribers<TEvent>()
        {
            return _byType.TryGetValue(typeof(TEvent), out List<Subscription> list) && list.Count > 0;
        }

        public void Publish<TEvent>(TEvent evt)
        {
            if (evt == null) return;
            if (!_byType.TryGetValue(typeof(TEvent), out List<Subscription> list) || list.Count == 0)
                return;

            if (_publishDepth >= MaxEventDepth)
            {
                _log?.Invoke("[EventBus] Dropped re-entrant event " + typeof(TEvent).Name + " (depth " + _publishDepth + " >= " + MaxEventDepth + ")");
                return;
            }

            Subscription[] snapshot = list.ToArray();
            _publishDepth++;
            try
            {
                for (int i = 0; i < snapshot.Length; i++)
                {
                    Subscription sub = snapshot[i];
                    if (sub.Disposed) continue;
                    try
                    {
                        ((Action<TEvent>)sub.Handler)(evt);
                    }
                    catch (Exception ex)
                    {
                        if (sub.FaultHandler != null)
                        {
                            try { sub.FaultHandler(ex); } catch { }
                        }
                        else
                        {
                            _log?.Invoke("[EventBus] Unhandled exception in " + typeof(TEvent).Name +
                                (string.IsNullOrEmpty(sub.OwnerKey) ? "" : (" (" + sub.OwnerKey + ")")) + ": " + ex.Message);
                        }
                    }
                }
            }
            finally
            {
                _publishDepth--;
            }
        }

        private void RemoveSubscription(Subscription sub)
        {
            if (sub == null) return;
            if (_byType.TryGetValue(sub.EventType, out List<Subscription> list))
                list.Remove(sub);
        }
    }
}
