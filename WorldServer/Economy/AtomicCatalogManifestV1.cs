using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Server.Contracts.Atomics;

namespace SailwindCoop.WorldServer
{
    // One instance per offline/startup selection. Provider identity comes from the
    // operator's selection and the registration handle, never from a network peer.
    internal sealed class AtomicCatalogRegistryV1
    {
        private readonly object _gate = new object();
        private readonly Dictionary<string, int> _expected = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<string, AtomicProviderPack> _packs = new Dictionary<string, AtomicProviderPack>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _sourcePins = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly string _gameBuild;
        private readonly int _revision;
        private bool _sealed;
        private string _fault;
        private AtomicCatalogManifestV1 _result;

        internal AtomicCatalogRegistryV1(string gameBuild, int revision, params AtomicProviderDependency[] expected)
        {
            if (!AtomicCatalogManifestV1.BuildId(gameBuild) || revision <= 0 || expected == null ||
                expected.Length == 0 || expected.Length > 32) throw new InvalidDataException("Invalid atomic catalog selection.");
            _gameBuild = gameBuild; _revision = revision;
            foreach (var e in expected)
            {
                if (e == null || !AtomicCatalogManifestV1.Token(e.Id) || e.Revision <= 0 || _expected.ContainsKey(e.Id))
                    throw new InvalidDataException("Invalid or duplicate selected atomic provider.");
                _expected.Add(e.Id, e.Revision);
            }
        }

        // The per-provider evidence is supplied by the host that verified the installed
        // source, not by the registration DTO. It pins qualified data and code inputs
        // not otherwise present in the declaration (e.g. native merchant bindings).
        internal IAtomicCatalogRegistrarV1 ForProvider(string authenticatedProviderId, string verifiedSourcePin)
        {
            lock (_gate)
            {
                if (_sealed) throw new InvalidOperationException("Atomic catalog is frozen.");
                if (authenticatedProviderId == null || !_expected.ContainsKey(authenticatedProviderId))
                    throw new InvalidOperationException("Atomic provider is not selected.");
                if (!AtomicCatalogManifestV1.ValidPin(verifiedSourcePin)) throw new InvalidDataException("A verified atomic source pin is required for " + authenticatedProviderId);
                return new BoundRegistration(this, authenticatedProviderId, verifiedSourcePin);
            }
        }

        private sealed class BoundRegistration : IAtomicCatalogRegistrarV1
        {
            private readonly AtomicCatalogRegistryV1 _registry;
            private readonly string _owner;
            private readonly string _sourcePin;
            internal BoundRegistration(AtomicCatalogRegistryV1 registry, string owner, string sourcePin)
            { _registry = registry; _owner = owner; _sourcePin = sourcePin; }
            public void Submit(AtomicProviderPack pack)
            {
                lock (_registry._gate)
                {
                    if (_registry._sealed) throw new InvalidOperationException("Atomic catalog is frozen.");
                    if (pack == null || pack.ProviderId != _owner || pack.Revision != _registry._expected[_owner] ||
                        pack.GameBuild != _registry._gameBuild || _registry._packs.ContainsKey(_owner))
                    {
                        // Do not let "catch the second registration" turn first-wins into an authority rule.
                        _registry._fault = "Conflicting atomic pack for selected provider: " + _owner;
                        throw new InvalidDataException(_registry._fault);
                    }
                    _registry._packs.Add(_owner, pack);
                    _registry._sourcePins.Add(_owner, _sourcePin);
                }
            }
        }

        internal AtomicCatalogManifestV1 Freeze()
        {
            lock (_gate)
            {
                if (_result != null) return _result;
                if (_fault != null) throw new InvalidDataException(_fault);
                if (_sealed) throw new InvalidOperationException("Atomic catalog freeze failed.");
                _sealed = true;
                foreach (string k in _expected.Keys.OrderBy(x => x, StringComparer.Ordinal))
                    if (!_packs.ContainsKey(k)) throw new InvalidDataException("Missing selected atomic provider: " + k);
                _result = AtomicCatalogManifestV1.Compile(_gameBuild, _revision, _packs, _sourcePins);
                return _result;
            }
        }
    }

