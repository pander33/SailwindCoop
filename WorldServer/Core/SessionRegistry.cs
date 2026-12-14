using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed class ScheduledPeerDisconnect
    {
        public uint SessionId;
        public long ExecuteAtMs;
        public RejectReason Reason;
        public string Detail = "";
    }

    /// <summary>
    /// Authoritative registry of active client sessions, scheduled disconnects,
    /// and typed transport fan-out helpers shared across WorldServer services.
    /// </summary>
    public sealed class SessionRegistry
    {
        private readonly IWorldServerTransport _transport;
        private readonly Dictionary<uint, WorldClientSession> _sessionsById = new Dictionary<uint, WorldClientSession>();
        private readonly Dictionary<uint, WorldClientSession> _sessionsByNetId = new Dictionary<uint, WorldClientSession>();
        private readonly Dictionary<Guid, uint> _onlineSessionByPlayerId = new Dictionary<Guid, uint>();
        private readonly List<ScheduledPeerDisconnect> _scheduledDisconnects = new List<ScheduledPeerDisconnect>();
        private uint _nextNetId = 2;

        public SessionRegistry(IWorldServerTransport transport)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        }

        public IWorldServerTransport Transport => _transport;
        public Dictionary<uint, WorldClientSession> ById => _sessionsById;
        public Dictionary<uint, WorldClientSession> ByNetId => _sessionsByNetId;
        public Dictionary<Guid, uint> OnlineByPlayerId => _onlineSessionByPlayerId;
        public List<ScheduledPeerDisconnect> ScheduledDisconnects => _scheduledDisconnects;

        public int ConnectedCount => _sessionsById.Count;

        public int PlayingCount
        {
            get
            {
                int count = 0;
                foreach (WorldClientSession s in _sessionsById.Values)
                    if (s.Stage == PeerJoinStage.Playing) count++;
                return count;
            }
        }

        public uint AllocateNetId()
        {
            uint id = _nextNetId++;
            if (_nextNetId < 2) _nextNetId = 2;
            while (id < 2 || _sessionsByNetId.ContainsKey(id))
            {
                id = _nextNetId++;
                if (_nextNetId < 2) _nextNetId = 2;
            }
            return id;
        }

        public bool TryGetBySessionId(uint sessionId, out WorldClientSession session)
            => _sessionsById.TryGetValue(sessionId, out session);

        public bool TryGetByNetId(uint netId, out WorldClientSession session)
            => _sessionsByNetId.TryGetValue(netId, out session);

        public bool TryGetByPlayerId(Guid playerId, out WorldClientSession session)
        {
            if (playerId != Guid.Empty &&
                _onlineSessionByPlayerId.TryGetValue(playerId, out uint sid) &&
                _sessionsById.TryGetValue(sid, out session))
            {
                return true;
            }
            session = null;
            return false;
        }

        public void SendToPeer(uint sessionId, byte channel, DeliveryMethod method, INetMessage msg)
        {
            if (msg == null) return;
            _transport.SendToPeer(sessionId, channel, method, msg);
        }

        public void BroadcastToPlaying(byte channel, DeliveryMethod method, INetMessage msg, uint excludeSessionId = 0u)
        {
            if (msg == null) return;
            foreach (WorldClientSession s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing) continue;
                if (excludeSessionId != 0u && s.SessionId == excludeSessionId) continue;
                _transport.SendToPeer(s.SessionId, channel, method, msg);
            }
        }

        public void BroadcastToBubble(uint bubbleId, byte channel, DeliveryMethod method, INetMessage msg, uint excludeSessionId = 0u)
        {
            if (msg == null || bubbleId == 0u) return;
            foreach (WorldClientSession s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing) continue;
                if (s.Routing.BubbleId != bubbleId) continue;
                if (excludeSessionId != 0u && s.SessionId == excludeSessionId) continue;
                _transport.SendToPeer(s.SessionId, channel, method, msg);
            }
        }

        public void BroadcastToCrew(WorldDatabase db, Guid crewId, byte channel, DeliveryMethod method, INetMessage msg, uint excludeSessionId = 0u)
        {
            if (msg == null || db == null || crewId == Guid.Empty) return;
            foreach (WorldClientSession s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing || s.PlayerId == Guid.Empty) continue;
                if (excludeSessionId != 0u && s.SessionId == excludeSessionId) continue;
                if (db.Players.TryGetValue(s.PlayerId, out PlayerRecord pr) && pr != null && pr.CrewId == crewId)
                    _transport.SendToPeer(s.SessionId, channel, method, msg);
            }
        }

        public void ScheduleDisconnect(uint sessionId, long executeAtMs, RejectReason reason, string detail)
        {
            for (int i = 0; i < _scheduledDisconnects.Count; i++)
            {
                if (_scheduledDisconnects[i].SessionId == sessionId)
                {
                    _scheduledDisconnects[i].ExecuteAtMs = Math.Min(_scheduledDisconnects[i].ExecuteAtMs, executeAtMs);
                    return;
                }
            }
            _scheduledDisconnects.Add(new ScheduledPeerDisconnect
            {
                SessionId = sessionId,
                ExecuteAtMs = executeAtMs,
                Reason = reason,
                Detail = detail ?? "",
            });
        }

        public void CancelScheduledDisconnect(uint sessionId)
        {
            for (int i = _scheduledDisconnects.Count - 1; i >= 0; i--)
            {
                if (_scheduledDisconnects[i].SessionId == sessionId)
                    _scheduledDisconnects.RemoveAt(i);
            }
        }

        public void FlushScheduledDisconnects(long nowMs, Action<uint, string> onPeerDisconnected)
        {
            if (_scheduledDisconnects.Count == 0) return;
            for (int i = _scheduledDisconnects.Count - 1; i >= 0; i--)
            {
                ScheduledPeerDisconnect item = _scheduledDisconnects[i];
                if (nowMs < item.ExecuteAtMs) continue;
                _scheduledDisconnects.RemoveAt(i);
                if (_sessionsById.ContainsKey(item.SessionId))
                {
                    _transport.DisconnectPeer(item.SessionId, item.Reason, item.Detail);
                    onPeerDisconnected?.Invoke(item.SessionId, "scheduled-disconnect");
                }
            }
        }
    }
}
