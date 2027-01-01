using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Server.Contracts;
using SailwindCoop.WorldServer;
using Row = System.Collections.Generic.Dictionary<string, object>;

internal static partial class Program
{
    private static Row PluginStatus(WorldServerHost host)
    {
        Row all = host.BuildPanelStatusObject("running", 7777, 10, "0.21.0");
        return all.TryGetValue("pluginStatus", out var value) ? (Row)value : new Row();
    }

    private static void TestPluginRegistryOwnership(string tempRoot)
    {
        var stops = new List<string>();
        var first = new DependencyLifetimePlugin("com.smoke.reg.first", stops);
        var failed = new DependencyLifetimePlugin("com.smoke.reg.failed", stops, failStart: true);
        using (var host = new WorldServerHost(Path.Combine(tempRoot, "registry-ownership"), new NullTransport(), new ServerConfig { WorldId = "registry-ownership" }))
        {
            Row Rpc(string action) => host.RunPanelRpc(new Row { ["action"] = action });
            first.AfterLoad = ctx =>
            {
                ctx.Commands.RegisterCommand("regmark", (c, a) => "old", aliases: new[] { "regalias" });
                ctx.Panel.RegisterRpcAction("reg.rpc", r => new Row { ["owner"] = "old" });
                // Re-registering the very same names within the same owner remains legal.
                ctx.Commands.RegisterCommand(" REGMARK ", (c, a) => "first", aliases: new[] { " REGALIAS " });
                ctx.Panel.RegisterRpcAction(" REG.RPC ", r => new Row { ["owner"] = "first" });
            };
            host.RegisterServerPluginV4(first);
            Assert(host.ExecuteAdminCommand("regmark") == "first" && host.ExecuteAdminCommand("regalias") == "first" &&
                Equals(Rpc("reg.rpc")["owner"], "first"), "The current same-owner registration must be callable");

            int rejected = 0;
            bool noPartialNames = false, originalsIntactDuringLoad = false;
            void ExpectCollision(Action register)
            {
                try { register(); } catch (InvalidOperationException) { rejected++; }
            }
            failed.AfterLoad = ctx =>
            {
                ExpectCollision(() => ctx.Commands.RegisterCommand(" REGMARK ", (c, a) => "wrong",
                    aliases: new[] { "newalias" }));
                ExpectCollision(() => ctx.Commands.RegisterCommand("newprimary", (c, a) => "wrong",
                    aliases: new[] { "newalias2", " REGALIAS " }));
                ExpectCollision(() => ctx.Commands.RegisterCommand(" REGALIAS ", (c, a) => "wrong"));
                ExpectCollision(() => ctx.Panel.RegisterRpcAction(" Reg.Rpc ", r => new Row { ["owner"] = "wrong" }));
                noPartialNames = host.ExecuteAdminCommand("newprimary").StartsWith("Unknown command:") &&
                    host.ExecuteAdminCommand("newalias").StartsWith("Unknown command:") &&
                    host.ExecuteAdminCommand("newalias2").StartsWith("Unknown command:");
                originalsIntactDuringLoad = host.ExecuteAdminCommand("regmark") == "first" &&
                    host.ExecuteAdminCommand("regalias") == "first" && Equals(Rpc("reg.rpc")["owner"], "first");
                ctx.Commands.RegisterCommand("tempreg", (c, a) => "temporary");
                ctx.Panel.RegisterRpcAction("temp.rpc", r => new Row { ["owner"] = "temporary" });
            };
            bool startFailed = false;
            try { host.RegisterServerPluginV4(failed); } catch (InvalidOperationException) { startFailed = true; }
            var originalRpc = Rpc("reg.rpc");
            Assert(rejected == 4 && noPartialNames && originalsIntactDuringLoad && startFailed && host.IsV4Started(first) &&
                host.ExecuteAdminCommand("regmark") == "first" && host.ExecuteAdminCommand("regalias") == "first" &&
                originalRpc.TryGetValue("owner", out var owner) && Equals(owner, "first"),
                "Foreign collision/rollback must leave every original key intact (rejected=" + rejected + ")");
            Assert(failed.StopCount == 1 && host.ExecuteAdminCommand("tempreg").StartsWith("Unknown command:") &&
                !Rpc("temp.rpc").ContainsKey("owner"), "A failed plugin must still roll back its own non-conflicting registrations");
        }
    }