    // A detached manifest is deliberately NOT a planning input. Only this handle
    // certifies that a host-built registry of independently verified installed sources
    // matched a generation's selected reference. It does not publish or open a world.
    internal sealed class AtomicInstalledCatalogV1
    {
        internal AtomicCatalogManifestV1 Manifest { get; }
        private AtomicInstalledCatalogV1(AtomicCatalogManifestV1 installed) { Manifest = installed; }

        internal static AtomicInstalledCatalogV1 Bind(AtomicCatalogRegistryV1 installedRegistry, int selectedRevision, string selectedPin)
        {
            if (installedRegistry == null) throw new ArgumentNullException(nameof(installedRegistry));
            if (selectedRevision <= 0 || !AtomicCatalogManifestV1.ValidPin(selectedPin))
                throw new InvalidDataException("A verified world generation's atomic reference is required.");
            var installed = installedRegistry.Freeze();
            if (installed.Revision != selectedRevision || !string.Equals(installed.Pin, selectedPin, StringComparison.Ordinal))
                throw new InvalidDataException("Installed atomic provider selection does not match the world's revision and pin.");
            return new AtomicInstalledCatalogV1(installed);
        }
    }

    // Immutable declaration snapshot, not an admission marker or payment authority.
    // The operator-selected gameplay runtime must separately qualify projection/planner
    // implementations at these revisions before an offer can be quoted.
    internal sealed partial class AtomicCatalogManifestV1
    {
        internal const int MaxEncodedBytes = 2 * 1024 * 1024;
        internal string GameBuild { get; }
        internal int Revision { get; }
        internal string Pin { get; }
        private readonly byte[] _encoded;
        private readonly Dictionary<string, string> _sources;
        private readonly Dictionary<string, AtomicShelfOfferDefinition> _offers;
        private readonly Dictionary<string, AtomicItemDefinition> _items;
        private readonly Dictionary<int, AtomicShelfOfferDefinition> _sites;
        private readonly Dictionary<string, IReadOnlyList<AtomicPriceRuleDefinition>> _chains;
        private AtomicCatalogManifestV1(string build, int revision, byte[] encoded, Dictionary<string, string> sources,
            Dictionary<string, AtomicItemDefinition> items, Dictionary<string, AtomicShelfOfferDefinition> offers,
            Dictionary<int, AtomicShelfOfferDefinition> sites, Dictionary<string, IReadOnlyList<AtomicPriceRuleDefinition>> chains)
        {
            GameBuild = build; Revision = revision; _encoded = encoded; _sources = sources; Pin = Hash(encoded);
            _items = items; _offers = offers; _sites = sites; _chains = chains;
        }

