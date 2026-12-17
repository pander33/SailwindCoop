using System;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Shared authority and transport gateway bridging Sync modules over both legacy P2P (CoopNet)
    /// and standalone/embedded WorldServer sessions (DedicatedClientSession + IAuthorityContext).
    /// </summary>
    internal static class SessionGateway
    {
        public static bool IsDedicatedActive => CoopBehaviour.Instance?.IsDedicatedActive == true;

        // Remote WorldServer clients share a handshake. Only a local Embedded owner can
        // distinguish its own host, including the reconnect window before Playing.
        internal static bool IsRemoteDedicatedWorld
        {
            get
            {
                var coop = CoopBehaviour.Instance;
                return coop != null && coop.IsDedicatedWorldContext && !coop.IsBubbleHosting &&
                    coop.Dedicated?.IsLocalEmbeddedOwner != true;
            }
        }

        public static bool IsDedicatedPlaying => CoopBehaviour.Instance?.IsDedicatedPlaying == true;
        internal static bool AtomicCargoCredit => CoopBehaviour.Instance?.Dedicated?.SupportsAtomicCargoCredit == true;

        public static bool IsConnected(CoopNet net) =>
            (net != null && net.State == LinkState.Connected) || IsDedicatedPlaying;

        public static bool IsAwaitingWorldSync(CoopNet net) =>
            net != null && net.Role == Role.Client && CoopBehaviour.Instance?.ClientAwaitingWorldSync == true;

        public static bool IsGameplayConnected(CoopNet net) =>
            IsConnected(net) && !IsAwaitingWorldSync(net);

        public static bool IsP2PHost(CoopNet net) =>
            !IsDedicatedActive && net != null && net.Role == Role.Host && net.State == LinkState.Connected;

        public static bool IsP2PClientOrDedicated(CoopNet net) =>
            IsDedicatedPlaying || (!IsDedicatedActive && net != null && net.Role == Role.Client && net.State == LinkState.Connected && !IsAwaitingWorldSync(net));

        public static bool IsBubbleLeader(CoopNet net)
        {
            IAuthorityContext auth = CoopBehaviour.Instance?.Authority;
            if (auth != null && auth.HasBubbleAssignment) return auth.IsBubbleLeader;
            return !IsDedicatedActive && net != null && net.Role == Role.Host;
        }

        public static bool IsBubbleMember(CoopNet net)
        {
            IAuthorityContext auth = CoopBehaviour.Instance?.Authority;
            if (auth != null && auth.HasBubbleAssignment) return IsConnected(net) && !auth.IsBubbleLeader;
            return !IsDedicatedActive && net != null && net.Role == Role.Client && !IsAwaitingWorldSync(net);
        }

        public static bool SimulatesBoat(CoopNet net, ushort boatId)
        {
            IAuthorityContext auth = CoopBehaviour.Instance?.Authority;
            if (auth != null && auth.HasBubbleAssignment)
                return boatId == BoatLocator.NoBoat ? auth.IsBubbleLeader : auth.SimulatesBoat(boatId);
            return !IsDedicatedActive && net != null && net.Role == Role.Host;
        }

        public static bool DrivesRemoteBoat(CoopNet net, ushort boatId)
        {
            IAuthorityContext auth = CoopBehaviour.Instance?.Authority;
            if (auth != null && auth.HasBubbleAssignment)
                return IsConnected(net) && (boatId == BoatLocator.NoBoat ? !auth.IsBubbleLeader : auth.DrivesRemoteBoat(boatId));
            return !IsDedicatedActive && net != null && net.Role == Role.Client && !IsAwaitingWorldSync(net);
        }

        /// <summary>
        /// True if <paramref name="boatId"/> is a vessel tracked by <c>WorldServer.Database</c>
        /// (or always true outside Dedicated/Embedded sessions). Unpurchased showroom hulls and
        /// unindexed sub-hulls return false so wire poses fall back to <see cref="CoordFrame.World"/>
        /// instead of being dropped by <c>WorldServer</c>.
        /// </summary>
        public static bool IsDedicatedKnownVessel(ushort boatId)
        {
            if (!IsDedicatedActive) return true;
            if (boatId == 0 || boatId == BoatLocator.NoBoat) return false;
            var bubbles = CoopBehaviour.Instance?.Dedicated?.Bubbles;
            return bubbles != null && bubbles.TryGetKnownVesselState(boatId, out _);
        }

        /// <summary>
        /// True if <paramref name="boatId"/> is actively simulated or slaved in the current
        /// Dedicated/Embedded bubble (matching <c>ActiveBubble.SimulatedBoatIndices</c> on the server),
        /// or always true outside Dedicated/Embedded sessions.
        /// </summary>
        public static bool IsDedicatedBubbleBoat(CoopNet net, ushort boatId)
        {
            if (!IsDedicatedActive) return true;
            if (boatId == 0 || boatId == BoatLocator.NoBoat) return false;
            return SimulatesBoat(net, boatId) || DrivesRemoteBoat(net, boatId);
        }

        public static uint LocalNetId(CoopNet net)
        {
            DedicatedClientSession ded = CoopBehaviour.Instance?.Dedicated;
            if (ded != null && ded.IsActive && ded.AssignedNetId != 0u) return ded.AssignedNetId;
            return net != null ? net.MyNetId : 0u;
        }

        public static uint SenderNetId(CoopNet net, NetPeer peer)
        {
            if (IsDedicatedActive)
                return CoopBehaviour.Instance.Dedicated.Bubbles.CurrentEnvelopeSenderNetId;
            return net != null ? net.PlayerNetIdForPeer(peer) : 0u;
        }

        public static string GetPlayerName(CoopNet net, uint netId)
        {
            if (netId == 0u) return "Player";
            var ded = CoopBehaviour.Instance?.Dedicated;
            if (ded != null && ded.IsActive)
            {
                string dedName = ded.ResolveOnlinePlayerName(netId);
                if (!string.IsNullOrEmpty(dedName)) return dedName;
                if (netId == ded.AssignedNetId)
                {
                    string localName = Plugin.Cfg?.PlayerName?.Value;
                    if (!string.IsNullOrWhiteSpace(localName)) return localName;
                }
                return "Player #" + netId;
            }
            return net != null ? net.GetPlayerName(netId) : ("Player #" + netId);
        }

        public static bool IsFromServerOrHost(CoopNet net, NetPeer peer)
        {
            var ded = CoopBehaviour.Instance?.Dedicated;
            if (ded != null && (IsDedicatedPlaying || IsDedicatedCatchingUp))
                return ded.IsServerPeer(peer);
            return net != null && net.IsHostPeer(peer);
        }

        public static bool IsServerPushInDedicated(CoopNet net, NetPeer peer = null)
        {
            var ded = CoopBehaviour.Instance?.Dedicated;
            if (ded == null || !ded.IsActive) return false;
            if (ded.Bubbles.CurrentEnvelopeSenderNetId != 0u) return false;
            return peer == null || ded.IsServerPeer(peer);
        }

        public static bool IsEconomyAuthority(CoopNet net)
        {
            if (IsP2PHost(net)) return true;
            var ded = CoopBehaviour.Instance?.Dedicated;
            return IsDedicatedPlaying && ded != null && ded.IsEconomyAuthority;
        }

        public static void Send(CoopNet net, INetMessage msg, DeliveryMethod method)
        {
            if (IsDedicatedPlaying)
            {
                CoopBehaviour.Instance.Dedicated.Send(msg, method);
                return;
            }
            net?.Broadcast(msg, method);
        }

        public static void Broadcast(CoopNet net, INetMessage msg, DeliveryMethod method) => Send(net, msg, method);

        public static void Send(CoopNet net, NetPeer targetPeer, INetMessage msg, DeliveryMethod method)
        {
            if (IsDedicatedPlaying)
            {
                CoopBehaviour.Instance.Dedicated.Send(msg, method);
                return;
            }
            if (targetPeer != null) targetPeer.Send(msg, method);
        }

        internal static bool SendOfficeWages(WorldAdminEnvelopeMsg msg) =>
            CoopBehaviour.Instance?.Dedicated?.SendOfficeWages(msg) == true;

        public const ushort BubbleRelayExcludeSenderSubType = 0x5201;

        [ThreadStatic]
        private static NetDataWriter _relayWriter;

        public static bool CanSendUnreliable(CoopNet net) =>
            IsDedicatedPlaying
                ? (CoopBehaviour.Instance?.Dedicated?.IsConnected == true)
                : (net != null && net.State == LinkState.Connected);

        public static bool IsReceivingUnreliable(CoopNet net) =>
            IsDedicatedActive
                ? (CoopBehaviour.Instance?.Dedicated?.ReceivingUnreliable == true)
                : (net != null && net.ReceivingUnreliable);

        public static void RelayBubbleOrP2P(CoopNet net, INetMessage msg, NetPeer exceptPeer, DeliveryMethod method)
        {
            if (IsDedicatedPlaying)
            {
                if (!IsBubbleLeader(net) || msg == null || ItemSync.Instance?.BlockHandoverItemMessage(msg) == true) return;
                var ded = CoopBehaviour.Instance?.Dedicated;
                if (ded == null) return;
                uint originSender = ded.Bubbles.CurrentEnvelopeSenderNetId;
                if (originSender != 0u)
                {
                    var writer = _relayWriter ?? (_relayWriter = new NetDataWriter());
                    writer.Reset();
                    writer.Put(originSender);
                    writer.Put((byte)msg.Type);
                    msg.Serialize(writer);
                    ded.Send(new BubbleControlEnvelopeMsg
                    {
                        SubType = BubbleRelayExcludeSenderSubType,
                        Payload = writer.CopyData(),
                    }, method);
                    return;
                }
                ded.Send(msg, method);
                return;
            }
            net?.RelayExcept(msg, exceptPeer, method);
        }

        public static bool IsDedicatedCatchingUp =>
            CoopBehaviour.Instance?.Dedicated?.State == DedicatedClientState.WaitingCatchUp;

        public static bool IsP2PHostOrDedicated(CoopNet net) => IsP2PHost(net) || IsDedicatedPlaying;

        public static bool IsAuthorityForGlobalWorld(CoopNet net) => IsP2PHost(net);

        public static bool IsAuthorityForBoat(CoopNet net, ushort boatIndex) => SimulatesBoat(net, boatIndex);

        public static bool IsHostOrBubbleLeader(CoopNet net) => IsConnected(net) && IsBubbleLeader(net);

        public static bool IsClientOrBubbleMember(CoopNet net) => IsBubbleMember(net);

        public static bool IsClientOrDedicatedActive(CoopNet net) =>
            IsDedicatedActive || (!IsDedicatedActive && net != null && net.Role == Role.Client &&
            (net.State == LinkState.Connected || net.State == LinkState.Handshaking || net.State == LinkState.Connecting));

        public static bool IsGuestWorld(CoopNet net)
        {
            var coop = CoopBehaviour.Instance;
            if (IsDedicatedActive)
                return coop?.IsInOwnHostedBubbleWorld != true;
            if (coop?.SaveTransfer?.LoadingHostWorld == true)
                return true;
            return net != null && net.Role == Role.Client &&
                (coop?.PendingJoinLeavesHostCopy == true || net.State == LinkState.Connected);
        }

        public static bool CanReceiveModState(CoopNet net) =>
            IsConnected(net) || IsDedicatedCatchingUp;

        public static bool CanReceiveClientModState(CoopNet net) =>
            IsP2PClientOrDedicated(net) || IsDedicatedCatchingUp;

        public static bool SupportsTradeBookQuotes => CoopBehaviour.Instance?.Dedicated?.SupportsTradeBookQuotes == true;
        internal static bool SupportsVanillaWarehouseStockFence => CoopBehaviour.Instance?.Dedicated?.SupportsVanillaWarehouseStockFence == true;
        internal static bool SupportsShelfReservations => CoopBehaviour.Instance?.Dedicated?.SupportsShelfReservations == true;

        public static bool HasRemoteModFeature(CoopNet net, ModFeatures feature)
        {
            if (feature == ModFeatures.None) return false;
            var ded = CoopBehaviour.Instance?.Dedicated;
            if (ded != null && ded.IsActive)
                return (BubbleAssignMsg.FilterRemoteFeatures(ded.EffectiveModFeatures,
                    ded.SupportsBubbleModProducers, ded.Bubbles.ProducerFeatures) & feature) == feature;
            return net != null && net.State == LinkState.Connected && (net.HostModFeatures & feature) == feature;
        }

        public static bool HasPeerModFeature(CoopNet net, NetPeer peer, ModFeatures feature)
        {
            if (feature == ModFeatures.None) return false;
            if (IsDedicatedPlaying || IsDedicatedCatchingUp)
                return HasRemoteModFeature(net, feature);
            return net != null && peer != null && (net.FeaturesOf(peer) & feature) == feature;
        }

        public static bool HasAnyModPeer(CoopNet net, ModFeatures feature)
        {
            if (IsDedicatedPlaying)
                return HasRemoteModFeature(net, feature);
            return net != null && net.State == LinkState.Connected && net.HasModPeer(feature);
        }

        public static void SendMod(
            CoopNet net,
            INetMessage message,
            ModFeatures feature,
            DeliveryMethod method = DeliveryMethod.ReliableOrdered,
            NetPeer except = null)
        {
            if (message == null) return;
            if (IsDedicatedPlaying)
            {
                if (!HasRemoteModFeature(net, feature)) return;
                CoopBehaviour.Instance?.Dedicated?.Send(message, method);
                return;
            }
            net?.SendMod(message, feature, method, except);
        }

        public static void ReplyMod(
            CoopNet net,
            NetPeer targetPeer,
            INetMessage message,
            DeliveryMethod method = DeliveryMethod.ReliableOrdered)
        {
            if (message == null) return;
            if (IsDedicatedPlaying)
            {
                CoopBehaviour.Instance?.Dedicated?.Send(message, method);
                return;
            }
            if (targetPeer != null) targetPeer.Send(message, method);
        }

        public static void NotifyActor(
            CoopNet net,
            uint actorNetId,
            INetMessage message,
            DeliveryMethod method = DeliveryMethod.ReliableOrdered)
        {
            if (message == null) return;
            if (IsDedicatedPlaying)
            {
                CoopBehaviour.Instance?.Dedicated?.Send(message, method);
                return;
            }
            if (actorNetId != 0) net?.SendToPlayer(actorNetId, message, method);
        }

        public static void SendToAuthorityOrBroadcast(
            CoopNet net,
            INetMessage message,
            DeliveryMethod method = DeliveryMethod.ReliableOrdered) => Send(net, message, method);
    }
}
