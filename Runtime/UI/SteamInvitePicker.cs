using System;
using System.Globalization;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    // One fixed list per explicit open/refresh. Neither a repaint nor a page change can
    // reorder the friends under the pointer. The session revalidates the token at send.
    internal sealed class SteamInvitePicker
    {
        private const int PageSize = 3; // five scroll rows, including previous and next
        private readonly DedicatedSteamInviteSnapshot _snapshot;
        private readonly SteamInviteFriend[] _friends;
        private readonly int _selected;
        internal readonly string Message;
        internal readonly int Page;
        internal int Pages => (_friends.Length + PageSize - 1) / PageSize;
        internal int First => Page * PageSize;
        internal int End => Math.Min(_friends.Length, First + PageSize);
        internal bool Confirming => _selected >= 0;
        internal string Primary => Confirming ? "Send invite" : "Refresh friends";
        internal string Title => Pages > 1 && !Confirming
            ? "Invite via Steam (" + (Page + 1) + "/" + Pages + ")"
            : "Invite via Steam";

        private SteamInvitePicker(DedicatedSteamInviteSnapshot snapshot, SteamInviteFriend[] friends,
            int page = 0, int selected = -1, string message = null)
        {
            _snapshot = snapshot;
            _friends = friends;
            Page = page;
            _selected = selected;
            Message = message ?? (Confirming
                ? "Send a server invite to\n" + Name(_friends[selected]) + "\nSteam ID: " + Id(_friends[selected]) + "?"
                : friends.Length == 0 ? "No Steam friends found." : "Choose a friend to invite to this server.");
        }

        internal static SteamInvitePicker Open(DedicatedClientSession session)
        {
            string reason = "Not connected to a server.";
            session?.RetrySteamInviteSetup();
            if (session != null && session.TryGetSteamInviteSnapshot(out var token, out reason) &&
                session.TryGetSteamInviteFriends(token, out var friends, out reason))
                return new SteamInvitePicker(token, friends);
            return new SteamInvitePicker(default, Array.Empty<SteamInviteFriend>(), message: reason);
        }

        // A reconnect may complete between menu updates, even to the same address.
        internal SteamInvitePicker Sync(DedicatedClientSession current)
        {
            if (_snapshot == null) return this;
            if (current == null) return null;
            if (!current.TryGetSteamInviteSnapshot(out var token, out var reason))
                return new SteamInvitePicker(null, Array.Empty<SteamInviteFriend>(), message: reason);
            return ReferenceEquals(token, _snapshot) ? this : null;
        }

        internal SteamInvitePicker Move(int delta) =>
            Page + delta >= 0 && Page + delta < Pages ? new SteamInvitePicker(_snapshot, _friends, Page + delta) : this;

        internal SteamInvitePicker Select(int index) =>
            !Confirming && index >= First && index < End ? new SteamInvitePicker(_snapshot, _friends, Page, index) : this;

        internal SteamInvitePicker Back() => Confirming ? new SteamInvitePicker(_snapshot, _friends, Page) : null;

        internal SteamInvitePicker Activate(DedicatedClientSession current) =>
            Confirming ? Send(current) : Open(current);

        private SteamInvitePicker Send(DedicatedClientSession current)
        {
            var friend = _friends[_selected];
            string result = "Not connected to a server.";
            if (current != null && current.TrySendSteamInvite(_snapshot, friend.Id, out result))
                result = "Steam accepted the invite for " + Name(friend) + ".";
            return new SteamInvitePicker(_snapshot, _friends, Page, message: result);
        }

        internal string Label(int index) => FormatFriendRow(_friends[index]);

        internal static string FormatFriendRow(SteamInviteFriend friend)
        {
            string id = Id(friend);
            return Name(friend) + "  #" + id.Substring(Math.Max(0, id.Length - 6));
        }

        private static string Id(SteamInviteFriend friend) => friend.Id.ToString(CultureInfo.InvariantCulture);

        internal static string Name(SteamInviteFriend friend)
        {
            // Untrusted persona text goes into both TextMesh and IMGUI. Keep it one
            // line, without markup or direction overrides that could hide the ID.
            var name = new StringBuilder(26);
            string raw = friend.Name ?? "";
            for (int i = 0; i < raw.Length && name.Length < 26; i++)
            {
                char c = raw[i];
                if (char.IsSurrogatePair(raw, i))
                {
                    if (name.Length == 25) break;
                    name.Append(c).Append(raw[++i]);
                }
                else if (!char.IsSurrogate(c) && !char.IsControl(c) && c != '<' && c != '>' &&
                         char.GetUnicodeCategory(c) != UnicodeCategory.Format)
                    name.Append(char.IsWhiteSpace(c) ? ' ' : c);
            }
            string text = name.ToString().Trim();
            return text.Length != 0 ? text : "Steam friend";
        }
    }
}
