namespace SailwindCoop.Net
{
    // One warm Steam invitation for an explicitly waiting UI/session. Neither accepting an invite
    // in the overlay nor storing its destination starts a connection or grants WorldServer access.
    // Main-thread only, like SteamLink. The receiver closes its window on cancel/menu departure.
    internal sealed class EmbeddedRelayInvitations
    {
        internal sealed class Window
        {
            internal readonly ulong Recipient;
            internal Window(ulong recipient) { Recipient = recipient; }
        }

        private Window _window;
        private EmbeddedSteamRelayTarget _pending;
        internal bool IsWaiting => _window != null;

        internal Window Open(ulong recipient)
        {
            Reset();
            if (recipient == 0) return null;
            return _window = new Window(recipient);
        }

        internal void Close(Window window)
        {
            if (window != null && ReferenceEquals(window, _window)) Reset();
        }

        internal bool ObserveAccount(ulong recipient)
        {
            if (_window == null) return false;
            if (recipient == _window.Recipient) return true;
            Reset();
            return false;
        }

        internal bool Capture(ulong recipient, ulong invitingAccount, JoinLinkTarget parsed)
        {
            if (!ObserveAccount(recipient) || parsed.Kind != JoinLinkTargetKind.EmbeddedRelay ||
                invitingAccount == recipient || invitingAccount != parsed.HostSteamId ||
                !EmbeddedSteamRelayTarget.TryCreate(invitingAccount, parsed.Port, out var target))
                return false;
            _pending = target; // Most recent accepted destination wins; never retain the raw connect string.
            return true;
        }

        internal bool TryTake(Window window, ulong recipient, out EmbeddedSteamRelayTarget target)
        {
            target = default;
            if (window == null || !ReferenceEquals(window, _window) || !ObserveAccount(recipient) || !_pending.IsValid)
                return false;
            target = _pending;
            Reset(); // One handoff. Continuing/reconnecting belongs to EmbeddedRelayClient, not this inbox.
            return true;
        }

        // The user subsequently picked a normal Dedicated UDP invite. It has its own existing consumer.
        internal void DiscardPending() => _pending = default;
        internal void Reset() { _window = null; _pending = default; }
    }
}
