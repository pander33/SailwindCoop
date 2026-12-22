using System;
using System.Collections.Generic;
using System.Threading;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    internal static partial class ModApiRuntime
    {
        private static int _worldOperationThreadId;

        // The two numerical IDs remain ordinary mod messages on legacy connections.
        internal static bool IsWorldOperationMessage(uint mod, ushort id)
        {
            if (!ModWorldOperationWire.IsOpcode(id)) return false;
            lock (Sync)
                return Endpoints.TryGetNegotiated(mod, out var entry) &&
                    (entry.NegotiatedFlags & ModWorldOperationWire.NegotiatedFlag) != 0;
        }

        internal sealed class ModWorldOperationsPort : IModWorldOperationPort
        {
            private readonly ModHandle _owner;
            internal ModWorldOperationsPort(ModHandle owner) => _owner = owner;
            public double Now => SafeRealtime();
            public void Fault(string site, Exception error) => _owner.Faults.RecordFault(site, NowMs(), error);

            public bool TryGetRoute(bool forWrite, out ModWorldOperationRoute route)
            {
                route = default;
                if (Environment.CurrentManagedThreadId != Volatile.Read(ref _worldOperationThreadId) ||
                    _teardownInProgress || !_sessionActiveFlag || !_sessionStartedEmitted ||
                    _owner.Faults.IsTripped || _owner.ScopeService.WorldStatus == ModWorldStatus.Inactive ||
                    !SessionGateway.IsGameplayConnected() || !GameState.playing || GameState.currentlyLoading)
                    return false;

                var coop = CoopBehaviour.Instance;
                if (coop == null) return false;
                var client = coop.Dedicated;
                var authority = coop.Authority;
                if (client == null ||
                    forWrite && authority?.HasBubbleAssignment != true)
                    return false;

                lock (Sync)
                {
                    if (!Endpoints.TryGetNegotiated(_owner.ModId, out var effective) ||
                        effective.SchemaVersion != _owner.SchemaVersion || effective.Requirement != _owner.Spec.Requirement ||
                        (effective.NegotiatedFlags & ModWorldOperationWire.NegotiatedFlag) == 0)
                        return false;
                }

                ModWorldOperationRoute witness = default;
                // Reading API availability must not create/acquire a new identity slot on a detached scene.
                bool live = LocalInstanceSlot.WithActiveLease(slot =>
                {
                    witness = new ModWorldOperationRoute(client, client.JoinTicket, client.SessionId,
                        client.WorldId, client.WorldEpoch, client.PlayerId, slot, client.AssignedNetId,
                        authority?.ActiveBubbleId ?? 0, authority?.ActiveBubbleEpoch ?? 0);
                    return witness.IsValid;
                });
                route = witness;
                return live;
            }

            public uint? ObserveItemRevision(ModWorldOperationRoute route, uint itemId)
            {
                var client = (DedicatedClientSession)route.Client;
                if (!TryGetRoute(true, out var current) || !route.SameCut(current) ||
                    !client.ItemLedger.TryGet(itemId, out var item) || item.IsTombstone || item.Revision == 0)
                    return null;
                // A revision is an observation used for CAS, not a local authority proof.
                return item.Revision;
            }

            public Vector3 ToRealShore(ModWorldOperationRoute route, Vector3 local)
            {
                if (!TryGetRoute(true, out var current) || !route.SameCut(current) || !CoordSpace.Ready)
                    throw new InvalidOperationException("The shoreline coordinate frame is not ready.");
                return CoordSpace.LocalToReal(local);
            }

            public double? ReadSharedGameHours(ModWorldOperationRoute route)
            {
                if (!TryGetRoute(true, out var current) || !route.SameCut(current) || !ModApiRuntime.TryGetSharedGameHours(out double hours))
                    return null;
                return hours;
            }

            public bool TrySend(ModWorldOperationRoute route, bool statusOnly, byte[] payload)
            {
                if (!TryGetRoute(!statusOnly, out var current) ||
                    !(statusOnly ? route.SameSession(current) : route.SameCut(current))) return false;
                ((DedicatedClientSession)route.Client).Send(new ModPacketReliableMsg
                {
                    RoutingTarget = ModRoutingTarget.ToWorldServer,
                    ModId = _owner.ModId,
                    MessageId = ModWorldOperationWire.RequestId,
                    PeerNetId = route.Actor,
                    BubbleEpoch = statusOnly ? 0u : route.BubbleEpoch,
                    Payload = payload,
                }, DeliveryMethod.ReliableOrdered);
                return true;
            }
        }

        private static void OnWorldOperationPacket(ModPacketReliableMsg msg, NetPeer fromPeer)
        {
            var coop = CoopBehaviour.Instance;
            if (coop == null) return;
            var client = coop.Dedicated;
            if (msg.MessageId != ModWorldOperationWire.ResponseId ||
                msg.RoutingTarget != ModRoutingTarget.ToSpecificPlayer || msg.PeerNetId != 1u ||
                msg.ScopeRef != 0 || client == null || client.ReceivingUnreliable || !client.IsServerPeer(fromPeer) ||
                !TryGetHandleById(msg.ModId, out var handle) ||
                !handle.WorldOperationsPort.TryGetRoute(false, out var route) ||
                !ReferenceEquals(route.Client, client) ||
                !ModWorldOperationWire.TryRead(msg.Payload, out ModWorldOperationWire.Reply reply)) return;
            handle.WorldOperations.Observe(route, reply);
        }

        // Collected on the game thread, executed outside the API lock along with normal receipt callbacks.
        private static void CollectWorldOperations(ModHandle owner, bool ending, Action<QueuedCallback> add, List<Action> scratch)
        {
            owner.WorldOperations.Collect(ending, scratch);
            foreach (Action run in scratch)
                add(new QueuedCallback
                {
                    TargetMod = owner, Site = "WorldOperationResult", IsTransactionCompletion = true, Invoke = run,
                });
            scratch.Clear();
        }
    }
}
