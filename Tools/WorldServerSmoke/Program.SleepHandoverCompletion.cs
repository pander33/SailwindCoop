using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestLegacySleepCompletesDuringHandover(string root)
    {
        var cfg = new ServerConfig { WorldId = "sleep-legacy-live-transfer", Port = 0, UseRealStarterWorld = false };
        DedicatedGameplayPolicy.Apply(cfg);
        using var tx = new LiteNetLibWorldTransport(10, 10000);
        Assert(tx.Start("127.0.0.1", 0, 16), "sleep loopback bind");
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), tx, cfg);
        using var a = new TestUdpClient();
        using var b = new TestUdpClient();
        var clients = new[] { a, b };
        SpawnSelectMsg Pick(SpawnOptionsMsg _) => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 };
        JoinInteractiveClient(host, tx.BoundPort, cfg, a, "Alice", Pick);
        JoinInteractiveClient(host, tx.BoundPort, cfg, b, "Bob", Pick, a);
        var events = new List<SleepWarpCompletedEvent>();
        using var subscription = host.Events.Subscribe<SleepWarpCompletedEvent>(events.Add);
        const byte sea = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants | SleepPresenceMsg.BlackoutReady;
        void Report(byte f)
        {
            foreach (var c in clients)
                c.Send(new SleepPresenceMsg { Flags = f, MaxSupportedSeaRate = 16, SustainableSeaRate = 16, ProximityCapRate = 16 });
        }
        var peers = clients.Select(c => host.Sessions.ById.Values.Single(p => p.NetId == c.AssignedNetId)).ToArray();
        void ConfirmUnrestedPresence()
        {
            // The clients and UDP transport use wall time, but the hold below advances the server's
            // logic clock artificially. At the higher test rate a queued heartbeat can otherwise
            // exceed the 12s server TTL before a single ordinary network update has run.
            var stamps = peers.Select(p => p.LastSleepPresenceMs).ToArray();
            while (host.CurrentLogicMsExternal() <= stamps.Max()) Thread.Sleep(1);
            Report(sea);
            PumpUntilAll(() => peers.Select((p, i) => p.Stage == PeerJoinStage.Playing &&
                p.SleepPresenceFlags == sea && p.LastSleepPresenceMs > stamps[i]).All(fresh => fresh),
                5000, host, clients);
        }
        bool IsHold(WorldClockStateMsg w) => w != null && w.WarpActive && w.TimeScale == 1f &&
            w.WarpMode == SleepWarpMode.None && w.SleepingCount == 2 && w.EligibleCount == 2;
        bool Holding(TestUdpClient c) => IsHold(c.ReceivedWorldClocks.LastOrDefault());
        int WakeNotices(TestUdpClient c) => c.ReceivedAll.OfType<GameplayNoticeMsg>().Count(n => n.Kind == GameplayNoticeKind.SleepEnded);
        // A client is ready before the server finishes its join. A report from Alice alone would start a
        // sleep that Bob's join then rightly interrupts.
        PumpUntilAll(() => peers.All(p => p.Stage == PeerJoinStage.Playing), 5000, host, clients);
        ConfirmUnrestedPresence();
        PumpUntilAll(() => clients.All(c => c.ReceivedWorldClocks.LastOrDefault()?.WarpActive == true), 5000, host, clients);
        float start = host.Database.TimeOfDay;
        for (int i = 0; i < 4; i++)
        {
            PumpAllClients(host, clients, 40);
            ConfirmUnrestedPresence();
        }
        Assert((host.Database.TimeOfDay - start + 24f) % 24f > 0.2f, "crew has slept long enough before the transfer");

        // A live receiver may take arbitrarily long to finish loading its hull or canonical deck.
        // Leave the actual canonical vessel's offer pending; do not alter any authority implementation.
        var ship = host.Database.Vessels.Values.First(v => v.SimState == VesselSimState.Simulated && !v.IsStored);
        var target = a.LeaderNetId == a.AssignedNetId ? a : b;
        var source = ReferenceEquals(target, a) ? b : a;
        Assert(ship.AssignedBubbleId == target.BubbleId && !cfg.RequireScopedAuthorityV1,
            "test uses the negotiated ordinary vessel transfer lane");
        uint id = host.Handovers.BeginHandover(ship.BoatIndex, ship.VesselId, target.BubbleId, target.BubbleEpoch,
            source.AssignedNetId, target.AssignedNetId, host.CurrentLogicMsExternal()).HandoverId;
        PumpUntilAll(() => clients.All(Holding), 5000, host, clients);
        long zero = host.CurrentLogicMsExternal();
        var holdStart = clients.Select(c => c.ReceivedWorldClocks.Count - 1).ToArray();
        for (int i = 1; i <= 240; i++)
        {
            // Synchronize the actual receipt before advancing another two logical seconds.
            // A delayed client is deliberately *not* acknowledged on the vessel handover lane.
            if ((i - 1) % 4 == 0) ConfirmUnrestedPresence();
            foreach (var c in clients) c.Net.PollEvents();
            Thread.Sleep(2);
            host.Tick(zero + i * 500L);
            foreach (var c in clients) c.Net.PollEvents();
            Thread.Sleep(2);
        }
        ConfirmUnrestedPresence();
        host.Tick(host.CurrentLogicMsExternal() + 1000L);
        PumpUntilAll(() => clients.All(c => c.ReceivedWorldClocks.Last().ServerLogicClockMs >= zero + 120000L),
            5000, host, clients);
        bool hasPending = host.Handovers.TryGetActive(ship.BoatIndex, out var pending);
        Assert(hasPending && id != pending.HandoverId &&
               clients.Select((c, i) => c.ReceivedWorldClocks.Skip(holdStart[i]).All(IsHold)).All(held => held) &&
               clients.All(c => WakeNotices(c) == 0) && events.Count == 0,
            $"120 seconds of transfer retries must neither speed physics up nor wake an unrested crew prematurely; " +
            $"pending={hasPending}, initial={id}, current={pending?.HandoverId}, events={events.Count}; " +
            string.Join("; ", clients.Select((c, i) => $"peer={c.AssignedNetId}, " +
                $"presenceAge={host.CurrentLogicMsExternal() - peers[i].LastSleepPresenceMs}, " +
                $"holding={Holding(c)}, notices={WakeNotices(c)}")));

        Report((byte)(sea | SleepPresenceMsg.Rested));
        PumpUntilAll(() => clients.All(c => WakeNotices(c) == 1) && events.Count == 1, 5000, host, clients);
        Assert(host.Handovers.HasLiveLeaderHandover && host.Handovers.HasActiveHandover(ship.BoatIndex),
            "waking does not grant, cancel or bypass the actual vessel transfer");
        Assert(clients.All(c => c.ReceivedAll.OfType<GameplayNoticeMsg>().Any(n => n.Kind == GameplayNoticeKind.SleepEnded && n.Detail == "crew rested")),
            "the ordinary completion path wakes the entire rested crew");
        Assert(events[0].SleepingPlayers == 2 && events[0].ElapsedGameHours > 0.2,
            "one event contains the elapsed game hours and both original sleepers");

        // Presence sent before the client consumes SleepEnded must not restart/complete the same sleep.
        Report((byte)(sea | SleepPresenceMsg.Rested));
        PumpAllClients(host, clients, 8);
        Assert(events.Count == 1 && clients.All(c => WakeNotices(c) == 1 && !c.ReceivedWorldClocks.Last().WarpActive),
            "repeated presence does not duplicate completion or restore acceleration");
        Assert(host.Handovers.TryGetActive(ship.BoatIndex, out pending), "the transfer still needs its ordinary confirmation");
        target.Send(new VesselHandoverCommitMsg { HandoverId = pending.HandoverId, BoatIndex = ship.BoatIndex, NewEpoch = pending.NewEpoch });
        PumpUntilAll(() => !host.Handovers.HasActiveHandover(ship.BoatIndex), 5000, host, clients);
        Assert(events.Count == 1, "late valid vessel confirmation cannot complete a second sleep");
    }

    private static void TestScopedSleepCountsHeldClock(string root)
    {
        const uint sid = 191;
        const byte sea = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants;
        var cfg = new ServerConfig { WorldId = "sleep-scoped-held-clock", Port = 0, UseRealStarterWorld = false, RequireScopedAuthorityV1 = true, TicksPerSecond = 20 };
        var wire = new CapturingTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Tick(50);
        var ship = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
        var key = ScopedBegin(host, cfg, wire, sid, ship.RealPos, ship);
        ScopedSceneReady(host, key);
        ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
        var peer = host.Sessions.ById[sid];
        host.Tick(host.CurrentLogicMsExternal() + 50L);
        Assert(peer.Stage == PeerJoinStage.Playing &&
               host.Handovers.TryGetActive(ship.BoatIndex, out var cold) && cold.IsColdWakeup && !host.Handovers.HasLiveLeaderHandover,
            "ordinary cold wakeup is not a live transfer");
        var offer = ScopedSent(wire, sid, ScopedAuthorityOp.LeasePrepare).LastOrDefault();
        Assert(ScopedAuthorityWire.TryLease(offer, out var lease), "cold vessel provides a typed offer");
        var events = new List<SleepWarpCompletedEvent>();
        using var subscription = host.Events.Subscribe<SleepWarpCompletedEvent>(events.Add);
        WorldClockStateMsg Clock() => wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<WorldClockStateMsg>().Last();
        void Present(byte flags) => ScopedSend(host, sid, new SleepPresenceMsg { Flags = flags });
        host.Database.TimeOfDay = 4f;
        Present(sea);
        Assert(Clock().WarpActive && Clock().TimeScale == 4f, "cold wakeup leaves ordinary sea pacing active");
        for (int i = 0; i < 123; i++)
        {
            if (i % 20 == 0) Present(sea);
            host.Tick(host.CurrentLogicMsExternal() + 50L);
        }
        Assert(Math.Abs(host.Database.TimeOfDay - (4f + 123 * 4f / 2500f)) < 0.00005f,
            "the 4x clock has credited 0.1968 hours");
        ScopedSend(host, sid, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease));
        Assert(host.CanPublishScopedVessel(peer, ship.BoatIndex), "typed cold lease becomes usable before live transfer");
        host.Handovers.BeginScopedHandover(ship.BoatIndex, ship.VesselId, peer.Routing.BubbleId, peer.Routing.BubbleEpoch,
            peer.NetId, peer.NetId, host.CurrentLogicMsExternal(), lease, lease, isColdWakeup: false);
        Present((byte)(sea | SleepPresenceMsg.Rested));
        Assert(Clock().WarpActive && Clock().WarpMode == SleepWarpMode.None && Clock().TimeScale == 1f &&
               host.Handovers.HasLiveLeaderHandover,
            "live transfer holds the shared sleep at normal speed");

        host.Tick(host.CurrentLogicMsExternal() + 50L);
        Assert(events.Count == 0, "Rested alone does not bypass the existing 0.2h interval");
        for (int i = 0; i < 15; i++) host.Tick(host.CurrentLogicMsExternal() + 50L);
        Assert(events.Count == 1 && events[0].ElapsedGameHours > 0.2 &&
               Math.Abs(events[0].ElapsedGameHours - (events[0].TimeOfDay - 4f)) < 0.00005,
            "the shared session completes from actual elapsed game hours at 1x, not by transfer timeout");
        Assert(!Clock().WarpActive && Clock().TimeScale == 1f &&
               host.Handovers.HasActiveHandover(ship.BoatIndex) && !host.CanPublishScopedVessel(peer, ship.BoatIndex),
            "waking leaves the live typed transfer and its lease barrier intact");
        Assert(!host.Database.Players[peer.PlayerId].IsSleeping,
            "canonical sleep flag is cleared exactly as for ordinary accelerated completion");
        Present((byte)(sea | SleepPresenceMsg.Rested));
        host.Tick(host.CurrentLogicMsExternal() + 50L);
        Assert(events.Count == 1 && !Clock().WarpActive, "old in-bed report cannot duplicate the scoped completion");

        // Later a new legitimate sleep can begin, but the incomplete transfer still limits
        // physical acceleration. A newly admitted awake player interrupts it exactly once.
        host.Tick(host.CurrentLogicMsExternal() + 1600L);
        Present(sea);
        Assert(Clock().WarpActive && Clock().TimeScale == 1f, "a new sleep while the transfer is pending holds at 1x");
        host.Tick(host.CurrentLogicMsExternal() + 50L);
        var visitor = ScopedBegin(host, cfg, wire, sid + 1, new Vector3(6400, 0, 0));
        Assert(Clock().WarpActive && events.Count == 1, "an unadmitted visitor is not part of the sleeping roster");
        ScopedSceneReady(host, visitor);
        ScopedSend(host, visitor.Session, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, visitor)));
        Assert(!Clock().WarpActive && events.Count == 2, "awake admission interrupts a held sleep once");
        host.OnPeerDisconnected(visitor.Session, "fixture guest left");
        Assert(Clock().WarpActive && Clock().TimeScale == 1f && host.Handovers.HasLiveLeaderHandover,
            "guest departure cannot remove the transfer hold");
        host.Tick(host.CurrentLogicMsExternal() + 50L);
        host.EnvironmentService.SetPaused(true);
        host.Tick(host.CurrentLogicMsExternal() + 50L);
        var pausedAt = host.Database.TimeOfDay;
        host.Tick(host.CurrentLogicMsExternal() + 50L);
        Assert(!Clock().WarpActive && events.Count == 3 && host.Database.TimeOfDay == pausedAt,
            "administrative pause interrupts held sleep once and never advances the canonical clock");
    }
}