    private static void TestPluginPanelSnapshotLifecycle(string tempRoot)
    {
        var stops = new List<string>();
        var provider = new DependencyLifetimePlugin("com.smoke.panel.provider", stops);
        var dependent = new DependencyLifetimePlugin("com.smoke.panel.dependent", stops,
            new[] { new PluginDependencySpec { Guid = provider.Metadata.Guid } });
        var other = new DependencyLifetimePlugin("com.smoke.panel.other", stops);
        int dependentCalls = 0, healthyCalls = 0;
        using (var host = new WorldServerHost(Path.Combine(tempRoot, "panel-snapshot"), new NullTransport(), new ServerConfig { WorldId = "panel-snapshot" }))
        {
            provider.AfterLoad = ctx =>
            {
                // This earlier successful section must not be published once its owner trips later in the same snapshot.
                ctx.Panel.RegisterStatusContributor("early", () => new Row { ["alive"] = true });
                ctx.Panel.RegisterStatusContributor("fault", () => throw new InvalidOperationException("expected panel fault"));
            };
            dependent.AfterLoad = ctx => ctx.Panel.RegisterStatusContributor("health", () => { dependentCalls++; return new Row { ["alive"] = true }; });
            other.AfterLoad = ctx => ctx.Panel.RegisterStatusContributor("health", () => { healthyCalls++; return new Row { ["alive"] = true }; });
            host.RegisterServerPluginV4(provider);
            host.RegisterServerPluginV4(dependent);
            host.RegisterServerPluginV4(other);
            int limit = PluginFaultGuard.DefaultMaxErrorsPerWindow;
            for (int i = 0; i < limit; i++) Assert(PluginStatus(host).Count == 3, "All active successful contributors are present before the trip");
            Row trip = PluginStatus(host);
            Assert(trip.Count == 1 && trip.ContainsKey(other.Metadata.Guid + ":health") && dependentCalls == limit &&
                healthyCalls == limit + 1 && !host.IsV4Started(provider) && !host.IsV4Started(dependent) && host.IsV4Started(other),
                "The faulting and cascaded sections must disappear from this very snapshot, not the healthy section");
            Assert(stops.Count == 2 && stops[0] == dependent.Metadata.Guid && stops[1] == provider.Metadata.Guid,
                "Cascading panel faults still stop the consumer before its provider");
        }

        // A callback that ends its own registration may successfully return an obsolete section.
        // A healthy contributor must still execute; both earlier and returned obsolete sections are filtered.
        stops.Clear();
        provider = new DependencyLifetimePlugin("com.smoke.panel.self", stops, faultCommand: "panelselfboom");
        other = new DependencyLifetimePlugin("com.smoke.panel.remaining", stops);
        using (var host = new WorldServerHost(Path.Combine(tempRoot, "panel-self-retire"), new NullTransport(), new ServerConfig { WorldId = "panel-self-retire" }))
        {
            provider.AfterLoad = ctx =>
            {
                ctx.Panel.RegisterStatusContributor("early", () => new Row { ["alive"] = true });
                ctx.Panel.RegisterStatusContributor("returned", () =>
                {
                    for (int i = 0; i <= PluginFaultGuard.DefaultMaxErrorsPerWindow; i++) host.ExecuteAdminCommand("panelselfboom");
                    return new Row { ["retired"] = true };
                });
            };
            other.AfterLoad = ctx => ctx.Panel.RegisterStatusContributor("health", () => new Row { ["alive"] = true });
            host.RegisterServerPluginV4(provider);
            host.RegisterServerPluginV4(other);
            Row snapshot = PluginStatus(host);
            Assert(snapshot.Count == 1 && snapshot.ContainsKey(other.Metadata.Guid + ":health") &&
                provider.StopCount == 1 && host.IsV4Started(other),
                "A section returned by a self-retiring callback must not reappear after teardown");
        }
    }

