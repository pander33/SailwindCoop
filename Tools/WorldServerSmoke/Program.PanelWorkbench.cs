using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.WorldServer;
using SailwindCoop.Net;
using SailwindCoop.Server;
using Row = System.Collections.Generic.Dictionary<string, object>;

internal static partial class Program
{
    private static void TestPanelResetPlayer(string root)
    {
        string world = Path.Combine(root, "web-reset");
        var cfg = new ServerConfig { WorldId = "web-reset", Port = 0, UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams, SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice, ShareMods = false };
        Guid player = Guid.NewGuid(), passenger = Guid.NewGuid(), personalId = Guid.NewGuid();
        uint cargo;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var db = host.Database;
            db.GetOrCreatePlayerWithOptions(player, "Solo", "", false, true);
            Assert(host.Economy.CompleteInitialPlayerSpawn(player, 0, 1, Guid.Empty, 1000, out _, out var boat) &&
                boat.BoatIndex == 90, "solo Emerald starter");
            boat.StorageKind = 2;
            var personal = new VesselRecord { VesselId = personalId, BoatIndex = db.AllocateClonedBoatIndex(),
                PrefabIndex = 20, OriginalOwnerPlayerId = player };
            db.Vessels[personalId] = personal;
            db.VesselByBoatIndex[personal.BoatIndex] = personalId;
            var guest = db.GetOrCreatePlayer(passenger, "Passenger", "");
            guest.SupportKind = SupportAnchorKind.Vessel;
            guest.SupportVesselId = personalId;
            guest.SupportBoatIndex = personal.BoatIndex;
            cargo = db.AllocateItemId();
            db.Items[cargo] = new ItemRecord { ItemId = cargo, PrefabIndex = 55, Placement = ItemPlacementKind.VesselDeck, VesselId = boat.VesselId };
            var status = host.BuildPanelStatusObject("running", 0, 0, "");
            Assert(((List<string>)status["worldAdminCapabilities"]).Contains("players.reset.v1"), "confirmed reset advertised");
            Row Reset(string name) => host.RunPanelRpc(new Row
            {
                ["version"] = 1, ["entity"] = "workbench", ["mode"] = "reset-player",
                ["world"] = name, ["playerId"] = player.ToString("N"),
            });
            Assert((string)Reset("wrong")["error"] == "conflict", "reset requires matching world");
            var denied = Reset(db.WorldId);
            Assert((string)denied["error"] == "resetFailed" && ((string)denied["message"]).Contains("quarantined") &&
                db.Players.ContainsKey(player) && db.Vessels.ContainsKey(personalId), "quarantine refusal is atomic and visible");
            boat.StorageKind = 3;
            guest.IsOnline = true;
            Assert((string)Reset(db.WorldId)["error"] == "resetFailed" && db.Players.ContainsKey(player), "protect online passenger");
            guest.IsOnline = false;
            Assert(host.WriteEmbeddedCheckpoint() != null, "save trashed Kakham before reset");
            var reset = Reset(db.WorldId);
            Assert((bool)reset["applied"] && (string)reset["playerId"] == player.ToString("N") &&
                !db.Players.ContainsKey(player) && !db.VesselByBoatIndex.ContainsKey(90) &&
                !db.Vessels.ContainsKey(personalId) && !db.Items.ContainsKey(cargo), "remove trashed Kakham, cargo and personal clone");
            Assert((string)Reset(db.WorldId)["error"] == "resetFailed", "missing player cannot report success");
            host.SimulateCrashDispose();
        }
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var db = host.Database;
            Assert(!db.Players.ContainsKey(player) && !db.VesselByBoatIndex.ContainsKey(90) &&
                !db.Vessels.ContainsKey(personalId) && !db.Items.ContainsKey(cargo), "reset survives WAL replay");
            Assert(db.Players[passenger].SupportKind == SupportAnchorKind.Shore &&
                db.Players[passenger].SupportVesselId == Guid.Empty, "offline passenger returns ashore after replay");
        }
    }

    private static void TestPanelWorkbench(string root)
    {
        string world = Path.Combine(root, "web-workbench");
        var cfg = new ServerConfig { WorldId = "web-workbench", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        string oldRun, operation;
        Row delayed;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            int calls = 0;
            Row Call(string mode, params (string key, object value)[] fields)
            {
                if (calls++ > 0 && calls % 10 == 0) System.Threading.Thread.Sleep(1050); // respect the local RPC budget
                var req = new Row { ["version"] = 1, ["entity"] = "workbench", ["mode"] = mode };
                foreach (var f in fields) req[f.key] = f.value;
                return host.RunPanelRpc(SimpleJson.ParseObject(SimpleJson.SerializeObject(req)));
            }
            var status = Call("status");
            Assert(!status.ContainsKey("error") && Guid.TryParseExact((string)status["runId"], "N", out _), "live world workbench advertises exact run");
            oldRun = (string)status["runId"];
            Assert(((List<string>)host.BuildPanelStatusObject("running", 0, 0, "")["worldAdminCapabilities"]).Contains("workbench.environment.v1"), "live status publishes new capability");
            Assert(Call("checkpoint").ContainsKey("error"), "reserved entity does not fall through to generic checkpoint mode");
            Assert(Call("status", ("actor", Guid.NewGuid().ToString("N"))).ContainsKey("error"), "panel cannot supply a game principal");
            var list = Call("list", ("action", "map"), ("kind", "vessel"), ("offset", 0), ("limit", 1));
            Assert(list.TryGetValue("rows", out var rows) && ((List<Row>)rows).Count <= 1, "map paginates exact server data");
            Assert(Call("list", ("action", "map"), ("kind", "vessel"), ("limit", 100)).ContainsKey("error"), "reject unbounded page");
            bool initialPause = (bool)status["paused"];
            operation = Guid.NewGuid().ToString("N");
            Row Preview(string id, bool pause) => Call("preview", ("action", "pause"), ("runId", oldRun), ("operationId", id), ("paused", pause));
            Row Apply(string id, bool pause, Row p, string confirm) => Call("apply", ("action", "pause"), ("runId", oldRun), ("operationId", id),
                ("paused", pause), ("fingerprint", p["fingerprint"]), ("confirm", confirm));
            string command = !initialPause ? "PAUSE" : "RESUME";
            var preview = Preview(operation, !initialPause);
            Assert(preview.ContainsKey("fingerprint") && (string)preview["confirmText"] == command, "preview uses explicit intent");
            Assert((bool)preview["beforePaused"] == initialPause && (bool)preview["paused"] != initialPause,
                "preview exposes authoritative before state separately from target");
            Assert((bool)Call("status")["paused"] == initialPause, "preview does not mutate");
            Assert(Apply(operation, initialPause, preview, command).ContainsKey("error"), "apply must match typed target");
            Assert(Apply(operation, !initialPause, preview, "WRONG").ContainsKey("error"), "explicit confirmation required");
            Assert((bool)Call("status")["paused"] == initialPause, "mismatched apply cannot mutate");
            var applied = Apply(operation, !initialPause, preview, command);
            Assert(SimpleJson.GetBool(applied, "applied", false), "exact confirmed preview applies");
            var changed = Call("status");
            Assert((bool)changed["paused"] == !initialPause, "same authoritative pause state");
            Assert(SimpleJson.GetBool(Apply(operation, !initialPause, preview, command), "applied", false), "duplicate apply returns same receipt");
            Assert(Convert.ToUInt32(Call("status")["pauseRevision"]) == Convert.ToUInt32(changed["pauseRevision"]), "replay cannot bump pause revision");
            Assert(SimpleJson.GetBool(Call("operation", ("runId", oldRun), ("operationId", operation)), "applied", false), "lost ACK recovers without mutation");
            // Ordinary console changes invalidate a prepared action, even when the value returns.
            string stale = Guid.NewGuid().ToString("N");
            var staleP = Preview(stale, initialPause);
            host.ExecuteAdminCommand(initialPause ? "pause on" : "pause off");
            host.ExecuteAdminCommand(initialPause ? "pause off" : "pause on");
            Assert(Apply(stale, initialPause, staleP, (string)staleP["confirmText"]).ContainsKey("error"), "ABA pause revision invalidates stale preview");
            string delayedId = Guid.NewGuid().ToString("N");
            var prior = Preview(delayedId, initialPause);
            delayed = new Row { ["version"] = 1, ["entity"] = "workbench", ["mode"] = "apply",
                ["action"] = "pause", ["runId"] = oldRun, ["operationId"] = delayedId, ["paused"] = initialPause,
                ["fingerprint"] = prior["fingerprint"], ["confirm"] = prior["confirmText"] };
            Assert(Call("list", ("action", "audit"), ("offset", 0), ("limit", 10)).ContainsKey("rows"), "bounded redacted audit");
            // Absolute calendar requires a real paused world and advances at most 365 days.
            host.ExecuteAdminCommand("pause off");
            var clock = Call("status");
            int day = (int)clock["gameDay"];
            float hour = (float)clock["timeOfDay"];
            Row Calendar(string mode, string id, int targetDay, float targetHour, Row p = null)
            {
                var fields = new List<(string, object)> { ("action","calendar"), ("runId",oldRun), ("operationId",id),
                    ("day",targetDay), ("hour",targetHour) };
                if (p != null) { fields.Add(("fingerprint",p["fingerprint"])); fields.Add(("confirm","ADVANCE")); }
                return Call(mode, fields.ToArray());
            }
            Assert(Calendar("preview", Guid.NewGuid().ToString("N"), day + 1, hour).ContainsKey("error"),
                "unpaused calendar refused");
            host.ExecuteAdminCommand("pause on");
            Assert(Calendar("preview", Guid.NewGuid().ToString("N"), day, hour).ContainsKey("error"),
                "calendar cannot rewind or no-op");
            Assert(Calendar("preview", Guid.NewGuid().ToString("N"), day + 366, hour).ContainsKey("error"),
                "calendar cannot jump over 365 days");
            string calendarOp = Guid.NewGuid().ToString("N");
            var calendarPreview = Calendar("preview", calendarOp, day + 1, hour);
            Assert(calendarPreview.ContainsKey("fingerprint") && host.Database.GameDay == day, "calendar preview is read only");
            Assert((int)calendarPreview["beforeDay"] == day && (float)calendarPreview["beforeHour"] == hour &&
                (bool)calendarPreview["beforePaused"], "calendar preview records exact source under prepare lock");
            var calendar = Calendar("apply", calendarOp, day + 1, hour, calendarPreview);
            Assert(SimpleJson.GetBool(calendar,"applied",false) && host.Database.GameDay == day + 1 &&
                host.Database.TimeOfDay == hour, "shared typed A5 calendar kernel advances exact clock");
            Assert(SimpleJson.GetBool(Calendar("apply", calendarOp, day + 1, hour, calendarPreview),"applied",false) &&
                host.Database.GameDay == day + 1, "duplicate calendar action never advances time a second time");
            // Real panel file entry point, local IPC. No identity in JSON.
            string config = Path.Combine(world, "server.config.json");
            string id = Guid.NewGuid().ToString("N");
            string dir = Path.Combine(world, "logs", "panel-rpc");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, id + ".req.json"), "{\"version\":1,\"entity\":\"workbench\",\"mode\":\"status\"}");
            var req = PanelFileRpcHost.ReadRequest(config, id);
            PanelFileRpcHost.PublishResponse(req, host.RunPanelRpc(req.Body));
            var response = SimpleJson.ParseObject(File.ReadAllText(Path.Combine(dir, id + ".res.json")));
            Assert((string)response["runId"] == oldRun, "real file RPC request and response retains run");
            host.SimulateCrashDispose();
        }
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(host.RunPanelRpc(delayed).ContainsKey("error"), "captured outstanding Apply rejected after server restart");
            var res = host.RunPanelRpc(new Row { ["version"] = 1, ["entity"] = "workbench", ["mode"] = "operation", ["runId"] = oldRun, ["operationId"] = operation });
            Assert(SimpleJson.GetString(res, "error", "") == "unknown", "session-only lost receipt after restart explicitly unknown");
        }
        var offline = WorldServerHost.OfflineVesselAdmin(world, cfg, delayed);
        Assert(SimpleJson.GetString(offline, "error", "") == "unsupported", "offline process cannot execute live workbench actions");
    }

    private static void TestPanelWorkbenchRotation(string root)
    {
        string world = Path.Combine(root, "web-workbench-rotation");
        using var host = new WorldServerHost(world, new NullTransport(), new ServerConfig { WorldId = "web-workbench-rotation", Port = 0, UseRealStarterWorld = false, ShareMods = false });
        var status = host.RunPanelRpc(new Row { ["version"] = 1, ["entity"] = "workbench", ["mode"] = "status" });
        string run = (string)status["runId"];
        bool target = !(bool)status["paused"];
        string first = Guid.NewGuid().ToString("N");
        Row Request(string id, string epoch) => new Row
        {
            ["version"] = 1, ["entity"] = "workbench", ["mode"] = "preview", ["action"] = "pause",
            ["runId"] = epoch, ["operationId"] = id, ["paused"] = target
        };
        // Same private dispatch and domain methods, a controlled monotonic clock:
        // no 60-second wall-clock delay or production time override.
        var invoke = typeof(WorldServerHost).GetMethod("RunPanelWorkbenchMutation",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Row Mutation(Row req, bool preview, long at) => (Row)invoke.Invoke(host, new object[] { req, preview, at });
        var firstReceipt = Mutation(Request(first, run), true, 1);
        Assert(firstReceipt.ContainsKey("fingerprint"), "first preview created");
        for (int i = 1; i < 2048; i++)
            Assert(Mutation(Request(Guid.NewGuid().ToString("N"), run), true, 1).ContainsKey("fingerprint"), "fill preview ledger");
        Assert(SimpleJson.GetString(Mutation(Request(Guid.NewGuid().ToString("N"), run), true, 1), "error", "") == "busy",
            "capacity protects active previews");
        var oldApply = Request(first, run);
        oldApply["mode"] = "apply"; oldApply["confirm"] = firstReceipt["confirmText"]; oldApply["fingerprint"] = firstReceipt["fingerprint"];
        Assert(SimpleJson.GetString(Mutation(oldApply, false, 60001), "error", "") == "expired", "expired preview cannot apply");
        var next = Mutation(Request(Guid.NewGuid().ToString("N"), run), true, 60001);
        string nextRun = (string)next["runId"];
        Assert(nextRun != run && SimpleJson.GetString(next, "error", "") == "conflict", "full terminal/expired ledger rotates with no lifetime lockout");
        Assert(SimpleJson.GetString(Mutation(oldApply, false, 60001), "error", "") == "unknown", "captured old apply cannot execute");
        oldApply["runId"] = nextRun;
        Assert(SimpleJson.GetString(Mutation(oldApply, false, 60001), "error", "") == "unknown", "rewritten run without exact new preview denied");
        var newPreview = Mutation(Request(first, nextRun), true, 60001);
        Assert(newPreview.ContainsKey("fingerprint") && newPreview["fingerprint"].ToString() != oldApply["fingerprint"].ToString(), "new explicit preview binds fresh nonce");
        Assert(SimpleJson.GetString(Mutation(oldApply, false, 60001), "error", "") == "conflict", "old token never matches new run preview");
        oldApply["fingerprint"] = newPreview["fingerprint"];
        Assert(SimpleJson.GetBool(Mutation(oldApply, false, 60001), "applied", false), "new confirmed action works after rotation");
        Assert(SimpleJson.GetString(host.RunPanelRpc(new Row { ["version"] = 1, ["entity"] = "workbench", ["mode"] = "operation",
            ["runId"] = run, ["operationId"] = first }), "error", "") == "unknown", "old-run receipt cannot alias identical operation in new run");
    }

    private static void TestPanelGameCalendarSharedPreview(string root)
    {
        // The game-side action traverses the actual signed, negotiated player RPC,
        // not a call to the shared kernel or a privileged console test shortcut.
        var cfg = new ServerConfig { WorldId=Guid.NewGuid().ToString("N"), Port=0, UseRealStarterWorld=false, ShareMods=false };
        var identity = IdentityCrypto.GenerateIdentity();
        cfg.AdminIds.Add(identity.PlayerId.ToString("N"));
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root,cfg.WorldId),wire,cfg);
        uint net = AuthenticateModClient(host,wire,91,identity,"Operator",Array.Empty<ModRegistrationRecord>(),
            out bool denied,coreFeatures:HelloExtClientFeatures.CargoStorageAge,
            configureSignedHello:(hello,offer)=>hello.AdminWorkbenchV1=offer.AdminWorkbenchV1);
        Assert(!denied && net>1 && host.Sessions.ByNetId[net].SupportsAdminWorkbenchV1 &&
            host.Sessions.ByNetId[net].Stage==PeerJoinStage.Playing,"signed real game operator with negotiated workbench");
        SendModWireMsg(host,91,AdminSupportWire.Hello());
        Guid run=Guid.Empty;
        AdminWorkbenchReply Game(AdminWorkbenchPhase phase,string action="",Guid op=default,
            Guid preview=default,byte[] payload=null)
        {
            wire.Sent.Clear();
            var peer=host.Sessions.ByNetId[net];
            peer.AdminWorkbenchBudgetCount=0; // the existing fixture tests ingress throttling separately
            var request=new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=phase,ActionId=action,RunId=run,
                OperationId=op,PreviewId=preview,Payload=payload??Array.Empty<byte>()};
            SendModWireMsg(host,91,AdminWorkbenchWire.PackRequest(request));
            foreach(var m in wire.Sent.Where(x=>x.SessionId==91).Select(x=>x.Msg).OfType<WorldAdminEnvelopeMsg>())
                if(AdminWorkbenchWire.TryReadReply(m,out var r)&&r.RequestId==request.RequestId)return r;
            throw new Exception("No matching signed game reply for " + phase + " / " + action);
        }
        var discover=Game(AdminWorkbenchPhase.Discover);run=discover.RunId;
        Assert(discover.Actions.Contains("env.pause")&&discover.Actions.Contains("env.calendar"),"actual operator calendar capabilities");
        var pauseOp=AdminWorkbenchWire.NewOperationId(run);
        var pause=Game(AdminWorkbenchPhase.Prepare,"env.pause",pauseOp,payload:new byte[]{1});
        Assert(pause.Code==AdminWorkbenchCode.Prepared&&
            Game(AdminWorkbenchPhase.Apply,"env.pause",pauseOp,pause.PreviewId).Code==AdminWorkbenchCode.Applied,
            "game pauses using actual operator request");

        int calls=0;
        Row Panel(string mode,params (string key,object value)[] fields)
        {
            if(calls++>0 && calls%10==0)System.Threading.Thread.Sleep(1050);
            var req=new Row { ["version"]=1,["entity"]="workbench",["mode"]=mode };
            foreach(var pair in fields)req[pair.key]=pair.value;
            return host.RunPanelRpc(SimpleJson.ParseObject(SimpleJson.SerializeObject(req)));
        }
        var status=Panel("status");string panelRun=(string)status["runId"];
        int day=host.Database.GameDay;float hour=host.Database.TimeOfDay;
        Assert((bool)status["paused"],"panel observes the game pause");
        Row Browser(string mode,string op,int targetDay,Row preview=null)
        {
            var fields=new List<(string,object)>{("action","calendar"),("runId",panelRun),("operationId",op),("day",targetDay),("hour",hour)};
            if(preview!=null){fields.Add(("fingerprint",preview["fingerprint"]));fields.Add(("confirm","ADVANCE"));}
            return Panel(mode,fields.ToArray());
        }
        Guid GameOp()=>AdminWorkbenchWire.NewOperationId(run);
        AdminWorkbenchReply GamePrepare(Guid op,int targetDay)=>
            Game(AdminWorkbenchPhase.Prepare,"env.calendar",op,
                payload:AdminEnvironmentWire.Calendar(targetDay,hour));
        void State(int expected)
        {
            var browser=Panel("status");var game=Game(AdminWorkbenchPhase.Query,"env.status");
            Assert(AdminEnvironmentWire.TryReadEnvironment(game.Payload,out var live)&&live.Paused&&
                live.Day==expected&&live.Hour==hour&&Convert.ToInt32(browser["gameDay"])==expected&&Convert.ToSingle(browser["timeOfDay"])==hour&&
                host.Database.GameDay==expected&&host.Database.TimeOfDay==hour,"both independently refreshed surfaces see the exact committed clock");
        }

        string staleBrowserOp=Guid.NewGuid().ToString("N");
        var staleBrowser=Browser("preview",staleBrowserOp,day+2);
        Assert(staleBrowser.ContainsKey("fingerprint"),"browser typed preview starts at day D");
        Guid gameOp=GameOp();var gamePreview=GamePrepare(gameOp,day+1);
        Assert(gamePreview.Code==AdminWorkbenchCode.Prepared&&
            Game(AdminWorkbenchPhase.Apply,"env.calendar",gameOp,gamePreview.PreviewId).Code==AdminWorkbenchCode.Applied,
            "actual game action wins the shared basis");
        var staleResult=Browser("apply",staleBrowserOp,day+2,staleBrowser);
        Assert(SimpleJson.GetString(staleResult,"error","")=="conflict"&&!SimpleJson.GetBool(staleResult,"applied",false),
            "stale browser preview is explicitly refused, not retargeted to D+2");
        State(day+1);

        Guid staleGameOp=GameOp();var staleGame=GamePrepare(staleGameOp,day+3);
        Assert(staleGame.Code==AdminWorkbenchCode.Prepared,"new game preview at D+1");
        string browserOp=Guid.NewGuid().ToString("N");var browser=Browser("preview",browserOp,day+2);
        Assert(SimpleJson.GetBool(Browser("apply",browserOp,day+2,browser),"applied",false),"browser action wins the reverse basis");
        Assert(Game(AdminWorkbenchPhase.Apply,"env.calendar",staleGameOp,staleGame.PreviewId).Code==AdminWorkbenchCode.Conflict,
            "stale game preview also receives conflict without advancing");
        Assert(SimpleJson.GetBool(Browser("apply",browserOp,day+2,browser),"applied",false),
            "browser retry obtains the same technical receipt rather than executing again");
        State(day+2);
    }

    private static void TestPanelWorkbenchCalendarAba(string root)
    {
        string world = Path.Combine(root, "web-workbench-calendar-aba");
        var cfg = new ServerConfig { WorldId = "web-workbench-calendar-aba", Port = 0, UseRealStarterWorld = false,
            MissionTimerMode = ServerConfig.CrewOnlineTime, ShareMods = false };
        using var host = new WorldServerHost(world, new NullTransport(), cfg);
        var crew = host.Database.Crews[host.Database.GetOrCreatePlayer(Guid.NewGuid(), "Offline crew", "").CrewId];
        crew.SavedMissions.Add(new MissionEntry { GoodCount = 1, GoodPrefabIndex = 55, DueDay = 5 });
        host.ExecuteAdminCommand("pause on");
        var status = host.RunPanelRpc(new Row { ["version"] = 1, ["entity"] = "workbench", ["mode"] = "status" });
        string run = (string)status["runId"];
        int day = host.Database.GameDay;
        float hour = host.Database.TimeOfDay;
        Row Request() => new Row
        {
            ["version"] = 1, ["entity"] = "workbench", ["mode"] = "preview", ["action"] = "calendar",
            ["runId"] = run, ["operationId"] = Guid.NewGuid().ToString("N"), ["day"] = day + 1, ["hour"] = hour
        };
        Row Prepare(Row req)
        {
            var p = host.RunPanelRpc(req);
            Assert(p.ContainsKey("fingerprint"), "calendar preview");
            return p;
        }
        Row Apply(Row req, Row p)
        {
            req["mode"] = "apply"; req["confirm"] = p["confirmText"]; req["fingerprint"] = p["fingerprint"];
            return host.RunPanelRpc(req);
        }
        var pending = Request(); var preview = Prepare(pending);
        host.ExecuteAdminCommand("debug time 24");
        host.ExecuteAdminCommand("debug time -24");
        Assert(host.Database.GameDay == day && host.Database.TimeOfDay == hour &&
            crew.SavedMissions[0].DueDay == 6, "legacy explicit ABA restores clock but has extended actual offline freight");
        var result = Apply(pending, preview);
        Assert(SimpleJson.GetString(result, "error", "") == "conflict" && host.Database.GameDay == day &&
            crew.SavedMissions[0].DueDay == 6, "legacy clock ABA must invalidate preview, not extend deadline again");
        pending = Request(); preview = Prepare(pending);
        host.EnvironmentService.SetTimeOfDay(hour, day + 1);
        host.EnvironmentService.SetTimeOfDay(hour, day);
        Assert(host.Database.GameDay == day && host.Database.TimeOfDay == hour &&
            crew.SavedMissions[0].DueDay == 7, "plugin SetTimeOfDay ABA also extends offline freight");
        result = Apply(pending, preview);
        Assert(SimpleJson.GetString(result, "error", "") == "conflict" && host.Database.GameDay == day &&
            crew.SavedMissions[0].DueDay == 7, "plugin clock ABA must invalidate preview");
        pending = Request(); preview = Prepare(pending);
        result = Apply(pending, preview);
        Assert(SimpleJson.GetBool(result, "applied", false) && crew.SavedMissions[0].DueDay == 8,
            "fresh explicit confirmation still advances authoritative clock once");
    }

    private static void TestPanelWorkbenchLabDrift(string root)
    {
        foreach (bool markerDrift in new[] { true, false })
        foreach (string first in new[] { "apply", "status", "capabilities", "legacy" })
        {
            string parent = Path.Combine(root, (markerDrift ? "panel-lab-marker-" : "panel-lab-acl-") + first);
            Directory.CreateDirectory(parent);
            int port;
            using (var socket = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0)))
                port = ((System.Net.IPEndPoint)socket.Client.LocalEndPoint).Port;
            var owner = IdentityCrypto.GenerateIdentity();
            var proof = AdminLabProvision.CreateFresh(parent, owner.PlayerId, port);
            DedicatedServerApp.ResolveStartupConfig(new ServerCliOptions { WorldArg = proof.Directory, BaseDir = parent, LabProvision = proof },
                out var config, out var configDir, out var worldDir, out _);
            var startup = PlayableWorldStartup.PrepareDedicated(config, configDir, worldDir, true, null);
            using var tx = new LiteNetLibWorldTransport(10, 10000);
            Assert(tx.StartAdminLabLoopback(port, 1), "real private LAB loopback");
            using var host = startup.Open(tx, proof);
            var challenge = Enumerable.Repeat((byte)19, 32).ToArray();
            var hello = new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version, WorldId = proof.WorldId, IdentityPubKey = owner.PublicKey,
                AuthSignature = IdentityCrypto.Sign(owner.PrivateKey,
                    IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, proof.WorldId, owner.PublicKey, challenge))
            };
            Assert(host.Identity.AuthorizeJoin(hello, proof.WorldId, Protocol.Version, challenge, out _, out _, out _),
                "signed owner admitted to certified fresh LAB");
            var status = host.RunPanelRpc(new Row { ["version"] = 1, ["entity"] = "workbench", ["mode"] = "status" });
            Assert(!status.ContainsKey("error"), "healthy LAB workbench");
            bool before = (bool)status["paused"];
            var req = new Row
            {
                ["version"] = 1, ["entity"] = "workbench", ["mode"] = "preview", ["action"] = "pause",
                ["runId"] = status["runId"], ["operationId"] = Guid.NewGuid().ToString("N"), ["paused"] = !before
            };
            var p = host.RunPanelRpc(req);
            Assert(p.ContainsKey("fingerprint"), "healthy preview");
            req["mode"] = "apply"; req["confirm"] = p["confirmText"]; req["fingerprint"] = p["fingerprint"];
            string marker = Path.Combine(worldDir, CheckpointWriter.DurableCommandArchiveMarker);
            byte[] original = File.ReadAllBytes(marker);
            if (markerDrift) File.WriteAllText(marker, "WST8\ninvalid-marker\n");
            else host.Config.WhitelistIds.Clear();
            // No health tick or admission detects loss first. Every panel entry
            // that can observe/control the world must close this administration route.
            if (first == "status")
                Assert(host.RunPanelRpc(new Row { ["version"] = 1, ["entity"] = "workbench", ["mode"] = "status" }).ContainsKey("error"),
                    "status as first request must detect proof loss");
            if (first == "capabilities")
            {
                var caps = host.BuildPanelStatusObject("running", 0, 0, "");
                Assert(((List<string>)caps["worldAdminCapabilities"]).Count == 0 &&
                    SimpleJson.GetBool(caps, "draining", false), "capability discovery itself detects proof loss");
            }
            if (first == "legacy")
                Assert(host.RunPanelRpc(new Row { ["version"] = 1, ["mode"] = "checkpoint" }).ContainsKey("error"),
                    "older panel route cannot bypass lost proof");
            var result = host.RunPanelRpc(req);
            Assert(result.ContainsKey("error") && host.IsPaused == before && host.IsDraining,
                "queued Apply must detect lost proof before any world change and latch drain");
            Assert(((List<string>)host.BuildPanelStatusObject("running", 0, 0, "")["worldAdminCapabilities"]).Count == 0,
                "proof loss no longer advertises legacy or workbench action capabilities");
            Assert(host.RunPanelRpc(new Row { ["version"] = 1, ["entity"] = "workbench", ["mode"] = "status" }).ContainsKey("error"),
                "failed LAB cannot read or fall back to LIVE workbench");
            // Restore only the synthetic test's marker/config so final Dispose may
            // finish; the production proof loss must remain latched.
            if (markerDrift) File.WriteAllBytes(marker, original);
            else host.Config.WhitelistIds.Add(owner.PlayerId.ToString("N"));
            Assert(host.RunPanelRpc(req).ContainsKey("error") && host.IsDraining && host.IsPaused == before,
                "restored proof cannot resurrect outstanding preview");
        }
    }
}
