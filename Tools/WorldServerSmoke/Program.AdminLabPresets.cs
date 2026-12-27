using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Net;
using System.Net.Sockets;
using SailwindCoop.Server;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAdminLabPresetsCapability(string root)
    {
        var cfg = new ServerConfig { WorldId = "lab-presets-capability", Port = 0, UseRealStarterWorld = false };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), new ModApiSmokeTransport(), cfg);
        var control = (AdminWorkbenchController)typeof(WorldServerHost).GetMethod("AdminWorkbenchController",
            BindingFlags.Instance | BindingFlags.NonPublic).Invoke(host, null);
        var actor = new WorldClientSession { PlayerId = Guid.NewGuid(), IdentityPubKeyHex = new string('a',64), SessionId = 1u };
        var discover = new AdminWorkbenchRequest { RequestId = Guid.NewGuid(), Phase = AdminWorkbenchPhase.Discover };
        var live = control.Handle(actor, AdminWorkbenchRole.Owner, false, 1, 0, discover);
        Assert(!live.Actions.Contains("lab.presets"), "presets are not a LIVE capability");
        var observer = control.Handle(actor, AdminWorkbenchRole.Observer, true, 1, 0, discover);
        Assert(!observer.Actions.Contains("lab.presets"), "presets are not an observer capability");
        var lab = control.Handle(actor, AdminWorkbenchRole.Tester, true, 1, 0, discover);
        Assert(lab.Actions.Contains("lab.presets"), "certified LAB tester needs preset capability");
        actor.SupportsDedicatedCaulk = true;
        int before = host.Database.Items.Count;
        uint next = host.Database.NextItemId;
        AdminWorkbenchRequest Query(byte[] payload = null) => new AdminWorkbenchRequest {
            RequestId = Guid.NewGuid(), Phase = AdminWorkbenchPhase.Query, ActionId = AdminLabPresets.Action,
            RunId = lab.RunId, Payload = payload ?? Array.Empty<byte>() };
        Assert(control.Handle(actor, AdminWorkbenchRole.Owner, false, 1, 0, Query()).Code == AdminWorkbenchCode.Denied,
            "LIVE direct query rejected");
        Assert(control.Handle(actor, AdminWorkbenchRole.Tester, true, 1, 0, Query(new byte[] {1})).Code == AdminWorkbenchCode.Invalid,
            "caller cannot supply arbitrary preset parameters");
        var response = control.Handle(actor, AdminWorkbenchRole.Tester, true, 1, 0, Query());
        Assert(response.Code == AdminWorkbenchCode.Ok && AdminSpawnWire.TryReadListReply(response.Payload, out int total, out var rows) &&
            total == rows.Length && total <= 2 && rows.All(r => r.CanSpawn) &&
            AdminLabPresets.Find(rows, AdminLabPresets.Oakum) != null, "exact bounded qualified preset rows");
        Assert(host.Database.Items.Count == before && host.Database.NextItemId == next, "query has no allocator or item effects");
        var prepare = Query(); prepare.Phase = AdminWorkbenchPhase.Prepare; prepare.OperationId = AdminWorkbenchWire.NewOperationId(lab.RunId);
        Assert(control.Handle(actor, AdminWorkbenchRole.Tester, true, 1, 0, prepare).Code != AdminWorkbenchCode.Prepared,
            "preset endpoint has no mutation phase");
    }

    private static void TestAdminLabPresetsInputAndPreview()
    {
        string Page(params string[] actions) => AdminLabPresets.WeatherGuidePage(actions.Contains);
        Assert(Page(AdminWeatherWire.Read, AdminWeatherWire.VerifiedStorm, "env.status", "env.storm") == AdminWeatherWire.Read,
            "verified weather guide takes priority when both commands are present");
        Assert(Page("env.status", "env.storm") == "env.status", "older compatible server keeps labelled legacy guide");
        Assert(Page(AdminWeatherWire.Read) == null && Page(AdminWeatherWire.VerifiedStorm) == null &&
            Page("env.status") == null && Page("env.storm") == null,
            "a partial/read-only capability never advertises a weather test");
        var row = new AdminSpawnCatalogEntry { Key = AdminLabPresets.Oakum, Provider = "vanilla", Kind = AdminSpawnKind.Item, NativeId = NativeCaulkCatalog.OakumPrefab };
        var input = AdminLabPresets.Input(row);
        Assert(input != null && input.Key == row.Key && input.Owner == AdminSpawnOwner.Public && input.Count == 3,
            "public bounded fixed input");
        Assert(AdminLabPresets.Find(new[] { row, row }, row.Key) == null, "duplicate qualification rejected");
        row.BlockedReason = "unavailable";
        Assert(AdminLabPresets.Input(row) == null, "blocked template cannot produce input");
        row.BlockedReason = ""; row.Provider = "third.party";
        Assert(AdminLabPresets.Input(row) == null, "same key different provider rejected");
        row.Provider = "vanilla"; row.NativeId = 999;
        Assert(AdminLabPresets.Input(row) == null, "same key wrong native slot rejected");
        var preview = new AdminSpawnPreview { Key = input.Key, Owner = input.Owner, Positions = new Vector3[3] };
        Assert(AdminLabPresets.MatchesShorePreview(preview, input), "matching shore preview allowed");
        preview.VesselId = Guid.NewGuid(); preview.Generation = 1;
        Assert(!AdminLabPresets.MatchesShorePreview(preview, input), "deck preview not accepted for shore preset");
        preview.VesselId = Guid.Empty; preview.Generation = 0; preview.Owner = AdminSpawnOwner.Personal;
        Assert(!AdminLabPresets.MatchesShorePreview(preview, input), "wrong owner rejected");
        preview.Owner = AdminSpawnOwner.Public; preview.Positions = new Vector3[2];
        Assert(!AdminLabPresets.MatchesShorePreview(preview, input), "wrong quantity rejected");
        preview.Positions = new Vector3[3]; preview.Key = AdminLabPresets.Charts;
        Assert(!AdminLabPresets.MatchesShorePreview(preview, input), "wrong template rejected");
    }
    private static void TestAdminLabPresetsFreshRuns(string root)
    {
        string parent = Path.Combine(root, "lab-presets-reset");
        Directory.CreateDirectory(parent);
        var owner = IdentityCrypto.GenerateIdentity().PlayerId;
        int port;
        using (var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            port = ((IPEndPoint)socket.Client.LocalEndPoint).Port;
        (AdminLabProvision proof, Guid run) Launch()
        {
            var proof = AdminLabProvision.CreateFresh(parent, owner, port);
            DedicatedServerApp.ResolveStartupConfig(new ServerCliOptions { WorldArg=proof.Directory, BaseDir=parent, LabProvision=proof },
                out var config, out var configDir, out var worldDir, out _);
            var startup = PlayableWorldStartup.PrepareDedicated(config, configDir, worldDir, true, null);
            using var tx = new LiteNetLibWorldTransport(10, 10000);
            Assert(tx.StartAdminLabLoopback(port, 1), "reset launch uses private transport");
            using var host = startup.Open(tx, proof);
            Assert(AdminLabFence.IsLab(host.Database) && host.Database.WorldId == proof.WorldId, "fresh durable LAB identity");
            var ctl = (AdminWorkbenchController)typeof(WorldServerHost).GetMethod("AdminWorkbenchController",
                BindingFlags.Instance | BindingFlags.NonPublic).Invoke(host, null);
            var actor = new WorldClientSession { PlayerId = owner, IdentityPubKeyHex = new string('a',64), SessionId = 1u };
            var grant = ctl.Handle(actor, AdminWorkbenchRole.Owner, true, 1, 0,
                new AdminWorkbenchRequest { RequestId = Guid.NewGuid(), Phase = AdminWorkbenchPhase.Discover });
            Assert(grant.IsLab && grant.RunId != Guid.Empty, "private run grant");
            return (proof, grant.RunId);
        }
        var first = Launch();
        var old = M4FileSnapshot(first.proof.Directory);
        var next = Launch();
        Assert(first.proof.WorldId != next.proof.WorldId && first.proof.Directory != next.proof.Directory && first.run != next.run,
            "reset creates another one-launch identity and run");
        Assert(M4SameFiles(first.proof.Directory, old), "new launch does not touch the previous LAB");
        bool denied = false;
        try { DedicatedServerApp.ResolveStartupConfig(new ServerCliOptions { WorldArg = first.proof.Directory, BaseDir = parent }, out _, out _, out _, out _); }
        catch (InvalidDataException) { denied = true; }
        Assert(denied, "previous LAB cannot become ordinary world");
    }
    private static void TestAdminLabPresetsCanonicalSpawn(string root)
    {
        var cfg = new ServerConfig { WorldId = "lab-preset-canonical", Port = 0, DurableCommandWorld = true, UseRealStarterWorld = false };
        var identity = IdentityCrypto.GenerateIdentity();
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), transport, cfg);
        var position = EconomyEngine.MerchantAnchor(0);
        var player = host.Database.GetOrCreatePlayer(identity.PlayerId, "Lab operator", "");
        player.HasCompletedInitialSpawn = true; player.SupportPos = position;
        uint net = AuthenticateModClient(host, transport, 92, identity, "Lab operator", Array.Empty<ModRegistrationRecord>(), out bool rejected);
        Assert(!rejected, "canonical spawn fixture admitted");
        var actor = host.Sessions.ByNetId[net]; actor.SupportsDedicatedCaulk = true;
        player.HasCompletedInitialSpawn = true;
        SendModWireMsg(host, 92, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
        host.Tick(host.ClockMs + 500L);
        var control = (AdminWorkbenchController)typeof(WorldServerHost).GetMethod("AdminWorkbenchController",
            BindingFlags.Instance | BindingFlags.NonPublic).Invoke(host, null);
        var grant = control.Handle(actor, AdminWorkbenchRole.Owner, true, 1, 0,
            new AdminWorkbenchRequest { RequestId = Guid.NewGuid(), Phase = AdminWorkbenchPhase.Discover });
        var listing = control.Handle(actor, AdminWorkbenchRole.Owner, true, 1, 0,
            new AdminWorkbenchRequest { RequestId = Guid.NewGuid(), ActionId = AdminLabPresets.Action,
                RunId = grant.RunId, Phase = AdminWorkbenchPhase.Query });
        Assert(listing.Code == AdminWorkbenchCode.Ok && AdminSpawnWire.TryReadListReply(listing.Payload, out _, out _), "server lists setup");
        AdminSpawnWire.TryReadListReply(listing.Payload, out _, out var rows);
        var input = AdminLabPresets.Input(AdminLabPresets.Find(rows, AdminLabPresets.Oakum));
        Assert(input != null, "qualified input");
        int before = host.Database.Items.Count;
        var req = new AdminWorkbenchRequest { RequestId = Guid.NewGuid(), ActionId = AdminSpawnWire.Spawn,
            RunId = grant.RunId, OperationId = AdminWorkbenchWire.NewOperationId(grant.RunId), Phase = AdminWorkbenchPhase.Prepare,
            Payload = AdminSpawnWire.EncodeSpawn(input) };
        var prepared = control.Handle(actor, AdminWorkbenchRole.Owner, true, 1, 0, req);
        Assert(prepared.Code == AdminWorkbenchCode.Prepared && AdminSpawnWire.TryReadPreview(prepared.Payload, out var preview) &&
            AdminLabPresets.MatchesShorePreview(preview, input) && host.Database.Items.Count == before, "canonical read-only preview");
        req.RequestId = Guid.NewGuid(); req.Phase = AdminWorkbenchPhase.Apply; req.PreviewId = prepared.PreviewId; req.Payload = Array.Empty<byte>();
        var applied = control.Handle(actor, AdminWorkbenchRole.Owner, true, 1, 0, req);
        Assert(applied.Code == AdminWorkbenchCode.Applied && AdminSpawnWire.TryReadIds(applied.Payload, out var ids) && ids.Length == 3 &&
            ids.All(id => host.Database.Items[id].AccessMode == ItemAccessMode.Public && host.Database.Items[id].OwnerPlayerId == Guid.Empty &&
                host.Database.Items[id].VesselId == Guid.Empty && host.Database.Items[id].PrefabIndex == NativeCaulkCatalog.OakumPrefab) &&
            host.Database.Items.Count == before + 3, "canonical commit creates exactly three public shore items");
        req.RequestId = Guid.NewGuid();
        Assert(control.Handle(actor, AdminWorkbenchRole.Owner, true, 1, 0, req).Code == AdminWorkbenchCode.Applied &&
            host.Database.Items.Count == before + 3, "same technical receipt does not create duplicates");
    }
}
