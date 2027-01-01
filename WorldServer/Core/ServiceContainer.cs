using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Deterministic ordered tick participant driven by <see cref="WorldServerHost.Tick"/>.
    /// </summary>
    public interface ITickableService
    {
        int TickOrder { get; }
        void Tick(long logicNowMs, long wallNowMs);
    }

    /// <summary>
    /// Lightweight zero-dependency service registry shared across net46 (Embedded Host)
    /// and net10.0 (Dedicated Server) without pulling external DI assemblies into Unity Mono.
    /// </summary>
    public interface IServerServiceRegistry
    {
        void Register<TService>(TService instance) where TService : class;
        void RegisterCollectionItem<TContract>(TContract instance) where TContract : class;
        TService Get<TService>() where TService : class;
        bool TryGet<TService>(out TService service) where TService : class;
        IReadOnlyList<TContract> GetAll<TContract>() where TContract : class;
    }

    /// <summary>
    /// Explicit composition container for WorldServer services with deterministic reverse-order disposal.
    /// </summary>
    public sealed class ServiceContainer : IServerServiceRegistry, IDisposable
    {
        private readonly Dictionary<Type, object> _singletons = new Dictionary<Type, object>();
        private readonly Dictionary<Type, string> _singletonOwners = new Dictionary<Type, string>();
        private readonly Dictionary<Type, List<object>> _collections = new Dictionary<Type, List<object>>();
        private readonly List<IDisposable> _disposables = new List<IDisposable>();
        private sealed class ReferenceComparer : IEqualityComparer<object>
        {
            public new bool Equals(object left, object right) => ReferenceEquals(left, right);
            public int GetHashCode(object value) => RuntimeHelpers.GetHashCode(value);
        }
        private readonly HashSet<object> _trackedDisposables = new HashSet<object>(new ReferenceComparer());
        private bool _disposed;

        public void Register<TService>(TService instance) where TService : class
        {
            Register(instance, ownerKey: null);
        }

        public void Register<TService>(TService instance, string ownerKey) where TService : class
        {
            if (_disposed) throw new ObjectDisposedException(nameof(ServiceContainer));
            if (instance == null) throw new ArgumentNullException(nameof(instance));
            Type key = typeof(TService);
            // Plugin-owned services are singletons for their whole registered
            // lifetime. Replacing one would invalidate existing consumers and
            // lose the previous owner's disposal record. Internal composition
            // (no owner key) keeps its existing behavior.
            if (!string.IsNullOrEmpty(ownerKey) && _singletons.TryGetValue(key, out object previous))
            {
                if (ReferenceEquals(previous, instance) && _singletonOwners.TryGetValue(key, out string previousOwner) &&
                    string.Equals(previousOwner, ownerKey, StringComparison.OrdinalIgnoreCase))
                    return;
                throw new InvalidOperationException("Service is already registered: " + key.FullName);
            }
            _singletons[key] = instance;
            if (!string.IsNullOrEmpty(ownerKey))
                _singletonOwners[typeof(TService)] = ownerKey;
            else
                _singletonOwners.Remove(typeof(TService));
            TrackDisposable(instance);
        }

        public void UnregisterOwner(string ownerKey)
        {
            if (string.IsNullOrEmpty(ownerKey) || _singletonOwners.Count == 0) return;
            var remove = new List<Type>();
            foreach (var kv in _singletonOwners)
            {
                if (string.Equals(kv.Value, ownerKey, StringComparison.OrdinalIgnoreCase))
                    remove.Add(kv.Key);
            }
            var toDispose = new List<IDisposable>();
            for (int i = 0; i < remove.Count; i++)
            {
                _singletonOwners.Remove(remove[i]);
                if (_singletons.TryGetValue(remove[i], out object instance))
                {
                    _singletons.Remove(remove[i]);
                    if (instance is IDisposable disposable && !IsStillReferenced(instance))
                    {
                        _trackedDisposables.Remove(instance);
                        int trackedIndex = _disposables.FindIndex(x => ReferenceEquals(x, disposable));
                        if (trackedIndex >= 0) _disposables.RemoveAt(trackedIndex);
                        toDispose.Add(disposable);
                    }
                }
            }
            for (int i = toDispose.Count - 1; i >= 0; i--)
            {
                try { toDispose[i].Dispose(); } catch { }
            }
        }

        private bool IsStillReferenced(object instance)
        {
            foreach (object obj in _singletons.Values)
                if (ReferenceEquals(obj, instance)) return true;
            foreach (List<object> list in _collections.Values)
                for (int i = 0; i < list.Count; i++)
                    if (ReferenceEquals(list[i], instance)) return true;
            return false;
        }

        public void Register(Type serviceType, object instance)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(ServiceContainer));
            if (serviceType == null) throw new ArgumentNullException(nameof(serviceType));
            if (instance == null) throw new ArgumentNullException(nameof(instance));
            if (!serviceType.IsInstanceOfType(instance))
                throw new ArgumentException("Instance does not implement " + serviceType.FullName, nameof(instance));
            _singletons[serviceType] = instance;
            TrackDisposable(instance);
        }

        public void RegisterCollectionItem<TContract>(TContract instance) where TContract : class
        {
            if (_disposed) throw new ObjectDisposedException(nameof(ServiceContainer));
            if (instance == null) throw new ArgumentNullException(nameof(instance));
            Type key = typeof(TContract);
            if (!_collections.TryGetValue(key, out List<object> list))
            {
                list = new List<object>();
                _collections[key] = list;
            }
            for (int i = 0; i < list.Count; i++)
            {
                if (ReferenceEquals(list[i], instance))
                    return;
            }
            list.Add(instance);
            TrackDisposable(instance);
        }

        public TService Get<TService>() where TService : class
        {
            if (TryGet(out TService svc))
                return svc;
            throw new InvalidOperationException("Required service is not registered: " + typeof(TService).FullName);
        }

        public bool TryGet<TService>(out TService service) where TService : class
        {
            if (_singletons.TryGetValue(typeof(TService), out object obj) && obj is TService typed)
            {
                service = typed;
                return true;
            }
            service = null;
            return false;
        }

        internal bool HasDifferentIdentity(Type requested)
        {
            // A type in another private AssemblyLoadContext may have exactly
            // the same name and assembly name yet be a distinct CLR type.
            // Detect, never bridge or cast across those assembly identities.
            string assemblyName = requested.Assembly.GetName().Name;
            foreach (Type key in _singletons.Keys)
                if (key != requested && string.Equals(key.FullName, requested.FullName, StringComparison.Ordinal) &&
                    string.Equals(key.Assembly.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        public bool TryGet(Type serviceType, out object service)
        {
            if (serviceType != null && _singletons.TryGetValue(serviceType, out object obj))
            {
                service = obj;
                return true;
            }
            service = null;
            return false;
        }

        public IReadOnlyList<TContract> GetAll<TContract>() where TContract : class
        {
            if (!_collections.TryGetValue(typeof(TContract), out List<object> raw) || raw.Count == 0)
                return Array.Empty<TContract>();

            var result = new TContract[raw.Count];
            for (int i = 0; i < raw.Count; i++)
                result[i] = (TContract)raw[i];
            return result;
        }

        private void TrackDisposable(object instance)
        {
            if (instance is IDisposable disp && _trackedDisposables.Add(instance))
                _disposables.Add(disp);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            for (int i = _disposables.Count - 1; i >= 0; i--)
            {
                try { _disposables[i].Dispose(); } catch { }
            }
            _disposables.Clear();
            _trackedDisposables.Clear();
            _singletons.Clear();
            _singletonOwners.Clear();
            _collections.Clear();
        }
    }
}
