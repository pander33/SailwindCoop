using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    /// <summary>What <see cref="ModScopeService"/> needs from the running game.</summary>
    internal interface IModScopePort
    {
        bool IsSolo { get; }
        /// <summary>The endpoint can exchange scope announcements and assignments for this mod.</summary>
        bool IsReady { get; }
        /// <summary>Gameplay may use assignments from this connection, not just receive them.</summary>
        bool HasPublishedWorldSession { get; }
        Guid LocalPlayerId { get; }
        ushort[] SimulatedBoats { get; }
        bool SimulatesBoat(ushort boatIndex);
        bool ItemExists(uint itemId);
        bool ControlsItem(uint itemId);
        bool IsCrewmate(Guid playerId);
        Vector3 ToReal(Vector3 localPosition);
        void Send(BubbleControlEnvelopeMsg message);
        /// <summary>Runs the action with the other mod callbacks of this tick.</summary>
        void Post(Action action);
    }

    /// <summary>One mod's view of who is responsible for which state.</summary>
    internal sealed class ModScopeService : IModScopeService
    {
        private const float CheckSeconds = 0.25f; // The server regroups players at the same rate.

        private sealed class Place
        {
            internal Vector3 RealPosition;
            internal int Users;
        }

        private sealed class PlaceLease : IDisposable
        {
            private ModScopeService _owner;
            private readonly string _key;
            internal PlaceLease(ModScopeService owner, string key) { _owner = owner; _key = key; }

            public void Dispose()
            {
                ModScopeService owner = System.Threading.Interlocked.Exchange(ref _owner, null);
                owner?.Release(_key);
            }
        }

        private readonly uint _modId;
        private readonly string _modGuid;
        private readonly IModScopePort _port;
        private ModApiRuntime.ModScopePortView Shore => _port as ModApiRuntime.ModScopePortView;
        private readonly object _gate = new object();
        private readonly HashSet<ModStateKeyRef> _granted = new HashSet<ModStateKeyRef>(); // World and places.
        private readonly Dictionary<ModStateKeyRef, bool> _reported = new Dictionary<ModStateKeyRef, bool>();
        private readonly Dictionary<string, Place> _places = new Dictionary<string, Place>(StringComparer.Ordinal);
        // Owned items among the keys this mod has actually watched, sampled by the normal scope tick.
        // F8 never asks IsAuthorityFor: looking at a shore item there would send/renew an interest.
        private int _sampledItems = -1, _sampledOwnedItems;
        private long _sampleGeneration;
        private bool _executorReady;
        private bool _announced;
        private bool _reportQueued;
        private long _sessionGeneration;
        private float _sinceCheck;

        internal ModScopeService(uint modId, string modGuid, IModScopePort port)
        {
            _modId = modId;
            _modGuid = modGuid;
            _port = port;
            _reported[ModStateKeyRef.Global()] = false;
        }

        public event Action<ModStateKeyRef, bool> AuthorityChanged;

        public ModWorldStatus WorldStatus => ModSyncOwnership.StatusOf(_modGuid);

        public bool IsCrewmate(Guid playerId) =>
            playerId != Guid.Empty && (playerId == _port.LocalPlayerId || _port.IsCrewmate(playerId));

        public bool IsAuthorityFor(ModStateKeyRef key)
        {
            bool now, retain = true;
            if (key.Scope == ModStateScope.Item && Shore != null && !_port.IsSolo)
            {
                if (_port.IsReady) now = Shore.ReadItem(key.ItemId, true, out retain);
                else now = retain = false;
            }
            else now = Evaluate(key);
            lock (_gate)
                if (retain && !_reported.ContainsKey(key)) _reported[key] = now;
            return now;
        }

        private bool Evaluate(ModStateKeyRef key)
        {
            if (_port.IsSolo) return true;
            if (!_port.IsReady || !_port.HasPublishedWorldSession) return false;
            switch (key.Scope)
            {
                case ModStateScope.Vessel: return _port.SimulatesBoat(key.BoatIndex);
                case ModStateScope.Item: return _port.ControlsItem(key.ItemId);
                case ModStateScope.Player: return key.PlayerId != Guid.Empty && key.PlayerId == _port.LocalPlayerId;
                case ModStateScope.Global: lock (_gate) return _executorReady && _granted.Contains(key);
                default: lock (_gate) return _granted.Contains(key);
            }
        }

        public void SetWorldExecutorReady(bool ready)
        {
            lock (_gate)
            {
                if (_executorReady == ready) return;
                _executorReady = ready;
                _sinceCheck = CheckSeconds; // The grant itself stays until the server withdraws it.
                if (!CanSend) return;
            }
            _port.Send(ModScopeWire.WriteExecutorReady(_modId, ready));
        }

        public IDisposable AcquireScene(string sceneKey, Vector3 localPosition)
        {
            if (!ModScopeWire.IsValidCoord(localPosition.x) || !ModScopeWire.IsValidCoord(localPosition.y) || !ModScopeWire.IsValidCoord(localPosition.z))
                return null;
            ModStateKeyRef key = ModStateKeyRef.Scene(sceneKey);
            Vector3 real = _port.ToReal(localPosition);
            if (!ModScopeWire.IsValidCoord(real.x) || !ModScopeWire.IsValidCoord(real.y) || !ModScopeWire.IsValidCoord(real.z))
                return null;
            bool send;
            lock (_gate)
            {
                if (!_reported.ContainsKey(key)) _reported[key] = false;
                if (_places.TryGetValue(key.SceneKey, out Place place)) send = false;
                else
                {
                    _places[key.SceneKey] = place = new Place { RealPosition = real };
                    send = CanSend;
                }
                place.Users++;
            }
            if (send) SendPlace(key.SceneKey, real, acquire: true);
            return new PlaceLease(this, key.SceneKey);
        }

        private void Release(string key)
        {
            Vector3 real;
            lock (_gate)
            {
                if (!_places.TryGetValue(key, out Place place) || --place.Users > 0) return;
                _places.Remove(key);
                // The grant stays: a group's leader is responsible while any member still uses the place.
                real = place.RealPosition;
                if (!CanSend) return;
            }
            SendPlace(key, real, acquire: false);
        }

        // Before the announcement a request waits for it, so nothing is sent twice after a reconnect.
        private bool CanSend => _announced && _port.IsReady;

        private void SendPlace(string key, Vector3 real, bool acquire) =>
            _port.Send(ModScopeWire.WriteSceneRequest(_modId, key, real.x, real.y, real.z, acquire));

        internal void OnItemAuthority(ModItemScopeFrame frame)
        {
            Shore?.AcceptItem(frame);
            lock (_gate) _sinceCheck = CheckSeconds;
        }

        /// <summary>The server granted or withdrew responsibility for the world or a place.</summary>
        internal void OnAuthorityMessage(ModStateScope scope, string sceneKey, bool granted)
        {
            if (scope != ModStateScope.Global && string.IsNullOrEmpty(sceneKey)) return;
            ModStateKeyRef key = scope == ModStateScope.Global ? ModStateKeyRef.Global() : ModStateKeyRef.Scene(sceneKey);
            lock (_gate)
            {
                if (granted) _granted.Add(key); else _granted.Remove(key);
                if (!_reported.ContainsKey(key)) _reported[key] = false;
                _sinceCheck = CheckSeconds;
            }
        }

        /// <summary>The connection ended or starts anew. Requests stay and are sent again to the next session.</summary>
        internal void Reset()
        {
            Shore?.ResetItems();
            lock (_gate)
            {
                _granted.Clear();
                ForgetDiagnosticItemSample();
                ++_sessionGeneration; // A handler can end the session from inside AuthorityChanged.
                _announced = false;
                _reportQueued = false; // The callback queue is emptied with the session.
                _sinceCheck = CheckSeconds;
                foreach (ModStateKeyRef key in _reported.Keys.ToArray())
                    if (key.Scope != ModStateScope.Global && key.Scope != ModStateScope.Scene) _reported.Remove(key);
            }
        }

        internal void Tick(float dt)
        {
            Announce();
            lock (_gate)
            {
                _sinceCheck += dt;
                if (_sinceCheck < CheckSeconds) return;
                _sinceCheck = 0f;
            }
            Shore?.PruneItems();
            foreach (ushort boat in _port.SimulatedBoats)
            {
                ModStateKeyRef key = ModStateKeyRef.Vessel(boat);
                lock (_gate)
                    if (!_reported.ContainsKey(key)) _reported[key] = false;
            }
            bool post = SampleChanges();
            long generation;
            lock (_gate)
            {
                if (!post || _reportQueued) return;
                _reportQueued = true;
                generation = _sessionGeneration;
            }
            _port.Post(() => ReportChanges(generation));
        }

        private void Announce()
        {
            if (!_port.IsReady) return;
            KeyValuePair<string, Vector3>[] places;
            bool executor;
            lock (_gate)
            {
                if (_announced) return;
                _announced = true;
                executor = _executorReady;
                places = _places.Select(p => new KeyValuePair<string, Vector3>(p.Key, p.Value.RealPosition)).ToArray();
            }
            if (executor) _port.Send(ModScopeWire.WriteExecutorReady(_modId, true));
            foreach (KeyValuePair<string, Vector3> place in places) SendPlace(place.Key, place.Value, acquire: true);
        }

        private bool SampleChanges()
        {
            KeyValuePair<ModStateKeyRef, bool>[] known;
            long generation;
            lock (_gate) { known = _reported.ToArray(); generation = _sampleGeneration; }
            int items = 0, ownedItems = 0;
            bool changed = false;
            foreach (KeyValuePair<ModStateKeyRef, bool> entry in known)
            {
                bool now = Evaluate(entry.Key);
                if (entry.Key.Scope == ModStateScope.Item) { ++items; if (now) ++ownedItems; }
                if (now != entry.Value) changed = true;
                else if (!now && IsForgettable(entry.Key))
                    lock (_gate) _reported.Remove(entry.Key);
            }
            lock (_gate)
                if (generation == _sampleGeneration) { _sampledItems = items; _sampledOwnedItems = ownedItems; }
            return changed;
        }

        private bool IsForgettable(ModStateKeyRef key)
        {
            if (key.Scope == ModStateScope.Item) return !_port.ItemExists(key.ItemId) || Shore != null && !Shore.RetainsItem(key.ItemId);
            if (key.Scope != ModStateScope.Scene) return false;
            lock (_gate) return !_places.ContainsKey(key.SceneKey);
        }

        internal void ForgetDiagnosticItemSample()
        {
            lock (_gate)
            {
                _sampledItems = -1;
                _sampledOwnedItems = 0;
                ++_sampleGeneration;
            }
        }

        // Read-only snapshot for F8 diagnostics: touches neither port nor mod callbacks and exposes no place names.
        internal void ReadOwnedScopeCounts(out bool world, out int places, out int sampledItems, out int sampledOwnedItems)
        {
            lock (_gate)
            {
                sampledItems = _sampledItems;
                sampledOwnedItems = _sampledOwnedItems;
                world = _executorReady && _granted.Contains(ModStateKeyRef.Global());
                places = 0;
                foreach (ModStateKeyRef key in _granted)
                    if (key.Scope == ModStateScope.Scene) places++;
            }
        }

        private void ReportChanges(long generation)
        {
            ModStateKeyRef[] keys;
            lock (_gate)
            {
                if (generation != _sessionGeneration) return;
                _reportQueued = false;
                keys = _reported.Keys.ToArray();
            }
            // Snapshot keys, not grants: each mod callback may change the next key's owner.
            foreach (var key in keys)
            {
                lock (_gate) if (generation != _sessionGeneration) return;
                bool now = Evaluate(key);
                lock (_gate)
                {
                    if (generation != _sessionGeneration) return;
                    if (!_reported.TryGetValue(key, out var previous) || previous == now) continue;
                    _reported[key] = now;
                }
                var handlers = AuthorityChanged;
                if (handlers == null) continue;
                foreach (Action<ModStateKeyRef, bool> handler in handlers.GetInvocationList())
                {
                    lock (_gate) if (generation != _sessionGeneration) return;
                    handler(key, now); // Never call a mod under the scope lock.
                }
            }
        }
    }

    internal static partial class ModApiRuntime
    {

        private sealed partial class ModScopePort : IModScopePort
        {
            private readonly ModHandle _owner;
            internal ModScopePort(ModHandle owner) { _owner = owner; }

            public bool IsSolo => IsSoloWorld;

            public bool HasPublishedWorldSession => TryGetPublishedModWorld(out _, out _);

            public bool IsReady
            {
                get
                {
                    if (!IsInSession) return false;
                    lock (Sync)
                        return !Endpoints.IsInactive(_owner.ModId) && Endpoints.TryGetNegotiated(_owner.ModId, out NegotiatedModApiEntry entry) &&
                            (entry.NegotiatedFlags & ModScopeWire.ScopesNegotiated) != 0u;
                }
            }

            public Guid LocalPlayerId => CurrentLocalPlayerId();

            public ushort[] SimulatedBoats
            {
                get { lock (Sync) return ActiveSimulatedBoats.ToArray(); }
            }

            public bool SimulatesBoat(ushort boatIndex) => _owner.Authority.SimulatesBoat(boatIndex);

            public bool ItemExists(uint itemId) => _owner.Entities.TryGetItem(itemId, out _);

            // Neighbouring leaders can both be within reach of a shore item.
            // A local transform is not evidence that the server selected this actor.
            public bool ControlsItem(uint itemId) => ReadItem(itemId, false, out _);

            public bool IsCrewmate(Guid playerId)
            {
                CoopBehaviour coop = CoopBehaviour.Instance;
                CrewMemberDto[] members = coop == null ? null : coop.Dedicated?.LatestCrewRoster?.Members;
                return members != null && Array.Exists(members, member => member != null && member.PlayerId == playerId);
            }

            public Vector3 ToReal(Vector3 localPosition) => CoordSpace.LocalToReal(localPosition);

            public void Send(BubbleControlEnvelopeMsg message) =>
                SendBubbleControlEnvelope((ModBubbleControlSubType)message.SubType, message.Payload);

            public void Post(Action action)
            {
                lock (Sync)
                    QueuedCallbacks.Enqueue(new QueuedCallback { TargetMod = _owner, Site = "AuthorityChanged", Invoke = action });
            }
        }

        private static void ForEachScope(Action<ModScopeService> action)
        {
            ModHandle[] handles;
            lock (Sync) handles = OrderedHandles.ToArray();
            foreach (ModHandle handle in handles) action(handle.ScopeService);
        }

        internal static void OnScopeAuthorityMessage(byte[] payload)
        {
            if (ModItemScopeFrame.TryRead(payload, false, out var item))
            {
                if (TryGetHandleById(item.View.Mod, out var target)) target.ScopeService.OnItemAuthority(item);
                return;
            }
            if (ModScopeWire.TryReadAuthorityChanged(payload, out uint modId, out ModStateScope scope, out string sceneKey, out bool granted) &&
                TryGetHandleById(modId, out ModHandle handle))
                handle.ScopeService.OnAuthorityMessage(scope, sceneKey, granted);
        }
    }
}
