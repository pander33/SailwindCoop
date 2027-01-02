using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

internal static partial class Program
{
    // One player request of the web panel, through the same JSON text as the real file exchange.
    private static Row PanelCall(WorldServerHost host, string mode, string action, Guid player, Row target,
        string op = null, string fingerprint = null, params (string Key, object Value)[] extra)
        => host.RunPanelRpc(PanelRequest(mode, action, player, target, op, fingerprint, extra));

    private static Row PanelRequest(string mode, string action, Guid player, Row target,
        string op = null, string fingerprint = null, params (string Key, object Value)[] extra)
    {
        var req = new Row
        {
            ["version"] = 1, ["entity"] = "player", ["mode"] = mode, ["action"] = action,
            ["id"] = player.ToString("N"), ["port"] = -1,
        };
        if (target != null) req["target"] = target;
        if (op != null) req["operationId"] = op;
        if (fingerprint != null) req["fingerprint"] = fingerprint;
        foreach (var pair in extra) req[pair.Key] = pair.Value;
        return SimpleJson.ParseObject(SimpleJson.SerializeObject(req));
    }

    private static bool Blocked(Row reply, string code)
        => reply.TryGetValue("blocked", out object raw) && raw is System.Collections.IEnumerable codes &&
           codes.Cast<object>().Any(c => (string)c == code);

    private static bool IsClear(Row reply)
        => reply.TryGetValue("blocked", out object raw) && !((System.Collections.IEnumerable)raw).Cast<object>().Any();

    private static string ErrorOf(Row reply) => SimpleJson.GetString(reply, "error", "");
    private static bool Applied(Row reply) => SimpleJson.GetBool(reply, "applied", false);
    private static string NewOp() => Guid.NewGuid().ToString("N");

    private static PlayerRecord AddShorePlayer(WorldServerHost host, string name, Vector3 pos)
    {
        var player = host.Database.GetOrCreatePlayer(Guid.NewGuid(), name, "");
        player.HasCompletedInitialSpawn = true;
        Array.Clear(player.Currencies, 0, player.Currencies.Length); // no starting money
        player.SupportKind = SupportAnchorKind.Shore;
        player.SupportPos = pos;
        return player;
    }

