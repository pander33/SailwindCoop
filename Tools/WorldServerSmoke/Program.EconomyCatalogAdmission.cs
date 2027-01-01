using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    // Real CheckingMods -> Proceed. The tiny file models a loader entry for
    // package comparison, not an installed vendor mod or a native gameplay test.
    private static void TestEconomyCatalogAdmission(string root)
    {
        const string eo = "DogEggz.EconomyOverhaul", extra = "fixture.local.chartnotes";
        const ModFeatures active = ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets;
        const ModFeatures retired = (ModFeatures)(1UL << 33);
        const uint sid = 82;
        string folder = Path.Combine(root, "econ-catalog-plugins"), world = Path.Combine(root, "econ-catalog-world");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "CatalogFixture.dll");
        File.WriteAllBytes(file, new byte[] { 0x03, 0x12, 0x42 });
        var loaded = new LoadedPlugin { Guid = eo, Name = "EO manifest fixture", Version = "1.2.4", Location = file };
        var settings = new List<ModSetting> {
            new ModSetting { Guid = ModCatalog.ClimateGuid, Section = "Settings", Key = "Days In A Year", Value = "365" } };
        var cfg = new ServerConfig { WorldId = "eo-manifest", Port = 0, PinFirstClientMods = false, ShareMods = false,
            UseRealStarterWorld = false, EnforceSimulationConfigs = false };
        cfg.RequiredModGuids.Add(eo + "@1.2.4");
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(world, wire, cfg);
        host.ModSharing.ConfigureExplicitHostPlugins(folder, () => new List<LoadedPlugin> { loaded }, () => Array.Empty<string>(),
            () => false, () => settings);
        var identity = IdentityCrypto.GenerateIdentity();
        host.OnPeerConnected(sid, "127.0.0.1:31082");
        SendModWireMsg(host, sid, new HelloExtMsg { ProtocolVersion = Protocol.Version, RequestedMode = 0,
            WorldId = cfg.WorldId, PlayerName = "Catalog sailor", IdentityPubKey = identity.PublicKey });
        var challenge = wire.Sent.Select(p => p.Msg).OfType<HelloExtAckMsg>().Single(m => m.Mode == 0);
        SendModWireMsg(host, sid, new HelloExtMsg { ProtocolVersion = Protocol.Version,
            RequestedMode = (byte)(1 | HelloExtMsg.ModeFlagModCheck), WorldId = cfg.WorldId,
            PlayerName = "Catalog sailor", IdentityPubKey = identity.PublicKey, CachedTemplateSha256 = host.Checkpoints.TemplateSha256,
            AuthSignature = IdentityCrypto.Sign(identity.PrivateKey,
                IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, cfg.WorldId, identity.PublicKey, challenge.ChallengeOrAck)),
            Capabilities = new[] {
                new ModCapabilityEntry { Guid = eo, Version = "1.2.4", FeatureFlags = (ulong)(active | retired) },
                new ModCapabilityEntry { Guid = extra, Version = "2.0", FeatureFlags = (ulong)ModFeatures.Clothesline } } });
        var offer = wire.Sent.Select(p => p.Msg).OfType<ModManifestMsg>().Single();
        var peer = host.SessionsByIdInternal[sid];
        var package = offer.Mods.Single();
        Assert(peer.Stage == PeerJoinStage.CheckingMods && peer.NetId == 0 && !offer.FilesOffered &&
            package.Plugins.Single().Guid == eo && package.Files.Single().Hash.SequenceEqual(ModCatalog.HashFile(file)),
            "stock mod check offers the EO package fingerprint before assigning an actor");
        var guest = new[] { loaded, new LoadedPlugin { Guid = extra, Name = "Chart Notes", Version = "2.0" } };
        var diff = ModCatalog.Compare(offer.Mods, folder, guest);
        var optional = ModCatalog.LocalOnly(offer.Mods, guest, Array.Empty<string>());
        var warning = ModCatalog.CompareSettings(offer.Settings, new[] {
            new ModSetting { Guid = ModCatalog.ClimateGuid, Section = "Settings", Key = "Days In A Year", Value = "180" } });
        Assert(diff.Single().Kind == ModDiffKind.Same && optional.SequenceEqual(new[] { "Chart Notes" }) &&
            warning.Count == 1 && warning[0].Host == "365" && warning[0].Local == "180" &&
            ModCatalog.SettingValue(offer.Settings, DedicatedManifestMeta.MetaGuid, DedicatedManifestMeta.Section,
                DedicatedManifestMeta.EnforceSettingsKey) == null, "exact bytes match; optional inventory and advisory settings remain visible");
        SendModWireMsg(host, sid, new ModSyncResultMsg { Decision = ModSyncDecision.Proceed, Features = active | retired });
        var accepted = wire.Sent.Select(p => p.Msg).OfType<HelloExtAckMsg>().Single(m => m.Mode != 0);
        Assert(accepted.AssignedNetId != 0 && wire.Disconnects.Count == 0 &&
            peer.ModFeatures == active &&
            accepted.EffectiveModFeatures == ((ulong)active | HelloExtMsg.LegacyRefitReceiptOffer),
            "one WorldServer admits the supported EO build without negotiating the retired bit or extra mod's flags");
        File.WriteAllBytes(file, new byte[] { 0x03, 0x12, 0x43 });
        Assert(ModCatalog.Compare(offer.Mods, folder, guest).Single().Kind == ModDiffKind.Same,
            "a rebuilt EO DLL with the same version remains compatible");
    }
}
