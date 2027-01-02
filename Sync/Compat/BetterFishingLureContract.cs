using System;
using System.Reflection;
using System.Collections.Generic;
using System.IO;

namespace SailwindCoop.Sync
{
    // BetterFishing's native AttachHookType prefix owns the entire mutation;
    // interception of just its coroutine cannot prevent changes to rod state.
    internal static class BetterFishingLureContract
    {
        internal static bool ExactNativeReturn(string dll, string bundle) =>
            ExactFile(dll, "21D1A5909D9483E978FE1CB40A09DD042A44A057973EBBEFCBF7D7E6E00FACA3") &&
            ExactFile(bundle, "456D5DD1EA7365A547E9C63EEF35F599C5658EB523D68F10B64CAD5A53E5985E");

        internal static bool ExactFile(string path, string digest)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
                using (var stream = File.OpenRead(path))
                using (var sha = System.Security.Cryptography.SHA256.Create())
                    return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "") == digest;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        // A zero save tag is ambiguous by itself. Require the precise live rod that the
        // approved native save just captured and the vanilla visual the published swapper recognizes.
        internal static bool MatchesStockHook(float tag, float savedHealth, float liveHealth,
            float savedAmount, float liveAmount, string visualName, bool savedSold, bool liveSold) =>
            tag == 0f && savedSold && liveSold && savedHealth > 0f && !float.IsInfinity(savedHealth) &&
            savedHealth == liveHealth && savedAmount == liveAmount && !float.IsInfinity(savedAmount) &&
            savedAmount >= 0f && string.Equals(visualName, "hook", StringComparison.Ordinal);

        internal static bool IsQualifiedToolsBundle(string path)
        {
            if(string.IsNullOrEmpty(path)||!File.Exists(path))return false;
            return new FileInfo(path).Length > 0;
        }
        // Bounded global send cadence must not starve later rods. Never-sent projections
        // precede retries; thereafter choose the least recently acknowledged attempt.
        internal static uint NextProjectionAck(IEnumerable<uint> rods,IReadOnlyDictionary<uint,float> sent,float now,float retryAfter)
        {
            uint next=0;float oldest=float.PositiveInfinity;bool unsent=false;
            foreach(uint id in rods)
            {
                if(id==0)continue;
                if(!sent.TryGetValue(id,out float last))
                {if(!unsent||id<next){next=id;unsent=true;}continue;}
                if(unsent||now-last<retryAfter)continue;
                if(next==0||last<oldest||last==oldest&&id<next){next=id;oldest=last;}
            }
            return next;
        }
        internal static bool MatchesRodBody(uint rod, object expected, int boundId, bool rodPrefab, object bound) =>
            rodPrefab && boundId > 0 && (uint)boundId == rod && expected != null && ReferenceEquals(expected, bound);

        internal static bool KeepNewerRodWear(uint confirmedWear, uint incomingRevision, float currentHealth, ref float health)
        {
            if (confirmedWear <= incomingRevision) return false;
            health = currentHealth;
            return true;
        }

        // The item high-water includes the leader's own not-yet-accepted poses. It gates
        // readiness, not wear: only a scalar actually applied to this native rod can beat a
        // server projection. The slot chooses the mesh; the item revision chooses the wear.
        internal static bool PlanRodProjection(uint slot, uint revision, uint previousSlot, uint previousRevision,
            uint tracked, uint appliedWear, out bool attach, out bool setHealth)
        {
            attach = setHealth = false;
            if (slot == 0 || revision == 0 || tracked < revision || previousSlot > slot ||
                (previousSlot == slot && previousRevision >= revision)) return false;
            attach = slot != previousSlot;
            setHealth = appliedWear <= revision;
            return true;
        }

        internal static bool IsOuterPrefix(MethodInfo method, Type held, Type rod, Type visual)
        {
            if (method == null || !method.IsStatic || method.IsGenericMethod || method.ReturnType != typeof(bool)) return false;
            var args = method.GetParameters();
            return args.Length == 4 && args[0].ParameterType == held && args[1].ParameterType == rod &&
                args[2].ParameterType == visual && args[3].ParameterType == typeof(bool).MakeByRefType();
        }
        internal static bool BlockMutation(bool adapterMayRun, bool inServerSceneOrTransition) =>
            adapterMayRun && inServerSceneOrTransition;

