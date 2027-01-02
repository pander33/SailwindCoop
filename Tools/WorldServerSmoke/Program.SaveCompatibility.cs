using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void RunLegacyCompatibilityMigration(string root)
    {
        Test("Save compatibility C08: exact native pressure rows seed the authoritative genesis", () =>
        {
            var db = WorldDatabase.CreateDefault("climate-test"); db.GameDay = 73;
            const string cells = "com.raddude.climate.PressureCells", systems="com.raddude.climate.PressureSystems";
            var data = new Dictionary<string,string> { [cells]="1|2|3|4|5|6|7|8|9\r\n",
                [systems]="-1|0.25|3\n", ["other.private"]="never publish", [cells+".personal"]="never publish" };
            VanillaExportState.CaptureModData(db,data);
            Assert(db.Sidecars.ContainsKey(ClimateSaveBaseline.ImportedSidecar) && !db.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarClimate), "imported pressure must start with explicit dormant provenance");
            using var r = new BinaryReader(new MemoryStream(db.Sidecars[ClimateSaveBaseline.ImportedSidecar]));
            Assert(r.ReadUInt32()==0x534d4331, "climate storage envelope");
            var msg = new ClimateStateMsg(); msg.Deserialize(new NetDataReader(r.ReadBytes(r.ReadInt32())));
            Assert(msg.Day==73 && msg.Tick==0 && msg.Cells.Length==1 && msg.Cells[0].Velocity.y==4 &&
                msg.Cells[0].MoistureDelta==7 && msg.Cells[0].LifespanDays==9 && msg.PressureSystems.Single().y==0.25f,
                "vendor row order, imported calendar and pre-authority revision");
            Assert(VanillaExportState.ReadModData(db)["other.private"]=="never publish", "opaque sidecar retained privately");
            var reloaded = new ServerModCompatCoordinator(db, new ServerConfig());
            var late = reloaded.BuildBaselineMessages(ModFeatures.Climate).Select(x=>x.Message).OfType<ClimateStateMsg>().Single();
            Assert(late.Day==db.GameDay && late.Cells[0].Radius==5 &&
                !reloaded.BuildBaselineMessages(ModFeatures.None).Any(x=>x.Message is ClimateStateMsg),"late join uses accepted field only for Climate");
            var writer = ClimateWriter(1);
            reloaded.SetPrimaryEconomyLeader(writer.NetId);
            reloaded.ClimateWriterGrant(writer.NetId,writer.SessionId,writer.ModFeatures);
            Assert(ClimateSaveBaseline.ForExport(db)?.Day==73 && !db.Sidecars.ContainsKey(ClimateSaveBaseline.ImportedSidecar),
                "writer election promotes the exact genesis into active weather");
            db.GameDay++;
            try { ClimateSaveBaseline.ForExport(db); throw new Exception("old day was treated as current"); }
            catch(InvalidDataException) { }
            db.Sidecars.Remove(ServerModCompatCoordinator.SidecarClimate);
            db.Sidecars["compat:climate-revision-v1"]=new byte[12];
            try { ClimateSaveBaseline.ForExport(db); throw new Exception("between-day gap allowed stale pressure"); }
            catch(InvalidDataException) { }
            var invalid = WorldDatabase.CreateDefault("invalid");
            try { VanillaExportState.CaptureModData(invalid,new Dictionary<string,string>{{cells,"NaN|2|3|4|5|6|7|8|9"},{systems,"0|1|2"}});
                throw new Exception("incompatible Climate data silently accepted"); }
            catch(InvalidDataException) { }
            Assert(!invalid.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarClimate) && !invalid.Sidecars.ContainsKey(ClimateSaveBaseline.ImportedSidecar), "no partial invalid baseline");
        });

        Test("Save compatibility PM02: dormant imported Climate survives checkpoint reload and calendar changes", () =>
        {
            var cfg = new ServerConfig();
            var db = WorldDatabase.CreateDefault("climate-dormant");
            db.GameDay = 73;
            const string cells = "com.raddude.climate.PressureCells", systems = "com.raddude.climate.PressureSystems";
            var native = new Dictionary<string,string> { [cells]="01|2|3|4|5|6|7|8|9\r\n",
                [systems]="-1|0.2500|3\n", ["other.private"]="opaque" };
            VanillaExportState.CaptureModData(db,native);
            var c = new ServerModCompatCoordinator(db,cfg);
            Assert(WeatherField(c)?.Day == 73, "the current imported field remains available before Playing");
            var vanilla = ClimateWriter(1); vanilla.ModFeatures=ModFeatures.None;
            c.SetPrimaryEconomyLeader(vanilla.NetId);
            Assert(c.ClimateWriterGrant(vanilla.NetId,vanilla.SessionId,vanilla.ModFeatures)==null, "vanilla authority has no Climate grant");
            db.GameDay++;
            c.OnClimateCalendarChanged(73);
            using var cp=new CheckpointWriter(Path.Combine(root,"climate-dormant-reload"));
            cp.AcquireWorldLock(); cp.WriteCheckpoint(db,Array.Empty<OperationReceiptRecord>());
            Assert(cp.TryLoadLatestValid(out var reloaded,out _,out _), "dormant checkpoint reload");
            c=new ServerModCompatCoordinator(reloaded,cfg);
            Assert(WeatherField(c)==null, "retired imported weather is not a current Playing baseline");
            var output=VanillaExportState.ReadModData(reloaded);
            output[cells]="stale live state"; output[systems]="stale disk state";
            ClimateSaveBaseline.WriteNativeForExport(output,ClimateSaveBaseline.ForExport(reloaded),reloaded,VanillaExportState.ReadModData(reloaded));
            Assert(output.Count==native.Count && native.All(kv=>output[kv.Key]==kv.Value), "inactive weather and opaque fields must round-trip exactly");

            // Rewinding the calendar cannot resurrect a retired field. Activating its
            // actual writer now, before a new observation, must fence native export.
            reloaded.GameDay=73; c.OnClimateCalendarChanged(74);
            Assert(WeatherField(c)==null && ClimateSaveBaseline.ForExport(reloaded)==null, "dormant rewind keeps only private original data");
            for(int i=0;CheckpointWriter.HasSidecarRoom(reloaded,1);i++)
                reloaded.Sidecars.Add("climate-fixture-"+i,Array.Empty<byte>());
            int sidecarCount=reloaded.Sidecars.Count;
            var writer=ClimateWriter(2); c.SetPrimaryEconomyLeader(writer.NetId);
            c.ClimateWriterGrant(writer.NetId,writer.SessionId,writer.ModFeatures);
            Assert(reloaded.Sidecars.Count==sidecarCount && CheckpointWriter.HasSidecarRoom(reloaded,0),
                "activation trades dormant slot for the active revision fence at exact capacity");
            c.SetPrimaryEconomyLeader(0); c=new ServerModCompatCoordinator(reloaded,cfg);
            try { ClimateSaveBaseline.ForExport(reloaded); throw new Exception("active writer gap after restart allowed stale pressure"); }
            catch(InvalidDataException) { }
            c.SetPrimaryEconomyLeader(writer.NetId);
            Assert(c.HandleModMessage(Weather(73,1,77),writer,null,new[]{writer}), "legacy Climate writer can still publish after activation");
            Assert(reloaded.Sidecars.Count==sidecarCount && CheckpointWriter.HasSidecarRoom(reloaded,0),
                "publication trades the active revision slot for the current field");
            var fresh=ClimateSaveBaseline.ForExport(reloaded);
            Assert(fresh?.PressureSystems.Single().x==77, "new accepted field is the export source");
            c.SetPrimaryEconomyLeader(0);
            reloaded.GameDay++; c.OnClimateCalendarChanged(73);
            try { ClimateSaveBaseline.ForExport(reloaded); throw new Exception("losing an active writer removed the export fence"); }
            catch(InvalidDataException) { }
        });
        Test("Save compatibility PM02: legacy Climate checkpoint without provenance stays conservative", () =>
        {
            var cfg=new ServerConfig();
            var db=WorldDatabase.CreateDefault("climate-legacy-active");
            db.GameDay=41;
            VanillaExportState.CaptureModData(db,new Dictionary<string,string>{
                ["com.raddude.climate.PressureCells"]="",["com.raddude.climate.PressureSystems"]="1|2|3"});
            db.Sidecars[ServerModCompatCoordinator.SidecarClimate]=db.Sidecars[ClimateSaveBaseline.ImportedSidecar];
            db.Sidecars.Remove(ClimateSaveBaseline.ImportedSidecar);
            var c=new ServerModCompatCoordinator(db,cfg);
            Assert(ClimateSaveBaseline.ForExport(db)?.Day==41,"old accepted or ambiguous field is active");
            db.GameDay++; c.OnClimateCalendarChanged(41);
            c=new ServerModCompatCoordinator(db,cfg);
            try { ClimateSaveBaseline.ForExport(db); throw new Exception("old revision marker was incorrectly downgraded"); }
            catch(InvalidDataException) { }
        });

        Test("Save compatibility C18: large catalog permits valid legacy and fresh spawns but rejects an unknown belt before the one-shot ledger", () =>
        {
            string dir=Path.Combine(root,"save-overflow-commit"); Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir,ItemCatalogService.OverrideFileName),
                "{\"items\":["+string.Join(",",Enumerable.Range(6000,257).Select(i=>"{\"prefabIndex\":"+i+"}"))+"]}");
            var t=new ModApiSmokeTransport();
            using var host=new WorldServerHost(dir,t,new ServerConfig{WorldId="overflow-commit",Port=0,UseRealStarterWorld=false,ShareMods=false,AllowOldCharacters=true});
            var old=IdentityCrypto.GenerateIdentity();
            var legacy=SampleLegacyPayload(seed:61,emptyBelt:true);
            AuthenticateModClient(host,t,611,old,"OverflowGuest",Array.Empty<ModRegistrationRecord>(),out var handshakeRejected,
                configureSignedHello:(h,_)=>h.SupportsInteractiveSpawn=true, finishScopedBootstrap:()=>
            {
                var offer=t.Sent.Where(x=>x.SessionId==611).Select(x=>x.Msg).OfType<SpawnOptionsMsg>().Single();
                // Protocol 163 uses a bounded hint and the admitted local catalog.
                // Overflow alone must not reject an otherwise valid old character.
                Assert(offer.AllowOldCharacters && offer.ExtraKnownPrefabs.SequenceEqual(Enumerable.Range(6000,256)),
                    "large catalog supplies a bounded sorted hint");
                // A genuinely absent item still rejects the entire import, not
                // just that belt slot, leaving the one-shot ledger untouched.
                var initial=host.Database.Players[old.PlayerId];
                uint nextItem=host.Database.NextItemId;
                legacy.BeltItems=new[] {
                    new LegacyBeltItemDto{Slot=0,PrefabIndex=80,Health=1f,Amount=1f,IsSold=true,ExtraValues=new float[5]},
                    new LegacyBeltItemDto{Slot=2,PrefabIndex=6257,Health=1f,Amount=1f,IsSold=true,ExtraValues=new float[5]}
                };
                SendModWireMsg(host,611,new SpawnSelectMsg{OptionId=1,Region=0,LegacyCharacter=legacy});
                Assert(!initial.HasCompletedInitialSpawn && !LegacyCharacterImport.HasImported(host.Database,old.PlayerId) &&
                    initial.BeltItemIds.All(id=>id==0) && host.Database.NextItemId==nextItem &&
                    !host.Database.Items.Values.Any(i=>i.PrefabIndex==6257),
                    "unknown item refuses atomically without consuming the old-character import");
                // Retry the same profile with an ordinary empty belt and no new
                // import marker. It must now succeed despite the 257-item list.
                legacy.BeltItems=Array.Empty<LegacyBeltItemDto>();
                SendModWireMsg(host,611,new SpawnSelectMsg{OptionId=1,Region=0,LegacyCharacter=legacy});
            });
            Assert(!handshakeRejected && !t.Disconnects.Any(x=>x.SessionId==611) &&
                LegacyCharacterImport.HasImported(host.Database,old.PlayerId) &&
                host.Database.Players[old.PlayerId].HasCompletedInitialSpawn &&
                host.Database.Players[old.PlayerId].Currencies.SequenceEqual(legacy.Currencies),
                "valid old character may retry and commit exactly once despite catalog size");
            var fresh=IdentityCrypto.GenerateIdentity();
            AuthenticateModClient(host,t,612,fresh,"FreshGuest",Array.Empty<ModRegistrationRecord>(),out handshakeRejected,
                configureSignedHello:(h,_)=>h.SupportsInteractiveSpawn=true,finishScopedBootstrap:()=>
                    SendModWireMsg(host,612,new SpawnSelectMsg{OptionId=1,Region=0}));
            Assert(!handshakeRejected && host.Database.Players[fresh.PlayerId].HasCompletedInitialSpawn &&
                !LegacyCharacterImport.HasImported(host.Database,fresh.PlayerId), "large catalog must not block a fresh spawn");
        });

        Test("Save compatibility C10: legacy belt trio needs negotiated identity at commit with or without override", () =>
        {
            foreach (bool proven in new[]{false,true})
            {
                string dir=Path.Combine(root,"save-kemy-commit-"+proven); Directory.CreateDirectory(dir);
                if (!proven) File.WriteAllText(Path.Combine(dir,ItemCatalogService.OverrideFileName),
                    "{\"items\":[{\"prefabIndex\":830},{\"prefabIndex\":831},{\"prefabIndex\":832}]}");
                var t=new ModApiSmokeTransport();
                using var host=new WorldServerHost(dir,t,new ServerConfig{WorldId="kemy-"+proven,Port=0,UseRealStarterWorld=false,ShareMods=false,AllowOldCharacters=true});
                var guest=IdentityCrypto.GenerateIdentity();
                var payload=SampleLegacyPayload(seed:62,emptyBelt:true);
                payload.BeltItems=Enumerable.Range(830,3).Select((id,i)=>new LegacyBeltItemDto{Slot=(byte)i,PrefabIndex=id,
                    Health=1f,Amount=1f,IsSold=true,ExtraValues=new float[5]}).ToArray();
                AuthenticateModClient(host,t,613,guest,"KemyGuest",Array.Empty<ModRegistrationRecord>(),out var rejected,
                    configureSignedHello:(h,_)=>h.SupportsInteractiveSpawn=true,finishScopedBootstrap:()=>
                {
                    Assert(host.Sessions.TryGetBySessionId(613,out var session),"authenticated session missing");
                    // C03 owns admission proof. Exercise both outputs of that stage without any installed vendor mod.
                    if(proven) session.EffectiveModApis=new[]{new NegotiatedModApiEntry{ModId=ModIdHasher.ComputeModId("com.larsonlogistics.sailwind.navsuite"),SchemaVersion=1,NegotiatedFlags=0x40100u}};
                    SendModWireMsg(host,613,new SpawnSelectMsg{OptionId=1,Region=0,LegacyCharacter=payload});
                });
                var p=host.Database.Players[guest.PlayerId];
                Assert(!rejected && LegacyCharacterImport.HasImported(host.Database,guest.PlayerId)==proven && p.HasCompletedInitialSpawn==proven,
                    "no Kemy evidence must not consume the import marker");
                if(proven) for(int i=0;i<3;i++) Assert(host.Database.Items[p.BeltItemIds[i]].PrefabIndex==830+i, "Kemy belt slot "+i);
                else Assert(t.Disconnects.Any(x=>x.SessionId==613 && x.Detail.Contains("Kemy")), "explicit Kemy reason");
            }
        });

        Test("PM03 legacy hammock: checkpoint rejoin and native writeback adopt only positive exact rows", () =>
        {
            const string prefix = "vendor.hung.";
            var db = WorldDatabase.CreateDefault("hammock-before-HAM1");
            foreach (uint id in new uint[] {117, 118, 119, 121, 122, 123, 124})
                db.Items[id] = new ItemRecord { ItemId=id, PrefabIndex=100, Placement=ItemPlacementKind.WorldShore };
            db.Items[121].Placement = ItemPlacementKind.Tombstone;
            db.Items[123].Placement = ItemPlacementKind.PlayerBelt;
            // Real pre-HAM1 payload: instance, hung geometry (never a deletion marker), oven door.
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(0x534D4331u);
                writer.Write(7);
                foreach (uint id in new uint[]{117,119,120,121,122,123,124})
                {
                    writer.Write(id);
                    writer.Write(id==119 ? "" : "accepted-legacy-geometry");
                    writer.Write((byte)(id==119 ? 2 : 0));
                }
                db.Sidecars[ServerModCompatCoordinator.SidecarItemDetails] = stream.ToArray();
            }
            using var cp = new CheckpointWriter(Path.Combine(root,"hammock-before-HAM1"));
            cp.AcquireWorldLock(); cp.WriteCheckpoint(db,Array.Empty<OperationReceiptRecord>());
            Assert(cp.TryLoadLatestValid(out db,out _,out _), "old checkpoint could not reload");
            var coordinator = new ServerModCompatCoordinator(db,new ServerConfig());
            var baseline = coordinator.BuildBaselineMessages().Select(x=>x.Message).OfType<ItemStateMsg>().ToArray();
            Assert(baseline.Any(x=>x.InstanceId==117 && x.PrefabIndex==100 && x.Details.Hammock=="accepted-legacy-geometry") &&
                baseline.Any(x=>x.InstanceId==119 && x.Details.OvenDoor==2 && x.Details.Hammock==null),
                "legacy network rejoin lost the accepted geometry or oven state");
            var native = new Dictionary<uint,int>{{117,100},{118,100},{119,100},{120,100},{121,100},{122,99},{123,100}};
            var output = Enumerable.Range(117,8).ToDictionary(i=>prefix+i,i=>"stale-original");
            output["unowned.117"]="opaque-control";
            HammockSaveLedger.ApplyNative(db,output,native,null);
            Assert(output[prefix+"117"]=="stale-original" && output["unowned.117"]=="opaque-control",
                "legacy content without a verified namespace cannot claim any key");
            HammockSaveLedger.ApplyNative(db,output,native,prefix);
            Assert(output[prefix+"117"]=="accepted-legacy-geometry",
                "checkpoint rejoin has accepted-legacy-geometry but native export returned "+output[prefix+"117"]);
            Assert(output["unowned.117"]=="opaque-control" && Enumerable.Range(118,7).All(i=>output[prefix+i]=="stale-original"),
                "absent/oven-only, missing, tombstoned, prefab-mismatched, stowed or non-exported identities must remain untouched");
            // New per-instance evidence wins even if old bytes survive unchanged beside it.
            HammockSaveLedger.CaptureNativePrefix(db,prefix);
            Assert(HammockSaveLedger.Write(db,new Dictionary<uint,HammockSaveLedger.Row>{
                [117]=new HammockSaveLedger.Row{ Prefab=100, State="" },
                [122]=new HammockSaveLedger.Row{ Prefab=99, State="not-this-prefab" }}), "write current HAM2");
            native[122]=100; native[124]=100;
            HammockSaveLedger.ApplyNative(db,output,native,null);
            Assert(!output.ContainsKey(prefix+"117") && output[prefix+"122"]=="stale-original" && output[prefix+"124"]=="accepted-legacy-geometry",
                "HAM2 is authoritative per instance, and its verified namespace also covers other old positives");
            db.Items[124].PrefabIndex=101; native[124]=101;
            coordinator.RecordCompatItemDetails(124,null);
            Assert(!coordinator.TryGetCompatItemDetails(124,out _,out _),"an instance rebound to another prefab must drop the old positive");
            output[prefix+"124"]="control-on-successor";
            HammockSaveLedger.ApplyNative(db,output,native,null);
            Assert(output[prefix+"124"]=="control-on-successor","a fresh load of the legacy sidecar must not rebind the retired geometry");
            Assert(new ServerModCompatCoordinator(db,new ServerConfig()).TryGetCompatItemDetails(117,out var state,out _) && state=="",
                "HAM2 tombstone wins on the next network join too");

            // Unlike an absent historical row, a new authoritative despawn is evidence.
            // Load the old positive while the item is live, as it would be in a running world.
            db.Items[123].Placement=ItemPlacementKind.WorldShore;
            coordinator=new ServerModCompatCoordinator(db,new ServerConfig());
            db.Items[123].Placement=ItemPlacementKind.Tombstone;
            coordinator.RemoveCompatItemDetails(123);
            native.Remove(123);
            HammockSaveLedger.ApplyNative(db,output,native,null);
            Assert(!output.ContainsKey(prefix+"123"),"an observed despawn of a legacy positive must not resurrect the original native key");
            // A new tombstone proves a despawn happened, not that the old native key
            // belonged to that canonical instance. A contradictory source prefab vetoes.
            foreach (int originalPrefab in new[]{99,0,100})
            {
                output[prefix+"123"]="source-geometry";
                HammockSaveLedger.ApplyNative(db,output,native,null,new Dictionary<uint,int>{{123,originalPrefab}});
                Assert(output.ContainsKey(prefix+"123")==(originalPrefab!=100),
                    "despawn must erase only the exact old native identity; source prefab="+originalPrefab);
            }
        });

        Test("PM03 legacy hammock: vessel restore direct spawn never publishes stowed positive geometry", () =>
        {
            var transport = new ModApiSmokeTransport();
            using var host = new WorldServerHost(Path.Combine(root,"hammock-direct-restore"),transport,
                new ServerConfig{WorldId="hammock-direct-restore",Port=0,UseRealStarterWorld=false,ShareMods=false});
            var db = host.Database;
            var vessel = new VesselRecord{VesselId=Guid.NewGuid(),BoatIndex=26};
            db.Items[117] = new ItemRecord{ItemId=117,PrefabIndex=100,Placement=ItemPlacementKind.VesselDeck,VesselId=vessel.VesselId};
            db.Items[118] = new ItemRecord{ItemId=118,PrefabIndex=100,Placement=ItemPlacementKind.Container,ParentItemId=112};
            db.Items[112] = new ItemRecord{ItemId=112,PrefabIndex=101,Placement=ItemPlacementKind.VesselDeck,VesselId=vessel.VesselId};
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(0x534D4331u); writer.Write(2);
                foreach(uint id in new uint[]{117,118})
                { writer.Write(id); writer.Write("legacy-positive"); writer.Write((byte)2); }
                db.Sidecars[ServerModCompatCoordinator.SidecarItemDetails]=stream.ToArray();
            }
            host.ModCompat.BindDatabase(db,host.Config);
            var build=typeof(WorldServerHost).GetMethod("BuildDirectItemSpawnMsg",BindingFlags.Instance|BindingFlags.NonPublic);
            SpawnObjectMsg Spawn(uint id) => (SpawnObjectMsg)build.Invoke(host,new object[]{db.Items[id],vessel});
            Assert(Spawn(117).Details.Hammock=="legacy-positive","direct vessel snapshot must retain the loose legacy state");
            var nested=Spawn(118);
            Assert(nested.CrateId==112 && nested.Details.Hammock==null && nested.Details.OvenDoor==2,
                "direct snapshot of a nested item must not send stale positive geometry or wipe independent oven state");
            host.ModCompat.RecordCompatItemDetails(118,new ItemDetails{Hammock=""});
            nested=Spawn(118);
            Assert(nested.Details.Hammock=="" && nested.Details.OvenDoor==2,"an explicit HAM2 unhang remains authoritative even for a stowed item");
        });

        Test("Save compatibility C09: explicit unhang survives server restart and emits an empty native baseline", () =>
        {
            var db=WorldDatabase.CreateDefault("hammock-restart"); var cfg=new ServerConfig();
            db.Items[117]=new ItemRecord{ItemId=117,PrefabIndex=100,Placement=ItemPlacementKind.WorldShore};
            db.Items[118]=new ItemRecord{ItemId=118,PrefabIndex=100,Placement=ItemPlacementKind.WorldShore};
            HammockSaveLedger.SeedForSolo(db,"vendor.hung.",
                new Dictionary<string,string>{{"vendor.hung.117","old"},{"vendor.hung.999","not an item"},{"vendor.hung.private","opaque"}},
                new Dictionary<uint,int>{{117,100},{118,100}});
            Assert(HammockSaveLedger.Read(db).Count==1 && HammockSaveLedger.Read(db)[117].State=="old","only exact native instance enters authoritative baseline");
            var c=new ServerModCompatCoordinator(db,cfg);
            Assert(c.TryGetCompatItemDetails(117,out var seeded,out _) && seeded=="old","authoritative initial geometry before first Playing");
            c.RecordCompatItemDetails(117,new ItemDetails{Hammock=""});
            c.RecordCompatItemDetails(118,new ItemDetails{OvenDoor=2});
            HammockSaveLedger.CaptureNativePrefix(db,"vendor.hung.");
            using var cp=new CheckpointWriter(Path.Combine(root,"hammock-restart"));
            cp.AcquireWorldLock(); cp.WriteCheckpoint(db,Array.Empty<OperationReceiptRecord>());
            Assert(cp.TryLoadLatestValid(out var restarted,out _,out _),"checkpoint reload");
            c=new ServerModCompatCoordinator(restarted,cfg);
            Assert(c.TryGetCompatItemDetails(117,out var state,out _) && state=="","unhang must survive durable reload");
            var list=c.BuildBaselineMessages().Select(x=>x.Message).OfType<ItemStateMsg>().ToArray();
            Assert(list.Any(x=>x.InstanceId==117 && x.Details.Hammock=="") &&
                list.Any(x=>x.InstanceId==118 && x.Details.Hammock==null),"empty tombstone differs from unavailable oven-only state");
            c.RecordCompatItemDetails(117,new ItemDetails{Hammock="rehung"});
            var output=new Dictionary<string,string>{{"vendor.hung.117","old"},{"vendor.hung.118","opaque"},{"another.117","opaque"}};
            HammockSaveLedger.ApplyNative(restarted,output,new Dictionary<uint,int>{{117,100},{118,100}},null);
            Assert(output["vendor.hung.117"]=="rehung" && output["vendor.hung.118"]=="opaque" && output["another.117"]=="opaque","rehang updates only observed native key");
            c.RecordCompatItemDetails(117,new ItemDetails{Hammock=""});
            foreach(var placement in new[]{ItemPlacementKind.PlayerBelt,ItemPlacementKind.Container})
            {
                restarted.Items[117].Placement=placement;
                Assert(!c.BuildBaselineMessages().Select(x=>x.Message).OfType<ItemStateMsg>().Any(x=>x.InstanceId==117),"no global stowed placement packet");
                output["vendor.hung.117"]="old";
                HammockSaveLedger.ApplyNative(restarted,output,new Dictionary<uint,int>{{117,100}},null);
                Assert(!output.ContainsKey("vendor.hung.117") && output["another.117"]=="opaque","stowed tombstone applies locally");
            }
            output["vendor.hung.117"]="rehung";
            HammockSaveLedger.ApplyNative(restarted,output,new Dictionary<uint,int>{{117,99}},null);
            Assert(output["vendor.hung.117"]=="rehung","different prefab does not inherit tombstone");
        });
        Test("Save compatibility C09: full effective checkpoint sidecar capacity is never exceeded", () =>
        {
            var db=WorldDatabase.CreateDefault("hammock-full");
            while(CheckpointWriter.HasSidecarRoom(db,1)) db.Sidecars["test:"+db.Sidecars.Count]=new byte[]{0};
            int before=db.Sidecars.Count;
            var rows=new Dictionary<uint,HammockSaveLedger.Row>{{117,new HammockSaveLedger.Row{Prefab=100,State=""}}};
            Assert(!HammockSaveLedger.Write(db,rows),"full world refuses a new ledger");
            Assert(db.Sidecars.Count==before && CheckpointWriter.HasSidecarRoom(db,0),"full world must not allocate an uncheckpointable ledger");
            var second=WorldDatabase.CreateDefault("hammock-full-existing");
            HammockSaveLedger.CaptureNativePrefix(second,"vendor.hung.");
            HammockSaveLedger.Write(second,rows);
            while(CheckpointWriter.HasSidecarRoom(second,1)) second.Sidecars["test:"+second.Sidecars.Count]=new byte[]{0};
            before=second.Sidecars.Count;
            rows[117].State="rehung"; Assert(HammockSaveLedger.Write(second,rows),"reserved slot remains writable");
            Assert(second.Sidecars.Count==before && HammockSaveLedger.Read(second)[117].State=="rehung","existing reserved ledger updates at exact cap");
            second.Items[119]=new ItemRecord{ItemId=119,PrefabIndex=100,Placement=ItemPlacementKind.WorldShore};
            var coordinator=new ServerModCompatCoordinator(second,new ServerConfig());
            coordinator.RecordCompatItemDetails(119,new ItemDetails{Hammock="new"});
            Assert(second.Sidecars.Count==before && CheckpointWriter.HasSidecarRoom(second,0) &&
                HammockSaveLedger.Read(second)[119].State=="new","real mutation does not allocate the old duplicate sidecar");
            try { HammockSaveLedger.ApplyNative(db,new Dictionary<string,string>(),new Dictionary<uint,int>(),"vendor.hung.");
                throw new Exception("native writeback at exact cap did not fail safely"); }
            catch(InvalidDataException ex){Assert(ex.Message.Contains("sidecar"),"explicit capacity error");}
            string large=new string((char)0x3042,512);
            var oversized=Enumerable.Range(1,11100).ToDictionary(i=>(uint)i,i=>new HammockSaveLedger.Row{Prefab=100,State=large});
            Assert(!HammockSaveLedger.Write(second,oversized) && second.Sidecars.Count==before &&
                CheckpointWriter.HasSidecarRoom(second,0) && HammockSaveLedger.Read(second)[119].State=="new",
                "overflow marks the existing record without adding a key or erasing prior rows");
            try { HammockSaveLedger.ApplyNative(second,new Dictionary<string,string>(),new Dictionary<uint,int>(),null);
                throw new Exception("incomplete projection did not refuse writeback"); }
            catch(InvalidDataException ex){Assert(ex.Message.Contains("durable bound"),"explicit incomplete error");}
        });
        foreach (var size in new[]{ 0, 256, 257 })
        {
            Test("Save compatibility C10/C18: precise Kemy identity and full catalog "+size, () =>
            {
                string dir=Path.Combine(root,"save-catalog-"+size);
                Directory.CreateDirectory(dir);
                // Include one high Herald ID explicitly, independent of the test host content pack.
                var ids=Enumerable.Range(5000,Math.Max(0,size-1)).Concat(new[]{830,831,832,24640}).ToArray();
                File.WriteAllText(Path.Combine(dir,ItemCatalogService.OverrideFileName),
                    "{\"items\":["+string.Join(",",ids.Select(i=>"{\"prefabIndex\":"+i+",\"name\":\"item\",\"category\":\"misc\"}"))+"]}");
                var transport = new ModApiSmokeTransport();
                using var host = new WorldServerHost(dir,transport,new ServerConfig{WorldId="catalog-"+size,UseRealStarterWorld=false,Port=0,ShareMods=false});
                var session = new WorldClientSession();
                var collect=typeof(WorldServerHost).GetMethod("CollectExtraKnownBeltPrefabs",BindingFlags.Instance|BindingFlags.NonPublic);
                int[] Read() => (int[])collect.Invoke(host,new object[]{session});
                if (size==0)
                {
                    Assert(!Read().Contains(830), "item catalog override cannot bypass exact Kemy agreement");
                    session.EffectiveModApis=new[]{new NegotiatedModApiEntry{ModId=ModIdHasher.ComputeModId("com.larsonlogistics.sailwind.navsuite"),SchemaVersion=1,NegotiatedFlags=0x40100u}};
                    var proven=Read();
                    Assert(new[]{830,831,832}.All(proven.Contains),"all three audited Kemy templates were advertised");
                    return;
                }
                var list=Read();
                if(size==256) Assert(list!=null && list.Length==256 && list.Contains(24640),"256 exact entries, including high IDs");
                else Assert(list!=null && list.Length<=256,"large catalog keeps the bounded offer; verified client inventory supplies the remaining item IDs");
            });
        }
    }
}
