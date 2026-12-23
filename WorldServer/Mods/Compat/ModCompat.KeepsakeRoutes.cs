using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        private const int MaxMjolnirSpotsPerLeader = 64, MaxMjolnirRequestsPerSpot = 8;
        internal Action<string> OptionalRouteLog { get; set; }

        // The existing mod sends position-only replies, not a requester, request ID or epoch.
        // A leader socket has its own bounded spots; never evict a live ambiguity to admit another.
        private sealed class MjolnirSpot
        {
            internal readonly uint Bubble, Epoch, Leader, Session;
            internal readonly Queue<PendingRequester> Waiting = new Queue<PendingRequester>();
            internal PendingRequester ExcludeNextEffect;
            internal bool Retired, Reported;
            internal int OldReplies, OldEffects;

            internal MjolnirSpot(ModCompatSenderContext leader)
            { Bubble = leader.BubbleId; Epoch = leader.BubbleEpoch; Leader = leader.NetId; Session = leader.SessionId; }

            internal bool Matches(ModCompatSenderContext leader) =>
                leader != null && leader.IsPlaying && leader.IsBubbleLeader && leader.BubbleId == Bubble &&
                leader.BubbleEpoch == Epoch && leader.NetId == Leader && leader.SessionId == Session &&
                (leader.ModFeatures & ModFeatures.SailorsKeepsakes) != 0;

            internal void Retire()
            {
                if (Retired) return;
                Retired = true;
                OldReplies = Waiting.Count;
                if (ExcludeNextEffect != null) OldEffects++;
                Waiting.Clear(); ExcludeNextEffect = null; // no player is entitled after revocation
            }

            internal bool Empty => OldReplies == 0 && OldEffects == 0 && Waiting.Count == 0 && ExcludeNextEffect == null;
        }

        private readonly Dictionary<uint, Dictionary<string, MjolnirSpot>> _mjolnirTargets =
            new Dictionary<uint, Dictionary<string, MjolnirSpot>>();

        private static ModCompatSenderContext CurrentMjolnirRequester(IReadOnlyList<ModCompatSenderContext> peers,
            MjolnirSpot spot, PendingRequester target)
        {
            if (target == null || target.SessionId == 0) return null;
            var current = FindPeerInBubble(peers, spot.Bubble, target.NetId, ModFeatures.SailorsKeepsakes);
            return current != null && current.SessionId == target.SessionId && current.BubbleEpoch == spot.Epoch ? current : null;
        }

        private MjolnirSpot FindMjolnirSpot(uint session, string key, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!_mjolnirTargets.TryGetValue(session, out var map) || !map.TryGetValue(key, out var spot)) return null;
            if (!spot.Matches(FindBubbleLeader(peers, spot.Bubble))) spot.Retire();
            return spot;
        }

        private void ReleaseMjolnirSpot(MjolnirSpot spot, string key)
        {
            if (!spot.Empty) return;
            var map = _mjolnirTargets[spot.Session];
            map.Remove(key);
            if (map.Count == 0) _mjolnirTargets.Remove(spot.Session);
        }

        private bool HandleMjolnir(KeepsakeStateMsg msg, ModCompatSenderContext sender,
            IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (transport == null) return false;
            string key = MjolnirKey(msg.X, msg.Y, msg.Z);
            var leader = CurrentOptionalModLeader(peers, sender, ModFeatures.SailorsKeepsakes);
            bool request = msg.HolderInstanceId == 0 && !msg.Flag;
            if (request)
            {
                if (leader == null || sender.IsBubbleLeader) return false;
                var spot = FindMjolnirSpot(leader.SessionId, key, peers);
                if (spot == null)
                {
                    if (!_mjolnirTargets.TryGetValue(leader.SessionId, out var map))
                        _mjolnirTargets.Add(leader.SessionId, map = new Dictionary<string, MjolnirSpot>(StringComparer.Ordinal));
                    if (map.Count >= MaxMjolnirSpotsPerLeader) return false;
                    map.Add(key, spot = new MjolnirSpot(leader));
                }
                // The decisive receipt may arrive without its optional FX. Allow re-use as soon
                // as the old receipts drain; keep only the cosmetic debt until the next ordered
                // current receipt proves that any earlier FX has already passed.
                if (spot.Retired && spot.OldReplies == 0)
                    _mjolnirTargets[leader.SessionId][key] = spot = new MjolnirSpot(leader) { OldEffects = spot.OldEffects };
                if (spot.Retired)
                {
                    if (!spot.Reported)
                    {
                        spot.Reported = true;
                        OptionalRouteLog?.Invoke("[Keepsakes] Storm not requested: this spot is waiting for the previous simulator reply. Move slightly and try again, or reconnect the simulator.");
                    }
                    return false;
                }
                if (spot.Waiting.Count >= MaxMjolnirRequestsPerSpot) return false;
                spot.Waiting.Enqueue(new PendingRequester { SessionId = sender.SessionId, NetId = sender.NetId });
                SendToResolvedLeader(transport, leader, sender, msg);
                return true;
            }

            bool receipt = msg.HolderInstanceId == 1;
            if (!receipt && !(msg.HolderInstanceId == 0 && msg.Flag)) return false;
            var source = FindMjolnirSpot(sender.SessionId, key, peers);
            if (source != null && source.Retired)
            {
                // Both response shapes use the same ReliableOrdered lane. Only this socket can
                // drain its obsolete frames; never award a cooldown or project an old effect.
                if (sender.NetId != source.Leader) return false;
                if (receipt && source.OldReplies > 0) { source.OldReplies--; if (msg.Flag) source.OldEffects++; }
                if (!receipt && source.OldEffects > 0) source.OldEffects--;
                ReleaseMjolnirSpot(source, key);
                return true;
            }

            if (leader == null || !sender.IsBubbleLeader) return false;
            if (receipt)
            {
                if (source == null || source.Waiting.Count == 0) return true;
                source.OldEffects = 0;
                var target = source.Waiting.Dequeue();
                var current = CurrentMjolnirRequester(peers, source, target);
                if (msg.Flag) source.ExcludeNextEffect = target; // also track an expected effect for a departed requester
                if (current != null)
                    transport.SendToPeer(current.SessionId, PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered, msg);
            }
            else
            {
                if (source != null && source.OldEffects > 0) { source.OldEffects--; ReleaseMjolnirSpot(source, key); return true; }
                uint except = source == null ? 0 : CurrentMjolnirRequester(peers, source, source.ExcludeNextEffect)?.NetId ?? 0;
                if (source != null) source.ExcludeNextEffect = null;
                BroadcastInBubbleExcluding(transport, peers, sender, except, ModFeatures.SailorsKeepsakes, msg, onlyEpoch: sender.BubbleEpoch);
            }
            if (source != null) ReleaseMjolnirSpot(source, key);
            return true;
        }

        private static void DetachMjolnirRequester(PendingRequester target)
        {
            if (target != null) { target.SessionId = 0; target.NetId = 0; } // anonymous FIFO gap
        }

        internal void OnMjolnirSessionClosed(uint sessionId)
        {
            _mjolnirTargets.Remove(sessionId);
            foreach (var map in _mjolnirTargets.Values)
                foreach (var spot in map.Values)
                {
                    foreach (var target in spot.Waiting)
                        if (target.SessionId == sessionId) DetachMjolnirRequester(target);
                    if (spot.ExcludeNextEffect?.SessionId == sessionId) DetachMjolnirRequester(spot.ExcludeNextEffect);
                }
        }

        private void PruneMjolnirRoutes(ICollection<uint> activeBubbles, IReadOnlyList<ModCompatSenderContext> peers)
        {
            foreach (var map in _mjolnirTargets.Values)
                foreach (var spot in map.Values)
                {
                    if (activeBubbles != null && !activeBubbles.Contains(spot.Bubble) ||
                        peers != null && !spot.Matches(FindBubbleLeader(peers, spot.Bubble))) spot.Retire();
                    if (peers == null || spot.Retired) continue;
                    foreach (var target in spot.Waiting)
                        if (CurrentMjolnirRequester(peers, spot, target) == null) DetachMjolnirRequester(target);
                    if (CurrentMjolnirRequester(peers, spot, spot.ExcludeNextEffect) == null)
                        DetachMjolnirRequester(spot.ExcludeNextEffect);
                }
        }

        private void RetireMjolnirRoutes()
        {
            foreach (var map in _mjolnirTargets.Values)
                foreach (var spot in map.Values) spot.Retire();
        }
    }
}
