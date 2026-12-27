using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestWorldServerSleepAdmission(string root)
    {
        const uint a = 67, b = 68, c = 69, rejoin = 70;
        const byte sleeping = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants;
        const byte moored = sleeping | SleepPresenceMsg.Timeskip;
        const string entrance = "Emerald/Onsen_1";
        var wire = new CapturingTransport();
        var cfg = new ServerConfig { WorldId = "sleep-worldserver", Port = 0, RequireScopedAuthorityV1 = true, UseRealStarterWorld = false };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Tick(50);
        void Join(ScopedJoinKey key)
        {
            ScopedSceneReady(host, key);
            ScopedSend(host, key.Session, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
            Assert(host.Sessions.ById[key.Session].Stage == PeerJoinStage.Playing, "Ordinary current scoped Playing");
        }
        void Present(uint sid, byte flags) => ScopedSend(host, sid, new SleepPresenceMsg { Flags = flags });
        WorldClockStateMsg Clock(uint sid) => wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<WorldClockStateMsg>().Last();
        void Expect(int slept, int eligible, float rate, string stage)
        {
            var clock = Clock(a);
            Assert(clock.SleepingCount == slept && clock.EligibleCount == eligible &&
                clock.WarpActive == (rate > 1f) && clock.TimeScale == rate, stage + ": " +
                clock.SleepingCount + "/" + clock.EligibleCount + " sleeping at " + clock.TimeScale);
        }
        var visitor = IdentityCrypto.GenerateIdentity();
        Join(ScopedBegin(host, cfg, wire, a, Vector3.zero));
        Join(ScopedBegin(host, cfg, wire, b, new Vector3(6400, 0, 0)));
        Present(a, moored); Expect(1, 2, 1, "An awake sailor elsewhere blocks warp");
        Present(b, sleeping); Expect(2, 2, 16, "Two occupied beds start ordinary rest");
        Present(b, moored); Expect(2, 2, 144, "Time-skip beds advance the canonical clock faster");

        var waiting = ScopedBegin(host, cfg, wire, c, new Vector3(20000, 0, 0), reuseIdentity: visitor);
        Present(c, moored);
        Assert(host.Sessions.ById[c].SleepPresenceFlags == 0, "A provisional client cannot mark a bed occupied");
        Expect(2, 2, 144, "Bootstrap does not affect the current sleep");
        Join(waiting);
        Expect(2, 3, 1, "The newly admitted awake sailor ends the warp");

        // A public crew invitation stays a crew concern; it is neither bed presence nor warp authority.
        ScopedSend(host, a, new CrewActionRequestMsg { Action = CrewActionKind.CreateOrRename, TextArg = "First Watch", BoolArg = true });
        ScopedSend(host, a, new CrewActionRequestMsg { Action = CrewActionKind.InvitePlayer, TargetPlayerId = visitor.PlayerId });
        uint Invite(uint sid) => wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<CrewRosterStateMsg>()
            .Last().PendingInvites.Single().InviteId;
        uint crewInvite = Invite(c);
        Expect(2, 3, 1, "An invitation does not let an awake player opt out of sleep eligibility");

        // The onsen request uses its own exact actor and request ID, not a local sleep phase.
        var request = new SleepRequestMsg { RequestId = 21, Phase = SleepPhase.Awake,
            Address = new SleepAddress { Source = SleepSource.Onsen, Path = entrance } };
        ScopedSend(host, c, request);
        var acks = wire.Sent.Where(p => p.SessionId == c).Select(p => p.Msg).OfType<SleepStateMsg>().ToArray();
        Assert(acks.Single(x => x.RequestId == 21 && x.EntranceCommitted && x.Entrance.Path == entrance).Requester ==
            host.Sessions.ById[c].NetId && host.Database.Sidecars.ContainsKey("world_onsen"), "Exact onsen acknowledgement and stored entrance");
        Expect(2, 3, 1, "The entrance acknowledgement does not change sleep eligibility");

        host.OnPeerDisconnected(c, "fixture returning awake");
        Expect(2, 2, 144, "Departure removes the awake participant immediately");
        Join(ScopedBegin(host, cfg, wire, rejoin, new Vector3(20000, 0, 0), reuseIdentity: visitor));
        Expect(2, 3, 1, "Rejoining cannot replay earlier presence");
        Assert(Invite(rejoin) == crewInvite && wire.Sent.Any(p => p.SessionId == rejoin && p.Msg is SleepStateMsg x &&
            x.EntranceCommitted && x.Entrance.Path == entrance && x.RequestId == 0), "Pending crew invitation and entrance baseline survive independent admission");
        ScopedSend(host, rejoin, new CrewActionRequestMsg { Action = CrewActionKind.AcceptInvite, InviteId = crewInvite });
        Assert(host.Database.Players[visitor.PlayerId].CrewId == host.Database.Players[host.Sessions.ById[a].PlayerId].CrewId,
            "The same authenticated invitee can still accept while the world is awake");
        Present(rejoin, SleepPresenceMsg.Afk | SleepPresenceMsg.Timeskip);
        Expect(2, 2, 144, "An AFK spectator does not acquire a bed or block the crew");
        host.OnPeerDisconnected(b, "fixture sleeping disconnect");
        Expect(1, 1, 144, "A departed sleeper is not counted in the remaining group");
        host.OnPeerDisconnected(a, "fixture last sleeper disconnect");
        Assert(!Clock(rejoin).WarpActive && Clock(rejoin).SleepingCount == 0,
            "The last sleeping departure cancels the shared warp instead of leaving the clock accelerated");
    }
}
