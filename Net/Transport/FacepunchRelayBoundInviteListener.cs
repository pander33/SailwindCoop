#if EMBEDDED_HOST_PREVIEW
using System;

namespace SailwindCoop.Net
{
    // Evidence that one Relay listener is open for one account and virtual port. It never creates,
    // polls or closes a socket. The listener supplies the proof and retires it before its own close.
    internal sealed class FacepunchRelayBoundInviteListener
    {
        private readonly EmbeddedRelayLifetime _lifetime;
        private readonly EmbeddedRelayLifetime.Attempt _attempt;
        private readonly Func<bool> _ownsBind;
        private readonly EmbeddedRelayInviteOffers.Listener _token;
        internal bool Retired { get; private set; }

        private FacepunchRelayBoundInviteListener(EmbeddedRelayLifetime lifetime, EmbeddedRelayLifetime.Attempt attempt,
            EmbeddedSteamRelayTarget target, Func<bool> ownsBind)
        {
            _lifetime = lifetime;
            _attempt = attempt;
            _ownsBind = ownsBind;
            _token = new EmbeddedRelayInviteOffers.Listener(target);
        }

        internal static FacepunchRelayBoundInviteListener TryRetain(EmbeddedRelayLifetime lifetime,
            EmbeddedRelayLifetime.Attempt attempt, ulong boundAccount, int boundVirtualPort, Func<bool> ownsBind)
        {
            if (lifetime == null || attempt == null || ownsBind == null ||
                !EmbeddedSteamRelayTarget.TryCreate(boundAccount, boundVirtualPort, out var target)) return null;
            var candidate = new FacepunchRelayBoundInviteListener(lifetime, attempt, target, ownsBind);
            return candidate.ReadBoundToken() == null ? null : candidate;
        }

        internal bool BelongsTo(EmbeddedRelayLifetime lifetime, EmbeddedRelayLifetime.OwnerPermit permit) =>
            ReferenceEquals(_lifetime, lifetime) && ReferenceEquals(_attempt, permit?.Attempt);

        internal EmbeddedRelayInviteOffers.Listener ReadBoundToken()
        {
            if (Retired) return null;
            // An uncertain listener is not advertised, and an old proof does not come back.
            try { if (_ownsBind() && !Retired) return _token; }
            catch (Exception) { }
            Retired = true;
            return null;
        }

        internal void Retire() => Retired = true;
    }
}
#endif
