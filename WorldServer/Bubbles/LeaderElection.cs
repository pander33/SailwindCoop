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
        public bool CannotLead;
        public bool DegradedHost;
        public bool SettlingAfterJoin;
        public bool InShipyardPreview;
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

        /// <summary>A present leader below this link score may lose the role to a clearly better link.</summary>
        public const double PoorLinkScore = -300.0;
        public const double ClearlyBetterLink = 100.0;

        private static double LinkScore(in LeaderCandidate c) =>
            -Math.Max(0.0, c.RttP95Ms)
            - 4.0 * Math.Max(0.0, c.JitterMs)
            - 200.0 * Math.Max(0.0, Math.Min(1.0, c.LossRate));

        public static double ScoreCandidate(in LeaderCandidate c)
        {
            double score = LinkScore(in c);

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

        private static int Availability(in LeaderCandidate c) => c.IsLoadingOrTeleporting ? 0 : (c.DegradedHost ? 1 : 2);

        /// <summary>True when the current leader can still simulate as well as the winner and only scored lower.</summary>
        internal static bool WinsOnScoreOnly(IReadOnlyList<LeaderCandidate> candidates, uint current, uint winner)
        {
            if (current == 0u || winner == 0u || current == winner) return false;
            int currentAvailability = -1, winnerAvailability = -1;
            for (int i = 0; i < candidates.Count; i++)
            {
                LeaderCandidate c = candidates[i];
                if (c.NetId == current && !c.CannotLead) currentAvailability = Availability(in c);
                if (c.NetId == winner) winnerAvailability = Availability(in c);
            }
            return currentAvailability >= 0 && currentAvailability >= winnerAvailability;
        }

        /// <summary>
        /// Who may replace a present, equally available leader: only somebody with a clearly better link, and only
        /// while the leader's own link is poor. Boats and arrival order do not count. 0 when nobody qualifies.
        /// </summary>
        internal static uint SelectChallenger(IReadOnlyList<LeaderCandidate> candidates, uint current)
        {
            LeaderCandidate leader = default;
            for (int i = 0; i < candidates.Count; i++)
                if (candidates[i].NetId == current) leader = candidates[i];
            if (leader.NetId == 0u || leader.InShipyardPreview) return 0u;
            double leaderLink = LinkScore(in leader);
            if (double.IsNaN(leaderLink) || double.IsInfinity(leaderLink) || leaderLink >= PoorLinkScore) return 0u;

            uint best = 0u;
            double bestLink = leaderLink + ClearlyBetterLink;
            for (int i = 0; i < candidates.Count; i++)
            {
                LeaderCandidate c = candidates[i];
                if (c.NetId == 0u || c.NetId == current || c.CannotLead || c.SettlingAfterJoin || c.InShipyardPreview ||
                    Availability(in c) < Availability(in leader)) continue;
                double link = LinkScore(in c);
                if (double.IsNaN(link) || double.IsInfinity(link) || link < bestLink ||
                    link == bestLink && best != 0u && c.NetId > best) continue;
                best = c.NetId;
                bestLink = link;
            }
            return best;
        }

        public static uint SelectLeader(IReadOnlyList<LeaderCandidate> candidates)
        {
            if (candidates == null || candidates.Count == 0)
                return 0u;

            uint bestNetId = 0u;
            double bestScore = double.NegativeInfinity;
            bool bestSticky = false;
            int bestAvailability = -1;

            for (int i = 0; i < candidates.Count; i++)
            {
                LeaderCandidate c = candidates[i];
                if (c.NetId == 0u || c.CannotLead) continue;
                // Pick an available simulator before comparing quality. If all are degraded or
                // still loading, keep the same sticky/score/NetId fallback within that tier.
                int availability = Availability(in c);
                if (availability < bestAvailability) continue;
                double score = ScoreCandidate(in c);

                bool better = false;
                if (availability > bestAvailability || score > bestScore)
                {
                    better = true;
                }
                else if (score == bestScore)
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
                    bestAvailability = availability;
                    bestSticky = c.IsCurrentLeader;
                }
            }

            return bestNetId;
        }
    }
}
