using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestSleepWarpPluginContract(string root, bool denySea)
    {
        const uint leader = 91, follower = 92, secondLeader = 93;
        const byte sleeping = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants | SleepPresenceMsg.BlackoutReady;
        const byte moored = sleeping | SleepPresenceMsg.Timeskip;
        string name = denySea ? "sleep-contract-deny" : "sleep-contract-cap";
        var wire = new CapturingTransport();
        var cfg = new ServerConfig
        {
            WorldId = name, Port = 0, RequireScopedAuthorityV1 = true, UseRealStarterWorld = false,
            TicksPerSecond = 20, MaxSeaSleepRate = 16f, MinSeaSleepRate = 4f, EnableAdaptiveSleepPacing = true,
        };
        using var host = new WorldServerHost(Path.Combine(root, name), wire, cfg);
        host.Tick(50);

        void Join(uint session, Vector3 pos)
        {
            var key = ScopedBegin(host, cfg, wire, session, pos);
            ScopedSceneReady(host, key);
            ScopedSend(host, key.Session, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
            Assert(host.Sessions.ById[key.Session].Stage == PeerJoinStage.Playing, "Sleep contract peer must finish joining");
        }
        Join(leader, Vector3.zero);
        Join(follower, new Vector3(5, 0, 0));
        Join(secondLeader, new Vector3(6400, 0, 0));

        WorldClockStateMsg Clock() => wire.Sent.Where(p => p.SessionId == leader).Select(p => p.Msg)
            .OfType<WorldClockStateMsg>().Last();
        void Presence(bool dock)
        {
            foreach (var sid in new[] { leader, follower, secondLeader })
                ScopedSend(host, sid, new SleepPresenceMsg
                {
                    Flags = dock ? moored : sleeping,
                    MaxSupportedSeaRate = 16, SustainableSeaRate = 16, ProximityCapRate = 16,
                });
        }

        int observed = 0, denials = 0;
        float requested = -1f, providedLimit = -1f;
        bool tavern = true;
        float? pluginCap = null;
        // Subscribe via the actual public v1 event bus, just as a server companion does.
        using var subscription = host.Events.Subscribe<SleepWarpValidatingEvent>(ev =>
        {
            observed++;
            requested = ev.RequestedMultiplier;
            providedLimit = ev.MaxAllowedMultiplier;
            tavern = ev.IsTavernWarp;
            if (ev.RequestedMultiplier == 4f)
            {
                if (denySea)
                {
                    denials++;
                    ev.Verdict = PluginHookVerdict.Deny("Disable sea sleep only");
                }
                else if (pluginCap.HasValue)
                    ev.MaxAllowedMultiplier = pluginCap.Value;
            }
            else if (ev.RequestedMultiplier == 144f)
                ev.MaxAllowedMultiplier = 4f;
        });
        long t = host.ClockMs + 100L;
        host.Tick(t);
        Presence(dock: false);
        Assert(observed > 0 && requested == 4f && !tavern,
            "Server Contracts v1 documented sea request is 4, got " + requested);
        Assert(providedLimit == 16f, "Initial adjustable ceiling must reflect configured max, not the legacy request");
        if (denySea)
        {
            Assert(denials > 0 && !Clock().WarpActive && Clock().TimeScale == 1f,
                "A v1 plugin denying the documented sea request must prevent shared sea sleep");
            Presence(dock: true);
            Assert(requested == 144f && !tavern && Clock().WarpActive && Clock().WarpMode == SleepWarpMode.Timeskip &&
                   Clock().TimeScale == 4f, "Same policy allows a non-tavern timeskip capped at 4x (clock only)");
            return;
        }

        // The passive subscriber does not disable adaptive acceleration. Use actual Tick and SleepPresence routes.
        Assert(Clock().WarpActive && Clock().TimeScale == 4f, "Sea sleep starts at 4x");
        host.Tick(t + 100);
        host.Tick(t + 2150);
        Assert(Clock().WarpActive && Clock().TimeScale == 16f, "Passive v1 observer must not cap adaptive sea sleep to 4x");

        pluginCap = 4f;
        Presence(dock: false);
        Assert(Clock().TimeScale == 4f, "Explicit v1 4x cap must immediately reduce 16x to 4x");
        host.Tick(t + 4350);
        Assert(Clock().TimeScale == 4f, "Explicit 4x cap must survive the dwell interval");
        pluginCap = 2f;
        Presence(dock: false);
        Assert(Clock().TimeScale == 2f, "V1 cap below the configured CPU floor is a hard ceiling");
        pluginCap = 1f;
        Presence(dock: false);
        Assert(!Clock().WarpActive && Clock().TimeScale == 1f, "V1 cap at 1x must suppress warp");
    }
}
