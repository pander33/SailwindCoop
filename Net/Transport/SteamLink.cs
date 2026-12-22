using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Steamworks;

namespace SailwindCoop.Net
{
    internal readonly struct SteamInviteFriend
    {
        public readonly ulong Id;
        public readonly string Name;

        internal SteamInviteFriend(ulong id, string name)
        {
            Id = id;
            Name = name;
        }
    }

    /// <summary>A Steam friend who is in the game right now.</summary>
    public struct SteamFriendInfo
    {
        public ulong Id;
        public string Name;
        /// <summary>The friend is hosting a co-op session or playing on a dedicated server.</summary>
        public bool Hosting;
        /// <summary>The session uses this build's protocol.</summary>
        public bool SameVersion;
        /// <summary>True when the friend is on a dedicated WorldServer rather than hosting P2P.</summary>
        public bool IsDedicated;
        public string DedicatedHost;
        public int DedicatedPort;
    }

    /// <summary>
    /// The only door to Steam. Nothing in its signatures or fields is a Steamworks type, and every call
    /// into <see cref="SteamNative"/> goes through a non-inlined method inside a try/catch: when the
    /// Steam wrapper or the native library is missing, the failure surfaces here as a message and the
    /// LAN transport never notices. Steam is not touched at all until <see cref="EnsureReady"/> is called.
    /// Main thread only.
    /// </summary>
    public static class SteamLink
    {
        /// <summary>Sailwind's Steam application id.</summary>
        public const uint AppId = 1764530;

        public static bool Ready { get; private set; }
        /// <summary>Why Steam is unavailable, in the player's terms; empty when it is ready.</summary>
        public static string Error { get; private set; } = "";
        // Broken binaries cannot be fixed by calling the same initializer each time.
        // Only passive startup honors this; an explicit Steam action can try again.
        internal static bool PassiveInitFailureIsTerminal { get; private set; }
        /// <summary>Starts the Steam client API on first use. Safe to call again after a failure.</summary>
        public static bool EnsureReady()
        {
            if (Runtime.IsolatedUnityQa.FixtureBuild)
            {
                PassiveInitFailureIsTerminal = true;
                Error = "Steam integration is disabled in this isolated QA client.";
                return false;
            }
            if (Ready) return true;
            try
            {
                InitCore();
                Ready = true;
                PassiveInitFailureIsTerminal = false;
                Error = "";
                Plugin.Logger.LogInfo("[Steam] Ready: " + MyName + " (" + MyId + ")");
            }
            catch (Exception e)
            {
                string nextError = ExplainInitFailure(e, out bool terminal);
                PassiveInitFailureIsTerminal = terminal;
                if (!string.Equals(Error, nextError, StringComparison.Ordinal))
                    Plugin.Logger.LogWarning("[Steam] Init failed: " + e.GetType().Name + ": " + e.Message);
                Error = nextError;
            }
            return Ready;
        }

        /// <summary>Per-frame callback pump. Free when Steam was never started.</summary>
        public static void Tick()
        {
            if (!Ready) return;
            if (RelayInvitations.IsWaiting || RelayInviteOffers.HasOpen)
            {
                ulong account = InviteAccount;
                RelayInvitations.ObserveAccount(account);
                RelayInviteOffers.ObserveAccount(account);
            }
            try { TickCore(); }
            catch (Exception e) { Plugin.Logger.ReportError("[Steam] Callback pump failed", e, ref _tickFailures); }
        }

        public static ulong MyId => Ready ? Guarded(MyIdCore, 0UL) : 0UL;
        public static string MyName => Ready ? Guarded(MyNameCore, "") : "";

        /// <summary>Friends currently in the game, hosts first.</summary>
        public static SteamFriendInfo[] FriendsInGame()
        {
            return Ready ? Guarded(FriendsCore, new SteamFriendInfo[0]) : new SteamFriendInfo[0];
        }

        public static string NameOf(ulong steamId)
        {
            return Ready ? Guarded(() => NameOfCore(steamId), "") : "";
        }

        // Retired public transport surface. Steam now supplies invitations only.
        public static IDatagramRelay OpenHost(bool friendsOnly, bool publishPresence = true) => null;
        public static IDatagramRelay OpenClient(ulong hostId) => null;
        public static void CloseRelay() { }
        public static void SetFriendsOnly(bool friendsOnly) { }
        public static void Advertise(bool open) { }
        public static void Block(ulong steamId) { }

