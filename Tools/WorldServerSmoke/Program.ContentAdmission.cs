using System;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void RunContentAdmissionTests(string tempRoot)
    {
        RunNoCatalogContentAdmissionTests(tempRoot);
        ModRegistrationRecord Stock(bool ready)
        {
            var row = MakeModRec(ModConsumable.ModGuid, ModRequirementPolicy.WorldCritical, ModConsumable.Schema,
                ModConsumable.PrefabFingerprint, ModConsumable.ModVersion);
            row.ConfigFingerprint = ModConsumable.ConfigFingerprint;
            if (ready) row.Flags |= NativeContentAdmission.LiveFlareStock;
            return row;
        }
        Test("Content admission: aggregate checkpoint room before committing mixed mod requirements", () =>
        {
            foreach (bool seedPins in new[] { true, false })
            {
                string name = "content-mixed-cap-" + seedPins;
                var tx = new ModApiSmokeTransport();
                var cfg = new ServerConfig { WorldId=name, WorldName=name, Port=0, UseRealStarterWorld=false,
                    ShareMods=false, PinFirstClientMods=true };
                var maps = Enumerable.Range(1, seedPins ? 1 : 2).Select(i =>
                    MakeModRec("content.fixture.map" + i, ModRequirementPolicy.WorldCritical, prefabFp:(uint)(200 + i))).ToArray();
                var caps = maps.Select(m => V5Cap(m.ModGuid)).Concat(new[]{ V5Cap(HammockSaveLedger.Guid) }).ToArray();
                cfg.RequiredModGuids.AddRange(maps.Select(m => m.ModGuid));
                using var host = V5Host(tempRoot, tx, null, cfg);
                try
                {
                    if (seedPins)
                        Assert(host.ModCompat.EvaluateClientModApis(Guid.Empty, Array.Empty<ModRegistrationRecord>(),
                            new ServerConfig(), null, true, out _, out _, out _), "seed existing SMC3");
                    var id = IdentityCrypto.GenerateIdentity();
                    host.Economy.EnsurePlayerCreated(id.PlayerId, "budget", "", 1000L).SupportKind = SupportAnchorKind.Shore;
                    int needed = maps.Length + 2 + (seedPins ? 0 : 1); // HAM2 and world prefab snapshot, plus SMC3 if new
                    int fill=0;
                    while (CheckpointWriter.HasSidecarRoom(host.Database, needed))
                        host.Database.Sidecars.Add("budget-fixture-" + fill++, Array.Empty<byte>());
                    Assert(CheckpointWriter.HasSidecarRoom(host.Database, needed-1), "one slot short on a valid checkpoint");
                    var before = host.Database.Sidecars.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());
                    var saved = host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
                    bool Join(uint sid) => AuthenticateModClient(host, tx, sid, id, "budget", maps, out _, caps,
                        finishScopedBootstrap: () => { }) != 0;
                    Assert(!Join(601), "combined HAM2, mapped pin witnesses and SMC3 must reject insufficient checkpoint room");
                    Assert(!host.ModCompat.TryGetPinnedCapabilities(out _) && host.ModCompat.GetPinnedModApisSnapshot().Length == 0 &&
                        before.Count == host.Database.Sidecars.Count &&
                        before.All(kv => host.Database.Sidecars.TryGetValue(kv.Key, out var bytes) && bytes.SequenceEqual(kv.Value)) &&
                        CheckpointWriter.HasSidecarRoom(host.Database,0), "rejection left no partial pins, witness or ledger");
                    Assert(host.Checkpoints.TryLoadLatestValid(out var oldCut, out _, out var current) &&
                        current.Generation == saved.Generation && !oldCut.Sidecars.ContainsKey(HammockSaveLedger.Key),
                        "refusal leaves the last published checkpoint untouched");
                    Assert(host.Database.Sidecars.Remove("budget-fixture-" + --fill), "free one test slot");
                    Assert(Join(602) && host.ModCompat.GetPinnedModApisSnapshot().Length == maps.Length &&
                        host.Database.Sidecars.ContainsKey(HammockSaveLedger.Key) &&
                        !CheckpointWriter.HasSidecarRoom(host.Database,1) && CheckpointWriter.HasSidecarRoom(host.Database,0),
                        "exact budget admits one new witness per map and the shared ledger/pin keys once");
                    Assert(Join(603) && CheckpointWriter.HasSidecarRoom(host.Database,0),
                        "reconnect reuses existing witnesses, SMC3 and HAM2 at capacity");
                    var accepted = host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
                    Assert(host.Checkpoints.TryLoadLatestValid(out var newCut, out _, out current) && current.Generation == accepted.Generation &&
                        new ServerModCompatCoordinator(newCut,cfg).GetPinnedModApisSnapshot().Length == maps.Length &&
                        newCut.Sidecars.ContainsKey(HammockSaveLedger.Key), "accepted exact-fit checkpoint reopens with its pins and ledger");
                }
                finally { host.SimulateCrashDispose(); }
            }
        });
        Test("Content admission: Signal Flares reviewed patch and historical strict inventories", TestSignalFlaresReleasePins);
        Test("Signal Flares exact boxed pin survives config removal and owner change", TestSignalFlaresStickyCatalog);
        Test("Signal Flares refuses contradictory historical catalog and inventory", TestSignalFlaresMixedBaseline);
        Test("Content admission: Signal Flares declaration alone cannot enable supplies", () =>
        {
            var cfg = new ServerConfig { RequiredModGuids = new System.Collections.Generic.List<string> { ModConsumable.ModGuid } };
            var c = new ServerModCompatCoordinator(new WorldDatabase(), cfg);
            Assert(!c.EvaluateClientModApis(Guid.NewGuid(), new[] { Stock(false) }, cfg, null, false, out _, out var why, out _) &&
                why.Contains("Signal Flares"), "static fingerprint admitted without live template readiness: " + why);
            var ready = Stock(true);
            Assert(c.EvaluateClientModApis(Guid.NewGuid(), new[] { ready }, cfg, null, true, out _, out why, out var grants) &&
                grants.Single().NegotiatedFlags.HasAll(ModConsumable.NegotiatedFlag | NativeContentAdmission.LiveFlareStock),
                "matching stock not admitted: " + why);
            ready.PrefabFingerprint++;
            Assert(c.EvaluateClientModApis(Guid.NewGuid(), new[] { ready }, cfg, null, false, out _, out _, out _),
                "live stock with an alternate fingerprint");
            var inactive = new ServerModCompatCoordinator(new WorldDatabase(), new ServerConfig());
            Assert(inactive.EvaluateClientModApis(Guid.NewGuid(), new[] { Stock(false) }, null, null, false, out _, out _, out grants) &&
                !grants.Single().NegotiatedFlags.HasAll(ModConsumable.NegotiatedFlag), "unused stock is not a universal ban");
        });
        Test("Content admission: each imported Kemy slot rejects absent or version-only clients before admission", () =>
        {
            foreach (int id in new[]{830,831,832})
            {
                var db = new WorldDatabase(); var cfg = new ServerConfig();
                db.Items.Add(700, new ItemRecord { ItemId=700, PrefabIndex=id });
                var c = new ServerModCompatCoordinator(db, cfg);
                foreach(var caps in new[]{Array.Empty<ModCapabilityEntry>(),new[]{V5Cap(KemyNavigationWire.Guid)}})
                    Assert(!c.EvaluateClientModApis(Guid.NewGuid(), Array.Empty<ModRegistrationRecord>(), cfg,null,false,
                        out _,out var why,out _,caps) && why.Contains("Navigation Tools"), "unqualified guest accepted for " + id);
                var proof = KemyNavigationWire.ProvenRegistration();
                bool Pass(ModRegistrationRecord row, string version, out NegotiatedModApiEntry[] grants) =>
                    c.EvaluateClientModApis(Guid.NewGuid(), new[]{row},cfg,null,false,out _,out _,out grants,new[]{V5Cap(proof.ModGuid,version)});
                Assert(Pass(proof,KemyNavigationWire.Version,out var granted) && KemyNavigationWire.AllowsImport(granted),"same verified installation");
                Assert(Pass(proof,"2.0.0",out _),"alternate plugin version with live proof");
                var wrong = proof.Clone(); wrong.PrefabFingerprint++; Assert(Pass(wrong,KemyNavigationWire.Version,out _),"alternate mapping fingerprint");
                wrong = proof.Clone(); wrong.ConfigFingerprint++; Assert(Pass(wrong,KemyNavigationWire.Version,out _),"alternate artifact fingerprint");
                wrong = proof.Clone(); wrong.Flags = 0; Assert(!Pass(wrong,KemyNavigationWire.Version,out _),"missing native proof");
            }
            var empty = new ServerModCompatCoordinator(new WorldDatabase(),new ServerConfig());
            Assert(empty.EvaluateClientModApis(Guid.NewGuid(), Array.Empty<ModRegistrationRecord>(), null,null,false,out _,out _,out _),
                "ordinary world must not require Kemy");
            Assert(empty.EvaluateClientModApis(Guid.NewGuid(),new[]{KemyNavigationWire.ProvenRegistration()},null,null,false,
                out _,out _,out var opt,new[]{V5Cap(KemyNavigationWire.Guid)}) && !KemyNavigationWire.AllowsImport(opt),
                "one optional client does not authorize importing new native IDs");
        });
        Test("Content admission: Embedded owner cannot silently repin a changed legacy numeric map", () =>
        {
            const string guid = "content.smoke.map"; var cfg = new ServerConfig(); cfg.RequiredModGuids.Add(guid);
            var db = new WorldDatabase(); var old = MakeModRec(guid,ModRequirementPolicy.WorldCritical,prefabFp:0x998F260Cu);
            old.Flags = 0x80000000u; // historical SMC3 config-following pin, no catalog capability
            using var stream = new MemoryStream();
            using (var w = new BinaryWriter(stream,Encoding.UTF8,true))
            {
                w.Write(0x534D4333u); w.Write(false); w.Write(0); w.Write(true); w.Write(1);
                w.Write(old.ModGuid); w.Write(old.DisplayName); w.Write(old.ModVersion); w.Write(old.ModId); w.Write(old.SchemaVersion);
                w.Write((byte)old.Requirement); w.Write(old.ConfigFingerprint); w.Write(old.PrefabFingerprint); w.Write(old.Flags);
            }
            string key = ServerModCompatCoordinator.SidecarPinnedCaps; var original = stream.ToArray(); db.Sidecars[key] = original;
            // The public v149 ModRegistrationSpec.Flags accepted arbitrary uint metadata. These literal
            // SMC3 blobs predate this SDK; a matching names-only digest is not a map, regardless of high bits.
            const ulong sdk = 1UL << 57;
            var certified = new[] { new ModCapabilityEntry { Guid="com.sailwind.coop", Version="native-catalog-v1", FeatureFlags=sdk } };
            foreach (uint metadata in new[]{0x10000u,0x14000u})
            {
                var history = (byte[])original.Clone();
                Buffer.BlockCopy(BitConverter.GetBytes(metadata|0x80000000u),0,history,history.Length-4,4);
                var historical = new WorldDatabase(); historical.Sidecars[key] = history;
                var loaded = new ServerModCompatCoordinator(historical,cfg); loaded.IsWorldHost = _ => true;
                var namesOnly = old.Clone(); namesOnly.Flags=metadata;
                foreach(var who in new[]{Array.Empty<ModCapabilityEntry>(),certified})
                    Assert(!loaded.EvaluateClientModApis(Guid.NewGuid(),new[]{namesOnly},cfg,null,true,out _,out _,out _,who)
                        && historical.Sidecars.Count==1 && historical.Sidecars[key].SequenceEqual(history),
                        "historical arbitrary bits accepted even though native IDs swapped, flags="+metadata);
                var clean=new WorldDatabase(); var first=new ServerModCompatCoordinator(clean,cfg);
                Assert(!first.EvaluateClientModApis(Guid.NewGuid(),new[]{namesOnly},cfg,null,true,out _,out _,out _)
                    && clean.Sidecars.Count==0, "a v149 peer seeded a fresh world via plugin metadata alone");
            }
            var c = new ServerModCompatCoordinator(db,cfg); c.IsWorldHost = _ => true;
            var mapped = old.Clone(); mapped.PrefabFingerprint=0x1234; mapped.Flags=NativeContentAdmission.ExactLegacyMap | NativeContentAdmission.CatalogAware;
            bool Join(ModRegistrationRecord row) => c.EvaluateClientModApis(Guid.NewGuid(),new[]{row},cfg,null,true,out _,out _,out _,certified);
            Assert(!Join(mapped), "owner silently repinned a names-only world to an unverified numeric map");
            var collision = mapped.Clone(); collision.PrefabFingerprint = old.PrefabFingerprint;
            Assert(!Join(collision), "require positive map-version proof even with colliding fingerprint");
            var oldPeer = old.Clone(); oldPeer.Flags = 0; Assert(!Join(oldPeer),"old names-only peer seeded a required catalog");
            var authored = old.Clone(); authored.Flags=NativeContentAdmission.CatalogAware;
            Assert(!Join(authored),"catalog-aware metadata alone certified a historical names-only mapping");
            cfg.RequiredModGuids.Clear();
            Assert(!c.EvaluateClientModApis(Guid.NewGuid(),Array.Empty<ModRegistrationRecord>(),cfg,null,true,out _,out _,out _),
                "rebuilding the host list without the installed owner discarded a historical catalog");
            cfg.RequiredModGuids.Add(guid);
            Assert(db.Sidecars[key].SequenceEqual(original) && c.GetPinnedModApisSnapshot().Single().PrefabFingerprint == old.PrefabFingerprint,
                "failed admission mutated historical pin");
            Assert(c.ReleasePinnedMod(guid) == ServerModCompatCoordinator.ModReleaseResult.Released && Join(mapped),
                "explicit operator release and verified first mapping");
            c = new ServerModCompatCoordinator(db,cfg); c.IsWorldHost = _ => true;
            Assert(Join(mapped) && !Join(collision), "reconnect and changed mapping fail closed after reload");
            string witness = db.Sidecars.Keys.Single(k=>k!=key);
            byte[] pristine = (byte[])db.Sidecars[witness].Clone();
            db.Sidecars[witness][0] ^= 0x7f;
            Assert(!Join(mapped), "corrupted separate provenance admitted a map");
            db.Sidecars[witness] = pristine;
            c = new ServerModCompatCoordinator(db,cfg); // release while stopped, not while the joined player is using it
            Assert(c.ReleasePinnedMod(guid)==ServerModCompatCoordinator.ModReleaseResult.Released && !db.Sidecars.ContainsKey(witness),
                "release removed historical provenance");
        });
        Test("Content admission: proof is negotiated, not an inventory pin, including a full inventory", () =>
        {
            var required=MakeModRec("content.smoke.verified",ModRequirementPolicy.WorldCritical,prefabFp:77);
            uint originalFlags=required.Flags;
            var ordinary=new[]{V5Cap("content.optional.nothing")};
            var oldServer=NativeContentAdmission.OfferCatalog(ordinary,new[]{required},0);
            Assert(oldServer.Length==1 && !NativeContentAdmission.Certified(oldServer) && required.Flags==originalFlags,
                "old server never sees an extra plugin or a proof");
            var cfg=new ServerConfig { PinFirstClientMods=true };
            var empty=new ServerModCompatCoordinator(new WorldDatabase(),cfg);
            var modern=NativeContentAdmission.OfferCatalog(ordinary,new[]{required},NativeContentAdmission.SdkOffer);
            Assert(NativeContentAdmission.Certified(modern) && empty.EvaluateCapabilities(new HelloExtMsg{Capabilities=modern},cfg,out _,out _,out var pinned)
                && pinned.Length==1 && pinned[0].Guid==ordinary[0].Guid && pinned[0].FeatureFlags==0,"technical SDK not pinned");
            var full=Enumerable.Range(0,HelloExtMsg.MaxCapabilities).Select(i=>V5Cap("content.inventory."+i)).ToArray();
            modern=NativeContentAdmission.OfferCatalog(full,new[]{required},NativeContentAdmission.SdkOffer);
            var c=new ServerModCompatCoordinator(new WorldDatabase(),cfg);
            Assert(NativeContentAdmission.Certified(modern) && modern.Length==full.Length && full.All(x=>x.FeatureFlags==0) &&
                c.EvaluateCapabilities(new HelloExtMsg{Capabilities=modern},cfg,out _,out _,out pinned) && pinned.Length==full.Length &&
                pinned.All(x=>x.FeatureFlags==0) && c.EvaluateCapabilities(new HelloExtMsg{Capabilities=full},cfg,out _,out _,out _),
                "full real inventory, feature flags and a peer without proof are unaffected");
            var noMap=required.Clone(); noMap.PrefabFingerprint=0;noMap.Flags=0x14000u;cfg.RequiredModGuids.Add(noMap.ModGuid);
            Assert(c.EvaluateClientModApis(Guid.NewGuid(),new[]{noMap},cfg,null,false,out _,out _,out _),
                "old zero-prefab author metadata does not make an unrelated mod mandatory");
        });
        Test("Content admission: actual imported optional-map qualifier rejects a missing, swapped, or wrong-version first peer", () =>
        {
            const string guid="content.optional.instrument"; const uint fp=0x9a8b7c6du;
            string spec=NativeContentAdmission.ImportedMapSpec(guid,fp,"3.1");
            var tx=new ModApiSmokeTransport();
            // The authored registration version differs from the normal plugin inventory requirement.
            using var host=V5Host(tempRoot,"content-optional-map",tx,null,spec,guid+"@2.0.0");
            var current=MakeModRec(guid,ModRequirementPolicy.ClientOptional,prefabFp:fp,version:"3.1");
            current.Flags|=NativeContentAdmission.ExactLegacyMap;
            var caps=new[]{V5Cap(guid,"2.0.0")};
            string Reject(uint sid,ModRegistrationRecord row, ModCapabilityEntry[] inventory)
            {
                V5Join(host,tx,sid,IdentityCrypto.GenerateIdentity(),row==null?Array.Empty<ModRegistrationRecord>():new[]{row},inventory,out var why);
                return why;
            }
            Assert(Reject(401,null,caps)!=null,"bare version not proof");
            var wrong=current.Clone();wrong.PrefabFingerprint++;Assert(Reject(402,wrong,caps)!=null,"swapped map cannot set first world pin");
            wrong=current.Clone();wrong.Flags&=~NativeContentAdmission.ExactLegacyMap;Assert(Reject(403,wrong,caps)!=null,"authored opaque fingerprint");
            wrong=current.Clone();wrong.ModVersion="3.2";Assert(Reject(404,wrong,caps)!=null,"author registration version mismatch");
            Assert(Reject(405,current,new[]{V5Cap(guid,"different")})!=null,"normal guid@version semantics unchanged");
            Assert(Reject(406,current,caps)==null,"matching map/version + ordinary plugin requirement");
            var grants=V5Ack(tx,406).EffectiveModApis;
            Assert(NativeContentAdmission.ProjectedMapError(new[]{spec},new[]{current},grants)==null,"usable imported slot");
            grants.Single(e=>e.ModId==current.ModId).NegotiatedFlags=0;
            Assert(NativeContentAdmission.ProjectedMapError(new[]{spec},new[]{current},grants)!=null&&
                NativeContentAdmission.ProjectedMapError(Array.Empty<string>(),new[]{current},grants)==null,"old server only blocked when an actual item needs the map");
        });
        Test("Content admission: actual handshake rejects missing, accepts Kemy owner and matching guest", () =>
        {
            var tx = new ModApiSmokeTransport();
            using var host = V5Host(tempRoot,"content-kemy-host",tx,null);
            host.Database.Items[701] = new ItemRecord { ItemId=701, PrefabIndex=831, Placement=ItemPlacementKind.VesselDeck };
            var owner = IdentityCrypto.GenerateIdentity();
            host.EmbeddedOwnerPlayerId=owner.PlayerId;
            var caps = new[]{V5Cap(KemyNavigationWire.Guid,KemyNavigationWire.Version)};
            var mods = new[]{KemyNavigationWire.ProvenRegistration()};
            Assert(V5Join(host,tx,301,owner,mods,caps,out var why)!=0 && KemyNavigationWire.AllowsImport(V5Ack(tx,301).EffectiveModApis),
                "embedded owner proof: "+why);
            V5Join(host,tx,302,IdentityCrypto.GenerateIdentity(),Array.Empty<ModRegistrationRecord>(),caps,out why);
            Assert(why != null && why.Contains("Navigation Tools") &&
                !tx.Sent.Any(p => p.SessionId==302 && p.Msg is HelloExtAckMsg a && a.Mode==1), "no admission grant or projection for version-only guest");
            Assert(V5Join(host,tx,303,IdentityCrypto.GenerateIdentity(),mods,caps,out why)!=0 && KemyNavigationWire.AllowsImport(V5Ack(tx,303).EffectiveModApis),
                "same installation guest: "+why);
        });
        Test("Content admission: actual bootstrap content requires proof even if an old server described it as optional", () =>
        {
            var kemy=KemyNavigationWire.ProvenRegistration(); var stock=Stock(true); var local=new[]{kemy,stock};
            var nav=new NegotiatedModApiEntry {ModId=kemy.ModId,SchemaVersion=kemy.SchemaVersion,NegotiatedFlags=0};
            var supplies=new NegotiatedModApiEntry {ModId=stock.ModId,SchemaVersion=stock.SchemaVersion,NegotiatedFlags=0};
            var grants=new[]{nav,supplies};
            Assert(NativeContentAdmission.ProjectionError(false,false,local,grants)==null, "unused optional install");
            Assert(NativeContentAdmission.ProjectionError(true,false,local,grants)?.Contains("Navigation Tools")==true,"unverified navigation item");
            Assert(NativeContentAdmission.ProjectionError(false,true,local,grants)?.Contains("Signal Flares")==true,"unverified supply");
            nav.NegotiatedFlags=0x100u|KemyNavigationWire.Flag;
            supplies.NegotiatedFlags=0x100u|NativeContentAdmission.LiveFlareStock|ModConsumable.NegotiatedFlag;
            Assert(NativeContentAdmission.ProjectionError(true,true,local,grants)==null, "negotiated actual world");
            Assert(NativeContentAdmission.ProjectionError(true,true,new[]{stock},grants)!=null, "lost native binding between auth and projection");
        });
        Test("Content admission: negotiated proof rejects old servers and scene changes, exempts inactive or optional rows", () =>
        {
            var generic = MakeModRec("content.smoke.binding",ModRequirementPolicy.WorldCritical,prefabFp:912); generic.Flags |= NativeContentAdmission.ExactLegacyMap;
            foreach(var pair in new[]{(generic,NativeContentAdmission.ExactLegacyMap),(Stock(true),NativeContentAdmission.LiveFlareStock),
                (KemyNavigationWire.ProvenRegistration(),KemyNavigationWire.Flag)})
            {
                var row=pair.Item1; uint proof=pair.Item2;
                var e=new NegotiatedModApiEntry {ModId=row.ModId,SchemaVersion=row.SchemaVersion, Requirement=row.Requirement,
                    NegotiatedFlags=0x100u | (row.ModId==ModConsumable.ModId ? ModConsumable.NegotiatedFlag : 0u)};
                bool Confirm(ModRegistrationRecord now) => NativeContentAdmission.ConfirmGrant(new[]{row},new[]{now},new[]{e},out _);
                Assert(!Confirm(row),"old server did not confirm required native proof");
                e.NegotiatedFlags |= proof; Assert(Confirm(row),"matching proof on both sides");
                var changed=row.Clone();changed.PrefabFingerprint=0; Assert(!Confirm(changed),"scene changed after signed hello");
                e.NegotiatedFlags=0x200u;Assert(Confirm(changed),"inactive is not a mandatory native product");
                e.NegotiatedFlags=0;Assert(Confirm(changed),"ordinary optional installation alone is not a ban");
            }
        });
    }
}
internal static class ContentAdmissionSmokeFlags
{
    internal static bool HasAll(this uint flags,uint bits) => (flags & bits) == bits;
}
