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
            Assert(db.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarClimate), "existing compat baseline must exist at genesis");
            using var r = new BinaryReader(new MemoryStream(db.Sidecars[ServerModCompatCoordinator.SidecarClimate]));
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
            Assert(!invalid.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarClimate), "no partial invalid baseline");
        });

        Test("Save compatibility C18: overflow refuses a legacy spawn before the one-shot ledger; a fresh spawn still joins", () =>
        {
            string dir=Path.Combine(root,"save-overflow-commit"); Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir,ItemCatalogService.OverrideFileName),
                "{\"items\":["+string.Join(",",Enumerable.Range(6000,257).Select(i=>"{\"prefabIndex\":"+i+"}"))+"]}");
            var t=new ModApiSmokeTransport();
            using var host=new WorldServerHost(dir,t,new ServerConfig{WorldId="overflow-commit",Port=0,UseRealStarterWorld=false,ShareMods=false,AllowOldCharacters=true});
            var old=IdentityCrypto.GenerateIdentity();
            AuthenticateModClient(host,t,611,old,"OverflowGuest",Array.Empty<ModRegistrationRecord>(),out var handshakeRejected,
                configureSignedHello:(h,_)=>h.SupportsInteractiveSpawn=true, finishScopedBootstrap:()=>
            {
                var offer=t.Sent.Where(x=>x.SessionId==611).Select(x=>x.Msg).OfType<SpawnOptionsMsg>().Single();
                Assert(offer.AllowOldCharacters && offer.ExtraKnownPrefabs.Length==0, "no misleading partial offer");
                SendModWireMsg(host,611,new SpawnSelectMsg{OptionId=1,Region=0,LegacyCharacter=SampleLegacyPayload(seed:61,emptyBelt:true)});
            });
            Assert(!handshakeRejected && t.Disconnects.Any(x=>x.SessionId==611 && x.Detail.Contains("256")) &&
                !LegacyCharacterImport.HasImported(host.Database,old.PlayerId) &&
                !host.Database.Players[old.PlayerId].HasCompletedInitialSpawn, "overflow must be retryable without any character mutation");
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

        Test("Save compatibility C09: explicit unhang survives server restart and emits an empty native baseline", () =>
        {
            var db=WorldDatabase.CreateDefault("hammock-restart"); var cfg=new ServerConfig();
            db.Items[117]=new ItemRecord{ItemId=117,PrefabIndex=100,Placement=ItemPlacementKind.WorldShore};
            db.Items[118]=new ItemRecord{ItemId=118,PrefabIndex=100,Placement=ItemPlacementKind.WorldShore};
            var publicData=HammockSaveLedger.SeedForSolo(db,"vendor.hung.",
                new Dictionary<string,string>{{"vendor.hung.117","old"},{"vendor.hung.999","not an item"},{"vendor.hung.private","opaque"}},
                new Dictionary<uint,int>{{117,100},{118,100}});
            Assert(publicData.Count==1 && publicData["vendor.hung.117"]=="old","only the exact native instance enters first load");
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
            HammockSaveLedger.ApplyNative(restarted,output,new Dictionary<uint,int>{{117,99}},null);
            Assert(output["vendor.hung.117"]=="rehung","different prefab does not inherit tombstone");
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
                else Assert(list==null,"the 257th registered ID must produce explicit overflow, never a partial offer");
            });
        }
    }
}
