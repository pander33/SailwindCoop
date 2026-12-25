using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    internal enum DedicatedJoinPhase : byte
    {
        Connecting,
        AwaitingSpawnGrant,
        AwaitingSceneStart,
        LoadingScene,
        CatchingUp,
        ApplyingCatchUp,
        AwaitingLiveGrant,
    }

    internal enum DedicatedJoinOutcome : byte
    {
        Ready, Failed, TimedOut, Cancelled, ReloadRequired,
    }

    internal readonly struct DedicatedJoinResult
    {
        internal readonly long Ticket;
        internal readonly DedicatedJoinOutcome Outcome;
        internal readonly DedicatedJoinPhase Phase;
        internal readonly string Detail;

        internal DedicatedJoinResult(long ticket, DedicatedJoinOutcome outcome, DedicatedJoinPhase phase, string detail)
        {
            Ticket = ticket;
            Outcome = outcome;
            Phase = phase;
            Detail = detail ?? "";
        }
    }

    /// <summary>
    /// A Unity-free reduction of one Dedicated/Embedded client join. A loaded
    /// scene is provisional until the current spawn grant and all of its
    /// existing-wire barriers have been applied. Old tickets never mutate it.
    /// </summary>
    internal sealed class DedicatedJoinAttempt
    {
        private readonly Func<double> _now;
        private double _deadline;
        private bool _liveGrantRenewed;

        internal long Ticket { get; private set; }
        internal long NextTicket => checked(Ticket + 1);
        internal bool Pending { get; private set; }
        internal DedicatedJoinPhase Phase { get; private set; }
        internal bool HasScene => Pending &&
            (Phase == DedicatedJoinPhase.CatchingUp || Phase == DedicatedJoinPhase.ApplyingCatchUp ||
             Phase == DedicatedJoinPhase.AwaitingLiveGrant);
        internal bool IsApplyingCatchUp => Pending && Phase == DedicatedJoinPhase.ApplyingCatchUp;

        internal DedicatedJoinAttempt(Func<double> now) => _now = now ?? throw new ArgumentNullException(nameof(now));

        internal long Begin()
        {
            if (Pending) throw new InvalidOperationException("The previous join must be ended first.");
            Ticket = NextTicket;
            Pending = true;
            _liveGrantRenewed = false;
            Enter(DedicatedJoinPhase.Connecting, double.PositiveInfinity);
            return Ticket;
        }

        internal bool IsCurrent(long ticket) => Pending && ticket == Ticket;

        internal void AwaitSpawnGrant(bool scoped = false)
        {
            if (Pending && Phase == DedicatedJoinPhase.Connecting)
                Enter(DedicatedJoinPhase.AwaitingSpawnGrant, scoped ? ScopedJoinTiming.ClientSpawnGrantWaitSeconds : 45);
        }

        internal bool TryRequestScene()
        {
            if (!Pending || (Phase != DedicatedJoinPhase.Connecting && Phase != DedicatedJoinPhase.AwaitingSpawnGrant))
                return false;
            Enter(DedicatedJoinPhase.AwaitingSceneStart, ScopedJoinTiming.SceneStartSeconds);
            return true;
        }

        internal void SceneStarted(long ticket)
        {
            if (IsCurrent(ticket) && Phase == DedicatedJoinPhase.AwaitingSceneStart)
                Enter(DedicatedJoinPhase.LoadingScene, ScopedJoinTiming.SceneLoadSeconds);
        }

        internal bool SceneLoaded(long ticket)
        {
            if (!IsCurrent(ticket) ||
                (Phase != DedicatedJoinPhase.AwaitingSceneStart && Phase != DedicatedJoinPhase.LoadingScene))
                return false;
            Enter(DedicatedJoinPhase.CatchingUp, ScopedJoinTiming.CatchUpSeconds);
            return true;
        }

        internal bool TryApplyCatchUp(long ticket, uint[] required, HashSet<uint> received)
        {
            if (!IsCurrent(ticket) || Phase != DedicatedJoinPhase.CatchingUp)
                return false;
            if (required != null)
                for (int i = 0; i < required.Length; i++)
                    if (received == null || !received.Contains(required[i])) return false;
            Phase = DedicatedJoinPhase.ApplyingCatchUp;
            return true;
        }

        internal bool RequestLiveGrant(long ticket)
        {
            if (!IsCurrent(ticket) || Phase != DedicatedJoinPhase.ApplyingCatchUp) return false;
            _liveGrantRenewed = false;
            Enter(DedicatedJoinPhase.AwaitingLiveGrant, 30);
            return true;
        }

        internal bool RenewLiveGrantWait(long ticket)
        {
            if (!IsCurrent(ticket) || Phase != DedicatedJoinPhase.AwaitingLiveGrant || _liveGrantRenewed)
                return false;
            _liveGrantRenewed = true;
            Enter(DedicatedJoinPhase.AwaitingLiveGrant, 30);
            return true;
        }

        internal bool AcceptLiveGrant(long ticket)
        {
            if (!IsCurrent(ticket) || Phase != DedicatedJoinPhase.AwaitingLiveGrant) return false;
            Phase = DedicatedJoinPhase.ApplyingCatchUp;
            return true;
        }

        internal string DeadlineFailure()
        {
            if (!Pending || _now() < _deadline) return null;
            switch (Phase)
            {
                case DedicatedJoinPhase.AwaitingSpawnGrant: return "Dedicated server did not grant a spawn in time.";
                case DedicatedJoinPhase.AwaitingSceneStart: return "Dedicated world did not start loading in time.";
                case DedicatedJoinPhase.LoadingScene: return "Dedicated world load timed out.";
                case DedicatedJoinPhase.CatchingUp: return "Dedicated world synchronization timed out after loading.";
                case DedicatedJoinPhase.AwaitingLiveGrant: return "Dedicated server did not grant the applied world in time.";
                default: return null;
            }
        }

        internal DedicatedJoinResult? End(long ticket, DedicatedJoinOutcome outcome, string detail)
        {
            if (!IsCurrent(ticket) ||
                (outcome == DedicatedJoinOutcome.Ready && Phase != DedicatedJoinPhase.ApplyingCatchUp))
                return null;
            Pending = false;
            return new DedicatedJoinResult(ticket, outcome, Phase, detail);
        }

        private void Enter(DedicatedJoinPhase phase, double timeout)
        {
            Phase = phase;
            _deadline = _now() + timeout;
        }
    }
}
