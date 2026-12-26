#if EMBEDDED_HOST
using System.Globalization;
using System.Runtime.CompilerServices;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopBehaviour
    {
        // The player's approval of one invitation. It lives only in memory, for this client session.
        private sealed class PrivateRelayConsent
        {
            internal EmbeddedSteamRelayTarget Target;
            internal ulong Recipient;
            internal string Passcode = "";
            internal LocalInstanceSlot.Lease Lease;
            internal DedicatedClientSession Session;
            internal string Profile;

            // A temporary sign-out keeps the approval. The dial itself needs the exact account online.
            internal bool Current(CoopBehaviour coop)
            {
                ulong account = SteamLink.IsInviteAvailable ? SteamLink.MyId : 0UL;
                return Session != null && ReferenceEquals(Session, coop.Dedicated) && Profile == coop.LocalProfileGuid &&
                    LocalInstanceSlot.IsActiveOwnerLease(Lease) && (account == 0 || account == Recipient);
            }
        }

        private const string PrivateRelayConsentLost = "This Steam invitation is no longer valid. Ask your friend for a new one.";

        // The key is the exact target object. A bookmark, copied link or typed account cannot equal it.
        private readonly ConditionalWeakTable<JoinTarget, PrivateRelayConsent> _privateRelayConsent =
            new ConditionalWeakTable<JoinTarget, PrivateRelayConsent>();

        private bool IsPrivateRelayTarget(JoinTarget route) => route != null && _privateRelayConsent.TryGetValue(route, out _);

        private PrivateRelayConsent ConsentFor(JoinTarget route) =>
            route != null && _privateRelayConsent.TryGetValue(route, out var consent) && consent.Current(this) ? consent : null;

        // True when the target is a Relay route, also when it cannot start any more.
        private bool TryStartPrivateRelay(JoinTarget target, bool preserveReconnect)
        {
            if (!IsPrivateRelayTarget(target)) return false;
            var consent = ConsentFor(target);
            if (consent == null)
            {
                Reconnect.Cancel();
                Notice(PrivateRelayConsentLost);
                return true;
            }
            StartDedicatedClientSessionCore(target.Address, target.Port, consent.Passcode, preserveReconnect, relayTarget: target);
            return true;
        }

        internal bool CanConfirmPrivateRelayJoin
        {
            get
            {
                var client = Dedicated;
                return !IsolatedUnityQa.FixtureBuild && client != null && !client.IsActive && _activeJoinTarget == null &&
                    _ownerJoin == null && !GameState.playing && !GameState.currentlyLoading && !GameState.changingStartRegion &&
                    !SessionBlocked() && !RestartPending() && !HasPendingWorldJoin && !LeavingWorld && !ReturningToMainMenu &&
                    !NeedsPasscodePrompt && Reconnect?.Active != true && EmbeddedHost?.RetainsHostedWorld != true &&
                    PatchHealth.Blocker == null && LocalInstanceSlot.IsActiveOwnerLease(LocalInstanceSlot.ReadActiveOwnerLease());
            }
        }

        // The only way from an invitation to a dial: an explicit choice of the review that is on screen.
        internal bool ConfirmPrivateRelayJoin(EmbeddedRelayInvitations.Review review)
        {
            if (!CanConfirmPrivateRelayJoin ||
                !SteamLink.TryConfirmReviewedRelayInvite(review, out var target, out ulong recipient)) return false;
            PrepareSteamRequest();
            var route = new JoinTarget(JoinTransport.Steam, target.Account.ToString(CultureInfo.InvariantCulture),
                target.VirtualPort, LocalPlayerName, SteamLink.NameOf(target.Account), isDedicated: true);
            _privateRelayConsent.Add(route, new PrivateRelayConsent
            {
                Target = target,
                Recipient = recipient,
                Lease = LocalInstanceSlot.ReadActiveOwnerLease(),
                Session = Dedicated,
                Profile = LocalProfileGuid,
            });
            return TryStartPrivateRelay(route, preserveReconnect: false) && ReferenceEquals(_activeJoinTarget, route);
        }
    }
}
#endif
