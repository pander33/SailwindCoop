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

    internal readonly struct SwapLureQueryCut : IEquatable<SwapLureQueryCut>
    {
        internal readonly ulong Session;
        internal readonly long JoinTicket;
        internal readonly ulong WorldEpoch;
        internal readonly uint Bubble;
        internal readonly uint BubbleEpoch;
        internal readonly uint Rod;

        internal SwapLureQueryCut(ulong session, long joinTicket, ulong worldEpoch, uint bubble, uint bubbleEpoch, uint rod)
        {
            Session = session;
            JoinTicket = joinTicket;
            WorldEpoch = worldEpoch;
            Bubble = bubble;
            BubbleEpoch = bubbleEpoch;
            Rod = rod;
        }

        public bool Equals(SwapLureQueryCut other) =>
            Session == other.Session &&
            JoinTicket == other.JoinTicket &&
            WorldEpoch == other.WorldEpoch &&
            Bubble == other.Bubble &&
            BubbleEpoch == other.BubbleEpoch &&
            Rod == other.Rod;

        public override bool Equals(object obj) => obj is SwapLureQueryCut other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int h = Session.GetHashCode();
                h = (h * 397) ^ JoinTicket.GetHashCode();
                h = (h * 397) ^ WorldEpoch.GetHashCode();
                h = (h * 397) ^ (int)Bubble;
                h = (h * 397) ^ (int)BubbleEpoch;
                h = (h * 397) ^ (int)Rod;
                return h;
            }
        }
    }

    internal enum SwapLureSlotWaitOutcome
    {
        Proceed = 0,
        Waiting = 1,
        SendFailed = 2,
    }

    // Unified QueryId wait tracker shared by background Tick and interactive TryRequest clicks.
    // Suppresses duplicate queries and premature SlotRevision=0 submissions for up to 1s per cut
    // without extending the deadline on repeat clicks or treating a timeout as a confirmed empty slot.
    internal sealed class SwapLureSlotQueryTracker
    {
        internal const double WaitWindowSeconds = 1.0;
        internal const int MaxEntries = 4096;

        private readonly struct InFlightQuery
        {
            internal readonly SwapLureQueryCut Cut;
            internal readonly double SentAtSeconds;

            internal InFlightQuery(SwapLureQueryCut cut, double sentAtSeconds)
            {
                Cut = cut;
                SentAtSeconds = sentAtSeconds;
            }
        }

        private readonly HashSet<uint> _queued = new HashSet<uint>();
        private readonly Dictionary<uint, InFlightQuery> _inFlight = new Dictionary<uint, InFlightQuery>();

        internal int QueuedCount => _queued.Count;
        internal int InFlightCount => _inFlight.Count;

        internal bool IsWaiting(uint rodId) => _inFlight.ContainsKey(rodId);

        internal void Enqueue(uint rodId)
        {
            if (rodId == 0u || _queued.Count >= MaxEntries) return;
            _queued.Add(rodId);
        }

        internal void OnItemRegistered(uint rodId)
        {
            if (rodId == 0u) return;
            _inFlight.Remove(rodId);
            Enqueue(rodId);
        }

        internal void OnItemDespawned(uint rodId)
        {
            _queued.Remove(rodId);
            _inFlight.Remove(rodId);
        }

        internal void OnProjectionReceived(uint rodId)
        {
            _queued.Remove(rodId);
            _inFlight.Remove(rodId);
        }

        internal void Clear()
        {
            _queued.Clear();
            _inFlight.Clear();
        }

        internal bool SendSlotQuery(in SwapLureQueryCut cut, double nowSeconds, Func<uint, bool> sendQuery)
        {
            _queued.Remove(cut.Rod);
            if (cut.Rod == 0u || sendQuery == null)
            {
                _inFlight.Remove(cut.Rod);
                return false;
            }

            bool sent;
            try
            {
                sent = sendQuery(cut.Rod);
            }
            catch
            {
                _inFlight.Remove(cut.Rod);
                return false;
            }

            if (!sent)
            {
                _inFlight.Remove(cut.Rod);
                return false;
            }

            if (!_inFlight.ContainsKey(cut.Rod) && _inFlight.Count >= MaxEntries)
                PruneExpired(nowSeconds);
            if (_inFlight.ContainsKey(cut.Rod) || _inFlight.Count < MaxEntries)
                _inFlight[cut.Rod] = new InFlightQuery(cut, nowSeconds);
            return true;
        }

        internal bool TryPumpNext(ulong session, long joinTicket, ulong worldEpoch, uint bubble, uint bubbleEpoch,
            double nowSeconds, Func<uint, bool> sendQuery)
        {
            if (_queued.Count == 0) return false;
            uint rodId = 0u;
            foreach (uint candidate in _queued) { rodId = candidate; break; }
            var cut = new SwapLureQueryCut(session, joinTicket, worldEpoch, bubble, bubbleEpoch, rodId);
            return SendSlotQuery(in cut, nowSeconds, sendQuery);
        }

        internal SwapLureSlotWaitOutcome EvaluateClick(in SwapLureQueryCut cut, bool rodHasWear, bool hasSlot,
            double nowSeconds, Func<uint, bool> sendQuery)
        {
            if (hasSlot)
            {
                _queued.Remove(cut.Rod);
                _inFlight.Remove(cut.Rod);
                return SwapLureSlotWaitOutcome.Proceed;
            }

            if (!rodHasWear)
                return SwapLureSlotWaitOutcome.Proceed;

            if (_inFlight.TryGetValue(cut.Rod, out var active))
            {
                if (!active.Cut.Equals(cut))
                {
                    _inFlight.Remove(cut.Rod);
                }
                else if (nowSeconds >= active.SentAtSeconds && nowSeconds - active.SentAtSeconds < WaitWindowSeconds)
                {
                    return SwapLureSlotWaitOutcome.Waiting;
                }
                else
                {
                    _inFlight.Remove(cut.Rod);
                    return SwapLureSlotWaitOutcome.Proceed;
                }
            }

            if (_queued.Contains(cut.Rod))
            {
                return SendSlotQuery(in cut, nowSeconds, sendQuery)
                    ? SwapLureSlotWaitOutcome.Waiting
                    : SwapLureSlotWaitOutcome.SendFailed;
            }

            return SwapLureSlotWaitOutcome.Proceed;
        }

        private void PruneExpired(double nowSeconds)
        {
            List<uint> expired = null;
            foreach (var kv in _inFlight)
            {
                if (nowSeconds < kv.Value.SentAtSeconds || nowSeconds - kv.Value.SentAtSeconds >= WaitWindowSeconds)
                    (expired ?? (expired = new List<uint>())).Add(kv.Key);
            }
            if (expired == null) return;
            for (int i = 0; i < expired.Count; i++)
                _inFlight.Remove(expired[i]);
        }
    }
}