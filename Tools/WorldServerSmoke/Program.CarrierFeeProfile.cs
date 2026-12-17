using System;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestCarrierFeeProfile(string temp)
    {
        const string settings = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        string game = CargoPriceGridProvider.GameAssemblyDigest;
        string folder = Path.Combine(temp, "carrier-fee-profile");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, CargoCarrierFeeCatalog.FileName);
        // Synthetic profile, not a distributed Sailwind sample.
        string json = @"{""Format"":1,""GameBuild"":""27229928"",""GameVersion"":""1.0.2"",
            ""GameAssemblySha256"":""" + game + @""",""FxMode"":""Vanilla"",""FxDay"":1,""Rates"":[1.25,1,1,1],
            ""MaximumDays"":30,""Carriers"":[{""CarrierId"":1,""Currency"":0,""X"":-43635,""Y"":2,""Z"":-44085,
            ""Reach"":10,""TransportMultiplier"":1,""StorageMultiplier"":1,""Items"":[
            {""Prefab"":53,""Mass"":4,""Value"":10,""Amount"":1,""Health"":100,""ExactNativeCrate"":false,""ObservedStoreFee"":2,
            ""ObservedWithdrawFees"":{""0"":0,""1"":0,""2"":6,""30"":12}}]}]}";
        CargoCarrierFeeCatalog Parse(string s) => CargoCarrierFeeCatalog.Parse(Encoding.UTF8.GetBytes(s));
        var catalog = Parse(json);
        bool Price(bool withdraw, int days, int fee) => catalog.TryQuote(1, 53, days, withdraw, out byte currency, out int coins) &&
            currency == 0 && coins == fee;
        Assert(Price(false, 0, 2) && Price(true, 0, 0) && Price(true, 1, 0) && Price(true, 2, 6) &&
            Price(true, 29, 12) && Price(true, 30, 12) && Price(true, 31, 12) && Price(true, int.MaxValue, 12),
            "Native ToEven each time including free first day; proved plateau keeps old cargo withdrawable at the oldest canonical age");
        Assert(!catalog.TryQuote(1, 53, -1, true, out _, out _) &&
            !catalog.TryQuote(1, 54, 2, true, out _, out _) && !catalog.TryQuote(99, 53, 2, true, out _, out _),
            "No negative age, unverified prefab or unknown cart");
        var item = new ItemRecord { PrefabIndex = 53, Health = 100, Amount = 1 };
        Assert(catalog.IsEligible(1, item), "paired static prefab/fill/condition shape");
        item.Amount = 0.5f;
        Assert(!catalog.IsEligible(1, item), "dynamic contents need separate proof, not another native value supplied by caller");
        void RejectProfile(string text)
        {
            bool refused = false;
            try { Parse(text); }
            catch (InvalidDataException) { refused = true; }
            Assert(refused, "invalid carrier profile must fail closed");
        }
        RejectProfile(json.Replace("27229928", "old"));
        RejectProfile(json.Replace("27229928", "27456040"));
        RejectProfile(json.Replace("1.0.2", "1.0.3"));
        RejectProfile(json.Replace(game, SailwindBuildProfile.Assembly103));
        RejectProfile(json.Replace("27229928", "27456040").Replace("1.0.2", "1.0.3")
            .Replace(game, SailwindBuildProfile.Assembly103));
        RejectProfile(json.Replace(@"""ExactNativeCrate"":false,", ""));
        var exactEmpty = Parse(json.Replace(@"""ExactNativeCrate"":false", @"""ExactNativeCrate"":true")
            .Replace(@"""Amount"":1", @"""Amount"":0"));
        item.Amount = 0f;
        Assert(!exactEmpty.IsEligible(1, item, withdraw: false) && exactEmpty.IsEligible(1, item, withdraw: true) &&
            !exactEmpty.TryQuote(1, 53, 0, false, out _, out _) &&
            exactEmpty.TryQuote(1, 53, 1, true, out _, out int existingFee) && existingFee == 0,
            "An exact native empty crate may not incur a deposit charge but must remain withdrawable");
        var subclassOrOther = Parse(json.Replace(@"""Amount"":1", @"""Amount"":0"));
        Assert(subclassOrOther.IsEligible(1, item, withdraw: false) &&
            subclassOrOther.TryQuote(1, 53, 0, false, out _, out _),
            "Native restriction is exact type, not every zero-amount good");
        RejectProfile(json.Replace(@"""ObservedStoreFee"":2", @"""ObservedStoreFee"":3"));
        RejectProfile(json.Replace(@"""30"":12", @"""30"":11"));
        RejectProfile(json.Replace(@"""2"":6,", ""));
        // All observations fit the native curve but two days do not prove
        // a plateau. Never admit deposits under this permanently unsafe profile.
        RejectProfile(json.Replace(@"""MaximumDays"":30", @"""MaximumDays"":2").Replace(@",""30"":12", ""));
        var flat = Parse(json.Replace(@"""StorageMultiplier"":1", @"""StorageMultiplier"":0")
            .Replace(@"""2"":6", @"""2"":0").Replace(@"""30"":12", @"""30"":0"));
        Assert(flat.TryQuote(1, 53, int.MaxValue, true, out byte flatCurrency, out int flatCoins) &&
            flatCurrency == 0 && flatCoins == 0, "A true zero-storage curve needs no positive value cap and never expires");
        RejectProfile(json.Replace(@"""Currency"":0", @"""Currency"":4"));
        RejectProfile(json.Replace(@"""CarrierId"":1", @"""CarrierId"":50"));
        RejectProfile(json.Replace(@"""Reach"":10", @"""Reach"":40"));
        string eo = json.Replace(@"""FxMode"":""Vanilla""", @"""FxMode"":""EconomyOverhaul124"",""EoAssemblySha256"":""" +
            CargoPriceGridProvider.ReleasedEoDigest + @""",""EoSettingsSha256"":""" + settings + @""",""SmoothFx"":[1.25,1,1,1]");
        var eoCatalog = Parse(eo);
        const HelloExtClientFeatures features =
            HelloExtClientFeatures.CargoStorageAge | HelloExtClientFeatures.AuthoritativeCargoCarrierFees;
        var hello = new HelloExtMsg { CoreFeatures = features, GameBuild = "1.0.2", CarrierGameAssembly = game };
        Assert(catalog.MatchesClient(hello) && !eoCatalog.MatchesClient(hello), "vanilla proof cannot join EO profile");
        hello.CarrierEoAssembly = CargoPriceGridProvider.ReleasedEoDigest;
        hello.CarrierEoSettings = settings;
        hello.Capabilities = new[] { new ModCapabilityEntry { Guid = CargoPriceGridProvider.EconomyOverhaulGuid,
            Version = CargoPriceGridProvider.EconomyOverhaulVersion } };
        Assert(eoCatalog.MatchesClient(hello) && !catalog.MatchesClient(hello), "EO proof is isolated from vanilla identity");
        foreach (var build in new[] { "1.0.2", "1.0.3" })
        foreach (var digest in new[] { game, SailwindBuildProfile.Assembly103, "" })
        {
            hello.GameBuild = build;
            hello.CarrierGameAssembly = digest;
            Assert(eoCatalog.MatchesClient(hello) == (build == "1.0.2" && digest == game),
                "matching EO settings cannot substitute a wrong or unqualified native tariff build");
        }
        RejectProfile(eo.Replace(@"""SmoothFx"":[1.25", @"""SmoothFx"":[1.26"));

        File.WriteAllText(file, json);
        var cfg = new ServerConfig { WorldId = "carrier-fee-profile", Port = 0, ShareMods = false, UseRealStarterWorld = true,
            AuthoritativeCargoCarrierFees = true };
        var tx = new ModApiSmokeTransport();
        var player = IdentityCrypto.GenerateIdentity();
        using (var host = new WorldServerHost(folder, tx, cfg))
        {
            Assert(host.CargoCarrierFeesActive &&
                Encoding.ASCII.GetString(host.Database.Sidecars[CargoCarrierFeeCatalog.PinKey]) == catalog.Digest,
                "fee profile pinned before admitting players");
            AuthenticateModClient(host, tx, 80, player, "Legacy", null, out bool rejected);
            Assert(rejected, "legacy adapter cannot use a managed world");
            AuthenticateModClient(host, tx, 81, player, "Mismatch", null, out rejected,
                gameVersion: "1.0.2", coreFeatures: features, carrierGame: settings);
            Assert(rejected, "wrong game proof cannot use a managed world");
            AuthenticateModClient(host, tx, 82, player, "Managed", null, out rejected,
                gameVersion: "1.0.2", coreFeatures: features, carrierGame: game);
            Assert(!rejected && tx.Sent.Count(s=>s.SessionId==82 && s.Msg is HelloExtAckMsg m &&
                (m.ServerFlags & (uint)HelloExtServerFlags.AuthoritativeCargoCarrierFees)!=0) == 2,
                "both challenge and admission advertise the validated managed mode");
        }

        bool TryStart(ServerConfig config)
        {
            try { using var host = new WorldServerHost(folder, new ModApiSmokeTransport(), config); return true; }
            catch (InvalidDataException) { return false; }
        }
        File.WriteAllText(file, json + " ");
        Assert(!TryStart(cfg), "new bytes require an explicit new world, even when rates match");
        File.WriteAllText(file, json);
        cfg.AuthoritativeCargoCarrierFees = false;
        Assert(!TryStart(cfg), "cannot downgrade a fee-pinned world silently");
        cfg.AuthoritativeCargoCarrierFees = true;
        Assert(TryStart(cfg), "exact pinned profile reopens on restart");
    }
}
