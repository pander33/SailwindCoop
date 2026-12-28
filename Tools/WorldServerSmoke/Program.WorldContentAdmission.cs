using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void RunNoCatalogContentAdmissionTests(string tempRoot)
    {
        const string herald = "com.pander33.sailwind.heraldchat";
        const string content = herald + ".content";
        ModRegistrationRecord Optional(string guid)
        {
            var row = MakeModRec(guid, ModRequirementPolicy.ClientOptional, version: "0.1.4");
            row.Flags = ModScopeWire.ScopeAwareRegistration | ModWorldOperationWire.RegistrationFlag;
            return row;
        }
        ModRegistrationRecord Marked(string guid)
        {
            var row = MakeModRec(guid, ModRequirementPolicy.WorldCritical, prefabFp: 77);
            row.Flags |= ModConsumable.WorldContentRegistrationFlag;
            return row;
        }
        void Join(WorldServerHost host, ModApiSmokeTransport tx, uint sid, ModRegistrationRecord[] installed,
            ModCapabilityEntry[] caps, bool expected, bool select, out HelloExtAckMsg grant)
        {
            var net = AuthenticateModClient(host, tx, sid, IdentityCrypto.GenerateIdentity(), "Content" + sid, installed,
                out var rejected, caps, configureSignedHello: (hello, challenge) =>
                {
                    bool hasCatalog = (challenge.ServerFlags & (uint)HelloExtServerFlags.WorldContent) != 0;
                    if (hasCatalog) hello.RequestedMode |= HelloExtMsg.ModeFlagWorldContent;
                    if (select) hello.ClientModApis = NativeContentAdmission.SelectRegistrationsForWorldContent(installed, hasCatalog);
                    hello.Capabilities = NativeContentAdmission.OfferCatalog(caps, hello.ClientModApis, challenge.EffectiveModFeatures);
                }, finishScopedBootstrap: () => { });
            Assert(!rejected == expected && (net != 0) == expected, "actual join unexpectedly " +
                (rejected ? tx.Disconnects.Last().Detail : "accepted"));
            grant = expected ? V5Ack(tx,sid) : null;
        }
        Test("World Content admission: signed join on no-catalog server keeps optional Herald without creating content pins", () =>
        {
            var cfg = new ServerConfig { WorldId="no-catalog-client-offer", Port=0, UseRealStarterWorld=false,
                ShareMods=false, PinFirstClientMods=true };
            var tx = new ModApiSmokeTransport();
            using var host = V5Host(tempRoot, tx, null, cfg);
            var installed = new[]{ Optional(herald), Optional(ScopedPageMirrorWire.ModGuid), Marked(content) };
            var caps = new[]{ V5Cap(herald, "0.1.4") };
            Join(host,tx,11,installed,caps,true,true,out var ack);
            Assert(ack.EffectiveModApis.Select(row => row.ModId).OrderBy(i => i)
                    .SequenceEqual(installed.Take(2).Select(row=>row.ModId).OrderBy(i=>i)) &&
                (ack.ServerFlags & (uint)HelloExtServerFlags.WorldContent) == 0 &&
                host.ModCompat.GetPinnedModApisSnapshot().Length == 0 &&
                host.ModCompat.GetPinnedCapabilities().Length == 0 &&
                installed[2].Flags.HasAll(ModConsumable.WorldContentRegistrationFlag),
                "only base and mirror are admitted; neither registration nor installed inventory was rewritten/pinned");
            Join(host,tx,12,Array.Empty<ModRegistrationRecord>(),null,true,true,out _);
            Join(host,tx,13,installed,caps,false,false,out _);
            Assert(tx.Disconnects.Last().Detail.Contains("World Content package not approved"), "older unfiltered offer is still rejected");
            cfg.RequiredModGuids.Add(content + "@1.0.0");
            Join(host,tx,14,installed,caps,false,true,out _);
            Assert(tx.Disconnects.Last().Detail.Contains(content), "explicit unsupported content requirement must not silently disappear");
        });
        Test("World Content admission: Herald 0.1.4 accepts alternate fingerprints and rejects missing or extra packages", () =>
        {
            var cfg = new ServerConfig { WorldId="catalog-client-offer", Port=0, UseRealStarterWorld=false,
                ShareMods=false, PinFirstClientMods=false };
            string folder = Path.Combine(tempRoot, cfg.WorldId);
            Directory.CreateDirectory(folder);
            string file = Path.Combine(folder, WorldContentCatalog.FileName);
            File.WriteAllText(file, HeraldStarterCatalog);
            var package = WorldContentCatalog.Read(file, ItemCatalogService.Default).Mods.Values.Single().Registration;
            var tx = new ModApiSmokeTransport();
            package.ConfigFingerprint ^= 1;
            package.PrefabFingerprint ^= 1;
            using var host = V5Host(tempRoot, tx, null, cfg);
            Join(host,tx,21,new[]{ Optional(herald), package },new[]{ V5Cap(herald,"0.1.4") },true,true,out var ack);
            Assert(ack.EffectiveModApis.Any(row=>row.ModId == package.ModId &&
                row.NegotiatedFlags.HasAll(ModConsumable.WorldContentNegotiatedFlag)),
                "expected content package remains in 105 and is negotiated");
            Join(host,tx,22,new[]{ Optional(herald),package,Marked(WorldContentTestGuid) },null,false,true,out _);
            Assert(tx.Disconnects.Last().Detail.Contains("World Content package not approved"), "extra package must not be hidden");
            Join(host,tx,23,new[]{ Optional(herald) },null,false,true,out _);
            Assert(tx.Disconnects.Last().Detail.Contains("World Content"), "missing catalog package must not be hidden");
        });
    }
}
