using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    public sealed class ClientIdentity
    {
        public byte[] PrivateKey = Array.Empty<byte>();
        public byte[] PublicKey = Array.Empty<byte>();
        public Guid PlayerId;
    }

    /// <summary>
    /// Passwordless zero-dependency secp256k1 BIP-340 Schnorr identity provider and server verifier.
    /// Compatible with both net46 and net10.0 on Windows and Linux without native crypto DLLs.
    /// </summary>
    public static class IdentityCrypto
    {
        private static readonly BigInteger P = ParseHex("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEFFFFFC2F");
        private static readonly BigInteger N = ParseHex("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEBAAEDCE6AF48A03BBFD25E8CD0364141");
        private static readonly BigInteger Gx = ParseHex("79BE667EF9DCBBAC55A06295CE870B07029BFCDB2DCE28D959F2815B16F81798");
        private static readonly BigInteger Gy = ParseHex("483ADA7726A3C4655DA4FBFC0E1108A8FD17B448A68554199C47D08FFB10D4B8");
        private static readonly BigInteger SqrtExp = (P + BigInteger.One) >> 2;

        private struct JacobianPoint
        {
            public BigInteger X;
            public BigInteger Y;
            public BigInteger Z;
            public bool IsInfinity => Z.IsZero;

            public static JacobianPoint Infinity => new JacobianPoint
            {
                X = BigInteger.Zero,
                Y = BigInteger.One,
                Z = BigInteger.Zero,
            };
        }

        public static bool TryReadKeyFilePlayerId(string path, out Guid playerId)
        {
            playerId = Guid.Empty;
            if (string.IsNullOrWhiteSpace(path))
                return false;
            if (!File.Exists(path) && !File.Exists(path + ".bak"))
                return false;

            try
            {
                ClientIdentity loaded = AtomicSaveFile.Read(path, ReadKeyFileStream, out _);
                if (loaded != null && loaded.PlayerId != Guid.Empty)
                {
                    playerId = loaded.PlayerId;
                    return true;
                }
            }
            catch
            {
            }
            return false;
        }

        // An owner must not silently get a different identity when the key file
        // is lost or corrupt. The caller also checks its local pin.
        internal static ClientIdentity ReadExistingKeyFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("Identity path must not be empty.", nameof(path));
            return AtomicSaveFile.Read(path, stream =>
            {
                var key = ReadKeyFileStream(stream);
                if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected identity key file data.");
                return key;
            }, out _);
        }

        // The import owns an existing, exclusively pinned-for-read primary
        // handle. Use the same key decoder without fallback or key creation.
        internal static void ReadHeldPrimaryPublicIdentity(FileStream primary, out Guid playerId, out string publicKey)
        {
            if (primary == null || !primary.CanRead || primary.CanWrite || primary.Position != 0 ||
                primary.Length <= 0 || primary.Length > 256)
                throw new InvalidDataException("A verified, read-only primary local identity file is required.");
            var key = ReadKeyFileStream(primary);
            try
            {
                if (primary.Position != primary.Length || key.PlayerId == Guid.Empty || key.PublicKey?.Length != 32)
                    throw new InvalidDataException("The selected primary local identity is incomplete.");
                playerId = key.PlayerId;
                publicKey = ToHex(key.PublicKey);
            }
            finally
            {
                Array.Clear(key.PrivateKey, 0, key.PrivateKey.Length);
            }
        }

#if EMBEDDED_OWNER_UNITY_QA
        // Both explicit QA actions use the same ordinary decoder on one
        // checked file handle. This path does not repair, mint or fall back.
        internal static bool TryReadExistingPrimaryIdentity(string path, Func<FileStream, bool> verify,
            out ClientIdentity identity)
        {
            identity = null;
            if (verify == null || string.IsNullOrWhiteSpace(path)) return false;

            ClientIdentity loaded = null;
            try
            {
                using (var stream = File.OpenRead(path))
                {
                    if (!verify(stream)) return false;
                    loaded = ReadKeyFileStream(stream);
                    if (stream.Position != stream.Length || !verify(stream) ||
                        loaded.PlayerId == Guid.Empty || loaded.PublicKey?.Length != 32) return false;
                }
                identity = loaded; // transfer only after successful validation/disposal.
                loaded = null;
                return true;
            }
            finally { ClearPrivateQaIdentity(loaded); }
        }

        internal static void ClearPrivateQaIdentity(ClientIdentity identity)
        {
            if (identity?.PrivateKey != null) Array.Clear(identity.PrivateKey, 0, identity.PrivateKey.Length);
        }

        internal static bool TryReadExistingPrimaryPublicProfile(string path, Func<FileStream, bool> verify,
            out Guid playerId, out string publicKey)
        {
            playerId = Guid.Empty;
            publicKey = null;
            if (!TryReadExistingPrimaryIdentity(path, verify, out var loaded)) return false;
            try
            {
                publicKey = ToHex(loaded.PublicKey);
                playerId = loaded.PlayerId;
                return true;
            }
            finally { ClearPrivateQaIdentity(loaded); }
        }

        public static ClientIdentity LoadOrCreateKeyFile(string path)
            => LoadOrCreateKeyFileObserved(path, null, out _);

        // A private diagnostic may observe the handle the normal reader opened.
        // Its failure is not a loader failure and must not trigger recovery.
        internal static ClientIdentity LoadOrCreateKeyFileObserved(string path, Func<FileStream, bool> observe,
            out bool observedPrimary)