        /// <summary>Opens the Steam friends overlay so the user can invite friends.</summary>
        public static bool OpenFriendsOverlay() => Ready && Guarded(OpenFriendsOverlayCore, false);

        /// <summary>Publishes or clears a joinable dedicated server rich-presence link on Steam.</summary>
        public static void PublishDedicatedServer(string host, int port, bool open)
        {
            if (Ready) Guarded(() => { PublishDedicatedCore(host ?? "", port, open); return true; }, false);
        }

        internal static bool IsInviteAvailable => Ready && Guarded(InviteAvailableCore, false);

        internal static bool TryPublishOwnedDedicatedPresence(object owner, string connect) =>
            Ready && Guarded(() => PublishOwnedDedicatedCore(owner, connect), false);

        internal static void ClearOwnedDedicatedPresence(object owner)
        {
            if (Ready) Guarded(() => { ReleaseOwnedDedicatedCore(owner); return true; }, false);
        }

        internal static SteamInviteFriend[] GetInviteFriends() =>
            Ready ? Guarded(GetInviteFriendsCore, null) : null;

        /// <summary>True only while Steam itself confirms this account as a friend.</summary>
        internal static bool IsCurrentFriend(ulong steamId) =>
            Ready && steamId != 0UL && Guarded(() => IsCurrentFriendCore(steamId), false);

        internal static bool TrySendDedicatedInvite(string connect, ulong friendId) =>
            Ready && Guarded(() => SendDedicatedInviteCore(connect, friendId), false);

        /// <summary>Returns a pending dedicated-server invite/join request from Steam, once.</summary>
        public static bool TakeDedicatedJoinRequest(out JoinLinkTarget target)
        {
            if (!Ready)
            {
                target = default(JoinLinkTarget);
                return false;
            }
            target = Guarded(_takeDedicatedJoinRequest, default(JoinLinkTarget));
            return target.IsValid && target.Kind == JoinLinkTargetKind.DedicatedServer;
        }

        private static readonly Func<JoinLinkTarget> _takeDedicatedJoinRequest = TakeDedicatedJoinRequestCore;
        private static readonly EmbeddedRelayInvitations RelayInvitations = new EmbeddedRelayInvitations();
        private static readonly EmbeddedRelayInviteOffers RelayInviteOffers = new EmbeddedRelayInviteOffers();
        private static ulong InviteAccount => IsInviteAvailable ? MyId : 0UL;

        // Opt-in only. A window is valid for this signed-in account and this particular menu/attempt.
        // These methods do not initialize Steam, advertise a host, or allow the public join path to dial.
        internal static EmbeddedRelayInvitations.Window OpenRelayInviteWindow() => RelayInvitations.Open(InviteAccount);
        internal static void CloseRelayInviteWindow(EmbeddedRelayInvitations.Window window) => RelayInvitations.Close(window);
        internal static bool TryTakeRelayInvite(EmbeddedRelayInvitations.Window window, out EmbeddedSteamRelayTarget target)
        {
            target = default;
            return RelayInvitations.IsWaiting && RelayInvitations.TryTake(window, InviteAccount, out target);
        }
        internal static bool CaptureRelayInvite(ulong invitingAccount, JoinLinkTarget parsed, ref JoinLinkTarget pendingDedicated) =>
            RelayInvitations.IsWaiting && RelayInvitations.Capture(InviteAccount, invitingAccount, parsed, ref pendingDedicated);
        internal static void SupersedeRelayInvite() => RelayInvitations.DiscardPending();

#if EMBEDDED_HOST_PREVIEW
        internal static EmbeddedRelayInvitations.Window OpenRelayInvitePreviewWindow(Func<bool> scopeCurrent) =>
            RelayInvitations.OpenDisplayOnly(InviteAccount, scopeCurrent);
        internal static bool IsCurrentRelayInviteWindow(EmbeddedRelayInvitations.Window window) =>
            RelayInvitations.IsCurrent(window, InviteAccount);
        internal static bool IsCurrentRelayInviteReview(EmbeddedRelayInvitations.Review review) =>
            RelayInvitations.IsCurrentReview(review, InviteAccount);
        internal static bool TryReviewRelayInvite(EmbeddedRelayInvitations.Window window, out EmbeddedRelayInvitations.Review review) =>
            RelayInvitations.TryReview(window, InviteAccount, out review);

        internal static bool TryConfirmReviewedRelayInvite(EmbeddedRelayInvitations.Review displayed,
            out EmbeddedSteamRelayTarget target, out ulong recipient)
        {
            recipient = InviteAccount;
            return RelayInvitations.TryConfirm(displayed, recipient, out target);
        }
#endif

