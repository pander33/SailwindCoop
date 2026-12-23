using System;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;

namespace SailwindCoop.ModApi
{
    /// <summary>A point-in-time view. Query again after session, peer, or plugin changes.</summary>
    public sealed class ModSessionCapabilities
    {
        internal ModSessionCapabilities() { }
        public string CoopVersion => Plugin.Version;
        public int BridgeVersion => CoopModApiBridgeEntry.BridgeApiVersion;
        public SessionTopology Topology { get; internal set; }
        public int ProtocolVersion => Topology == SessionTopology.Offline ? 0 : Protocol.Version;
        public ushort SchemaVersion { get; internal set; }
        public string Status { get; internal set; }
        public string Reason { get; internal set; }
        public bool IsReady => Status == "Ready";
        public bool CanRunSolo => Status == "Offline";
        public bool HasCompatiblePeer { get; internal set; }
        public bool HasServerEndpoint { get; internal set; }
        public bool ConsumablesReady { get; internal set; }
        public bool WorldContentReady { get; internal set; }

        internal ModSessionCapabilities Result(string status, string reason)
        {
            Status = status;
            Reason = reason;
            return this;
        }
    }

    public static partial class CoopModApiBridgeEntry
    {
        // These are bridge-local readiness bits, not HelloExt flags or a new wire ABI.
        public static string GetSessionCapabilities(string modGuid, out string reason, out string version,
            out int protocol, out byte topology, out ushort schema, out uint features)
        {
            ModSessionCapabilities view = CoopModApi.GetSessionCapabilities(modGuid);
            reason = view.Reason;
            version = view.CoopVersion;
            protocol = view.ProtocolVersion;
            topology = (byte)view.Topology;
            schema = view.SchemaVersion;
            features = (view.HasServerEndpoint ? 1u : 0u) | (view.HasCompatiblePeer ? 2u : 0u) |
                       (view.ConsumablesReady ? 4u : 0u) | (view.WorldContentReady ? 8u : 0u);
            return view.Status;
        }
    }

    internal static partial class ModApiRuntime
    {
        internal static ModSessionCapabilities GetSessionCapabilities(string modGuid)
        {
            lock (Sync)
            {
                var view = new ModSessionCapabilities { Topology = CurrentTopology };
                if (string.IsNullOrWhiteSpace(modGuid) || !HandlesByGuid.TryGetValue(modGuid.Trim(), out ModHandle h))
                    return view.Result("NotRegistered", "RegisterBeforeJoining");
                view.SchemaVersion = h.SchemaVersion;
                if (h.Faults.IsTripped) return view.Result("Disabled", "CallbackErrors");
                if (!_sessionActiveFlag && !CoopModApiBridgeEntry.IsConsumableNetworkGame(h.ModGuid))
                    return view.Result("Offline", "Solo");
                if (!_sessionStartedEmitted || !IsInSession || view.Topology == SessionTopology.Offline)
                    return view.Result("Pending", "AwaitSessionStart");

                if (!Endpoints.TryGetNegotiated(h.ModId, out NegotiatedModApiEntry effective))
                    return view.Result("MissingCapability", "NotNegotiated");
                if (Endpoints.IsInactive(h.ModId))
                    return view.Result("Disabled", "InactiveInWorld");
                if (effective.SchemaVersion != h.SchemaVersion)
                    return view.Result("Mismatch", "SessionSchema");
                if (effective.Requirement != h.Spec.Requirement)
                    return view.Result("Mismatch", "SessionPolicy");
                ushort endpoint = Endpoints.GetServerEndpointSchemaVersion(h.ModId);
                Endpoints.CheckPeerSchemas(h.ModId, h.SchemaVersion, CurrentLocalNetId(), out bool compatible, out bool mismatch);
                if (mismatch && h.Spec.Requirement != ModRequirementPolicy.ClientOptional)
                    return view.Result("Mismatch", "PeerSchema");
                if (endpoint != 0 && endpoint != h.SchemaVersion && !compatible)
                    return view.Result("Mismatch", "EndpointSchema");

                // Content declarations require both server approval and hydrated local templates.
                // A negotiated transport on its own must not turn a missing shop into a green light.
                if (ContentMods.TryGetValue(h.ModId, out ContentPackage package))
                {
                    if (!package.Negotiated)
                        return view.Result("MissingCapability", "WorldContentNotNegotiated");
                    if (!IsWorldContentReady(h.ModGuid))
                        return view.Result("Pending", "AwaitWorldContent");
                    view.WorldContentReady = view.ConsumablesReady = true;
                }
                else if (HasConsumableRegistration(h.ModGuid))
                {
                    if (!_dedicatedSupply)
                        return view.Result("MissingCapability", "ConsumablesNotNegotiated");
                    if (!IsConsumableSessionReady(h.ModGuid))
                        return view.Result("Pending", "AwaitConsumables");
                    view.ConsumablesReady = true;
                }
                view.HasCompatiblePeer = compatible;
                view.HasServerEndpoint = endpoint == h.SchemaVersion;
                return view.Result("Ready", endpoint != 0 && !view.HasServerEndpoint ? "EndpointSchema" :
                    mismatch ? "OptionalPeerSchema" : compatible || view.HasServerEndpoint ? "Connected" : "NoCompatiblePeer");
            }
        }

