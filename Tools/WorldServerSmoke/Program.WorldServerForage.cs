using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestWorldServerForage(string root)
    {
        const int renewing = 31, permanent = 32;
        var cfg = new ServerConfig { WorldId = "forage-worldserver", Port = 0, RequireScopedAuthorityV1 = true, UseRealStarterWorld = false };
        Assert(cfg.SecretItemRespawnDays == ServerConfig.DefaultSecretItemRespawnDays && cfg.SecretItemRespawnDays == 100,
            "SecretItemRespawnDays defaults to 100 in-game days");
        var world = Path.Combine(root, cfg.WorldId);
        var wire = new CapturingTransport();
        void Join(WorldServerHost host, CapturingTransport transport, ScopedJoinKey key)
        {
            ScopedSceneReady(host, key);
            ScopedSend(host, key.Session, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(transport, key)));
            Assert(host.Sessions.ById[key.Session].Stage == PeerJoinStage.Playing, "Ordinary authenticated scoped join");
        }
        ForageTakenMsg[] Takes(CapturingTransport transport, uint sid) => transport.Sent
            .Where(p => p.SessionId == sid && p.Channel == PeerExt.InteractiveChannel && p.Method == DeliveryMethod.ReliableOrdered)
            .Select(p => p.Msg).OfType<ForageTakenMsg>().ToArray();
        void ReplayTimed(CapturingTransport transport, uint sid, float expectedSecretHours)
        {
            var takes = Takes(transport, sid);
            Assert(takes.Single(f => f.Spawner == renewing).Cooldown > 0 &&
                Math.Abs(takes.Single(f => f.Spawner == permanent).Cooldown - expectedSecretHours) < 1f,
                "The next player receives both the remaining forage cooldown and the timed secret-item respawn");
        }
        using (var host = new WorldServerHost(world, wire, cfg))
        {
            host.Tick(50);
            var first = ScopedBegin(host, cfg, wire, 67, Vector3.zero);
            ScopedSend(host, first.Session, new ForageTakenMsg { Spawner = renewing, Cooldown = 48 });
            Assert(!host.ForageRespawnHoursInternal.ContainsKey(renewing), "An unadmitted collector cannot change cooldown");
            Join(host, wire, first);
            var mate = ScopedBegin(host, cfg, wire, 68, new Vector3(15, 0, 0));
            Join(host, wire, mate);
            // A third player already online in a distant bubble must also receive world-wide pickups immediately.
            var distant = ScopedBegin(host, cfg, wire, 69, new Vector3(9000, 0, 0));
            Join(host, wire, distant);
            for (int i = 0; i < 16; i++) host.StepClustering(1000 + i * 250, forceRun: true);
            Assert(host.Clusterer.CurrentBubbles.Count == 2, "Distant player sits in a separate bubble");
            int items = host.Database.Items.Count;
            wire.Sent.Clear();
            // Client cannot clear a cooldown by forging 0f / (-10, 0], negative spawners, or unbounded huge cooldowns.
            ScopedSend(host, first.Session, new ForageTakenMsg { Spawner = renewing, Cooldown = 0f });
            ScopedSend(host, first.Session, new ForageTakenMsg { Spawner = renewing, Cooldown = -5f });
            ScopedSend(host, first.Session, new ForageTakenMsg { Spawner = -1, Cooldown = 48f });
            ScopedSend(host, first.Session, new ForageTakenMsg { Spawner = renewing, Cooldown = 1e30f });
            Assert(!host.ForageRespawnHoursInternal.ContainsKey(renewing) &&
                !host.ForageRespawnHoursInternal.ContainsKey(-1) && wire.Sent.Count == 0,
                "Client zero, negative-spawner, or unbounded cooldowns must be ignored");

            ScopedSend(host, first.Session, new ForageTakenMsg { Spawner = renewing, Cooldown = 48 });
            ScopedSend(host, first.Session, new ForageTakenMsg { Spawner = permanent, Cooldown = -999 });
            var mateTakes = Takes(wire, mate.Session);
            var distantTakes = Takes(wire, distant.Session);
            var senderTakes = Takes(wire, first.Session);
            Assert(mateTakes.Single(f => f.Spawner == renewing).Cooldown == 48f &&
                mateTakes.Single(f => f.Spawner == permanent).Cooldown == 2400f,
                "Both regular forage and rewritten secret respawn relay to bubble mates");
            Assert(distantTakes.Single(f => f.Spawner == renewing).Cooldown == 48f &&
                distantTakes.Single(f => f.Spawner == permanent).Cooldown == 2400f,
                "Both regular forage and secret respawn broadcast across all bubbles");
            Assert(senderTakes.Length == 1 && senderTakes[0].Spawner == permanent && senderTakes[0].Cooldown == 2400f,
                "Rewritten secret respawn echoes back to the taker to replace local -999f; regular forage does not echo");
            double nowHours = ModStateStore.TotalGameHours(host.Database.GameDay, host.Database.TimeOfDay);
            Assert(host.Database.Items.Count == items &&
                Math.Abs(host.ForageRespawnHoursInternal[permanent] - (nowHours + 2400.0)) < 0.01,
                "Secret pickup schedules 100 in-game days (2400 h) without mutating item ownership");

            var visitor = ScopedBegin(host, cfg, wire, 70, new Vector3(18000, 0, 0));
            Join(host, wire, visitor);
            ReplayTimed(wire, visitor.Session, 2400f);
            Assert(host.WriteEmbeddedCheckpoint().Generation > 0, "Save the server's real cooldown state");
            host.SimulateCrashDispose();
        }
        // A default world has a known marker template, not an NRBF source save.
        // Its old player slot may still carry timers from before expiration.
        var staleSlot = new float[64];
        staleSlot[renewing] = 48f;
        staleSlot[permanent] = -999f;
        staleSlot[33] = -5f;
        void RequireReadyExport(WorldServerHost host)
        {
            var snapshot = host.CaptureVanillaExportSnapshot(shuttingDown: false);
            Assert(!snapshot.Sidecars.ContainsKey("world_ephemeral"),
                "No ephemeral row remains once both timers have expired");
            var exported = WorldServerHost.ProjectForageCooldownsForNativeSave(snapshot, staleSlot);
            Assert(exported[renewing] == 0f && exported[permanent] == 0f && exported[33] == -5f &&
                staleSlot[renewing] == 48f && staleSlot[permanent] == -999f,
                "Default world export clears expired shared timers from the retained old slot without rewriting unused slots or the source array");
        }
        var freshWire = new CapturingTransport();
        using (var restart = new WorldServerHost(world, freshWire, cfg))
        {
            restart.Tick(50);
            var next = ScopedBegin(restart, cfg, freshWire, 71, Vector3.zero);
            Join(restart, freshWire, next);
            ReplayTimed(freshWire, next.Session, 2400f);

            // Advancing the calendar past 100 days (including via debug time) clears the spot and broadcasts Cooldown=0f.
            freshWire.Sent.Clear();
            string dbgReply = restart.ExecuteAdminCommand("debug time 2424");
            var cleared = Takes(freshWire, next.Session);
            Assert(dbgReply.Contains("2424") && !restart.ForageRespawnHoursInternal.ContainsKey(permanent) &&
                cleared.Any(f => f.Spawner == permanent && f.Cooldown == 0f),
                "Advancing time past 100 days clears server tracking and sends Cooldown=0f to playing clients");

            // Natural whole-hour clock rollover prunes expired spots without waiting up to 24 h for midnight.
            restart.Database.TimeOfDay = 10.9999f;
            double nearHour = ModStateStore.TotalGameHours(restart.Database.GameDay, restart.Database.TimeOfDay);
            restart.ForageRespawnHoursInternal[renewing] = nearHour + 0.00001;
            freshWire.Sent.Clear();
            restart.Tick(100);
            Assert(!restart.ForageRespawnHoursInternal.ContainsKey(renewing) &&
                Takes(freshWire, next.Session).Any(f => f.Spawner == renewing && f.Cooldown == 0f),
                "Crossing a whole game hour prunes expired forage and notifies playing clients");
            RequireReadyExport(restart);
            restart.ExecuteAdminCommand("save");
        }
        using (var afterExpiration = new WorldServerHost(world, new NullTransport(), cfg))
            RequireReadyExport(afterExpiration);

        // SecretItemRespawnDays = 0 preserves vanilla permanent (-999f / PositiveInfinity) and live secretrespawn migrates it.
        var vanillaCfg = new ServerConfig
        {
            WorldId = "forage-worldserver-vanilla", Port = 0, RequireScopedAuthorityV1 = true,
            UseRealStarterWorld = false, SecretItemRespawnDays = 0
        };
        var vanillaWire = new CapturingTransport();
        using (var vanillaHost = new WorldServerHost(Path.Combine(root, vanillaCfg.WorldId), vanillaWire, vanillaCfg))
        {
            vanillaHost.Tick(50);
            var taker = ScopedBegin(vanillaHost, vanillaCfg, vanillaWire, 72, Vector3.zero);
            Join(vanillaHost, vanillaWire, taker);
            var far = ScopedBegin(vanillaHost, vanillaCfg, vanillaWire, 73, new Vector3(9000, 0, 0));
            Join(vanillaHost, vanillaWire, far);
            vanillaWire.Sent.Clear();
            ScopedSend(vanillaHost, taker.Session, new ForageTakenMsg { Spawner = permanent, Cooldown = -999f });
            Assert(double.IsPositiveInfinity(vanillaHost.ForageRespawnHoursInternal[permanent]) &&
                Takes(vanillaWire, far.Session).Single(f => f.Spawner == permanent).Cooldown == -999f &&
                Takes(vanillaWire, taker.Session).Length == 0,
                "SecretItemRespawnDays=0 keeps vanilla permanent -999f across bubbles without echoing sender");

            Assert(vanillaHost.ExecuteAdminCommand("secretrespawn invalid").StartsWith("Usage"),
                "Invalid secretrespawn argument returns usage");
            vanillaWire.Sent.Clear();
            string reply = vanillaHost.ExecuteAdminCommand("secretrespawn 30");
            Assert(reply.Contains("SecretItemRespawnDays=30") && vanillaHost.Config.SecretItemRespawnDays == 30 &&
                !double.IsPositiveInfinity(vanillaHost.ForageRespawnHoursInternal[permanent]) &&
                Takes(vanillaWire, taker.Session).Single(f => f.Spawner == permanent).Cooldown == 720f &&
                Takes(vanillaWire, far.Session).Single(f => f.Spawner == permanent).Cooldown == 720f,
                "Live secretrespawn 0->30 migrates active permanent spots to 720h and notifies all playing clients");
            Assert(vanillaHost.ExecuteAdminCommand("secretrespawn off").Contains("SecretItemRespawnDays=0") &&
                vanillaHost.Config.SecretItemRespawnDays == 0,
                "secretrespawn off disables timed secret respawns");
        }

        // ServerConfig JSON round-trip and clamping.
        var roundTrip = ServerConfig.FromJson(new ServerConfig { SecretItemRespawnDays = 45 }.ToJson());
        Assert(roundTrip.SecretItemRespawnDays == 45 &&
            ServerConfig.FromJson("{}").SecretItemRespawnDays == 100 &&
            ServerConfig.FromJson("{\"SecretItemRespawnDays\":0}").SecretItemRespawnDays == 0 &&
            ServerConfig.FromJson("{\"SecretItemRespawnDays\":9999}").SecretItemRespawnDays == ServerConfig.MaxSecretItemRespawnDays,
            "SecretItemRespawnDays survives ServerConfig JSON round-trip with clamping and default 100");
    }
}
