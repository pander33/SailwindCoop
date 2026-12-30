using System;
using BepInEx;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class EmbeddedHostController
    {
        private EmbeddedDirectGuestSources _directGuestSources;
        private EmbeddedStartCandidates.Ticket _directGuestTicket;
        internal bool InternetOpen
        {
            get => _directGuestSources?.InternetOpen == true && _startCandidates.OwnsCandidate(_directGuestTicket);
            set { if (_directGuestSources != null && _startCandidates.OwnsCandidate(_directGuestTicket)) _directGuestSources.InternetOpen = value; }
        }

        private EmbeddedDirectGuestSources StartDirectGuestScope(EmbeddedStartCandidates.Ticket ticket)
        {
            if (_directGuestSources == null || !ReferenceEquals(_directGuestTicket, ticket))
            {
                _directGuestTicket = ticket;
                _directGuestSources = EmbeddedDirectGuestSources.Create(note => Plugin.Logger?.LogInfo("[EmbeddedHost] " + note));
                _directGuestSources.Refresh();
            }
            return _directGuestSources;
        }

        internal readonly struct EmbeddedLanBindConfig
        {
            internal readonly int ListenPort;
            internal readonly bool AdvertiseLan;
            internal readonly int PlayerLimit;

            internal EmbeddedLanBindConfig(int listenPort, bool advertiseLan)
                : this(listenPort, advertiseLan, 0) { }

            internal EmbeddedLanBindConfig(int listenPort, bool advertiseLan, int playerLimit)
            {
                ListenPort = listenPort;
                AdvertiseLan = advertiseLan;
                PlayerLimit = playerLimit;
            }

            internal bool IsValid => ListenPort >= 0 && ListenPort <= ushort.MaxValue &&
                (PlayerLimit == 0 || (PlayerLimit >= 2 && PlayerLimit <= 250));
            internal bool IsEmpty => ListenPort == 0 && !AdvertiseLan && PlayerLimit == 0;
        }

        private sealed class StandardOwnerPreparation : OwnerPreparation
        {
            private readonly StandardOwnerAudience _audience;
            private readonly EmbeddedLanBindConfig _lanConfig;
            private EmbeddedGuestAdmission _guestAdmission;
            internal override EmbeddedGuestAdmission GuestAdmission => _guestAdmission;

            internal StandardOwnerPreparation(EmbeddedStartCandidates.Ticket ticket, DedicatedClientSession client,
                EmbeddedOwnerProfile profile, StandardOwnerAudience audience,
                EmbeddedLanBindConfig lanConfig = default) : base(ticket, client)
            {
                if (!TryPinProfile(profile)) throw new InvalidOperationException("The selected owner does not match the prepared world.");
                _audience = audience;
                _lanConfig = lanConfig;
            }

            internal override bool Revalidate() => Profile.VerifyStandardLocation(Candidate.Selection) &&
                Profile.VerifySelection(Candidate.Selection, CoopPaths.ProfileRoot);

            internal override bool PrepareAccess(EmbeddedHostController host, EmbeddedOwnerAttempt attempt) =>
                host.CanAdvanceOwnerAttempt(this, attempt) &&
                host._startCandidates.CanUseSelectedOwnerAccess(Candidate, Profile.KeyPath, Profile.PlayerId, Profile.PublicKey) &&
                Client.TryLoadEmbeddedOwnerProfile(Profile, Candidate.Selection) &&
                host.CanAdvanceOwnerAttempt(this, attempt);

            internal override bool Preflight(EmbeddedHostController host, EmbeddedOwnerAttempt attempt) =>
                host.CanAdvanceOwnerAttempt(this, attempt) &&
                host._startCandidates.TryPrepareOwnerCatalog(Candidate, ConfigureStandardOwnerCatalog) &&
                host.CanAdvanceOwnerAttempt(this, attempt);

            internal override bool TryBind(EmbeddedHostController host, EmbeddedOwnerAttempt attempt, out int port)
            {
                port = 0;
                if (!host.CanAdvanceOwnerAttempt(this, attempt) ||
                    !host._startCandidates.HasLiveSelectedOwnerAccess(Candidate, Profile.PlayerId, Profile.PublicKey))
                    return false;
                host._directGuestSources = null;
                host._directGuestTicket = null;
                var audience = _audience;
#if EMBEDDED_HOST
                // Do not initialize Steam for LAN, solo or a menu repaint.
                audience = ResolveAudience(audience, audience != StandardOwnerAudience.DirectAndSteamFriends ||
                    SteamLink.EnsureReady(), out var note);
#endif
                if (audience == StandardOwnerAudience.OwnerOnly)
                    return host._startCandidates.TryBindOwnerLoopback(Candidate, Profile.PlayerId, Profile.PublicKey, out port);
                bool direct = UsesDirectListener(audience);
                if (direct)
                {
                    if (!_lanConfig.IsValid ||
                        !host._startCandidates.TryBindOwnerLanWithGuests(Candidate, Profile.PlayerId, Profile.PublicKey,
                            _lanConfig.ListenPort, _lanConfig.AdvertiseLan, Plugin.Version, out port, out _guestAdmission))
                        return false;
                    if (audience == StandardOwnerAudience.LanGuests)
                    {
#if EMBEDDED_HOST
                        host.SteamRelayNote = note;
#endif
                        return _guestAdmission.TryInstallGuestSourceClassifier(Candidate, host.StartDirectGuestScope(Candidate).Classify);
                    }
                }
                else
                {
                    if (audience != StandardOwnerAudience.LocalGuests && audience != StandardOwnerAudience.SteamRelayOnly)
                        return false;
                    if (!host._startCandidates.TryBindOwnerLoopbackWithLocalGuests(Candidate, Profile.PlayerId, Profile.PublicKey,
                        out port, out _guestAdmission))
                        return false;
                    if (audience == StandardOwnerAudience.LocalGuests) return true;
                }
                // Mixed and Steam-only both require a verified Steam friendship for Relay. Direct
                // guests, when explicitly requested, use the same world's ordinary admission rules.
                if (!host.TryStageSteamRelay(Candidate, port, _guestAdmission, relayOnly: !direct,
                        guestPolicy: guest => guest != null && SteamLink.IsCurrentFriend(guest.Account)))
                    return false;
#if EMBEDDED_HOST
                if (!host.TryStartStandardRelayListener(audience, Candidate, host.TryOpenPrivateRelayListener))
                    return false;
#endif
                return true;
            }

            internal override OwnerLink StageLink(EmbeddedHostController host, EmbeddedOwnerAttempt attempt, int port, long ticket) =>
                host.CanAdvanceOwnerAttempt(this, attempt) &&
                host._startCandidates.TryDescribeOwnerLoopback(Candidate, out int bound) && bound == port
                    ? new StandardOwnerLink(this, attempt, port, ticket) : null;

            private void ConfigureStandardOwnerCatalog(ServerModSharing sharing) =>
                sharing.ConfigureExplicitHostPlugins(Paths.PluginPath, ModSync.LoadedPlugins, ModSync.Excluded,
#if !THUNDERSTORE
                    () => SharesModFiles(_audience, Plugin.Cfg?.ShareMods != null && Plugin.Cfg.ShareMods.Value),
#endif
                    () => ModSync.ReadSettings("Host"));
        }

        private sealed class StandardOwnerLink : OwnerLink
        {
            internal StandardOwnerLink(OwnerPreparation owner, EmbeddedOwnerAttempt attempt, int port, long ticket)
                : base(owner, attempt, port, ticket) { }

            internal override bool IsCurrent(EmbeddedHostController host) => host != null &&
                ReferenceEquals(host._activeOwnerLink, this) && ReferenceEquals(host._ownerAttempt, Attempt) &&
                host.IsCurrentOwnerPreparation(Owner) && Owner.Profile.IsHeld(CoopPaths.ProfileRoot) &&
                host._startCandidates.TryDescribeOwnerLoopback(Owner.Candidate, out int port) && port == Port;

            internal override bool HasSelectedIdentity(DedicatedClientSession client) =>
                Owner.Profile.VerifySelection(Owner.Candidate.Selection, CoopPaths.ProfileRoot) && MatchesCachedIdentity(client);

            internal override bool MatchesCachedIdentity(DedicatedClientSession client) =>
                ReferenceEquals(Owner.Client, client) && client.HasCachedEmbeddedOwnerProfile(Owner.Profile);

            internal override bool MatchesApproval(EmbeddedHostController host) =>
                IsCurrent(host) &&
                host._startCandidates.HasLiveSelectedOwnerAccess(Owner.Candidate, Owner.Profile.PlayerId, Owner.Profile.PublicKey);
            internal override bool HasPublishedRoute(EmbeddedHostController host) =>
                IsCurrent(host) && host._publishedOwnerTicket == Ticket &&
                host.MatchesOwnerRoute(Owner, Ticket, out var scope) && scope.Equals(host._publishedOwnerScope);

            protected override bool PollCore(EmbeddedHostController host)
            {
                if (!IsCurrent(host)) return false;
                if (ReferenceEquals(host._directGuestTicket, Owner.Candidate)) host._directGuestSources.Refresh();
#if EMBEDDED_HOST
                host._internet.Poll(Owner.Candidate);
#endif
                host.PumpSteamRelayToWorld(this);
                bool ok = host._startCandidates.TryPollOwner(Owner.Candidate,
                    () => host.CanAdvanceOwnerAttempt(Owner, Attempt) && IsCurrent(host),
                    (startTs, endTs, executed, dropped) => host.TickCadence.RecordRealtimeCall(
                        startTs, endTs, executed, dropped, UnityEngine.Time.unscaledDeltaTime * 1000.0, GameState.currentlyLoading));
                if (ok && IsCurrent(host)) host.FlushSteamRelayToGuests(this);
                return ok;
            }
        }

#if !THUNDERSTORE
        // A world without guests has nobody to serve. Everyone else follows the owner's setting.
        internal static bool SharesModFiles(StandardOwnerAudience audience, bool shareMods) =>
            shareMods && audience != StandardOwnerAudience.OwnerOnly;
#endif

#if EMBEDDED_HOST
        private const string SteamOfflineLanNote = "Steam is not running. Only LAN players can join.";

        internal static StandardOwnerAudience ResolveAudience(StandardOwnerAudience wanted, bool steamReady, out string note)
        {
            bool fallback = wanted == StandardOwnerAudience.DirectAndSteamFriends && !steamReady;
            note = fallback ? SteamOfflineLanNote : "";
            return fallback ? StandardOwnerAudience.LanGuests : wanted;
        }

        private bool TryStartStandardRelayListener(StandardOwnerAudience audience, EmbeddedStartCandidates.Ticket ticket,
            Func<EmbeddedStartCandidates.Ticket, bool> openListener)
        {
            if (_nativeRelayRequested) return false;
            try
            {
                if (openListener(ticket)) return true;
            }
            catch (Exception e) when (audience == StandardOwnerAudience.DirectAndSteamFriends &&
                (e is System.Reflection.TargetInvocationException || e is System.Runtime.InteropServices.ExternalException ||
                 e is DllNotFoundException || e is EntryPointNotFoundException || e is InvalidOperationException))
            {
                Plugin.Logger?.LogWarning("[EmbeddedHost] Could not start Steam Relay: " + e.Message);
            }

            // Keep the installed classifier, including the direct address policy. Only this first
            // failed attempt admits ordinary loopback guests; a lost live carrier never does.
            // A requested but unavailable native listener suppresses every Steam invitation.
            if (audience != StandardOwnerAudience.DirectAndSteamFriends || _disposed || RecoveryRequired ||
                !_nativeRelayRequested || _nativeRelayListener != null || _relayAttempt == null ||
                !ReferenceEquals(ticket, _relayTicket) || !_startCandidates.IsBoundEmbeddedLan(ticket)) return false;
            _neverOpenedMixedRelay = _relayAttempt;
            LastError = "";
            SteamRelayNote = SteamOfflineLanNote;
            return true;
        }
#endif

        private static bool UsesDirectListener(StandardOwnerAudience audience) =>
            audience == StandardOwnerAudience.LanGuests
#if EMBEDDED_HOST
            || audience == StandardOwnerAudience.DirectAndSteamFriends
#endif
            ;

        internal static bool IsValidStandardOwnerStartOptions(StandardOwnerAudience audience,
            EmbeddedLanBindConfig lanConfig)
        {
            bool validAudience = audience == StandardOwnerAudience.OwnerOnly ||
                audience == StandardOwnerAudience.LocalGuests ||
                UsesDirectListener(audience) || audience == StandardOwnerAudience.SteamRelayOnly;
            if (!validAudience) return false;
            return UsesDirectListener(audience) ? lanConfig.IsValid : lanConfig.IsEmpty;
        }

        internal bool TryPrepareStandardEmbeddedOwner(DedicatedClientSession client, PlayableWorldSelection selection,
            out OwnerPreparation preparation, StandardOwnerAudience audience = StandardOwnerAudience.OwnerOnly,
            EmbeddedLanBindConfig lanConfig = default, string passcode = "", bool guestsStartInHostCrew = true)
        {
            preparation = null;
            if (IsolatedUnityQa.FixtureBuild || client?.State != DedicatedClientState.Idle ||
                !IsValidStandardOwnerStartOptions(audience, lanConfig) ||
                !EmbeddedOwnerProfile.TryRead(CoopPaths.ProfileRoot, out var profile) ||
                !profile.VerifyStandardLocation(selection) || !profile.VerifySelection(selection, CoopPaths.ProfileRoot)) return false;
            try
            {
                if (selection.OwnedWorld.IsNew) selection.NewWorldPlayerLimit = lanConfig.PlayerLimit;
                if (!TryPrepareCanonicalCandidate(selection.OwnedWorld.WorldDirectory, selection, out var ticket))
                    return false;
                bool retained = false;
                try
                {
                    var exact = new StandardOwnerPreparation(ticket, client, profile, audience, lanConfig);
                    if (!exact.CanConnectNext(client) || !_startCandidates.CanOpenCandidate(ticket) ||
                        (audience != StandardOwnerAudience.OwnerOnly && (!_startCandidates.CanPrepareLocalGuests(ticket) ||
                            !_startCandidates.TrySetGuestSessionOptions(ticket, passcode,
                                audience == StandardOwnerAudience.SteamRelayOnly ? 250 : lanConfig.PlayerLimit,
                                guestsStartInHostCrew)))) // the Steam menu has no player field
                        return false;
                    _ownerPreparation = preparation = exact;
                    LastError = "";
                    return retained = true;
                }
                finally
                {
                    if (!retained) TryCancelCanonicalCandidate(ticket);
                }
            }
            catch (Exception e) when (EmbeddedOwnerProfile.IsReadFailure(e))
            {
                LastError = e.Message;
                return false;
            }
        }
    }

    public sealed partial class CoopBehaviour
    {
        // Used by the future guarded owner command, not the public Host menu.
        // Selection is read-only and the chosen descriptor must be carried
        // through to start; Continue cannot silently reselect a newer generation.
        internal bool TrySelectStandardEmbeddedOwnedWorld(Guid? worldToContinue, out PlayableWorldSelection selection)
        {
            selection = null;
            return !IsolatedUnityQa.FixtureBuild && CanStartOwner() && !EmbeddedHost.RecoveryRequired &&
                EmbeddedOwnerProfile.TryRead(CoopPaths.ProfileRoot, out var profile) &&
                TrySelectStandardOwnedWorldForProfile(profile, worldToContinue, out selection);
        }

        private bool TrySelectStandardOwnedWorldForProfile(EmbeddedOwnerProfile profile, Guid? worldToContinue,
            out PlayableWorldSelection selection)
        {
            selection = null;
            if (!profile.IsHeld(CoopPaths.ProfileRoot)) return false;
            try
            {
                var owned = worldToContinue.HasValue
                    ? EmbeddedOwnedWorld.SelectCurrent(profile.WorldRoot, worldToContinue.Value, profile.KeyPath)
                    : EmbeddedOwnedWorld.SelectNew(profile.WorldRoot, profile.KeyPath);
                var exact = PlayableWorldSelection.ForOwnedWorld(owned);
                if (!CanStartOwner() || !profile.VerifySelection(exact, CoopPaths.ProfileRoot)) return false;
                selection = exact;
                return true;
            }
            catch (Exception e) when (EmbeddedOwnerProfile.IsReadFailure(e)) { return false; }
        }

        // Only a future confirmed New action may call this internal command.
        // List/Continue and the prepared-world driver never mint an identity.
        internal bool TryStartNewStandardEmbeddedOwnerSession(string passcode = "")
        {
            var client = Dedicated;
            var host = EmbeddedHost;
            return !IsolatedUnityQa.FixtureBuild && CanStartOwner() &&
                !host.RetainsHostedWorld && !host.RecoveryRequired &&
                client.TryPrepareExplicitNewOwnerProfile(out var profile) &&
                ReferenceEquals(client, Dedicated) && ReferenceEquals(host, EmbeddedHost) &&
                TrySelectStandardOwnedWorldForProfile(profile, null, out var selection) &&
                TryStartStandardEmbeddedOwnerSession(selection, passcode);
        }

        internal bool TryStartStandardEmbeddedOwnerSession(PlayableWorldSelection selection, string passcode = "")
        {
            var host = EmbeddedHost;
            var client = Dedicated;
            return CanStartOwner() && host.TryPrepareStandardEmbeddedOwner(client, selection, out var preparation) &&
                TryStartPreparedOwner(host, preparation, passcode);
        }
    }
}