        internal static bool AllowNativeOrFailClosed(Func<bool> guarded, Action<Exception> report)
        {
            try { return guarded(); }
            catch (Exception error)
            {
                try { report?.Invoke(error); } catch { } // logging cannot restore a destructive native path
                return false;
            }
        }
        internal static bool CanSubmitSwapLure(
            bool isBubbleLeader,
            bool isBubbleMember,
            uint rodId,
            uint sourceId,
            bool rodSold,
            bool rodNailed,
            bool rodHeld,
            bool rodInBelt,
            bool rodInContainer,
            bool rodPendingDrop,
            bool sourceSold,
            bool sourceLocallyHeld,
            bool sourceInBelt,
            bool sourceInContainer,
            bool deckAuthorityHeld,
            bool rodHostTracked,
            bool sourceHostTracked,
            bool rodGatePending,
            bool sourceGatePending,
            bool sourceConfirmedLocalHand,
            uint sourceHolderNetId,
            uint localNetId)
        {
            if ((!isBubbleLeader && !isBubbleMember) || localNetId == 0u ||
                rodId == 0u || sourceId == 0u || rodId == sourceId)
                return false;
            if (!rodSold || rodNailed || rodHeld || rodInBelt || rodInContainer || rodPendingDrop)
                return false;
            if (!sourceSold || !sourceLocallyHeld || sourceInBelt || sourceInContainer || deckAuthorityHeld)
                return false;
            if (isBubbleMember)
                return rodHostTracked && sourceHostTracked &&
                    !rodGatePending && !sourceGatePending &&
                    sourceConfirmedLocalHand && sourceHolderNetId == localNetId;
            return sourceHolderNetId == 0u || sourceHolderNetId == localNetId;
        }

        internal static bool SuppressOuterMutation(ref bool nativeResult, ref bool prefixResult)
        {
            // nativeResult is ShipItemFishingRod.OnItemClick's ref bool __result:
            // returning false prevents GoPointer.LateUpdate from calling heldItem.OnDrop() + DropItem()
            // while SwapLureV1 is in flight or refused.
            // prefixResult is BetterFishing's Harmony prefix return: false skips vanilla OnItemClick.
            nativeResult = false;
            prefixResult = false;
            return false;
        }

        internal static uint PlanSwapLureFlushRevision(uint entryRevision, uint trackedRevision, bool semanticChanged)
        {
            uint next = Math.Max(entryRevision, trackedRevision);
            if (semanticChanged)
            {
                if (++next == 0u) ++next;
            }
            else if (next == 0u)
            {
                next = 1u;
            }
            return next;
        }

        internal static bool TryPlanLeaderFlush(
            in SwapLureLeaderItemFlushState rod,
            in SwapLureLeaderItemFlushState source,
            out uint nextRodRevision,
            out uint nextSourceRevision)
        {
            nextRodRevision = nextSourceRevision = 0u;
            if (!rod.Valid || !source.Valid) return false;
            uint r = PlanSwapLureFlushRevision(rod.Revision, rod.TrackedRevision, rod.SemanticChanged);
            uint s = PlanSwapLureFlushRevision(source.Revision, source.TrackedRevision, source.SemanticChanged);
            if (r == 0u || s == 0u) return false;
            nextRodRevision = r;
            nextSourceRevision = s;
            return true;
        }

        internal static SwapLureLeaderFlushResult ExecuteLeaderFlush(
            ref SwapLureLeaderItemFlushState rod,
            ref SwapLureLeaderItemFlushState source,
            Func<uint, bool> sendRod,
            Func<uint, bool> sendSource)
        {
            if (sendRod == null || sendSource == null ||
                !TryPlanLeaderFlush(in rod, in source, out uint nextRodRev, out uint nextSourceRev))
                return new SwapLureLeaderFlushResult(false, 0u, 0u, 0);

            if (!sendRod(nextRodRev))
            {
                rod.SemanticActive = true;
                return new SwapLureLeaderFlushResult(false, 0u, 0u, 0);
            }
            rod.Revision = nextRodRev;
            rod.TrackedRevision = Math.Max(rod.TrackedRevision, nextRodRev);
            rod.SentRevision = nextRodRev;
            rod.SemanticActive = false;

            if (!sendSource(nextSourceRev))
            {
                source.SemanticActive = true;
                return new SwapLureLeaderFlushResult(false, 0u, 0u, 1);
            }
            source.Revision = nextSourceRev;
            source.TrackedRevision = Math.Max(source.TrackedRevision, nextSourceRev);
            source.SentRevision = nextSourceRev;
            source.SemanticActive = false;

            return new SwapLureLeaderFlushResult(true, nextRodRev, nextSourceRev, 2);
        }
    }

    internal struct SwapLureLeaderItemFlushState
    {
        internal uint Revision;
        internal uint TrackedRevision;
        internal uint SentRevision;
        internal bool SemanticChanged;
        internal bool SemanticActive;
        internal bool Valid;
    }

    internal readonly struct SwapLureLeaderFlushResult
    {
        internal readonly bool Ready;
        internal readonly uint RodRevision;
        internal readonly uint SourceRevision;
        internal readonly int SentCount;

        internal SwapLureLeaderFlushResult(bool ready, uint rodRevision, uint sourceRevision, int sentCount)
        {
            Ready = ready;
            RodRevision = rodRevision;
            SourceRevision = sourceRevision;
            SentCount = sentCount;
        }
    }
}