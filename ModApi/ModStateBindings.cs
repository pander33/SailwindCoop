using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.ModApi
{
    internal static partial class ModApiRuntime
    {
        private sealed class ModStateBindingPort : IModStateBindingPort, IModStateBindingBodyPort
        {
            private readonly ModHandle _owner;
            internal ModStateBindingPort(ModHandle owner) { _owner = owner; }

            public bool IsAuthorityFor(ModStateKeyRef key) => IsInSession && _owner.Scopes.IsAuthorityFor(key);

            public void RefreshVesselBody(ushort slot)
            {
                // Keep the native Unity call behind the actual game-session boundary.
                if (IsInSession) RefreshBindingVesselBody(slot);
            }

            public bool IsLoaded(ModStateKeyRef key)
            {
                switch (key.Scope)
                {
                    case ModStateScope.Item: return _owner.Entities.TryGetItem(key.ItemId, out _);
                    case ModStateScope.Vessel: return _owner.Entities.TryGetBoatBody(key.BoatIndex, out _);
                    default: return true;
                }
            }

            public Guid Submit(IReadOnlyList<ModBindingWrite> writes)
            {
                CoopBehaviour coop = CoopBehaviour.Instance;
                if (coop == null || coop.Dedicated?.IsConnected != true) return Guid.Empty;
                foreach (ModBindingWrite write in writes)
                    if (write.Key.Scope == ModStateScope.Vessel &&
                        (!TryResolveVesselId(write.Key.BoatIndex, out Guid mapped) || mapped != write.VesselId))
                        return Guid.Empty;
                return SubmitTransactionInternal(_owner, Guid.Empty, isSavedKey: false, tx =>
                {
                    foreach (ModBindingWrite write in writes) tx.PutBound(write.Key, write.KeyId, write.Value, write.ExpectedRevision);
                }, result => _owner.StateBindings.OnReceipt(result.ClientRequestGuid, result.Status, result.Revisions));
            }

            public void Fault(string site, Exception error) => _owner.Faults.RecordFault(site, NowMs(), error);

            public void Warn(string message) => Plugin.Logger?.LogWarning("[ModApi][" + _owner.ModGuid + "] " + message);
        }

        private static void BindState(ModHandle owner, ModStateScope scope, ushort keyId, ModStateBinding binding)
        {
            if (!Enum.IsDefined(typeof(ModStateScope), scope)) throw new ArgumentOutOfRangeException(nameof(scope));
            if (binding != null && (binding.Capture == null || binding.Apply == null))
                throw new ArgumentException("A state binding needs Capture and Apply.", nameof(binding));
            owner.StateBindings.Bind(scope, keyId, binding);
            if (binding == null) return;
            CachedStateValue[] known; // The world may already have sent its values.
            lock (Sync)
            {
                if (scope == ModStateScope.Vessel)
                    foreach (ushort boatIndex in EntityBridge.GetVesselBoatIndices(0))
                        if (EntityBridge.TryResolveVesselId(boatIndex, out Guid vessel))
                            owner.StateBindings.MapVessel(boatIndex, vessel, true);
                known = owner.StateCache.Values.Where(v => v.Scope == scope && v.KeyId == keyId).ToArray();
            }
            foreach (CachedStateValue value in known)
                NotifyStateBinding(owner, new ModStateChangeEvent(value.Scope, value.KeyId, value.BoatIndex, value.VesselId, value.ItemId,
                    value.PlayerId, value.SceneKey, value.Revision, value.Deleted, value.FromServerPlugin, isBaseline: true, value.Value));
        }

        // Only records the value; the mod hears about it on its next tick.
        private static void NotifyStateBinding(ModHandle owner, ModStateChangeEvent ev)
        {
            if (!owner.StateBindings.IsBound(ev.Scope, ev.KeyId)) return;
            ModStateKeyRef key;
            switch (ev.Scope)
            {
                case ModStateScope.Vessel:
                    key = ModStateKeyRef.Vessel(ev.BoatIndex);
                    if (ev.VesselId != Guid.Empty)
                    {
                        if (!TryResolveVesselId(ev.BoatIndex, out Guid mapped) || mapped != ev.VesselId) return;
                        owner.StateBindings.MapVessel(ev.BoatIndex, ev.VesselId, true);
                    }
                    else if (TryResolveVesselId(ev.BoatIndex, out _)) return;
                    break;
                case ModStateScope.Item: key = ModStateKeyRef.Item(ev.ItemId); break;
                case ModStateScope.Player: key = ModStateKeyRef.Player(ev.PlayerId); break;
                case ModStateScope.Scene: key = ModStateKeyRef.Scene(ev.SceneKey); break;
                default: key = ModStateKeyRef.Global(); break;
            }
            owner.StateBindings.OnStored(key, ev.KeyId, ev.Value, ev.Revision, ev.Deleted);
        }

        private static void ForEachBinding(Action<ModStateBindingCore> action)
        {
            ModHandle[] handles;
            lock (Sync) handles = OrderedHandles.ToArray();
            foreach (ModHandle handle in handles)
                if (!handle.Faults.IsTripped) action(handle.StateBindings);
        }

        // A vessel is about to change hands and the server still accepts this player's writes.
        private static void FlushVesselBindings(ushort[] boats)
        {
            foreach (ushort boat in boats)
                ForEachBinding(bindings => bindings.Flush(ModStateKeyRef.Vessel(boat)));
        }

        internal static bool TryGetSharedGameHours(out double hours)
        {
            hours = 0;
            var coop = CoopBehaviour.Instance;
            if (coop == null) return false; // Unity can retain the managed shell after its scene object dies.
            var env = coop.Env;
            return env != null && env.TryGetSharedGameHours(out hours);
        }

        // Open on SessionStarted (before the first clock packet is fine). A later join on the
        // same client, or the same world opened by a replacement client, cannot revive this view.
        internal static Func<double?> OpenSessionBindingClock()
        {
            var coop = CoopBehaviour.Instance;
            if (coop == null) return null;
            var client = coop.Dedicated;
            if (client == null || !client.IsConnected || string.IsNullOrEmpty(client.WorldId)) return null;
            var ticket = client.JoinTicket;
            var world = client.WorldId;
            return () =>
            {
                var current = CoopBehaviour.Instance;
                if (current == null || !ReferenceEquals(current.Dedicated, client) || !client.IsConnected ||
                    client.JoinTicket != ticket || client.WorldId != world) return null;
                return CurrentBindingClockCut();
            };
        }

        private static double? CurrentBindingClockCut() =>
            TryGetSharedGameHours(out double hours) ? (double?)hours : null;

        // Sample and this binding use the same confirmed server hours, even in photo mode.
        private static void TickStateBindings()
        {
            if (!IsInSession || !TryGetSharedGameHours(out double hours)) return;
            float now = SafeRealtime();
            ForEachBinding(bindings => bindings.Tick(hours, now));
        }
    }
}