        // Call after the exact Embedded owner and its real Steam listener are ready. The picker
        // can use the existing GetInviteFriends; only a deliberate click calls TrySendRelayInvite.
        internal static bool TryOpenRelayInviteOffer(EmbeddedRelayLifetime lifetime, EmbeddedRelayLifetime.OwnerPermit permit,
            Func<EmbeddedRelayInviteOffers.Listener> readBoundListener, out EmbeddedRelayInviteOffers.Offer offer)
        {
            offer = null;
            ulong account = InviteAccount;
            if (!RelayInviteOffers.TryOpen(lifetime, permit, readBoundListener, account, out var opened)) return false;
            if (InviteAccount != account || !RelayInviteOffers.CanSelect(opened))
            {
                RelayInviteOffers.Close(opened);
                return false;
            }
            offer = opened;
            return true;
        }

#if EMBEDDED_HOST_PREVIEW
        internal static bool IsRelayInviteOfferCurrent(EmbeddedRelayInviteOffers.Offer offer) => RelayInviteOffers.CanSelect(offer);
#endif
        internal static void CloseRelayInviteOffer(EmbeddedRelayInviteOffers.Offer offer) => RelayInviteOffers.Close(offer);
        internal static bool TryTakeRelayInviteOffer(EmbeddedRelayInviteOffers.Offer offer, ulong localAccount, out string connect) =>
            RelayInviteOffers.TryTake(offer, localAccount, out connect);

        internal static bool TrySendRelayInvite(EmbeddedRelayInviteOffers.Offer offer, ulong selectedFriend)
        {
            if (!RelayInviteOffers.CanSelect(offer)) return false;
            try { return Ready && Guarded(() => SendDedicatedInviteCore(null, selectedFriend, offer), false); }
            finally { RelayInviteOffers.Close(offer); } // Never retry an ambiguous native result on the old click.
        }

        public static bool FailureIsFinal => false;
        public static ulong TakeJoinRequest() => 0UL;
        public static string TakeFailure() => null;

        public static void Shutdown()
        {
            RelayInvitations.Reset();
            RelayInviteOffers.Reset();
            if (!Ready) return;
            Ready = false;
            try { ShutdownCore(); } catch { }
        }

        private static Runtime.CoopLog.Repeat _tickFailures;

        private static T Guarded<T>(Func<T> call, T fallback)
        {
            try { return call(); }
            catch (Exception e)
            {
                Plugin.Logger.ReportError("[Steam] Call failed", e, ref _tickFailures);
                return fallback;
            }
        }

