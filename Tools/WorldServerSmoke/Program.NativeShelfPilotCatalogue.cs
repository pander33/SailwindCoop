using System.IO;
using System.Linq;
using SailwindCoop.Server.Contracts.Atomics;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestVanillaShelfPilotCatalogue()
    {
        // A later game label cannot grant stock/price authority by itself, nor
        // invalidate an independently verified, identical physical/IL contract.
        const string future = "1.0.99"; // synthetic label, not a game-version qualification
        const string shape = "geometry\n";
        string H(string contents)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            return System.Convert.ToHexString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(contents))).ToLowerInvariant();
        }
        string rowsDigest = H("rows"), methodDigest = H("native");
        var fixture = $"compass-shelf-contract-v1\n{H(shape)}\n{rowsDigest}\n{methodDigest}\n";
        Assert(NativeCompassShelfBindings104.VerifyPackagedContract(fixture, rowsDigest, shape) == H(fixture) &&
            NativeCompassShelfBindings104.VerifyPackagedContract(fixture, rowsDigest, shape + "moved") == null &&
            NativeCompassShelfBindings104.VerifyPackagedContract(fixture, H("changed rows"), shape) == null &&
            NativeCompassShelfBindings104.VerifyPackagedContract(fixture.Replace(methodDigest, "unverified"), rowsDigest, shape) == null,
            "a different anchor index, merchant table or malformed native evidence cannot issue a proof");
        var registry = new AtomicCatalogRegistryV1(future, 1, new AtomicProviderDependency("vanilla", 1));
        try
        {
            AtomicCompassShelf104.RegisterVerified(registry, future, new string('a', 64));
            throw new System.Exception("An unknown shop contract was accepted.");
        }
        catch (InvalidDataException) { }
        AtomicCompassShelf104.RegisterVerified(registry, future, NativeCompassShelfBindings104.ContractPin);
        var futureProof = registry.Freeze();
        var specs = new[]
        {
            (site: (ushort)355, port: 2, prefab: 80, currency: 0, cost: 26),
            (site: (ushort)1082, port: 15, prefab: 82, currency: 2, cost: 60),
            (site: (ushort)1107, port: 15, prefab: 82, currency: 2, cost: 60),
            (site: (ushort)1482, port: 6, prefab: 80, currency: 0, cost: 26),
            (site: (ushort)1589, port: 18, prefab: 82, currency: 2, cost: 60),
            (site: (ushort)1754, port: 21, prefab: 82, currency: 2, cost: 60)
        };
        Assert(specs.Select(s => s.site).SequenceEqual(
            Enumerable.Range(1, 2660).Select(n => (ushort)n).Where(VanillaShelfSites.IsNativeCheckoutSite)),
            "pilot contains exactly the verified shelf slots");
        foreach (var spec in specs)
        {
            Assert(NativeCompassShelfBindings104.TryGet(spec.site, out var row) && row.Port == spec.port &&
                row.Prefab == spec.prefab && row.Currency == spec.currency && row.Spawner > 0 && row.Keeper > 0 &&
                row.ShopArea > 0 && row.RegionScene == 24 && row.Region > 0 && !string.IsNullOrEmpty(row.Scene),
                $"site {spec.site} maps native spawner, sole shop/keeper, stable region and port");
            Assert(AtomicCompassShelf104.Accepts(futureProof, row), "proof, not the patch label, qualifies this domain");
            Assert(VanillaShelfSites.TryGet(spec.site, out var geometryPrefab, out var anchor) && geometryPrefab == row.Prefab &&
                WorldPortCatalog.FindNearestPort(anchor, out var nearest, out _) && nearest.PortIndex == row.Port &&
                NativeShelfOffer.ValidPose(anchor, row.Rotation),
                $"site {spec.site} matches the native resource and placement");
            float fx = row.Currency == 0 ? .22f : .5f;
            var quote = row.Resolve(anchor, 0, fx);
            var sameRounded = row.Resolve(anchor, 0, fx + .00001f);
            Assert(quote.Debit == spec.cost && row.Resolve(anchor, 18000, fx).Debit == (row.Currency == 0 ? 20 : 45) &&
                quote.DayOnly && quote.Amount == 0 && quote.Health == 0 && row.Resolve(anchor, 0, float.NaN) == null,
                $"site {spec.site} uses verified native price, initial state and authoritative exchange rate only");
            Assert(sameRounded.Debit == quote.Debit && !WorldServerHost.SameShelfTerms(sameRounded, quote) &&
                !WorldServerHost.SameShelfTerms(row.Resolve(anchor, 1, fx), quote),
                "changing a declared price input invalidates the quote even when the displayed total stays the same");
        }
    }
}
