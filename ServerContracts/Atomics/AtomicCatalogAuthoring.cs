using System;
using System.Collections.Generic;

namespace SailwindCoop.Server.Contracts.Atomics
{
    // Proposals from an installed provider. Registration is data-only; this API cannot
    // read a world, compute an exchange rate, spend, spawn or execute on WAL replay.
    // The host binds a registrar to an independently authorized identity and revision.
    public interface IAtomicCatalogRegistrarV1
    {
        void Submit(AtomicProviderPack pack);
    }

    [Flags]
    public enum AtomicPriceInputs
    {
        None = 0, BaseValue = 1, Reputation = 2, ExchangeRate = 4,
        WorldTime = 8, Stock = 16, Region = 32
    }

    public sealed class AtomicProviderDependency
    {
        public string Id { get; }
        public int Revision { get; }
        public AtomicProviderDependency(string id, int revision) { Id = id; Revision = revision; }
    }

    public sealed class AtomicItemDefinition
    {
        public string Key { get; }
        public int Revision { get; }
        public int StateSchemaRevision { get; }
        public int NativePrefab { get; }
        public string ProjectionKey { get; }
        public AtomicItemDefinition(string key, int revision, int stateSchemaRevision, int nativePrefab, string projectionKey)
        {
            Key = key; Revision = revision; StateSchemaRevision = stateSchemaRevision;
            NativePrefab = nativePrefab; ProjectionKey = projectionKey;
        }
    }

    // One qualified native spawner site, one explicitly selected base rule.
    // A decorator must be permitted by its complete stable key, not just its namespace.
    // Listing a decorator here does not install it or require that optional provider.
    public sealed class AtomicShelfOfferDefinition
    {
        public string Key { get; }
        public int Revision { get; }
        public string ItemKey { get; }
        public int NativeSite { get; }
        public string BasePriceRuleKey { get; }
        public AtomicPriceInputs AvailableInputs { get; }
        public IReadOnlyList<string> PermittedDecorators { get; }
        public AtomicShelfOfferDefinition(string key, int revision, string itemKey, int nativeSite, string basePriceRuleKey,
            AtomicPriceInputs availableInputs, params string[] permittedDecorators)
        {
            Key = key; Revision = revision; ItemKey = itemKey; NativeSite = nativeSite;
            BasePriceRuleKey = basePriceRuleKey; AvailableInputs = availableInputs;
            if (permittedDecorators != null && permittedDecorators.Length > 32) throw new ArgumentOutOfRangeException(nameof(permittedDecorators));
            var consent = permittedDecorators == null ? new string[0] : (string[])permittedDecorators.Clone();
            Array.Sort(consent, StringComparer.Ordinal);
            PermittedDecorators = Array.AsReadOnly(consent);
        }
    }

    public sealed class AtomicPriceRuleDefinition
    {
        public string Key { get; }
        public int Revision { get; }
        public AtomicPriceInputs RequiredInputs { get; }
        public AtomicPriceRuleDefinition(string key, int revision, AtomicPriceInputs requiredInputs)
        { Key = key; Revision = revision; RequiredInputs = requiredInputs; }
    }

    public sealed class AtomicPriceDecoratorDefinition
    {
        public string Key { get; }
        public int Revision { get; }
        public string OfferKey { get; }
        public int Order { get; }
        public string PriceRuleKey { get; }
        public AtomicPriceDecoratorDefinition(string key, int revision, string offerKey, int order, string priceRuleKey)
        { Key = key; Revision = revision; OfferKey = offerKey; Order = order; PriceRuleKey = priceRuleKey; }
    }

    public sealed class AtomicProviderPack
    {
        public string ProviderId { get; }
        public int Revision { get; }
        public string GameBuild { get; }
        public IReadOnlyList<AtomicProviderDependency> Dependencies { get; }
        public IReadOnlyList<AtomicItemDefinition> Items { get; }
        public IReadOnlyList<AtomicShelfOfferDefinition> Offers { get; }
        public IReadOnlyList<AtomicPriceRuleDefinition> Rules { get; }
        public IReadOnlyList<AtomicPriceDecoratorDefinition> Decorators { get; }

        public AtomicProviderPack(string providerId, int revision, string gameBuild, AtomicProviderDependency[] dependencies = null,
            AtomicItemDefinition[] items = null, AtomicShelfOfferDefinition[] offers = null,
            AtomicPriceRuleDefinition[] rules = null, AtomicPriceDecoratorDefinition[] decorators = null)
        {
            ProviderId = providerId; Revision = revision; GameBuild = gameBuild;
            Dependencies = Copy(dependencies, 32); Items = Copy(items, 512); Offers = Copy(offers, 2048);
            Rules = Copy(rules, 128); Decorators = Copy(decorators, 256);
        }

        internal static IReadOnlyList<T> Copy<T>(T[] input, int limit)
        {
            if (input == null || input.Length == 0) return Array.AsReadOnly(new T[0]);
            if (input.Length > limit) throw new ArgumentOutOfRangeException(nameof(input), "Atomic pack table limit exceeded.");
            return Array.AsReadOnly((T[])input.Clone());
        }
    }
}
