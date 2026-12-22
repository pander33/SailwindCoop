#if EMBEDDED_HOST_PREVIEW
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    public sealed partial class EmbeddedHostController
    {
        private sealed class PreviewRelayBinding
        {
            internal readonly EmbeddedRelayLifetime Lifetime;
            internal readonly EmbeddedRelayLifetime.OwnerPermit Permit;
            internal readonly FacepunchRelayBoundInviteListener Listener;

            internal PreviewRelayBinding(EmbeddedRelayLifetime lifetime, EmbeddedRelayLifetime.OwnerPermit permit,
                FacepunchRelayBoundInviteListener listener)
            { Lifetime = lifetime; Permit = permit; Listener = listener; }
        }

        private PreviewRelayBinding _relayInvitePreviewBinding;
        private EmbeddedRelayInviteOffers.Offer _relayInvitePreviewOffer;

        // Handoff for the owner of the actual Steam listener. It supplies evidence only;
        // it cannot admit a guest, enable Listen, renew an owner permit, or advertise a world.
        internal bool AttachBoundRelayInvitePreview(OwnerLink owner, FacepunchRelayBoundInviteListener listener)
        {
            var previous = _relayInvitePreviewBinding;
            if (listener == null || !HasVerifiedPublishedCanonicalOwner(owner?.Owner?.Client, out _) ||
                !TryGetActiveRelayPermit(owner, out var lifetime, out var permit) || !listener.BelongsTo(lifetime, permit) ||
                listener.ReadBoundToken() == null || !HasVerifiedPublishedCanonicalOwner(owner.Owner.Client, out _) ||
                !TryGetActiveRelayPermit(owner, out _, out var current) || !ReferenceEquals(current, permit) ||
                !ReferenceEquals(previous, _relayInvitePreviewBinding)) return false;
            if (ReferenceEquals(_relayInvitePreviewBinding?.Listener, listener) &&
                ReferenceEquals(_relayInvitePreviewBinding.Permit, permit)) return true;
            RetireRelayInvitePreview();
            _relayInvitePreviewBinding = new PreviewRelayBinding(lifetime, permit, listener);
            return true;
        }

        internal void WithdrawBoundRelayInvitePreview(FacepunchRelayBoundInviteListener listener)
        {
            if (listener != null && ReferenceEquals(_relayInvitePreviewBinding?.Listener, listener)) RetireRelayInvitePreview();
        }

        private bool RelayInviteBindingCurrent(DedicatedClientSession client, PreviewRelayBinding binding) =>
            binding != null && ReferenceEquals(_relayInvitePreviewBinding, binding) &&
            HasVerifiedPublishedCanonicalOwner(client, out _) && TryGetActiveRelayPermit(_activeOwnerLink, out _, out var permit) &&
            ReferenceEquals(permit, binding.Permit) && ReferenceEquals(_relayInvitePreviewBinding, binding);

        private EmbeddedRelayInviteOffers.Listener ReadRelayInvitePreviewToken(DedicatedClientSession client, PreviewRelayBinding binding)
        {
            if (!RelayInviteBindingCurrent(client, binding)) return null;
            var token = binding.Listener.ReadBoundToken();
            if (token == null)
            {
                if (ReferenceEquals(binding, _relayInvitePreviewBinding)) RetireRelayInvitePreview();
                return null;
            }
            return RelayInviteBindingCurrent(client, binding) ? token : null;
        }

        internal bool CanOpenRelayInvitePreview(DedicatedClientSession client) =>
            ReadRelayInvitePreviewToken(client, _relayInvitePreviewBinding) != null;

        internal bool TryOpenRelayInvitePreview(DedicatedClientSession client, out EmbeddedRelayInviteOffers.Offer offer,
            out SteamInviteFriend[] friends)
        {
            offer = null;
            friends = null;
            var binding = _relayInvitePreviewBinding;
            if (ReadRelayInvitePreviewToken(client, binding) == null) return false;
            CloseRelayInvitePreviewOffer(_relayInvitePreviewOffer);
            if (!SteamLink.TryOpenRelayInviteOffer(binding.Lifetime, binding.Permit,
                    () => ReadRelayInvitePreviewToken(client, binding), out var opened)) return false;
            _relayInvitePreviewOffer = opened;
            friends = SteamLink.GetInviteFriends();
            if (friends == null || !IsRelayInvitePreviewCurrent(client, opened))
            {
                CloseRelayInvitePreviewOffer(opened);
                return false;
            }
            offer = opened;
            return true;
        }

        internal bool IsRelayInvitePreviewCurrent(DedicatedClientSession client, EmbeddedRelayInviteOffers.Offer offer) =>
            offer != null && ReferenceEquals(_relayInvitePreviewOffer, offer) &&
            ReadRelayInvitePreviewToken(client, _relayInvitePreviewBinding) != null && SteamLink.IsRelayInviteOfferCurrent(offer);

        internal bool TrySendRelayInvitePreview(DedicatedClientSession client, EmbeddedRelayInviteOffers.Offer offer, ulong friend)
        {
            if (!IsRelayInvitePreviewCurrent(client, offer))
            {
                CloseRelayInvitePreviewOffer(offer);
                return false;
            }
            try { return SteamLink.TrySendRelayInvite(offer, friend); }
            finally { CloseRelayInvitePreviewOffer(offer); }
        }

        internal void CloseRelayInvitePreviewOffer(EmbeddedRelayInviteOffers.Offer offer)
        {
            if (offer == null || !ReferenceEquals(_relayInvitePreviewOffer, offer)) return;
            _relayInvitePreviewOffer = null;
            SteamLink.CloseRelayInviteOffer(offer);
        }

        private void RetireRelayInvitePreview()
        {
            _relayInvitePreviewBinding = null;
            CloseRelayInvitePreviewOffer(_relayInvitePreviewOffer);
        }
    }

    internal sealed partial class EmbeddedHostActionGateway
    {
        private bool TryGetRelayInvitePreviewOwner(MainMenuExitApproval scope, out EmbeddedHostController host,
            out DedicatedClientSession client)
        {
            host = _coop.EmbeddedHost;
            client = _coop.Dedicated;
            return !IsolatedUnityQa.FixtureBuild && host != null && client != null && scope?.Mode == MainMenuExitMode.EmbeddedHost &&
                _coop.EmbeddedOwnerPlaying && scope.Matches(_coop.CaptureMainMenuExitApproval());
        }

        internal bool CanOpenRelayInvitePreview(MainMenuExitApproval scope) =>
            TryGetRelayInvitePreviewOwner(scope, out var host, out var client) && host.CanOpenRelayInvitePreview(client);

        internal bool TryOpenRelayInvitePreview(MainMenuExitApproval scope, out EmbeddedHostController host,
            out EmbeddedRelayInviteOffers.Offer offer, out SteamInviteFriend[] friends)
        {
            offer = null;
            friends = null;
            return TryGetRelayInvitePreviewOwner(scope, out host, out var client) &&
                host.TryOpenRelayInvitePreview(client, out offer, out friends);
        }

        internal bool IsRelayInvitePreviewCurrent(MainMenuExitApproval scope, EmbeddedHostController expected,
            EmbeddedRelayInviteOffers.Offer offer) => TryGetRelayInvitePreviewOwner(scope, out var host, out var client) &&
                ReferenceEquals(host, expected) && host.IsRelayInvitePreviewCurrent(client, offer);

        internal bool TrySendRelayInvitePreview(MainMenuExitApproval scope, EmbeddedHostController expected,
            EmbeddedRelayInviteOffers.Offer offer, ulong friend) => TryGetRelayInvitePreviewOwner(scope, out var host, out var client) &&
                ReferenceEquals(host, expected) && host.TrySendRelayInvitePreview(client, offer, friend);
    }
}
#endif
