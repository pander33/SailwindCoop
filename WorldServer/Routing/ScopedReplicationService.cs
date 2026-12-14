using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Centralized, scope-aware replication service for WorldServer domain services.
    /// Ensures every domain mutation delivers updates only to the appropriate audience
    /// (single peer, active bubble, parked-vessel restore queue, horizontal shore radius,
    /// owning crew, or all playing sessions) without duplicating session loops.
    /// </summary>
    public sealed class ScopedReplicationService
    {
        public const float DefaultShoreItemRadiusMeters = 1350f;

        private readonly SessionRegistry _sessions;
        private readonly BubbleClusterer _clusterer;
        private readonly WorldDatabase _db;
        private readonly IWorldServerTransport _transport;

        public ScopedReplicationService(
            SessionRegistry sessions,
            BubbleClusterer clusterer,
            WorldDatabase db,
            IWorldServerTransport transport)
        {
            _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
            _clusterer = clusterer ?? throw new ArgumentNullException(nameof(clusterer));
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        }

        public void SendToPeer(uint sessionId, byte channel, DeliveryMethod method, INetMessage msg)
        {
            if (sessionId == 0u || msg == null) return;
            _transport.SendToPeer(sessionId, channel, method, msg);
        }

        public bool SendToNetId(uint netId, byte channel, DeliveryMethod method, INetMessage msg, bool requirePlaying = true)
        {
            if (netId == 0u || msg == null) return false;
            if (!_sessions.ByNetId.TryGetValue(netId, out WorldClientSession session) || session == null)
                return false;
            if (requirePlaying && session.Stage != PeerJoinStage.Playing)
                return false;
            _transport.SendToPeer(session.SessionId, channel, method, msg);
            return true;
        }

        public int SendToBubble(
            uint bubbleId,
            byte channel,
            DeliveryMethod method,
            INetMessage msg,
            uint excludeSessionId = 0u)
        {
            if (bubbleId == 0u || msg == null) return 0;
            if (!_clusterer.CurrentBubbles.TryGetValue(bubbleId, out ActiveBubble bubble) || bubble == null)
                return 0;

            int sent = 0;
            for (int i = 0; i < bubble.MemberNetIds.Count; i++)
            {
                if (!_sessions.ByNetId.TryGetValue(bubble.MemberNetIds[i], out WorldClientSession peer) ||
                    peer == null ||
                    peer.Stage != PeerJoinStage.Playing ||
                    peer.SessionId == excludeSessionId)
                {
                    continue;
                }
                _transport.SendToPeer(peer.SessionId, channel, method, msg);
                sent++;
            }
            return sent;
        }

        /// <summary>
        /// Delivers a batch of messages for a vessel to the active bubble simulating it.
        /// If the vessel is currently parked or not simulated by any active bubble, invokes
        /// <paramref name="onVesselParked"/> so the caller can queue baseline catch-up on wake.
        /// </summary>
        public int SendToVesselBubbleOrQueue(
            VesselRecord vessel,
            Action<WorldClientSession> sendToMember,
            Action<Guid> onVesselParked = null,
            bool includeJoiningPeers = false)
        {
            if (vessel == null || sendToMember == null) return 0;
            if (vessel.IsStored) return 0;

            if (vessel.AssignedBubbleId != 0u &&
                _clusterer.CurrentBubbles.TryGetValue(vessel.AssignedBubbleId, out ActiveBubble bubble) &&
                bubble != null &&
                bubble.SimulatedBoatIndices.Contains(vessel.BoatIndex))
            {
                int sent = 0;
                for (int i = 0; i < bubble.MemberNetIds.Count; i++)
                {
                    if (_sessions.ByNetId.TryGetValue(bubble.MemberNetIds[i], out WorldClientSession peer) &&
                        peer != null &&
                        _sessions.ById.ContainsKey(peer.SessionId) &&
                        (includeJoiningPeers || peer.Stage == PeerJoinStage.Playing))
                    {
                        sendToMember(peer);
                        sent++;
                    }
                }
                return sent;
            }

            onVesselParked?.Invoke(vessel.VesselId);
            return 0;
        }

        public int SendWithinHorizontalRadius(
            Vector3 originRealPos,
            float radiusMeters,
            Action<WorldClientSession> sendToMember,
            uint excludeSessionId = 0u,
            bool includeJoiningPeers = false)
        {
            if (sendToMember == null) return 0;
            float r = radiusMeters > 0f ? radiusMeters : DefaultShoreItemRadiusMeters;
            float rSq = r * r;
            int sent = 0;
            var snapshot = new List<WorldClientSession>(_sessions.ById.Values);
            for (int i = 0; i < snapshot.Count; i++)
            {
                WorldClientSession peer = snapshot[i];
                if (peer == null || peer.SessionId == excludeSessionId)
                    continue;
                if (!includeJoiningPeers && peer.Stage != PeerJoinStage.Playing)
                    continue;
                float dx = peer.Routing.RealPos.x - originRealPos.x;
                float dz = peer.Routing.RealPos.z - originRealPos.z;
                if (dx * dx + dz * dz <= rSq)
                {
                    sendToMember(peer);
                    sent++;
                }
            }
            return sent;
        }

        public int SendToCrew(
            Guid crewId,
            byte channel,
            DeliveryMethod method,
            INetMessage msg,
            uint excludeSessionId = 0u)
        {
            if (crewId == Guid.Empty || msg == null) return 0;
            int sent = 0;
            foreach (WorldClientSession peer in _sessions.ById.Values)
            {
                if (peer == null || peer.Stage != PeerJoinStage.Playing || peer.SessionId == excludeSessionId)
                    continue;
                if (_db.Players.TryGetValue(peer.PlayerId, out PlayerRecord pr) && pr != null && pr.CrewId == crewId)
                {
                    _transport.SendToPeer(peer.SessionId, channel, method, msg);
                    sent++;
                }
            }
            return sent;
        }

        public int SendToAllPlaying(
            byte channel,
            DeliveryMethod method,
            INetMessage msg,
            uint excludeSessionId = 0u)
        {
            if (msg == null) return 0;
            int sent = 0;
            foreach (WorldClientSession peer in _sessions.ById.Values)
            {
                if (peer == null || peer.Stage != PeerJoinStage.Playing || peer.SessionId == excludeSessionId)
                    continue;
                _transport.SendToPeer(peer.SessionId, channel, method, msg);
                sent++;
            }
            return sent;
        }
    }
}
