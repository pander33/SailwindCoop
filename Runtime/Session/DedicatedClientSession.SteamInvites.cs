using System;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private readonly DedicatedSteamInviteState _steamInvite = new DedicatedSteamInviteState();
        private static readonly Func<bool> EnsureInviteSteam = () => SteamLink.EnsureReady() && SteamLink.IsInviteAvailable;
        private const float SteamAvailabilityCheckSeconds = 2f;
        private float _nextSteamAvailabilityAt;
        private bool _steamInviteAvailable;
        private static readonly Func<DedicatedSteamInviteSnapshot, bool> PublishInviteSteam = PublishSteamInvitePresence;

        private bool SteamInviteSessionActive =>
            !_stopping && !_disposed && !SkipDiskStageForLocalHost && !IsLocalEmbeddedOwner && !OverSteam &&
            ReferenceEquals(CoopBehaviour.Instance?.Dedicated, this) && IsConnected && State == DedicatedClientState.Playing && SessionId != 0UL && AssignedNetId != 0u &&
            WorldEpoch != 0UL && AllowSteamFriendJoin;

        private void ArmSteamInvite()
        {
            ReleaseSteamInvite();
            _steamInvite.Arm(AllowSteamFriendJoin && !OverSteam && !SkipDiskStageForLocalHost && !IsLocalEmbeddedOwner,
                ServerPublicEndpoint, Port, Protocol.Version);
        }

        private void TickSteamInvite()
        {
            if (!SteamInviteSessionActive || _steamInvite.Current == null) return;
            float now = Time.unscaledTime;
            if (now >= _nextSteamAvailabilityAt)
            {
                _nextSteamAvailabilityAt = now + SteamAvailabilityCheckSeconds;
                _steamInviteAvailable = SteamLink.IsInviteAvailable;
            }
            _steamInviteAvailable = _steamInvite.Tick(now, _steamInviteAvailable, EnsureInviteSteam, PublishInviteSteam);
        }

        private static bool PublishSteamInvitePresence(DedicatedSteamInviteSnapshot snapshot) =>
            SteamLink.TryPublishOwnedDedicatedPresence(snapshot, snapshot.Connect);

        internal void RetrySteamInviteSetup()
        {
            if (!SteamInviteSessionActive || !_steamInvite.RetryInit(Time.unscaledTime)) return;
            _nextSteamAvailabilityAt = 0f;
            TickSteamInvite();
        }

        private void ReleaseSteamInvite()
        {
            _nextSteamAvailabilityAt = 0f;
            _steamInviteAvailable = false;
            _steamInvite.Release(SteamLink.ClearOwnedDedicatedPresence);
        }

        internal bool TryGetSteamInviteSnapshot(out DedicatedSteamInviteSnapshot snapshot, out string reason)
        {
            snapshot = null;
            if (!SteamInviteSessionActive)
            {
                reason = State == DedicatedClientState.Playing && !AllowSteamFriendJoin
                    ? "This server has disabled Steam friend joining."
                    : State == DedicatedClientState.Playing && OverSteam
                        ? "Steam invites require a direct server connection."
                        : "Join a dedicated server before inviting friends.";
                return false;
            }
            if (_steamInvite.Current == null)
            {
                reason = "This server has no public address for Steam invites.";
                return false;
            }
            if (!SteamLink.Ready || !_steamInviteAvailable)
            {
                reason = "Steam is unavailable. Start Steam, then try again.";
                return false;
            }
            snapshot = _steamInvite.Current;
            reason = "";
            return true;
        }

        private bool ValidateSteamInvite(DedicatedSteamInviteSnapshot snapshot, out string reason)
        {
            if (!SteamInviteSessionActive || !_steamInvite.IsCurrent(snapshot))
            {
                reason = "Your server session changed. Open the Steam friends list again.";
                return false;
            }
            if (!SteamLink.IsInviteAvailable)
            {
                reason = "Steam is unavailable. Open the Steam friends list again when it is ready.";
                return false;
            }
            reason = "";
            return true;
        }

        internal bool TryGetSteamInviteFriends(DedicatedSteamInviteSnapshot snapshot, out SteamInviteFriend[] friends, out string reason)
        {
            friends = Array.Empty<SteamInviteFriend>();
            if (!ValidateSteamInvite(snapshot, out reason)) return false;
            SteamInviteFriend[] result = SteamLink.GetInviteFriends();
            if (result == null)
            {
                reason = "Could not read the Steam friends list.";
                return false;
            }
            friends = result;
            return true;
        }

        internal bool TrySendSteamInvite(DedicatedSteamInviteSnapshot snapshot, ulong friendId, out string reason)
        {
            if (!ValidateSteamInvite(snapshot, out reason)) return false;
            if (!SteamLink.TrySendDedicatedInvite(snapshot.Connect, friendId))
            {
                reason = "Steam did not accept the invite request. Check that the player is still a Steam friend.";
                return false;
            }
            reason = "";
            return true;
        }
    }
}
