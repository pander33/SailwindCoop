using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using SailwindCoop.Server;
using System.Reflection;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunAdminEnvironmentTests(string root)
    {
        Test("Admin workbench environment/calendar preview rejects invalid or stale clock", () => TestAdminCalendar(root));
        Test("Admin workbench environment/weather scoped current data", () => TestAdminWeatherV2(root));
        Test("Admin workbench environment/weather observation reader matches gameplay payload", TestAdminWeatherStormObservation);
        Test("Admin workbench environment/weather native acknowledgement UDP", () => TestAdminWeatherAckUdp(root));
        Test("Admin workbench environment/storm remains pending and binds leader scope", () => TestAdminStorm(root));
        Test("Admin workbench environment/diagnostics snapshots and bounded redacted marks", () => TestAdminDiagnostics(root));
        Test("Admin workbench environment/LAB proof creates only a fresh private destination", () => TestAdminLabProof(root));
        Test("Admin workbench environment/LAB recipe stops on failure and reports partial", () => TestAdminLabRecipe(root));
        Test("Admin workbench environment/LAB launch binds private transport, ordinary host fails closed", () => TestAdminLabLaunch(root));
        Test("Admin workbench environment/LAB durable provenance refuses backup restore and exports without loose marker", () => TestAdminLabExportFences(root));
        Test("Admin workbench environment/LAB corrupt durable marker closes admission and reports final save failure", () => TestAdminLabCorruptMarker(root));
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

    private static void TestAdminWeatherStormObservation()
    {
        byte[] Body(StormStateMsg msg)
        { var w=new NetDataWriter(); msg.Serialize(w); return w.CopyData(); }
        StormStateMsg Frame(int n)=>new StormStateMsg { Tick=42,Revision=3,BetterStormEnabled=5,
            Pos=Enumerable.Range(0,n).Select(i=>new Vector3(i,-i,i)).ToArray(),
            Active=Enumerable.Range(0,n).Select(i=>i%2==0).ToArray(),
            Distance=123.25f,TotemAttraction=2.5f };
        foreach(int n in new[]{0,1,255})
        {
            byte[] data=Body(Frame(n));
            // Include a nonzero offset and trailing bytes outside the selected
            // segment, exactly as the network route supplies the packet body.
            var packet=new byte[data.Length+6];
            Buffer.BlockCopy(data,0,packet,3,data.Length);
            var expected=Protocol.ReadBody(MsgType.StormState,new NetDataReader(packet,3,3+data.Length)) as StormStateMsg;
            Assert(expected!=null &&
                AdminWeatherWire.TryReadStormObservation(new ArraySegment<byte>(packet,3,data.Length),out var actual) &&
                actual.Count==expected.Pos.Length && actual.Active==expected.Active.Count(v=>v) &&
                actual.Distance==expected.Distance && actual.Tick==expected.Tick,
                "bounded observation matches gameplay decoder for "+n+" storms");
        }
        byte[] sample=Body(Frame(3));
        for(int i=0;i<sample.Length;i++)
            Assert(!AdminWeatherWire.TryReadStormObservation(new ArraySegment<byte>(sample,0,i),out _),
                "all truncated bodies rejected: "+i);
        Assert(!AdminWeatherWire.TryReadStormObservation(new ArraySegment<byte>(sample.Concat(new byte[]{1}).ToArray()),out _),
            "trailing bytes in selected body rejected");
        var bad=Frame(1);bad.Pos[0]=new Vector3(float.NaN,0,0);
        Assert(!AdminWeatherWire.TryReadStormObservation(new ArraySegment<byte>(Body(bad)),out _),"non-finite coordinate rejected");
        bad.Pos[0]=new Vector3(2000001f,0,0);
        Assert(!AdminWeatherWire.TryReadStormObservation(new ArraySegment<byte>(Body(bad)),out _),"out-of-bounds coordinate rejected");
        bad.Pos[0]=Vector3.zero;bad.Distance=float.PositiveInfinity;
        Assert(!AdminWeatherWire.TryReadStormObservation(new ArraySegment<byte>(Body(bad)),out _),"non-finite distance rejected");
        bad.Distance=10;bad.TotemAttraction=float.NaN;
        Assert(!AdminWeatherWire.TryReadStormObservation(new ArraySegment<byte>(Body(bad)),out _),"non-finite attraction rejected");
        byte[] boolBody=Body(Frame(1));boolBody[13]=2;
        var boolExpected=Protocol.ReadBody(MsgType.StormState,new NetDataReader(boolBody)) as StormStateMsg;
        Assert(boolExpected!=null && AdminWeatherWire.TryReadStormObservation(new ArraySegment<byte>(boolBody),out var nonCanonical) &&
            nonCanonical.Active==boolExpected.Active.Count(v=>v),"boolean decode semantics exactly match normal gameplay");
    }

    private static void TestAdminWeatherV2(string root)
    {
        var transport = new ModApiSmokeTransport();
        using var host = EnvHost(root, "weather-v2", transport, out var admin);
        var weather = EnvRegistry(host).Entries["env.weather"];
        Assert(AdminWeatherWire.TryDecode(weather.Query(admin,EnvReq("env.weather")).Payload,out var before) &&
            before.EnvironmentAgeMs==-1 && before.StormAgeMs==-1 && !before.VerifiedStormAvailable,
            "safe no-sample response; LIVE never offers the qualified storm write");
        Assert(weather.Query(admin,EnvReq("env.weather",new byte[]{1})).Code==AdminWorkbenchCode.Invalid,
            "no arbitrary observation payload");
        var now=host.CurrentLogicMsExternal();
        SendModWireMsg(host,91,new EnvStateMsg { Tick=now,Wind=new Vector3(3,0,4),BaseWind=new Vector3(3,0,4),
            WindRot=Quaternion.identity,HasWaves=true,WavesRot=Quaternion.identity,WavesMagnitude=1.5f,WavesInertia=.6f,
            HasCrest=true,CrestOceanTime=10,CrestCurrentMult=1.25f,HostTimeScale=1f,
            CrestSourceBubble=admin.Routing.BubbleId,CrestSourceEpoch=admin.Routing.BubbleEpoch,
            CrestSourceLeader=admin.NetId,CrestBaseId=1u,CrestActiveMask=7 });
        SendModWireMsg(host,91,new StormStateMsg {Tick=now,Pos=new[]{new Vector3(1,0,2),new Vector3(2,0,3)},
            Active=new[]{true,false},Distance=34f});
        var reply=weather.Query(admin,EnvReq("env.weather"));
        Assert(AdminWeatherWire.TryDecode(reply.Payload,out var live) && live.Bubble==admin.Routing.BubbleId &&
            live.Epoch==admin.Routing.BubbleEpoch && live.Leader==admin.NetId && live.Wind==new Vector3(3,0,4) &&
            live.EnvironmentAgeMs>=0 && live.HasWaves && live.WavesMagnitude==1.5f && live.WavesInertia==.6f &&
            live.HasCrest && live.CrestMultiplier==1.25f && live.StormAgeMs>=0 &&
            live.StormCount==2 && live.ActiveStorms==1 && live.StormDistance==34f,
            "accepted packet data is represented in current leader report");
        Assert(!AdminWeatherWire.TryDecode(reply.Payload.Take(53).ToArray(),out _),"weather reply rejects truncation");
        SendModWireMsg(host,91,new StormStateMsg {Tick=now-1,Pos=new[]{Vector3.zero},Active=new[]{false},Distance=0});
        Assert(AdminWeatherWire.TryDecode(weather.Query(admin,EnvReq("env.weather")).Payload,out live) &&
            live.ActiveStorms==1,"out-of-order storm observation cannot replace newer state");
        long futureBase=host.CurrentLogicMsExternal();
        SendModWireMsg(host,91,new StormStateMsg {Tick=futureBase+400,Pos=new[]{Vector3.zero},Active=new[]{true},Distance=52f});
        long receiveUpperBound=host.CurrentLogicMsExternal();
        host.Tick(receiveUpperBound+100);
        Assert(AdminWeatherWire.TryDecode(weather.Query(admin,EnvReq("env.weather")).Payload,out live) &&
            live.StormDistance==52f && live.StormAgeMs>=100,
            "future-dated capture may be accepted for order, but its displayed age grows from receipt time");
        SendModWireMsg(host,91,new StormStateMsg {Tick=futureBase+200,Pos=new[]{Vector3.zero},Active=new[]{false},Distance=99f});
        Assert(AdminWeatherWire.TryDecode(weather.Query(admin,EnvReq("env.weather")).Payload,out live) &&
            live.StormDistance==52f && live.ActiveStorms==1,"age clamping must not weaken producer-tick ordering");
        var bubble=host.Clusterer.CurrentBubbles[admin.Routing.BubbleId];
        // Real observation capture path with a maximal ordinary packet. Warm all
        // reflection/JIT and scope baselines before measuring the steady parser.
        var maxStorm=new StormStateMsg{Tick=host.CurrentLogicMsExternal()+450,
            Pos=Enumerable.Range(0,255).Select(i=>new Vector3(i,0,i)).ToArray(),
            Active=Enumerable.Range(0,255).Select(i=>i%2==0).ToArray(),Distance=77f,TotemAttraction=2};
        var writer=new NetDataWriter();maxStorm.Serialize(writer);
        var body=new ArraySegment<byte>(writer.CopyData());
        var capture=typeof(WorldServerHost).GetMethod("CaptureAdminWeatherStorm",BindingFlags.NonPublic|BindingFlags.Instance)
            .CreateDelegate<Action<ActiveBubble,WorldClientSession,ArraySegment<byte>>>(host);
        for(int i=0;i<32;i++)capture(bubble,admin,body);
        const int repeats=100;
        long allocated=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<repeats;i++)capture(bubble,admin,body);
        allocated=GC.GetAllocatedBytesForCurrentThread()-allocated;
        Assert(allocated<=128L*repeats,"admin weather observation must not allocate per-storm arrays; measured "+allocated+" bytes for "+repeats+" packets");
        Console.WriteLine("Synthetic admin storm observation allocation: "+allocated+" bytes / "+repeats+" max-size packets");
        Assert(AdminWeatherWire.TryDecode(weather.Query(admin,EnvReq("env.weather")).Payload,out live) &&
            live.StormCount==255 && live.ActiveStorms==128 && live.StormDistance==77f,"maximal ordinary storm payload is fully represented");
        bubble.BubbleEpoch++;
        Assert(AdminWeatherWire.TryDecode(weather.Query(admin,EnvReq("env.weather")).Payload,out live) &&
            live.EnvironmentAgeMs==-1 && live.StormAgeMs==-1,"old epoch weather is not current");
        var nonce=Guid.NewGuid();
        var directive=AdminWeatherWire.Directive(nonce,2,3,2000,new Vector3(1,2,3));
        Assert(AdminWeatherWire.TryDirective(directive.Payload,out var n,out uint b,out uint e,out long deadline,out var pos) &&
            n==nonce && b==2 && e==3 && pos==new Vector3(1,2,3),"fixed-size storm directive round trip");
        Assert(AdminWeatherWire.CanApply(b,e,deadline,2,3,true,true,1000) &&
            !AdminWeatherWire.CanApply(b,e,deadline,2,4,true,true,1000) &&
            !AdminWeatherWire.CanApply(b,e,deadline,2,3,false,true,1000) &&
            !AdminWeatherWire.CanApply(b,e,deadline,2,3,true,true,2000) &&
            !AdminWeatherWire.CanApply(b,e,deadline,2,3,true,false,1000),"native directive scope and time fences");
        Assert(!AdminWeatherWire.TryDirective(directive.Payload.Take(43).ToArray(),out _,out _,out _,out _,out _),
            "truncated directive rejected");
        var verified=EnvRegistry(host).Entries[AdminWeatherWire.VerifiedStorm];
        Assert(verified.LabOnly && verified.Prepare(admin,EnvReq(AdminWeatherWire.VerifiedStorm,
            AdminWeatherWire.Intent(new AdminWeatherScope(admin.Routing.BubbleId,admin.Routing.BubbleEpoch,admin.NetId)))).Reply.Code==AdminWorkbenchCode.Denied,
            "even direct handler refuses ordinary worlds");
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
        var ownerIdentity = IdentityCrypto.GenerateIdentity(); var guestIdentity = IdentityCrypto.GenerateIdentity(); var outsider = IdentityCrypto.GenerateIdentity();
        var owner = ownerIdentity.PlayerId; var guest = guestIdentity.PlayerId;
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
        using var host = startup.Open(tx, proof);
        bool IsLab() => (bool)typeof(WorldServerHost).GetMethod("WorkbenchLabActive", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(host, null);
        Assert(IsLab() && AdminLabFence.IsLab(host.Database), "verified genesis proof and durable LAB layout enable only this process");
        bool SignedAdmission(ClientIdentity identity)
        {
            byte[] challenge = Enumerable.Repeat((byte)19, 32).ToArray();
            var hello = new HelloExtMsg { ProtocolVersion = Protocol.Version, WorldId = proof.WorldId, IdentityPubKey = identity.PublicKey,
                AuthSignature = IdentityCrypto.Sign(identity.PrivateKey, IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, proof.WorldId, identity.PublicKey, challenge)) };
            return host.Identity.AuthorizeJoin(hello, proof.WorldId, Protocol.Version, challenge, out _, out _, out _);
        }
        Assert(SignedAdmission(ownerIdentity) && SignedAdmission(guestIdentity) && !SignedAdmission(outsider), "exact signed owner and guest only");
        host.ExecuteAdminCommand("whitelist add " + outsider.PlayerId.ToString("N"));
        host.ExecuteAdminCommand("op " + outsider.PlayerId.ToString("N"));
        Assert(!SignedAdmission(outsider) && host.Config.AdminIds.Count == 1 && host.Config.WhitelistIds.Count == 2,
            "legacy ACL edits cannot broaden a private LAB");
        var errors = new System.Collections.Generic.List<string>();
        using (var backup = new WorldBackupService(host, _ => { }, errors.Add)) backup.Request();
        Assert(errors.Count > 0 && !Directory.Exists(Path.Combine(proof.Directory, "backups")), "LAB backup refused before any archive/checkpoint output");
        host.Identity.RemoveWhitelist(owner.ToString("N"));
        host.Identity.RemoveWhitelist(guest.ToString("N"));
        host.Identity.GrantAdmin(outsider.PlayerId.ToString("N"));
        Assert(!SignedAdmission(outsider) && SignedAdmission(ownerIdentity) && SignedAdmission(guestIdentity),
            "signed admission is bound to the original immutable set even if lower ACL methods are invoked");
        host.Config.WhitelistIds.Clear();
        Assert(!IsLab() && host.IsDraining, "changed access policy invalidates LAB rather than falling back to LIVE");
        host.Config.WhitelistIds.Add(owner.ToString("N"));
        host.Config.WhitelistIds.Add(guest.ToString("N"));
        Assert(!IsLab(), "proof loss latches even after restoring the configuration");
        Assert(!Directory.Exists(Path.Combine(parent, "generations")) && !File.Exists(Path.Combine(parent, "current.manifest")),
            "no parent world is created or modified");
    }
    private static void TestAdminLabExportFences(string root)
    {
        string parent = Path.Combine(root, "lab-export");
        Directory.CreateDirectory(parent);
        string ownerKey = M4LocalOwner(parent, out Guid owner);
        int port;
        using (var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            port = ((IPEndPoint)socket.Client.LocalEndPoint).Port;
        var proof = AdminLabProvision.CreateFresh(parent, owner, port);
        var cfg = DedicatedServerApp.ResolveStartupConfig(new ServerCliOptions { WorldArg = proof.Directory, BaseDir = parent, LabProvision = proof },
            out var config, out var configDir, out var worldDir, out _);
        var startup = PlayableWorldStartup.PrepareDedicated(config, configDir, worldDir, true, null);
        using (var tx = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(tx.StartAdminLabLoopback(port, 1), "LAB private transport");
            using var host = startup.Open(tx, proof);
            Assert(AdminLabFence.IsLab(host.Database) && AdminLabFence.IsLab(DurableWorldLayout.Decode(
                CheckpointWriter.ReadVerifiedDurableCommandMarker(worldDir))), "genesis carries physical and checkpoint layout fence");
            Assert(!DedicatedWorldProfile.IsPlayableLayout(host.Database.RequiredDurableFeatures), "normal playable layout may never accept LAB");
            // Reproduce the A2/A3 pre-append storage-fence cut with the same
            // real writer in the certified LAB. Both promotable workbench
            // features must preserve the non-promotable LAB origin.
            lock (host.WalTx.SyncRoot)
                host.Checkpoints.FenceOptionalFeature(host.Database, AdminQuarantineVault.Features);
            var expected = DedicatedWorldProfile.RequiredFeatures | AdminQuarantineVault.Features | DurableWorldFeatures.AdminLabV1;
            byte[] physical = CheckpointWriter.ReadVerifiedDurableCommandMarker(worldDir);
            string markerText = System.Text.Encoding.ASCII.GetString(physical);
            Assert(host.Database.RequiredDurableFeatures == expected && DurableWorldLayout.Decode(physical) == expected &&
                markerText.IndexOf("AWQ1\n", StringComparison.Ordinal) >= 0 &&
                markerText.IndexOf("AWQ1\n", StringComparison.Ordinal) < markerText.IndexOf("LAB-1\n", StringComparison.Ordinal),
                "A2/A3 promotion keeps every native and LAB feature, AWQ1 before LAB-1");
            Assert(!DurableWorldLayout.MarkerCovers(expected & ~DurableWorldFeatures.AdminLabV1, expected) &&
                !DurableWorldLayout.MarkerCovers(expected, expected & ~DurableWorldFeatures.AdminLabV1),
                "LAB feature cannot be dropped or promoted into an ordinary checkpoint");
            var maxLabFeatures = DedicatedWorldProfile.RequiredFeatures | DurableWorldLayout.Promotable | DurableWorldFeatures.AdminLabV1;
            Assert(DurableWorldLayout.Decode(DurableWorldLayout.Encode(maxLabFeatures)) == maxLabFeatures,
                "combined optional durable features fit the physical marker bound");
            Assert(AdminQuarantineVault.KnownSidecar(DurableWorldLayout.FeatureSidecar),
                "certified LAB provenance uses the already-supported durable layout sidecar");
            Assert((bool)typeof(WorldServerHost).GetMethod("WorkbenchLabActive", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(host, null),
                "A3 storage promotion must not tear down the certified LAB proof");
        }
        // Simulate accidental loss of the operational witness after clean stop.
        File.Delete(Path.Combine(worldDir, AdminLabProvision.MarkerName));
        Assert(!AdminLabProvision.HasMarker(worldDir), "loose marker absent");
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(worldDir, out var db, out _, out var manifest) &&
            AdminLabFence.IsLab(db) && AdminLabFence.IsLab(manifest.RequiredDurableFeatures) &&
            (manifest.RequiredDurableFeatures & AdminQuarantineVault.Features) == AdminQuarantineVault.Features,
            "verified checkpoint retains LAB, workbench and quarantine bits");
        Assert(DurableWorldLayout.Decode(DurableWorldLayout.Encode(manifest.RequiredDurableFeatures)) == manifest.RequiredDurableFeatures,
            "genesis-only marker round trip");
        var before = M4FileSnapshot(worldDir);
        Assert(ServerCliOptions.TryParse(new[] { "--world", worldDir, "--smoke-boot", "--no-pause" }, out var normal, out _) &&
            DedicatedServerApp.Run(normal, "0.20.0") != 0, "ordinary CLI startup refuses stopped LAB with missing loose marker");
        string transfer = Path.Combine(parent, "portable.json");
        Assert(PortableWorldTransferCli.Run(new ServerCliOptions { WorldArg = worldDir, ExportTransferPath = transfer,
            TransferWorldOnly = true }) != 0 && !File.Exists(transfer), "official portable CLI refuses LAB");
        string packParent = Path.Combine(parent, "pack-output");
        Directory.CreateDirectory(packParent);
        using (var output = new StringWriter())
        using (var errors = new StringWriter())
            Assert(StoppedWorldPackCli.Run(new[] { "--world-pack", "plan-dedicated", "--source", worldDir,
                "--under", packParent, "--owner-key", ownerKey }, output, errors) != 0 &&
                !Directory.EnumerateFileSystemEntries(packParent).Any(), "official stopped WorldPack planning refuses LAB");
        // Construct a correctly shaped checkpoint ZIP from the actual lab cut,
        // as if an old backup tool had archived it without the loose marker.
        string archive = Path.Combine(parent, "lab-cut.zip");
        string generation = "generations/" + manifest.Generation.ToString("D6", System.Globalization.CultureInfo.InvariantCulture) + "/";
        string template = Path.GetFileName(CheckpointWriter.TemplatePath(worldDir));
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            foreach (string file in new[] { "current.manifest", CheckpointWriter.DurableCommandArchiveMarker, template,
                generation + "manifest.json", generation + "world-state.bin", generation + "profiles.bin",
                generation + "markets.bin", generation + "sidecars/sidecars.pack" })
                zip.CreateEntryFromFile(Path.Combine(worldDir, file), file);
        string restored = Path.Combine(parent, "restored");
        bool refused = false;
        try { WorldBackupRestoreCli.Restore(archive, restored); } catch (InvalidDataException e) { refused = e.Message == AdminLabFence.Refusal; }
        Assert(refused && !Directory.Exists(restored), "backup restore rejects actual LAB manifest before creating destination");
        string baseline = Environment.GetEnvironmentVariable("SAILWIND_LAB_BASELINE_DLL");
        if (!string.IsNullOrEmpty(baseline))
            Assert(RunOldServer(baseline, out var output, "--world", worldDir, "--smoke-boot", "--no-pause") != 0,
                "pre-LAB admin-capable binary must refuse the unknown physical layout: " + output);
        var after = M4FileSnapshot(worldDir);
        Assert(before.Count == after.Count && before.All(row => after.TryGetValue(row.Key, out var digest) && digest == row.Value),
            "refused startup/export/restore leaves the source untouched");
    }
    private static void TestAdminLabCorruptMarker(string root)
    {
        foreach (bool oversized in new[] { false, true })
        {
            string parent = Path.Combine(root, oversized ? "lab-oversized-marker" : "lab-corrupt-marker");
            Directory.CreateDirectory(parent);
            int port;
            using (var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
                port = ((IPEndPoint)socket.Client.LocalEndPoint).Port;
            var proof = AdminLabProvision.CreateFresh(parent, Guid.NewGuid(), port);
            DedicatedServerApp.ResolveStartupConfig(new ServerCliOptions { WorldArg = proof.Directory, BaseDir = parent, LabProvision = proof },
                out var config, out var configDir, out var worldDir, out _);
            var startup = PlayableWorldStartup.PrepareDedicated(config, configDir, worldDir, true, null);
            using var tx = new LiteNetLibWorldTransport(10, 10000);
            Assert(tx.StartAdminLabLoopback(port, 1), "LAB private transport");
            using var host = startup.Open(tx, proof);
            string marker = Path.Combine(worldDir, CheckpointWriter.DurableCommandArchiveMarker);
            string pointer = Path.Combine(worldDir, "current.manifest");
            byte[] originalPointer = File.ReadAllBytes(pointer);
            byte[] bad = oversized ? new byte[DurableWorldLayout.MaxMarkerBytes + 1] : System.Text.Encoding.ASCII.GetBytes("WST8\nunknown-feature\n");
            File.WriteAllBytes(marker, bad);
            var logs = new System.Collections.Generic.List<string>();
            host.LogSink = logs.Add;
            if (!oversized)
            {
                host.OnPeerConnected(42, "127.0.0.1:5555"); // proof check must not throw from admission.
                Assert(host.IsDraining && host.ConnectedPeerCount == 0, "corrupt marker denies new admission");
            }
            host.Tick(host.ClockMs); // proof failure must not throw from the ordinary host loop.
            Assert(host.IsDraining && host.ConnectedPeerCount == 0, "invalid LAB marker stops server and admits no peers");
            bool saved = host.TryFinalizeShutdown(out string error);
            Assert(host.AdminLabDrainFailed && !saved && !string.IsNullOrEmpty(error),
                "final save failure is reported rather than silently succeeding");
            Assert(!host.TryFinalizeShutdown(out string repeated) && repeated == error,
                "terminal failure is retained, no silent save retry or success");
            Assert(logs.Any(l => l.Contains("final checkpoint") || l.Contains("Final checkpoint")), "shutdown failure is logged explicitly");
            Assert(File.ReadAllBytes(marker).SequenceEqual(bad) && File.ReadAllBytes(pointer).SequenceEqual(originalPointer),
                "failed drain never repairs marker or republishes checkpoint");
        }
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
