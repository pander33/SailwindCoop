using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using SailwindCoop.Server.Contracts.Atomics;
using SailwindCoop.WorldServer;

internal static class AtomicCatalogCases
{
    internal static readonly string FixturePin = AtomicCatalogManifestV1.Hash(System.Text.Encoding.ASCII.GetBytes("T4 qualified source fixture"));
    private const string Build = "1.0.4";
    private const AtomicPriceInputs Inputs = AtomicPriceInputs.BaseValue | AtomicPriceInputs.Reputation | AtomicPriceInputs.ExchangeRate;
    private static AtomicProviderDependency Dep(string id, int rev = 1) => new AtomicProviderDependency(id, rev);
    private static AtomicCatalogManifestV1 Make(int revision, params AtomicProviderPack[] packs)
    {
        var registry = new AtomicCatalogRegistryV1(Build, revision, packs.Select(p => Dep(p.ProviderId, p.Revision)).ToArray());
        foreach (var p in packs) registry.ForProvider(p.ProviderId, FixturePin).Submit(p);
        return registry.Freeze();
    }
    private static AtomicItemDefinition Item(string key, int prefab) => new AtomicItemDefinition(key, 1, 1, prefab, "vanilla:held");
    private static AtomicShelfOfferDefinition Offer(string key, string item, int site, params string[] consent) =>
        new AtomicShelfOfferDefinition(key, 1, item, site, "vanilla:shelf-price", Inputs, consent);
    private static AtomicProviderPack Vanilla(params string[] consent) => new AtomicProviderPack("vanilla", 1, Build,
        items: new[] { Item("vanilla:compass", 11) }, offers: new[] { Offer("vanilla:shelf-355", "vanilla:compass", 355, consent) },
        rules: new[] { new AtomicPriceRuleDefinition("vanilla:shelf-price", 1, Inputs) });
    private static AtomicProviderPack Instruments(int prefab = 711, int site = 10355) => new AtomicProviderPack("instruments", 7, Build,
        dependencies: new[] { Dep("vanilla") }, items: new[] { Item("instruments:brass-compass", prefab) },
        offers: new[] { Offer("instruments:shelf-annex", "instruments:brass-compass", site) });
    private static AtomicProviderPack Pricing(bool reverse = false, int order2 = 20, AtomicPriceInputs inputs = AtomicPriceInputs.Reputation)
    {
        var r = new[] { new AtomicPriceRuleDefinition("sale:early", 3, inputs), new AtomicPriceRuleDefinition("sale:late", 4, AtomicPriceInputs.BaseValue) };
        var d = new[] { new AtomicPriceDecoratorDefinition("sale:apply-early", 2, "vanilla:shelf-355", 10, "sale:early"),
            new AtomicPriceDecoratorDefinition("sale:apply-late", 5, "vanilla:shelf-355", order2, "sale:late") };
        if (reverse) { Array.Reverse(r); Array.Reverse(d); }
        return new AtomicProviderPack("sale", 2, Build, dependencies: new[] { Dep("vanilla") }, rules: r, decorators: d);
    }

    private static void Check(bool yes, string message) { if (!yes) throw new Exception(message); }
    private static void Reject(Action action)
    {
        try { action(); } catch (InvalidDataException) { return; }
        throw new Exception("Expected data refusal.");
    }
    private static void Sealed(Action action)
    {
        try { action(); } catch (InvalidOperationException) { return; }
        throw new Exception("Expected closed registrar.");
    }