#else
        public static ClientIdentity LoadOrCreateKeyFile(string path)
#endif
        {
#if EMBEDDED_OWNER_UNITY_QA
            observedPrimary = false;
#endif
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("Identity path must not be empty.", nameof(path));

            if (File.Exists(path) || File.Exists(path + ".bak"))
            {
                try
                {
#if EMBEDDED_OWNER_UNITY_QA
                    if (observe != null)
                    {
                        bool proved = false;
                        var identity = AtomicSaveFile.Read(path, stream =>
                        {
                            var loaded = ReadKeyFileStream(stream);
                            try
                            {
                                proved = stream is FileStream file && stream.Position == stream.Length && observe(file);
                            }
                            catch (Exception) { proved = false; }
                            return loaded;
                        }, out bool usedBackup);
                        observedPrimary = proved && !usedBackup;
                        return identity;
                    }
#endif
                    return AtomicSaveFile.Read(path, ReadKeyFileStream, out _);
                }
                catch
                {
                    // Fall through to mint a new identity when corrupted beyond .bak recovery.
                }
            }

            ClientIdentity created = GenerateIdentity();
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            AtomicSaveFile.Write(path, stream => WriteKeyFileStream(stream, created), preserveBackup: false);
            return created;
        }

        // Explicit New only. Unlike LoadOrCreate, neither primary nor backup
        // may be present, damaged, inaccessible or recovered into this name.
        internal static bool TryCreateMissingOwnerKeyFile(string path, Func<bool> ownsSelectedSlot) =>
            TryCreateMissingOwnerKeyWithOrigin(path, ownsSelectedSlot, out _, out _);

        // Only public origin information leaves the scoped creation. Never
        // report an unrelated existing key as one created by this request.
        internal static bool TryCreateMissingOwnerKeyWithOrigin(string path, Func<bool> ownsSelectedSlot,
            out Guid actor, out string publicKey)
        {
            actor = Guid.Empty; publicKey = null;
            if (string.IsNullOrWhiteSpace(path) || ownsSelectedSlot == null ||
                !ownsSelectedSlot() || !MissingKeyFile(path) || !MissingKeyFile(path + ".bak")) return false;
            ClientIdentity created = GenerateIdentity();
            try
            {
                AtomicSaveFile.WriteNew(path, stream => WriteKeyFileStream(stream, created), beforeMove: () =>
                {
                    if (!ownsSelectedSlot() || !MissingKeyFile(path) || !MissingKeyFile(path + ".bak"))
                        throw new IOException("The empty local owner profile changed before it could be created.");
                });
                actor = created.PlayerId; publicKey = ToHex(created.PublicKey);
                return true;
            }
            finally { Array.Clear(created.PrivateKey, 0, created.PrivateKey.Length); }
        }

        private static bool MissingKeyFile(string path)
        {
            try { File.GetAttributes(path); return false; }
            catch (FileNotFoundException) { return true; }
        }

        private static void WriteKeyFileStream(Stream stream, ClientIdentity identity)
        {
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            writer.Write(0x44495753u);
            writer.Write(1u);
            writer.Write(identity.PrivateKey);
            writer.Write(identity.PublicKey);
            byte[] check = new byte[64];
            try
            {
                Buffer.BlockCopy(identity.PrivateKey, 0, check, 0, 32);
                Buffer.BlockCopy(identity.PublicKey, 0, check, 32, 32);
                writer.Write(Crc32.Compute(check));
            }
            finally { Array.Clear(check, 0, check.Length); }
        }

        private static ClientIdentity ReadKeyFileStream(Stream s)
        {
            using (var br = new BinaryReader(s, Encoding.UTF8, true))
            {
                uint magic = br.ReadUInt32();
                uint version = br.ReadUInt32();
                if (magic != 0x44495753u || version != 1u)
                    throw new InvalidDataException("Invalid coop_identity.key header.");
                byte[] priv = br.ReadBytes(32);
                byte[] pub = br.ReadBytes(32);
                uint crc = br.ReadUInt32();
                if (priv.Length != 32 || pub.Length != 32)
                    throw new InvalidDataException("Truncated coop_identity.key.");
                byte[] check = new byte[64];
                Buffer.BlockCopy(priv, 0, check, 0, 32);
                Buffer.BlockCopy(pub, 0, check, 32, 32);
                if (Crc32.Compute(check) != crc)
                    throw new InvalidDataException("Corrupt coop_identity.key checksum.");
                byte[] expectedPub = DerivePublicKey(priv);
                if (!ConstantTimeEquals(pub, expectedPub))
                    throw new InvalidDataException("Mismatched public key in coop_identity.key.");
                return new ClientIdentity
                {
                    PrivateKey = priv,
                    PublicKey = pub,
                    PlayerId = DerivePlayerId(pub),
                };
            }
        }

        public static ClientIdentity GenerateIdentity()
        {
            byte[] priv = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
            {
                while (true)
                {
                    rng.GetBytes(priv);
                    BigInteger d = FromUnsignedBigEndian(priv, 0, 32);
                    if (d > BigInteger.Zero && d < N) break;
                }
            }
            byte[] pub = DerivePublicKey(priv);
            return new ClientIdentity
            {
                PrivateKey = priv,
                PublicKey = pub,
                PlayerId = DerivePlayerId(pub),
            };
        }

        public static byte[] DerivePublicKey(byte[] privateKey32)
        {
            if (privateKey32 == null || privateKey32.Length != 32)
                throw new ArgumentException("Private key must be 32 bytes.", nameof(privateKey32));
            BigInteger d = FromUnsignedBigEndian(privateKey32, 0, 32);
            if (d <= BigInteger.Zero || d >= N)
                throw new ArgumentException("Private key out of curve order.", nameof(privateKey32));

            JacobianPoint p = ScalarMult(new JacobianPoint { X = Gx, Y = Gy, Z = BigInteger.One }, d);
            ToAffine(p, out BigInteger x, out _);
            byte[] pub = new byte[32];
            ToUnsignedBigEndian(x, pub, 0, 32);
            return pub;
        }

        public static Guid DerivePlayerId(byte[] publicKey32)
        {
            if (publicKey32 == null || publicKey32.Length != 32)
                throw new ArgumentException("Public key must be 32 bytes.", nameof(publicKey32));

            byte[] prefix = Encoding.UTF8.GetBytes("SW-PLAYER-ID-v1:");
            byte[] input = new byte[prefix.Length + 32];
            Buffer.BlockCopy(prefix, 0, input, 0, prefix.Length);
            Buffer.BlockCopy(publicKey32, 0, input, prefix.Length, 32);

            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(input);
                byte[] guidBytes = new byte[16];
                Buffer.BlockCopy(hash, 0, guidBytes, 0, 16);
                guidBytes[7] = (byte)((guidBytes[7] & 0x0F) | 0x40);
                guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);
                return new Guid(guidBytes);
            }
        }

        public static byte[] BuildHelloSignaturePayload(int protocolVersion, string worldId, byte[] pubKey32, byte[] authContextOrChallenge)
        {
            byte[] worldBytes = Encoding.UTF8.GetBytes(worldId ?? "");
            byte[] ctx = authContextOrChallenge ?? Array.Empty<byte>();
            byte[] payload = new byte[4 + 4 + worldBytes.Length + 32 + 4 + ctx.Length];
            int o = 0;
            WriteInt32LE(payload, o, protocolVersion); o += 4;
            WriteInt32LE(payload, o, worldBytes.Length); o += 4;
            if (worldBytes.Length > 0)
            {
                Buffer.BlockCopy(worldBytes, 0, payload, o, worldBytes.Length);
                o += worldBytes.Length;
            }
            if (pubKey32 != null && pubKey32.Length == 32)
                Buffer.BlockCopy(pubKey32, 0, payload, o, 32);
            o += 32;
            WriteInt32LE(payload, o, ctx.Length); o += 4;
            if (ctx.Length > 0)
                Buffer.BlockCopy(ctx, 0, payload, o, ctx.Length);

            using (var sha = SHA256.Create())
                return sha.ComputeHash(payload);
        }

        public static byte[] Sign(byte[] privateKey32, byte[] message32)
        {
            if (privateKey32 == null || privateKey32.Length != 32)
                throw new ArgumentException("Private key must be 32 bytes.", nameof(privateKey32));
            if (message32 == null || message32.Length == 0)
                throw new ArgumentException("Message must not be empty.", nameof(message32));

            BigInteger d0 = FromUnsignedBigEndian(privateKey32, 0, 32);
            if (d0 <= BigInteger.Zero || d0 >= N)
                throw new ArgumentException("Invalid secp256k1 private key.", nameof(privateKey32));

            JacobianPoint g = new JacobianPoint { X = Gx, Y = Gy, Z = BigInteger.One };
            ToAffine(ScalarMult(g, d0), out BigInteger px, out BigInteger py);
            BigInteger d = py.IsEven ? d0 : (N - d0);

            byte[] pkBytes = new byte[32];
            ToUnsignedBigEndian(px, pkBytes, 0, 32);

            byte[] aux = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(aux);

            byte[] tHash = TaggedHash("BIP0340/aux", aux);
            byte[] dBytes = new byte[32];
            ToUnsignedBigEndian(d, dBytes, 0, 32);
            byte[] t = new byte[32];
            for (int i = 0; i < 32; i++) t[i] = (byte)(dBytes[i] ^ tHash[i]);

            byte[] rand = TaggedHash("BIP0340/nonce", t, pkBytes, message32);
            BigInteger k0 = Mod(FromUnsignedBigEndian(rand, 0, 32), N);
            if (k0.IsZero) k0 = BigInteger.One;

            ToAffine(ScalarMult(g, k0), out BigInteger rx, out BigInteger ry);
            BigInteger k = ry.IsEven ? k0 : (N - k0);

            byte[] rBytes = new byte[32];
            ToUnsignedBigEndian(rx, rBytes, 0, 32);

            byte[] eHash = TaggedHash("BIP0340/challenge", rBytes, pkBytes, message32);
            BigInteger e = Mod(FromUnsignedBigEndian(eHash, 0, 32), N);
            BigInteger s = Mod(k + e * d, N);

            byte[] sig = new byte[64];
            Buffer.BlockCopy(rBytes, 0, sig, 0, 32);
            ToUnsignedBigEndian(s, sig, 32, 32);
            return sig;
        }

        public static bool Verify(byte[] publicKey32, byte[] message32, byte[] signature64)
        {
            if (publicKey32 == null || publicKey32.Length != 32 ||
                message32 == null || message32.Length == 0 ||
                signature64 == null || signature64.Length != 64)
                return false;

            BigInteger px = FromUnsignedBigEndian(publicKey32, 0, 32);
            if (!TryLiftX(px, out JacobianPoint pt)) return false;

            BigInteger r = FromUnsignedBigEndian(signature64, 0, 32);
            BigInteger s = FromUnsignedBigEndian(signature64, 32, 32);
            if (r >= P || s >= N) return false;

            byte[] rBytes = new byte[32];
            Buffer.BlockCopy(signature64, 0, rBytes, 0, 32);
            byte[] eHash = TaggedHash("BIP0340/challenge", rBytes, publicKey32, message32);
            BigInteger e = Mod(FromUnsignedBigEndian(eHash, 0, 32), N);

            JacobianPoint g = new JacobianPoint { X = Gx, Y = Gy, Z = BigInteger.One };
            BigInteger negE = e.IsZero ? BigInteger.Zero : N - e;
            JacobianPoint rPrime = Add(ScalarMult(g, s), ScalarMult(pt, negE));
            if (!ToAffine(rPrime, out BigInteger rxPrime, out BigInteger ryPrime))
                return false;

            return ryPrime.IsEven && rxPrime == r;
        }

        public static string ToHex(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return "";
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
                sb.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private static bool TryLiftX(BigInteger x, out JacobianPoint point)
        {
            point = JacobianPoint.Infinity;
            if (x < BigInteger.Zero || x >= P) return false;
            BigInteger ySq = Mod(BigInteger.ModPow(x, 3, P) + 7, P);
            BigInteger y = BigInteger.ModPow(ySq, SqrtExp, P);
            if (Mod(y * y, P) != ySq) return false;
            if (!y.IsEven) y = P - y;
            point = new JacobianPoint { X = x, Y = y, Z = BigInteger.One };
            return true;
        }

        private static JacobianPoint Double(JacobianPoint p)
        {
            if (p.IsInfinity || p.Y.IsZero) return JacobianPoint.Infinity;
            BigInteger y2 = Mod(p.Y * p.Y, P);
            BigInteger s = Mod(4 * p.X * y2, P);
            BigInteger m = Mod(3 * p.X * p.X, P);
            BigInteger x3 = Mod(m * m - 2 * s, P);
            BigInteger y4 = Mod(y2 * y2, P);
            BigInteger y3 = Mod(m * (s - x3) - 8 * y4, P);
            BigInteger z3 = Mod(2 * p.Y * p.Z, P);
            return new JacobianPoint { X = x3, Y = y3, Z = z3 };
        }

        private static JacobianPoint Add(JacobianPoint a, JacobianPoint b)
        {
            if (a.IsInfinity) return b;
            if (b.IsInfinity) return a;

            BigInteger z1Sq = Mod(a.Z * a.Z, P);
            BigInteger z2Sq = Mod(b.Z * b.Z, P);
            BigInteger u1 = Mod(a.X * z2Sq, P);
            BigInteger u2 = Mod(b.X * z1Sq, P);
            BigInteger z1Cu = Mod(a.Z * z1Sq, P);
            BigInteger z2Cu = Mod(b.Z * z2Sq, P);
            BigInteger s1 = Mod(a.Y * z2Cu, P);
            BigInteger s2 = Mod(b.Y * z1Cu, P);

            if (u1 == u2)
            {
                if (s1 != s2) return JacobianPoint.Infinity;
                return Double(a);
            }

            BigInteger h = Mod(u2 - u1, P);
            BigInteger r = Mod(s2 - s1, P);
            BigInteger h2 = Mod(h * h, P);
            BigInteger h3 = Mod(h * h2, P);
            BigInteger v = Mod(u1 * h2, P);

            BigInteger x3 = Mod(r * r - h3 - 2 * v, P);
            BigInteger y3 = Mod(r * (v - x3) - s1 * h3, P);
            BigInteger z3 = Mod(h * a.Z * b.Z, P);
            return new JacobianPoint { X = x3, Y = y3, Z = z3 };
        }

        private static JacobianPoint ScalarMult(JacobianPoint p, BigInteger k)
        {
            if (k.IsZero || p.IsInfinity) return JacobianPoint.Infinity;
            JacobianPoint acc = JacobianPoint.Infinity;
            JacobianPoint cur = p;
            BigInteger rem = k;
            while (rem > BigInteger.Zero)
            {
                if (!rem.IsEven) acc = Add(acc, cur);
                cur = Double(cur);
                rem >>= 1;
            }
            return acc;
        }

        private static bool ToAffine(JacobianPoint p, out BigInteger x, out BigInteger y)
        {
            if (p.IsInfinity)
            {
                x = BigInteger.Zero;
                y = BigInteger.Zero;
                return false;
            }
            BigInteger zInv = BigInteger.ModPow(p.Z, P - 2, P);
            BigInteger zInv2 = Mod(zInv * zInv, P);
            BigInteger zInv3 = Mod(zInv2 * zInv, P);
            x = Mod(p.X * zInv2, P);
            y = Mod(p.Y * zInv3, P);
            return true;
        }

        private static BigInteger Mod(BigInteger v, BigInteger modulus)
        {
            BigInteger r = v % modulus;
            return r.Sign < 0 ? r + modulus : r;
        }

        private static BigInteger ParseHex(string hex)
        {
            return BigInteger.Parse("0" + hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        }

        private static BigInteger FromUnsignedBigEndian(byte[] data, int offset, int len)
        {
            byte[] le = new byte[len + 1];
            for (int i = 0; i < len; i++)
                le[i] = data[offset + len - 1 - i];
            le[len] = 0;
            return new BigInteger(le);
        }

        private static void ToUnsignedBigEndian(BigInteger value, byte[] dst, int offset, int len)
        {
            Array.Clear(dst, offset, len);
            byte[] le = value.ToByteArray();
            int copy = le.Length;
            while (copy > 0 && le[copy - 1] == 0) copy--;
            if (copy > len) copy = len;
            for (int i = 0; i < copy; i++)
                dst[offset + len - 1 - i] = le[i];
        }

        private static byte[] TaggedHash(string tag, params byte[][] chunks)
        {
            using (var sha = SHA256.Create())
            {
                byte[] tagDigest = sha.ComputeHash(Encoding.UTF8.GetBytes(tag));
                int total = tagDigest.Length * 2;
                for (int i = 0; i < chunks.Length; i++) total += chunks[i].Length;
                byte[] buf = new byte[total];
                Buffer.BlockCopy(tagDigest, 0, buf, 0, 32);
                Buffer.BlockCopy(tagDigest, 0, buf, 32, 32);
                int pos = 64;
                for (int i = 0; i < chunks.Length; i++)
                {
                    Buffer.BlockCopy(chunks[i], 0, buf, pos, chunks[i].Length);
                    pos += chunks[i].Length;
                }
                return sha.ComputeHash(buf);
            }
        }

        private static bool ConstantTimeEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private static void WriteInt32LE(byte[] dst, int offset, int value)
        {
            dst[offset] = (byte)value;
            dst[offset + 1] = (byte)(value >> 8);
            dst[offset + 2] = (byte)(value >> 16);
            dst[offset + 3] = (byte)(value >> 24);
        }
    }

    /// <summary>
    /// Trusted server composition only. Resolve evidence already obtained using an
    /// authenticated Steam provider and secure channel; the resolver must validate
    /// the provider, App ID, expiry, and this join's binding hash before returning an
    /// account. No packet-supplied SteamID or passcode reaches this interface.
    /// Must be bounded and non-blocking on the world thread.
    /// </summary>
    internal interface IVerifiedSteamAccountResolver
    {
        bool TryResolveAccount(byte[] evidence, byte[] helloBindingHash, out ulong verifiedSteamId64);
    }

    public sealed class IdentityStore
    {
        private readonly HashSet<string> _whitelist;
        private readonly HashSet<string> _blacklist;
        private readonly HashSet<string> _admins;
        private readonly HashSet<string> _workbenchObservers, _workbenchTesters;
        private readonly HashSet<Guid> _labAllowed;
        internal ulong WorkbenchAclRevision { get; private set; } = 1;
        private readonly string _passcode;
        private readonly string _adminToken;
        private readonly bool _requireVerifiedSteamIdentity;
        private readonly IVerifiedSteamAccountResolver _steamResolver;
        private readonly Dictionary<Guid, string> _steamBindings = new Dictionary<Guid, string>();

        public IdentityStore(ServerConfig config) : this(config, steamResolver: null) { }

        internal IdentityStore(ServerConfig config, IVerifiedSteamAccountResolver steamResolver, IEnumerable<Guid> labAllowed = null)
        {
            _labAllowed = labAllowed == null ? null : new HashSet<Guid>(labAllowed);
            _whitelist = BuildNormalizedSet(config?.WhitelistIds);
            _blacklist = BuildNormalizedSet(config?.BlacklistIds);
            _admins = BuildNormalizedSet(config?.AdminIds);
            _workbenchObservers = BuildNormalizedSet(config?.AdminWorkbenchObserverIds);
            _workbenchTesters = BuildNormalizedSet(config?.AdminWorkbenchTesterIds);
            _passcode = config?.EffectivePasscode ?? "";
            _adminToken = config?.AdminToken ?? "";
            _requireVerifiedSteamIdentity = config?.RequireVerifiedSteamIdentity == true;
            _steamResolver = steamResolver;
        }

        private static HashSet<string> BuildNormalizedSet(List<string> rawList)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (rawList == null) return set;
            for (int i = 0; i < rawList.Count; i++)
            {
                string item = rawList[i];
                if (string.IsNullOrWhiteSpace(item)) continue;
                if (TryNormalizePersistentIdentifier(item, out string normalized))
                    set.Add(normalized);
                else
                    set.Add(item.Trim());
            }
            return set;
        }

        public static bool TryNormalizePersistentIdentifier(string raw, out string normalized)
        {
            normalized = "";
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (Guid.TryParse(s, out Guid g))
            {
                if (g == Guid.Empty) return false;
                normalized = g.ToString("N");
                return true;
            }
            if (s.Length == 64 && IsHexString(s))
            {
                normalized = s.ToLowerInvariant();
                return true;
            }
            return false;
        }

        private static bool IsHexString(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return true;
        }

        internal static bool TryDerivePlayerIdFromHexKey(string hex64, out Guid playerId)
        {
            playerId = Guid.Empty;
            if (string.IsNullOrWhiteSpace(hex64)) return false;
            string s = hex64.Trim();
            if (s.Length != 64 || !IsHexString(s)) return false;
            try
            {
                byte[] pub = new byte[32];
                for (int i = 0; i < 32; i++)
                    pub[i] = Convert.ToByte(s.Substring(i * 2, 2), 16);
                playerId = IdentityCrypto.DerivePlayerId(pub);
                return playerId != Guid.Empty;
            }
            catch
            {
                return false;
            }
        }

        public static bool MatchesIdentifier(string entry, string target)
        {
            if (string.IsNullOrWhiteSpace(entry) || string.IsNullOrWhiteSpace(target))
                return false;
            string a = entry.Trim();
            string b = target.Trim();
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
                return true;
            if (Guid.TryParse(a, out Guid ga) && Guid.TryParse(b, out Guid gb) && ga != Guid.Empty && ga == gb)
                return true;
            if (Guid.TryParse(b, out Guid gt) && gt != Guid.Empty && TryDerivePlayerIdFromHexKey(a, out Guid da) && da == gt)
                return true;
            if (Guid.TryParse(a, out Guid gte) && gte != Guid.Empty && TryDerivePlayerIdFromHexKey(b, out Guid db) && db == gte)
                return true;
            return false;
        }

        public static bool ContainsMatchingIdentifier(List<string> list, string target)
        {
            if (list == null || string.IsNullOrWhiteSpace(target)) return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (MatchesIdentifier(list[i], target))
                    return true;
            }
            return false;
        }

        public static int RemoveMatchingIdentifier(List<string> list, string target)
        {
            if (list == null || string.IsNullOrWhiteSpace(target)) return 0;
            int removed = 0;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (MatchesIdentifier(list[i], target))
                {
                    list.RemoveAt(i);
                    removed++;
                }
            }
            return removed;
        }

        public void GrantAdmin(string playerOrPubKey)
        {
            if (_labAllowed != null) return;
            bool changed = TryNormalizePersistentIdentifier(playerOrPubKey, out string normalized)
                ? _admins.Add(normalized) : !string.IsNullOrWhiteSpace(playerOrPubKey) && _admins.Add(playerOrPubKey.Trim());
            if (changed) WorkbenchAclRevision++;
        }

        public bool RevokeAdmin(string playerOrPubKey)
        {
            if (_labAllowed != null) return false;
            bool changed = RemoveFromSet(_admins, playerOrPubKey);
            if (changed) WorkbenchAclRevision++;
            return changed;
        }

        public void AddWhitelist(string playerOrPubKey)
        {
            if (_labAllowed != null) return;
            if (TryNormalizePersistentIdentifier(playerOrPubKey, out string normalized))
                _whitelist.Add(normalized);
            else if (!string.IsNullOrWhiteSpace(playerOrPubKey))
                _whitelist.Add(playerOrPubKey.Trim());
        }

        public bool RemoveWhitelist(string playerOrPubKey)
        {
            if (_labAllowed != null) return false;
            return RemoveFromSet(_whitelist, playerOrPubKey);
        }

        private static bool RemoveFromSet(HashSet<string> set, string target)
        {
            if (set == null || string.IsNullOrWhiteSpace(target)) return false;
            var toRemove = new List<string>();
            foreach (string existing in set)
            {
                if (MatchesIdentifier(existing, target))
                    toRemove.Add(existing);
            }
            for (int i = 0; i < toRemove.Count; i++)
                set.Remove(toRemove[i]);
            return toRemove.Count > 0;
        }

        internal bool HasAdmins => _admins.Count > 0;

        internal AdminWorkbenchRole WorkbenchRole(Guid playerId, string pubKeyHex)
        {
            if (playerId == Guid.Empty || pubKeyHex?.Length != 64 || IsBanned(playerId, pubKeyHex))
                return AdminWorkbenchRole.None;
            if (MatchesSet(_admins, playerId, pubKeyHex)) return AdminWorkbenchRole.Operator;
            if (MatchesSet(_workbenchTesters, playerId, pubKeyHex)) return AdminWorkbenchRole.Tester;
            if (MatchesSet(_workbenchObservers, playerId, pubKeyHex)) return AdminWorkbenchRole.Observer;
            return AdminWorkbenchRole.None;
        }

        public bool IsAdmin(Guid playerId, string pubKeyHex = "", string suppliedToken = "")
        {
            if (MatchesSet(_admins, playerId, pubKeyHex))
                return true;
            if (!string.IsNullOrEmpty(_adminToken) && !string.IsNullOrEmpty(suppliedToken))
                return FixedTimeEqualsUtf8(_adminToken, suppliedToken);
            return false;
        }

        internal bool AcceptsPasscode(string supplied) =>
            string.IsNullOrEmpty(_passcode) || FixedTimeEqualsUtf8(supplied ?? "", _passcode);

        public bool IsWhitelisted(Guid playerId, string pubKeyHex = "")
        {
            if (_whitelist.Count == 0) return true;
            return MatchesSet(_whitelist, playerId, pubKeyHex);
        }

