using System;
using System.Net;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        // Dormant client-side Steam Relay carrier. Ordinary UDP Connect never allocates or touches this.
        // Kept strictly free of Steamworks.* signatures so LAN/UDP runs even if Facepunch DLL is absent.
        private EmbeddedRelayClient _embeddedRelayClient;
        private EmbeddedRelayClient.Attempt _embeddedRelayAttempt;
        private EmbeddedRelayClient.Attempt _embeddedRelayLostAttempt;
        private EmbeddedRelayClient.Binding _embeddedRelayBinding;
        private EmbeddedSteamRelayTarget _embeddedRelayTarget;
        private EmbeddedRelayClientEnd? _pendingRelayLossEnd;
        private string _embeddedRelayName = "";
        private string _embeddedRelayAvatar = "";
        private int _embeddedRelaySlot = CoopSettingsLogic.DedicatedCoopSaveSlot;
        private string _embeddedRelayPasscode = "";

        internal bool HasEmbeddedRelayAttempt => _embeddedRelayAttempt != null;
        internal bool HasBoundEmbeddedRelay => _embeddedRelayClient != null && _embeddedRelayBinding != null &&
            _embeddedRelayTarget.IsValid && _embeddedRelayClient.IsActiveBinding(_embeddedRelayBinding);
        internal EmbeddedSteamRelayTarget ActiveEmbeddedRelayTarget => _embeddedRelayTarget;

        // Begin a bounded Embedded Steam Relay connection. Opens only an ephemeral local loopback
        // UDP client socket and stages the attempt; actual LiteNetLib dial happens only after
        // TryCompleteEmbeddedRelayBind receives a verified native/test connection.
        internal bool TryBeginEmbeddedRelaySession(
            EmbeddedSteamRelayTarget target,
            string playerName,
            string avatar,
            int coopSlot,
            string passcode,
            Action<EmbeddedRelayClient.Attempt, EmbeddedRelayClientEnd> onRelease,
            out EmbeddedRelayClient.Attempt attempt,
            Func<EmbeddedRelayClient> relayClientFactory = null)
        {
            attempt = null;
            if (_disposed || _stopping || !target.IsValid || onRelease == null || IsolatedUnityQa.FixtureBuild)
                return false;

            Stop("embedded-relay-begin", failed: false, preserveHouseScene: !IsActive);
            ClearEmbeddedRelayHistory();
            if (_disposed || _stopping) return false;
            _joinAttempt.Begin();
            LastRejectReason = RejectReason.None;
            LastDisconnectReason = "";

            if (!PrepareEmbeddedRelayLocalSocket(playerName, avatar, coopSlot, passcode, isReconnect: false, out var localEndpoint, out var localStillBound))
                return false;

            EmbeddedRelayClient relay;
            try { relay = relayClientFactory != null ? relayClientFactory() : EmbeddedRelayClient.ForBoundLocalClient(); }
            catch (Exception e)
            {
                return ConnectFailed("embedded-relay-factory-error", "Could not initialize Steam Relay client: " + e.Message);
            }
            if (relay == null)
                return ConnectFailed("embedded-relay-factory-null", "Steam Relay client carrier is unavailable.");

            void HandleRelease(EmbeddedRelayClient.Attempt retired, EmbeddedRelayClientEnd reason)
            {
                if (ReferenceEquals(_embeddedRelayAttempt, retired))
                {
                    _embeddedRelayAttempt = null;
                    _embeddedRelayBinding = null;
                    if (reason == EmbeddedRelayClientEnd.ConnectionLost ||
                        reason == EmbeddedRelayClientEnd.LocalEndpointLost)
                    {
                        _embeddedRelayLostAttempt = retired;
                        _pendingRelayLossEnd = reason;
                    }
                    else
                    {
                        _embeddedRelayLostAttempt = null;
                        if (reason == EmbeddedRelayClientEnd.LinkFailed)
                            _pendingRelayLossEnd = reason;
                    }
                }
                onRelease(retired, reason);
            }

            EmbeddedRelayClient.Attempt staged;
            try
            {
                if (!relay.TryBegin(target, localEndpoint, previous: null, localStillBound, HandleRelease, out staged))
                    return ConnectFailed("embedded-relay-stage-failed", "Could not stage Steam Relay session.");
            }
            catch (Exception e)
            {
                return ConnectFailed("embedded-relay-stage-error", "Could not stage Steam Relay session: " + e.Message);
            }

            _embeddedRelayClient = relay;
            _embeddedRelayAttempt = staged;
            _embeddedRelayTarget = target;
            _embeddedRelayName = _playerName;
            _embeddedRelayAvatar = _avatar;
            _embeddedRelaySlot = _coopSlot;
            _embeddedRelayPasscode = _passcode;
            attempt = staged;
            return true;
        }

        internal bool TryCompleteEmbeddedRelayBind(
            EmbeddedRelayClient.Attempt attempt,
            object nativeLifetime,
            uint handle,
            ulong remoteAccount,
            Func<bool> stillConnected,
            Func<byte[], int, EmbeddedRelaySendResult> send,
            out EmbeddedRelayClient.Binding binding)
        {
            binding = null;
            if (_disposed || _stopping || _embeddedRelayClient == null || attempt == null ||
                !ReferenceEquals(_embeddedRelayAttempt, attempt) || _net?.IsRunning != true || _serverPeer != null)
                return false;

            EmbeddedRelayClient.Binding bound;
            IPEndPoint relayEndpoint;
            try
            {
                if (!_embeddedRelayClient.TryBind(attempt, nativeLifetime, handle, remoteAccount, stillConnected, send, out bound) ||
                    !_embeddedRelayClient.TryGetLoopbackEndpoint(bound, out relayEndpoint) ||
                    relayEndpoint == null || !IPAddress.Loopback.Equals(relayEndpoint.Address) || relayEndpoint.Port <= 0)
                {
                    return ConnectFailed("embedded-relay-bind-failed", "Could not bind Steam Relay loopback tunnel.");
                }
            }
            catch (Exception e)
            {
                return ConnectFailed("embedded-relay-bind-error", "Could not bind Steam Relay loopback tunnel: " + e.Message);
            }

            return DialBoundEmbeddedRelay(bound, relayEndpoint, out binding);
        }

        // Adapter seam for FacepunchRelayClientDatagrams (keeps Steamworks types off DedicatedClientSession).
        internal bool TryCompleteEmbeddedRelayBindVia(
            EmbeddedRelayClient.Attempt attempt,
            Func<EmbeddedRelayClient, EmbeddedRelayClient.Attempt, EmbeddedRelayClient.Binding> bindAdapter,
            out EmbeddedRelayClient.Binding binding)
        {
            binding = null;
            if (_disposed || _stopping || _embeddedRelayClient == null || attempt == null || bindAdapter == null ||
                !ReferenceEquals(_embeddedRelayAttempt, attempt) || _net?.IsRunning != true || _serverPeer != null)
                return false;

            EmbeddedRelayClient.Binding bound;
            IPEndPoint relayEndpoint;
            try
            {
                bound = bindAdapter(_embeddedRelayClient, attempt);
                if (bound == null ||
                    !_embeddedRelayClient.TryGetLoopbackEndpoint(bound, out relayEndpoint) ||
                    relayEndpoint == null || !IPAddress.Loopback.Equals(relayEndpoint.Address) || relayEndpoint.Port <= 0)
                {
                    return ConnectFailed("embedded-relay-bind-failed", "Could not bind Steam Relay loopback tunnel.");
                }
            }
            catch (Exception e)
            {
                return ConnectFailed("embedded-relay-bind-error", "Could not bind Steam Relay loopback tunnel: " + e.Message);
            }

            return DialBoundEmbeddedRelay(bound, relayEndpoint, out binding);
        }

        private bool DialBoundEmbeddedRelay(EmbeddedRelayClient.Binding bound, IPEndPoint relayEndpoint,
            out EmbeddedRelayClient.Binding binding)
        {
            binding = null;
            _embeddedRelayBinding = bound;
            Host = "127.0.0.1";
            Port = relayEndpoint.Port;
            try
            {
                _serverPeer = _net.Connect(relayEndpoint, LiteNetLibWorldTransport.ConnectionKey);
            }
            catch (Exception e)
            {
                return ConnectFailed("embedded-relay-dial-exception", "Could not dial Embedded relay loopback: " + e.Message);
            }
            if (_serverPeer == null)
                return ConnectFailed("embedded-relay-dial-null", "Could not dial Embedded relay loopback.");

            binding = bound;
            return true;
        }

        // Reconnect only to the exact lost target on a fresh local socket & tunnel generation.
        // Never reuses the old ephemeral loopback port and never carries passcode to another target.
        internal bool TryReconnectEmbeddedRelaySession(
            Action<EmbeddedRelayClient.Attempt, EmbeddedRelayClientEnd> onRelease,
            out EmbeddedRelayClient.Attempt nextAttempt)
        {
            nextAttempt = null;
            var relay = _embeddedRelayClient;
            var lost = _embeddedRelayLostAttempt;
            if (_disposed || _stopping || relay == null || lost == null || _embeddedRelayAttempt != null ||
                onRelease == null || IsolatedUnityQa.FixtureBuild)
                return false;

            var target = lost.Target;
            string name = _embeddedRelayName;
            string avatar = _embeddedRelayAvatar;
            int slot = _embeddedRelaySlot;
            string passcode = _embeddedRelayPasscode;

            if (!StopEmbeddedRelayPreservingLoss())
                return false;

            _joinAttempt.Begin();
            LastRejectReason = RejectReason.None;
            LastDisconnectReason = "";

            if (!PrepareEmbeddedRelayLocalSocket(name, avatar, slot, passcode, isReconnect: true, out var localEndpoint, out var localStillBound))
            {
                ClearEmbeddedRelayHistory();
                return false;
            }

            void HandleRelease(EmbeddedRelayClient.Attempt retired, EmbeddedRelayClientEnd reason)
            {
                if (ReferenceEquals(_embeddedRelayAttempt, retired))
                {
                    _embeddedRelayAttempt = null;
                    _embeddedRelayBinding = null;
                    if (reason == EmbeddedRelayClientEnd.ConnectionLost ||
                        reason == EmbeddedRelayClientEnd.LocalEndpointLost)
                    {
                        _embeddedRelayLostAttempt = retired;
                        _pendingRelayLossEnd = reason;
                    }
                    else
                    {
                        _embeddedRelayLostAttempt = null;
                        if (reason == EmbeddedRelayClientEnd.LinkFailed)
                            _pendingRelayLossEnd = reason;
                    }
                }
                onRelease(retired, reason);
            }

            EmbeddedRelayClient.Attempt staged;
            try
            {
                if (!relay.TryReconnect(lost, localEndpoint, localStillBound, HandleRelease, out staged))
                    return ConnectFailed("embedded-relay-reconnect-failed", "Could not reconnect Steam Relay session.");
            }
            catch (Exception e)
            {
                return ConnectFailed("embedded-relay-reconnect-error", "Could not reconnect Steam Relay session: " + e.Message);
            }

            _embeddedRelayLostAttempt = null;
            _embeddedRelayAttempt = staged;
            _embeddedRelayTarget = target;
            nextAttempt = staged;
            return true;
        }

        internal bool ReceiveEmbeddedRelayDatagram(EmbeddedRelayClient.Binding binding, object nativeLifetime,
            uint handle, IntPtr borrowed, int length)
        {
            var relay = _embeddedRelayClient;
            if (relay == null || !ReferenceEquals(_embeddedRelayBinding, binding)) return false;
            long ticket = JoinTicket;
            bool ok = relay.FromSteam(binding, nativeLifetime, handle, borrowed, length);
            if (ticket == JoinTicket && ReferenceEquals(_embeddedRelayClient, relay))
                FlushPendingRelayLoss();
            return ok;
        }

        internal bool NotifyEmbeddedRelayClosed(EmbeddedRelayClient.Binding binding, object nativeLifetime)
        {
            var relay = _embeddedRelayClient;
            if (relay == null || !ReferenceEquals(_embeddedRelayBinding, binding)) return false;
            long ticket = JoinTicket;
            bool closed = relay.OnClosed(binding, nativeLifetime);
            if (closed && ticket == JoinTicket && ReferenceEquals(_embeddedRelayClient, relay))
            {
                if (ReferenceEquals(_embeddedRelayBinding, binding)) _embeddedRelayBinding = null;
                if (ReferenceEquals(_embeddedRelayAttempt, binding.Attempt))
                {
                    _embeddedRelayAttempt = null;
                    _embeddedRelayLostAttempt = binding.Attempt;
                }
                _pendingRelayLossEnd ??= EmbeddedRelayClientEnd.ConnectionLost;
                FlushPendingRelayLoss();
            }
            return closed;
        }

        internal bool NotifyEmbeddedRelayDialLost(EmbeddedRelayClient.Attempt attempt)
        {
            var relay = _embeddedRelayClient;
            if (relay == null || !ReferenceEquals(_embeddedRelayAttempt, attempt)) return false;
            long ticket = JoinTicket;
            bool lost = relay.OnDialLost(attempt);
            if (lost && ticket == JoinTicket && ReferenceEquals(_embeddedRelayClient, relay))
            {
                if (ReferenceEquals(_embeddedRelayAttempt, attempt))
                {
                    _embeddedRelayAttempt = null;
                    _embeddedRelayBinding = null;
                    _embeddedRelayLostAttempt = attempt;
                }
                _pendingRelayLossEnd ??= EmbeddedRelayClientEnd.ConnectionLost;
                FlushPendingRelayLoss();
            }
            return lost;
        }

        private void PumpEmbeddedRelay()
        {
#if EMBEDDED_HOST
            PollPrivateSteamDial();
#endif
            var relay = _embeddedRelayClient;
            var binding = _embeddedRelayBinding;
            if (relay != null && binding != null)
            {
                long ticket = JoinTicket;
                relay.Pump(binding);
                if (ticket != JoinTicket || !ReferenceEquals(_embeddedRelayClient, relay)) return;
                if (!relay.IsActiveBinding(binding) && ReferenceEquals(_embeddedRelayBinding, binding))
                    _embeddedRelayBinding = null;
            }
            FlushPendingRelayLoss();
        }

        private void FlushPendingRelayLoss()
        {
            if (!_pendingRelayLossEnd.HasValue || _stopping || _disposed) return;
            var reason = _pendingRelayLossEnd.Value;
            _pendingRelayLossEnd = null;
            bool preserveLoss = reason == EmbeddedRelayClientEnd.ConnectionLost ||
                reason == EmbeddedRelayClientEnd.LocalEndpointLost;
            if (IsActive || _joinAttempt.Pending)
            {
                EndLink("embedded-relay-lost", "Steam Relay connection lost.",
                    DedicatedJoinOutcome.Failed, preserveHouseScene: _joinCommitted || InPlaceReconnectMode,
                    preserveRelayLoss: preserveLoss);
            }
            else if (!preserveLoss)
            {
                ClearEmbeddedRelayHistory();
            }
        }

        private void StopEmbeddedRelayOnSessionTeardown(bool preserveRelayLoss)
        {
            _pendingRelayLossEnd = null;
            var relay = _embeddedRelayClient;
            var active = _embeddedRelayAttempt;
            var binding = _embeddedRelayBinding;
            _embeddedRelayAttempt = null;
            _embeddedRelayBinding = null;
            if (relay != null && active != null)
            {
#if EMBEDDED_HOST
                _privateRelayDial?.BeginDeparture();
#endif
                relay.FlushDeparture(binding);
                relay.Stop(active);
            }
            if (preserveRelayLoss && _embeddedRelayLostAttempt != null && LastRejectReason == RejectReason.None &&
                string.IsNullOrEmpty(LastDisconnectReason))
                return;
            ClearEmbeddedRelayHistory();
        }

        private bool StopEmbeddedRelayPreservingLoss()
        {
            var savedRelay = _embeddedRelayClient;
            var savedLost = _embeddedRelayLostAttempt;
            var savedTarget = _embeddedRelayTarget;
            string savedName = _embeddedRelayName;
            string savedAvatar = _embeddedRelayAvatar;
            int savedSlot = _embeddedRelaySlot;
            string savedPass = _embeddedRelayPasscode;

            _embeddedRelayClient = null;
            _embeddedRelayAttempt = null;
            _embeddedRelayLostAttempt = null;
            _embeddedRelayBinding = null;
            _pendingRelayLossEnd = null;

            bool stoppedCleanly = false;
            try
            {
                Stop("embedded-relay-reconnect", failed: false, preserveHouseScene: !IsActive);
                stoppedCleanly = !_disposed && !_stopping && !IsActive && _embeddedRelayClient == null;
            }
            finally
            {
                if (!stoppedCleanly && savedRelay != null && savedLost != null)
                    savedRelay.Stop(savedLost);
            }

            if (!stoppedCleanly) return false;
            _embeddedRelayClient = savedRelay;
            _embeddedRelayLostAttempt = savedLost;
            _embeddedRelayTarget = savedTarget;
            _embeddedRelayName = savedName;
            _embeddedRelayAvatar = savedAvatar;
            _embeddedRelaySlot = savedSlot;
            _embeddedRelayPasscode = savedPass;
            return true;
        }

        private void ClearEmbeddedRelayHistory()
        {
            var relay = _embeddedRelayClient;
            var active = _embeddedRelayAttempt;
            var lost = _embeddedRelayLostAttempt;
            _pendingRelayLossEnd = null;
            _embeddedRelayLostAttempt = null;
            _embeddedRelayAttempt = null;
            _embeddedRelayBinding = null;
            _embeddedRelayTarget = default;
            _embeddedRelayPasscode = "";
            _embeddedRelayClient = null;
            if (relay != null)
            {
                if (active != null) relay.Stop(active);
                if (lost != null && !ReferenceEquals(lost, active)) relay.Stop(lost);
            }
        }

        private bool PrepareEmbeddedRelayLocalSocket(string playerName, string avatar, int coopSlot, string passcode,
            bool isReconnect, out IPEndPoint localEndpoint, out Func<bool> localStillBound)
        {
            localEndpoint = null;
            localStillBound = null;
            try
            {
                EnsureIdentityLoaded();
            }
            catch (Exception e)
            {
                return ConnectFailed("client-identity-error", "Could not load client identity: " + e.Message);
            }

            Host = "127.0.0.1";
            Port = 0;
            ReleaseSteamInvite();
            string trimmedName = string.IsNullOrWhiteSpace(playerName) ? "Player" : playerName.Trim();
            _playerName = trimmedName.Length > 128 ? trimmedName.Substring(0, 128) : trimmedName;
            string rawAvatar = avatar ?? "";
            _avatar = rawAvatar.Length > BubbleWire.MaxAvatarChars ? "npc:auto" : rawAvatar;
            _coopSlot = CoopSettingsLogic.DedicatedCoopSaveSlot;
            _passcode = passcode ?? "";
            if (!SailwindCoop.Sync.BetterFishingCompat.TryPrepareCoop(out string betterFishingError))
                return ConnectFailed("better-fishing-not-ready", betterFishingError);
            if (!SailwindCoop.Sync.RadRefinementsCompat.TryPrepareCoop(out string radError))
                return ConnectFailed("rad-refinements-not-ready", radError);
            _cachedCapabilities = CollectCapabilitiesWithRuntimeFlags();
            ResetPerConnectSessionFields();

            _secure = new SecureClientLogin();
            _net = new NetManager(this, _secure.Layer)
            {
                ChannelsCount = PeerExt.ChannelCount,
                UpdateTime = 15,
                DisconnectTimeout = 45000,
                AutoRecycle = false,
                UnconnectedMessagesEnabled = false,
                EnableStatistics = true,
                IPv6Enabled = false,
            };

            try
            {
                if (!_net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0) || _net.LocalPort <= 0)
                    return ConnectFailed("socket-start-failed", "Could not start local loopback UDP socket for Steam Relay.");
            }
            catch (Exception e)
            {
                return ConnectFailed("socket-start-failed", "Could not start local loopback UDP socket for Steam Relay: " + e.Message);
            }

            var manager = _net;
            int localPort = manager.LocalPort;
            State = DedicatedClientState.Connecting;
            Telemetry.BeginJoinAttempt(JoinTicket, IsLocalEmbeddedOwner, isReconnect || InPlaceReconnectMode);
            localEndpoint = new IPEndPoint(IPAddress.Loopback, localPort);
            localStillBound = () => !_disposed && !_stopping && ReferenceEquals(_net, manager) &&
                manager.IsRunning && manager.LocalPort == localPort;
            return true;
        }
    }
}