        private static string ExplainInitFailure(Exception e, out bool terminal)
        {
            while (e.InnerException != null && !(e is SteamClientRestartRequiredException)) e = e.InnerException;
            terminal = true;
            if (e is SteamClientRestartRequiredException) return e.Message;
            if (e is DllNotFoundException || e is EntryPointNotFoundException)
                return "steam_api64.dll is missing or incompatible. Reinstall the mod with all its files.";
            if (e is FileNotFoundException || e is FileLoadException || e is TypeLoadException || e is BadImageFormatException)
                return "Facepunch.Steamworks.Win64.dll is missing or incompatible. Reinstall the mod with all its files.";
            if (e is PlatformNotSupportedException)
                return "Steam is unavailable on this platform.";

            // SteamApi_Init does not distinguish a stopped Steam client from an account
            // that cannot use this game. Neither is proof of a permanent dependency error.
            terminal = false;
            if (e.Message != null && e.Message.IndexOf("SteamApi_Init", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Steam is not running, or this Steam account does not own Sailwind.";
            return "Steam is unavailable: " + e.Message;
        }

        [MethodImpl(MethodImplOptions.NoInlining)] private static void InitCore() => SteamNative.Init();
        [MethodImpl(MethodImplOptions.NoInlining)] private static void TickCore() => SteamNative.Tick();
        [MethodImpl(MethodImplOptions.NoInlining)] private static ulong MyIdCore() => SteamNative.MyId();
        [MethodImpl(MethodImplOptions.NoInlining)] private static string MyNameCore() => SteamNative.MyName();
        [MethodImpl(MethodImplOptions.NoInlining)] private static SteamFriendInfo[] FriendsCore() => SteamNative.FriendsInGame();
        [MethodImpl(MethodImplOptions.NoInlining)] private static string NameOfCore(ulong id) => SteamNative.NameOf(id);
        [MethodImpl(MethodImplOptions.NoInlining)] private static JoinLinkTarget TakeDedicatedJoinRequestCore() => SteamNative.TakeDedicatedJoinRequest();
        [MethodImpl(MethodImplOptions.NoInlining)] private static void PublishDedicatedCore(string host, int port, bool open) => SteamNative.PublishDedicated(host, port, open);
        [MethodImpl(MethodImplOptions.NoInlining)] private static void ShutdownCore() => SteamNative.Shutdown();
        [MethodImpl(MethodImplOptions.NoInlining)] private static bool OpenFriendsOverlayCore() => SteamNative.OpenFriendsOverlay();
        [MethodImpl(MethodImplOptions.NoInlining)] private static bool InviteAvailableCore() => SteamNative.IsInviteAvailable();
        [MethodImpl(MethodImplOptions.NoInlining)] private static bool PublishOwnedDedicatedCore(object owner, string connect) =>
            SteamNative.PublishOwnedDedicated(owner, connect);
        [MethodImpl(MethodImplOptions.NoInlining)] private static void ReleaseOwnedDedicatedCore(object owner) =>
            SteamNative.ReleaseOwnedDedicated(owner);
        [MethodImpl(MethodImplOptions.NoInlining)] private static SteamInviteFriend[] GetInviteFriendsCore() =>
            SteamNative.GetInviteFriends();
        [MethodImpl(MethodImplOptions.NoInlining)] private static bool IsCurrentFriendCore(ulong steamId) =>
            SteamNative.IsCurrentFriend(steamId);
        [MethodImpl(MethodImplOptions.NoInlining)] private static bool SendDedicatedInviteCore(string connect, ulong friendId,
            EmbeddedRelayInviteOffers.Offer relay = null) => SteamNative.SendDedicatedInvite(connect, friendId, relay);
    }

    internal sealed class SteamClientRestartRequiredException : InvalidOperationException
    {
        internal SteamClientRestartRequiredException(Exception inner = null)
            : base("Steam initialization could not be cleaned up. Restart Sailwind before using Steam invites.", inner) { }
    }

    // Main-thread ownership of the Facepunch wrapper. Its IsValid becomes true
    // before native dispatch and SteamFriends initialization are complete.
    internal struct SteamClientInitLease
    {
        private enum State { None, Starting, ReadyOwned, RestartRequired }
        private State _state;

        internal void EnsureInitialized(Func<bool> isValid, Action start, Action stop)
        {
            if (_state == State.RestartRequired) throw new SteamClientRestartRequiredException();
            if (_state == State.Starting) throw new InvalidOperationException("Steam initialization is already in progress.");
            if (isValid()) return; // A genuinely pre-existing SteamClient belongs to another plugin.

            _state = State.Starting;
            try
            {
                start();
                _state = State.ReadyOwned;
            }
            catch
            {
                try
                {
                    // SteamAPI.Init returning false has not set IsValid. Only
                    // unwind a partially initialized wrapper from OUR call.
                    if (isValid())
                    {
                        stop();
                        if (isValid()) throw new InvalidOperationException("Steam API remained initialized after rollback.");
                    }
                    _state = State.None;
                }
                catch (Exception cleanupFailure)
                {
                    // Shutdown can fail even after it lowered IsValid. Don't
                    // attempt to clean or adopt the wrapper in a later frame:
                    // another plugin may have restarted it in the meantime.
                    _state = State.RestartRequired;
                    throw new SteamClientRestartRequiredException(cleanupFailure);
                }
                throw;
            }
        }

        internal void Release(Action stop)
        {
            if (_state != State.ReadyOwned) return;
            stop();
            _state = State.None;
        }
    }

    /// <summary>Everything that names a Steamworks type. Reached only through <see cref="SteamLink"/>.</summary>
    internal static class SteamNative
    {
        /// <summary>Rich presence key a host publishes; the value is its protocol version.</summary>
        private const string PresenceKey = "sailwind_coop";

        private static SteamClientInitLease _clientInit;
        private static bool _hooked;
        private static bool _pluginLibraryLoaded;
        /// <summary>Steam's reserved rich presence key: its value is handed to whoever joins through Steam.</summary>
        private const string ConnectKey = "connect";
        private static JoinLinkTarget _dedicatedJoinRequest;
        // Peers whose refusal is already in the log: a refused peer asks again with every packet.
        private static readonly Runtime.DedicatedSteamPresenceLease _dedicatedPresence = new Runtime.DedicatedSteamPresenceLease();
        private static readonly System.Diagnostics.Stopwatch _dedicatedClearSince = new System.Diagnostics.Stopwatch();
        private const long DedicatedClearRetryMs = 5000;
        // How long a quitting game waits for Steam to send what is queued (the disconnect packets).
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string path);

        public static void Init()
        {
            PreloadNative();
            _clientInit.EnsureInitialized(() => SteamClient.IsValid,
                () => SteamClient.Init(SteamLink.AppId, false), SteamClient.Shutdown);
            if (_hooked) return;
            SteamFriends.OnGameRichPresenceJoinRequested += OnJoinRequested;
            _hooked = true;
        }

        /// <summary>
        /// The wrapper's P/Invokes name "steam_api64", and Windows looks for it beside the executable,
        /// never in the plugin folder. Loading it once by full path makes every later call bind to it.
        /// A copy beside the executable wins.
        /// </summary>
        private static void PreloadNative()
        {
            if (_pluginLibraryLoaded) return;
            const string name = "steam_api64.dll";
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            if (!string.IsNullOrEmpty(exeDir) && File.Exists(Path.Combine(exeDir, name))) return;
            string here = Path.GetDirectoryName(typeof(SteamNative).Assembly.Location);
            string candidate = Path.Combine(here ?? "", name);
            if (!File.Exists(candidate)) throw new DllNotFoundException(name);
            if (LoadLibraryW(candidate) == IntPtr.Zero)
                throw new DllNotFoundException(name + " (Windows error " + Marshal.GetLastWin32Error() + ")");
            // Keep the process-lifetime load; retries must not increment its refcount.
            _pluginLibraryLoaded = true;
        }

        public static void Tick()
        {
            SteamClient.RunCallbacks();
            if (_dedicatedPresence.ClearPending && _dedicatedClearSince.ElapsedMilliseconds >= DedicatedClearRetryMs)
                TryClearDedicatedPresence();
        }

        public static ulong MyId() => SteamClient.SteamId;
        public static string MyName() => SteamClient.Name ?? "";
        public static string NameOf(ulong id)
        {
            string name = new Friend(id).Name;
            // Steam answers "[unknown]" for an account it has no persona data for yet.
            return string.IsNullOrEmpty(name) || name == "[unknown]" ? "" : name;
        }

        public static SteamFriendInfo[] FriendsInGame()
        {
            var list = new List<SteamFriendInfo>();
            foreach (Friend friend in SteamFriends.GetFriends())
            {
                if (!friend.IsPlayingThisGame) continue;
                string presence = friend.GetRichPresence(PresenceKey) ?? "";
                string connect = friend.GetRichPresence(ConnectKey) ?? "";
                bool compatible = SteamJoinLink.IsCompatiblePresence(presence, connect,
                    Protocol.ClassicP2PVersion, Protocol.Version, out bool hosting, out bool dedicated,
                    out JoinLinkTarget server);

                bool isUdpServer = dedicated && server.Kind == JoinLinkTargetKind.DedicatedServer;
                list.Add(new SteamFriendInfo
                {
                    Id = friend.Id,
                    Name = friend.Name ?? "",
                    Hosting = hosting,
                    SameVersion = compatible && isUdpServer,
                    IsDedicated = isUdpServer,
                    DedicatedHost = isUdpServer ? (server.Host ?? "") : "",
                    DedicatedPort = isUdpServer ? server.Port : 0,
                });
            }
            list.Sort((a, b) => a.Hosting != b.Hosting
                ? (a.Hosting ? -1 : 1)
                : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            return list.ToArray();
        }

        public static void PublishDedicated(string host, int port, bool open)
        {
            string connect = "";
            if (open && port > 0 && port <= 65535)
                SteamJoinLink.TryFormatServer(host, port, out connect, out _);
            _dedicatedPresence.Invalidate();
            SetDedicatedPresence(connect);
        }

        private static bool SetDedicatedPresence(string connect)
        {
            bool presenceSet = SteamFriends.SetRichPresence(PresenceKey, !string.IsNullOrEmpty(connect)
                ? (Protocol.Version.ToString() + "|srv:" + connect)
                : "");
            bool connectSet = SteamFriends.SetRichPresence(ConnectKey, connect);
            return presenceSet && connectSet;
        }

        public static bool IsInviteAvailable() => SteamClient.IsValid && SteamClient.IsLoggedOn;

        public static bool PublishOwnedDedicated(object owner, string connect)
        {
            if (!IsInviteAvailable() || owner == null || string.IsNullOrEmpty(connect))
                return false;
            // Keep the owner even on partial publication: both keys must be cleaned on leave.
            _dedicatedPresence.Claim(owner);
            return SetDedicatedPresence(connect);
        }

        public static void ReleaseOwnedDedicated(object owner)
        {
            if (_dedicatedPresence.Release(owner)) TryClearDedicatedPresence();
        }

        private static void TryClearDedicatedPresence()
        {
            _dedicatedClearSince.Restart();
            if (SteamClient.IsValid && SetDedicatedPresence(""))
                _dedicatedPresence.Invalidate();
        }

        public static SteamInviteFriend[] GetInviteFriends()
        {
            if (!IsInviteAvailable()) return null;
            var friends = new List<SteamInviteFriend>();
            foreach (Friend friend in SteamFriends.GetFriends())
            {
                // A recipient need not be playing Sailwind, unlike the joinable-friend list.
                if (friend.IsFriend && friend.Id != SteamClient.SteamId)
                    friends.Add(new SteamInviteFriend(friend.Id, friend.Name ?? ""));
            }
            friends.Sort((a, b) =>
            {
                int name = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                return name != 0 ? name : a.Id.CompareTo(b.Id);
            });
            return friends.ToArray();
        }

        public static bool IsCurrentFriend(ulong steamId) => SteamClient.IsValid && new Friend(steamId).IsFriend;

        // Both WorldServer variants use the same native friend check and a single explicit invite.
        // The UDP path cannot supply a raw Relay link; that link comes only from the exact offer.
        public static bool SendDedicatedInvite(string connect, ulong friendId, EmbeddedRelayInviteOffers.Offer relay = null)
        {
            if (!IsInviteAvailable() || friendId == 0UL) return false;
            ulong account = SteamClient.SteamId;
            if (account == 0UL || friendId == account) return false;
            if (relay == null)
            {
                if (!SteamJoinLink.TryParseTarget(connect, out var parsed) || parsed.Kind != JoinLinkTargetKind.DedicatedServer)
                    return false;
            }
            else if (!SteamLink.TryTakeRelayInviteOffer(relay, account, out connect)) return false;

            var friend = new Friend(friendId);
            // Revalidate friendship and account at click time, not against a cached picker row.
            return friend.IsFriend && (relay == null || (IsInviteAvailable() && account == (ulong)SteamClient.SteamId)) &&
                friend.InviteToGame(connect);
        }

        public static JoinLinkTarget TakeDedicatedJoinRequest()
        {
            JoinLinkTarget target = _dedicatedJoinRequest;
            _dedicatedJoinRequest = default(JoinLinkTarget);
            return target;
        }

        /// <summary>The player pressed "Join Game" on a friend, or accepted that friend's invite.</summary>
        private static void OnJoinRequested(Friend friend, string connect)
        {
            if (SteamJoinLink.TryParseTarget(connect, out JoinLinkTarget parsed))
            {
                if (parsed.Kind == JoinLinkTargetKind.DedicatedServer)
                {
                    Plugin.Logger.LogInfo("[Steam] Dedicated server join requested through Steam: " + friend.Name +
                                          " -> " + parsed.Host + ":" + parsed.Port);
                    SteamLink.SupersedeRelayInvite();
                    _dedicatedJoinRequest = parsed;
                    return;
                }
                if (parsed.Kind == JoinLinkTargetKind.EmbeddedRelay)
                {
                    // The inbox checks the native origin and exact receiving scope. The private
                    // display-only receiver may capture a target, but cannot supersede a real UDP join.
                    SteamLink.CaptureRelayInvite(friend.Id, parsed, ref _dedicatedJoinRequest);
                    return;
                }
            }
            Plugin.Logger.LogInfo("[Steam] Join requested through Steam: " + friend.Name + " (" + (ulong)friend.Id +
                                  "), not a co-op session");
        }

        public static bool OpenFriendsOverlay()
        {
            SteamFriends.OpenOverlay("friends");
            return true;
        }

        public static void Shutdown()
        {
            _dedicatedJoinRequest = default;
            if (_dedicatedPresence.HasOwner)
            {
                try { TryClearDedicatedPresence(); } catch { }
                _dedicatedPresence.Invalidate();
            }
            if (_hooked)
            {
                SteamFriends.OnGameRichPresenceJoinRequested -= OnJoinRequested;
                _hooked = false;
            }
            _clientInit.Release(SteamClient.Shutdown);
        }

    }
}
