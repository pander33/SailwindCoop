using System;
using System.Text;
using SailwindCoop.Net;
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
        public int ProtocolVersion => Topology == SessionTopology.Offline ? 0 :
            Protocol.VersionForHost(Topology != SessionTopology.LegacyP2P);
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

                bool dedicated = view.Topology != SessionTopology.LegacyP2P;
                if (dedicated)
                {
                    if (!Endpoints.TryGetNegotiated(h.ModId, out NegotiatedModApiEntry effective))
                        return view.Result("MissingCapability", "NotNegotiated");
                    if (Endpoints.IsInactive(h.ModId))
                        return view.Result("Disabled", "InactiveInWorld");
                    if (effective.SchemaVersion != h.SchemaVersion)
                        return view.Result("Mismatch", "SessionSchema");
                    if (effective.Requirement != h.Spec.Requirement)
                        return view.Result("Mismatch", "SessionPolicy");
                }
                ushort endpoint = dedicated ? Endpoints.GetServerEndpointSchemaVersion(h.ModId) : (ushort)0;
                Endpoints.CheckPeerSchemas(h.ModId, h.SchemaVersion, CurrentLocalNetId(), out bool compatible, out bool mismatch);
                if (mismatch && h.Spec.Requirement != ModRequirementPolicy.ClientOptional)
                    return view.Result("Mismatch", "PeerSchema");
                if (endpoint != 0 && endpoint != h.SchemaVersion && !compatible)
                    return view.Result("Mismatch", "EndpointSchema");

                // Content declarations require both server approval and hydrated local templates.
                // A negotiated transport on its own must not turn a missing shop into a green light.
                if (ContentMods.TryGetValue(h.ModId, out ContentPackage package))
                {
                    if (!dedicated || !package.Negotiated)
                        return view.Result("MissingCapability", "WorldContentNotNegotiated");
                    if (!IsWorldContentReady(h.ModGuid))
                        return view.Result("Pending", "AwaitWorldContent");
                    view.WorldContentReady = view.ConsumablesReady = true;
                }
                else if (HasConsumableRegistration(h.ModGuid))
                {
                    if (dedicated && !_dedicatedSupply)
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

        // F8 reads this only at layout time. No payloads, player identities or config values.
        internal static string DescribeSession()
        {
            lock (Sync)
            {
                var session = new ModSessionCapabilities { Topology = CurrentTopology };
                var text = new StringBuilder("Coop ").Append(session.CoopVersion).Append(" | Bridge ")
                    .Append(session.BridgeVersion).Append(" | ");
                if (session.ProtocolVersion != 0)
                    text.Append(session.Topology).Append(" ").Append(session.ProtocolVersion);
                else
                    text.Append("No session (P2P ").Append(Protocol.ClassicP2PVersion)
                        .Append(", Dedicated ").Append(Protocol.Version).Append(')');
                if (OrderedHandles.Count == 0) text.Append("\nNo registered mods.");
                foreach (ModHandle handle in OrderedHandles)
                {
                    ModSessionCapabilities view = GetSessionCapabilities(handle.ModGuid);
                    int modStreams = 0;
                    foreach (OutboundStreamRecord s in OutboundStreams.Values)
                        if (s != null && s.ModId == handle.ModId && !s.Aborted) modStreams++;
                    text.Append('\n').Append(handle.ModGuid).Append(" schema ").Append(view.SchemaVersion)
                        .Append(" (").Append(handle.Spec.Requirement).Append("): ").Append(view.Status)
                        .Append(" / ").Append(view.Reason);
                    bool worldJoined = view.Topology == SessionTopology.Dedicated || view.Topology == SessionTopology.EmbeddedBubble;
                    AppendModSynchronization(text, handle, worldJoined);
                    if (view.HasCompatiblePeer) text.Append(" | peer");
                    if (view.HasServerEndpoint) text.Append(" | server");
                    if (view.ConsumablesReady) text.Append(" | consumables");
                    if (view.WorldContentReady) text.Append(" | world content");
                    text.Append(" | keys=").Append(handle.StateCache.Count);
                    if (modStreams > 0) text.Append(" | streams=").Append(modStreams);
                    if (handle.Faults.TotalErrors > 0 || handle.Faults.IsTripped)
                    {
                        text.Append(" | faults=").Append(handle.Faults.TotalErrors);
                        if (handle.Faults.IsTripped) text.Append(" (TRIPPED)");
                    }
                    AppendModBindingDiagnostics(text, handle.StateBindings.ReadDiagnostics());
                    AppendModScopeAndRefusalDiagnostics(text, handle, view);
                }
                return text.ToString();
            }
        }

        private static void AppendModScopeAndRefusalDiagnostics(StringBuilder text, ModHandle handle, ModSessionCapabilities view)
        {
            text.Append(" | Owned scopes: ");
            if (view.CanRunSolo)
            {
                text.Append("solo");
            }
            else if (!view.IsReady ||
                (view.Topology != SessionTopology.Dedicated && view.Topology != SessionTopology.EmbeddedBubble) ||
                !Endpoints.TryGetNegotiated(handle.ModId, out NegotiatedModApiEntry eff) ||
                (eff.NegotiatedFlags & ModScopeWire.ScopesNegotiated) == 0u)
            {
                text.Append("none");
            }
            else
            {
                handle.ScopeService.ReadOwnedScopeCounts(out bool ownsWorld, out int ownedPlaces);
                int ownedVessels = ActiveSimulatedBoats.Count;
                bool anyScope = false;
                if (ownsWorld) { text.Append("world"); anyScope = true; }
                if (ownedVessels > 0) { if (anyScope) text.Append(", "); text.Append("vessels=").Append(ownedVessels); anyScope = true; }
                if (ownedPlaces > 0) { if (anyScope) text.Append(", "); text.Append("places=").Append(ownedPlaces); anyScope = true; }
                if (!anyScope) text.Append("none");
            }

            int opPending = handle.WorldOperations.PendingCount;
            int opUnresolved = handle.WorldOperations.UnresolvedCount;
            if (opPending > 0 || opUnresolved > 0)
                text.Append(" | World ops: pending=").Append(opPending).Append(", unresolved=").Append(opUnresolved);

            string refusal = null;
            if (handle.WorldOperations.LastRefusalSeq >= handle.StateBindings.LastRefusalSeq &&
                !string.IsNullOrEmpty(handle.WorldOperations.LastRefusalReason))
                refusal = handle.WorldOperations.LastRefusalReason;
            else if (!string.IsNullOrEmpty(handle.StateBindings.LastRefusalReason))
                refusal = handle.StateBindings.LastRefusalReason;
            else if (!string.IsNullOrEmpty(handle.WorldOperations.LastRefusalReason))
                refusal = handle.WorldOperations.LastRefusalReason;
            if (!string.IsNullOrEmpty(refusal))
                text.Append(" | Last refusal: ").Append(refusal);
        }
    }
}
