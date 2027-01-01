using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Server.Contracts;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private sealed class DependencyLifetimeService : IDisposable
    {
        public int DisposeCount;
        public void Dispose() => DisposeCount++;
    }

    private sealed class DependencyLifetimePlugin : ServerPluginBase
    {
        public override PluginMetadata Metadata { get; }
        private readonly List<string> _stops;
        private readonly DependencyLifetimeService _service;
        private readonly string _faultCommand;
        private readonly bool _failStart;
        private readonly bool _failLoad;
        public int StopCount;
        public Action<IPluginContext> AfterLoad;
        public Action DuringStop;
        public DependencyLifetimePlugin(string guid, List<string> stops, PluginDependencySpec[] deps = null,
            DependencyLifetimeService service = null, string faultCommand = null, bool failStart = false, bool failLoad = false)
        {
            Metadata = new PluginMetadata { Guid = guid, DisplayName = guid, Version = "1.0.0",
                RequestedPermissions = PluginPermission.All, Dependencies = deps ?? Array.Empty<PluginDependencySpec>() };
            _stops = stops;
            _service = service;
            _faultCommand = faultCommand;
            _failStart = failStart;
            _failLoad = failLoad;
        }
        public override void OnLoad(IPluginContext ctx)
        {
            if (_service != null) ctx.Services.Register(_service);
            if (_failLoad) throw new InvalidOperationException("intentional load fault");
            AfterLoad?.Invoke(ctx);
            if (_faultCommand != null)
                ctx.Commands.RegisterCommand(_faultCommand, (c, a) => throw new InvalidOperationException("intentional fault"));
        }
        public override void OnStart(IPluginContext ctx)
        {
            if (_failStart) throw new InvalidOperationException("intentional start fault");
        }
        public override void OnStop()
        {
            StopCount++;
            _stops.Add(Metadata.Guid);
            DuringStop?.Invoke();
        }
    }

    private static void TestPluginRequiredDependencyFaultLifecycle(string tempRoot)
    {
        var stops = new List<string>();
        var service = new DependencyLifetimeService();
        var provider = new DependencyLifetimePlugin("com.smoke.dep.provider", stops, service: service, faultCommand: "depboom");
        var required = new DependencyLifetimePlugin("com.smoke.dep.required", stops,
            new[] { new PluginDependencySpec { Guid = provider.Metadata.Guid } });
        var transitive = new DependencyLifetimePlugin("com.smoke.dep.transitive", stops,
            new[] { new PluginDependencySpec { Guid = required.Metadata.Guid } });
        var optional = new DependencyLifetimePlugin("com.smoke.dep.optional", stops,
            new[] { new PluginDependencySpec { Guid = provider.Metadata.Guid, Optional = true } });
        var failStart = new DependencyLifetimePlugin("com.smoke.dep.startfail", stops, failStart: true);
        var failLoad = new DependencyLifetimePlugin("com.smoke.dep.loadfail", stops, failLoad: true);
        using (var host = new WorldServerHost(Path.Combine(tempRoot, "dependency-lifetime"), new NullTransport(), new ServerConfig { WorldId = "dependency-lifetime" }))
        {
            bool loadFailed = false;
            try { host.RegisterServerPluginV4(failLoad); }
            catch (InvalidOperationException) { loadFailed = true; }
            Assert(loadFailed && failLoad.StopCount == 1, "Partial OnLoad must receive one cleanup callback");
            stops.Clear();
            int providerEvents = 0, optionalEvents = 0;
            provider.AfterLoad = ctx => ctx.Events.Subscribe<WorldPausedChangedEvent>(_ => providerEvents++);
            optional.AfterLoad = ctx => ctx.Events.Subscribe<WorldPausedChangedEvent>(_ => optionalEvents++);
            required.DuringStop = () => host.Events.Publish(new WorldPausedChangedEvent());
            host.RegisterServerPluginV4(provider);
            host.RegisterServerPluginV4(required);
            host.RegisterServerPluginV4(transitive);
            host.RegisterServerPluginV4(optional);
            host.RegisterServerPluginV4(failStart, startImmediately: false);
            host.StartPendingV4Plugins();
            // Silence circuit breaker output through the normal command path (all on the server thread).
            for (int i = 0; i <= PluginFaultGuard.DefaultMaxErrorsPerWindow; i++) host.ExecuteAdminCommand("depboom");
            Assert(!host.IsV4Started(provider) && !host.IsV4Started(required) && !host.IsV4Started(transitive),
                "Suspending a provider must stop its required transitive dependents");
            Assert(host.IsV4Started(optional) && !host.IsV4Started(failStart), "Optional plugins must remain active; failed start must be inactive");
            Assert(stops.Count == 4 && stops[0] == failStart.Metadata.Guid && stops[1] == transitive.Metadata.Guid &&
                stops[2] == required.Metadata.Guid && stops[3] == provider.Metadata.Guid, "Cleanup must be exactly once in reverse dependency order");
            Assert(service.DisposeCount == 1, "Provider service must be disposed once after dependent cleanup");
            Assert(providerEvents == 0 && optionalEvents == 1, "A cascading teardown must not run a suspended provider callback during dependent OnStop");
            host.StartPendingV4Plugins();
            Assert(stops.Count == 4, "Starting pending plugins twice must not repeat cleanup");
        }
        Assert(provider.StopCount == 1 && required.StopCount == 1 && transitive.StopCount == 1 &&
            optional.StopCount == 1 && failStart.StopCount == 1 && failLoad.StopCount == 1 && service.DisposeCount == 1,
            "Server shutdown must not repeat cleanup of suspended plugins");
    }

    private static void ScheduleAllPluginJobs(ISchedulerContract scheduler, Action callback)
    {
        Assert(scheduler.EnqueueMainThread(callback), "A live registration must accept main-thread work");
        scheduler.RunAfter(1, callback);
        scheduler.RunEvery(15, callback);
        scheduler.RunEvery(15, _ => callback());
    }

    private static int CountDisposedTimerRejections(ISchedulerContract scheduler, Action callback)
    {
        int count = 0;
        try { scheduler.RunAfter(1, callback); } catch (ObjectDisposedException) { count++; }
        try { scheduler.RunEvery(15, callback); } catch (ObjectDisposedException) { count++; }
        try { scheduler.RunEvery(15, _ => callback()); } catch (ObjectDisposedException) { count++; }
        return count;
    }

    private static void TestPluginSchedulerCascade(string tempRoot)
    {
        var stops = new List<string>();
        var provider = new DependencyLifetimePlugin("com.smoke.scheduler.provider", stops, faultCommand: "schedulerboom");
        var required = new DependencyLifetimePlugin("com.smoke.scheduler.required", stops,
            new[] { new PluginDependencySpec { Guid = provider.Metadata.Guid } });
        var optional = new DependencyLifetimePlugin("com.smoke.scheduler.optional", stops,
            new[] { new PluginDependencySpec { Guid = provider.Metadata.Guid, Optional = true } });
        using (var host = new WorldServerHost(Path.Combine(tempRoot, "scheduler-cascade"), new NullTransport(), new ServerConfig { WorldId = "scheduler-cascade" }))
        {
            host.Scheduler.Pump(100);
            int stoppedCalls = 0, optionalCalls = 0, nativeCalls = 0, rejectedDuringStop = 0;
            ISchedulerContract providerScheduler = null, requiredScheduler = null;
            provider.AfterLoad = ctx => ScheduleAllPluginJobs(providerScheduler = ctx.Scheduler, () => stoppedCalls++);
            required.AfterLoad = ctx => ScheduleAllPluginJobs(requiredScheduler = ctx.Scheduler, () => stoppedCalls++);
            optional.AfterLoad = ctx => ScheduleAllPluginJobs(ctx.Scheduler, () => optionalCalls++);
            required.DuringStop = () =>
            {
                // A provider is already stopping while its consumer can still run synchronous cleanup.
                rejectedDuringStop = CountDisposedTimerRejections(providerScheduler, () => stoppedCalls++);
                host.Scheduler.Pump(120);
            };
            host.RegisterServerPluginV4(provider);
            host.RegisterServerPluginV4(required);
            host.RegisterServerPluginV4(optional);
            host.Scheduler.RunAfter(1, () => nativeCalls++);
            for (int i = 0; i <= PluginFaultGuard.DefaultMaxErrorsPerWindow; i++) host.ExecuteAdminCommand("schedulerboom");
            int rejectedAfterStop = CountDisposedTimerRejections(requiredScheduler, () => stoppedCalls++);
            bool queuedAfterStop = System.Threading.Tasks.Task.Run(() => requiredScheduler.EnqueueMainThread(() => stoppedCalls++)).GetAwaiter().GetResult();
            host.Scheduler.Pump(140);
            Assert(stops.Count == 2 && stops[0] == required.Metadata.Guid && stops[1] == provider.Metadata.Guid &&
                host.IsV4Started(optional), "Required consumer must stop first and its optional neighbour must remain active");
            Assert(rejectedDuringStop == 3 && rejectedAfterStop == 3 && !queuedAfterStop && stoppedCalls == 0,
                $"Revoked scheduler dispatched work: timers rejected during/after stop={rejectedDuringStop}/{rejectedAfterStop}, enqueue={queuedAfterStop}, calls={stoppedCalls}");
            Assert(optionalCalls == 6 && nativeCalls == 1, "Revoking one registration must not affect other plugins or native timers");
        }
    }

    private static void TestPluginSchedulerReregistration(string tempRoot)
    {
        var stops = new List<string>();
        const string guid = "com.smoke.scheduler.reuse";
        using (var host = new WorldServerHost(Path.Combine(tempRoot, "scheduler-reregistration"), new NullTransport(), new ServerConfig { WorldId = "scheduler-reregistration" }))
        {
            host.Scheduler.Pump(100);
            ISchedulerContract old = null;
            int oldCalls = 0, newCalls = 0;
            var first = new DependencyLifetimePlugin(guid, stops, failStart: true);
            first.AfterLoad = ctx => ScheduleAllPluginJobs(old = ctx.Scheduler, () => oldCalls++);
            bool failed = false;
            try { host.RegisterServerPluginV4(first); } catch (InvalidOperationException) { failed = true; }
            Assert(failed && first.StopCount == 1, "Incomplete first registration must be torn down");
            var replacement = new DependencyLifetimePlugin(guid, stops);
            replacement.AfterLoad = ctx => ScheduleAllPluginJobs(ctx.Scheduler, () => newCalls++);
            host.RegisterServerPluginV4(replacement);
            int rejected = CountDisposedTimerRejections(old, () => oldCalls++);
            bool queued = System.Threading.Tasks.Task.Run(() => old.EnqueueMainThread(() => oldCalls++)).GetAwaiter().GetResult();
            host.Scheduler.Pump(120);
            Assert(rejected == 3 && !queued && oldCalls == 0 && newCalls == 4,
                $"A GUID is not a registration: old rejected={rejected}, queued={queued}, old callbacks={oldCalls}, replacement callbacks={newCalls}");
        }
    }

    private static void TestPluginDiLoadContexts(string tempRoot)
    {
        string root = Path.Combine(tempRoot, "plugin-di-contexts");
        string plugins = Path.Combine(root, "server_plugins");
        Directory.CreateDirectory(plugins);
        string fixtureDir = Path.Combine(AppContext.BaseDirectory, "PluginServiceFixtures");
        foreach (string file in new[] { "FixturePluginConsumer.dll", "FixturePluginConsumer.deps.json", "FixturePluginProvider.dll", "FixturePluginProvider.deps.json", "FixtureSharedContracts.dll" })
            File.Copy(Path.Combine(fixtureDir, file), Path.Combine(plugins, file));
        var logs = new List<string>();
        using (var host = new WorldServerHost(Path.Combine(root, "world"), new NullTransport(), new ServerConfig { WorldId = "plugin-di-contexts", EnableServerPlugins = true }))
        using (var loader = new SailwindCoop.Server.ServerPluginLoader())
        {
            host.LogSink = logs.Add;
            Assert(loader.LoadFromConfig(host, root, logs.Add) == 3, "All three real external fixture plugins must start");
            Assert(host.ExecuteAdminCommand("fixturesame") == "fixture-banner", "A co-packaged consumer must resolve the provider's shared type");
            Assert(host.ExecuteAdminCommand("fixtureseparate") == "missing", "A separately loaded private dependency must not be shared implicitly");
            int diagnosticCount = logs.FindAll(s => s.Contains("service type identity mismatch") && s.Contains("com.smoke.fixture.consumer") && s.Contains("Fixture.Shared.IBanner")).Count;
            Assert(diagnosticCount == 1, "The unsupported cross-ALC lookup must report one precise diagnostic, not silently return missing or spam logs");
        }
    }

    private interface IEqualDisposableFirst { }
    private interface IEqualDisposableSecond { }
    private sealed class EqualDisposable : IEqualDisposableFirst, IEqualDisposableSecond, IDisposable
    {
        public int Count;
        public override bool Equals(object obj) => obj is EqualDisposable;
        public override int GetHashCode() => 0;
        public void Dispose() => Count++;
    }

    private static void TestPluginDuplicateServiceRegistration()
    {
        var serviceA = new DependencyLifetimeService();
        var serviceB = new DependencyLifetimeService();
        using (var registry = new ServiceContainer())
        {
            registry.Register(serviceA, "owner-a");
            registry.Register(serviceA, "owner-a"); // idempotent same object and owner
            bool deniedOtherOwner = false, deniedReplacement = false;
            try { registry.Register(serviceB, "owner-b"); }
            catch (InvalidOperationException) { deniedOtherOwner = true; }
            try { registry.Register(serviceB, "owner-a"); }
            catch (InvalidOperationException) { deniedReplacement = true; }
            Assert(deniedOtherOwner && deniedReplacement, "Register must not silently replace an existing plugin-owned singleton");
            registry.UnregisterOwner("owner-b");
            Assert(registry.TryGet<DependencyLifetimeService>(out var value) && ReferenceEquals(value, serviceA), "Unrelated owner teardown must not evict the original service");
            registry.UnregisterOwner("owner-a");
            Assert(!registry.TryGet<DependencyLifetimeService>(out _) && serviceA.DisposeCount == 1, "Original ownership must remain intact");
        }
        Assert(serviceA.DisposeCount == 1 && serviceB.DisposeCount == 0, "The registry must never own a rejected instance");
        var first = new EqualDisposable();
        var second = new EqualDisposable();
        using (var registry = new ServiceContainer())
        {
            registry.Register<IEqualDisposableFirst>(first, "first");
            registry.Register<IEqualDisposableSecond>(second, "second");
            registry.UnregisterOwner("second");
            Assert(first.Count == 0 && second.Count == 1, "Value-equal singleton instances must have independent lifetimes");
        }
        Assert(first.Count == 1 && second.Count == 1, "Each distinct disposable reference must be freed exactly once");
    }
}