#if EMBEDDED_OWNER_UNITY_QA
        // Checks the actual live ordinary ACL, never writes it. A public key
        // alone is not a host identity or proof of world ownership.
        internal bool HasExclusiveExistingQaAcl(string publicKey) =>
            publicKey != null && publicKey.Length == 64 &&
            _admins.Count == 0 && _adminToken.Length == 0 &&
            _whitelist.Count == 1 && _whitelist.Contains(publicKey);
#endif

        public bool IsExplicitlyWhitelisted(Guid playerId, string pubKeyHex = "")
        {
            return MatchesSet(_whitelist, playerId, pubKeyHex);
        }

        private static bool MatchesSet(HashSet<string> set, Guid playerId, string pubKeyHex)
        {
            if (set.Count == 0) return false;
            if (playerId != Guid.Empty &&
                (set.Contains(playerId.ToString("N")) || set.Contains(playerId.ToString("D"))))
                return true;
            if (!string.IsNullOrEmpty(pubKeyHex) && set.Contains(pubKeyHex))
                return true;
            if (playerId != Guid.Empty)
            {
                foreach (string entry in set)
                {
                    if (entry.Length == 64 && TryDerivePlayerIdFromHexKey(entry, out Guid derived) && derived == playerId)
                        return true;
                }
            }
            return false;
        }

        private static bool FixedTimeEqualsUtf8(string a, string b)
        {
            byte[] ba = Encoding.UTF8.GetBytes(a);
            byte[] bb = Encoding.UTF8.GetBytes(b);
            if (ba.Length != bb.Length) return false;
            int diff = 0;
            for (int i = 0; i < ba.Length; i++) diff |= ba[i] ^ bb[i];
            return diff == 0;
        }

        public void Ban(string playerOrSteamId)
        {
            bool changed = TryNormalizePersistentIdentifier(playerOrSteamId, out string normalized)
                ? _blacklist.Add(normalized) : !string.IsNullOrWhiteSpace(playerOrSteamId) && _blacklist.Add(playerOrSteamId.Trim());
            if (changed) WorkbenchAclRevision++;
        }

        public bool Unban(string playerOrPubKey)
        {
            bool changed = RemoveFromSet(_blacklist, playerOrPubKey);
            if (changed) WorkbenchAclRevision++;
            return changed;
        }

        public bool IsBanned(Guid playerId, string pubKeyHex = "")
        {
            if (MatchesSet(_blacklist, playerId, pubKeyHex))
                return true;
            if (playerId != Guid.Empty && _steamBindings.TryGetValue(playerId, out string steamId) && _blacklist.Contains(steamId))
                return true;
            return false;
        }

        /// <summary>Consult configured SteamID64 entries only for an account supplied by
        /// a trusted Steam transport callback. Game handshakes do not carry a verified Steam identity.</summary>
        internal bool IsVerifiedSteamAccountBanned(ulong verifiedSteamId64)
            => verifiedSteamId64 != 0UL &&
               _blacklist.Contains(verifiedSteamId64.ToString(CultureInfo.InvariantCulture));

        /// <summary>For trusted in-process integrations that already verified an account.
        /// Not for raw values from a game packet. An established binding is not reassigned.</summary>
        public void BindSteamId(Guid playerId, string steamId64)
        {
            if (playerId != Guid.Empty &&
                ulong.TryParse(steamId64?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out ulong verifiedSteamId64))
                TryBindVerifiedSteamAccount(playerId, verifiedSteamId64);
        }

        private bool TryBindVerifiedSteamAccount(Guid playerId, ulong verifiedSteamId64)
        {
            if (playerId == Guid.Empty || verifiedSteamId64 == 0UL) return false;
            string canonical = verifiedSteamId64.ToString(CultureInfo.InvariantCulture);
            if (_steamBindings.TryGetValue(playerId, out string previous))
                return string.Equals(previous, canonical, StringComparison.Ordinal);
            _steamBindings.Add(playerId, canonical);
            return true;
        }

        private bool TryResolveVerifiedSteamAccount(byte[] evidence, byte[] helloBindingHash, out ulong verifiedSteamId64)
        {
            verifiedSteamId64 = 0UL;
            if (_steamResolver == null || evidence == null || evidence.Length == 0 ||
                evidence.Length > HelloExtMsg.MaxSteamTicketBytes)
                return false;

            try
            {
                return _steamResolver.TryResolveAccount(evidence, helloBindingHash, out verifiedSteamId64) &&
                       verifiedSteamId64 != 0UL;
            }
            catch
            {
                // A provider exception may contain evidence or other credentials.
                verifiedSteamId64 = 0UL;
                return false;
            }
        }

