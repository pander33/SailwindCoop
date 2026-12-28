using System;
using System.Collections.Generic;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    /// <summary>What the crew pages need from the session, the hand and the voice chat.</summary>
    internal interface ICrewMenuHost
    {
        CrewRosterStateMsg Roster { get; }
        void Send(CrewActionRequestMsg request);
        void Status(string text);
        void CloseMenu();
        uint HeldItem(CrewRosterStateMsg roster, out ItemAccessMode mode);
        bool IsSpeaking(uint netId);
        bool IsMuted(uint netId);
        float Volume(uint netId);
        void SetMuted(uint netId, bool muted);
        void SetVolume(uint netId, float volume);
        string Currency(int region);
        string Hull(int prefabIndex);
    }

    /// <summary>
    /// The player, boat and team pages of the 3D Co-op menu: choose a thing first, then what to do
    /// with it. Pages are worked out from the latest roster; a page whose subject is gone closes, and
    /// a button drawn before that does nothing. Has no Unity types, so it is tested without the game.
    /// </summary>
    internal sealed class CrewMenu
    {
        internal const int MaxBoatName = VesselManifestDto.MaxCustomNameChars, MaxTeamName = 40;
        private const int NameWidth = 18;

        internal sealed class Choice
        {
            internal readonly string Label;
            internal readonly bool Enabled;
            internal readonly Action Run;
            internal Choice(string label, Action run, bool enabled) { Label = label; Run = run; Enabled = enabled; }
        }

        internal sealed class View
        {
            internal string Heading, Text;
            internal readonly List<Choice> Choices = new List<Choice>();
            internal Choice Primary;
            /// <summary>A question keeps its answers next to the main button instead of at the top.</summary>
            internal bool Question;
        }

        private enum Page
        {
            Team, Players, Player, Members, Boats, Boat, BoatReceiver, Requests, Applicant, Invitation, Teams, Create,
            Money, Settings, HeldItem, Confirm, Typing,
        }

        private sealed class Frame
        {
            internal Page Page;
            internal Guid Id;
            internal uint Invite;
            internal int ListPage;
            // Confirm
            internal string Question, Yes, Done;
            internal CrewActionRequestMsg Request;
            internal Func<CrewRosterStateMsg, bool> Still;
            internal int Levels;
            // Typing
            internal int MaxLength;
            internal Action<string> Typed;
        }

        private readonly ICrewMenuHost _host;
        private readonly List<Frame> _frames = new List<Frame>();
        private readonly StableList<Choice> _playerRows = new StableList<Choice>();
        private Guid _crewId;
        private string _newTeamName = "";
        private bool _newTeamShared;

        private readonly Func<CrewRosterStateMsg, bool> _usesHostCrewWallet;
        internal CrewMenu(ICrewMenuHost host, Func<CrewRosterStateMsg, bool> usesHostCrewWallet = null)
        {
            _host = host;
            _usesHostCrewWallet = usesHostCrewWallet;
        }

        internal bool Open => _frames.Count > 0;
        internal bool Editing => Open && Top.Page == Page.Typing;
        internal string Draft { get; set; } = "";
        internal int DraftLimit => Editing ? Top.MaxLength : 0;
        internal int ListPage
        {
            get => Open ? Top.ListPage : 0;
            set { if (Open) Top.ListPage = value; }
        }

        private Frame Top => _frames[_frames.Count - 1];

        internal void OpenTeam() => Start(Page.Team);
        internal void OpenPlayers() => Start(Page.Players);

        private void Start(Page page)
        {
            Close();
            _host.Status("");
            _crewId = _host.Roster?.CrewId ?? Guid.Empty;
            _frames.Add(new Frame { Page = page });
        }

        internal void Close()
        {
            _frames.Clear();
            _playerRows.Clear();
            _newTeamName = "";
            _newTeamShared = false;
            Draft = "";
        }

        /// <summary>One level up. False when the first page was left and the menu is closed.</summary>
        internal bool Back()
        {
            _host.Status("");
            if (_frames.Count > 1)
            {
                _frames.RemoveAt(_frames.Count - 1);
                return true;
            }
            Close();
            return false;
        }

        internal void Submit()
        {
            if (!Editing) return;
            Frame typing = Top;
            string text = (Draft ?? "").Trim();
            if (!Prune(_host.Roster) || !ReferenceEquals(Top, typing)) return;
            _frames.RemoveAt(_frames.Count - 1);
            typing.Typed(text);
        }

        // What a player may do. TeamMenu (F8) uses the same checks.

        /// <summary>Invitations of a sailor without a team, or applications to a leader's team.</summary>
        internal static int NewCount(CrewRosterStateMsg roster)
        {
            if (roster == null || roster.CrewMode != 0) return 0;
            return roster.IsSoloCrew ? Count(roster.PendingInvites) : LeadsTeam(roster) ? Count(roster.Applications) : 0;
        }

        internal static bool LeadsTeam(CrewRosterStateMsg roster) =>
            roster.CrewMode == 0 && !roster.IsSoloCrew && roster.LocalPlayerId != Guid.Empty && roster.LeaderPlayerId == roster.LocalPlayerId;

        internal static bool CanManageMember(CrewRosterStateMsg roster, Guid playerId)
        {
            if (!LeadsTeam(roster) || playerId == Guid.Empty || playerId == roster.LocalPlayerId) return false;
            CrewMemberDto member = Member(roster, playerId);
            return member != null && !member.IsLeader;
        }

        internal static bool CanAcceptInvite(CrewRosterStateMsg roster, uint inviteId) =>
            roster.CrewMode == 0 && roster.IsSoloCrew && Invite(roster, inviteId) != null;

        // F8 already shows the bounded member table. A global crew can have more players online.
        internal static bool ShowInOnlineList(CrewRosterStateMsg roster, OnlinePlayerEntryDto player) =>
            player != null && player.PlayerId != roster.LocalPlayerId &&
            (player.CrewId != roster.CrewId || Member(roster, player.PlayerId) == null);

        private static bool Manages(CrewRosterStateMsg roster) =>
            roster.CrewMode == 1 || roster.LeaderPlayerId == Guid.Empty || roster.LeaderPlayerId == roster.LocalPlayerId;

        private static bool SharesMoney(CrewRosterStateMsg roster) =>
            roster.UseSharedTreasury && (roster.CrewMode == 1 || !roster.IsSoloCrew || Count(roster.Members) > 1);

        private static bool CanInvite(CrewRosterStateMsg roster, OnlinePlayerEntryDto player) =>
            player != null && roster.CrewMode == 0 && (roster.IsSoloCrew || Manages(roster)) && player.IsSolo &&
            player.PlayerId != roster.LocalPlayerId && player.CrewId != roster.CrewId;

        private static bool CanGiveBoat(CrewRosterStateMsg roster, BoatCrewOwnerDto boat) =>
            boat != null && roster.CrewMode == 0 && Manages(roster) && Boats(roster).Count >= 2;

        private static bool CanSell(CrewRosterStateMsg roster, BoatCrewOwnerDto boat) =>
            boat != null && Manages(roster) && Boats(roster).Count >= 2 && boat.SellRefundGold > 0;

        private static bool CanReceiveBoat(CrewRosterStateMsg roster, OnlinePlayerEntryDto player) =>
            player != null && player.CrewId != roster.CrewId && player.CrewId != Guid.Empty;

        // Navigation

        private bool Valid(Frame frame, CrewRosterStateMsg roster)
        {
            switch (frame.Page)
            {
                case Page.Player: return Online(roster, frame.Id) != null || Member(roster, frame.Id) != null;
                case Page.Boat: return Boat(roster, frame.Id) != null;
                case Page.BoatReceiver: return CanGiveBoat(roster, Boat(roster, frame.Id));
                case Page.Applicant: return LeadsTeam(roster) && Applicant(roster, frame.Id) != null;
                case Page.Invitation: return CanAcceptInvite(roster, frame.Invite);
                case Page.Teams:
                case Page.Create: return roster.CrewMode == 0 && roster.IsSoloCrew;
                case Page.Requests: return roster.CrewMode == 0 && (roster.IsSoloCrew || LeadsTeam(roster));
                case Page.Settings: return roster.CrewMode == 0 && !roster.IsSoloCrew;
                case Page.Money: return SharesMoney(roster);
                case Page.HeldItem: return _host.HeldItem(roster, out _) != 0;
                case Page.Confirm: return frame.Still(roster);
                default: return true;
            }
        }

        private bool Prune(CrewRosterStateMsg roster)
        {
            if (!Open) return false;
            if (roster == null) { Close(); return false; }
            int keep = 1;
            if (roster.CrewId == _crewId)
                while (keep < _frames.Count && Valid(_frames[keep], roster)) keep++;
            _crewId = roster.CrewId;
            if (keep < _frames.Count) _frames.RemoveRange(keep, _frames.Count - keep);
            return true;
        }

        private void Go(Page page, Guid id = default, uint invite = 0) =>
            Push(new Frame { Page = page, Id = id, Invite = invite });

        // A message belongs to the page of its action, not to the next one.
        private void Push(Frame frame)
        {
            _host.Status("");
            _frames.Add(frame);
        }

        /// <param name="levels">How many pages to leave after "Yes", the question included.</param>
        private void Ask(string question, string yes, CrewActionRequestMsg request, Func<CrewRosterStateMsg, bool> still,
            string done, int levels = 1) =>
            Push(new Frame { Page = Page.Confirm, Question = question, Yes = yes, Request = request, Still = still, Done = done, Levels = levels });

        private void Type(string current, int maxLength, Action<string> typed, string hint = "")
        {
            Draft = current ?? "";
            Push(new Frame { Page = Page.Typing, MaxLength = maxLength, Typed = typed, Question = hint });
        }

        private void Leave(int levels)
        {
            int count = Math.Min(levels, _frames.Count - 1);
            _frames.RemoveRange(_frames.Count - count, count);
        }

        // The answer comes later, or not at all when the server refuses: say what was asked, not that it is done.
        private void Send(CrewActionRequestMsg request, string status)
        {
            _host.Send(request);
            _host.Status(status);
        }

        // Pages

        /// <summary>The page to draw now, or null when there is no crew state to show.</summary>
        internal View Build()
        {
            CrewRosterStateMsg roster = _host.Roster;
            if (!Prune(roster)) return null;
            Frame frame = Top;
            var view = new View();
            // The action runs only on the page it was drawn for, against the roster of that moment.
            Choice Make(string label, Action<CrewRosterStateMsg> run, bool enabled = true) => new Choice(label, () =>
            {
                CrewRosterStateMsg now = _host.Roster;
                if (Prune(now) && ReferenceEquals(Top, frame)) run(now);
            }, enabled);
            void Add(string label, Action<CrewRosterStateMsg> run, bool enabled = true) => view.Choices.Add(Make(label, run, enabled));

            switch (frame.Page)
            {
                case Page.Team: BuildTeam(view, roster, Add); break;
                case Page.Players: BuildPlayers(view, roster, Make); break;
                case Page.Player: BuildPlayer(view, roster, frame, Add); break;
                case Page.Members:
                    view.Heading = "Members";
                    view.Text = CrewTitle(roster) + "\nChoose a crewmate.";
                    foreach (CrewMemberDto member in roster.Members ?? Array.Empty<CrewMemberDto>())
                    {
                        if (member == null) continue;
                        Guid id = member.PlayerId;
                        Add(MemberRow(roster, member), _ => Go(Page.Player, id), id != roster.LocalPlayerId);
                    }
                    break;
                case Page.Boats:
                    view.Heading = "Boats";
                    List<BoatCrewOwnerDto> boats = Boats(roster);
                    view.Text = boats.Count == 0 ? "No boats yet." : "Choose a boat.";
                    foreach (BoatCrewOwnerDto boat in boats)
                    {
                        Guid id = boat.VesselId;
                        Add(BoatName(boat) + " #" + boat.BoatIndex + Part(boat.LocationHint), _ => Go(Page.Boat, id));
                    }
                    if (roster.CanClaimStarterBoat)
                        Add("Claim a free starter boat", _ => Send(new CrewActionRequestMsg { Action = CrewActionKind.ClaimStarterBoat },
                            "Requesting starter boat..."));
                    break;
                case Page.Boat: BuildBoat(view, roster, Boat(roster, frame.Id), Add); break;
                case Page.BoatReceiver: BuildBoatReceivers(view, roster, Boat(roster, frame.Id), Add); break;
                case Page.Requests: BuildRequests(view, roster, Add); break;
                case Page.Applicant:
                    view.Heading = "Request";
                    view.Text = Short(Applicant(roster, frame.Id).Name) + " wants to join your team.";
                    foreach (bool approve in new[] { true, false })
                    {
                        bool yes = approve;
                        Add(yes ? "Approve" : "Decline", now =>
                        {
                            Send(new CrewActionRequestMsg
                            {
                                Action = yes ? CrewActionKind.ApproveJoinRequest : CrewActionKind.DeclineJoinRequest,
                                TargetCrewId = now.CrewId, TargetPlayerId = frame.Id,
                            }, yes ? "Asked to approve the request" : "Asked to decline the request");
                            Leave(1);
                        });
                    }
                    break;
                case Page.Invitation: BuildInvitation(view, roster, frame, Add); break;
                case Page.Teams: BuildTeams(view, roster, Add); break;
                case Page.Create:
                    view.Heading = "New team";
                    view.Text = "Name your team and choose how money works.\nYou can change both later.";
                    Add("Name: " + (_newTeamName.Length > 0 ? _newTeamName : "(automatic)"),
                        _ => Type(_newTeamName, MaxTeamName, text => _newTeamName = text));
                    Add(_newTeamShared ? "Money: shared treasury" : "Money: personal wallets", _ => _newTeamShared = !_newTeamShared);
                    view.Primary = Make("Create team", _ =>
                    {
                        Send(new CrewActionRequestMsg { Action = CrewActionKind.CreateOrRename, TextArg = _newTeamName, BoolArg = _newTeamShared },
                            "Creating the team...");
                        Leave(1);
                    });
                    break;
                case Page.Money: BuildMoney(view, roster, Add); break;
                case Page.Settings: BuildSettings(view, roster, Add); break;
                case Page.HeldItem: BuildHeldItem(view, roster, Add); break;
                case Page.Confirm:
                    view.Heading = "Confirm";
                    view.Text = frame.Question;
                    view.Question = true;
                    Add(frame.Yes, _ =>
                    {
                        Send(frame.Request, frame.Done);
                        Leave(frame.Levels);
                    });
                    view.Primary = Make("Cancel", _ => Leave(1));
                    break;
                case Page.Typing:
                    view.Heading = "Name";
                    view.Text = "Type a name and press Enter.\nEsc cancels." + frame.Question;
                    view.Question = true;
                    view.Primary = new Choice("Save", Submit, true);
                    break;
            }
            return view;
        }

        private delegate void Adder(string label, Action<CrewRosterStateMsg> run, bool enabled = true);
        private delegate Choice Maker(string label, Action<CrewRosterStateMsg> run, bool enabled = true);

        private void BuildTeam(View view, CrewRosterStateMsg roster, Adder add)
        {
            view.Heading = "Teams";
            view.Text = CrewTitle(roster) + "\n" + (SharesMoney(roster)
                ? "Treasury: " + Amounts(roster.Treasury) : "Wallet: " + Amounts(roster.PersonalCurrencies));
            int requests = NewCount(roster);
            string boats = "Boats (" + (roster.CanClaimStarterBoat ? "free boat" : Boats(roster).Count.ToString()) + ")";
            if (roster.CrewMode == 0 && roster.IsSoloCrew)
            {
                add("Invitations (" + requests + ")", _ => Go(Page.Requests), requests > 0);
                add("Join a team (" + Count(roster.Teams) + ")", _ => Go(Page.Teams), Count(roster.Teams) > 0);
                add("Create a team", _ => Go(Page.Create));
                add(boats, _ => Go(Page.Boats));
                if (SharesMoney(roster)) add("Money", _ => Go(Page.Money));
            }
            else
            {
                if (LeadsTeam(roster)) add("Requests (" + requests + ")", _ => Go(Page.Requests), requests > 0);
                add(boats, _ => Go(Page.Boats));
                add("Members (" + Count(roster.Members) + ")", _ => Go(Page.Members));
                if (SharesMoney(roster)) add("Money", _ => Go(Page.Money));
                if (roster.CrewMode == 0) add("Team settings", _ => Go(Page.Settings));
            }
            if (_host.HeldItem(roster, out _) != 0) add("Held item", _ => Go(Page.HeldItem));
        }

        private void BuildPlayers(View view, CrewRosterStateMsg roster, Maker make)
        {
            view.Heading = "Players";
            var keys = new List<string>();
            var rows = new List<Choice>();
            foreach (OnlinePlayerEntryDto player in roster.OnlinePlayers ?? Array.Empty<OnlinePlayerEntryDto>())
            {
                if (player == null) continue;
                Guid id = player.PlayerId;
                bool self = id == roster.LocalPlayerId;
                keys.Add(id.ToString("N"));
                rows.Add(make(Short(player.Name) + (self ? " (you)" : _host.IsSpeaking(player.NetId) ? " (speaking)" : "") +
                    Part(Ping(player)) + (player.IsSolo ? "" : Part(player.CrewName)), _ => Go(Page.Player, id), !self));
            }
            view.Text = "Online: " + keys.Count + "\nChoose a player for voice, invitations and items.";
            view.Choices.AddRange(_playerRows.Arrange(keys, rows,
                gone => gone.Label.EndsWith(" (left)", StringComparison.Ordinal) ? gone
                    : new Choice(gone.Label.Split('|')[0].Trim() + " (left)", null, false)));
        }

        private void BuildPlayer(View view, CrewRosterStateMsg roster, Frame frame, Adder add)
        {
            Guid id = frame.Id;
            OnlinePlayerEntryDto online = Online(roster, id);
            CrewMemberDto member = Member(roster, id);
            string name = Short(online?.Name ?? member.Name);
            view.Heading = "Player";
            string team = member != null ? (roster.IsSoloCrew ? "" : "Your crewmate") : online.IsSolo ? "Sails alone" : "Team: " + online.CrewName;
            string place = "";
            if (member != null && member.AboardBoatIndex > 0)
            {
                BoatCrewOwnerDto aboard = null;
                foreach (BoatCrewOwnerDto boat in roster.BoatOwners ?? Array.Empty<BoatCrewOwnerDto>())
                    if (boat != null && boat.BoatIndex == member.AboardBoatIndex) aboard = boat;
                place = "Aboard " + (aboard != null ? BoatName(aboard) : "boat #" + member.AboardBoatIndex);
            }
            if (member != null && !string.IsNullOrEmpty(member.LocationHint))
                place += (place.Length > 0 ? ", " : "") + member.LocationHint;
            view.Text = name + Part(online != null ? Ping(online) : "offline") +
                (team.Length > 0 ? "\n" + team : "") + (place.Length > 0 ? "\n" + place : "");
            if (id == roster.LocalPlayerId) return;

            uint netId = online?.NetId ?? 0u;
            if (netId != 0)
            {
                bool muted = _host.IsMuted(netId);
                add(muted ? "Unmute" : "Mute", _ => _host.SetMuted(netId, !muted));
                float volume = _host.Volume(netId);
                add("Voice volume: " + (int)Math.Round(volume * 100f) + "%", _ => _host.SetVolume(netId, NextVolume(volume)), !muted);
            }
            if (CanInvite(roster, online))
                add("Invite to your team", _ => Send(new CrewActionRequestMsg { Action = CrewActionKind.InvitePlayer, TargetPlayerId = id },
                    "Asked to invite " + name));
            uint item = _host.HeldItem(roster, out ItemAccessMode mode);
            if (item != 0 && online != null)
                add("Give held item", _ => AskItem("Give the held item to " + name, item, mode, ItemAccessMode.Personal, id));
            if (CanManageMember(roster, id))
            {
                add("Make team leader", now => Ask("Make " + name + " the team leader?\nYou will no longer manage the team.", "Yes, hand over",
                    new CrewActionRequestMsg { Action = CrewActionKind.PromoteLeader, TargetPlayerId = id },
                    r => CanManageMember(r, id), "Asked to make " + name + " the leader"));
                add("Remove from team", now => Ask("Remove " + name + " from the team?", "Yes, remove",
                    new CrewActionRequestMsg { Action = CrewActionKind.KickMember, TargetPlayerId = id },
                    r => CanManageMember(r, id), "Asked to remove " + name));
            }
        }

        private void BuildBoat(View view, CrewRosterStateMsg roster, BoatCrewOwnerDto boat, Adder add)
        {
            string name = BoatName(boat);
            Guid id = boat.VesselId;
            view.Heading = "Boat";
            view.Text = name + " #" + boat.BoatIndex + (string.IsNullOrEmpty(boat.LocationHint) ? "" : "\n" + boat.LocationHint);
            if (roster.AllowCrewVesselTeleport && (roster.CrewMode == 1 || !boat.PrivateControls || boat.IsPersonalOwner))
                add("Join this boat", _ =>
                {
                    Send(new CrewActionRequestMsg { Action = CrewActionKind.TeleportToCrewVessel, TargetVesselId = id }, "Joining " + name);
                    _host.CloseMenu();
                });
            if (Manages(roster))
                add("Rename", _ => Type(boat.VesselName, MaxBoatName, text => Send(new CrewActionRequestMsg
                {
                    Action = CrewActionKind.RenameVessel, TargetVesselId = id, TargetBoatIndex = boat.BoatIndex, TextArg = text,
                }, "Asked to rename the boat"), "\nLeave it empty to remove the name."));
            if (roster.CrewMode == 0 && boat.IsPersonalOwner)
                add(boat.PrivateControls ? "Controls: only you" : "Controls: whole team", _ => Send(new CrewActionRequestMsg
                {
                    Action = CrewActionKind.SetVesselAccess, TargetVesselId = id, BoolArg = !boat.PrivateControls,
                }, "Changing who can use the controls..."));
            if (CanGiveBoat(roster, boat)) add("Give to another crew", _ => Go(Page.BoatReceiver, id));
            if (CanSell(roster, boat))
            {
                int price = boat.SellRefundGold;
                add("Sell for " + price + " gold", _ => Ask("Sell " + name + " #" + boat.BoatIndex + " for " + price + " gold?", "Yes, sell",
                    new CrewActionRequestMsg { Action = CrewActionKind.SellVessel, TargetVesselId = id, TargetBoatIndex = boat.BoatIndex },
                    r => CanSell(r, Boat(r, id)) && Boat(r, id).SellRefundGold == price, "Asked to sell " + name));
            }
        }

        private void BuildBoatReceivers(View view, CrewRosterStateMsg roster, BoatCrewOwnerDto boat, Adder add)
        {
            string name = BoatName(boat);
            Guid id = boat.VesselId;
            view.Heading = "Give boat";
            foreach (OnlinePlayerEntryDto player in roster.OnlinePlayers ?? Array.Empty<OnlinePlayerEntryDto>())
            {
                if (!CanReceiveBoat(roster, player)) continue;
                Guid to = player.PlayerId, crew = player.CrewId;
                string who = Short(player.Name) + (player.IsSolo ? "" : " (" + Short(player.CrewName) + ")");
                add(who, _ => Ask("Give " + name + " #" + boat.BoatIndex + " to " + who + "?\nYour crew will no longer own it.", "Yes, give it away",
                    new CrewActionRequestMsg
                    {
                        Action = CrewActionKind.TransferVesselToCrew, TargetVesselId = id, TargetBoatIndex = boat.BoatIndex,
                        TargetPlayerId = to, TextArg = crew.ToString("N"),
                    },
                    r => CanGiveBoat(r, Boat(r, id)) && Online(r, to)?.CrewId == crew, "Asked to give " + name + " away", levels: 2));
            }
            view.Text = view.Choices.Count == 0 ? "Nobody from another crew is online." : "Who should get " + name + "?";
        }

        private void BuildRequests(View view, CrewRosterStateMsg roster, Adder add)
        {
            view.Heading = "Requests";
            if (roster.IsSoloCrew)
                foreach (CrewInviteDto invite in roster.PendingInvites ?? Array.Empty<CrewInviteDto>())
                {
                    if (invite == null) continue;
                    uint id = invite.InviteId;
                    add(Short(invite.CrewName) + " | from " + Short(invite.FromPlayerName), _ => Go(Page.Invitation, invite: id));
                }
            else
                foreach (CrewMemberDto applicant in roster.Applications ?? Array.Empty<CrewMemberDto>())
                {
                    if (applicant == null) continue;
                    Guid id = applicant.PlayerId;
                    add(Short(applicant.Name), _ => Go(Page.Applicant, id));
                }
            view.Text = view.Choices.Count == 0 ? "No new requests." :
                roster.IsSoloCrew ? "Teams that invited you:" : "Players who want to join:";
        }

        private void BuildInvitation(View view, CrewRosterStateMsg roster, Frame frame, Adder add)
        {
            CrewInviteDto invite = Invite(roster, frame.Invite);
            uint id = frame.Invite;
            string team = Short(invite.CrewName);
            view.Heading = "Invitation";
            view.Text = Short(invite.FromPlayerName) + " invites you to " + team + ".\nMoney: " +
                (invite.UseSharedTreasury ? "shared treasury" : "personal wallets");
            add("Accept", now => Ask("Join " + team + "?" + SoloMissionWarning(now), "Yes, join",
                new CrewActionRequestMsg { Action = CrewActionKind.AcceptInvite, InviteId = id }, r => CanAcceptInvite(r, id), "Asked to join " + team, levels: 2));
            add("Decline", _ =>
            {
                Send(new CrewActionRequestMsg { Action = CrewActionKind.DeclineInvite, InviteId = id }, "Asked to decline the invitation");
                Leave(1);
            });
        }

        private void BuildTeams(View view, CrewRosterStateMsg roster, Adder add)
        {
            view.Heading = "Join a team";
            view.Text = Count(roster.Teams) == 0 ? "There are no teams yet." : "Choose a team.";
            foreach (PublicTeamDto team in roster.Teams ?? Array.Empty<PublicTeamDto>())
            {
                if (team == null) continue;
                Guid id = team.CrewId;
                string name = Short(team.Name);
                string state = TeamState(team);
                bool open = team.JoinPolicy == (byte)CrewJoinPolicy.Open;
                add(name + " | " + team.MemberCount + " | " + state, now => Ask(
                    open ? "Join " + name + "?" + SoloMissionWarning(now)
                        : "Ask to join " + name + "?\nApproval cancels all solo missions and cargo,\nincluding missions taken while waiting.",
                    open ? "Yes, join" : "Yes, ask",
                    new CrewActionRequestMsg { Action = open ? CrewActionKind.JoinOpenTeam : CrewActionKind.RequestJoinTeam, TargetCrewId = id },
                    r => TeamAccepts(r, id, open), "Asked to join " + name), state == "open" || state == "by request");
            }
        }

        private static bool TeamAccepts(CrewRosterStateMsg roster, Guid id, bool open)
        {
            foreach (PublicTeamDto team in roster.Teams ?? Array.Empty<PublicTeamDto>())
                if (team != null && team.CrewId == id) return TeamState(team) == (open ? "open" : "by request");
            return false;
        }

        private static string TeamState(PublicTeamDto team) =>
            team.MemberCount >= CrewRosterStateMsg.MaxMembers ? "full" : team.Applied ? "waiting" :
            team.JoinPolicy == (byte)CrewJoinPolicy.InviteOnly ? "invite only" :
            team.JoinPolicy == (byte)CrewJoinPolicy.Open ? "open" : "by request";

        private void BuildMoney(View view, CrewRosterStateMsg roster, Adder add)
        {
            view.Heading = "Money";
            view.Text = "Treasury: " + Amounts(roster.Treasury) + "\nYour reserve: " + Amounts(roster.PersonalReserve);
            void Move(string verb, int[] from, CrewActionKind action)
            {
                for (int i = 0; from != null && i < Math.Min(4, from.Length); i++)
                {
                    int amount = from[i];
                    byte region = (byte)i;
                    if (amount > 0)
                        add(verb + " " + amount + " " + _host.Currency(i), _ => Send(
                            new CrewActionRequestMsg { Action = action, CurrencyRegion = region, Amount = amount }, "Asked to " + verb.ToLowerInvariant() + " " + amount + " " + _host.Currency(region)));
                }
            }
            if (_usesHostCrewWallet?.Invoke(roster) == true) return;
            Move("Deposit", roster.PersonalReserve, CrewActionKind.DepositToTreasury);
            if (roster.CrewMode == 0 && Manages(roster)) Move("Withdraw", roster.Treasury, CrewActionKind.WithdrawFromTreasury);
        }

        private void BuildSettings(View view, CrewRosterStateMsg roster, Adder add)
        {
            view.Heading = "Team";
            view.Text = roster.CrewName;
            if (LeadsTeam(roster))
            {
                var policy = (CrewJoinPolicy)roster.JoinPolicy;
                add("Who can join: " + (policy == CrewJoinPolicy.Open ? "anyone" : policy == CrewJoinPolicy.ByRequest ? "by request" : "invited only"),
                    now => Send(new CrewActionRequestMsg
                    {
                        Action = CrewActionKind.SetJoinPolicy, TargetCrewId = now.CrewId, CurrencyRegion = (byte)((now.JoinPolicy + 1) % 3),
                    }, "Changing who can join..."));
            }
            if (Manages(roster))
            {
                add("Rename team", now => Type(now.CrewName, MaxTeamName, text =>
                {
                    CrewRosterStateMsg latest = _host.Roster;
                    if (text.Length > 0 && latest != null)
                        Send(new CrewActionRequestMsg { Action = CrewActionKind.CreateOrRename, TextArg = text, BoolArg = latest.UseSharedTreasury },
                            "Renaming the team...");
                }));
                add(roster.UseSharedTreasury ? "Money: shared treasury" : "Money: personal wallets", now => Send(
                    new CrewActionRequestMsg { Action = CrewActionKind.SetSharedTreasury, BoolArg = !now.UseSharedTreasury }, "Changing how money works..."));
            }
            add("Leave team", _ => Ask("Leave the team and start a blank solo journal?\nThe last member leaving disbands the team.", "Yes, leave",
                new CrewActionRequestMsg { Action = CrewActionKind.LeaveToSolo }, r => r.CrewMode == 0 && !r.IsSoloCrew, "Leaving the team...", levels: 2));
        }

        private void BuildHeldItem(View view, CrewRosterStateMsg roster, Adder add)
        {
            uint item = _host.HeldItem(roster, out ItemAccessMode mode);
            view.Heading = "Held item";
            view.Text = (mode == ItemAccessMode.Crew ? "It belongs to the team." : "It belongs to you.") +
                "\nTo give it to somebody, choose them in Players.";
            if (mode == ItemAccessMode.Personal && (!roster.IsSoloCrew || roster.CrewMode == 1))
                add("Share with the team", _ => AskItem("Share the held item with the team", item, mode, ItemAccessMode.Crew, Guid.Empty));
            else if (mode == ItemAccessMode.Crew && roster.LocalPlayerId != Guid.Empty)
                add("Take as personal", now => AskItem("Take the held item as personal", item, mode, ItemAccessMode.Personal, now.LocalPlayerId));
            add("Let anyone use it", _ => AskItem("Let anyone take and use the held item", item, mode, ItemAccessMode.Public, Guid.Empty));
        }

        private void AskItem(string question, uint item, ItemAccessMode from, ItemAccessMode to, Guid player) => Ask(question + "?", "Yes",
            new CrewActionRequestMsg { Action = CrewActionKind.SetItemAccess, TargetItemId = item, CurrencyRegion = (byte)to, TargetPlayerId = player },
            r => _host.HeldItem(r, out ItemAccessMode now) == item && now == from && (player == Guid.Empty || player == r.LocalPlayerId || Online(r, player) != null),
            "Changing the item's owner...");

        // Texts and lookups

        private static string SoloMissionWarning(CrewRosterStateMsg roster) => roster.SoloMissions == 0 ? "" :
            "\nJoining cancels all solo missions\nand their cargo (" + roster.SoloMissions + " active).";

        private static float NextVolume(float volume) => volume >= 1.99f ? 0.5f : Math.Min(2f, (float)(Math.Floor(volume * 4f + 0.01f) + 1) / 4f);

        private string MemberRow(CrewRosterStateMsg roster, CrewMemberDto member)
        {
            OnlinePlayerEntryDto online = Online(roster, member.PlayerId);
            return Short(member.Name) + (member.PlayerId == roster.LocalPlayerId ? " (you)" : "") +
                (member.IsLeader && !roster.IsSoloCrew ? " | leader" : "") +
                Part(!member.Online ? "offline" : online != null ? Ping(online) : "");
        }

        private static string CrewTitle(CrewRosterStateMsg roster) =>
            roster.CrewMode == 1 ? "One crew for the whole server" : roster.IsSoloCrew ? "You sail alone" : roster.CrewName;

        private string BoatName(BoatCrewOwnerDto boat) => Short(!string.IsNullOrEmpty(boat.VesselName) ? boat.VesselName : _host.Hull(boat.PrefabIndex));

        private string Amounts(int[] values)
        {
            var text = new StringBuilder();
            for (int i = 0; values != null && i < Math.Min(4, values.Length); i++)
                text.Append(i > 0 ? " " : "").Append(_host.Currency(i)).Append(':').Append(values[i]);
            return text.Length == 0 ? "0" : text.ToString();
        }

        internal static string Ping(OnlinePlayerEntryDto player) =>
            player.PingMs == OnlinePlayerEntryDto.UnknownPing ? "" : player.PingMs + " ms";

        private static string Part(string text) => string.IsNullOrEmpty(text) ? "" : " | " + text;

        private static string Short(string text)
        {
            string clean = string.IsNullOrWhiteSpace(text) ? "?" : text.Trim();
            return clean.Length <= NameWidth ? clean : clean.Substring(0, NameWidth - 1).TrimEnd() + ".";
        }

        private static int Count(Array items) => items?.Length ?? 0;

        internal static OnlinePlayerEntryDto Online(CrewRosterStateMsg roster, Guid id) =>
            Array.Find(roster.OnlinePlayers ?? Array.Empty<OnlinePlayerEntryDto>(), p => p != null && p.PlayerId == id);
        private static CrewMemberDto Member(CrewRosterStateMsg roster, Guid id) =>
            Array.Find(roster.Members ?? Array.Empty<CrewMemberDto>(), m => m != null && m.PlayerId == id);
        private static CrewMemberDto Applicant(CrewRosterStateMsg roster, Guid id) =>
            Array.Find(roster.Applications ?? Array.Empty<CrewMemberDto>(), m => m != null && m.PlayerId == id);
        private static CrewInviteDto Invite(CrewRosterStateMsg roster, uint id) =>
            Array.Find(roster.PendingInvites ?? Array.Empty<CrewInviteDto>(), i => i != null && i.InviteId == id);
        private static BoatCrewOwnerDto Boat(CrewRosterStateMsg roster, Guid id) => Boats(roster).Find(b => b.VesselId == id);
        private static List<BoatCrewOwnerDto> Boats(CrewRosterStateMsg roster)
        {
            var own = new List<BoatCrewOwnerDto>();
            foreach (BoatCrewOwnerDto boat in roster.BoatOwners ?? Array.Empty<BoatCrewOwnerDto>())
                if (boat != null && boat.OwnerCrewId == roster.CrewId) own.Add(boat);
            return own;
        }
    }
}
