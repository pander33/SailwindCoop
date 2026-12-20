using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Server.Contracts.Atomics;

namespace SailwindCoop.WorldServer
{
    internal sealed partial class AtomicCatalogManifestV1
    {
        private const uint Magic = 0x314D4341; // ACM1, little endian
        private const int Schema = 2; // The first unreleased stage lacked host-qualified provider source pins.

        private static byte[] Encode(string build, int revision, AtomicProviderPack[] ordered, IReadOnlyDictionary<string, string> sources)
        {
            using (var stream = new MemoryStream())
            using (var w = new BinaryWriter(stream, Encoding.ASCII, true))
            {
                void Text(string s)
                {
                    w.Write((ushort)s.Length);
                    foreach (char c in s) w.Write((byte)c); // grammar was validated before encoding
                }
                w.Write(Magic); w.Write(Schema); Text(build); w.Write(revision); w.Write(ordered.Length);
                foreach (var p in ordered)
                {
                    Text(p.ProviderId); w.Write(p.Revision); Text(sources[p.ProviderId]); // GameBuild is common and checked at registration
                    w.Write(p.Dependencies.Count);
                    foreach (var d in p.Dependencies.OrderBy(d => d.Id, StringComparer.Ordinal)) { Text(d.Id); w.Write(d.Revision); }
                    w.Write(p.Items.Count);
                    foreach (var i in p.Items.OrderBy(i => i.Key, StringComparer.Ordinal))
                    { Text(i.Key); w.Write(i.Revision); w.Write(i.StateSchemaRevision); w.Write(i.NativePrefab); Text(i.ProjectionKey); }
                    w.Write(p.Rules.Count);
                    foreach (var r in p.Rules.OrderBy(r => r.Key, StringComparer.Ordinal))
                    { Text(r.Key); w.Write(r.Revision); w.Write((int)r.RequiredInputs); }
                    w.Write(p.Offers.Count);
                    foreach (var o in p.Offers.OrderBy(o => o.Key, StringComparer.Ordinal))
                    {
                        Text(o.Key); w.Write(o.Revision); Text(o.ItemKey); w.Write(o.NativeSite); Text(o.BasePriceRuleKey);
                        w.Write((int)o.AvailableInputs); w.Write(o.PermittedDecorators.Count);
                        foreach (var k in o.PermittedDecorators.OrderBy(k => k, StringComparer.Ordinal)) Text(k);
                    }
                    w.Write(p.Decorators.Count);
                    foreach (var d in p.Decorators.OrderBy(d => d.Key, StringComparer.Ordinal))
                    { Text(d.Key); w.Write(d.Revision); Text(d.OfferKey); w.Write(d.Order); Text(d.PriceRuleKey); }
                    if (stream.Length > MaxEncodedBytes) throw new InvalidDataException("Atomic manifest exceeds byte budget.");
                }
                w.Flush();
                return stream.ToArray();
            }
        }

        // Identity-only promotion is licensed by the canonical bytes, not by an
        // installed provider's claim. In ACM1 schema 2 the one excluded field
        // follows the two words and the length-prefixed canonical ASCII build.
        internal bool IsEquivalentExceptRevision(AtomicCatalogManifestV1 other)
        {
            if (other == null || GameBuild != other.GameBuild || _encoded.Length != other._encoded.Length)
                return false;
            int revisionOffset = sizeof(uint) + sizeof(int) + sizeof(ushort) + GameBuild.Length;
            for (int i = 0; i < _encoded.Length; ++i)
            {
                if (i >= revisionOffset && i < revisionOffset + sizeof(int)) continue;
                if (_encoded[i] != other._encoded[i]) return false;
            }
            return true;
        }

        // A stopped-world reader can validate existing declarations without a loaded plugin.
        // This is NOT a source of startup authorization: before quoting, a host must
        // independently compile its installed providers and match the selected generation.
        internal static AtomicCatalogManifestV1 ReadPinnedForInspection(byte[] encoded, int expectedRevision, string expectedPin)
        {
            if (encoded == null || encoded.Length == 0 || encoded.Length > MaxEncodedBytes || expectedRevision <= 0 ||
                !ValidPin(expectedPin)) throw new InvalidDataException("Invalid atomic catalog reference.");
            // Parse the same bytes whose pin was verified, even if a caller retains its input buffer.
            var bytes = (byte[])encoded.Clone();
            if (Hash(bytes) != expectedPin) throw new InvalidDataException("Atomic catalog pin mismatch.");
            try
            {
                using (var s = new MemoryStream(bytes, false))
                using (var r = new BinaryReader(s, Encoding.ASCII, false))
                {
                    string Text()
                    {
                        int n = r.ReadUInt16();
                        if (n == 0 || n > 129 || n > s.Length - s.Position) throw new InvalidDataException("Invalid atomic string length.");
                        var data = r.ReadBytes(n);
                        if (data.Any(b => b > 127)) throw new InvalidDataException("Non-ASCII atomic key.");
                        return Encoding.ASCII.GetString(data);
                    }
                    T[] Rows<T>(int limit, Func<T> read)
                    {
                        int count = r.ReadInt32();
                        if (count < 0 || count > limit) throw new InvalidDataException("Invalid atomic table size.");
                        var a = new T[count];
                        for (int i = 0; i < a.Length; ++i) a[i] = read();
                        return a;
                    }
                    if (r.ReadUInt32() != Magic || r.ReadInt32() != Schema) throw new InvalidDataException("Unsupported atomic manifest schema.");
                    string build = Text();
                    int rev = r.ReadInt32();
                    if (rev != expectedRevision) throw new InvalidDataException("Atomic catalog revision mismatch.");
                    var sources = new Dictionary<string, string>(StringComparer.Ordinal);
                    var packs = Rows(32, () =>
                    {
                        string id = Text(); int providerRevision = r.ReadInt32(); string source = Text();
                        if (!Token(id) || !ValidPin(source) || sources.ContainsKey(id)) throw new InvalidDataException("Invalid stored atomic provider source.");
                        sources.Add(id, source);
                        var deps = Rows(32, () => new AtomicProviderDependency(Text(), r.ReadInt32()));
                        var items = Rows(512, () => new AtomicItemDefinition(Text(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), Text()));
                        var rules = Rows(128, () => new AtomicPriceRuleDefinition(Text(), r.ReadInt32(), (AtomicPriceInputs)r.ReadInt32()));
                        var offers = Rows(2048, () => new AtomicShelfOfferDefinition(Text(), r.ReadInt32(), Text(), r.ReadInt32(),
                            Text(), (AtomicPriceInputs)r.ReadInt32(), Rows(32, Text)));
                        var decorators = Rows(256, () => new AtomicPriceDecoratorDefinition(Text(), r.ReadInt32(), Text(), r.ReadInt32(), Text()));
                        return new AtomicProviderPack(id, providerRevision, build, deps, items, offers, rules, decorators);
                    });
                    if (s.Position != s.Length) throw new InvalidDataException("Trailing atomic manifest bytes.");
                    var reg = new AtomicCatalogRegistryV1(build, rev, packs.Select(p => new AtomicProviderDependency(p.ProviderId, p.Revision)).ToArray());
                    foreach (var p in packs) reg.ForProvider(p.ProviderId, sources[p.ProviderId]).Submit(p);
                    var cat = reg.Freeze();
                    if (!bytes.SequenceEqual(cat._encoded)) throw new InvalidDataException("Noncanonical atomic manifest ordering.");
                    return cat;
                }
            }
            catch (EndOfStreamException ex) { throw new InvalidDataException("Truncated atomic manifest.", ex); }
        }
    }
}