        internal bool TryGetProviderSourcePin(string providerId, out string pin) => _sources.TryGetValue(providerId, out pin);
        internal byte[] CopyEncoded() => (byte[])_encoded.Clone();
        internal bool TryGetOffer(string key, out AtomicShelfOfferDefinition offer) => _offers.TryGetValue(key, out offer);
        internal bool TryGetShelfSite(int nativeSite, out AtomicShelfOfferDefinition offer) => _sites.TryGetValue(nativeSite, out offer);
        internal bool TryGetItem(string key, out AtomicItemDefinition item) => _items.TryGetValue(key, out item);
        internal bool DeclaresNativePrefab(int prefab) => _items.Values.Any(i => i.NativePrefab == prefab);
        internal bool TryGetPriceChain(string offerKey, out IReadOnlyList<AtomicPriceRuleDefinition> chain) =>
            _chains.TryGetValue(offerKey, out chain);
        internal static string Hash(byte[] bytes)
        {
            using (var h = SHA256.Create()) return BitConverter.ToString(h.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        internal static bool Token(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length > 64 || s[0] < 'a' || s[0] > 'z') return false;
            foreach (char c in s)
                if (!(c >= 'a' && c <= 'z') && !(c >= '0' && c <= '9') && c != '.' && c != '-' && c != '_') return false;
            return true;
        }

        internal static bool ValidPin(string pin) => pin != null && pin.Length == 64 &&
            pin.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

        internal static bool BuildId(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length > 48 || s[0] < '0' || s[0] > '9') return false;
            foreach (char c in s)
                if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'z') && c != '.' && c != '-') return false;
            return true;
        }

        private static string NamespaceOf(string key)
        {
            int n = key == null ? -1 : key.IndexOf(':');
            if (n <= 0 || key.Length > 129 || !Token(key.Substring(0, n)) || !Token(key.Substring(n + 1)))
                throw new InvalidDataException("Invalid atomic namespaced key.");
            return key.Substring(0, n);
        }

        private static void Define(string owner, string key, int revision, HashSet<string> ids)
        {
            if (NamespaceOf(key) != owner || revision <= 0 || !ids.Add(key))
                throw new InvalidDataException("Duplicate, foreign or unversioned atomic declaration: " + key);
        }

        private static void RequireReference(AtomicProviderPack source, string key)
        {
            string owner = NamespaceOf(key);
            if (owner != source.ProviderId && !source.Dependencies.Any(d => d.Id == owner))
                throw new InvalidDataException("Missing explicit dependency from " + source.ProviderId + " to " + owner);
        }

        private static void Inputs(AtomicPriceInputs input)
        {
            const AtomicPriceInputs known = AtomicPriceInputs.BaseValue | AtomicPriceInputs.Reputation | AtomicPriceInputs.ExchangeRate |
                AtomicPriceInputs.WorldTime | AtomicPriceInputs.Stock | AtomicPriceInputs.Region;
            if ((input & ~known) != 0) throw new InvalidDataException("Unknown atomic pricing input.");
        }

        internal static AtomicCatalogManifestV1 Compile(string build, int revision, IReadOnlyDictionary<string, AtomicProviderPack> packs, Dictionary<string, string> sourcePins)
        {
            var ordered = packs.Values.OrderBy(p => p.ProviderId, StringComparer.Ordinal).ToArray();
            int rows = ordered.Sum(p => p.Items.Count + p.Offers.Count + p.Rules.Count + p.Decorators.Count);
            if (rows > 8192 || ordered.Sum(p => p.Offers.Sum(o => o?.PermittedDecorators.Count ?? 0)) > 16384)
                throw new InvalidDataException("Atomic manifest exceeds table budget.");
            CheckDependencies(ordered, packs);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var nativePrefabIds = new HashSet<int>();
            var items = new Dictionary<string, AtomicItemDefinition>(StringComparer.Ordinal);
            var sites = new Dictionary<int, AtomicShelfOfferDefinition>();
            var offers = new Dictionary<string, AtomicShelfOfferDefinition>(StringComparer.Ordinal);
            var rules = new Dictionary<string, AtomicPriceRuleDefinition>(StringComparer.Ordinal);
            var decorations = new Dictionary<string, List<AtomicPriceDecoratorDefinition>>(StringComparer.Ordinal);
            foreach (var p in ordered)
            {
                string owner = p.ProviderId;
                foreach (var item in p.Items)
                {
                    if (item == null) throw new InvalidDataException("Null item in " + owner);
                    Define(owner, item.Key, item.Revision, ids); RequireReference(p, item.ProjectionKey);
                    if (item.NativePrefab < 0 || item.NativePrefab > 65535 || !nativePrefabIds.Add(item.NativePrefab) || item.StateSchemaRevision <= 0)
                        throw new InvalidDataException("Invalid or ambiguous atomic prefab: " + item.Key);
                    items.Add(item.Key, item);
                }
                foreach (var rule in p.Rules)
                {
                    if (rule == null) throw new InvalidDataException("Null price rule in " + owner);
                    Define(owner, rule.Key, rule.Revision, ids); Inputs(rule.RequiredInputs); rules.Add(rule.Key, rule);
                }
                foreach (var offer in p.Offers)
                {
                    if (offer == null) throw new InvalidDataException("Null shelf offer in " + owner);
                    Define(owner, offer.Key, offer.Revision, ids); RequireReference(p, offer.ItemKey); RequireReference(p, offer.BasePriceRuleKey);
                    Inputs(offer.AvailableInputs);
                    if (offer.NativeSite < 0 || sites.ContainsKey(offer.NativeSite))
                        throw new InvalidDataException("Invalid or ambiguous atomic shelf site: " + offer.Key);
                    var allow = new HashSet<string>(StringComparer.Ordinal);
                    foreach (string k in offer.PermittedDecorators)
                    {
                        NamespaceOf(k);
                        if (!allow.Add(k)) throw new InvalidDataException("Repeated decorator consent on " + offer.Key);
                    }
                    sites.Add(offer.NativeSite, offer); offers.Add(offer.Key, offer);
                    decorations.Add(offer.Key, new List<AtomicPriceDecoratorDefinition>());
                }
            }
            foreach (var p in ordered)
                foreach (var d in p.Decorators)
                {
                    if (d == null) throw new InvalidDataException("Null decorator in " + p.ProviderId);
                    Define(p.ProviderId, d.Key, d.Revision, ids); RequireReference(p, d.OfferKey); RequireReference(p, d.PriceRuleKey);
                    if (!offers.TryGetValue(d.OfferKey, out var o) || !o.PermittedDecorators.Contains(d.Key) ||
                        d.Order <= 0 || d.Order > 65535)
                        throw new InvalidDataException("Unauthorized, unranked or unresolved atomic decorator: " + d.Key);
                    decorations[o.Key].Add(d);
                }

            var chains = new Dictionary<string, IReadOnlyList<AtomicPriceRuleDefinition>>(StringComparer.Ordinal);
            foreach (var offer in offers.Values)
            {
                if (!items.ContainsKey(offer.ItemKey)) throw new InvalidDataException("Missing item for " + offer.Key);
                var chain = new List<AtomicPriceRuleDefinition>();
                var used = new HashSet<string>(StringComparer.Ordinal);
                void Append(string key)
                {
                    if (!rules.TryGetValue(key, out var rule) || (rule.RequiredInputs & ~offer.AvailableInputs) != 0 || !used.Add(key))
                        throw new InvalidDataException("Missing, repeated or incompatible price rule " + key + " for " + offer.Key);
                    chain.Add(rule);
                }
                Append(offer.BasePriceRuleKey);
                int last = 0;
                foreach (var d in decorations[offer.Key].OrderBy(x => x.Order))
                {
                    if (d.Order == last) throw new InvalidDataException("Ambiguous atomic decorator precedence for " + offer.Key);
                    Append(d.PriceRuleKey); last = d.Order;
                }
                chains.Add(offer.Key, new ReadOnlyCollection<AtomicPriceRuleDefinition>(chain));
            }
            var frozenSources = new Dictionary<string, string>(sourcePins, StringComparer.Ordinal);
            byte[] encoded = Encode(build, revision, ordered, frozenSources);
            return new AtomicCatalogManifestV1(build, revision, encoded, frozenSources, items, offers, sites, chains);
        }

        private static void CheckDependencies(AtomicProviderPack[] ordered, IReadOnlyDictionary<string, AtomicProviderPack> packs)
        {
            var done = new HashSet<string>(StringComparer.Ordinal);
            var active = new HashSet<string>(StringComparer.Ordinal);
            void Visit(AtomicProviderPack p)
            {
                if (done.Contains(p.ProviderId)) return;
                if (!active.Add(p.ProviderId)) throw new InvalidDataException("Atomic provider cycle: " + p.ProviderId);
                var unique = new HashSet<string>(StringComparer.Ordinal);
                foreach (var d in p.Dependencies)
                {
                    if (d == null || !Token(d.Id) || d.Revision <= 0 || !unique.Add(d.Id) ||
                        !packs.TryGetValue(d.Id, out var dep) || dep.Revision != d.Revision)
                        throw new InvalidDataException("Missing, duplicate or wrong-revision dependency for " + p.ProviderId + ": " + d?.Id);
                    Visit(dep);
                }
                active.Remove(p.ProviderId); done.Add(p.ProviderId);
            }
            foreach (var p in ordered) Visit(p);
        }
    }
}
