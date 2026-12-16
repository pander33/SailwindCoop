using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    internal sealed class TeamMenu
    {
        internal sealed class Choice
        {
            internal string Label;
            internal CrewActionRequestMsg Request;
            internal Choice(string label, CrewActionRequestMsg request)
            {
                Label = label;
                Request = request;
            }
        }

        private CrewActionRequestMsg _pending;
        private Guid _source;
        private string _name;
        internal bool Confirming => _pending != null;
        internal void Cancel() => _pending = null;
        internal void Sync(CrewRosterStateMsg roster)
        {
            if (roster == null || _source != roster.CrewId ||
                (_pending?.Action == CrewActionKind.AcceptInvite && !CanAcceptInvite(roster, _pending.InviteId)) ||
                (IsMemberAction(_pending) && !CanManageMember(roster, _pending.TargetPlayerId)))
                Cancel();
        }

        private static bool IsMemberAction(CrewActionRequestMsg request) =>
            request?.Action == CrewActionKind.PromoteLeader || request?.Action == CrewActionKind.KickMember;

        private static bool CanManageMember(CrewRosterStateMsg roster, Guid playerId)
        {
            if (roster.CrewMode != 0 || roster.IsSoloCrew || roster.LocalPlayerId == Guid.Empty ||
                roster.LeaderPlayerId != roster.LocalPlayerId || playerId == Guid.Empty || playerId == roster.LocalPlayerId)
                return false;
            foreach (CrewMemberDto member in roster.Members ?? Array.Empty<CrewMemberDto>())
                if (member != null && member.PlayerId == playerId && !member.IsLeader) return true;
            return false;
        }

        private static bool CanAcceptInvite(CrewRosterStateMsg roster, uint inviteId)
        {
            if (!roster.IsSoloCrew || roster.CrewMode != 0 || roster.PendingInvites == null) return false;
            foreach (var invite in roster.PendingInvites)
                if (invite != null && invite.InviteId == inviteId) return true;
            return false;
        }

        internal void Choose(DedicatedClientSession session, CrewRosterStateMsg roster, Choice choice)
        {
            if (session == null || roster == null || choice == null) return;
            var req = choice.Request;
            if (req == null) { Cancel(); return; }
            var latest = session.LatestCrewRoster;
            if (latest == null || latest.CrewId != roster.CrewId ||
                (req.Action == CrewActionKind.AcceptInvite && !CanAcceptInvite(latest, req.InviteId)) ||
                (IsMemberAction(req) && !CanManageMember(latest, req.TargetPlayerId)))
            {
                Cancel();
                return;
            }
            if (_pending == req)
            {
                Cancel();
                if (roster.CrewId != _source) return;
            }
            else if (req.Action == CrewActionKind.LeaveToSolo || req.Action == CrewActionKind.AcceptInvite || req.Action == CrewActionKind.JoinOpenTeam ||
                     req.Action == CrewActionKind.RequestJoinTeam || req.Action == CrewActionKind.SetItemAccess || IsMemberAction(req))
            {
                _pending = req;
                _source = roster.CrewId;
                _name = choice.Label;
                return;
            }
            session.SendCrewAction(req);
        }

        internal string Prompt(CrewRosterStateMsg roster)
        {
            if (_pending == null || roster == null) return "";
            if (_pending.Action == CrewActionKind.LeaveToSolo)
                return "Leave the team and start a blank solo journal?\nThe last member leaving disbands the team.";
            if (_pending.Action == CrewActionKind.RequestJoinTeam)
                return _name + "?\nApproval cancels all solo missions and cargo,\nincluding missions taken while waiting.";
            if (_pending.Action == CrewActionKind.SetItemAccess || IsMemberAction(_pending)) return _name + "?";
            if (roster.SoloMissions == 0)
                return _name + "?";
            return _name + "\nJoining cancels all solo missions\nand their cargo (" + roster.SoloMissions + " active).";
        }

        internal IEnumerable<Choice> Options(CrewRosterStateMsg roster)
        {
            if (roster == null) { Cancel(); yield break; }
            Sync(roster);
            if (Confirming)
            {
                yield return new Choice("Confirm", _pending);
                yield return new Choice("Cancel", null);
                yield break;
            }
            if (roster.CrewMode == 0 && roster.IsSoloCrew)
            {
                foreach (var team in roster.Teams ?? Array.Empty<PublicTeamDto>())
                {
                    if (team == null) continue;
                    bool full = team.MemberCount >= CrewRosterStateMsg.MaxMembers;
                    bool open = team.JoinPolicy == (byte)CrewJoinPolicy.Open;
                    string action = full ? "Full" : team.Applied ? "Pending" : team.JoinPolicy == 0 ? "Invite only" : open ? "Join" : "Apply";
                    var request = full || team.Applied || team.JoinPolicy == 0 ? null : new CrewActionRequestMsg
                    {
                        Action = open ? CrewActionKind.JoinOpenTeam : CrewActionKind.RequestJoinTeam,
                        TargetCrewId = team.CrewId,
                    };
                    yield return new Choice(action + " " + team.Name + " (" + team.MemberCount + "/64)", request);
                }
            }
            else if (roster.CrewMode == 0 && roster.LeaderPlayerId == roster.LocalPlayerId)
            {
                yield return new Choice("Access: " + (CrewJoinPolicy)roster.JoinPolicy + " >",
                    new CrewActionRequestMsg { Action = CrewActionKind.SetJoinPolicy, TargetCrewId = roster.CrewId,
                        CurrencyRegion = (byte)((roster.JoinPolicy + 1) % 3) });
                foreach (var applicant in roster.Applications ?? Array.Empty<CrewMemberDto>())
                {
                    if (applicant == null) continue;
                    yield return new Choice("Approve " + applicant.Name, new CrewActionRequestMsg
                    {
                        Action = CrewActionKind.ApproveJoinRequest, TargetCrewId = roster.CrewId, TargetPlayerId = applicant.PlayerId,
                    });
                    yield return new Choice("Decline " + applicant.Name, new CrewActionRequestMsg
                    {
                        Action = CrewActionKind.DeclineJoinRequest, TargetCrewId = roster.CrewId, TargetPlayerId = applicant.PlayerId,
                    });
                }
            }
            if (roster.CrewMode == 0)
                foreach (var boat in roster.BoatOwners ?? Array.Empty<BoatCrewOwnerDto>())
                    if (boat != null && boat.IsPersonalOwner && boat.OwnerCrewId == roster.CrewId)
                        yield return new Choice((boat.PrivateControls ? "Share controls: " : "Private controls: ") + boat.VesselName,
                            new CrewActionRequestMsg { Action = CrewActionKind.SetVesselAccess, TargetVesselId = boat.VesselId,
                                BoolArg = !boat.PrivateControls });
            uint id = ItemOwnership.HeldForTransfer(roster, out ItemAccessMode heldMode);
            if (id == 0) yield break;
            if (heldMode == ItemAccessMode.Personal && (!roster.IsSoloCrew || roster.CrewMode == 1))
                yield return Transfer("Share held item with team", id, ItemAccessMode.Crew, Guid.Empty);
            else if (heldMode == ItemAccessMode.Crew && roster.LocalPlayerId != Guid.Empty)
                yield return Transfer("Take held item as personal", id, ItemAccessMode.Personal, roster.LocalPlayerId);
            yield return Transfer("Make held item public", id, ItemAccessMode.Public, Guid.Empty);
            foreach (var other in roster.OnlinePlayers ?? Array.Empty<OnlinePlayerEntryDto>())
                if (other != null && other.PlayerId != roster.LocalPlayerId)
                    yield return Transfer("Give held item to " + other.Name, id, ItemAccessMode.Personal, other.PlayerId);
        }

        private static Choice Transfer(string text, uint id, ItemAccessMode mode, Guid recipient)
        {
            return new Choice(text, new CrewActionRequestMsg { Action = CrewActionKind.SetItemAccess,
                TargetItemId = id, CurrencyRegion = (byte)mode, TargetPlayerId = recipient });
        }
    }
}