    internal static void Run(Action<string, Action> test, string tempRoot)
    {
        test("Atomic catalog: known item behavior reuses vanilla projection and price rule", () =>
        {
            var c = Make(21, Pricing(), Instruments(), Vanilla("sale:apply-early", "sale:apply-late"));
            Check(c.TryGetShelfSite(10355, out var o) && o.Key == "instruments:shelf-annex" &&
                c.TryGetItem(o.ItemKey, out var i) && i.NativePrefab == 711 && i.ProjectionKey == "vanilla:held", "bound mod item");
            Check(c.TryGetPriceChain(o.Key, out var same) && same.Single().Key == "vanilla:shelf-price", "same base pricing");
            Check(c.TryGetPriceChain("vanilla:shelf-355", out var all) && all.Select(x => x.Revision).SequenceEqual(new[] { 1, 3, 4 }) &&
                all.Select(x => x.Key).SequenceEqual(new[] { "vanilla:shelf-price", "sale:early", "sale:late" }), "explicit chain");
            Check(!c.TryGetShelfSite(73, out _) && !c.TryGetOffer("instruments:unknown", out _), "no fallback offer");
            var withoutAdapter = Make(21, Instruments(), Vanilla("sale:apply-early", "sale:apply-late"));
            Check(withoutAdapter.Pin != c.Pin && withoutAdapter.TryGetPriceChain("vanilla:shelf-355", out var plain) &&
                plain.Count == 1, "optional adapter not implicitly installed");
        });
        test("Atomic catalog: deterministic by order and locale; independent immutable copies", () =>
        {
            var a = Make(21, Pricing(), Instruments(), Vanilla("sale:apply-early", "sale:apply-late"));
            var old = Thread.CurrentThread.CurrentCulture;
            try
            {
                Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
                var b = Make(21, Vanilla("sale:apply-late", "sale:apply-early"), Pricing(true), Instruments());
                Check(a.Pin == b.Pin && a.CopyEncoded().SequenceEqual(b.CopyEncoded()), "provider/row/allowlist permutation");
                Check(a.TryGetOffer("vanilla:shelf-355", out var ao) && b.TryGetOffer("vanilla:shelf-355", out var bo) &&
                    ao.PermittedDecorators.SequenceEqual(bo.PermittedDecorators), "lookup view differs despite same manifest");
                Check(a.Pin != Make(22, Pricing(), Instruments(), Vanilla("sale:apply-early", "sale:apply-late")).Pin, "manifest revision not pinned");
            }
            finally { Thread.CurrentThread.CurrentCulture = old; }
            var input = new[] { Item("vanilla:a", 0) };
            var p = new AtomicProviderPack("vanilla", 1, Build, items: input);
            input[0] = null;
            var reg = new AtomicCatalogRegistryV1(Build, 1, Dep("vanilla"));
            var handle = reg.ForProvider("vanilla", FixturePin); handle.Submit(p); var cat = reg.Freeze();
            byte[] copy = cat.CopyEncoded(); copy[0] ^= 1;
            Check(cat.TryGetItem("vanilla:a", out var i) && i.NativePrefab == 0 && cat.CopyEncoded()[0] != copy[0] &&
                ReferenceEquals(cat, reg.Freeze()), "frozen state changed");
            Sealed(() => handle.Submit(p)); Sealed(() => reg.ForProvider("vanilla", FixturePin));
        });
        test("Atomic catalog: host-qualified source changes the pin even with the same merchant, rule and revisions", () =>
        {
            var baseReg = new AtomicCatalogRegistryV1(Build, 1, Dep("vanilla"));
            Reject(() => baseReg.ForProvider("vanilla", null));
            Reject(() => baseReg.ForProvider("vanilla", FixturePin.ToUpperInvariant()));
            string otherSource = AtomicCatalogManifestV1.Hash(System.Text.Encoding.ASCII.GetBytes("T4 revised merchant qualification"));
            baseReg.ForProvider("vanilla", otherSource).Submit(Vanilla());
            var revised = baseReg.Freeze(); var previous = Make(1, Vanilla());
            Check(previous.Pin != revised.Pin && previous.TryGetProviderSourcePin("vanilla", out var a) && a == FixturePin &&
                revised.TryGetProviderSourcePin("vanilla", out var b) && b == otherSource, "two different sources aliased");
            var snapshot = AtomicCatalogManifestV1.ReadPinnedForInspection(revised.CopyEncoded(), 1, revised.Pin);
            Check(snapshot.TryGetProviderSourcePin("vanilla", out var persisted) && persisted == otherSource, "lost source on read");
            string root = Path.Combine(tempRoot, "catalog-source-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            AtomicCatalogPackStore.Stage(root, previous);
            Reject(() => AtomicCatalogPackStore.Stage(root, revised));
            Check(AtomicCatalogPackStore.ReadSelected(root, 1, previous.Pin).Pin == previous.Pin, "rewrote existing source selection");
        });
        test("Atomic catalog: archived declarations alone cannot stand in for the installed runtime handle", () =>
        {
            var selection = Make(2, Vanilla());
            var offline = AtomicCatalogManifestV1.ReadPinnedForInspection(selection.CopyEncoded(), selection.Revision, selection.Pin);
            Check(!typeof(AtomicInstalledCatalogV1).IsAssignableFrom(offline.GetType()), "offline type allowed as a planning handle");
            var missing = new AtomicCatalogRegistryV1(Build, 2, Dep("vanilla"));
            Reject(() => AtomicInstalledCatalogV1.Bind(missing, offline.Revision, offline.Pin));
            var changed = new AtomicCatalogRegistryV1(Build, 2, Dep("vanilla"));
            changed.ForProvider("vanilla", new string('b', 64)).Submit(Vanilla());
            Reject(() => AtomicInstalledCatalogV1.Bind(changed, offline.Revision, offline.Pin));
            var installed = new AtomicCatalogRegistryV1(Build, 2, Dep("vanilla"));
            installed.ForProvider("vanilla", FixturePin).Submit(Vanilla());
            Reject(() => AtomicInstalledCatalogV1.Bind(installed, 3, offline.Pin));
            var handle = AtomicInstalledCatalogV1.Bind(installed, offline.Revision, offline.Pin);
            Check(ReferenceEquals(handle.Manifest, installed.Freeze()) && !ReferenceEquals(handle.Manifest, offline),
                "did not bind the installed source");
        });
        test("Atomic catalog: selected exact provider, revisions and dependency graph are required", () =>
        {
            var r = new AtomicCatalogRegistryV1(Build, 1, Dep("vanilla"), Dep("instruments", 7));
            Sealed(() => r.ForProvider("unknown", FixturePin));
            r.ForProvider("vanilla", FixturePin).Submit(Vanilla()); Reject(() => r.Freeze());
            Reject(() => Make(1, Instruments()));
            var a = new AtomicProviderPack("a", 1, Build, new[] { Dep("b") });
            var b = new AtomicProviderPack("b", 1, Build, new[] { Dep("a") });
            Reject(() => Make(1, a, b));
            Reject(() => Make(1, Vanilla(), new AtomicProviderPack("a", 1, Build, new[] { Dep("vanilla", 2) })));
            Reject(() => Make(1, Vanilla(), new AtomicProviderPack("a", 1, Build, new[] { Dep("vanilla"), Dep("vanilla") })));
            var wrong = new AtomicCatalogRegistryV1(Build, 1, Dep("vanilla"));
            Reject(() => wrong.ForProvider("vanilla", FixturePin).Submit(new AtomicProviderPack("a", 1, Build)));
            Reject(() => wrong.Freeze());
            var dup = new AtomicCatalogRegistryV1(Build, 1, Dep("vanilla"));
            var h = dup.ForProvider("vanilla", FixturePin); h.Submit(Vanilla()); Reject(() => h.Submit(Vanilla())); Reject(() => dup.Freeze());
            Reject(() => Make(1, new AtomicProviderPack("vanilla", 1, "1.0.3")));
        });
        test("Atomic catalog: collisions, ambiguous binding and undeclared native dependency fail closed", () =>
        {
            Reject(() => Make(1, Vanilla(), Instruments(11)));
            Reject(() => Make(1, Vanilla(), Instruments(site: 355)));
            Reject(() => Make(1, new AtomicProviderPack("vanilla", 1, Build, items: new[] { Item("Vanilla:book", 1) })));
            Reject(() => Make(1, Vanilla(), new AtomicProviderPack("x", 1, Build, new[] { Dep("vanilla") },
                new[] { Item("vanilla:compass", 700) })));
            Reject(() => Make(1, Vanilla(), new AtomicProviderPack("x", 1, Build,
                offers: new[] { Offer("x:offer", "vanilla:compass", 600) })));
            Reject(() => Make(1, Vanilla(), new AtomicProviderPack("x", 1, Build, new[] { Dep("vanilla") },
                offers: new[] { Offer("x:offer", "vanilla:missing", 600) })));
            Reject(() => Make(1, new AtomicProviderPack("vanilla", 1, Build, items: new[] { Item("vanilla:same", 1) },
                rules: new[] { new AtomicPriceRuleDefinition("vanilla:same", 1, Inputs) })));
            Reject(() => Make(1, new AtomicProviderPack("vanilla", 1, Build,
                items: new[] { new AtomicItemDefinition("vanilla:c", 1, 0, 0, "vanilla:held") })));
        });
        test("Atomic catalog: incompatible, unauthorized, duplicated or tied decorators cannot win by load order", () =>
        {
            Reject(() => Make(1, Vanilla(), Pricing()));
            Reject(() => Make(1, Vanilla("sale:apply-early", "sale:apply-early"), Pricing()));
            foreach (bool reverse in new[] { false, true })
                Reject(() => Make(1, Pricing(reverse, 10), Vanilla("sale:apply-early", "sale:apply-late")));
            Reject(() => Make(1, Pricing(inputs: AtomicPriceInputs.Stock), Vanilla("sale:apply-early", "sale:apply-late")));
            Reject(() => Make(1, Pricing(inputs: (AtomicPriceInputs)512), Vanilla("sale:apply-early", "sale:apply-late")));
            Reject(() => Make(1, Vanilla("sale:apply-early"), new AtomicProviderPack("sale", 2, Build, new[] { Dep("vanilla") },
                decorators: new[] { new AtomicPriceDecoratorDefinition("sale:apply-early", 1, "vanilla:shelf-355", 10, "vanilla:shelf-price") })));
        });
        test("Atomic catalog: exact pin and canonical, bounded, strictly versioned ABI before offline inspection", () =>
        {
            var empty = Make(1, new AtomicProviderPack("vanilla", 1, Build));
            Check(empty.Pin == "db4969cd23f94baea174f94ef9c589cf7eaa578b85cbba0b8d4a63a2ad9ac931", "ACM1 shared ABI changed");
            var c = Make(3, Vanilla(), Instruments());
            byte[] bytes = c.CopyEncoded();
            var detached = AtomicCatalogManifestV1.ReadPinnedForInspection(bytes, c.Revision, c.Pin);
            Check(detached.Pin == c.Pin && detached.TryGetShelfSite(10355, out _), "no plugin execution or data loss");
            Reject(() => AtomicCatalogManifestV1.ReadPinnedForInspection(bytes, 2, c.Pin));
            Reject(() => AtomicCatalogManifestV1.ReadPinnedForInspection(bytes, 3, new string('0',64)));
            foreach (int i in new[] { 1, 7, 23, bytes.Length - 1 })
            {
                var shorted = bytes.Take(i).ToArray();
                Reject(() => AtomicCatalogManifestV1.ReadPinnedForInspection(shorted, 3, AtomicCatalogManifestV1.Hash(shorted)));
            }
            var trailing = bytes.Concat(new byte[] { 0 }).ToArray();
            Reject(() => AtomicCatalogManifestV1.ReadPinnedForInspection(trailing, 3, AtomicCatalogManifestV1.Hash(trailing)));
            var schema = (byte[])bytes.Clone(); schema[4] = 99;
            Reject(() => AtomicCatalogManifestV1.ReadPinnedForInspection(schema, 3, AtomicCatalogManifestV1.Hash(schema)));
            // Byte-level ordering may not be used to mint a second pin for the same declarations.
            var p = Make(1, new AtomicProviderPack("vanilla", 1, Build, items: new[] { Item("vanilla:aa", 1), Item("vanilla:bb", 2) }));
            var swapped = p.CopyEncoded(); var ascii = System.Text.Encoding.ASCII.GetString(swapped);
            int first = ascii.IndexOf("vanilla:aa", StringComparison.Ordinal) + 8;
            int last = ascii.IndexOf("vanilla:bb", StringComparison.Ordinal) + 8;
            swapped[first] = swapped[first + 1] = (byte)'b'; swapped[last] = swapped[last + 1] = (byte)'a';
            Reject(() => AtomicCatalogManifestV1.ReadPinnedForInspection(swapped, 1, AtomicCatalogManifestV1.Hash(swapped)));
        });
        test("Atomic catalog: staging two revisions never selects, overwrites or repairs either revision", () =>
        {
            string root = Path.Combine(tempRoot, "catalog-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            string pointer = Path.Combine(root, "checkpoint.manifest");
            File.WriteAllText(pointer, "previous checkpoint stays selected");
            string oldPin = Path.Combine(root, "world.content.v1.sha256"); File.WriteAllText(oldPin, "legacy pin");
            var a = Make(2, Vanilla()); var b = Make(3, Instruments(), Vanilla());
            string p1 = AtomicCatalogPackStore.Stage(root, a);
            Check(AtomicCatalogPackStore.Stage(root, a) == p1 && File.ReadAllBytes(p1).SequenceEqual(a.CopyEncoded()), "idempotent stage");
            Reject(() => AtomicCatalogPackStore.Stage(root, Make(2, Instruments(), Vanilla())));
            AtomicCatalogPackStore.Stage(root, b);
            Check(AtomicCatalogPackStore.ReadSelected(root, 2, a.Pin).Pin == a.Pin &&
                AtomicCatalogPackStore.ReadSelected(root, 3, b.Pin).Pin == b.Pin, "mixed immutable revisions");
            File.WriteAllBytes(p1, new byte[] { 1 });
            Reject(() => AtomicCatalogPackStore.Stage(root, a));
            Check(File.ReadAllBytes(p1).SequenceEqual(new byte[] { 1 }) && File.ReadAllText(oldPin) == "legacy pin" &&
                File.ReadAllText(pointer) == "previous checkpoint stays selected" && Directory.GetFiles(Path.GetDirectoryName(p1), "*.tmp").Length == 0,
                "stage overwrote, repaired or selected a reference");
        });
    }
}
