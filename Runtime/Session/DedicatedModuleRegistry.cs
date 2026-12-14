using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Modular lifecycle contract for client-side Dedicated session subsystems.
    /// Allows DedicatedClientSession to drive connection, world load, bubble role changes,
    /// ticks, packet routing, and deterministic reverse-order teardown without growing a monolith.
    /// </summary>
    public interface IDedicatedSyncModule
    {
        string ModuleId { get; }
        void RegisterPackets(DedicatedPacketRouter router);
        void OnConnected();
        void OnWorldLoaded();
        void OnBubbleRoleChanged(uint bubbleId, bool isLeader);
        void OnFrameTick(float dt);
        void OnFixedTick(float dt);
        void OnTeardown();
    }

    /// <summary>
    /// Base adapter with empty virtual hooks so Dedicated modules only override what they need.
    /// </summary>
    public abstract class DedicatedSyncModuleBase : IDedicatedSyncModule
    {
        public abstract string ModuleId { get; }
        public virtual void RegisterPackets(DedicatedPacketRouter router) { }
        public virtual void OnConnected() { }
        public virtual void OnWorldLoaded() { }
        public virtual void OnBubbleRoleChanged(uint bubbleId, bool isLeader) { }
        public virtual void OnFrameTick(float dt) { }
        public virtual void OnFixedTick(float dt) { }
        public virtual void OnTeardown() { }
    }

    /// <summary>
    /// Table-driven packet router for Dedicated client modules.
    /// </summary>
    public sealed class DedicatedPacketRouter
    {
        private readonly Dictionary<MsgType, Action<INetMessage, NetPeer>> _handlers =
            new Dictionary<MsgType, Action<INetMessage, NetPeer>>();

        public int HandlerCount => _handlers.Count;

        public void Register(MsgType type, Action<INetMessage, NetPeer> handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            _handlers[type] = handler;
        }

        public bool IsRegistered(MsgType type) => _handlers.ContainsKey(type);

        public bool TryDispatch(MsgType type, INetMessage message, NetPeer peer)
        {
            if (message == null) return false;
            if (_handlers.TryGetValue(type, out Action<INetMessage, NetPeer> handler))
            {
                handler(message, peer);
                return true;
            }
            return false;
        }

        public void Clear() => _handlers.Clear();
    }

    /// <summary>
    /// Flat-array-backed registry of <see cref="IDedicatedSyncModule"/> instances with
    /// fault-isolated notifications and deterministic reverse-order teardown.
    /// Zero UnityEngine dependencies so it can be tested directly in offline RuntimeSmoke.
    /// </summary>
    public sealed class DedicatedModuleRegistry
    {
        private readonly List<IDedicatedSyncModule> _list = new List<IDedicatedSyncModule>();
        private readonly HashSet<string> _ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private IDedicatedSyncModule[] _flat = Array.Empty<IDedicatedSyncModule>();
        private readonly Action<string> _logError;

        public DedicatedPacketRouter Router { get; } = new DedicatedPacketRouter();
        public int Count => _flat.Length;

        public DedicatedModuleRegistry(Action<string> logError = null)
        {
            _logError = logError;
        }

        public void Register(IDedicatedSyncModule module)
        {
            if (module == null) throw new ArgumentNullException(nameof(module));
            if (string.IsNullOrWhiteSpace(module.ModuleId))
                throw new ArgumentException("ModuleId must not be empty.", nameof(module));
            if (!_ids.Add(module.ModuleId))
                throw new InvalidOperationException("Duplicate Dedicated module id: " + module.ModuleId);
            _list.Add(module);
            _flat = _list.ToArray();
            module.RegisterPackets(Router);
        }

        public bool TryDispatchPacket(MsgType type, INetMessage message, NetPeer peer)
            => Router.TryDispatch(type, message, peer);

        public void NotifyConnected()
        {
            IDedicatedSyncModule[] arr = _flat;
            for (int i = 0; i < arr.Length; i++)
            {
                try { arr[i].OnConnected(); }
                catch (Exception ex) { _logError?.Invoke("[DedicatedModule:" + arr[i].ModuleId + "] OnConnected: " + ex.Message); }
            }
        }

        public void NotifyWorldLoaded()
        {
            IDedicatedSyncModule[] arr = _flat;
            for (int i = 0; i < arr.Length; i++)
            {
                try { arr[i].OnWorldLoaded(); }
                catch (Exception ex) { _logError?.Invoke("[DedicatedModule:" + arr[i].ModuleId + "] OnWorldLoaded: " + ex.Message); }
            }
        }

        public void NotifyBubbleRoleChanged(uint bubbleId, bool isLeader)
        {
            IDedicatedSyncModule[] arr = _flat;
            for (int i = 0; i < arr.Length; i++)
            {
                try { arr[i].OnBubbleRoleChanged(bubbleId, isLeader); }
                catch (Exception ex) { _logError?.Invoke("[DedicatedModule:" + arr[i].ModuleId + "] OnBubbleRoleChanged: " + ex.Message); }
            }
        }

        public void TickFrame(float dt)
        {
            IDedicatedSyncModule[] arr = _flat;
            for (int i = 0; i < arr.Length; i++)
            {
                try { arr[i].OnFrameTick(dt); }
                catch (Exception ex) { _logError?.Invoke("[DedicatedModule:" + arr[i].ModuleId + "] OnFrameTick: " + ex.Message); }
            }
        }

        public void TickFixed(float dt)
        {
            IDedicatedSyncModule[] arr = _flat;
            for (int i = 0; i < arr.Length; i++)
            {
                try { arr[i].OnFixedTick(dt); }
                catch (Exception ex) { _logError?.Invoke("[DedicatedModule:" + arr[i].ModuleId + "] OnFixedTick: " + ex.Message); }
            }
        }

        /// <summary>
        /// Tears down all registered modules in reverse registration order, isolating faults
        /// so a failure in one module never skips cleanup of earlier modules.
        /// </summary>
        public void TeardownAll()
        {
            IDedicatedSyncModule[] arr = _flat;
            for (int i = arr.Length - 1; i >= 0; i--)
            {
                try { arr[i].OnTeardown(); }
                catch (Exception ex) { _logError?.Invoke("[DedicatedModule:" + arr[i].ModuleId + "] OnTeardown: " + ex.Message); }
            }
        }
    }
}