    private static void TestPluginRegistryStopLifecycle(string tempRoot)
    {
        var stops = new List<string>();
        var service = new DependencyLifetimeService();
        var provider = new DependencyLifetimePlugin("com.smoke.reg.provider", stops, service: service, faultCommand: "regstopboom");
        var dependent = new DependencyLifetimePlugin("com.smoke.reg.dependent", stops,
            new[] { new PluginDependencySpec { Guid = provider.Metadata.Guid } });
        var other = new DependencyLifetimePlugin("com.smoke.reg.other", stops);
        using (var host = new WorldServerHost(Path.Combine(tempRoot, "registry-stop"), new NullTransport(), new ServerConfig { WorldId = "registry-stop" }))
        {
            int stoppingCalls = 0, healthyCalls = 0, refusedRegistrations = 0;
            bool cleanupServiceAlive = false;
            bool healthySnapshot = false;
            IPluginContext providerContext = null, dependentContext = null;
            provider.AfterLoad = ctx =>
            {
                providerContext = ctx;
                ctx.Commands.RegisterCommand("regstale", (c, a) => { stoppingCalls++; return "callback"; });
                ctx.Panel.RegisterRpcAction("reg.stale", r => { stoppingCalls++; return new Row { ["called"] = true }; });
                ctx.Panel.RegisterStatusContributor("health", () => { stoppingCalls++; return new Row { ["called"] = true }; });
            };
            dependent.AfterLoad = ctx =>
            {
                dependentContext = ctx;
                ctx.Commands.RegisterCommand("regdepstale", (c, a) => { stoppingCalls++; return "callback"; });
                ctx.Panel.RegisterRpcAction("reg.dep.stale", r => { stoppingCalls++; return new Row { ["called"] = true }; });
                ctx.Panel.RegisterStatusContributor("health", () => { stoppingCalls++; return new Row { ["called"] = true }; });
            };
            other.AfterLoad = ctx => ctx.Panel.RegisterStatusContributor("health", () => { healthyCalls++; return new Row { ["alive"] = true }; });
            dependent.DuringStop = () =>
            {
                cleanupServiceAlive = dependentContext.Services.TryGet<DependencyLifetimeService>(out var value) &&
                    ReferenceEquals(value, service) && service.DisposeCount == 0;
                host.ExecuteAdminCommand("regstale");
                host.ExecuteAdminCommand("regdepstale");
                host.RunPanelRpc(new Row { ["action"] = "reg.stale" });
                host.RunPanelRpc(new Row { ["action"] = "reg.dep.stale" });
                var sections = PluginStatus(host);
                healthySnapshot = sections.Count == 1 && sections.ContainsKey(other.Metadata.Guid + ":health");
                void ExpectDisposed(Action register)
                {
                    try { register(); } catch (ObjectDisposedException) { refusedRegistrations++; }
                }
                ExpectDisposed(() => providerContext.Commands.RegisterCommand("reglate", (c, a) => "late"));
                ExpectDisposed(() => dependentContext.Panel.RegisterRpcAction("reg.dep.late", r => new Row()));
                ExpectDisposed(() => providerContext.Panel.RegisterStatusContributor("late", () => new Row()));
            };
            host.RegisterServerPluginV4(provider);
            host.RegisterServerPluginV4(dependent);
            host.RegisterServerPluginV4(other);
            for (int i = 0; i <= PluginFaultGuard.DefaultMaxErrorsPerWindow; i++) host.ExecuteAdminCommand("regstopboom");
            Assert(stoppingCalls == 0 && healthyCalls == 1 && healthySnapshot && refusedRegistrations == 3,
                $"Stopping owners must not run or register callbacks (called={stoppingCalls}, refused={refusedRegistrations}, healthy={healthySnapshot})");
            Assert(cleanupServiceAlive && service.DisposeCount == 1 && host.IsV4Started(other),
                "Consumers retain the live DI service synchronously in cleanup, then its owner disposes it");
            Assert(host.ExecuteAdminCommand("regstale").StartsWith("Unknown command:") &&
                host.ExecuteAdminCommand("regdepstale").StartsWith("Unknown command:") &&
                !host.RunPanelRpc(new Row { ["action"] = "reg.stale" }).ContainsKey("called"),
                "Finished teardown removes ingress registrations");
        }
    }
}
