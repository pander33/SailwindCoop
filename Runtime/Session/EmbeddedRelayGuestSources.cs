using System;
using System.Net;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // Classify the transport only. Identity, catalog, capacity and Playing are still decided by WorldServer.
    internal sealed class EmbeddedRelayGuestSources
    {
        private readonly EmbeddedRelayLifetime _lifetime;
        private readonly EmbeddedRelayLifetime.Attempt _attempt;
        private readonly Func<bool> _current, _allowDirect;
        private readonly EmbeddedDirectGuestSources _direct;
        private readonly Func<EmbeddedRelayAdapter.Binding, bool> _allowRelay;

        internal EmbeddedRelayGuestSources(EmbeddedRelayLifetime lifetime, EmbeddedRelayLifetime.Attempt attempt,
            Func<bool> current, Func<bool> allowDirect, Func<EmbeddedRelayAdapter.Binding, bool> allowRelay,
            EmbeddedDirectGuestSources direct = null)
        {
            _lifetime = lifetime;
            _attempt = attempt;
            _current = current;
            _allowDirect = allowDirect;
            _direct = direct;
            _allowRelay = allowRelay;
        }

        internal bool Classify(IPAddress address, int port, out EmbeddedGuestAdmission.GuestTransportLease lease)
        {
            lease = default;
            if (address == null || port <= 0 || port > ushort.MaxValue || !_current()) return false;
            var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            if (IPAddress.IsLoopback(normalized))
            {
                if (_lifetime.ClassifySource(_attempt, new IPEndPoint(normalized, port), out var binding) !=
                    EmbeddedRelayOrigin.Current || binding == null) return false;
                bool RelayStillAllowed()
                {
                    if (!_current() || !_lifetime.IsGuestCurrent(_attempt, binding)) return false;
                    try { return _allowRelay(binding); }
                    catch (Exception) { return false; }
                }
                if (!RelayStillAllowed()) return false;
                lease = new EmbeddedGuestAdmission.GuestTransportLease(isRelay: true, RelayStillAllowed);
                return true;
            }

            // An unrecognized local socket never falls through to the direct guest path.
            EmbeddedGuestAdmission.GuestTransportLease directLease = default;
            if (!_allowDirect() || (_direct != null && !_direct.Classify(normalized, port, out directLease))) return false;
            bool DirectStillAllowed() => _current() && _allowDirect() && (directLease.StillAllowed?.Invoke() ?? true);
            if (!DirectStillAllowed()) return false;
            lease = new EmbeddedGuestAdmission.GuestTransportLease(isRelay: false, DirectStillAllowed, directLease.PlayingStillAllowed);
            return true;
        }
    }
}
