using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    internal enum InternetAccess { Closed, Opening, Open, OpenManually, SharedAddress }

    // CloseAsync completes after all local cleanup work, including a late router reply.
    internal interface IInternetMapping
    {
        Task<RouterPortResult> Open(int port);
        Task CloseAsync();
        RouterPortResult ReadLease(out IPAddress address);
    }

    internal sealed class EmbeddedInternetSession
    {
        // IGD keys do not contain a session ID. Keep a barrier across controller lifetimes:
        // the next generation on this port must not Add until the last physical Delete is done.
        private sealed class PortUse
        {
            private static readonly Dictionary<int, Task> Tails = new Dictionary<int, Task>();
            // A completed physical removal must publish its barrier before Close returns.
            // Only our WhenAll and local dictionary cleanup can continue from this private signal.
            private readonly TaskCompletionSource<bool> _released = new TaskCompletionSource<bool>();
            internal readonly Task Previous, Finished;

            internal PortUse(int port)
            {
                lock (Tails)
                {
                    Previous = Tails.TryGetValue(port, out var tail) ? tail : Task.CompletedTask;
                    Finished = Task.WhenAll(Previous, _released.Task);
                    Tails[port] = Finished;
                }
                Finished.ContinueWith(t =>
                {
                    lock (Tails)
                        if (Tails.TryGetValue(port, out var tail) && ReferenceEquals(tail, t)) Tails.Remove(port);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            internal void Release(Task physicalCleanup)
            {
                if (physicalCleanup.IsCompleted) _released.TrySetResult(true);
                else physicalCleanup.ContinueWith(t => _released.TrySetResult(true), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        private readonly Func<IInternetMapping> _create;
        private PortUse _use;
        private Task _lastCleanup = Task.CompletedTask;
        private object _ticket;
        private int _port;
        private IPAddress _shownAddress;
        private Action<bool> _admit;
        private IInternetMapping _router;
        private Task<RouterPortResult> _opening;

        internal EmbeddedInternetSession(Func<IInternetMapping> create) { _create = create; }
        internal InternetAccess State { get; private set; }
        internal string Endpoint { get; private set; } = "";
        internal string Text => State switch
        {
            InternetAccess.Open => "Friends can join at " + Endpoint,
            InternetAccess.OpenManually => "Forward UDP port " + _port.ToString(CultureInfo.InvariantCulture) + " to this computer in your router settings.",
            InternetAccess.SharedAddress => "Your provider does not give you a public address. Use Steam or a VPN.",
            _ => ""
        };
        internal static bool CanOffer(bool owner, bool direct, int port) => owner && direct && port > 0 && port <= ushort.MaxValue;

        // Only the owner thread reads or writes state/admission. Router work never runs on this thread.
        internal bool TryOpen(object ticket, int port, Action<bool> admit)
        {
            if (ticket == null || !CanOffer(true, true, port) || admit == null ||
                (State != InternetAccess.Closed && State != InternetAccess.SharedAddress)) return false;
            _ticket = ticket;
            _port = port;
            _admit = admit;
            _admit(true);
            State = InternetAccess.Opening;
            _use = new PortUse(port);
            StartWhenReady();
            return true;
        }

        private void StartWhenReady()
        {
            if (_opening != null || _use == null || !_use.Previous.IsCompleted) return;
            try { _router = _create(); _opening = _router.Open(_port); }
            catch { State = InternetAccess.OpenManually; ReleaseRouter(); }
        }

        internal void Poll(object ticket)
        {
            if (_ticket == null) return;
            if (!ReferenceEquals(ticket, _ticket)) { Close(); return; }
            if (State == InternetAccess.Opening) StartWhenReady();
            if (State == InternetAccess.Opening && _opening != null && _opening.IsCompleted)
            {
                var job = _opening;
                _opening = null;
                if (job.Status == TaskStatus.Faulted) { var ignored = job.Exception; }
                var result = job.Status == TaskStatus.RanToCompletion ? job.Result : RouterPortResult.Refused;
                if (result == RouterPortResult.Opened) State = InternetAccess.Open;
                else if (result == RouterPortResult.SharedAddress) StopForSharedAddress();
                else { State = InternetAccess.OpenManually; ReleaseRouter(); }
            }
            if (State != InternetAccess.Open) return;
            // Even the first poll may observe a renewal newer than the completed Open task.
            var lease = _router.ReadLease(out var address);
            if (lease == RouterPortResult.SharedAddress) { StopForSharedAddress(); return; }
            if (lease == RouterPortResult.NoRouter)
            {
                // Retry exhausted, not a confirmed loss of ownership. Keep the owner's
                // admission decision and the lease handle for cleanup on explicit Close.
                State = InternetAccess.OpenManually;
                _shownAddress = null;
                Endpoint = "";
                return;
            }
            if (lease != RouterPortResult.Opened || address == null) { Close(); return; }
            if (!address.Equals(_shownAddress))
            {
                _shownAddress = address;
                Endpoint = new IPEndPoint(address, _port).ToString();
            }
        }

        private void StopForSharedAddress()
        {
            _admit(false);
            State = InternetAccess.SharedAddress;
            _shownAddress = null;
            Endpoint = "";
            ReleaseRouter();
        }

        internal void Close()
        {
            _admit?.Invoke(false);
            _admit = null;
            _ticket = null;
            _port = 0;
            State = InternetAccess.Closed;
            _shownAddress = null;
            Endpoint = "";
            ReleaseRouter();
        }

        private void ReleaseRouter()
        {
            var use = _use;
            var router = _router;
            _router = null;
            _opening = null;
            _use = null;
            if (use == null) return;
            use.Release(router?.CloseAsync() ?? Task.CompletedTask);
            _lastCleanup = _lastCleanup.IsCompleted ? use.Finished : Task.WhenAll(_lastCleanup, use.Finished);
        }

        // All UI operations are nonblocking. Only a terminal release spends this single bounded budget.
        internal void WaitForRemoval()
        {
            _lastCleanup.Wait(1900);
        }
    }

#if EMBEDDED_HOST
    public sealed partial class EmbeddedHostController
    {
        private sealed class InternetMapping : IInternetMapping
        {
            private readonly RouterPortMapping _mapping = new RouterPortMapping();
            public RouterPortResult ReadLease(out IPAddress address) => _mapping.ReadLease(out address);
            public Task<RouterPortResult> Open(int port) => _mapping.OpenAsync(port, CancellationToken.None);
            public Task CloseAsync() => _mapping.CloseAsync();
        }

        private readonly EmbeddedInternetSession _internet = new EmbeddedInternetSession(() => new InternetMapping());
        internal InternetAccess Internet => _internet.State;
        internal string InternetText => _internet.Text;
        internal string InternetEndpoint => _internet.Endpoint;
        internal bool InternetPasscodeSet => _startCandidates.HasInternetPasscode(_directGuestTicket);

        internal bool TryOpenToInternet(out string error)
        {
            error = "Internet access is not available for this host.";
            if (!HasVerifiedPublishedCanonicalOwner(_activeOwnerLink?.Owner.Client, out var ticket) ||
                !ReferenceEquals(ticket, _directGuestTicket) || _directGuestSources == null ||
                !EmbeddedInternetSession.CanOffer(true, _startCandidates.IsBoundEmbeddedLan(ticket), _ownerPort))
                return false;
            var sources = _directGuestSources;
            bool opened = _internet.TryOpen(ticket, _ownerPort, enabled =>
            {
                if (ReferenceEquals(ticket, _directGuestTicket)) InternetOpen = enabled;
                else if (!enabled) sources.InternetOpen = false;
            });
            if (opened) error = "";
            return opened;
        }

        internal void CloseToInternet() => _internet.Close();
    }
#endif
}

#if EMBEDDED_HOST
namespace SailwindCoop.WorldServer
{
    internal sealed partial class EmbeddedStartCandidates
    {
        internal bool HasInternetPasscode(Ticket ticket) =>
            OwnsCandidate(ticket) && !string.IsNullOrEmpty(_host?.Config?.EffectivePasscode);
    }
}
#endif
