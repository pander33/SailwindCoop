using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts.Atomics;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // One auditable vanilla family. This adapter emits plans for the existing
    // transaction writer. It cannot append WAL, send packets or activate itself.
    internal static class AtomicCompassShelf104
    {
        internal const ushort Kind = 1;
        internal const string Version = "1.0.4";
        internal const string Projection = "vanilla:loose-shore-compass";
        private const AtomicPriceInputs PriceInputs = AtomicPriceInputs.BaseValue | AtomicPriceInputs.Reputation | AtomicPriceInputs.ExchangeRate;
        private const AtomicPriceInputs Available = PriceInputs | AtomicPriceInputs.Stock | AtomicPriceInputs.Region | AtomicPriceInputs.WorldTime;

        internal static AtomicProviderPack VanillaPack(string gameBuild = Version)
        {
            var offers = new List<AtomicShelfOfferDefinition>();
            var items = new SortedDictionary<string, AtomicItemDefinition>(StringComparer.Ordinal);
            foreach (ushort site in NativeCompassShelfBindings104.Sites)
            {
                NativeCompassShelfBindings104.TryGet(site, out var r);
                offers.Add(new AtomicShelfOfferDefinition(r.OfferKey, 1, r.ItemKey, site, NativeCompassShelfBindings104.PriceRule, Available));
                items[r.ItemKey] = new AtomicItemDefinition(r.ItemKey, 1, 1, r.Prefab, Projection);
            }
            return new AtomicProviderPack("vanilla", 1, gameBuild, items: new List<AtomicItemDefinition>(items.Values).ToArray(),
                offers: offers.ToArray(), rules: new[] { new AtomicPriceRuleDefinition(NativeCompassShelfBindings104.PriceRule, 1, PriceInputs) });
        }

        internal static void RegisterVanilla(AtomicCatalogRegistryV1 installedRegistry) =>
            installedRegistry.ForProvider("vanilla", NativeCompassShelfBindings104.SourcePin).Submit(VanillaPack());

        // A stopped-world installer may submit the proof for this one domain;
        // joining a session, knowing the game's version or matching a CSV alone
        // does not supply that proof. Registration does not select/enable a mode.
        internal static void RegisterVerified(AtomicCatalogRegistryV1 registry, string gameBuild, string verifiedContract)
        {
            if (verifiedContract == null || !string.Equals(verifiedContract, NativeCompassShelfBindings104.ContractPin, StringComparison.Ordinal))
                throw new InvalidDataException("A verified native compass shelf contract is required.");
            registry.ForProvider("vanilla", verifiedContract).Submit(VanillaPack(gameBuild));
        }

        internal static byte[] Request(ushort site) => new[] { (byte)1, (byte)site, (byte)(site >> 8) };
        internal static bool TryRequest(byte[] bytes, out ushort site)
        {
            site = 0;
            if (bytes == null || bytes.Length != 3 || bytes[0] != 1) return false;
            site = (ushort)(bytes[1] | bytes[2] << 8);
            return site != 0;
        }

        internal static bool Accepts(AtomicCatalogManifestV1 manifest, NativeCompassShelfBindings104.Binding row)
            => manifest != null && manifest.TryGetProviderSourcePin("vanilla", out var source) &&
               (string.Equals(source, NativeCompassShelfBindings104.ContractPin, StringComparison.Ordinal) ||
                manifest.GameBuild == Version && string.Equals(source, NativeCompassShelfBindings104.SourcePin, StringComparison.Ordinal)) &&
               row != null && manifest.TryGetShelfSite(row.Site, out var offer) &&
               offer.Key == row.OfferKey && offer.ItemKey == row.ItemKey && offer.Revision == 1 && offer.AvailableInputs == Available &&
               manifest.TryGetItem(offer.ItemKey, out var item) && item.NativePrefab == row.Prefab && item.Revision == 1 &&
               item.StateSchemaRevision == 1 && item.ProjectionKey == Projection &&
               manifest.TryGetPriceChain(offer.Key, out var rules) && rules.Count == 1 &&
               rules[0].Key == NativeCompassShelfBindings104.PriceRule && rules[0].Revision == 1 && rules[0].RequiredInputs == PriceInputs;

        internal sealed class Terms
        {
            internal string Pin, OfferKey, ItemKey;
            internal int CatalogRevision, BaseValue, Balance;
            internal float Multiplier;
            internal Guid Treasury;
            internal NativeShelfOffer Offer;
            internal NativeShelfCheckoutWal.ShelfCut Stock;

            internal byte[] Encode()
            {
                using var buffer = new MemoryStream(256);
                using var w = new BinaryWriter(buffer, Encoding.UTF8, true);
                w.Write((byte)1); w.Write(Pin); w.Write(CatalogRevision); w.Write(OfferKey); w.Write(ItemKey);
                w.Write(Offer.Site); w.Write(Offer.Port); w.Write(Offer.Prefab); w.Write(Offer.Currency); w.Write(Offer.Debit);
                w.Write(BaseValue); w.Write(Multiplier); w.Write(Offer.Reputation); w.Write(Offer.Fx);
                w.Write(Treasury.ToByteArray()); w.Write(Balance); w.Write(Stock.Revision); w.Write(Stock.ReadyUtcMs);
                w.Write(Offer.Anchor.x); w.Write(Offer.Anchor.y); w.Write(Offer.Anchor.z);
                w.Write(Offer.Rotation.x); w.Write(Offer.Rotation.y); w.Write(Offer.Rotation.z); w.Write(Offer.Rotation.w);
                w.Write(Offer.Scene); w.Write(Offer.Health); w.Write(Offer.Amount); w.Write(Offer.DayOnly);
                return buffer.ToArray();
            }

            internal static Terms Read(byte[] data)
            {
                if (data == null || data.Length > 512) throw Bad();
                try { return ReadBounded(data); }
                catch (EndOfStreamException) { throw Bad(); }
                catch (FormatException) { throw Bad(); }
                catch (ArgumentException) { throw Bad(); }
            }

            private static Terms ReadBounded(byte[] data)
            {
                using var r = new BinaryReader(new MemoryStream(data, false), Encoding.UTF8);
                if (r.ReadByte() != 1) throw Bad();
                var t = new Terms { Pin = r.ReadString(), CatalogRevision = r.ReadInt32(), OfferKey = r.ReadString(), ItemKey = r.ReadString() };
                ushort site = r.ReadUInt16();
                int port = r.ReadInt32(), prefab = r.ReadInt32(), currency = r.ReadInt32(), debit = r.ReadInt32();
                t.BaseValue = r.ReadInt32(); t.Multiplier = r.ReadSingle();
                int rep = r.ReadInt32(); float rate = r.ReadSingle();
                t.Treasury = new Guid(r.ReadBytes(16)); t.Balance = r.ReadInt32();
                t.Stock = new NativeShelfCheckoutWal.ShelfCut(r.ReadUInt32(), r.ReadInt64());
                var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                var rot = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                t.Offer = new NativeShelfOffer(site, port, prefab, currency, debit, pos, rot, r.ReadString(),
                    r.ReadSingle(), r.ReadSingle(), r.ReadBoolean(), rep, rate);
                if (r.BaseStream.Position != data.Length || t.Pin.Length != 64 || t.CatalogRevision < 1 ||
                    t.OfferKey != "vanilla:shelf-" + site.ToString(CultureInfo.InvariantCulture) ||
                    (prefab == 80 ? t.ItemKey != "vanilla:compass-a" : prefab != 82 || t.ItemKey != "vanilla:compass-m") ||
                    !t.Offer.IsValid || !t.Offer.DayOnly || t.Offer.Health != 0 || t.Offer.Amount != 0 ||
                    t.Balance < debit || t.Stock.Revision >= NativeShelfCheckoutWal.MaximumRevision ||
                    (t.Stock.Revision == 0 ? t.Stock.ReadyUtcMs != 0 : t.Stock.ReadyUtcMs <= 0) || t.BaseValue <= 0 || !NativeShelfOffer.Finite(t.Multiplier) || t.Multiplier <= 0 ||
                    !NativeShelfOffer.Finite(rate) || rate <= 0 || !AtomicIntentCodec.Same(data, t.Encode())) throw Bad();
                foreach (char c in t.Pin)
                    if (!(c >= '0' && c <= '9' || c >= 'a' && c <= 'f')) throw Bad();
                return t;
            }
        }

        internal static uint NextItem(WorldDatabase db)
        {
            uint candidate = Math.Max(1u, db.NextItemId);
            while (candidate <= int.MaxValue && db.Items.ContainsKey(candidate)) candidate++;
            return candidate <= int.MaxValue ? candidate : 0;
        }

        internal static InvalidDataException Bad() => new InvalidDataException("Invalid atomic compass shelf transition.");
    }

    public sealed partial class EconomyEngine
    {
        // Caller has already authenticated and verified merchant access under the
        // shared cut. No client-supplied pose, catalog, rate, debit, wallet or item is accepted.
        internal byte[] QuoteAtomicCompassShelf(AtomicIntentKey key, ushort site, AtomicInstalledCatalogV1 installed,
            NativeShelfOffer authorizedOffer, long utcMs)
        {
            var manifest = installed?.Manifest;
            if (!key.Valid || key.WorldEpoch != _db.WorldEpoch || !Guid.TryParse(_db.WorldId, out var world) || key.WorldId != world ||
                (_db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) == 0 || NativeShelfCheckoutWal.IsEnabled(_db) ||
                key.Lineage != AtomicIntentWal.ReadLineage(_db) || utcMs <= 0 || utcMs > long.MaxValue - NativeShelfCheckoutWal.CooldownMs ||
                !NativeCompassShelfBindings104.TryGet(site, out var row) || !AtomicCompassShelf104.Accepts(manifest, row) ||
                authorizedOffer == null || !authorizedOffer.IsValid || !_db.Players.TryGetValue(key.Actor, out var payer) ||
                payer.Reputation == null || row.Currency >= payer.Reputation.Length ||
                !VanillaShelfSites.TryGet(site, out var prefab, out var anchor) || prefab != row.Prefab ||
                !WorldServerHost.SameShelfTerms(authorizedOffer, row.Resolve(anchor, payer.Reputation[row.Currency], authorizedOffer.Fx)))
                return null;
            var stock = NativeShelfCheckoutWal.ReadStock(_db, site);
            var wallet = ResolveActiveWallet(payer, out var crew);
            if (wallet?.Length != 4 || wallet[row.Currency] < authorizedOffer.Debit ||
                (crew != null && !crew.MemberPlayerIds.Contains(key.Actor)) || stock.ReadyUtcMs > utcMs ||
                stock.Revision >= NativeShelfCheckoutWal.MaximumRevision) return null;
            return new AtomicCompassShelf104.Terms
            {
                Pin = manifest.Pin, CatalogRevision = manifest.Revision, OfferKey = row.OfferKey, ItemKey = row.ItemKey,
                BaseValue = row.BaseValue, Multiplier = row.Multiplier, Treasury = crew?.CrewId ?? Guid.Empty,
                Balance = wallet[row.Currency], Stock = stock, Offer = authorizedOffer,
            }.Encode();
        }

        internal AtomicCommitPlan PlanAtomicCompassShelf(AtomicIntentKey key, byte[] request, byte[] issued,
            AtomicInstalledCatalogV1 installed, NativeShelfOffer authorizedOffer, long utcMs)
        {
            if (!AtomicCompassShelf104.TryRequest(request, out var site) || issued == null) return null;
            var current = QuoteAtomicCompassShelf(key, site, installed, authorizedOffer, utcMs);
            if (current == null || !AtomicIntentCodec.Same(current, issued)) return null;
            var t = AtomicCompassShelf104.Terms.Read(current);
            uint id = AtomicCompassShelf104.NextItem(_db);
            if (id == 0 || id > int.MaxValue) return null;
            var f = NativeShelfCheckoutWal.MakeFacts(key.WorldEpoch, key.Actor, t.Treasury, id, t.Offer, t.Balance, t.Stock, utcMs);
            return new AtomicCommitPlan(f.EncodeFacts(), NativeShelfCheckoutWire.EncodeProjection(f.Projection));
        }
    }

    internal sealed class AtomicCompassShelfReducer : IAtomicDomainReducer
    {
        public ushort Kind => AtomicCompassShelf104.Kind;

        private static NativeShelfCheckoutWal.Facts Decode(WorldDatabase db, AtomicIntentKey key, ulong op, long utc,
            byte[] request, byte[] terms, byte[] bytes, byte[] result, out int[] wallet)
        {
            // Historical validation uses only the durable open quote, frame evidence
            // and preceding world state, never today's catalog, rates, flags or hooks.
            if (op == 0 || utc <= 0 || utc > long.MaxValue - NativeShelfCheckoutWal.CooldownMs ||
                !AtomicCompassShelf104.TryRequest(request, out var site) || bytes == null || bytes.Length > 768 ||
                !NativeShelfCheckoutWire.TryProjection(result, out var projection) || projection.ItemId == 0 || projection.ItemId != AtomicCompassShelf104.NextItem(db) || projection.Site != site)
                throw AtomicCompassShelf104.Bad();
            var t = AtomicCompassShelf104.Terms.Read(terms);
            if (t.Offer.Site != site) throw AtomicCompassShelf104.Bad();
            var f = NativeShelfCheckoutWal.MakeFacts(key.WorldEpoch, key.Actor, t.Treasury, projection.ItemId,
                t.Offer, t.Balance, t.Stock, utc);
            if (!AtomicIntentCodec.Same(bytes, f.EncodeFacts()) ||
                !AtomicIntentCodec.Same(result, NativeShelfCheckoutWire.EncodeProjection(f.Projection))) throw AtomicCompassShelf104.Bad();
            wallet = NativeShelfCheckoutWal.ValidateEffect(db, key.Actor, utc, f);
            return f;
        }

        public void ValidateOpen(AtomicIntentKey key, byte[] request, byte[] terms)
        {
            if (!key.Valid || !AtomicCompassShelf104.TryRequest(request, out var site) ||
                AtomicCompassShelf104.Terms.Read(terms).Offer.Site != site) throw AtomicCompassShelf104.Bad();
        }

        public void Validate(WorldDatabase db, AtomicIntentKey key, ulong op, long utc, byte[] request, byte[] terms, byte[] facts, byte[] result)
        {
            Decode(db, key, op, utc, request, terms, facts, result, out _);
        }
        public void Apply(WorldDatabase db, AtomicIntentKey key, ulong op, long utc, byte[] request, byte[] terms, byte[] facts, byte[] result)
        {
            var f = Decode(db, key, op, utc, request, terms, facts, result, out var wallet);
            NativeShelfCheckoutWal.Apply(db, f, wallet, f.EncodeStock());
        }
    }

    internal sealed partial class AtomicIntentWal
    {
        partial void RegisterBuiltInDomains() => RegisterDomain(new AtomicCompassShelfReducer());
    }
}