        private static void AppendModSynchronization(StringBuilder text, ModHandle handle, bool worldJoined)
        {
            text.Append(" | World policy: ");
            if (!worldJoined)
                text.Append("not joined");
            else if (!Endpoints.TryGetNegotiated(handle.ModId, out NegotiatedModApiEntry effective))
                text.Append("not negotiated");
            else
            {
                // Use this client's applied Hello acknowledgement, not the separate adapter status
                // list. Its absence is not evidence that an unacknowledged mod is optional.
                uint flags = effective.NegotiatedFlags;
                ModWorldStatus status = ModWorldPolicy.StatusFromFlags(flags);
                // Old endpoints can negotiate ordinary APIs without reporting world policy.
                bool policyReported = status != ModWorldStatus.Optional || (flags & ModScopeWire.ScopesNegotiated) != 0;
                if (policyReported) text.Append(status);
                else text.Append("not reported by server");
                if (status == ModWorldStatus.Inactive)
                {
                    text.Append(" | Sync: inactive");
                    return;
                }
            }

            // Registration selects the sync owner, not whether it is running right now.
            text.Append(" | Sync declared: ").Append(ModSyncOwnership.SynchronizesItself(handle.ModGuid) ?
                "self-managed" : "adapter if installed");
        }

        private static void AppendModBindingDiagnostics(StringBuilder text, ModStateBindingCore.DiagnosticCounts counts)
        {
            text.Append("\n  State bindings: ");
            bool any = false;
            AppendScope("world", counts.World);
            AppendScope("vessel", counts.Vessels);
            AppendScope("item", counts.Items);
            AppendScope("player", counts.Players);
            AppendScope("place", counts.Places);
            if (!any) text.Append("none");
            text.Append(" | Queued changes: ").Append(counts.QueuedKeys)
                .Append(" | Awaiting receipts: ").Append(counts.AwaitingReceipts);

            void AppendScope(string label, int count)
            {
                if (count == 0) return;
                if (any) text.Append(", ");
                text.Append(label).Append('=').Append(count);
                any = true;
            }
        }

        // The F8 admission stamp belongs to a physical published client, join ticket, world/epoch and
        // local player/profile, not just Playing or a server address. Observing the slot never opens it.
        private static ModWorldOperationRoute _diagnosticAdmission;
        // Called under Sync on catch-up publication. Normally the handshake has already reset the
        // readers. A replaced admission can never inherit a history/sample even if no teardown ran.
        private static void PublishDiagnosticAdmission(ModWorldOperationRoute cut, uint actor, Guid player, string world)
        {
            var next = cut.IsValid && cut.Player == player && cut.Actor == actor &&
                string.Equals(cut.World, world, StringComparison.Ordinal) ? cut : default;
            if (_diagnosticAdmission.IsValid && !_diagnosticAdmission.SameSession(next))
                foreach (var handle in OrderedHandles)
                {
                    handle.DiagnosticHistory.Reset();
                    handle.ScopeService.ForgetDiagnosticItemSample();
                }
            _diagnosticAdmission = next;
        }

        private static ModWorldOperationRoute ReadPublishedDiagnosticRoute()
        {
            var coop = CoopBehaviour.Instance;
            var client = coop == null ? null : coop.Dedicated;
            if (client == null || !client.HasPublishedWorldSession || !client.IsConnected) return default;
            ModWorldOperationRoute route = default;
            LocalInstanceSlot.WithActiveLease(slot =>
            {
                route = new ModWorldOperationRoute(client, client.JoinTicket, client.SessionId, client.WorldId,
                    client.WorldEpoch, client.PlayerId, slot, client.AssignedNetId, 0, 0);
                return route.IsValid;
            });
            return route;
        }

        // F8 reads this only at layout time. No payloads, player identities or config values.
        internal static string DescribeSession()
        {
            var route = ReadPublishedDiagnosticRoute();
            lock (Sync)
            {
                var session = new ModSessionCapabilities { Topology = CurrentTopology };
                var text = new StringBuilder("Coop ").Append(session.CoopVersion).Append(" | Bridge ")
                    .Append(session.BridgeVersion).Append(" | ");
                if (HasDiagnosticAdmission(session, route))
                    text.Append(session.Topology).Append(" ").Append(session.ProtocolVersion);
                else if (session.Topology != SessionTopology.Offline)
                    text.Append("Awaiting current WorldServer admission");
                else
                    text.Append("No session (protocol ").Append(Protocol.Version).Append(')');
                if (OrderedHandles.Count == 0) text.Append("\nNo registered mods.");
                foreach (ModHandle handle in OrderedHandles)
                    AppendDiagnosticModRow(text, handle, GetSessionCapabilities(handle.ModGuid), route);
                return text.ToString();
            }
        }