    private static void TestPlayerMoveNearPlayer(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "player-card-move", Port = 0, DurableCommandWorld = true };
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), new NullTransport(), cfg);
        var a = AddShorePlayer(host, "Ivan", EconomyEngine.MerchantAnchor(0));
        var b = AddShorePlayer(host, "Maria", EconomyEngine.MerchantAnchor(0) + new Vector3(5000, 0, 0));
        var near = new Row { ["nearPlayerId"] = b.PlayerId.ToString("N") };

        void NearestTo(Vector3 where, string what)
        {
            var reply = PanelCall(host, "preview", "evacuate", a.PlayerId, near);
            Assert(WorldPortCatalog.FindNearestPort(where, out var port, out float distance), "fixture port");
            Assert(Convert.ToInt32(reply["portId"]) == port.PortIndex, what + ": nearest port of the target");
            Assert(Math.Abs(Convert.ToDouble(reply["distanceMeters"]) - distance) < 1000 &&
                (string)reply["distanceFrom"] == "target" && (string)reply["nearPlayer"] == b.Name, what + ": distance is shown");
            Assert(IsClear(reply), what + ": not blocked");
        }

        NearestTo(b.SupportPos, "shore");
        Assert(host.Ports.TryGetPort(33, out var unsurveyed) && host.Ports.GetAllBerthsForPort(33).Count == 0, "Saffron has no surveyed dock");
        var bad = new Row { ["portId"] = 33 };
        var unavailable = PanelCall(host, "preview", "evacuate", a.PlayerId, bad);
        var originalPosition = a.SupportPos;
        ulong originalCut = host.Database.LastOperationId;
        Assert(Blocked(unavailable, "port") && !Applied(PanelCall(host, "apply", "evacuate", a.PlayerId, bad,
            NewOp(), (string)unavailable["fingerprint"])) && a.SupportPos == originalPosition && host.Database.LastOperationId == originalCut,
            "a known port without a verified dock cannot move a player");
        var originalTarget = b.SupportPos;
        b.SupportPos = new Vector3(unsurveyed.X, 0, unsurveyed.Z);
        var available = PanelCall(host, "preview", "evacuate", a.PlayerId, near);
        int destination = Convert.ToInt32(available["portId"]);
        Assert(IsClear(available) && destination != 33 && host.Ports.GetAllBerthsForPort(destination).Count != 0,
            "automatic evacuation skips a closer port without a pier");
        b.SupportPos = originalTarget;
        var preview = PanelCall(host, "preview", "evacuate", a.PlayerId, near);
        Assert((string)((Row)preview["player"])["id"] == a.PlayerId.ToString("N") && (string)preview["world"] == host.Database.WorldId,
            "preview names the moved player and the world");
        Assert(Blocked(PanelCall(host, "preview", "evacuate", a.PlayerId, new Row { ["nearPlayerId"] = a.PlayerId.ToString("N") }), "self"),
            "a player cannot be moved to themselves");
        Assert(ErrorOf(PanelCall(host, "preview", "evacuate", a.PlayerId, new Row { ["nearPlayerId"] = NewOp() })) == "invalid" &&
            ErrorOf(PanelCall(host, "preview", "evacuate", a.PlayerId, new Row { ["nearPlayerId"] = "Maria" })) == "invalid",
            "unknown target player");

        // On a boat SupportPos is a point inside the hull, never a place in the world.
        var boat = host.Database.Vessels.Values.First(v => !v.IsStored);
        boat.RealPos = EconomyEngine.MerchantAnchor(1) + new Vector3(3000, 0, 0);
        b.SupportKind = SupportAnchorKind.Vessel; b.SupportVesselId = boat.VesselId;
        b.SupportBoatIndex = boat.BoatIndex; b.SupportPos = new Vector3(1, 2, 3);
        NearestTo(boat.RealPos, "boat");
        boat.IsStored = true;
        Assert(Blocked(PanelCall(host, "preview", "evacuate", a.PlayerId, near), "targetPosition"), "a stored boat gives no position");
        boat.IsStored = false;

        var plain = PanelCall(host, "preview", "evacuate", a.PlayerId, new Row { ["portId"] = 0 });
        Assert(Convert.ToInt32(plain["portId"]) == 0 && (string)plain["distanceFrom"] == "player" &&
            Convert.ToDouble(plain["distanceMeters"]) >= 0 && (string)plain["nearPlayer"] == "", "a named port shows the player's own distance");

        preview = PanelCall(host, "preview", "evacuate", a.PlayerId, near);
        string op = NewOp();
        Assert(ErrorOf(PanelCall(host, "apply", "evacuate", a.PlayerId, new Row { ["portId"] = Convert.ToInt32(preview["portId"]) },
            op, (string)preview["fingerprint"])) == "conflict", "the confirmed target is part of the fingerprint");
        Assert(Applied(PanelCall(host, "apply", "evacuate", a.PlayerId, near, op, (string)preview["fingerprint"])) &&
            a.SupportKind == SupportAnchorKind.Shore && a.LastVisitedPort == Convert.ToInt32(preview["portId"]), "moved");
    }

    private static Row Money(int currency, int delta) => new Row { ["currency"] = currency, ["delta"] = delta };

    private static void TestPlayerWallet(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "player-card-wallet", Port = 0, DurableCommandWorld = true };
        string world = Path.Combine(tempRoot, cfg.WorldId);
        Guid id;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var p = AddShorePlayer(host, "Ivan", EconomyEngine.MerchantAnchor(0));
            id = p.PlayerId;
            p.Currencies[1] = 100;
            Row Preview(Row target) => PanelCall(host, "preview", "wallet", id, target);

            var preview = Preview(Money(1, 50));
            Assert(Convert.ToInt32(preview["before"]) == 100 && Convert.ToInt32(preview["after"]) == 150 && IsClear(preview) &&
                !SimpleJson.GetBool(preview, "shared", true) && (string)((Row)preview["player"])["id"] == id.ToString("N") &&
                (string)preview["world"] == cfg.WorldId, "preview shows the balance before and after");
            Assert(p.Currencies[1] == 100, "a preview changes nothing");

            string op = NewOp(), print = (string)preview["fingerprint"];
            Assert(ErrorOf(PanelCall(host, "apply", "wallet", id, Money(1, 500), op, print)) == "conflict" && p.Currencies[1] == 100,
                "another amount than the confirmed one is refused");
            var applied = PanelCall(host, "apply", "wallet", id, Money(1, 50), op, print);
            Assert(Applied(applied) && Convert.ToInt32(applied["after"]) == 150 && p.Currencies[1] == 150, "money given");
            var again = PanelCall(host, "apply", "wallet", id, Money(1, 50), op, print);
            Assert(Applied(again) && (string)again["world"] == cfg.WorldId && p.Currencies[1] == 150, "a repeated request does not pay twice");
            Assert(ErrorOf(PanelCall(host, "apply", "wallet", id, Money(1, 50), op, new string('a', 64))) == "conflict", "a used operation id cannot carry another change");
            Assert(Applied(PanelCall(host, "operation", "wallet", id, null, op)), "receipt is found");

            preview = Preview(Money(1, -30));
            Assert(Applied(PanelCall(host, "apply", "wallet", id, Money(1, -30), NewOp(), (string)preview["fingerprint"])) && p.Currencies[1] == 120, "money taken");
            Assert(p.Currencies[0] == 0 && p.Currencies[2] == 0 && p.Currencies[3] == 0, "other currencies are untouched");

            var poor = Preview(Money(1, -500));
            Assert(Blocked(poor, "insufficient") &&
                ErrorOf(PanelCall(host, "apply", "wallet", id, Money(1, -500), NewOp(), (string)poor["fingerprint"])) == "conflict" && p.Currencies[1] == 120,
                "a balance never goes below zero");
            Assert(Blocked(Preview(Money(1, int.MaxValue)), "overflow"), "a balance never overflows");
            foreach (var bad in new[] { Money(1, 0), Money(4, 5), Money(-1, 5), new Row { ["delta"] = 5 }, new Row { ["currency"] = 1 }, null })
                Assert(ErrorOf(Preview(bad)) == "invalid", "incomplete or impossible request");
            Assert(ErrorOf(PanelCall(host, "preview", "wallet", Guid.NewGuid(), Money(1, 5))) == "invalid", "unknown player");
            Assert(host.WriteEmbeddedCheckpoint() != null, "checkpoint");
        }
        Assert(ErrorOf(WorldServerHost.OfflineVesselAdmin(world, cfg, PanelRequest("preview", "wallet", id, Money(1, 5)))) == "onlineOnly" &&
            ErrorOf(WorldServerHost.OfflineVesselAdmin(world, cfg, PanelRequest("apply", "wallet", id, Money(1, 5), NewOp(), "x"))) == "onlineOnly",
            "a stopped server changes no money");
    }

    private static void TestPlayerWalletStale(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "player-card-wallet-stale", Port = 0, DurableCommandWorld = true };
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), new NullTransport(), cfg);
        var p = AddShorePlayer(host, "Ivan", EconomyEngine.MerchantAnchor(0));
        p.Currencies[0] = 100;
        var preview = PanelCall(host, "preview", "wallet", p.PlayerId, Money(0, 50));
        p.Currencies[0]++;
        string op = NewOp();
        Assert(ErrorOf(PanelCall(host, "apply", "wallet", p.PlayerId, Money(0, 50), op, (string)preview["fingerprint"])) == "conflict" && p.Currencies[0] == 101,
            "a balance changed after the preview is not overwritten");
        Assert(ErrorOf(PanelCall(host, "operation", "wallet", p.PlayerId, null, op)) == "unknown", "a refused change leaves no receipt");
    }

    private static void TestPlayerWalletShared(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "player-card-wallet-shared", Port = 0, DurableCommandWorld = true, UseRealStarterWorld = false };
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), transport, cfg);
        var mate = IdentityCrypto.GenerateIdentity();
        uint net = AuthenticateModClient(host, transport, 92, mate, "Maria", Array.Empty<ModRegistrationRecord>(), out bool rejected);
        Assert(!rejected && net != 0, "fixture joins");
        var online = host.Database.Players[mate.PlayerId];
        var offline = AddShorePlayer(host, "Ivan", EconomyEngine.MerchantAnchor(0));
        var crew = host.Database.Crews[online.CrewId];
        crew.Name = "Seagull"; crew.IsExplicitTeam = true; crew.UseSharedTreasury = true; crew.Treasury[2] = 10;
        crew.MemberPlayerIds.Add(offline.PlayerId); offline.CrewId = crew.CrewId;
        offline.Currencies[2] = 7;

        var preview = PanelCall(host, "preview", "wallet", offline.PlayerId, Money(2, 40));
        Assert(SimpleJson.GetBool(preview, "shared", false) && (string)preview["crew"] == "Seagull" &&
            Convert.ToInt32(preview["before"]) == 10 && Convert.ToInt32(preview["after"]) == 50, "the shared treasury is named");
        transport.Sent.Clear();
        Assert(Applied(PanelCall(host, "apply", "wallet", offline.PlayerId, Money(2, 40), NewOp(), (string)preview["fingerprint"])), "applied");
        Assert(crew.Treasury[2] == 50 && offline.Currencies[2] == 7, "only the treasury changes");
        Assert(transport.Sent.Any(s => s.SessionId == 92 && s.Msg is WalletStateMsg w && w.Shared && w.Currency[2] == 50), "the online crewmate sees the new balance");
        Assert(transport.Sent.Any(s=>s.SessionId==92&&s.Msg is CrewRosterStateMsg roster&&roster.Treasury[2]==50),
            "ordinary crew UI sees the updated treasury even if the selected recipient was offline");

        // Leaving the shared treasury between preview and confirmation is another wallet.
        preview = PanelCall(host, "preview", "wallet", offline.PlayerId, Money(2, 1));
        crew.UseSharedTreasury = false; offline.Currencies[2] = 50;
        Assert(ErrorOf(PanelCall(host, "apply", "wallet", offline.PlayerId, Money(2, 1), NewOp(), (string)preview["fingerprint"])) == "conflict" &&
            offline.Currencies[2] == 50, "the wallet kind is part of the confirmation");
    }

    private static void TestPlayerWalletReceiptCapacity(string tempRoot)
    {
        string world=NewPlayableWorld(tempRoot,"wallet-receipt-capacity");
        using var host=M5OrdinaryStartup(world).Open(new NullTransport());
        var db=host.Database;
        var player=AddShorePlayer(host,"Selected player",EconomyEngine.MerchantAnchor(0));
        var crew=new CrewRecord{CrewId=Guid.NewGuid(),Name="Shared crew",IsExplicitTeam=true,UseSharedTreasury=true,LeaderPlayerId=player.PlayerId};
        crew.MemberPlayerIds.Add(player.PlayerId);db.Crews.Add(crew.CrewId,crew);player.CrewId=crew.CrewId;crew.Treasury[1]=100;
        int filled=0;
        while(CheckpointWriter.HasSidecarRoom(db,2))db.Sidecars.Add("receipt-capacity-"+filled++,Array.Empty<byte>());
        Assert(!db.Sidecars.ContainsKey(EconomyEngine.AdminReceiptHistoryKey)&&CheckpointWriter.HasSidecarRoom(db,1)&&
            !CheckpointWriter.HasSidecarRoom(db,2),"one exact receipt sidecar slot remains");
        var target=Money(1,7);var preview=PanelCall(host,"preview","wallet",player.PlayerId,target);
        Assert(IsClear(preview)&&SimpleJson.GetBool(preview,"shared",false),"shared wallet has a valid preview");
        db.Sidecars.Add("receipt-last-slot-fixture",Array.Empty<byte>());
        ulong before=db.LastOperationId;
        string op=NewOp(),fingerprint=(string)preview["fingerprint"];
        Row Apply()=>PanelCall(host,"apply","wallet",player.PlayerId,target,op,fingerprint);
        Assert(!Applied(Apply())&&crew.Treasury[1]==100&&db.LastOperationId==before&&
            !db.Sidecars.ContainsKey(EconomyEngine.AdminReceiptHistoryKey)&&CheckpointWriter.HasSidecarRoom(db,0),
            "an intervening sidecar reservation refuses a new money mutation before committing WAL");
        Assert(host.WriteEmbeddedCheckpoint()!=null,"full but valid world can still checkpoint");
        Assert(db.Sidecars.Remove("receipt-last-slot-fixture"),"release only the fixture slot");
        preview=PanelCall(host,"preview","wallet",player.PlayerId,target);fingerprint=(string)preview["fingerprint"];
        Assert(Applied(Apply())&&crew.Treasury[1]==107&&db.Sidecars.ContainsKey(EconomyEngine.AdminReceiptHistoryKey),
            "new receipt uses its one available slot");
        before=db.LastOperationId;
        Assert(!CheckpointWriter.HasSidecarRoom(db,1)&&Applied(Apply())&&crew.Treasury[1]==107&&db.LastOperationId==before,
            "known receipt answers repeat even when no extra sidecars fit");
        Assert(host.Economy.CommitAdminWallet(op,fingerprint,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),player.PlayerId,1,7,out _)&&
            crew.Treasury[1]==107&&db.LastOperationId==before,"direct reducer entry resolves prior receipt before attempting a new WAL mutation");
        Assert(host.WriteEmbeddedCheckpoint()!=null,"receipt in reserved slot leaves save valid");
    }

    private static void TestPlayerWalletDowngradeFence(string root)
    {
        const DurableWorldFeatures feature=DurableWorldFeatures.AdminWalletV1;
        var plain=DedicatedWorldProfile.RequiredFeatures;
        var all=plain|DurableWorldLayout.Promotable|DurableWorldFeatures.AdminLabV1;
        var stamp=DurableWorldLayout.Encode(all);
        Assert(DurableWorldLayout.Decode(stamp)==all&&stamp.Length<=DurableWorldLayout.MaxMarkerBytes,"all wallet/admin/LAB features fit marker cap");
        // Another concurrent implementation reserves bit 22 for group vessel movement.
        // On integration exercise that exact full marker too, without depending on its branch.
        if(Enum.IsDefined(typeof(DurableWorldFeatures),(DurableWorldFeatures)(1u<<22)))
            Assert((all&(DurableWorldFeatures)(1u<<22))!=0&&stamp.Length<=DurableWorldLayout.MaxMarkerBytes,"wallet and move fit together");

        string world=NewPlayableWorld(root,"wallet-legacy64-to-fenced66");
        Guid playerId;string legacyOp=NewOp(),legacyFingerprint;ulong oldCut;
        using(var host=M5OrdinaryStartup(world).Open(new NullTransport()))
        {
            var player=AddShorePlayer(host,"Wallet recipient",EconomyEngine.MerchantAnchor(0));
            playerId=player.PlayerId;player.Currencies[1]=100;
            Assert(host.WriteEmbeddedCheckpoint()!=null,"legacy checkpoint before money mutation");
            oldCut=host.Database.LastOperationId;
            var oldPreview=PanelCall(host,"preview","wallet",playerId,Money(1,7));
            legacyFingerprint=(string)oldPreview["fingerprint"];
            long now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using var stream=new MemoryStream();
            using(var w=new BinaryWriter(stream,System.Text.Encoding.UTF8,true))
            {
                // Exact released CrewMutation tag 11 / wallet subtype 64.
                w.Write((byte)11);w.Write((byte)64);w.Write(legacyOp);w.Write(legacyFingerprint);w.Write(now);
                w.Write(playerId.ToByteArray());w.Write(Guid.Empty.ToByteArray());w.Write(1);w.Write(7);
            }
            var legacyRecord=new WalRecord{OperationId=oldCut+1,OpKind=(ushort)WalOpKind.CrewMutation,PlayerId=playerId,UtcMs=now,Facts=stream.ToArray()};
            Assert(WalJournal.RequiredFeatureFor(legacyRecord)==DurableWorldFeatures.None,"released unmarked64 remains readable");
            host.Wal.Append(legacyRecord);
            host.SimulateCrashDispose();
        }
        ulong newCut;string newOp=NewOp();
        using(var host=M5OrdinaryStartup(world).Open(new NullTransport()))
        {
            var db=host.Database;var player=db.Players[playerId];
            Assert(player.Currencies[1]==107&&DiskMarker(world)==plain&&
                EconomyEngine.FindAdminReceipt(db,legacyOp)==legacyFingerprint,
                "old unmarked wallet WAL replay and receipt survive without a retroactive marker");
            Assert(host.WriteEmbeddedCheckpoint()!=null,"checkpoint to isolate a fenced66 crash-cut");
            newCut=db.LastOperationId;
            var intended=Money(1,9);var preview=PanelCall(host,"preview","wallet",playerId,intended);
            Row Apply()=>PanelCall(host,"apply","wallet",playerId,intended,newOp,(string)preview["fingerprint"]);
            var callback=host.Economy.FenceAdminWallet;
            host.Economy.FenceAdminWallet=_=>throw new IOException("injected marker publication failure");
            Assert(!Applied(Apply())&&player.Currencies[1]==107&&db.LastOperationId==newCut&&
                host.Wal.LastOperationId==newCut&&DiskMarker(world)==plain&&
                db.RequiredDurableFeatures==plain&&EconomyEngine.FindAdminReceipt(db,newOp)==null,
                "failed marker write leaves money, WAL, marker and receipts untouched");
            // If marker publication already survived, never remove it to fake a rollback.
            host.Economy.FenceAdminWallet=state=>{callback(state);throw new IOException("after irreversible marker cut");};
            Assert(!Applied(Apply())&&player.Currencies[1]==107&&db.LastOperationId==newCut&&
                host.Wal.LastOperationId==newCut&&DiskMarker(world)==(plain|feature)&&
                db.RequiredDurableFeatures==(plain|feature)&&EconomyEngine.FindAdminReceipt(db,newOp)==null,
                "marker-only cut is legitimate but no wallet operation committed");
            host.Economy.FenceAdminWallet=callback;
            bool markerBeforeFrame=false;
            host.Wal.AfterFrameFlushForTest=()=>markerBeforeFrame=(DiskMarker(world)&feature)!=0;
            Assert(Applied(Apply())&&markerBeforeFrame&&player.Currencies[1]==116,
                "new wallet delta is applied only once the real physical marker precedes its journal frame");
            host.Wal.AfterFrameFlushForTest=null;
            host.SimulateCrashDispose();
        }
        WalJournal.ScanReadOnly(world,newCut,out var records);
        var walletRecords=records.Where(r=>r.Facts.Length>=2&&r.Facts[0]==11&&r.Facts[1]==66).ToArray();
        Assert(walletRecords.Length==1&&WalJournal.RequiredFeatureFor(walletRecords[0])==feature&&
            records.All(r=>r.Facts.Length<2||r.Facts[0]!=11||r.Facts[1]!=64),
            "new wallet uses explicit fenced subtype66: "+string.Join(",",records.Select(r=>r.OperationId+"/"+r.OpKind+"/"+string.Join(".",r.Facts.Take(2)))));

        string old=Environment.GetEnvironmentVariable("SAILWIND_WALLET_BASELINE_DLL");
        void RefuseOldReader()
        {
            if(string.IsNullOrEmpty(old))return;
            foreach(string[] command in new[]{SmokeBoot(world),new[]{"--inspect-world-json",world,"--no-pause"}})
            {
                var before=M4FileSnapshot(world);
                Assert(RunOldServer(old,out string output,command)!=0,"previous binary must refuse protected wallet state: "+output);
                Assert(string.IsNullOrEmpty(ChangedFiles(world,before)),"previous binary cannot change protected wallet files");
            }
        }
        if(!string.IsNullOrEmpty(old))
        {
            string control=NewPlayableWorld(root,"wallet-old-reader-control");
            Assert(RunOldServer(old,out string output,SmokeBoot(control))==0,"old reader opens exact ordinary layout: "+output);
            RefuseOldReader();
        }
        else Console.WriteLine("SKIP actual old wallet reader binary: SAILWIND_WALLET_BASELINE_DLL is not set");
        using(var host=M5OrdinaryStartup(world).Open(new NullTransport()))
        {
            Assert(host.Database.Players[playerId].Currencies[1]==116&&host.Database.RequiredDurableFeatures==(plain|feature)&&
                EconomyEngine.FindAdminReceipt(host.Database,newOp)!=null,"fenced wallet crash replay restores exact money and result");
            Assert(host.WriteEmbeddedCheckpoint()!=null,"new checkpoint retains fenced feature");
            host.SimulateCrashDispose();
        }
        RefuseOldReader();

        string unmarked=NewPlayableWorld(root,"wallet-unmarked-new-record");
        CheckpointWriter.TryLoadLatestValidReadOnly(unmarked,out _,out _,out var cut);
        using(var wal=new WalJournal(unmarked))
        {
            wal.OpenAndScan(cut.LastOperationId,out _);
            wal.BindDurableCommandGate(()=>true,()=>plain|feature);
            wal.Append(new WalRecord{OpKind=(ushort)WalOpKind.CrewMutation,Facts=new byte[]{11,66},UtcMs=1});
        }
        var snapshot=M4FileSnapshot(Path.Combine(unmarked,"operations"));
        AssertLayoutRefused(()=>{using var host=M5OrdinaryStartup(unmarked).Open(new NullTransport());});
        AssertLayoutRefused(()=>WalJournal.ScanReadOnly(unmarked,0,out _));
        AssertLayoutRefused(()=>WalJournal.ScanReadOnlyForTransfer(unmarked,cut.LastOperationId));
        Assert(M4SameFiles(Path.Combine(unmarked,"operations"),snapshot),"all readers preserve a WAL lacking its exact marker");
    }

    private static void TestPlayerWalletRestart(string tempRoot)
    {
        foreach (string mode in new[] { ServerConfig.CrewModeSoloTeams, ServerConfig.CrewModeSingleCrew })
        {
            var cfg = new ServerConfig { WorldId = "player-card-wallet-" + mode, Port = 0, DurableCommandWorld = true, CrewMode = mode };
            string world = Path.Combine(tempRoot, cfg.WorldId), op = NewOp();
            bool single = mode == ServerConfig.CrewModeSingleCrew;
            Guid id;
            int Balance(WorldServerHost host)
            {
                var player = host.Database.Players[id];
                return (single ? host.Database.Crews[player.CrewId].Treasury : player.Currencies)[0];
            }
            using (var host = new WorldServerHost(world, new NullTransport(), cfg))
            {
                var p = AddShorePlayer(host, "Ivan", EconomyEngine.MerchantAnchor(0));
                id = p.PlayerId;
                if (single)
                {
                    var crew = new CrewRecord { CrewId = Guid.NewGuid(), Name = "All", IsGlobalSingleCrew = true, LeaderPlayerId = id };
                    crew.MemberPlayerIds.Add(id); host.Database.Crews[crew.CrewId] = crew; p.CrewId = crew.CrewId;
                }
                Assert(host.WriteEmbeddedCheckpoint() != null, "checkpoint before the change");
                var preview = PanelCall(host, "preview", "wallet", id, Money(0, 150));
                Assert(SimpleJson.GetBool(preview, "shared", !single) == single, mode + ": wallet kind");
                Assert(Applied(PanelCall(host, "apply", "wallet", id, Money(0, 150), op, (string)preview["fingerprint"])) && Balance(host) == 150, mode + ": applied");
                host.SimulateCrashDispose();
            }
            using (var host = new WorldServerHost(world, new NullTransport(), cfg))
            {
                Assert(Balance(host) == 150, mode + ": the journal restores the balance once, got " + Balance(host));
                Assert(Applied(PanelCall(host, "operation", "wallet", id, null, op)), mode + ": the receipt survives");
            }
        }
    }

    private static void TestVanillaItemCatalog()
    {
        var items = VanillaItemCatalog.Items;
        Assert(VanillaItemCatalog.AssemblyHash == SailwindBuildProfile.Assembly107, "exported from the supported game build");
        Assert(items.Count > 300, "several hundred items, got " + items.Count);
        foreach (var item in items.Values)
            Assert(item.Health >= 0 && item.Amount >= 0 && item.Footprint > 0 && !float.IsInfinity(item.Health) &&
                !float.IsInfinity(item.Amount) && !float.IsInfinity(item.Footprint) && item.Name.Length > 0 && item.Category.Length > 0,
                "start values of prefab " + item.Prefab);
        using (var reader = new StreamReader(typeof(Program).Assembly.GetManifestResourceStream("SailwindCoop.Smoke.AdminNativeSpawnDefaults107")))
            foreach (string line in reader.ReadToEnd().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] c = line.Split('|');
                var number = System.Globalization.CultureInfo.InvariantCulture;
                Assert(items.TryGetValue(int.Parse(c[0], number), out var item) && item.SavedId == int.Parse(c[1], number) &&
                    item.Component == c[2] && item.Health == float.Parse(c[3], number) && item.Amount == float.Parse(c[4], number),
                    "independent measurement of slot " + c[0]);
            }
        foreach (string component in new[] { "ShipItemCompass", "ShipItemLight", "ShipItemHammer", "ShipItemCrate", "ShipItemFishingRod", "ShipItemStove" })
            Assert(items.Values.Any(i => i.Component == component), component + " is in the catalog");

        var db = WorldDatabase.CreateDefault("vanilla-item-catalog");
        AdminSpawnCatalogEntry[] Build(System.Collections.Generic.IReadOnlyDictionary<int, ItemTemplate> vanilla, WorldContentCatalog content = null)
            => AdminSpawnCatalog.Build(new ItemCatalogService(), db, content, true, true, nativeMeals: true, vanilla: vanilla);
        var rows = Build(items);
        Assert(rows.Select(r => r.Key).Distinct().Count() == rows.Length, "keys are unique");
        Assert(!rows.Any(r => r.Key.StartsWith("inspect:") && items.ContainsKey(r.NativeId)), "no second, blocked row for an exported item");
        foreach (var item in items.Values)
        {
            var own = rows.Where(r => r.NativeId == item.Prefab).ToArray();
            Assert(own.Length > 0 && own.Any(r => r.CanSpawn) == (item.SavedId == item.Prefab), "prefab " + item.Prefab + " can be given");
            Assert(own.All(r => r.Footprint == item.Footprint && r.Category == item.Category && r.Label.Contains(item.Name)), "row facts of prefab " + item.Prefab);
        }
        AdminSpawnCatalogEntry Row(string key) => rows.Single(r => r.Key == key);
        Assert(Row("vanilla:oakum").CanSpawn && Row("vanilla:oakum").Amount == 200f, "a named row stays");
        Assert(Row("vanilla:empty-bottle-10").Health == 0f && Row("vanilla:empty-bottle-10").Label.StartsWith("Empty native bottle") &&
            Row("vanilla:full-bottle-10").Health == 60f && Row("vanilla:full-bottle-10").Amount == 1f && Row("vanilla:full-bottle-10").CanSpawn,
            "a bottle can be given empty or full");
        Assert(!rows.Single(r => r.Key == "vanilla:full-bottle-59").CanSpawn, "slot 59 saves as another prefab");
        Assert(rows.Where(r => r.Key.StartsWith("vanilla:item-") || r.Key.StartsWith("vanilla:full-")).All(r => r.Provider == "game"),
            "the object editor still finds exactly one 'vanilla' row for a prefab");
        AdminSpawnWire.EncodeListReply(rows.Length, rows.Where(r => r.Provider == "game").Take(AdminSpawnWire.PageSize).ToArray());

        var extras = new ItemTemplate { Prefab = 300, SavedId = 300, Component = "ShipItemSoup", Name = "pot", Category = "furniture", Footprint = 3f, HasExtras = true };
        var medium = new ItemTemplate { Prefab = 301, SavedId = 301, Component = "ShipItem", Name = "table", Category = "furniture", Footprint = 2f };
        var made = Build(new System.Collections.Generic.Dictionary<int, ItemTemplate> { [300] = extras, [301] = medium });
        Assert(made.Single(r => r.NativeId == 300).BlockedReason == "Start state is not known.", "unknown extra state is blocked");
        Assert(made.Single(r => r.NativeId == 300).MaxCount == 1 && made.Single(r => r.NativeId == 301).MaxCount == 4 && Row("vanilla:oakum").MaxCount == 10,
            "large items are given in smaller numbers");

        var content = new WorldContentCatalog { Digest = new byte[32] };
        content.Prefabs.Add(301, new WorldContentCatalog.Product { Key = "x", Box = 301, Unit = 301, Mod = new WorldContentCatalog.ModPackage {
            Registration = new ModRegistrationRecord { ModId = 5, ModGuid = "org.test", ModVersion = "1" } } });
        Assert(!Build(new System.Collections.Generic.Dictionary<int, ItemTemplate> { [301] = medium }, content).Single(r => r.Key == "vanilla:item-301").CanSpawn,
            "a slot of a content pack is not given as the vanilla item");
    }

    private static ItemTemplate ModItem(int prefab, float health = 1f, float amount = 2f, string name = "Mod lamp")
        => new ItemTemplate { Prefab = prefab, SavedId = prefab, Component = "ShipItemMod", Name = name, Health = health, Amount = amount, Footprint = 0.4f };

    private static void IncludeLamp(HelloExtMsg hello)
    {
        hello.Capabilities = new[] { new ModCapabilityEntry { Guid = "fixture.lamp", Version = "1" } };
        hello.ClientPrefabGroups = new[] { new ClientPrefabGroup { OwnerGuid = "fixture.lamp", PrefabIndices = new ushort[] { KemyNavigationWire.FirstPrefab, 25000 }, CatalogDigest = 123 } };
    }

    private static WorldClientSession JoinPlaying(WorldServerHost host, ModApiSmokeTransport transport, uint sid, string name, out PlayerRecord player)
    {
        var identity = IdentityCrypto.GenerateIdentity();
        uint net = AuthenticateModClient(host, transport, sid, identity, name, Array.Empty<ModRegistrationRecord>(), out bool rejected,
            configureSignedHello: (h, _) => { if (host.Config.RequiredModGuids.Contains("fixture.lamp")) IncludeLamp(h); });
        Assert(!rejected, name + " joined");
        player = host.Database.Players[identity.PlayerId];
        player.HasCompletedInitialSpawn = true;
        return host.Sessions.ByNetId[net];
    }

    private static void SendItemPart(WorldServerHost host, uint sid, byte[] part,
        byte channel = PeerExt.InteractiveChannel, LiteNetLib.DeliveryMethod method = LiteNetLib.DeliveryMethod.ReliableOrdered)
    {
        var writer = new LiteNetLib.Utils.NetDataWriter();
        new WorldAdminEnvelopeMsg { SubType = ItemTemplateWire.Subtype, Payload = part }.Serialize(writer);
        byte[] bytes = writer.CopyData();
        host.OnPacketReceived(sid, channel, method, MsgType.WorldAdminEnvelope, new ArraySegment<byte>(bytes));
    }

    private static void TestItemTemplateReport(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "player-card-report", Port = 0, DurableCommandWorld = true, UseRealStarterWorld = false };
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), transport, cfg);
        var session = JoinPlaying(host, transport, 71, "Ivan", out _);
        var parts = ItemTemplateWire.Encode(Enumerable.Range(20000, 130).Select(i => ModItem(i)).ToList());
        Assert(parts.Count == 3 && session.ItemTemplates == null, "nothing is known before the report");

        SendItemPart(host, 71, parts[0]); SendItemPart(host, 71, parts[1]);
        Assert(session.ItemTemplates == null, "an incomplete report is not used");
        SendItemPart(host, 71, parts[2]);
        Assert(session.ItemTemplates.Count == 130 && session.ItemTemplates[20129].Name == "Mod lamp", "the complete report is used");

        SendItemPart(host, 71, parts[0]);
        Assert(session.ItemTemplates == null, "a new report starts over");
        SendItemPart(host, 71, parts[2]); SendItemPart(host, 71, parts[1]); SendItemPart(host, 71, parts[2]);
        Assert(session.ItemTemplates == null, "a skipped part drops the report");
        SendItemPart(host, 71, parts[0]); SendItemPart(host, 71, parts[1]); SendItemPart(host, 71, (byte[])parts[1].Clone());
        SendItemPart(host, 71, parts[2]);
        Assert(session.ItemTemplates == null, "a repeated part drops the report");
        var repeated = ItemTemplateWire.Encode(Enumerable.Range(20000, 64).Concat(new[] { 20000 }).Select(i => ModItem(i)).ToList());
        SendItemPart(host, 71, repeated[0]); SendItemPart(host, 71, repeated[1]);
        Assert(session.ItemTemplates == null, "a prefab repeated in another part drops the report");

        byte[] one = ItemTemplateWire.Encode(new[] { ModItem(20000) })[0];
        SendItemPart(host, 71, one, PeerExt.MarketChannel);
        SendItemPart(host, 71, one, PeerExt.InteractiveChannel, LiteNetLib.DeliveryMethod.ReliableUnordered);
        Assert(session.ItemTemplates == null, "another channel or delivery is ignored");
        session.Stage = PeerJoinStage.WaitingCatchUpAck;
        SendItemPart(host, 71, one);
        Assert(session.ItemTemplates == null, "a report before play is ignored");
        session.Stage = PeerJoinStage.Playing;
        SendItemPart(host, 71, one);
        Assert(session.ItemTemplates.Count == 1, "the next report is accepted");
        SendItemPart(host, 71, ItemTemplateWire.Encode(Array.Empty<ItemTemplate>())[0]);
        Assert(session.ItemTemplates.Count == 0, "a player without mod items reports an empty list");
    }

    private static void TestSharedModItems(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "player-card-mods", RequiredModGuids = { "fixture.lamp" }, Port = 0, DurableCommandWorld = true, UseRealStarterWorld = false };
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), transport, cfg);
        var ivan = JoinPlaying(host, transport, 81, "Ivan", out _);
        var maria = JoinPlaying(host, transport, 82, "Maria", out _);
        void Report(uint sid, params ItemTemplate[] items) { foreach (byte[] part in ItemTemplateWire.Encode(items)) SendItemPart(host, sid, part); }
        AdminSpawnCatalogEntry[] Rows() => host.CurrentAdminSpawnCatalog(ivan);
        AdminSpawnCatalogEntry Find(string key) => Rows().SingleOrDefault(r => r.Key == key);
        string Reason(int prefab) => Find("mod:item-" + prefab).BlockedReason;

        Report(81, ModItem(25000)); Report(82, ModItem(25000));
        var row = Find("mod:item-25000");
        Assert(row.CanSpawn && row.Health == 1f && row.Amount == 2f && row.Category == "mod" && row.Label == "Mod lamp" &&
            row.Provider == "reported" && row.Proof.StartsWith("reported:") && row.Proof.Length == 41 && row.MaxCount == 10, "an item both players have can be given");
        string proof = row.Proof;
        Report(81, ModItem(25000, amount: 5f)); Report(82, ModItem(25000, amount: 5f));
        Assert(Find("mod:item-25000").Amount == 5f && Find("mod:item-25000").Proof != proof, "new values change the proof");

        Report(82, ModItem(25000, amount: 3f));
        Assert(Reason(25000) == "Players have different versions of this item.", "different values are blocked");
        Report(82);
        Assert(Reason(25000) == "Maria does not have this item.", "a missing item names the player");
        Report(81, ModItem(25000), ModItem(25001));
        SendItemPart(host, 82, ItemTemplateWire.Encode(Enumerable.Range(25000, 70).Select(i => ModItem(i)).ToList())[0]);
        Assert(Reason(25000) == "Waiting for Maria's item list." && Reason(25001) == "Waiting for Maria's item list.", "an incomplete report blocks every reported item");

        var alias = ModItem(25002); alias.SavedId = 7;
        var extras = ModItem(25003); extras.HasExtras = true;
        // One item of every kind the server already knows.
        var hammer = VanillaItemCatalog.Items.Values.First(i => i.Component == "ShipItemHammer");
        var pipe = VanillaItemCatalog.Items.Values.First(i => i.Component == "ShipItemPipe");
        var changed = new[]
        {
            alias, extras, ModItem(hammer.Prefab, 9f, 8f, "Better hammer"), ModItem(NativeCaulkCatalog.OakumPrefab, 9f, 8f), ModItem(10, 9f, 8f), ModItem(31, 9f, 8f),
            ModItem(ModConsumable.FirstBox), ModItem(KemyNavigationWire.FirstPrefab, 1f, 0f, "Sextant"),
        };
        var before = Rows();
        Report(81, changed); Report(82, changed);
        Assert(Reason(25002) == "Saved identity differs from the directory slot." && Reason(25003) == "Start state is not known.", "items that would not be saved the same are blocked");
        var better = Find("vanilla:item-" + hammer.Prefab);
        Assert(better.CanSpawn && better.Health == 9f && better.Amount == 8f && better.Label == "Better hammer" && better.Proof.StartsWith("reported:"), "a mod changed a game item for everybody");
        foreach (int id in new[] { NativeCaulkCatalog.OakumPrefab, 10, 31, ModConsumable.FirstBox })
            Assert(Rows().Where(r => r.NativeId == id).Select(r => r.Key + r.Health + r.Amount + r.BlockedReason)
                .SequenceEqual(before.Where(r => r.NativeId == id).Select(r => r.Key + r.Health + r.Amount + r.BlockedReason)), "the server's own rules decide for prefab " + id);
        Assert(Find("mod:item-" + KemyNavigationWire.FirstPrefab).CanSpawn, "a tool without its adapter is an ordinary mod item");
        ivan.ModApis = new[] { KemyNavigationWire.ProvenRegistration() };
        var tool = Find(KemyNavigationWire.Guid + ":native-" + KemyNavigationWire.FirstPrefab);
        Assert(tool.CanSpawn && tool.Kind == AdminSpawnKind.Item && tool.Label == "Sextant" && Rows().Count(r => r.NativeId == KemyNavigationWire.FirstPrefab) == 1,
            "the Kemy row takes the reported values");
        Report(82, changed.Where(i => i.Prefab != KemyNavigationWire.FirstPrefab).ToArray());
        Assert(!Find(KemyNavigationWire.Guid + ":native-" + KemyNavigationWire.FirstPrefab).CanSpawn, "the Kemy row is blocked when a player lacks it");
        Report(82);
        Assert(Find("vanilla:item-" + hammer.Prefab).BlockedReason == "Players have different versions of this item." &&
            Find("vanilla:item-" + pipe.Prefab).CanSpawn, "a game item only one player has changed is blocked, others are not");

        var content = new WorldContentCatalog { Digest = new byte[32] };
        content.Prefabs.Add(25000, new WorldContentCatalog.Product { Key = "x", Box = 25000, Unit = 25000, Mod = new WorldContentCatalog.ModPackage {
            Registration = new ModRegistrationRecord { ModId = 5, ModGuid = "org.test", ModVersion = "1" } } });
        Report(81, ModItem(25000)); Report(82, ModItem(25000));
        Assert(!AdminSpawnCatalog.Build(new ItemCatalogService(), host.Database, content, false, false, reported: host.SharedModItems()).Any(r => r.Key == "mod:item-25000"),
            "a product of a content pack keeps its own row");

        Report(82);
        host.OnPeerDisconnected(82, "test");
        Assert(Find("mod:item-25000").CanSpawn, "a player who left no longer counts");
        Assert(Rows().Select(r => r.Key).Distinct().Count() == Rows().Length, "keys stay unique");
    }

    private static void TestAdminSpawnLayout()
    {
        var at = new Vector3(3, 1.5f, -2);
        float Flat(Vector3 a, Vector3 b) => new Vector3(a.x - b.x, 0, a.z - b.z).magnitude;
        bool Apart(Vector3[] all) => all.Select((p, i) => all.Take(i).All(q => (p - q).magnitude >= 0.8f)).All(ok => ok);
        var deck = AdminSpawnLayout.Find(at,true,3,0.4f,_=>false);
        Assert(deck.Length==3&&deck.All(p=>Flat(p,at)==0&&p.y>at.y&&p.y<=at.y+2.301f)&&Apart(deck),
            "deck gift candidates only use the accepted support column and low height envelope");
        var first=AdminSpawnLayout.Find(at,true,1,0.4f,_=>false);
        var second=AdminSpawnLayout.Find(at,true,2,0.4f,p=>first.Any(q=>(p-q).magnitude<0.8f));
        Assert(second.Length==2&&Apart(first.Concat(second).ToArray())&&second.All(p=>Flat(p,at)==0),"second gift uses only remaining supported column slots");
        Assert(AdminSpawnLayout.Find(at,true,4,0.4f,_=>false)==null&&
            AdminSpawnLayout.Find(at,true,1,0.4f,p=>deck.Any(q=>(p-q).magnitude<0.8f))==null&&
            AdminSpawnLayout.Find(at,false,1,0.4f,_=>true)==null,
            "refuse insufficient deck room instead of an off-hull corner or high stack");
        Assert(Flat(AdminSpawnLayout.Find(at,true,1,5f,_=>false)[0],at)==0,"a single large item uses the exact support column");
        var beds=AdminSpawnLayout.Find(at,true,3,2.06f,_=>false);
        Assert(beds!=null&&beds.Length==3&&beds.All(p=>Flat(p,at)==0&&p.y>at.y)&&Apart(beds),"medium furniture uses the same bounded deck column");
        var shore = AdminSpawnLayout.Find(at, false, 10, 2.5f, _ => false);
        Assert(shore.Length == 10 && Apart(shore) && shore.All(p => Flat(p, at) >= 1.2f), "ashore the items lie around the player");
        Assert(AdminSpawnLayout.Find(at, false, 10, 0.4f, _ => false).All(p => Flat(p, at) < 4f), "small items stay close ashore");
    }

    private sealed class GrantFixture : IDisposable
    {
        internal WorldServerHost Host;
        internal ModApiSmokeTransport Transport = new ModApiSmokeTransport();
        internal WorldClientSession Session;
        internal PlayerRecord Player;
        internal Vector3 Shore = EconomyEngine.MerchantAnchor(0);
        internal string Folder;
        internal ServerConfig Config;

        internal GrantFixture(string root, string name, uint sid = 91)
        {
            Config = new ServerConfig { WorldId = name, Port = 0, DurableCommandWorld = true, UseRealStarterWorld = false };
            Config.RequiredModGuids.Add("fixture.lamp");
            Folder = Path.Combine(root, name);
            Host = new WorldServerHost(Folder, Transport, Config);
            Session = JoinPlaying(Host, Transport, sid, "Ivan", out Player);
            SendItemPart(Host, sid, ItemTemplateWire.Encode(new[] { ModItem(25000, 0.5f, 7f) })[0]);
            Stand(Shore);
        }

        internal void Stand(Vector3 pos)
        {
            SendModWireMsg(Host, Session.SessionId, new PlayerStateMsg { NetId = Session.NetId, Frame = CoordFrame.World, Pos = pos, Rot = Quaternion.identity });
            Host.Tick(Host.ClockMs + 500L);
        }

        internal VesselRecord Board(Vector3 hull)
        {
            var vessel = Host.Database.Vessels.Values.First();
            var bubble = Host.Clusterer.CurrentBubbles[Session.Routing.BubbleId];
            vessel.PrefabIndex = 10; vessel.AssignedBubbleId = bubble.BubbleId; vessel.SimState = VesselSimState.Simulated;
            Session.AboardBoatIndex = vessel.BoatIndex; Session.MirrorPoseVessel = vessel.VesselId; Session.MirrorPoseGeneration = vessel.Generation;
            Player.SupportKind = SupportAnchorKind.Vessel; Player.SupportVesselId = vessel.VesselId;
            Session.MirrorPose = Player.SupportPos = hull;
            return vessel;
        }

        internal Row Preview(string key, int count = 2, string owner = "personal") => PanelCall(Host, "preview", "grant", Player.PlayerId, Item(key, count, owner));
        internal Row Apply(Row preview, string op, string key, int count = 2, string owner = "personal")
            => PanelCall(Host, "apply", "grant", Player.PlayerId, Item(key, count, owner), op, (string)preview["fingerprint"]);
        internal static Row Item(string key, int count, string owner) => new Row { ["key"] = key, ["count"] = count, ["owner"] = owner };
        public void Dispose() => Host.Dispose();
    }

    private static readonly string HammerKey = "vanilla:item-" + VanillaItemCatalog.Items.Values.First(i => i.Component == "ShipItemHammer").Prefab;

    private static uint[] ItemIds(Row reply)
        => ((System.Collections.IEnumerable)reply["itemIds"]).Cast<object>().Select(Convert.ToUInt32).ToArray();

    private static void TestPlayerGrant(string tempRoot)
    {
        using var f = new GrantFixture(tempRoot, "player-card-grant");
        var db = f.Host.Database;
        int count = db.Items.Count; uint next = db.NextItemId;
        var preview = f.Preview(HammerKey);
        Assert(IsClear(preview) && (string)preview["place"] == "shore" && (string)preview["label"] == "hammer" && Convert.ToInt32(preview["count"]) == 2 &&
            (string)((Row)preview["player"])["id"] == f.Player.PlayerId.ToString("N") && (string)preview["world"] == db.WorldId, "the preview says what will happen");
        Assert(db.Items.Count == count && db.NextItemId == next, "the preview changes nothing");

        // The player walks on before the operator confirms.
        var there = f.Shore + new Vector3(5, 0, 0);
        f.Stand(there);
        f.Transport.Sent.Clear();
        string op = NewOp();
        var reply = f.Apply(preview, op, HammerKey);
        Assert(Applied(reply) && Convert.ToInt32(reply["items"]) == 2 && (string)reply["world"] == db.WorldId, "applied: " + ErrorOf(reply));
        uint[] ids = ItemIds(reply);
        var hammer = VanillaItemCatalog.Items.Values.First(i => i.Component == "ShipItemHammer");
        Assert(ids.Length == 2 && db.Items.Count == count + 2 && ids.All(id => db.Items[id] is ItemRecord item && item.PrefabIndex == hammer.Prefab &&
            item.Health == hammer.Health && item.Amount == hammer.Amount && item.MissionIndex == -1 && item.IsSold && item.OwnerPlayerId == f.Player.PlayerId &&
            item.Placement == ItemPlacementKind.WorldShore && (item.LocalPos - there).magnitude < 4f), "the items lie beside the player and belong to them");
        Assert(ids.All(id => f.Transport.Sent.Any(s => s.Msg is SpawnObjectMsg spawn && (uint)spawn.InstanceId == id)), "the items are sent to the players");
        Assert(f.Transport.Sent.Select(s => s.Msg).OfType<SpawnObjectMsg>().Where(s => ids.Contains((uint)s.InstanceId)).All(s => s.Given && !s.Attached),
            "a given item is marked, so that a wall instrument falls instead of hanging in the air");

        Assert(ErrorOf(PanelCall(f.Host, "apply", "grant", f.Player.PlayerId, GrantFixture.Item(HammerKey, 2, "personal"), op, (string)f.Preview(HammerKey, 3)["fingerprint"])) == "conflict",
            "one operation cannot stand for another grant");
        var changed = f.Preview(HammerKey);
        Assert(ErrorOf(f.Apply(changed, NewOp(), HammerKey, 3)) == "conflict", "the number cannot change after the preview");
        Assert(ErrorOf(f.Apply(changed, NewOp(), HammerKey, 2, "public")) == "conflict", "the owner cannot change after the preview");

        var mod = f.Preview("mod:item-25000", 1);
        reply = f.Apply(mod, NewOp(), "mod:item-25000", 1);
        Assert(Applied(reply) && db.Items[ItemIds(reply)[0]] is ItemRecord lamp && lamp.PrefabIndex == 25000 && lamp.Health == 0.5f && lamp.Amount == 7f, "a mod item has its reported values");
        reply = f.Apply(f.Preview(HammerKey, 1, "public"), NewOp(), HammerKey, 1, "public");
        Assert(Applied(reply) && db.Items[ItemIds(reply)[0]].AccessMode == ItemAccessMode.Public, "a public item belongs to nobody");

        // The player leaves and the first reply was lost: the same answer, no second pair.
        var before = db.Items.Count;
        f.Host.OnPeerDisconnected(91, "test");
        reply = f.Apply(preview, op, HammerKey);
        Assert(Applied(reply) && ItemIds(reply).SequenceEqual(ids) && db.Items.Count == before, "the receipt answers a repeated request");
        Assert(Applied(PanelCall(f.Host, "operation", "grant", f.Player.PlayerId, null, op)), "the operation can be looked up");
    }

    private static void TestPlayerCardMovementInterlock(string tempRoot)
    {
        using var f = new GrantFixture(tempRoot, "player-card-movement");
        var db = f.Host.Database;
        var id = f.Player.PlayerId;
        var port = new Row { ["portId"] = 0 };
        Row Move(string mode = "preview", string fingerprint = null) =>
            PanelCall(f.Host, mode, "evacuate", id, port, mode == "apply" ? NewOp() : null, fingerprint);
        var grant = f.Preview(HammerKey, 1);
        var move = Move();
        Assert(IsClear(grant) && IsClear(move), "valid physical placement and forced pier move before takeoff");
        var support = f.Player.SupportPos; var epoch = f.Session.PlayerPoseEpoch;
        int n = db.Items.Count;
        var op = NewOp();
        Assert(Applied(f.Apply(grant, op, HammerKey, 1)), "first valid grant");

        void Verify(string why)
        {
            var blocked = f.Preview(HammerKey, 1);
            Assert(Blocked(blocked, why) && (string)blocked["place"] == "unavailable",
                "world placement must explain " + why + " without claiming a safe shore or deck");
            Assert(Blocked(Move(), why), "forced pier move must explain " + why);
            Assert(!Applied(f.Apply(grant, NewOp(), HammerKey, 1)) &&
                !Applied(Move("apply", (string)move["fingerprint"])), "a pre-flight confirmation cannot move player or cargo");
            Assert(db.Items.Count == n + 1 && f.Player.SupportPos == support && f.Session.PlayerPoseEpoch == epoch,
                "no new cargo, movement, or lost landing witness");
            Assert(Applied(f.Apply(grant, op, HammerKey, 1)) && db.Items.Count == n + 1, "original completed receipt stays available");
            var wallet = PanelCall(f.Host, "preview", "wallet", id, Money(1, 1));
            Assert(IsClear(wallet) && Applied(PanelCall(f.Host,"apply","wallet",id,Money(1,1),NewOp(),(string)wallet["fingerprint"])),
                "independent balance change still works");
        }
        f.Session.AdminFreeBodyFlight = new AdminFreeBodyFlightLease(Guid.NewGuid(), f.Session, db.WorldEpoch, false, default);
        Verify("waitForAdminLandingFirst");
        f.Session.AdminFreeBodyFlight = null;
        f.Session.AdminDirectTeleportPending = true;
        Verify("waitForAdminTeleportFirst");
        f.Session.AdminDirectTeleportPending = false;
        Assert(IsClear(Move()) && IsClear(f.Preview(HammerKey, 1)) && Applied(f.Apply(grant, NewOp(), HammerKey, 1)), "ordinary placement works after the transition");
    }

    private static void TestPlayerCardLandingInterlock(string tempRoot)
    {
        using var f = new GrantFixture(tempRoot, Guid.NewGuid().ToString("N"));
        var id = f.Player.PlayerId;
        var firstPort = new Row { ["portId"] = 0 };
        var otherPort = new Row { ["portId"] = 9 };
        var ready = PanelCall(f.Host, "preview", "evacuate", id, firstPort);
        var otherBefore = PanelCall(f.Host,"preview","evacuate",id,otherPort);
        var grant = f.Preview(HammerKey,1);
        Assert(IsClear(ready)&&IsClear(otherBefore)&&IsClear(grant),"valid previews before the move");
        string op=NewOp(), otherOp=NewOp(), fingerprint=(string)ready["fingerprint"];
        Row First()=>PanelCall(f.Host,"apply","evacuate",id,firstPort,op,fingerprint);
        Assert(Applied(First())&&f.Session.AwaitingPanelLanding,"actual first panel evacuation starts landing fence");
        uint epoch=f.Session.PlayerPoseEpoch;
        int n=f.Host.Database.Items.Count;
        var destination=f.Player.SupportPos;
        var otherPreview=PanelCall(f.Host,"preview","evacuate",id,otherPort);
        Assert(Blocked(otherPreview,"waitForAdminTeleportFirst")&&Blocked(f.Preview(HammerKey,1),"waitForAdminTeleportFirst"),
            "both external physical operations explain the real pending landing");
        Assert(Applied(First())&&f.Session.PlayerPoseEpoch==epoch,"same operation receipt stays available without new epoch");
        Assert(!Applied(PanelCall(f.Host,"apply","evacuate",id,otherPort,otherOp,(string)otherBefore["fingerprint"]))&&
            !Applied(PanelCall(f.Host,"apply","evacuate",id,otherPort,otherOp,(string)otherPreview["fingerprint"]))&&
            !Applied(f.Apply(grant,NewOp(),HammerKey,1))&&f.Host.Database.Items.Count==n&&
            f.Player.SupportPos==destination&&f.Session.PlayerPoseEpoch==epoch,"new command and stale preview cannot race landing");
        var wallet=PanelCall(f.Host,"preview","wallet",id,Money(1,1));
        Assert(IsClear(wallet)&&Applied(PanelCall(f.Host,"apply","wallet",id,Money(1,1),NewOp(),(string)wallet["fingerprint"])),"money is independent of landing");

        Row Read(string mode,params (string key,object value)[] fields)
        {
            var req=new Row{["version"]=1,["entity"]="workbench",["mode"]=mode};
            foreach(var pair in fields)req[pair.key]=pair.value;
            return f.Host.RunPanelRpc(SimpleJson.ParseObject(SimpleJson.SerializeObject(req)));
        }
        var run=(string)Read("status")["runId"];
        string Motion()
        {
            var list=f.Host.RunPanelRpc(new Row{["version"]=1,["entity"]="player",["mode"]="list",["q"]=id.ToString("N"),["limit"]=5});
            var row=((System.Collections.Generic.List<Row>)list["rows"]).Single(x=>(string)x["id"]==id.ToString("N"));
            return SimpleJson.GetString(Read("inspect",("runId",run),("target",row["target"])),"adminMovement","");
        }
        Assert(Motion()=="teleporting","web state sees current post-commit landing");
        // Even after the short movement timer, a panel evacuation must wait for
        // a real accepted pose near the new pier, not old streaming positions.
        f.Session.PendingTeleportGuardUntilMs=0;
        var pose=new PlayerStateMsg{NetId=f.Session.NetId,Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,
            Rot=Quaternion.identity,PoseEpoch=epoch,PoseSequence=f.Session.LastPlayerPoseSequence+1,Pos=destination+Vector3.right*900};
        var rejected=f.Host.UpdatePlayerPoseFromStateExternal(f.Session,pose);
        Assert(rejected==WorldServerHost.PoseResult.Rejected&&f.Session.AwaitingPanelLanding,
            "old loading position does not end the landing: "+rejected);
        Assert(Motion()=="teleporting","inspector retains the pending landing after rejected pose");
        pose.PoseSequence++;pose.Pos=destination;
        var accepted=f.Host.UpdatePlayerPoseFromStateExternal(f.Session,pose);
        Assert(accepted==WorldServerHost.PoseResult.Accepted&&!f.Session.AwaitingPanelLanding,
            "real accepted pier pose ends the landing: "+accepted);
        Assert(Motion()=="none","inspector reads accepted landing completion");
        var after=PanelCall(f.Host,"preview","evacuate",id,otherPort);
        Assert(IsClear(after)&&Applied(PanelCall(f.Host,"apply","evacuate",id,otherPort,otherOp,(string)after["fingerprint"]))&&
            f.Session.AwaitingPanelLanding&&f.Session.PlayerPoseEpoch!=epoch,"a different explicit operation is allowed once landed");
    }

    private static void TestPlayerGiftDeckWireFrame(string root)
    {
        using var f=new GrantFixture(root,"gift-wire-deck-frame");
        // Captured grounded QAD pose on the actual Dhow10 in Unity QA c2d440ce,
        // not an arbitrary point chosen for this assertion.
        var hull=new Vector3(3.47623825f,0.7345581f,-0.864285469f);
        var vessel=f.Board(hull);
        Assert(WorldPortCatalog.ConvertHullLocalToBodyLocal(vessel.PrefabIndex,hull,Quaternion.identity,out var body,out _),
            "surveyed native Dhow hull in body");
        // This legacy transport fixture does not negotiate native food support;
        // the qualified hammer uses the identical physical gift projection path.
        var preview=f.Preview(HammerKey,1);
        Assert(IsClear(preview)&&SimpleJson.GetString(preview,"place","")=="deck","actual supported deck gift: "+SimpleJson.SerializeObject(preview));
        f.Transport.Sent.Clear();
        var result=f.Apply(preview,NewOp(),HammerKey,1);
        Assert(Applied(result),"gift commits one ID");
        uint id=ItemIds(result).Single();
        var item=f.Host.Database.Items[id];
        var spawn=f.Transport.Sent.Where(s=>s.SessionId==f.Session.SessionId).Select(s=>s.Msg).OfType<SpawnObjectMsg>()
            .Single(s=>unchecked((uint)s.InstanceId)==id&&s.Given);
        Assert(item.Placement==ItemPlacementKind.VesselDeck&&item.VesselId==vessel.VesselId&&
            WorldPortCatalog.ConvertBodyLocalToHullLocal(vessel.PrefabIndex,item.LocalPos,item.LocalRot,out _,out _),
            "canonical item stays in saveable BODY-local frame");
        Assert(spawn.Frame==CoordFrame.Boat&&spawn.BoatIndex==vessel.BoatIndex&&
            spawn.IsBaselineItem&&spawn.IsSnapshot&&spawn.Kind==(byte)NetObjKind.Item&&spawn.AuthorRequester==0,
            "Given is a direct server restore, not a live leader pose");
        var packet=new LiteNetLib.Utils.NetDataReader(Protocol.Write(spawn).CopyData());
        var decoded=(SpawnObjectMsg)Protocol.ReadBody((MsgType)packet.GetByte(),packet);
        Assert(decoded!=null&&decoded.Given&&decoded.IsBaselineItem&&decoded.IsSnapshot,
            "the actual protocol retains the direct restore shape");
        // Exercise the production client mapper called by FlushRestoredItems,
        // not an independently invented interpretation of CoordFrame.Boat.
        var restored=SailwindCoop.Sync.DirectItemRestoreRecord.FromSnapshot(decoded,ItemPlacementKind.VesselDeck);
        Assert(restored.ItemId==item.ItemId&&restored.PrefabIndex==item.PrefabIndex&&restored.ItemRevision==item.ItemRevision&&
            (restored.LocalPos-item.LocalPos).sqrMagnitude<0.000001f&&restored.LocalRot.Equals(item.LocalRot),
            "signed restore carries BODY position AND rotation into the record; HULL here would be converted twice");
        // This is the surveyed native transform used by bootstrap reconciliation
        // (RuntimeSmoke pins the actual client call path). The Dhow's saveable
        // body is translated and yawed relative to the hull, so a confused lane
        // cannot accidentally pass an identity-frame test.
        Assert(WorldPortCatalog.ConvertBodyLocalToHullLocal(vessel.PrefabIndex,restored.LocalPos,restored.LocalRot,out var hullPos,out var hullRot)&&
            (hullPos-restored.LocalPos).sqrMagnitude>1f&&Quaternion.Angle(hullRot,restored.LocalRot)>45f,
            "native Dhow restoration really converts a nonidentity body transform");
        Assert(WorldPortCatalog.ConvertHullLocalToBodyLocal(vessel.PrefabIndex,hullPos,hullRot,out var roundtrip,out var roundtripRot)&&
            (roundtrip-item.LocalPos).sqrMagnitude<0.000001f&&Quaternion.Angle(roundtripRot,item.LocalRot)<0.05f,
            "native hull still maps back to durable body position and rotation");
        // The native ray survey on the same live Dhow confirmed this vertical
        // column has a real walk/physical hit, whereas the old first corner
        // (4.101,1.035,-1.489) misses both. Do not invent lateral floor geometry.
        Assert(Math.Abs(hullPos.x-hull.x)<0.001f&&Math.Abs(hullPos.z-hull.z)<0.001f&&
            Math.Abs(hullPos.y-hull.y-0.3f)<0.001f,
            "first unoccupied gift restores into exact measured support column, not an unsurveyed horizontal corner");
    }

    private static void TestPlayerGrantBlocked(string tempRoot)
    {
        using var f = new GrantFixture(tempRoot, "player-card-grant-blocked");
        var db = f.Host.Database;
        f.Player.CrewId = Guid.Empty;
        Assert(Blocked(f.Preview(HammerKey, 1, "crew"), "noCrew"), "no crew");
        Assert(ErrorOf(f.Preview(HammerKey, 0)) == "invalid" && ErrorOf(f.Preview(HammerKey, 11)) == "invalid" && ErrorOf(f.Preview(HammerKey, 1, "me")) == "invalid" &&
            ErrorOf(f.Preview("", 1)) == "invalid", "broken input");
        var bed = VanillaItemCatalog.Items.Values.First(i => i.Footprint > 1f && i.Footprint <= 2.5f);
        Assert(Blocked(f.Preview("vanilla:item-" + bed.Prefab, 5), "tooMany") && !Blocked(f.Preview("vanilla:item-" + bed.Prefab, 4), "tooMany"), "large items");
        var alias = f.Preview("vanilla:item-169", 1);
        Assert(Blocked(alias, "item") && ((string)alias["reason"]).Contains("282") && Blocked(f.Preview("vanilla:item-9999", 1), "item"), "an item that cannot be given has a reason");

        f.Stand(f.Shore + new Vector3(2000, 0, 0));
        Assert(Blocked(f.Preview(HammerKey), "farFromPort"), "far from every port");
        f.Stand(f.Shore);
        f.Session.MirrorPoseAt -= 10000;
        Assert(Blocked(f.Preview(HammerKey), "position"), "an old position");
        f.Stand(f.Shore);
        Assert(IsClear(f.Preview(HammerKey)), "free again");
        f.Player.HasCompletedInitialSpawn = false;
        Assert(Blocked(f.Preview(HammerKey), "position"), "not settled yet");
        f.Player.HasCompletedInitialSpawn = true;

        var ashore = f.Preview(HammerKey);
        var testedHull=new Vector3(3.47623825f,0.7345581f,-0.864285469f);
        var vessel = f.Board(testedHull);
        Assert(ErrorOf(f.Apply(ashore, NewOp(), HammerKey)) == "conflict", "the player boarded a boat after the preview");
        int beforeDeck=db.Items.Count;
        var tooManyPlaces=f.Preview(HammerKey,4);
        Assert(Blocked(tooManyPlaces,"space")&&!Applied(f.Apply(tooManyPlaces,NewOp(),HammerKey,4))&&db.Items.Count==beforeDeck,
            "a batch wider than the qualified support column is refused before allocation");
        var deck = f.Preview(HammerKey, 1);
        Assert(IsClear(deck) && (string)deck["place"] == "deck", "on deck: " + string.Join(",", ((System.Collections.IEnumerable)deck["blocked"]).Cast<object>()));
        Assert(WorldPortCatalog.ConvertHullLocalToBodyLocal(vessel.PrefabIndex,testedHull,Quaternion.identity,out var body,out _),"actual support column body coordinates");
        var reply = f.Apply(deck, NewOp(), HammerKey, 1);
        Assert(Applied(reply) && ItemIds(reply).All(id => db.Items[id] is ItemRecord item && item.Placement == ItemPlacementKind.VesselDeck && item.VesselId == vessel.VesselId &&
            new Vector3(item.LocalPos.x - body.x, 0, item.LocalPos.z - body.z).sqrMagnitude<0.000001f), "items on deck stay in the exact support column");
        Assert(Applied(f.Apply(f.Preview(HammerKey, 2), NewOp(), HammerKey, 2)), "two more low column slots are free");
        Assert(Blocked(f.Preview(HammerKey, 1), "space"), "a full support column is reported");

        f.Host.EnvironmentService.SetPaused(true);
        var paused = f.Preview(HammerKey);
        Assert(Blocked(paused, "paused") && !Blocked(paused, "position"), "a paused world");
        f.Host.EnvironmentService.SetPaused(false);
        f.Session.AdminBodyFlight = (AdminBodyFlightLease)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(AdminBodyFlightLease));
        Assert(Blocked(f.Preview(HammerKey), "returnFromAdminFlightFirst"), "the recipient flies as an operator");
        f.Session.AdminBodyFlight = null;
        AdminSpawnLedger.Receipt Old(int i) => new AdminSpawnLedger.Receipt { Actor = f.Player.PlayerId, RunId = Guid.NewGuid(), OperationId = Guid.NewGuid(),
            Fingerprint = new byte[32], Ids = new[] { 1000000u + (uint)i } };
        byte[] history = db.Sidecars[AdminSpawnLedger.Key];
        db.Sidecars[AdminSpawnLedger.Key] = AdminSpawnLedger.Append(Enumerable.Range(1, AdminSpawnLedger.MaxBatches - 1).Select(Old).ToList(), Old(0));
        Assert(Blocked(f.Preview(HammerKey), "history"), "a full history gives nothing more");
        db.Sidecars[AdminSpawnLedger.Key] = history;
        Assert(!Blocked(f.Preview(HammerKey), "history") && !Blocked(f.Preview(HammerKey), "world"), "free again after the checks");
        f.Host.OnPeerDisconnected(91, "test");
        Assert(Blocked(f.Preview(HammerKey), "offline"), "the player left");

        var old = new ServerConfig { WorldId = "player-card-old-world", Port = 0, UseRealStarterWorld = false };
        using var oldHost = new WorldServerHost(Path.Combine(tempRoot, old.WorldId), new NullTransport(), old);
        var someone = AddShorePlayer(oldHost, "Petr", f.Shore);
        Assert(Blocked(PanelCall(oldHost, "preview", "grant", someone.PlayerId, GrantFixture.Item(HammerKey, 1, "personal")), "world"), "a world without a journal for this");
    }

    private static void TestPlayerGrantRestart(string tempRoot)
    {
        var f = new GrantFixture(tempRoot, "player-card-grant-crash");
        Assert(f.Host.WriteEmbeddedCheckpoint() != null, "checkpoint before the first grant");
        string op = NewOp();
        var preview = f.Preview(HammerKey);
        var reply = f.Apply(preview, op, HammerKey);
        Assert(Applied(reply), "applied: " + ErrorOf(reply));
        uint[] ids = ItemIds(reply);
        f.Host.SimulateCrashDispose();
        using var host = new WorldServerHost(f.Folder, new NullTransport(), f.Config);
        Assert(ids.All(id => host.Database.Items.ContainsKey(id)), "the items survive a crash");
        reply = PanelCall(host, "apply", "grant", f.Player.PlayerId, GrantFixture.Item(HammerKey, 2, "personal"), op, (string)preview["fingerprint"]);
        Assert(Applied(reply) && ItemIds(reply).SequenceEqual(ids), "so does the receipt");
    }

    private static void TestPlayerItemCatalog(string tempRoot)
    {
        using var f = new GrantFixture(tempRoot, "player-card-catalog");
        Row List(params (string Key, object Value)[] fields) => PanelCall(f.Host, "list", "catalog", f.Player.PlayerId, null, null, null, fields);
        System.Collections.Generic.List<Row> RowsOf(Row reply) => ((System.Collections.IEnumerable)reply["rows"]).Cast<Row>().ToList();
        var all = List(("limit", 50));
        Assert((string)all["world"] == f.Host.Database.WorldId && RowsOf(all).Count == 50 && Convert.ToInt32(all["total"]) > 200 && RowsOf(all).All(r => (bool)r["canGive"]), "the list has what can be given");
        var categories = ((System.Collections.IEnumerable)all["categories"]).Cast<string>().ToArray();
        Assert(categories.Distinct().Count() == categories.Length && categories.Contains("mod") && categories.Contains("toolsAndSupplies") && !categories.Contains("scene"), "categories");
        Assert(RowsOf(List(("q", "hamm"))).Any(r => (string)r["key"] == HammerKey && Convert.ToInt32(r["maxCount"]) == 10), "search by name");
        Assert(RowsOf(List(("q", "25000"))).Single()["key"].Equals("mod:item-25000"), "search by number");
        Assert(RowsOf(List(("category", "mod"))).Single()["label"].Equals("Mod lamp"), "category");
        Assert(RowsOf(List(("q", "169"))).All(r => (string)r["key"] != "vanilla:item-169") && RowsOf(List(("q", "169"), ("all", true))).Any(r =>
            (string)r["key"] == "vanilla:item-169" && !(bool)r["canGive"] && ((string)r["reason"]).Length > 0), "blocked items are listed on request");
        Assert(RowsOf(List(("offset", 50), ("limit", 50)))[0]["key"] != RowsOf(all)[0]["key"], "paging");
        Assert(ErrorOf(List(("limit", 51))) == "invalid" && ErrorOf(PanelCall(f.Host, "list", "catalog", Guid.NewGuid(), null)) == "invalid", "broken requests");
        f.Host.OnPeerDisconnected(91, "test");
        Assert(RowsOf(List()).Count == 0 && Blocked(List(), "offline"), "nothing can be given to a player who left");
    }
}
