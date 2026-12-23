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

        // Raw replies identify coordinates, not a requester, request ID or epoch.
        private sealed class MjolnirSpot
        {
            internal readonly uint Bubble, Epoch, Leader, Session;
            internal readonly Queue<PendingRequester> Waiting = new Queue<PendingRequester>();
            internal bool Retired, Reported;
            internal int OldReplies;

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
                Waiting.Clear(); // keep only anonymous reply debt, never an old recipient
            }
        }

        // SailorsKeepsakesCompat.OnRemote synchronously sends the decision, then optionally FX,
        // before handling another request; both use the same reliable ordered Keepsake lane.
        // Thus one physical sender can owe at most one cosmetic tail. It is not a decision slot.
        private sealed class MjolnirLane
        {
            internal readonly Dictionary<string, MjolnirSpot> Decisions = new Dictionary<string, MjolnirSpot>(StringComparer.Ordinal);
            internal string EffectKey;
            internal MjolnirSpot EffectScope;
            internal PendingRequester EffectExcept;
            internal bool Empty => Decisions.Count == 0 && EffectScope == null;
            internal void SetEffect(string key = null, MjolnirSpot scope = null, PendingRequester except = null)
            { EffectKey = key; EffectScope = scope; EffectExcept = except; }
        }

        private readonly Dictionary<uint, MjolnirLane> _mjolnirTargets = new Dictionary<uint, MjolnirLane>();

        private static ModCompatSenderContext CurrentMjolnirRequester(IReadOnlyList<ModCompatSenderContext> peers,
            MjolnirSpot spot, PendingRequester target)
        {
            if (target == null || target.SessionId == 0) return null;
            var current = FindPeerInBubble(peers, spot.Bubble, target.NetId, ModFeatures.SailorsKeepsakes);
            return current != null && current.SessionId == target.SessionId && current.BubbleEpoch == spot.Epoch ? current : null;
        }

        private static void RefreshMjolnirScope(MjolnirLane lane, MjolnirSpot spot,
            IReadOnlyList<ModCompatSenderContext> peers, ICollection<uint> activeBubbles = null)
        {
            if (activeBubbles != null && !activeBubbles.Contains(spot.Bubble) ||
                peers != null && !spot.Matches(FindBubbleLeader(peers, spot.Bubble))) spot.Retire();
            if (spot.Retired && ReferenceEquals(lane.EffectScope, spot)) lane.EffectExcept = null;
        }

        private bool HandleMjolnir(KeepsakeStateMsg msg, ModCompatSenderContext sender,
            IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (transport == null) return false;
            string key = MjolnirKey(msg.X, msg.Y, msg.Z);
            var leader = CurrentOptionalModLeader(peers, sender, ModFeatures.SailorsKeepsakes);
            if (msg.HolderInstanceId == 0 && !msg.Flag)
            {
                if (leader == null || sender.IsBubbleLeader) return false;
                if (!_mjolnirTargets.TryGetValue(leader.SessionId, out var route))
                    _mjolnirTargets.Add(leader.SessionId, route = new MjolnirLane());
                if (!route.Decisions.TryGetValue(key, out var spot))
                {
                    if (route.Decisions.Count >= MaxMjolnirSpotsPerLeader) return false; // never evict a live ambiguity
                    route.Decisions.Add(key, spot = new MjolnirSpot(leader));
                }
                else RefreshMjolnirScope(route, spot, peers);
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

            _mjolnirTargets.TryGetValue(sender.SessionId, out var lane);
            if (msg.HolderInstanceId == 1)
            {
                if (lane == null || !lane.Decisions.TryGetValue(key, out var spot)) return leader != null && sender.IsBubbleLeader;
                RefreshMjolnirScope(lane, spot, peers);
                PendingRequester target = null;
                if (spot.Retired)
                {
                    if (sender.NetId != spot.Leader || spot.OldReplies == 0) return false;
                    spot.OldReplies--;
                }
                else
                {
                    if (leader == null || !sender.IsBubbleLeader || spot.Waiting.Count == 0) return false;
                    target = spot.Waiting.Dequeue();
                }

                // Only an ACK for an actual decision on THIS connection closes the preceding
                // optional FX at ANY position. An unmatched ACK never clears it or other decisions.
                if (msg.Flag) lane.SetEffect(key, spot, target);
                else lane.SetEffect();
                if (spot.Waiting.Count == 0 && spot.OldReplies == 0) lane.Decisions.Remove(key);
                if (lane.Empty) _mjolnirTargets.Remove(sender.SessionId);
                var current = CurrentMjolnirRequester(peers, spot, target);
                if (current != null)
                    transport.SendToPeer(current.SessionId, PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered, msg);
                return true;
            }

            if (msg.HolderInstanceId != 0 || !msg.Flag) return false;
            uint except = 0;
            if (lane?.EffectKey == key)
            {
                var scope = lane.EffectScope;
                if (sender.NetId != scope.Leader) return false;
                RefreshMjolnirScope(lane, scope, peers);
                except = CurrentMjolnirRequester(peers, scope, lane.EffectExcept)?.NetId ?? 0;
                lane.SetEffect();
                if (lane.Empty) _mjolnirTargets.Remove(sender.SessionId);
                if (scope.Retired) return true; // a revoked FX must never enter the new simulation
            }
            if (leader == null || !sender.IsBubbleLeader) return false;
            BroadcastInBubbleExcluding(transport, peers, sender, except, ModFeatures.SailorsKeepsakes, msg, onlyEpoch: sender.BubbleEpoch);
            return true;
        }

        private static void DetachMjolnirRequester(PendingRequester target)
        {
            if (target != null) { target.SessionId = 0; target.NetId = 0; } // anonymous FIFO gap
        }

        internal void OnMjolnirSessionClosed(uint sessionId)
        {
            _mjolnirTargets.Remove(sessionId);
            foreach (var lane in _mjolnirTargets.Values)
            {
                if (lane.EffectExcept?.SessionId == sessionId) lane.EffectExcept = null;
                foreach (var spot in lane.Decisions.Values)
                    foreach (var target in spot.Waiting)
                        if (target.SessionId == sessionId) DetachMjolnirRequester(target);
            }
        }

        private void PruneMjolnirRoutes(ICollection<uint> activeBubbles, IReadOnlyList<ModCompatSenderContext> peers)
        {
            foreach (var lane in _mjolnirTargets.Values)
            {
                if (lane.EffectScope != null)
                {
                    RefreshMjolnirScope(lane, lane.EffectScope, peers, activeBubbles);
                    if (peers != null && CurrentMjolnirRequester(peers, lane.EffectScope, lane.EffectExcept) == null)
                        lane.EffectExcept = null;
                }
                foreach (var spot in lane.Decisions.Values)
                {
                    RefreshMjolnirScope(lane, spot, peers, activeBubbles);
                    if (peers == null || spot.Retired) continue;
                    foreach (var target in spot.Waiting)
                        if (CurrentMjolnirRequester(peers, spot, target) == null) DetachMjolnirRequester(target);
                }
            }
        }

        private void RetireMjolnirRoutes()
        {
            foreach (var lane in _mjolnirTargets.Values)
            {
                lane.EffectScope?.Retire();
                lane.EffectExcept = null;
                foreach (var spot in lane.Decisions.Values) spot.Retire();
            }
        }
    }
}