#if EMBEDDED_OWNER_UNITY_QA
        // Ordinary callers still get the exact same refusal. This typed
        // diagnostic is available solely to the private QA membership seam.
        internal bool SupportsPrivateQaLoopbackMembershipObservation => !_requireVerifiedSteamIdentity;

        internal bool TryObservePrivateQaAllowlistMiss(HelloExtMsg hello, string worldId, int expectedProtocolVersion,
            byte[] serverChallenge, out Guid verifiedActor, out string verifiedPublicKey)
        {
            verifiedActor = Guid.Empty;
            verifiedPublicKey = null;
            // Do not invoke optional Steam providers or report an allowlist-only
            // observation if an ordinary Steam check would still be required.
            if (_requireVerifiedSteamIdentity || (hello?.SteamTicketOpt?.Length ?? 0) != 0) return false;
            bool granted = AuthorizeJoinCore(hello, worldId, expectedProtocolVersion, serverChallenge,
                out var actor, out _, out _, out string allowlistMissKey);
            if (granted || allowlistMissKey == null || actor == Guid.Empty) return false;
            verifiedActor = actor;
            verifiedPublicKey = allowlistMissKey; // Public hex captured by the same ordinary verification.
            return true;
        }

        public bool AuthorizeJoin(HelloExtMsg hello, string worldId, int expectedProtocolVersion, byte[] serverChallenge,
            out Guid playerId, out RejectReason rejectReason, out string detail) =>
            AuthorizeJoinCore(hello, worldId, expectedProtocolVersion, serverChallenge, out playerId,
                out rejectReason, out detail, out _);

        private bool AuthorizeJoinCore(HelloExtMsg hello, string worldId, int expectedProtocolVersion, byte[] serverChallenge,
            out Guid playerId, out RejectReason rejectReason, out string detail, out string allowlistMissKey)
