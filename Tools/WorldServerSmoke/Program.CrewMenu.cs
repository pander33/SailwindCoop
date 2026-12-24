using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private sealed class CrewMenuFixture : ICrewMenuHost
    {
        internal static readonly Guid Me = Guid.NewGuid(), Anna = Guid.NewGuid(), Bob = Guid.NewGuid();
        internal static readonly Guid MyCrew = Guid.NewGuid(), BobCrew = Guid.NewGuid();
        internal readonly List<CrewActionRequestMsg> Sent = new List<CrewActionRequestMsg>();
        internal bool Closed, Muted;
        internal float PeerVolume = 1f;
        internal uint Held;
        internal ItemAccessMode HeldMode;
        internal CrewMenu Menu;

        public CrewRosterStateMsg Roster { get; set; }
        public void Send(CrewActionRequestMsg request) => Sent.Add(request);
        public void Status(string text) => Shown = text;
        internal string Shown = "";
        public void CloseMenu() => Closed = true;
        public uint HeldItem(CrewRosterStateMsg roster, out ItemAccessMode mode) { mode = HeldMode; return Held; }
        public bool IsSpeaking(uint netId) => false;
        public bool IsMuted(uint netId) => Muted;
        public float Volume(uint netId) => PeerVolume;
        public void SetMuted(uint netId, bool muted) => Muted = muted;
        public void SetVolume(uint netId, float volume) => PeerVolume = volume;
        public string Currency(int region) => new[] { "AL", "EM", "AE", "FF" }[region];
        public string Hull(int prefabIndex) => "Hull " + prefabIndex;

        internal CrewMenuFixture(CrewRosterStateMsg roster) { Roster = roster; Menu = new CrewMenu(this); }
        internal string[] Labels => Menu.Build().Choices.Select(c => c.Label).ToArray();
        internal string Text => Menu.Build().Text;
        internal CrewMenu.Choice Find(string start) =>
            Menu.Build().Choices.SingleOrDefault(c => c.Label.StartsWith(start, StringComparison.Ordinal));
        internal void Press(string start)
        {
            var choice = Find(start);
            if (choice == null) throw new Exception("no row '" + start + "' in: " + string.Join(" / ", Labels));
            if (!choice.Enabled) throw new Exception("dimmed row: " + start);
            choice.Run();
        }
        internal CrewActionRequestMsg Only()
        {
            if (Sent.Count != 1) throw new Exception("expected one request, got " + Sent.Count);
            var sent = Sent[0];
            Sent.Clear();
            return sent;
        }

        internal static CrewRosterStateMsg Team(bool leader = true) => new CrewRosterStateMsg
        {
            LocalPlayerId = Me, CrewId = MyCrew, CrewName = "Sea Wolves", LeaderPlayerId = leader ? Me : Anna,
            AllowCrewVesselTeleport = true, UseSharedTreasury = true,
            Treasury = new[] { 120, 0, 0, 0 }, PersonalReserve = new[] { 0, 30, 0, 0 },
            Members = new[]
            {
                new CrewMemberDto { PlayerId = Me, Name = "Me", Online = true, OnlineNetId = 2, IsLeader = leader },
                new CrewMemberDto { PlayerId = Anna, Name = "Anna", Online = true, OnlineNetId = 3, IsLeader = !leader, AboardBoatIndex = 1 },
            },
            OnlinePlayers = new[]
            {
                new OnlinePlayerEntryDto { PlayerId = Me, NetId = 2, Name = "Me", CrewId = MyCrew, CrewName = "Sea Wolves", PingMs = 12 },
                new OnlinePlayerEntryDto { PlayerId = Anna, NetId = 3, Name = "Anna", CrewId = MyCrew, CrewName = "Sea Wolves", PingMs = 42 },
                new OnlinePlayerEntryDto { PlayerId = Bob, NetId = 4, Name = "Bob", CrewId = BobCrew, IsSolo = true },
            },
            BoatOwners = new[]
            {
                new BoatCrewOwnerDto { BoatIndex = 1, VesselId = Guid.NewGuid(), OwnerCrewId = MyCrew, VesselName = "Gull", SellRefundGold = 500, LocationHint = "Gold Rock" },
                new BoatCrewOwnerDto { BoatIndex = 2, VesselId = Guid.NewGuid(), OwnerCrewId = MyCrew, PrefabIndex = 7, SellRefundGold = 900 },
                new BoatCrewOwnerDto { BoatIndex = 3, VesselId = Guid.NewGuid(), OwnerCrewId = BobCrew, VesselName = "Other" },
            },
        };

        internal static CrewRosterStateMsg Solo() => new CrewRosterStateMsg
        {
            LocalPlayerId = Me, CrewId = MyCrew, IsSoloCrew = true, LeaderPlayerId = Me, CrewName = "Me",
            PendingInvites = new[] { new CrewInviteDto { InviteId = 9, CrewId = BobCrew, CrewName = "Bobs", FromPlayerName = "Bob" } },
            Teams = new[]
            {
                new PublicTeamDto { CrewId = BobCrew, Name = "Bobs", MemberCount = 2, JoinPolicy = (byte)CrewJoinPolicy.Open },
                new PublicTeamDto { CrewId = Guid.NewGuid(), Name = "Closed", MemberCount = 1, JoinPolicy = (byte)CrewJoinPolicy.InviteOnly },
            },
        };
    }

    private static void TestCrewMenuPages()
    {
        var f = new CrewMenuFixture(CrewMenuFixture.Team());
        f.Menu.OpenTeam();
        Assert(f.Labels.Length == 5, "the team page must fit the scroll: " + string.Join(" / ", f.Labels));
        f.Press("Boats (2)");
        Assert(f.Labels.Length == 2 && f.Labels[0].Contains("Gull") && f.Labels[0].Contains("Gold Rock") && f.Labels[1].Contains("Hull 7"),
            "only the crew's boats, by name or hull");
        f.Press("Gull");
        f.Press("Sell");
        Assert(f.Sent.Count == 0 && f.Text.Contains("Gull") && f.Text.Contains("500"), "a sale asks first and names the boat and price");
        f.Menu.Build().Primary.Run();
        Assert(f.Sent.Count == 0 && f.Find("Sell") != null, "the main button of a question is Cancel and returns to the boat");
        f.Press("Sell");
        f.Press("Yes");
        var sell = f.Only();
        Assert(sell.Action == CrewActionKind.SellVessel && sell.TargetBoatIndex == 1 && sell.TargetVesselId == f.Roster.BoatOwners[0].VesselId,
            "the sale goes to the boat that was asked about");
        Assert(f.Shown == "Asked to sell Gull", "the server has not answered yet, so the menu only says what was asked: " + f.Shown);
        f.Menu.Back();
        Assert(f.Shown == "", "the message stays on the page of the action");
        f.Press("Gull"); f.Press("Rename");
        Assert(f.Text.Contains("Leave it empty to remove the name"), "a boat's name can be removed");
        f.Menu.OpenTeam(); f.Press("Team settings"); f.Press("Rename team");
        Assert(!f.Text.Contains("empty"), "a team always keeps a name");

        f.Menu.OpenTeam(); f.Press("Boats"); f.Press("Gull"); f.Press("Give to");
        Assert(f.Labels.Length == 1 && f.Labels[0].StartsWith("Bob"), "a boat can only go to another crew");
        f.Press("Bob");
        Assert(f.Sent.Count == 0, "a transfer asks first");
        f.Press("Yes");
        var give = f.Only();
        Assert(give.Action == CrewActionKind.TransferVesselToCrew && give.TargetPlayerId == CrewMenuFixture.Bob &&
            give.TextArg == CrewMenuFixture.BobCrew.ToString("N"), "transfer request");

        f.Menu.OpenTeam(); f.Press("Boats"); f.Press("Gull"); f.Press("Join this boat");
        Assert(f.Only().Action == CrewActionKind.TeleportToCrewVessel && f.Closed, "joining a boat closes the menu");

        f.Menu.OpenTeam(); f.Press("Money");
        f.Press("Deposit 30 EM");
        var deposit = f.Only();
        Assert(deposit.Action == CrewActionKind.DepositToTreasury && deposit.CurrencyRegion == 1 && deposit.Amount == 30, "deposit");
        f.Press("Withdraw 120 AL");
        Assert(f.Only().Action == CrewActionKind.WithdrawFromTreasury, "withdraw");

        var sailor = new CrewMenuFixture(CrewMenuFixture.Team(leader: false));
        sailor.Menu.OpenTeam(); sailor.Press("Boats"); sailor.Press("Gull");
        Assert(sailor.Labels.Length == 1, "a sailor can only join the boat");
        sailor.Menu.OpenTeam(); sailor.Press("Team settings");
        Assert(sailor.Labels.SequenceEqual(new[] { "Leave team" }), "a sailor can only leave");
        sailor.Menu.OpenTeam(); sailor.Press("Money");
        Assert(sailor.Find("Withdraw") == null && sailor.Find("Deposit") != null, "only the leader withdraws");
    }

    private static void TestCrewMenuPlayers()
    {
        var f = new CrewMenuFixture(CrewMenuFixture.Team());
        f.Menu.OpenPlayers();
        Assert(f.Labels.Length == 3 && f.Labels[1].Contains("Anna") && f.Labels[1].Contains("42 ms") && !f.Labels[2].Contains("65535"),
            "every online player with a known ping");
        Assert(!f.Find("Me").Enabled, "nothing to do with oneself");
        f.Press("Anna");
        Assert(f.Text.Contains("Gull"), "a crewmate's boat is named");
        f.Press("Mute"); Assert(f.Muted && f.Find("Unmute") != null, "mute");
        f.Press("Unmute");
        f.Press("Voice volume: 100%"); Assert(f.PeerVolume > 1f && f.Find("Voice volume: 125%") != null, "volume steps up");
        for (int i = 0; i < 3; i++) f.Press("Voice volume");
        f.Press("Voice volume"); Assert(f.PeerVolume < 1f && f.PeerVolume > 0f, "and wraps to a quiet, audible level");
        f.Press("Remove from team");
        // Anna leaves while the question is open: neither the question nor an old button may act.
        var stale = f.Find("Yes");
        f.Roster.Members = f.Roster.Members.Take(1).ToArray();
        stale.Run();
        Assert(f.Sent.Count == 0, "a stale confirmation must not remove anybody");
        Assert(f.Find("Yes") == null, "the question closes with its subject");

        f.Menu.OpenPlayers(); f.Press("Bob"); f.Press("Invite");
        var invite = f.Only();
        Assert(invite.Action == CrewActionKind.InvitePlayer && invite.TargetPlayerId == CrewMenuFixture.Bob, "invite");
        f.Held = 77; f.HeldMode = ItemAccessMode.Personal;
        f.Press("Give held item");
        f.Press("Yes");
        var item = f.Only();
        Assert(item.Action == CrewActionKind.SetItemAccess && item.TargetItemId == 77 && item.TargetPlayerId == CrewMenuFixture.Bob &&
            item.CurrencyRegion == (byte)ItemAccessMode.Personal, "the held item goes to the chosen player");
        f.Press("Give held item");
        var old = f.Find("Yes");
        f.Held = 78;
        old.Run();
        Assert(f.Sent.Count == 0, "another item in the hand must not be given away");

        f.Menu.OpenPlayers();
        f.Menu.Build();
        f.Roster.OnlinePlayers = new[] { f.Roster.OnlinePlayers[2], f.Roster.OnlinePlayers[0] };
        Assert(f.Labels[0].StartsWith("Me") && f.Labels[1].StartsWith("Anna") && f.Labels[2].StartsWith("Bob") && !f.Find("Anna").Enabled,
            "rows keep their places while the page is open");
        f.Menu.OpenPlayers();
        Assert(f.Labels.Length == 2, "a new visit starts a new list");
    }

    private static void TestCrewMenuTeams()
    {
        var f = new CrewMenuFixture(CrewMenuFixture.Solo());
        Assert(CrewMenu.NewCount(f.Roster) == 1, "an invitation is announced on the first page");
        f.Roster.SoloMissions = 2;
        f.Menu.OpenTeam(); f.Press("Invitations (1)"); f.Press("Bobs"); f.Press("Accept");
        Assert(f.Sent.Count == 0 && f.Text.Contains("2 active"), "joining warns about solo missions");
        f.Press("Yes");
        var accept = f.Only();
        Assert(accept.Action == CrewActionKind.AcceptInvite && accept.InviteId == 9, "accept");
        f.Menu.OpenTeam(); f.Press("Invitations"); f.Press("Bobs"); f.Press("Accept");
        f.Roster.PendingInvites = Array.Empty<CrewInviteDto>();
        Assert(f.Find("Yes") == null, "a withdrawn invitation cannot be accepted");

        f.Menu.OpenTeam();
        Assert(f.Find("Boats (0)") != null, "nothing to claim");
        f.Roster.CanClaimStarterBoat = true;
        f.Press("Boats (free boat)"); f.Press("Claim");
        Assert(f.Only().Action == CrewActionKind.ClaimStarterBoat, "the free boat is announced on the team page");
        f.Menu.OpenTeam(); f.Press("Join a team");
        Assert(!f.Find("Closed").Enabled, "an invite-only team is shown but cannot be joined");
        f.Press("Bobs"); f.Press("Yes");
        Assert(f.Only().Action == CrewActionKind.JoinOpenTeam, "join an open team");

        f.Menu.OpenTeam(); f.Press("Create a team"); f.Press("Name");
        Assert(f.Menu.Editing, "the team can be named before it is created");
        f.Menu.Draft = "  Gulls ";
        f.Menu.Submit();
        Assert(!f.Menu.Editing && f.Find("Name: Gulls") != null, "the typed name is kept");
        f.Press("Money: personal");
        f.Menu.Build().Primary.Run();
        var create = f.Only();
        Assert(create.Action == CrewActionKind.CreateOrRename && create.TextArg == "Gulls" && create.BoolArg, "create with name and treasury");

        // The server answers with a new crew: old pages must not act for it.
        f.Menu.OpenTeam(); f.Press("Create a team");
        var stale = f.Menu.Build().Primary;
        f.Roster = CrewMenuFixture.Team();
        stale.Run();
        Assert(f.Sent.Count == 0 && f.Find("Boats") != null, "a page of the former crew is left");

        f.Roster.Applications = new[] { new CrewMemberDto { PlayerId = CrewMenuFixture.Bob, Name = "Bob" } };
        Assert(CrewMenu.NewCount(f.Roster) == 1, "an application is announced");
        f.Press("Requests (1)"); f.Press("Bob"); f.Press("Approve");
        var approve = f.Only();
        Assert(approve.Action == CrewActionKind.ApproveJoinRequest && approve.TargetPlayerId == CrewMenuFixture.Bob, "approve");

        f.Menu.OpenTeam(); f.Press("Boats"); f.Press("Gull"); f.Press("Rename");
        Assert(f.Menu.Editing && f.Menu.Draft == "Gull", "rename starts from the current name");
        Assert(f.Menu.Back() && !f.Menu.Editing && f.Sent.Count == 0 && f.Find("Rename") != null, "Back leaves only the typing");
        f.Press("Rename"); f.Menu.Draft = "Tern"; f.Menu.Submit();
        Assert(f.Only().TextArg == "Tern", "rename");
        Assert(f.Menu.Back() && f.Menu.Back() && !f.Menu.Back() && !f.Menu.Open, "Back goes up one level at a time");
    }

    private static void TestStableList()
    {
        var list = new StableList<string>();
        string Rows(params string[] keys) => string.Join(",", list.Arrange(keys, keys, v => v + "-"));
        Assert(Rows("a", "c") == "a,c", "first look");
        Assert(Rows("a", "b", "c") == "a,c,b", "a new row goes to the end");
        Assert(Rows("b", "c") == "a-,c,b", "a lost row keeps its place");
        Assert(Rows("a", "a", "b", "c") == "a,c,b", "and comes back there; duplicates are one row");
        list.Clear();
        Assert(Rows("b", "a") == "b,a", "a new visit takes the current order");
    }
}
