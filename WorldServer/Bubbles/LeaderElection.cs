using System;
using System.Collections.Generic;

namespace SailwindCoop.WorldServer
{
    public struct LeaderCandidate
    {
        public uint NetId;
        public Guid PlayerId;
        public Guid CrewId;
        public float RttP95Ms;
        public float JitterMs;
        public float LossRate;
        public int OwnedVesselsInBubble;
        public bool IsCurrentLeader;
        public bool IsLoadingOrTeleporting;
        public bool DegradedHost;
        public bool SettlingAfterJoin;
    }

    /// <summary>
    /// Scores BubbleLeader candidates inside a connected bubble component with +50 sticky
    /// bonus and +25 per crew-owned vessel in the bubble to avoid flip-flops on RTT jitter.
    /// </summary>
    public static class LeaderElection
    {
        public const double StickyBonus = 50.0;
        public const double VesselAffinityPerShip = 25.0;
        public const double DegradedPenalty = 10000.0;
        public const double SettleAfterJoinPenalty = 500.0;

        public static double ScoreCandidate(in LeaderCandidate c)
        {
            double score =
                -Math.Max(0.0, c.RttP95Ms)
                - 4.0 * Math.Max(0.0, c.JitterMs)
                - 200.0 * Math.Max(0.0, Math.Min(1.0, c.LossRate));

            if (c.IsCurrentLeader)
                score += StickyBonus;

            if (c.OwnedVesselsInBubble > 0)
                score += VesselAffinityPerShip * c.OwnedVesselsInBubble;

            if (c.IsLoadingOrTeleporting || c.DegradedHost)
                score -= DegradedPenalty;

            if (c.SettlingAfterJoin)
                score -= SettleAfterJoinPenalty;

            return score;
        }

        public static uint SelectLeader(IReadOnlyList<LeaderCandidate> candidates)
        {
            if (candidates == null || candidates.Count == 0)
                return 0u;

            uint bestNetId = 0u;
            double bestScore = double.NegativeInfinity;
            bool bestSticky = false;

            for (int i = 0; i < candidates.Count; i++)
            {
                LeaderCandidate c = candidates[i];
                double score = ScoreCandidate(in c);

                bool better = false;
                if (bestNetId == 0u || score > bestScore + 1e-6)
                {
                    better = true;
                }
                else if (Math.Abs(score - bestScore) <= 1e-6)
                {
                    if (c.IsCurrentLeader && !bestSticky)
                        better = true;
                    else if (c.IsCurrentLeader == bestSticky && c.NetId < bestNetId)
                        better = true;
                }

                if (better)
                {
                    bestNetId = c.NetId;
                    bestScore = score;
                    bestSticky = c.IsCurrentLeader;
                }
            }

            return bestNetId;
        }
    }
}
