using System;
using System.Linq;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void RunEmbeddedWorldOriginTests()
    {
        const string world = "716eeadc61ff46738508f060bf3cfa3d";
        const string otherWorld = "b9de695b65134944a4d49b4748ac46b0";
        const ulong epoch = 0x0123456789abcdef;
        string key = new string('a', 64);
        string otherKey = new string('b', 64);
        Assert(IdentityStore.TryDerivePlayerIdFromHexKey(key, out Guid player), "fixture identity is invalid");
        Assert(IdentityStore.TryDerivePlayerIdFromHexKey(otherKey, out Guid otherPlayer), "second fixture identity is invalid");
        Assert(EmbeddedWorldOrigin.TryCreate(world, epoch, player, key, out EmbeddedWorldOrigin origin),
            "exact canonical fresh world and paired public identity must create a record");
        Test("Embedded origin binary round-trip is deterministic and detached", () =>
        {
            // Independent v1 persistence vector: magic, version, kind, mixed-endian
            // GUID bytes, little-endian epoch, mixed-endian owner GUID, and exact
            // lowercase ASCII public identity. Do not generate from the codec.
            const string goldenHex =
                "4f5249470101" +
                "dcea6e71ff6173468508f060bf3cfa3d" +
                "efcdab8967452301" +
                "f8cd9a21bb66914e84ad383dcee7e0e1" +
                "6161616161616161616161616161616161616161616161616161616161616161" +
                "6161616161616161616161616161616161616161616161616161616161616161";
            var goldenOwner = new Guid("219acdf8-66bb-4e91-84ad-383dcee7e0e1");
            byte[] golden = Convert.FromHexString(goldenHex);
            byte[] written = origin.Encode();
            Assert(golden.Length == 110 && written.SequenceEqual(golden) &&
                EmbeddedWorldOrigin.TryDecode(golden, out var decoded) &&
                decoded.Matches(world, epoch, goldenOwner, key), "v1 persistence vector differs");
            Assert(EmbeddedWorldOrigin.TryDecode(written, out var detached), "origin could not be decoded");
            byte[] retained = detached.Encode();
            written[0] = 0;
            Assert(detached.Matches(world, epoch, player, key) && retained.SequenceEqual(detached.Encode()) &&
                !ReferenceEquals(retained, detached.Encode()), "detached record aliases input or output storage");
        });
        Test("Embedded origin rejects invalid or nonmatching owner claim", () =>
        {
            foreach (string invalidWorld in new[] { null, "", Guid.Empty.ToString("N"), world.ToUpperInvariant(),
                Guid.Parse(world).ToString("D"), " " + world, world + " " })
                Assert(!EmbeddedWorldOrigin.TryCreate(invalidWorld, epoch, player, key, out var invalid) && invalid == null,
                    "invalid canonical world accepted");
            Assert(!EmbeddedWorldOrigin.TryCreate(world, 0, player, key, out _) &&
                !EmbeddedWorldOrigin.TryCreate(world, epoch, Guid.Empty, key, out _) &&
                !EmbeddedWorldOrigin.TryCreate(world, epoch, player, otherKey, out _) &&
                !EmbeddedWorldOrigin.TryCreate(world, epoch, player, key.ToUpperInvariant(), out _) &&
                !EmbeddedWorldOrigin.TryCreate(world, epoch, player, key + " ", out _) &&
                !EmbeddedWorldOrigin.TryCreate(world, epoch, player, key.Substring(1), out _) &&
                !EmbeddedWorldOrigin.TryCreate(world, epoch, player, null, out _),
                "noncanonical, empty or mismatched identity accepted");
            Assert(!origin.Matches(otherWorld, epoch, player, key) &&
                !origin.Matches(world, epoch + 1, player, key) &&
                !origin.Matches(world, epoch, otherPlayer, key) &&
                !origin.Matches(world, epoch, player, otherKey) &&
                !origin.Matches(world, epoch, otherPlayer, otherKey),
                "a valid record must not accept a wrong world, epoch, player or key");
        });
        Test("Embedded origin refuses missing, truncated, future, foreign-kind and malformed payloads", () =>
        {
            void Refuse(byte[] raw) => Assert(!EmbeddedWorldOrigin.TryDecode(raw, out var denied) && denied == null,
                "malformed payload did not fail closed");
            Refuse(null);
            byte[] good = origin.Encode();
            for (int length = 0; length < good.Length; length++) Refuse(good.Take(length).ToArray());
            Refuse(good.Concat(new byte[] { 0 }).ToArray());
            foreach (int at in new[] { 0, 4, 5, 30, good.Length - 1 })
            {
                byte[] bad = (byte[])good.Clone();
                bad[at] = 0xff;
                Refuse(bad);
            }
            byte[] zeroWorld = (byte[])good.Clone();
            Array.Clear(zeroWorld, 6, 16);
            Refuse(zeroWorld);
            byte[] zeroEpoch = (byte[])good.Clone();
            Array.Clear(zeroEpoch, 22, 8);
            Refuse(zeroEpoch);
        });
    }
}
