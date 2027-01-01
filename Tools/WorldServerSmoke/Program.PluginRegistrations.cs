using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

    private static void TestPluginSiblingStopLifecycle(string tempRoot)
    {
        var stops = new List<string>();
        var service = new DependencyLifetimeService();
        var provider = new DependencyLifetimePlugin("com.smoke.sibling.provider", stops,
            service: service, faultCommand: "siblingboom");
        var first = new DependencyLifetimePlugin("com.smoke.sibling.first", stops,
            new[] { new PluginDependencySpec { Guid = provider.Metadata.Guid } });
        var last = new DependencyLifetimePlugin("com.smoke.sibling.last", stops,
            new[] { new PluginDependencySpec { Guid = provider.Metadata.Guid } });
        var optional = new DependencyLifetimePlugin("com.smoke.sibling.optional", stops,
            new[] { new PluginDependencySpec { Guid = provider.Metadata.Guid, Optional = true } });
        using (var host = new WorldServerHost(Path.Combine(tempRoot, "registry-sibling-stop"), new NullTransport(),
            new ServerConfig { WorldId = "registry-sibling-stop" }))
        {
            IPluginContext firstContext = null, lastContext = null;
            int calls = 0, optionalCalls = 0, refused = 0;
            bool providerServiceAliveFirst = false, providerServiceAliveLast = false;
            bool snapshotOnlyOptional = false;
            first.AfterLoad = ctx =>
            {
                firstContext = ctx;
                ctx.Commands.RegisterCommand("siblingcommand", (c, a) => { calls++; return "active"; });
                ctx.Panel.RegisterRpcAction("sibling.rpc", _ => { calls++; return new Row { ["called"] = true }; });
                ctx.Panel.RegisterStatusContributor("health", () => { calls++; return new Row { ["alive"] = true }; });
            };
            last.AfterLoad = ctx => lastContext = ctx;
            optional.AfterLoad = ctx => ctx.Panel.RegisterStatusContributor("health", () =>
            {
                optionalCalls++; return new Row { ["alive"] = true };
            });
            bool LiveProviderService(IPluginContext ctx) => ctx.Services.TryGet<DependencyLifetimeService>(out var value) &&
                ReferenceEquals(value, service) && service.DisposeCount == 0;
            last.DuringStop = () =>
            {
                providerServiceAliveLast = LiveProviderService(lastContext);
                host.ExecuteAdminCommand("siblingcommand");
                host.RunPanelRpc(new Row { ["action"] = "sibling.rpc" });
                var sections = PluginStatus(host);
                snapshotOnlyOptional = sections.Count == 1 && sections.ContainsKey(optional.Metadata.Guid + ":health");
                try { firstContext.Commands.RegisterCommand("siblinglate", (c, a) => "late"); }
                catch (ObjectDisposedException) { refused++; }
            };
            first.DuringStop = () => providerServiceAliveFirst = LiveProviderService(firstContext);
            host.RegisterServerPluginV4(provider);
            host.RegisterServerPluginV4(first);
            host.RegisterServerPluginV4(last);
            host.RegisterServerPluginV4(optional);
            Assert(host.ExecuteAdminCommand("siblingcommand") == "active" &&
                host.RunPanelRpc(new Row { ["action"] = "sibling.rpc" }).ContainsKey("called") &&
                PluginStatus(host).Count == 2 && calls == 3 && optionalCalls == 1,
                "Both required siblings and the optional consumer initially operate");
            calls = optionalCalls = 0;
            for (int i = 0; i <= PluginFaultGuard.DefaultMaxErrorsPerWindow; i++) host.ExecuteAdminCommand("siblingboom");
            Assert(calls == 0 && refused == 1 && snapshotOnlyOptional && optionalCalls == 1,
                "The first sibling cleanup may not call or register callbacks of a later sibling");
            Assert(providerServiceAliveFirst && providerServiceAliveLast && service.DisposeCount == 1 &&
                stops.SequenceEqual(new[] { last.Metadata.Guid, first.Metadata.Guid, provider.Metadata.Guid }) &&
                host.IsV4Started(optional),
                "Consumers retain provider DI until postorder teardown; optional dependents remain alive");
        }
    }
    private static void TestPluginIngressStopLifecycle(string tempRoot)
    {
        var stops = new List<string>();
        var provider = new DependencyLifetimePlugin("com.smoke.ingress.provider", stops, faultCommand: "ingressboom");
        var first = new DependencyLifetimePlugin("com.smoke.ingress.first", stops,
            new[] { new PluginDependencySpec { Guid = provider.Metadata.Guid } });
        var last = new DependencyLifetimePlugin("com.smoke.ingress.last", stops,
            new[] { new PluginDependencySpec { Guid = provider.Metadata.Guid } });
        var optional = new DependencyLifetimePlugin("com.smoke.ingress.optional", stops,
            new[] { new PluginDependencySpec { Guid = provider.Metadata.Guid, Optional = true } });
        using (var host = new WorldServerHost(Path.Combine(tempRoot, "registry-ingress-stop"), new NullTransport(),
            new ServerConfig { WorldId = "registry-ingress-stop" }))
        {
            IPluginContext firstContext = null;
            int marketCalls = 0, rpcCalls = 0, optionalRpcs = 0, optionalMarket = 0, refused = 0;
            uint firstId = 0, optionalId = 0;
            var sender = new PeerSessionSnapshot { NetId = 2u, PlayerName = "IngressTester" };
            byte[] request = { 1, 1, 0, 0, 0 };
            first.AfterLoad = ctx =>
            {
                firstContext = ctx;
                firstId = ctx.ModNet.ComputeModId(first.Metadata.Guid);
                ctx.ModNet.RegisterRpcHandler(first.Metadata.Guid, 1, 77, (peer, bytes) =>
                { rpcCalls++; return Array.Empty<byte>(); });
                ctx.Economy.RegisterMarketPriceModifier("ingress.first", (p, g, price) => { marketCalls++; return price + 100; });
            };
            optional.AfterLoad = ctx =>
            {
                optionalId = ctx.ModNet.ComputeModId(optional.Metadata.Guid);
                ctx.ModNet.RegisterRpcHandler(optional.Metadata.Guid, 1, 77, (peer, bytes) =>
                { optionalRpcs++; return Array.Empty<byte>(); });
                ctx.Economy.RegisterMarketPriceModifier("ingress.optional", (p, g, price) => { optionalMarket++; return price + 10; });
            };
            bool activeFirst = true, dispatchFirst = true, dispatchOptional = false;
            float stoppedPrice = -1;
            last.DuringStop = () =>
            {
                activeFirst = host.PluginHost.HasEndpoint(firstId, out _);
                dispatchFirst = host.PluginHost.DispatchModPacket(firstId, sender, 77, request, true);
                dispatchOptional = host.PluginHost.DispatchModPacket(optionalId, sender, 77, request, true);
                stoppedPrice = host.Economy.ApplyMarketPriceModifiers(0, 0, 100);
                void ExpectDisposed(Action action)
                {
                    try { action(); } catch (ObjectDisposedException) { refused++; }
                }
                ExpectDisposed(() => firstContext.ModNet.RegisterRpcHandler(first.Metadata.Guid, 1, 78, (peer, b) => b));
                ExpectDisposed(() => firstContext.ModNet.SendRpcRequest(2, firstId, 77, Array.Empty<byte>(), b => rpcCalls++));
                ExpectDisposed(() => firstContext.Economy.RegisterMarketPriceModifier("ingress.late", (p, g, price) => price));
            };
            host.RegisterServerPluginV4(provider);
            host.RegisterServerPluginV4(first);
            host.RegisterServerPluginV4(last);
            host.RegisterServerPluginV4(optional);
            Assert(host.PluginHost.HasEndpoint(firstId, out _) &&
                host.PluginHost.DispatchModPacket(firstId, sender, 77, request, true) &&
                host.PluginHost.DispatchModPacket(optionalId, sender, 77, request, true) &&
                host.Economy.ApplyMarketPriceModifiers(0, 0, 100) == 210 &&
                rpcCalls == 1 && optionalRpcs == 1 && marketCalls == 1 && optionalMarket == 1,
                "The ingress and market callback routes work before teardown");
            rpcCalls = optionalRpcs = marketCalls = optionalMarket = 0;
            for (int i = 0; i <= PluginFaultGuard.DefaultMaxErrorsPerWindow; i++) host.ExecuteAdminCommand("ingressboom");
            Assert(!activeFirst && !dispatchFirst && dispatchOptional && rpcCalls == 0 && optionalRpcs == 1 &&
                marketCalls == 0 && optionalMarket == 1 && stoppedPrice == 110 && refused == 3,
                $"Stopping endpoints and market modifiers must be fenced before sibling cleanup (active={activeFirst}, dispatched={dispatchFirst}, rpc={rpcCalls}, market={marketCalls}, price={stoppedPrice}, refused={refused})");
            Assert(!host.PluginHost.HasEndpoint(firstId, out _) && host.PluginHost.HasEndpoint(optionalId, out _) &&
                host.Economy.ApplyMarketPriceModifiers(0, 0, 100) == 110 && host.IsV4Started(optional),
                "Healthy optional plugin continues operating after teardown");
        }
    }

    private static void TestPluginMarketModifierSnapshotRetirement()
    {
        var registry = new MarketPriceModifierRegistry();
        IDisposable disposed = null, replaced = null, replacement = null;
        bool edited = false;
        int retiredCalls = 0, replacementCalls = 0, healthyCalls = 0;
        registry.Register("first", (p, g, price) =>
        {
            if (!edited)
            {
                edited = true;
                disposed.Dispose();
                replacement = registry.Register("replaced", (p2, g2, current) => { replacementCalls++; return current * 2; });
            }
            return price + 1;
        });
        disposed = registry.Register("disposed", (p, g, price) => { retiredCalls++; return price + 100; });
        replaced = registry.Register("replaced", (p, g, price) => { retiredCalls++; return price + 100; });
        registry.Register("healthy", (p, g, price) => { healthyCalls++; return price + 10; });
        float first = registry.Apply(0, 0, 100);
        Assert(first == 111 && retiredCalls == 0 && replacementCalls == 0 && healthyCalls == 1,
            $"A callback cannot start after its exact registration was removed; replacement waits for the next snapshot (price={first}, retired={retiredCalls})");
        replaced.Dispose(); // A retired handle still cannot remove the replacement.
        float second = registry.Apply(0, 0, 100);
        Assert(second == 222 && retiredCalls == 0 && replacementCalls == 1 && healthyCalls == 2,
            "The next price calculation uses the new stable order and no retired callback");
        replacement.Dispose();

        var oneShotRegistry = new MarketPriceModifierRegistry();
        IDisposable oneShot = null;
        oneShot = oneShotRegistry.Register("one-shot", (p, g, current) => { oneShot.Dispose(); return current + 7; });
        Assert(oneShotRegistry.Apply(0, 0, 100) == 107 && oneShotRegistry.Apply(0, 0, 100) == 100,
            "An already-started callback may return normally even when it disposes itself");
    }

    private sealed class ShutdownRawEndpoint : IServerModEndpointV4
    {
        private readonly Action _handle;
        internal ShutdownRawEndpoint(Action handle) { _handle = handle; }
        public void OnModPacket(PeerSnapshot sender, ushort messageId, byte[] payload, bool reliable) => _handle();
    }

    private static void TestPluginFullShutdownFence(string tempRoot)
    {
        var stops = new List<string>();
        var service = new DependencyLifetimeService();
        var provider = new DependencyLifetimePlugin("com.smoke.shutdown.provider", stops, service: service);
        var first = new DependencyLifetimePlugin("com.smoke.shutdown.first", stops,
            new[] { new PluginDependencySpec { Guid = provider.Metadata.Guid } });
        var last = new DependencyLifetimePlugin("com.smoke.shutdown.last", stops,
            new[] { new PluginDependencySpec { Guid = provider.Metadata.Guid } });
        int calls = 0, refused = 0;
        bool firstDI = false, lastDI = false, inactive = false, rawDispatched = true, rpcDispatched = true;
        float price = -1;
        using (var host = new WorldServerHost(Path.Combine(tempRoot, "registry-full-shutdown"), new NullTransport(),
            new ServerConfig { WorldId = "registry-full-shutdown" }))
        {
            IPluginContext firstContext = null, lastContext = null;
            uint firstId = 0;
            var sender = new PeerSessionSnapshot { NetId = 2u, PlayerName = "ShutdownTester" };
            byte[] request = { 1, 1, 0, 0, 0 };
            first.AfterLoad = ctx =>
            {
                firstContext = ctx;
                firstId = ctx.ModNet.ComputeModId(first.Metadata.Guid);
                ctx.ModNet.RegisterEndpoint(first.Metadata.Guid, 1, new ShutdownRawEndpoint(() => calls++));
                ctx.ModNet.RegisterRpcHandler(first.Metadata.Guid, 1, 77, (peer, bytes) => { calls++; return Array.Empty<byte>(); });
                ctx.Commands.RegisterCommand("shutdownfence", (c, a) => { calls++; return "active"; });
                ctx.Panel.RegisterRpcAction("shutdown.fence", _ => { calls++; return new Row { ["called"] = true }; });
                ctx.Economy.RegisterMarketPriceModifier("shutdown.market", (p, g, current) => { calls++; return current + 10; });
                ctx.Events.Subscribe<WorldPausedChangedEvent>(_ => calls++);
            };
            last.AfterLoad = ctx => lastContext = ctx;
            bool LiveProviderService(IPluginContext ctx) => ctx.Services.TryGet<DependencyLifetimeService>(out var value) &&
                ReferenceEquals(value, service) && service.DisposeCount == 0;
            first.DuringStop = () => firstDI = LiveProviderService(firstContext);
            last.DuringStop = () =>
            {
                lastDI = LiveProviderService(lastContext);
                inactive = !host.PluginHost.HasEndpoint(firstId, out _);
                rawDispatched = host.PluginHost.DispatchModPacket(firstId, sender, 78, Array.Empty<byte>(), true);
                rpcDispatched = host.PluginHost.DispatchModPacket(firstId, sender, 77, request, true);
                host.ExecuteAdminCommand("shutdownfence");
                host.RunPanelRpc(new Row { ["action"] = "shutdown.fence" });
                host.Events.Publish(new WorldPausedChangedEvent());
                price = host.Economy.ApplyMarketPriceModifiers(0, 0, 100);
                try { firstContext.Commands.RegisterCommand("shutdownlate", (c, a) => "late"); }
                catch (ObjectDisposedException) { refused++; }
            };
            host.RegisterServerPluginV4(provider);
            host.RegisterServerPluginV4(first);
            host.RegisterServerPluginV4(last);
            Assert(host.PluginHost.HasEndpoint(firstId, out _) &&
                host.PluginHost.DispatchModPacket(firstId, sender, 78, Array.Empty<byte>(), true) &&
                host.PluginHost.DispatchModPacket(firstId, sender, 77, request, true) &&
                host.ExecuteAdminCommand("shutdownfence") == "active" &&
                host.RunPanelRpc(new Row { ["action"] = "shutdown.fence" }).ContainsKey("called") &&
                host.Economy.ApplyMarketPriceModifiers(0, 0, 100) == 110 && calls == 5,
                "Normal plugin ingress is live before the real host shutdown");
            calls = 0;
        }
        Assert(inactive && !rawDispatched && !rpcDispatched && price == 100 && calls == 0 && refused == 1,
            $"Full host shutdown must fence other registrations before the first OnStop (calls={calls}, price={price}, refused={refused})");
        Assert(firstDI && lastDI && service.DisposeCount == 1 && provider.StopCount == 1 && first.StopCount == 1 && last.StopCount == 1 &&
            stops.SequenceEqual(new[] { last.Metadata.Guid, first.Metadata.Guid, provider.Metadata.Guid }),
            "Cleanup still observes the provider DI until original reverse registration order finishes");
    }

    private static void TestPluginMarketModifierReplacementLifetime()
    {
        var registry = new MarketPriceModifierRegistry();
        var original = registry.Register("replacement", (p, g, price) => price + 100);
        var replacement = registry.Register(" REPLACEMENT ", (p, g, price) => price + 10);
        Assert(registry.Count == 1 && registry.Apply(0, 0, 100) == 110, "Only the new modifier is installed");
        original.Dispose();
        original.Dispose();
        Assert(registry.Count == 1 && registry.Apply(0, 0, 100) == 110, "An old handle cannot retire the new registration");
        replacement.Dispose();
        Assert(registry.Count == 0 && registry.Apply(0, 0, 100) == 100, "The current handle still retires its own registration");
    }
}
