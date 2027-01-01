using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public enum HardDependencyKind : byte
    {
        PlayerAboard = 1,
        TowOrMooring = 2,
        ThrownItemFlight = 3,
        ActiveHandover = 4,
        SharedDrydock = 5,
    }

    public struct ClusterPlayerInput
    {
        public uint NetId;
        public Guid PlayerId;
        public Guid CrewId;
        public Vector3 RealPos;
        public Vector3 RealVel;
        public ushort AboardBoatIndex; // 0 or ushort.MaxValue when ashore / swimming
        public float RttP95Ms;
        public float JitterMs;
        public float LossRate;
        public bool IsLoadingOrTeleporting;
        public bool CannotLead;
        // Unlike a hard authority fence, a voluntary LAB handover is only effective if
        // this election's new component actually contains another eligible simulator.
        internal bool VolunteerYield, CanReceiveBodyHandover;
        public bool DegradedHost;
        public bool SettlingAfterJoin;
        public bool InShipyardPreview;
        internal bool CanSimulateShipyardRig;
    }

    public struct ClusterVesselInput
    {
        public Guid VesselId;
        public ushort BoatIndex;
        internal bool HasShipyardRig;
        public Guid OwnerCrewId;
        public Vector3 RealPos;
        public Vector3 RealVel;
    }

    public struct HardDependencyEdge
    {
        public HardDependencyKind Kind;
        public ushort BoatIndexA;
        public ushort BoatIndexB;
        public uint PlayerNetId;
    }

    public sealed class ActiveBubble
    {
        public uint BubbleId;
        public uint BubbleEpoch;
        /// <summary>Changes with the simulated boat list. Server only: <see cref="BubbleEpoch"/> stands for the leader alone.</summary>
        internal uint BoatSetRevision;
        public uint LeaderNetId;
        public List<uint> MemberNetIds = new List<uint>();
        public List<ushort> SimulatedBoatIndices = new List<ushort>();
        public List<ushort> PrewarmBoatIndices = new List<ushort>();
        public List<ushort> HorizonBoatIndices = new List<ushort>();
        public Vector3 Centroid;
        /// <summary>Since when a present player has had a clearly better link than a leader whose link is poor, otherwise null.</summary>
        internal long? LeaderOutscoredSinceMs;
    }

    public sealed class BubbleTransition
    {
        public uint BubbleId;
        public uint BubbleEpoch;
        public uint LeaderNetId;
        public BubbleAssignReason Reason;
        public uint[] MemberNetIds = Array.Empty<uint>();
        public ushort[] SimulatedBoatIndices = Array.Empty<ushort>();
    }

    public sealed class ClusterStepResult
    {
        internal List<uint> CancelledVoluntaryYields; // allocated only for a cancelled LAB transfer
        public readonly List<ActiveBubble> Bubbles = new List<ActiveBubble>();
        public readonly List<ushort> ParkedBoatIndices = new List<ushort>();
        public readonly List<ushort> AwakenedBoatIndices = new List<ushort>();
        public readonly List<BubbleTransition> Transitions = new List<BubbleTransition>();
        public readonly Dictionary<ushort, uint> BoatToBubbleId = new Dictionary<ushort, uint>();
        public readonly Dictionary<uint, uint> PlayerToBubbleId = new Dictionary<uint, uint>();
    }

    /// <summary>
    /// 4 Hz spatial-hash + Union-Find bubble clusterer with hysteresis rings:
    /// - Merge threshold: clamp(900 + v_closing * 4, 900, 1100) m
    /// - Split threshold: > 1350 m sustained >= 10 s with 0 HardDependencyEdges
    /// - Prewarm ring: 2400 m enter / 2800 m exit
    /// - Horizon ring: 6500 m enter / 7500 m exit
    /// </summary>
    public sealed class BubbleClusterer
    {
        public const float MergeBaseMeters = 900f;
        public const float MergeMaxMeters = 1100f;
        public const float MergeLookaheadSeconds = 4.0f;
        public const float SplitMeters = 1350f;
        public const long SplitHoldMs = 10000L;
        /// <summary>
        /// How long a present leader's link must stay poor before a clearly better one takes over. As long as the
        /// link window (<see cref="LeaderLinkMeasurements"/>), so one ping spike cannot move the lead.
        /// </summary>
        public const long LeaderChallengeHoldMs = LeaderLinkMeasurements.SampleLifetimeMs;
        public const float PrewarmEnterMeters = 2400f;
        public const float PrewarmExitMeters = 2800f;
        public const float HorizonEnterMeters = 6500f;
        public const float HorizonExitMeters = 7500f;

        private struct Node
        {
            public bool IsPlayer;
            public int PlayerInputIndex;
            public int VesselInputIndex;
            public ulong StableKey;
            public Vector3 Pos;
            public Vector3 Vel;
        }

        private sealed class UnionFind
        {
            private readonly int[] _parent;
            private readonly int[] _rank;

            public UnionFind(int n)
            {
                _parent = new int[n];
                _rank = new int[n];
                for (int i = 0; i < n; i++) _parent[i] = i;
            }

            public int Find(int x)
            {
                while (_parent[x] != x)
                {
                    _parent[x] = _parent[_parent[x]];
                    x = _parent[x];
                }
                return x;
            }

            public void Union(int a, int b)
            {
                int ra = Find(a);
                int rb = Find(b);
                if (ra == rb) return;
                if (_rank[ra] < _rank[rb]) { _parent[ra] = rb; }
                else if (_rank[ra] > _rank[rb]) { _parent[rb] = ra; }
                else { _parent[rb] = ra; _rank[ra]++; }
            }
        }

        private struct PairKey : IEquatable<PairKey>
        {
            public ulong A;
            public ulong B;

            public static PairKey Create(ulong k1, ulong k2)
                => k1 <= k2 ? new PairKey { A = k1, B = k2 } : new PairKey { A = k2, B = k1 };

            public bool Equals(PairKey other) => A == other.A && B == other.B;
            public override bool Equals(object obj) => obj is PairKey other && Equals(other);
            public override int GetHashCode() => A.GetHashCode() ^ (B.GetHashCode() * 397);
        }

        private readonly SpatialGrid _grid = new SpatialGrid(SpatialGrid.DefaultCellSize);
        private readonly Dictionary<ulong, uint> _prevNodeBubble = new Dictionary<ulong, uint>();
        private readonly Dictionary<uint, ActiveBubble> _prevBubbles = new Dictionary<uint, ActiveBubble>();
        private readonly Dictionary<PairKey, long> _splitTimersMs = new Dictionary<PairKey, long>();
        private readonly HashSet<ulong> _prevPrewarmPairs = new HashSet<ulong>();
        private readonly HashSet<ulong> _prevHorizonPairs = new HashSet<ulong>();
        private readonly HashSet<ushort> _prevAwakeBoats = new HashSet<ushort>();
        private uint _nextBubbleId = 1;

        public IReadOnlyDictionary<uint, ActiveBubble> CurrentBubbles => _prevBubbles;

        public void ResetPlayerBubbleAffinity(uint playerNetId)
        {
            if (playerNetId == 0u) return;
            ulong playerKey = 0x1000000000000000UL | playerNetId;
            _prevNodeBubble.Remove(playerKey);
            RemoveSplitTimersForNode(playerKey);
        }

        public void ResetVesselBubbleAffinity(ushort boatIndex)
        {
            if (boatIndex == 0) return;
            ulong vesselKey = 0x2000000000000000UL | boatIndex;
            _prevNodeBubble.Remove(vesselKey);
            RemoveSplitTimersForNode(vesselKey);
        }

        private void RemoveSplitTimersForNode(ulong nodeKey)
        {
            if (_splitTimersMs.Count == 0) return;
            var toRemove = new List<PairKey>();
            foreach (var pk in _splitTimersMs.Keys)
            {
                if (pk.A == nodeKey || pk.B == nodeKey)
                    toRemove.Add(pk);
            }
            for (int i = 0; i < toRemove.Count; i++)
                _splitTimersMs.Remove(toRemove[i]);
        }

        public static float ComputeMergeRadius(Vector3 posA, Vector3 velA, Vector3 posB, Vector3 velB)
        {
            Vector3 diff = posB - posA;
            float dist = diff.magnitude;
            if (dist <= 0.001f) return MergeBaseMeters;
            Vector3 dir = diff / dist;
            float closing = -Vector3.Dot(velB - velA, dir);
            if (closing <= 0f) return MergeBaseMeters;
            float radius = MergeBaseMeters + closing * MergeLookaheadSeconds;
            if (radius > MergeMaxMeters) return MergeMaxMeters;
            return radius < MergeBaseMeters ? MergeBaseMeters : radius;
        }

        private bool LedAnotherBubble(uint netId, uint bubbleId)
        {
            foreach (var previous in _prevBubbles.Values)
                if (previous.LeaderNetId == netId && previous.BubbleId != bubbleId) return true;
            return false;
        }

        public ClusterStepResult Step(
            long nowMs,
            IReadOnlyList<ClusterPlayerInput> players,
            IReadOnlyList<ClusterVesselInput> vessels,
            IReadOnlyList<HardDependencyEdge> hardEdges = null,
            bool forceFailoverTick = false)
        {
            var result = new ClusterStepResult();
            int pCount = players != null ? players.Count : 0;
            int vCount = vessels != null ? vessels.Count : 0;
            int totalNodes = pCount + vCount;

            if (totalNodes == 0)
            {
                _prevNodeBubble.Clear();
                _prevBubbles.Clear();
                _splitTimersMs.Clear();
                _prevPrewarmPairs.Clear();
                _prevHorizonPairs.Clear();
                _prevAwakeBoats.Clear();
                return result;
            }

            var nodes = new Node[totalNodes];
            var playerIndexByNetId = new Dictionary<uint, int>(pCount);
            var vesselIndexByBoat = new Dictionary<ushort, int>(vCount);

            for (int i = 0; i < pCount; i++)
            {
                var p = players[i];
                nodes[i] = new Node
                {
                    IsPlayer = true,
                    PlayerInputIndex = i,
                    VesselInputIndex = -1,
                    StableKey = 0x1000000000000000UL | p.NetId,
                    Pos = p.RealPos,
                    Vel = p.RealVel,
                };
                playerIndexByNetId[p.NetId] = i;
            }

            for (int i = 0; i < vCount; i++)
            {
                var v = vessels[i];
                int idx = pCount + i;
                nodes[idx] = new Node
                {
                    IsPlayer = false,
                    PlayerInputIndex = -1,
                    VesselInputIndex = i,
                    StableKey = 0x2000000000000000UL | v.BoatIndex,
                    Pos = v.RealPos,
                    Vel = v.RealVel,
                };
                vesselIndexByBoat[v.BoatIndex] = idx;
            }

            var uf = new UnionFind(totalNodes);
            UnionFind linkedBoats = null;
            var hardConnectedPairs = new HashSet<PairKey>();

            // 1. Apply hard dependency edges (player aboard boat, tow/mooring, thrown item, handover, drydock)
            for (int i = 0; i < pCount; i++)
            {
                ushort aboard = players[i].AboardBoatIndex;
                if (aboard != 0 && aboard != ushort.MaxValue && vesselIndexByBoat.TryGetValue(aboard, out int vIdx))
                {
                    uf.Union(i, vIdx);
                    hardConnectedPairs.Add(PairKey.Create(nodes[i].StableKey, nodes[vIdx].StableKey));
                }
            }

            if (hardEdges != null)
            {
                for (int i = 0; i < hardEdges.Count; i++)
                {
                    HardDependencyEdge edge = hardEdges[i];
                    if (edge.PlayerNetId != 0 &&
                        playerIndexByNetId.TryGetValue(edge.PlayerNetId, out int pIdx) &&
                        edge.BoatIndexA != 0 &&
                        vesselIndexByBoat.TryGetValue(edge.BoatIndexA, out int vIdxA))
                    {
                        uf.Union(pIdx, vIdxA);
                        hardConnectedPairs.Add(PairKey.Create(nodes[pIdx].StableKey, nodes[vIdxA].StableKey));
                    }

                    if (edge.BoatIndexA != 0 && edge.BoatIndexB != 0 &&
                        vesselIndexByBoat.TryGetValue(edge.BoatIndexA, out int nA) &&
                        vesselIndexByBoat.TryGetValue(edge.BoatIndexB, out int nB))
                    {
                        uf.Union(nA, nB);
                        (linkedBoats ?? (linkedBoats = new UnionFind(vCount))).Union(nA - pCount, nB - pCount);
                        hardConnectedPairs.Add(PairKey.Create(nodes[nA].StableKey, nodes[nB].StableKey));
                    }
                }
            }

            // 2. Spatial hash for candidate proximity pairs
            _grid.Clear();
            for (int i = 0; i < totalNodes; i++)
                _grid.Add(i, nodes[i].Pos.x, nodes[i].Pos.z);

            var activeSplitPairs = new HashSet<PairKey>();
            var visitedPairs = new HashSet<PairKey>();

            void EvaluatePair(int i, int j)
            {
                Node a = nodes[i];
                Node b = nodes[j];
                PairKey pk = PairKey.Create(a.StableKey, b.StableKey);
                if (!visitedPairs.Add(pk) || hardConnectedPairs.Contains(pk)) return;

                bool samePrev = _prevNodeBubble.TryGetValue(a.StableKey, out uint prevA) &&
                                _prevNodeBubble.TryGetValue(b.StableKey, out uint prevB) &&
                                prevA != 0u && prevA == prevB;

                float dist = (a.Pos - b.Pos).magnitude;
                if (!samePrev)
                {
                    float rMerge = ComputeMergeRadius(a.Pos, a.Vel, b.Pos, b.Vel);
                    if (dist <= rMerge)
                    {
                        uf.Union(i, j);
                        _splitTimersMs.Remove(pk);
                    }
                }
                else
                {
                    activeSplitPairs.Add(pk);
                    if (dist <= SplitMeters)
                    {
                        _splitTimersMs.Remove(pk);
                        uf.Union(i, j);
                    }
                    else
                    {
                        if (!_splitTimersMs.TryGetValue(pk, out long startedMs))
                        {
                            _splitTimersMs[pk] = nowMs;
                            uf.Union(i, j);
                        }
                        else if (nowMs - startedMs < SplitHoldMs)
                        {
                            uf.Union(i, j);
                        }
                        else
                        {
                            // Sustained >= SplitHoldMs beyond 1350 m: keep edge broken until
                            // nodes either re-approach (<= SplitMeters) or leave the same bubble.
                        }
                    }
                }
            }

            _grid.ForEachNeighborCandidatePair(EvaluatePair);

            // 2a. Also evaluate pairs from the same previous bubble that jumped beyond the 2000 m grid stencil
            if (_prevNodeBubble.Count > 0)
            {
                var prevBubbleGroups = new Dictionary<uint, List<int>>();
                for (int i = 0; i < totalNodes; i++)
                {
                    if (_prevNodeBubble.TryGetValue(nodes[i].StableKey, out uint prevId) && prevId != 0u)
                    {
                        if (!prevBubbleGroups.TryGetValue(prevId, out List<int> list))
                        {
                            list = new List<int>();
                            prevBubbleGroups[prevId] = list;
                        }
                        list.Add(i);
                    }
                }
                foreach (var group in prevBubbleGroups.Values)
                {
                    for (int aIdx = 0; aIdx < group.Count; aIdx++)
                    {
                        for (int bIdx = aIdx + 1; bIdx < group.Count; bIdx++)
                            EvaluatePair(group[aIdx], group[bIdx]);
                    }
                }
            }

            // 2b. Prune stale split timers for pairs that stayed in same bubble beyond 2000 m grid or dispersed
            var staleKeys = new List<PairKey>();
            foreach (var kv in _splitTimersMs)
            {
                if (!activeSplitPairs.Contains(kv.Key))
                    staleKeys.Add(kv.Key);
            }
            for (int i = 0; i < staleKeys.Count; i++) _splitTimersMs.Remove(staleKeys[i]);

            // 3. Collect components from UnionFind roots
            var compPlayers = new Dictionary<int, List<int>>();
            var compVessels = new Dictionary<int, List<int>>();
            var compRoots = new List<int>();
            var rootSeen = new HashSet<int>();

            for (int i = 0; i < totalNodes; i++)
            {
                int root = uf.Find(i);
                if (rootSeen.Add(root))
                {
                    compRoots.Add(root);
                    compPlayers[root] = new List<int>();
                    compVessels[root] = new List<int>();
                }
                if (nodes[i].IsPlayer) compPlayers[root].Add(nodes[i].PlayerInputIndex);
                else compVessels[root].Add(nodes[i].VesselInputIndex);
            }

            // 4. Build active bubbles for every component containing >= 1 player
            var nextBubbles = new Dictionary<uint, ActiveBubble>();
            var usedPrevIds = new HashSet<uint>();
            var nextNodeBubble = new Dictionary<ulong, uint>();

            // Rank candidate components by size so primary component inherits old BubbleId on splits
            compRoots.Sort((ra, rb) =>
                (compPlayers[rb].Count + compVessels[rb].Count).CompareTo(compPlayers[ra].Count + compVessels[ra].Count));

            for (int r = 0; r < compRoots.Count; r++)
            {
                int root = compRoots[r];
                List<int> cp = compPlayers[root];
                if (cp.Count == 0) continue;
                List<int> cv = compVessels[root];

                uint bubbleId = ResolveInheritedBubbleId(cp, cv, players, vessels, usedPrevIds, out bool isNewSpawn);
                _prevBubbles.TryGetValue(bubbleId, out ActiveBubble prevBubble);

                // Count crew-owned ships per crew in this bubble
                var crewShipCounts = new Dictionary<Guid, int>();
                bool needsShipyard = false;
                for (int vi = 0; vi < cv.Count; vi++)
                {
                    needsShipyard |= vessels[cv[vi]].HasShipyardRig;
                    Guid crew = vessels[cv[vi]].OwnerCrewId;
                    if (crew != Guid.Empty)
                    {
                        crewShipCounts.TryGetValue(crew, out int c);
                        crewShipCounts[crew] = c + 1;
                    }
                }

                uint prevLeader = prevBubble != null ? prevBubble.LeaderNetId : 0u;
                // If a first extended rig appeared after a vanilla player's admission, keep that
                // player in the bubble but prefer an eligible peer who can load the entire rig.
                bool readyShipyard = false;
                for (int pi = 0; needsShipyard && !readyShipyard && pi < cp.Count; pi++)
                {
                    ClusterPlayerInput p = players[cp[pi]];
                    readyShipyard = p.CanSimulateShipyardRig && !p.CannotLead && !p.IsLoadingOrTeleporting;
                }
                bool anyYield=false, readyReplacement=false;
                var candidates = new List<LeaderCandidate>(cp.Count);
                for (int pi = 0; pi < cp.Count; pi++)
                {
                    ClusterPlayerInput p = players[cp[pi]];
                    int ownedCount = p.CrewId != Guid.Empty && crewShipCounts.TryGetValue(p.CrewId, out int cnt) ? cnt : 0;
                    bool cannotLead = p.CannotLead || readyShipyard && !p.CanSimulateShipyardRig;
                    anyYield |= p.VolunteerYield;
                    readyReplacement |= p.CanReceiveBodyHandover && !p.VolunteerYield && !cannotLead && !p.IsLoadingOrTeleporting && !p.DegradedHost;
                    candidates.Add(new LeaderCandidate
                    {
                        NetId = p.NetId,
                        PlayerId = p.PlayerId,
                        CrewId = p.CrewId,
                        RttP95Ms = p.RttP95Ms,
                        JitterMs = p.JitterMs,
                        LossRate = p.LossRate,
                        OwnedVesselsInBubble = ownedCount,
                        IsCurrentLeader = prevLeader == p.NetId && !forceFailoverTick,
                        IsLoadingOrTeleporting = p.IsLoadingOrTeleporting,
                        CannotLead = cannotLead,
                        DegradedHost = p.DegradedHost,
                        SettlingAfterJoin = p.SettlingAfterJoin,
                        InShipyardPreview = p.InShipyardPreview,
                    });
                }

                if(anyYield)
                {
                    for(int i=0;i<cp.Count;i++)if(players[cp[i]].VolunteerYield)
                    {
                        if(readyReplacement){var c=candidates[i];c.CannotLead=true;candidates[i]=c;}
                        else (result.CancelledVoluntaryYields??(result.CancelledVoluntaryYields=new List<uint>())).Add(players[cp[i]].NetId);
                    }
                }
                uint leaderNetId = LeaderElection.SelectLeader(candidates);
                bool ScoreOnly() => !forceFailoverTick && !LedAnotherBubble(leaderNetId, bubbleId) &&
                    LeaderElection.WinsOnScoreOnly(candidates, prevLeader, leaderNetId);
                if (ScoreOnly() && candidates.Exists(c => c.NetId == leaderNetId && c.InShipyardPreview))
                {
                    // Nobody is pulled out of a shipyard preview by score. The other leader of a merge still counts.
                    uint outsidePreview = LeaderElection.SelectLeader(
                        candidates.FindAll(c => c.NetId == prevLeader || !c.InShipyardPreview));
                    leaderNetId = outsidePreview != 0u ? outsidePreview : prevLeader;
                }
                long? outscoredSince = null;
                // In a merge one of the two leaders loses the role anyway, so the better one takes it at once.
                if (!forceFailoverTick && prevLeader != 0u && (leaderNetId == prevLeader || ScoreOnly()))
                {
                    // Every transfer interrupts the whole bubble, so a present leader gives up only a poor link.
                    leaderNetId = prevLeader;
                    uint challenger = LeaderElection.SelectChallenger(candidates, prevLeader);
                    if (challenger != 0u)
                    {
                        outscoredSince = prevBubble.LeaderOutscoredSinceMs ?? nowMs;
                        if (nowMs - outscoredSince.Value >= LeaderChallengeHoldMs)
                        {
                            leaderNetId = challenger;
                            outscoredSince = null;
                        }
                    }
                }

                var bubble = new ActiveBubble
                {
                    BubbleId = bubbleId,
                    LeaderNetId = leaderNetId,
                    LeaderOutscoredSinceMs = outscoredSince,
                };

                Vector3 sumPos = Vector3.zero;
                for (int pi = 0; pi < cp.Count; pi++)
                {
                    ClusterPlayerInput p = players[cp[pi]];
                    bubble.MemberNetIds.Add(p.NetId);
                    result.PlayerToBubbleId[p.NetId] = bubbleId;
                    nextNodeBubble[nodes[cp[pi]].StableKey] = bubbleId;
                    sumPos += p.RealPos;
                }
                for (int vi = 0; vi < cv.Count; vi++)
                {
                    ClusterVesselInput v = vessels[cv[vi]];
                    if (leaderNetId != 0)
                    {
                        bubble.SimulatedBoatIndices.Add(v.BoatIndex);
                        result.BoatToBubbleId[v.BoatIndex] = bubbleId;
                    }
                    else bubble.PrewarmBoatIndices.Add(v.BoatIndex);
                    nextNodeBubble[nodes[pCount + cv[vi]].StableKey] = bubbleId;
                    sumPos += v.RealPos;
                }
                bubble.MemberNetIds.Sort();
                bubble.SimulatedBoatIndices.Sort();
                bubble.Centroid = sumPos / (cp.Count + cv.Count);

                bool leaderChanged = prevBubble == null || prevBubble.LeaderNetId != bubble.LeaderNetId;
                bool boatsChanged = prevBubble == null || !SequencesEqual(prevBubble.SimulatedBoatIndices, bubble.SimulatedBoatIndices);
                bool changed = leaderChanged || boatsChanged || !SequencesEqual(prevBubble.MemberNetIds, bubble.MemberNetIds);

                // The epoch stands for the leader's authority. A member or a boat that comes or goes
                // is announced under the same epoch, so the leader keeps simulating without a handover.
                bubble.BubbleEpoch = (prevBubble?.BubbleEpoch ?? 0u) + (leaderChanged ? 1u : 0u);
                bubble.BoatSetRevision = (prevBubble?.BoatSetRevision ?? 0u) + (boatsChanged ? 1u : 0u);

                if (changed)
                {
                    BubbleAssignReason reason;
                    if (isNewSpawn)
                    {
                        reason = BubbleAssignReason.Spawn;
                    }
                    else if (prevBubble == null)
                    {
                        reason = BubbleAssignReason.Split;
                    }
                    else if (prevBubble.LeaderNetId != bubble.LeaderNetId &&
                             !bubble.MemberNetIds.Contains(prevBubble.LeaderNetId))
                    {
                        reason = BubbleAssignReason.Failover;
                    }
                    else if (bubble.SimulatedBoatIndices.Count > prevBubble.SimulatedBoatIndices.Count)
                    {
                        reason = BubbleAssignReason.Merge;
                    }
                    else if (bubble.SimulatedBoatIndices.Count < prevBubble.SimulatedBoatIndices.Count)
                    {
                        reason = BubbleAssignReason.Split;
                    }
                    else
                    {
                        reason = BubbleAssignReason.MemberChange;
                    }

                    result.Transitions.Add(new BubbleTransition
                    {
                        BubbleId = bubble.BubbleId,
                        BubbleEpoch = bubble.BubbleEpoch,
                        LeaderNetId = bubble.LeaderNetId,
                        Reason = reason,
                        MemberNetIds = bubble.MemberNetIds.ToArray(),
                        SimulatedBoatIndices = bubble.SimulatedBoatIndices.ToArray(),
                    });
                }

                nextBubbles[bubbleId] = bubble;
                result.Bubbles.Add(bubble);
            }

            // 5. Compute independent visibility rings (Prewarm 2400/2800 m, Horizon 6500/7500 m)
            // using minimum distance to any player or simulated vessel inside the bubble.
            var newAwakeBoats = new HashSet<ushort>(result.BoatToBubbleId.Keys);
            var nextPrewarmPairs = new HashSet<ulong>();
            var nextHorizonPairs = new HashSet<ulong>();

            for (int b = 0; b < result.Bubbles.Count; b++)
            {
                ActiveBubble bubble = result.Bubbles[b];
                // A component awaiting a leader is already prewarming, even beyond the ring.
                foreach (ushort boat in bubble.PrewarmBoatIndices)
                {
                    newAwakeBoats.Add(boat);
                    nextPrewarmPairs.Add(((ulong)bubble.BubbleId << 16) | boat);
                }
                var warmRoots = linkedBoats == null ? null : new HashSet<int>();
                for (int vi = 0; vi < vCount; vi++)
                {
                    ClusterVesselInput v = vessels[vi];
                    if (result.BoatToBubbleId.TryGetValue(v.BoatIndex, out uint ownerBubble) && ownerBubble == bubble.BubbleId)
                        continue;

                    float bestSq = float.MaxValue;
                    for (int m = 0; m < bubble.MemberNetIds.Count; m++)
                    {
                        if (playerIndexByNetId.TryGetValue(bubble.MemberNetIds[m], out int pIdx))
                        {
                            float sq = (v.RealPos - players[pIdx].RealPos).sqrMagnitude;
                            if (sq < bestSq) bestSq = sq;
                        }
                    }
                    for (int sb = 0; sb < bubble.SimulatedBoatIndices.Count; sb++)
                    {
                        if (vesselIndexByBoat.TryGetValue(bubble.SimulatedBoatIndices[sb], out int vNodeIdx))
                        {
                            float sq = (v.RealPos - vessels[vNodeIdx - pCount].RealPos).sqrMagnitude;
                            if (sq < bestSq) bestSq = sq;
                        }
                    }
                    float dist = bestSq < float.MaxValue
                        ? (float)Math.Sqrt(bestSq)
                        : (v.RealPos - bubble.Centroid).magnitude;
                    ulong pairId = ((ulong)bubble.BubbleId << 16) | v.BoatIndex;

                    float prewarmCut = _prevPrewarmPairs.Contains(pairId) ? PrewarmExitMeters : PrewarmEnterMeters;
                    if (dist <= prewarmCut && nextPrewarmPairs.Add(pairId))
                    {
                        bubble.PrewarmBoatIndices.Add(v.BoatIndex);
                        newAwakeBoats.Add(v.BoatIndex);
                        if (linkedBoats != null) warmRoots.Add(linkedBoats.Find(vi));
                    }

                    float horizonCut = _prevHorizonPairs.Contains(pairId) ? HorizonExitMeters : HorizonEnterMeters;
                    if (dist <= horizonCut)
                    {
                        bubble.HorizonBoatIndices.Add(v.BoatIndex);
                        nextHorizonPairs.Add(pairId);
                    }
                }
                // A moored chain prewarms together. Only direct proximity earns ring hysteresis.
                if (warmRoots != null && warmRoots.Count != 0)
                {
                    for (int vi = 0; vi < vCount; vi++)
                    {
                        ushort boat = vessels[vi].BoatIndex;
                        if (warmRoots.Contains(linkedBoats.Find(vi)) &&
                            !nextPrewarmPairs.Contains(((ulong)bubble.BubbleId << 16) | boat))
                        {
                            bubble.PrewarmBoatIndices.Add(boat);
                            newAwakeBoats.Add(boat);
                        }
                    }
                }
            }

            // Proximity alone does not keep an entire playerless component awake.
            for (int vi = 0; vi < vCount; vi++)
            {
                ushort boat = vessels[vi].BoatIndex;
                if (!newAwakeBoats.Contains(boat)) result.ParkedBoatIndices.Add(boat);
                else if (!_prevAwakeBoats.Contains(boat)) result.AwakenedBoatIndices.Add(boat);
            }

            _prevNodeBubble.Clear();
            foreach (var kv in nextNodeBubble) _prevNodeBubble[kv.Key] = kv.Value;
            _prevBubbles.Clear();
            foreach (var kv in nextBubbles) _prevBubbles[kv.Key] = kv.Value;
            _prevPrewarmPairs.Clear();
            foreach (ulong p in nextPrewarmPairs) _prevPrewarmPairs.Add(p);
            _prevHorizonPairs.Clear();
            foreach (ulong h in nextHorizonPairs) _prevHorizonPairs.Add(h);
            _prevAwakeBoats.Clear();
            foreach (ushort a in newAwakeBoats) _prevAwakeBoats.Add(a);

            return result;
        }

        private uint ResolveInheritedBubbleId(
            List<int> cp,
            List<int> cv,
            IReadOnlyList<ClusterPlayerInput> players,
            IReadOnlyList<ClusterVesselInput> vessels,
            HashSet<uint> usedPrevIds,
            out bool isBrandNew)
        {
            var voteCounts = new Dictionary<uint, int>();
            for (int i = 0; i < cp.Count; i++)
            {
                ulong key = 0x1000000000000000UL | players[cp[i]].NetId;
                if (_prevNodeBubble.TryGetValue(key, out uint prev) && prev != 0u && !usedPrevIds.Contains(prev))
                {
                    voteCounts.TryGetValue(prev, out int c);
                    voteCounts[prev] = c + 2; // weight players slightly higher
                }
            }
            for (int i = 0; i < cv.Count; i++)
            {
                ulong key = 0x2000000000000000UL | vessels[cv[i]].BoatIndex;
                if (_prevNodeBubble.TryGetValue(key, out uint prev) && prev != 0u && !usedPrevIds.Contains(prev))
                {
                    voteCounts.TryGetValue(prev, out int c);
                    voteCounts[prev] = c + 1;
                }
            }

            uint chosen = 0u;
            int bestVotes = -1;
            foreach (var kv in voteCounts)
            {
                if (kv.Value > bestVotes || (kv.Value == bestVotes && kv.Key < chosen))
                {
                    chosen = kv.Key;
                    bestVotes = kv.Value;
                }
            }

            if (chosen != 0u)
            {
                usedPrevIds.Add(chosen);
                isBrandNew = false;
                return chosen;
            }

            isBrandNew = true;
            while (_nextBubbleId == 0u || _prevBubbles.ContainsKey(_nextBubbleId) || usedPrevIds.Contains(_nextBubbleId))
                _nextBubbleId++;
            uint fresh = _nextBubbleId++;
            usedPrevIds.Add(fresh);
            return fresh;
        }

        private static bool SequencesEqual(List<uint> a, List<uint> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private static bool SequencesEqual(List<ushort> a, List<ushort> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++) if (a[i] != b[i]) return false;
            return true;
        }
    }
}
