using LiteNetLib;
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

        public static bool IsDedicatedPlaying => CoopBehaviour.Instance?.IsDedicatedPlaying == true;

        public static bool IsConnected(CoopNet net) =>
            (net != null && net.State == LinkState.Connected) || IsDedicatedPlaying;

        public static bool IsP2PHost(CoopNet net) =>
            !IsDedicatedActive && net != null && net.Role == Role.Host && net.State == LinkState.Connected;

        public static bool IsP2PClientOrDedicated(CoopNet net) =>
            IsDedicatedPlaying || (!IsDedicatedActive && net != null && net.Role == Role.Client && net.State == LinkState.Connected);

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
            return !IsDedicatedActive && net != null && net.Role == Role.Client;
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
            return !IsDedicatedActive && net != null && net.Role == Role.Client;
        }

        public static uint LocalNetId(CoopNet net)
        {
            DedicatedClientSession ded = CoopBehaviour.Instance?.Dedicated;
            if (ded != null && ded.IsActive && ded.AssignedNetId != 0u) return ded.AssignedNetId;
            return net != null ? net.MyNetId : 0u;
        }

        public static uint SenderNetId(CoopNet net, NetPeer peer)
        {
            if (IsDedicatedPlaying)
                return CoopBehaviour.Instance.Dedicated.Bubbles.CurrentEnvelopeSenderNetId;
            return net != null ? net.PlayerNetIdForPeer(peer) : 0u;
        }

        public static bool IsFromServerOrHost(CoopNet net, NetPeer peer)
        {
            if (IsDedicatedPlaying)
                return CoopBehaviour.Instance.Dedicated.IsServerPeer(peer);
            return net != null && net.IsHostPeer(peer);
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

        public static void RelayBubbleOrP2P(CoopNet net, INetMessage msg, NetPeer exceptPeer, DeliveryMethod method)
        {
            if (IsDedicatedPlaying)
            {
                if (IsBubbleLeader(net))
                    CoopBehaviour.Instance.Dedicated.Send(msg, method);
                return;
            }
            net?.RelayExcept(msg, exceptPeer, method);
        }
    }
}
