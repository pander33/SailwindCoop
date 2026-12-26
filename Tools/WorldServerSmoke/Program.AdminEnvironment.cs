using System;
using System.IO;
using System.Linq;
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
        Assert(proof.Matches(proof.Directory, proof.WorldId, owner) &&
            !proof.Matches(parent, proof.WorldId, owner) &&
            !proof.Matches(proof.Directory, Guid.NewGuid().ToString("N"), owner) &&
            !proof.Matches(proof.Directory, proof.WorldId, Guid.NewGuid()), "proof binds directory, world, owner");
        File.WriteAllText(Path.Combine(proof.Directory, AdminLabProvision.MarkerName), "replaced");
        Assert(!proof.Matches(proof.Directory, proof.WorldId, owner), "mutated marker invalidates proof");
    }
}