        private static void AppendDiagnosticModRow(StringBuilder text, ModHandle handle, ModSessionCapabilities view,
            ModWorldOperationRoute route)
        {
            bool worldJoined = HasDiagnosticAdmission(view, route);
            if (!worldJoined && (view.Topology != SessionTopology.Offline || _sessionActiveFlag || _teardownInProgress))
            {
                // A stale Playing/endpoint registry isn't an admission. Keep immutable registration data only.
                // This display cut must not change the public capabilities snapshot exposed to mod authors.
                string wait = view.Topology != SessionTopology.Offline || _sessionStartedEmitted
                    ? "AwaitPublishedSession" : "AwaitSessionStart";
                view = new ModSessionCapabilities { SchemaVersion = view.SchemaVersion }.Result("Pending", wait);
            }
            int modStreams = 0;
            foreach (OutboundStreamRecord s in OutboundStreams.Values)
                if (s != null && s.ModId == handle.ModId && !s.Aborted) modStreams++;
            text.Append('\n').Append(handle.ModGuid).Append(" schema ").Append(view.SchemaVersion)
                .Append(" (").Append(handle.Spec.Requirement).Append("): ").Append(view.Status)
                .Append(" / ").Append(view.Reason);
            AppendModSynchronization(text, handle, worldJoined);
            if (view.HasCompatiblePeer) text.Append(" | peer");
            if (view.HasServerEndpoint) text.Append(" | server");
            if (view.ConsumablesReady) text.Append(" | consumables");
            if (view.WorldContentReady) text.Append(" | world content");
            text.Append(" | keys=").Append(worldJoined || view.CanRunSolo ? handle.StateCache.Count : 0);
            if (worldJoined && modStreams > 0) text.Append(" | streams=").Append(modStreams);
            if ((worldJoined || view.CanRunSolo) && (handle.Faults.TotalErrors > 0 || handle.Faults.IsTripped))
            {
                text.Append(" | faults=").Append(handle.Faults.TotalErrors);
                if (handle.Faults.IsTripped) text.Append(" (TRIPPED)");
            }
            var counts = handle.StateBindings.ReadDiagnostics();
            if (!worldJoined && !view.CanRunSolo)
                counts = new ModStateBindingCore.DiagnosticCounts(counts.World, counts.Vessels, counts.Items,
                    counts.Players, counts.Places, 0, 0);
            AppendModBindingDiagnostics(text, counts);
            AppendModScopeAndRefusalDiagnostics(text, handle, view, route);
        }

        private static bool HasDiagnosticAdmission(ModSessionCapabilities view, ModWorldOperationRoute route) =>
            (view.Topology == SessionTopology.Dedicated || view.Topology == SessionTopology.EmbeddedBubble) &&
            route.IsValid && _diagnosticAdmission.SameSession(route);

        private static void AppendModScopeAndRefusalDiagnostics(StringBuilder text, ModHandle handle, ModSessionCapabilities view,
            ModWorldOperationRoute route)
        {
            text.Append(" | Owned scopes: ");
            if (view.CanRunSolo)
            {
                text.Append("solo");
            }
            else if (!view.IsReady || !HasDiagnosticAdmission(view, route) ||
                !Endpoints.TryGetNegotiated(handle.ModId, out NegotiatedModApiEntry eff) ||
                (eff.NegotiatedFlags & ModScopeWire.ScopesNegotiated) == 0u)
            {
                text.Append("none");
            }
            else
            {
                handle.ScopeService.ReadOwnedScopeCounts(out bool ownsWorld, out int ownedPlaces,
                    out int sampledItems, out int sampledOwnedItems);
                text.Append("own player"); // Player scope is strictly the admitted local player, never the crew.
                if (ownsWorld) text.Append(", world");
                int ownedVessels = ActiveSimulatedBoats.Count;
                if (ownedVessels > 0) text.Append(", vessels=").Append(ownedVessels);
                if (ownedPlaces > 0) text.Append(", places=").Append(ownedPlaces);
                text.Append(" | Tracked items owned (last scope tick): ");
                if (sampledItems < 0) text.Append("not sampled");
                else text.Append(sampledOwnedItems).Append('/').Append(sampledItems);
            }

            if (!HasDiagnosticAdmission(view, route)) return;
            handle.WorldOperations.ReadDiagnosticCounts(route, out int opPending, out int opUnresolved);
            if (opPending > 0 || opUnresolved > 0)
                text.Append(" | World ops: pending=").Append(opPending).Append(", unresolved=").Append(opUnresolved);
            handle.DiagnosticHistory.AppendTo(text);
        }
    }
}
