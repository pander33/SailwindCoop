using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    internal enum CargoMembershipRetryDecision { Discard, Retry, Confirm, Reject }

    internal static class ItemCargoMembershipPolicy
    {
        internal const int MaxPending = 128;
        internal const float RetryInterval = 0.20f;
        internal const float RequestLifetime = 4f; // before the sender's 5 s ItemStateGate fallback
        internal const int CarrierCount = 50; // CargoCarrier.carriers is a fixed game registry

        internal static bool ValidPort(int port) => port >= -1 && port < CarrierCount;

        internal static bool CompetingActor(uint current, uint incoming) => current != 0 && current != incoming;

        // A successful withdrawal is carried by the requester and outside the
        // cart. A correlated reply that restores storage explicitly refused it.
        internal static bool IsRejectedWithdrawal(uint expected, uint pending, uint request, uint requester, uint local,
            uint holder, int carrier, int belt, int container, bool holdsSameItem) =>
            expected != 0 && expected == pending && expected == request && local != 0 && requester == local &&
            holder == 0 && carrier >= 0 && ValidPort(carrier) && belt < 0 && container == 0 && holdsSameItem;

        internal static CargoMembershipRetryDecision Decide(bool current, bool expired, ItemApplyStatus status)
        {
            if (!current) return CargoMembershipRetryDecision.Discard;
            if (expired) return CargoMembershipRetryDecision.Reject;
            return status == ItemApplyStatus.Applied ? CargoMembershipRetryDecision.Confirm : CargoMembershipRetryDecision.Retry;
        }

    }

    internal enum CargoPredictionInput { Ignore, BeginWithdrawal, CompanionMove, Supersede }

    internal struct LocalCargoWithdrawalIntent
    {
        private uint _reply, _actor, _bubble, _epoch;

        internal void Observe(CargoPredictionInput input, uint previousPending, uint next, uint actor, uint bubble, uint epoch)
        {
            if (input == CargoPredictionInput.Ignore) return;
            if (input == CargoPredictionInput.BeginWithdrawal)
            {
                _reply = actor != 0 ? next : 0;
                _actor = actor;
                _bubble = bubble;
                _epoch = epoch;
                return;
            }

            // Only later ordered actions that the authority itself treats as
            // companions can inherit the refusal correlation. The previous
            // local ID must still be awaiting that very outcome.
            if (input == CargoPredictionInput.CompanionMove &&
                Current(previousPending, actor, bubble, epoch) != 0 && next != 0 &&
                unchecked((int)(next - previousPending)) > 0)
                _reply = next;
            else _reply = 0;
        }

        internal uint Current(uint pending, uint actor, uint bubble, uint epoch) =>
            _reply != 0 && _reply == pending && _actor == actor && _bubble == bubble && _epoch == epoch ? _reply : 0;

        internal void Complete(uint ack, uint requester, uint actor, uint bubble, uint epoch)
        {
            if (ack == _reply && requester == actor && Current(ack, actor, bubble, epoch) != 0) _reply = 0;
        }
    }

    internal sealed class OrderedCargoCompanions<T> where T : class
    {
        private readonly List<T> _steps = new List<T>(2);
        private const int Limit = 8;
        private bool _ended;
        internal T Last { get; private set; }
        internal bool Overflowed { get; private set; }

        internal bool TryQueue(T step)
        {
            if (_ended || step == null) return false;
            Last = step;
            if (_steps.Count >= Limit) { Overflowed = true; return false; }
            _steps.Add(step);
            return true;
        }

        internal void Complete(bool confirmed, Action<T> apply)
        {
            if (_ended) return;
            _ended = true;
            if (confirmed && !Overflowed)
                foreach (var step in _steps) apply(step);
            _steps.Clear();
        }
    }

    // Only the native method's verified subtraction can write to this buffer.
    // No remote fee claim can reach this co-op wallet path.
    internal sealed class LocalCargoFee
    {
        private int _amount;
        private bool _staged, _ended, _conflict;
        internal bool WasStaged => _staged;
        internal bool Stage(int current, int requested, int expected)
        {
            if (_ended || _staged || requested < 0 || requested >= current || (long)current - requested != expected)
            { _conflict = true; return false; }
            _staged = true;
            _amount = current - requested;
            return true;
        }

        internal bool Finish(bool placed, bool sameWallet, int[] wallet, int coin)
        {
            if (_ended) return false;
            _ended = true;
            if (!placed || _conflict) return false;
            if (!_staged) return true; // validated free action
            if (!sameWallet || wallet == null || coin < 0 || coin >= wallet.Length || wallet[coin] < _amount)
                return false;
            wallet[coin] -= _amount;
            return true;
        }
    }
}