#else
        public bool AuthorizeJoin(
            HelloExtMsg hello,
            string worldId,
            int expectedProtocolVersion,
            byte[] serverChallenge,
            out Guid playerId,
            out RejectReason rejectReason,
            out string detail)
#endif
        {
#if EMBEDDED_OWNER_UNITY_QA
            allowlistMissKey = null;
#endif
            playerId = Guid.Empty;
            rejectReason = RejectReason.None;
            detail = "";

            if (hello == null)
            {
                rejectReason = RejectReason.ProtocolMismatch;
                detail = "Missing handshake message.";
                return false;
            }

            if (hello.ProtocolVersion != expectedProtocolVersion)
            {
                rejectReason = RejectReason.ProtocolMismatch;
                detail = "Protocol mismatch.";
                return false;
            }

            if (!string.IsNullOrEmpty(worldId) &&
                (string.IsNullOrEmpty(hello.WorldId) || !string.Equals(hello.WorldId, worldId, StringComparison.Ordinal)))
            {
                rejectReason = RejectReason.WorldMismatch;
                detail = "WorldId mismatch.";
                return false;
            }

            if (serverChallenge == null || serverChallenge.Length != 32)
            {
                rejectReason = RejectReason.SessionLocked;
                detail = "Missing challenge nonce.";
                return false;
            }

            if (!AcceptsPasscode(hello.Passcode))
            {
                rejectReason = RejectReason.SessionLocked;
                detail = "Invalid server passcode.";
                return false;
            }

            if (hello.IdentityPubKey == null || hello.IdentityPubKey.Length != 32)
            {
                rejectReason = RejectReason.ProtocolMismatch;
                detail = "Missing 32-byte identity public key.";
                return false;
            }

            byte[] msgHash = IdentityCrypto.BuildHelloSignaturePayload(
                hello.ProtocolVersion,
                hello.WorldId ?? "",
                hello.IdentityPubKey,
                serverChallenge);

            if (!IdentityCrypto.Verify(hello.IdentityPubKey, msgHash, hello.AuthSignature))
            {
                rejectReason = RejectReason.SessionLocked;
                detail = "Invalid Schnorr identity signature.";
                return false;
            }

            playerId = IdentityCrypto.DerivePlayerId(hello.IdentityPubKey);
            string pubHex = IdentityCrypto.ToHex(hello.IdentityPubKey);
            if (_labAllowed != null && !_labAllowed.Contains(playerId))
            {
                rejectReason = RejectReason.SessionLocked;
                detail = "Player is not on the immutable LAB allowlist.";
                return false;
            }

            if (IsBanned(playerId, pubHex))
            {
                rejectReason = RejectReason.SessionLocked;
                detail = "Player is banned from this server.";
                return false;
            }

            if (_whitelist.Count > 0 && !IsAdmin(playerId, pubHex) && !IsWhitelisted(playerId, pubHex))
            {
#if EMBEDDED_OWNER_UNITY_QA
                allowlistMissKey = pubHex;
#endif
                rejectReason = RejectReason.SessionLocked;
                detail = "Player is not on the server allowlist.";
                return false;
            }

            if (_requireVerifiedSteamIdentity || (hello.SteamTicketOpt?.Length ?? 0) != 0)
            {
                if (!TryResolveVerifiedSteamAccount(hello.SteamTicketOpt, msgHash, out ulong verifiedSteamId64))
                {
                    rejectReason = RejectReason.SessionLocked;
                    detail = "Steam account verification failed.";
                    return false;
                }

                if (IsVerifiedSteamAccountBanned(verifiedSteamId64))
                {
                    rejectReason = RejectReason.SessionLocked;
                    detail = "Player is banned from this server.";
                    return false;
                }

                if (!TryBindVerifiedSteamAccount(playerId, verifiedSteamId64))
                {
                    rejectReason = RejectReason.SessionLocked;
                    detail = "A different Steam account is already linked to this player identity.";
                    return false;
                }
            }

            return true;
        }
    }
}
