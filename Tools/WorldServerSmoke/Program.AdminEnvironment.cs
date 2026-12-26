using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using SailwindCoop.Server;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunAdminEnvironmentTests(string root)
    {
        Test("Admin workbench environment/calendar preview rejects invalid or stale clock", () => TestAdminCalendar(root));
        Test("Admin workbench environment/storm remains pending and binds leader scope", () => TestAdminStorm(root));
        Test("Admin workbench environment/diagnostics snapshots and bounded redacted marks", () => TestAdminDiagnostics(root));
        Test("Admin workbench environment/LAB proof creates only a fresh private destination", () => TestAdminLabProof(root));
        Test("Admin workbench environment/LAB recipe stops on failure and reports partial", () => TestAdminLabRecipe(root));
        Test("Admin workbench environment/LAB launch binds private transport, ordinary host fails closed", () => TestAdminLabLaunch(root));
    }

    private static AdminWorkbenchRegistry EnvRegistry(WorldServerHost host)
    {
        var registry = new AdminWorkbenchRegistry();
        typeof(WorldServerHost).GetMethod("RegisterAdminEnvironment", BindingFlags.NonPublic | BindingFlags.Instance)
            .Invoke(host, new object[] { registry });
        return registry;
    }

    private static AdminWorkbenchRequest EnvReq(string name, byte[] payload = null) =>
        new AdminWorkbenchRequest { ActionId = name, Payload = payload ?? Array.Empty<byte>() };

    private static WorldServerHost EnvHost(string root, string suffix, ModApiSmokeTransport transport, out WorldClientSession admin)
    {
        var identity = IdentityCrypto.GenerateIdentity();
        var cfg = new ServerConfig { WorldId = "admin-env-" + suffix, Port = 0, UseRealStarterWorld = false, ShareMods = false };
        cfg.AdminIds.Add(identity.PlayerId.ToString("N"));
        var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), transport, cfg);
        var position = EconomyEngine.MerchantAnchor(0);
        var player = host.Database.GetOrCreatePlayer(identity.PlayerId, "SecretNameVisibleOnlyToOperators", "");
        player.SupportKind = SupportAnchorKind.Shore;
        player.SupportPos = position;
        uint net = AuthenticateModClient(host, transport, 91, identity, "SecretNameVisibleOnlyToOperators", Array.Empty<ModRegistrationRecord>(), out bool rejected);
        Assert(!rejected, "test admin admitted");
        SendModWireMsg(host, 91, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
        host.Tick(host.ClockMs + 2000L);
        admin = host.SessionsByIdInternal[91];
        return host;
    }

    private static void TestAdminCalendar(string root)
    {
        var transport = new ModApiSmokeTransport();
        using var host = EnvHost(root, "clock", transport, out var admin);
        var registry = EnvRegistry(host);
        var clock = registry.Entries["env.calendar"];
        var pause = registry.Entries["env.pause"];
        int day = host.Database.GameDay;
        float hour = host.Database.TimeOfDay;
        var status = registry.Entries["env.status"].Query(admin, EnvReq("env.status"));
        Assert(AdminEnvironmentWire.TryReadEnvironment(status.Payload, out var snapshot) && snapshot.Day == day && snapshot.Hour == hour && !snapshot.Paused, "typed environment state round trip");
        Assert(!AdminEnvironmentWire.TryReadEnvironment(status.Payload.Take(status.Payload.Length - 1).ToArray(), out _), "truncated environment rejected");
        var target = EnvReq("env.calendar", AdminEnvironmentWire.Calendar(day + 1, 12f));
        Assert(clock.Prepare(admin, target).Reply.Code != AdminWorkbenchCode.Prepared, "running clock cannot prepare a jump");
        Assert(host.Database.GameDay == day && host.Database.TimeOfDay == hour, "preview never writes clock");
        var stop = EnvReq("env.pause", new byte[] { 1 });
        var preview = pause.Prepare(admin, stop);
        Assert(preview.Reply.Code == AdminWorkbenchCode.Prepared && !host.IsPaused, "pause is previewed, not applied");
        Assert(pause.Apply(admin, stop, preview.State).Code == AdminWorkbenchCode.Applied && host.IsPaused, "pause uses server state");
        foreach (var bad in new[] {
            AdminEnvironmentWire.Calendar(day + 1, float.NaN), AdminEnvironmentWire.Calendar(day + 1, 24),
            AdminEnvironmentWire.Calendar(0, 0), AdminEnvironmentWire.Calendar(day + 366, hour),
            AdminEnvironmentWire.Calendar(day - 1, 23), new byte[] { 0 } })
            Assert(clock.Prepare(admin, EnvReq("env.calendar", bad)).Reply.Code != AdminWorkbenchCode.Prepared, "invalid calendar not prepared");
        preview = clock.Prepare(admin, target);
        Assert(preview.Reply.Code == AdminWorkbenchCode.Prepared && host.Database.GameDay == day, "valid calendar preview side-effect free");
        host.ExecuteAdminCommand("pause off");
        Assert(clock.Apply(admin, target, preview.State).Code == AdminWorkbenchCode.Conflict && host.Database.GameDay == day, "unpause invalidates clock intent");
        host.ExecuteAdminCommand("pause on");
        preview = clock.Prepare(admin, target);
        transport.Sent.Clear();
        var result = clock.Apply(admin, target, preview.State);
        Assert(result.Code == AdminWorkbenchCode.Applied && host.Database.GameDay == day + 1 && host.Database.TimeOfDay == 12f, "apply reaches exact absolute target");
        Assert(transport.Sent.Any(p => p.Msg is WorldClockStateMsg), "clock broadcast published");
        Assert(clock.Apply(admin, target, preview.State).Code == AdminWorkbenchCode.Conflict, "stale apply can't repeat a jump");
    }

    private static void TestAdminStorm(string root)
    {
        var transport = new ModApiSmokeTransport();
        using var host = EnvHost(root, "storm", transport, out var admin);
        var storm = EnvRegistry(host).Entries["env.storm"];
        var req = EnvReq("env.storm");
        Assert(storm.Prepare(admin, req).Reply.Code != AdminWorkbenchCode.Prepared, "mixed-version leader cannot receive scoped storm");
        admin.SupportsAdminWorkbenchV1 = true;
        var preview = storm.Prepare(admin, req);
        Assert(preview.Reply.Code == AdminWorkbenchCode.Prepared, "storm in active scope has preview");
        var bubble = host.Clusterer.CurrentBubbles[admin.Routing.BubbleId];
        bubble.BubbleEpoch++;
        transport.Sent.Clear();
        Assert(storm.Apply(admin, req, preview.State).Code == AdminWorkbenchCode.Conflict &&
            !transport.Sent.Any(p => p.Msg is WorldAdminEnvelopeMsg), "changed scope never sends storm");
        bubble.BubbleEpoch--;
        preview = storm.Prepare(admin, req);
        var result = storm.Apply(admin, req, preview.State);
        Assert(result.Code == AdminWorkbenchCode.Pending && transport.Sent.Count(p => p.Msg is WorldAdminEnvelopeMsg msg &&
            msg.SubType == (ushort)WorldAdminSubType.DebugForceStorm) == 1, "storm forwarded exactly once and not declared applied");
        var directive = transport.Sent.Select(p => p.Msg).OfType<WorldAdminEnvelopeMsg>().Single(m => m.SubType == (ushort)WorldAdminSubType.DebugForceStorm);
        Assert(directive.Payload.Length == 20 && AdminEnvironmentWire.MatchesScopedStorm(directive.Payload, bubble.BubbleId, bubble.BubbleEpoch, true), "typed storm carries validated scope");
        Assert(!AdminEnvironmentWire.MatchesScopedStorm(directive.Payload, bubble.BubbleId, bubble.BubbleEpoch + 1, true) &&
            !AdminEnvironmentWire.MatchesScopedStorm(directive.Payload, bubble.BubbleId, bubble.BubbleEpoch, false), "late packet or departed leader cannot apply the directive");
        host.ExecuteAdminCommand("pause on");
        Assert(storm.Prepare(admin, req).Reply.Code != AdminWorkbenchCode.Prepared, "paused storm cannot promise a projected update");
        Assert(storm.Status(admin, req).Code == AdminWorkbenchCode.Unknown, "no client acknowledgement is not proof of effect");
    }

    private static void TestAdminDiagnostics(string root)
    {
        var transport = new ModApiSmokeTransport();
        using var host = EnvHost(root, "diag", transport, out var admin);
        var registry = EnvRegistry(host);
        var snapshot = registry.Entries["diag.snapshot"];
        var mark = registry.Entries["diag.mark"];
        var req = EnvReq("diag.mark", new byte[] { 1 });
        Assert(mark.Prepare(admin, EnvReq("diag.mark", new byte[] { 255 })).Reply.Code == AdminWorkbenchCode.Invalid, "unregistered mark rejected");
        Assert(mark.Prepare(admin, EnvReq("diag.mark", System.Text.Encoding.UTF8.GetBytes("private message here"))).Reply.Code == AdminWorkbenchCode.Invalid, "free text rejected");
        for (int i = 0; i < 80; i++)
        {
            var p = mark.Prepare(admin, req);
            Assert(p.Reply.Code == AdminWorkbenchCode.Prepared && mark.Apply(admin, req, p.State).Code == AdminWorkbenchCode.Applied, "bounded mark");
        }
        var result = snapshot.Query(admin, EnvReq("diag.snapshot"));
        Assert(result.Code == AdminWorkbenchCode.Ok && AdminEnvironmentWire.TryReadDiagnostic(result.Payload, out var d), "typed snapshot");
        AdminEnvironmentWire.TryReadDiagnostic(result.Payload, out var data);
        Assert(data.Playing == 1 && data.Bubbles == 1 && data.Marks.Count == 16 &&
            data.Marks[0].Sequence > 1, "aggregate counts and last 16 marks only");
        Assert(!System.Text.Encoding.UTF8.GetString(result.Payload).Contains("SecretNameVisibleOnlyToOperators") &&
            !result.Message.Contains("SecretNameVisibleOnlyToOperators"), "peer name never enters diagnostics");
        Assert(snapshot.Query(admin, EnvReq("diag.snapshot", new byte[] { 1 })).Code == AdminWorkbenchCode.Invalid, "typed request rejects extra bytes");
    }

    private static void TestAdminLabRecipe(string root)
    {
        var transport = new ModApiSmokeTransport();
        using var host = EnvHost(root, "recipe", transport, out var admin);
        var recipe = EnvRegistry(host).Entries["diag.recipe"];
        Assert(recipe.LabOnly, "recipe must never be permitted in ordinary LIVE world");
        Assert(recipe.Prepare(admin, EnvReq("diag.recipe", new byte[] { 250 })).Reply.Code == AdminWorkbenchCode.Invalid, "unregistered steps rejected");
        Assert(recipe.Prepare(admin, EnvReq("diag.recipe", new byte[9])).Reply.Code == AdminWorkbenchCode.Invalid, "unbounded recipe rejected");
        var req = EnvReq("diag.recipe", new byte[] { 1, 4, 2 }); // Pause, AssertRunning, Resume (must not run).
        var p = recipe.Prepare(admin, req);
        Assert(p.Reply.Code == AdminWorkbenchCode.Prepared && !host.IsPaused, "recipe preview does not apply");
        var result = recipe.Apply(admin, req, p.State);
        Assert(result.Code == AdminWorkbenchCode.Partial && host.IsPaused && result.Message.Contains("1 of 3"), "failed assertion stops future steps, retains completed pause");
        var recovery = EnvReq("diag.recipe", new byte[] { 5, 2, 4 }); // Mark reproduction, Resume, AssertRunning.
        p = recipe.Prepare(admin, recovery);
        result = recipe.Apply(admin, recovery, p.State);
        Assert(result.Code == AdminWorkbenchCode.Applied && !host.IsPaused && result.Message.Contains("3 of 3"), "supported recipe succeeds and reports every step");
    }
    private static void TestAdminLabLaunch(string root)
    {
        string parent = Path.Combine(root, "lab-launch");
        Directory.CreateDirectory(parent);
        int port;
        using (var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            port = ((IPEndPoint)socket.Client.LocalEndPoint).Port;
        var owner = Guid.NewGuid(); var guest = Guid.NewGuid();
        var proof = AdminLabProvision.CreateFresh(parent, owner, port, new[] { guest });
        var ordinary = new ServerCliOptions { WorldArg = proof.Directory, BaseDir = parent };
        bool denied = false;
        try { DedicatedServerApp.ResolveStartupConfig(ordinary, out _, out _, out _, out _); }
        catch (InvalidDataException) { denied = true; }
        Assert(denied, "ordinary startup cannot reopen LAB even before initialization");
        ordinary.LabProvision = proof;
        var cfg = DedicatedServerApp.ResolveStartupConfig(ordinary, out var config, out var configDir, out var worldDir, out _);
        Assert(proof.MatchesConfig(cfg) && worldDir == proof.Directory && cfg.WhitelistIds.Count == 2, "fresh LAB selects exact private config and principals");
        var startup = PlayableWorldStartup.PrepareDedicated(config, configDir, worldDir, true, null);
        using var tx = new LiteNetLibWorldTransport(10, 10000);
        Assert(tx.StartAdminLabLoopback(port, 2), "bind actual loopback-only transport");
        using var host = startup.Open(tx);
        bool IsLab() => (bool)typeof(WorldServerHost).GetMethod("WorkbenchLabActive", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(host, null);
        Assert(!IsLab(), "ordinary host is not LAB before explicit proof");
        Assert(host.EnableAdminLab(proof) && IsLab(), "actual fresh world plus exact transport enables LAB, only for this process");
        Assert(!host.EnableAdminLab(proof), "one-launch witness cannot be installed twice");
        host.Config.WhitelistIds.Clear();
        Assert(!IsLab(), "changed access policy invalidates LAB");
        Assert(!Directory.Exists(Path.Combine(parent, "generations")) && !File.Exists(Path.Combine(parent, "current.manifest")),
            "no parent world is created or modified");
    }
    private static void TestAdminLabProof(string root)
    {
        string parent = Path.Combine(root, "lab-proof");
        Directory.CreateDirectory(parent);
        string sentinel = Path.Combine(parent, "existing.txt");
        File.WriteAllText(sentinel, "original");
        var owner = Guid.NewGuid();
        var proof = AdminLabProvision.CreateFresh(parent, owner, 17782);
        Assert(Directory.Exists(proof.Directory) && proof.Directory != parent &&
            Path.GetDirectoryName(proof.Directory) == Path.GetFullPath(parent), "fresh disposable sibling does not reuse selected parent");
        Assert(File.ReadAllText(sentinel) == "original" && proof.Owner == owner &&
            AdminLabProvision.HasMarker(proof.Directory), "original parent unchanged; exact owner witness");
        bool rejected = false;
        try { AdminLabProvision.CreateFresh(proof.Directory, owner, 17782); } catch (IOException) { rejected = true; }
        Assert(rejected, "nested LAB under prior LAB refused");
        Assert(proof.Matches(proof.Directory, proof.WorldId, owner) &&
            !proof.Matches(parent, proof.WorldId, owner) &&
            !proof.Matches(proof.Directory, Guid.NewGuid().ToString("N"), owner) &&
            !proof.Matches(proof.Directory, proof.WorldId, Guid.NewGuid()), "proof binds directory, world, owner");
        File.WriteAllText(Path.Combine(proof.Directory, AdminLabProvision.MarkerName), "replaced");
        Assert(!proof.Matches(proof.Directory, proof.WorldId, owner), "mutated marker invalidates proof");
    }
}
