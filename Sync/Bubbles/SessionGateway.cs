using System;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    /// <summary>Client-side authority and routing for a WorldServer session.</summary>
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

        // Existing receive handlers must interpret the snapshot as a Dedicated
        // world (wallet, belt, vessel frames). This is not permission to send.
        public static bool IsDedicatedPlaying => CoopBehaviour.Instance?.IsDedicatedPlaying == true ||
            CoopBehaviour.Instance?.Dedicated?.IsReplayingWorld == true;
        internal static bool AtomicCargoCredit => CoopBehaviour.Instance?.Dedicated?.SupportsAtomicCargoCredit == true;

        public static bool IsConnected() => IsDedicatedPlaying;

        public static bool IsAwaitingWorldSync() => CoopBehaviour.Instance?.ClientAwaitingWorldSync == true;

        public static bool IsGameplayConnected() => CoopBehaviour.Instance?.IsDedicatedPlaying == true &&
            CoopBehaviour.Instance.Dedicated.IsConnected && !IsAwaitingWorldSync();

        public static bool IsBubbleLeader()
        {
            var auth = CoopBehaviour.Instance?.Authority;
            return IsGameplayConnected() && auth != null && auth.HasBubbleAssignment && auth.IsBubbleLeader;
        }

        public static bool IsBubbleMember()
        {
            var auth = CoopBehaviour.Instance?.Authority;
            return IsDedicatedPlaying && auth != null && auth.HasBubbleAssignment && !auth.IsBubbleLeader;
        }

        public static bool SimulatesBoat(ushort boatId)
        {
            IAuthorityContext auth = CoopBehaviour.Instance?.Authority;
            if (IsGameplayConnected() && auth != null && auth.HasBubbleAssignment)
                return boatId == BoatLocator.NoBoat ? auth.IsBubbleLeader : auth.SimulatesBoat(boatId);
            return false;
        }

        public static bool DrivesRemoteBoat(ushort boatId)
        {
            IAuthorityContext auth = CoopBehaviour.Instance?.Authority;
            if (auth != null && auth.HasBubbleAssignment)
                return IsDedicatedPlaying && (boatId == BoatLocator.NoBoat ? !auth.IsBubbleLeader : auth.DrivesRemoteBoat(boatId));
            return false;
        }

        internal static bool HasRemoteAnchorWriter(ushort boatId)
        {
            var dedicated = CoopBehaviour.Instance?.Dedicated;
            return dedicated == null || dedicated.HasRemoteAnchorWriter(boatId);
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
        public static bool IsDedicatedBubbleBoat(ushort boatId)
        {
            if (!IsDedicatedActive) return true;
            if (boatId == 0 || boatId == BoatLocator.NoBoat) return false;
            return SimulatesBoat(boatId) || DrivesRemoteBoat(boatId);
        }

        public static uint LocalNetId()
        {
            var client = CoopBehaviour.Instance?.Dedicated;
            return client != null && client.IsActive ? client.AssignedNetId : 0u;
        }

        // All datagrams arrive from the server. Only a relay envelope identifies a player.
        public static uint SenderNetId() => IsDedicatedActive
            ? CoopBehaviour.Instance.Dedicated.Bubbles.CurrentEnvelopeSenderNetId : 0u;

        public static string GetPlayerName(uint netId)
        {
            if (netId == 0u) return "Player";
            var client = CoopBehaviour.Instance?.Dedicated;
            if (client != null && client.IsActive)
            {
                string name = client.ResolveOnlinePlayerName(netId);
                if (!string.IsNullOrEmpty(name)) return name;
                if (netId == client.AssignedNetId)
                {
                    string localName = CoopBehaviour.Instance.LocalPlayerName;
                    if (!string.IsNullOrWhiteSpace(localName)) return localName;
                }
            }
            return "Player #" + netId;
        }

        public static bool IsFromServer(NetPeer peer) =>
            (IsDedicatedPlaying || IsDedicatedCatchingUp) && CoopBehaviour.Instance.Dedicated.IsServerPeer(peer);

        public static bool IsServerPushInDedicated(NetPeer peer = null)
        {
            var client = CoopBehaviour.Instance?.Dedicated;
            return client != null && client.IsActive && client.Bubbles.CurrentEnvelopeSenderNetId == 0u &&
                (peer == null || client.IsServerPeer(peer));
        }

        public static bool IsEconomyAuthority() =>
            IsGameplayConnected() && CoopBehaviour.Instance.Dedicated.IsEconomyAuthority;

        public static void Send(INetMessage message, DeliveryMethod method = DeliveryMethod.ReliableOrdered)
        {
            if (message != null && IsGameplayConnected())
                CoopBehaviour.Instance.Dedicated.Send(message, method);
        }

        internal static bool CanSendReliableItemState(ItemStateMsg state, ulong expectedSession, long expectedTicket,
            uint expectedBubble, uint expectedEpoch) =>
            IsGameplayConnected() &&
            CoopBehaviour.Instance.Dedicated.CanSendReliableItemState(
                state, expectedSession, expectedTicket, expectedBubble, expectedEpoch);

        internal static bool TrySendReliableItemState(ItemStateMsg state, ulong expectedSession, long expectedTicket,
            uint expectedBubble, uint expectedEpoch) =>
            IsGameplayConnected() &&
            CoopBehaviour.Instance.Dedicated.TrySendReliableItemState(
                state, expectedSession, expectedTicket, expectedBubble, expectedEpoch);

        internal static bool SendOfficeWages(WorldAdminEnvelopeMsg msg) =>
            CoopBehaviour.Instance?.Dedicated?.SendOfficeWages(msg) == true;

        public const ushort BubbleRelayExcludeSenderSubType = 0x5201;

        [ThreadStatic]
        private static NetDataWriter _relayWriter;

        public static bool CanSendUnreliable() => IsGameplayConnected();

        public static bool IsReceivingUnreliable() => IsDedicatedActive && CoopBehaviour.Instance.Dedicated.ReceivingUnreliable;

        public static void RelayBubble(INetMessage msg, DeliveryMethod method)
        {
            if (!IsDedicatedPlaying || !IsBubbleLeader() || msg == null ||
                ItemSync.Instance?.BlockHandoverItemMessage(msg) == true) return;

            var ded = CoopBehaviour.Instance.Dedicated;
            uint originSender = ded.Bubbles.CurrentEnvelopeSenderNetId;
            if (originSender == 0u)
            {
                ded.Send(msg, method);
                return;
            }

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
        }

        public static bool IsDedicatedCatchingUp =>
            CoopBehaviour.Instance?.Dedicated?.State == DedicatedClientState.WaitingCatchUp;

        public static bool IsHostOrBubbleLeader() => IsDedicatedPlaying && IsBubbleLeader();

        public static bool IsGuestWorld() => CoopBehaviour.Instance?.IsDedicatedWorldContext == true;

        public static bool CanReceiveModState() => IsDedicatedPlaying || IsDedicatedCatchingUp;

        public static bool SupportsTradeBookQuotes => CoopBehaviour.Instance?.Dedicated?.SupportsTradeBookQuotes == true;
        internal static bool SupportsVanillaWarehouseStockFence => CoopBehaviour.Instance?.Dedicated?.SupportsVanillaWarehouseStockFence == true;
        internal static bool SupportsShelfReservations => CoopBehaviour.Instance?.Dedicated?.SupportsShelfReservations == true;

        public static bool HasRemoteModFeature(ModFeatures feature)
        {
            if (feature == ModFeatures.None) return false;
            var ded = CoopBehaviour.Instance?.Dedicated;
            if (ded != null && ded.IsActive)
                return (BubbleAssignMsg.FilterRemoteFeatures(ded.EffectiveModFeatures,
                    ded.SupportsBubbleModProducers, ded.Bubbles.ProducerFeatures) & feature) == feature;
            return false;
        }

        public static bool HasPeerModFeature(ModFeatures feature) =>
            CanReceiveModState() && HasRemoteModFeature(feature);

        public static bool HasAnyModPeer(ModFeatures feature) =>
            IsDedicatedPlaying && HasRemoteModFeature(feature);

        public static void SendMod(INetMessage message, ModFeatures feature,
            DeliveryMethod method = DeliveryMethod.ReliableOrdered)
        {
            if (HasRemoteModFeature(feature)) Send(message, method);
        }
    }
}
