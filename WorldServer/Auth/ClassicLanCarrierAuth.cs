using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Net
{
    // Exact pinned public keys, supplied locally and never learned from a network peer.
    internal sealed class ClassicLanCarrierPair
    {
        private readonly string _path;
        private readonly byte[] _own, _peer;
        private ClassicLanCarrierPair(string path, byte[] own, byte[] peer)
        {
            _path = Path.GetFullPath(path);
            _own = own;
            _peer = peer;
        }

        private static byte[] Parse(string pin)
        {
            if (pin == null || pin.Length != 64) throw new InvalidDataException("A LAN cart pin must be a full 64-character public key.");
            var key = new byte[32];
            for (int i = 0; i < key.Length; ++i)
            {
                if (!byte.TryParse(pin.Substring(i * 2, 2), System.Globalization.NumberStyles.AllowHexSpecifier,
                    System.Globalization.CultureInfo.InvariantCulture, out key[i]))
                    throw new InvalidDataException("Incorrect LAN cart public key.");
            }
            return key;
        }

        internal static string Provision(string path)
        {
            // Explicit setup only. Never invoke the recovery-and-replace path
            // in LoadOrCreateKeyFile for an existing key or backup.
            var identity = File.Exists(path) || File.Exists(path + ".bak")
                ? IdentityCrypto.ReadExistingKeyFile(path) : IdentityCrypto.LoadOrCreateKeyFile(path);
            try { return IdentityCrypto.ToHex(identity.PublicKey); }
            finally { Array.Clear(identity.PrivateKey, 0, identity.PrivateKey.Length); }
        }

        internal static ClassicLanCarrierPair Load(string path, string own, string peer)
        {
            if (string.IsNullOrEmpty(own) || string.IsNullOrEmpty(peer)) return null;
            if (string.Equals(own, peer, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Use a different LAN cart identity on each PC.");
            var pair = new ClassicLanCarrierPair(path, Parse(own), Parse(peer));
            var identity = ClassicLanCarrierAuth.ReadPinnedLocalIdentity(path, pair._own);
            Array.Clear(identity.PrivateKey, 0, identity.PrivateKey.Length);
            return pair;
        }

        internal bool Start(string currentKeyFile, Guid world, byte[] hello, out ClassicLanCarrierAuth session, out byte[] response)
        {
            session = null;
            response = null;
            if (string.IsNullOrEmpty(currentKeyFile) || !string.Equals(_path, Path.GetFullPath(currentKeyFile),
                Path.DirectorySeparatorChar == '/' ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                return false;
            var identity = ClassicLanCarrierAuth.ReadPinnedLocalIdentity(_path, _own);
            try
            {
                return hello == null
                    ? ClassicLanCarrierAuth.StartActor(identity, world, _peer, out session, out response)
                    : ClassicLanCarrierAuth.StartHost(identity, world, _peer, hello, out session, out response);
            }
            finally { Array.Clear(identity.PrivateKey, 0, identity.PrivateKey.Length); }
        }
    }

    // Authentication alone never authorizes payment. Protected frames go
    // through the same order, escrow and checkpoint checks as Classic Steam.
    internal sealed class ClassicLanCarrierAuth : IDisposable
    {
        private const int KeyBytes = 32, SignatureBytes = 64, Cap = 71, SequenceBytes = 8;
        internal const int HelloBytes = 4 + 16 + 3 * KeyBytes;
        private static readonly byte[] Domain = Encoding.ASCII.GetBytes("SailwindCoop.ClassicLanCarrierAuth.v1");
        private enum State { AwaitHost, AwaitActor, AwaitReady, Ready, Closed }
        private enum RoleDomain : byte { HostProof = 1, ActorProof, ReadyProof, HostFrame, ActorFrame }

        private readonly bool _host;
        private readonly Guid _world;
        private readonly byte[] _privateKey, _hostKey, _actorKey, _actorNonce;
        private State _state;
        private byte[] _channel;
        private ulong _sent, _received;

        private ClassicLanCarrierAuth(bool host, Guid world, ClientIdentity identity, byte[] hostKey,
            byte[] actorKey, byte[] actorNonce)
        {
            _host = host;
            _world = world;
            _privateKey = (byte[])identity.PrivateKey.Clone();
            _hostKey = (byte[])hostKey.Clone();
            _actorKey = (byte[])actorKey.Clone();
            _actorNonce = (byte[])actorNonce.Clone();
        }

        public void Dispose()
        {
            _state = State.Closed;
            Array.Clear(_privateKey, 0, _privateKey.Length);
            _channel = null;
        }

        internal bool Authenticated => _state == State.Ready;
        internal Guid World => _world;
        // Full pinned public keys, not a 64-bit Steam identifier, a nickname,
        // an endpoint, or a reconnect GUID chosen by the other peer.
        internal string HostKey => IdentityCrypto.ToHex(_hostKey);
        internal string ActorKey => IdentityCrypto.ToHex(_actorKey);

        private static bool Bytes(byte[] data, int length) => data != null && data.Length == length;

        private static bool Equal(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private static byte[] Cut(byte[] data, int start, int count)
        {
            var result = new byte[count];
            Buffer.BlockCopy(data, start, result, 0, count);
            return result;
        }

        private static byte[] Nonce()
        {
            var bytes = new byte[KeyBytes];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return bytes;
        }

        private static bool HasValidIdentity(ClientIdentity local)
        {
            if (local == null || !Bytes(local.PrivateKey, KeyBytes) || !Bytes(local.PublicKey, KeyBytes)) return false;
            try { return Equal(IdentityCrypto.DerivePublicKey(local.PrivateKey), local.PublicKey); }
            catch (ArgumentException) { return false; }
        }

        internal static ClientIdentity ReadPinnedLocalIdentity(string existingFile, byte[] ownPublicKeyPin)
        {
            if (!Bytes(ownPublicKeyPin, KeyBytes)) throw new InvalidDataException("A verified local key pin is required.");
            var key = IdentityCrypto.ReadExistingKeyFile(existingFile);
            if (!Equal(ownPublicKeyPin, key.PublicKey))
            {
                Array.Clear(key.PrivateKey, 0, key.PrivateKey.Length);
                throw new InvalidDataException("The saved LAN identity does not match the paired key.");
            }
            return key;
        }

        // Callers supply pins exchanged and checked out of band. There is no
        // 'accept first presented key' path here on either endpoint.
        internal static bool StartActor(ClientIdentity local, Guid world, byte[] pinnedHost,
            out ClassicLanCarrierAuth session, out byte[] hello)
        {
            session = null; hello = null;
            if (world == Guid.Empty || !Bytes(pinnedHost, KeyBytes) || !HasValidIdentity(local) ||
                Equal(pinnedHost, local.PublicKey)) return false;
            session = new ClassicLanCarrierAuth(false, world, local, pinnedHost, local.PublicKey, Nonce())
            {
                _state = State.AwaitHost,
            };
            using (var stream = new MemoryStream(HelloBytes))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Protocol.ClassicP2PVersion);
                writer.Write(world.ToByteArray());
                writer.Write(session._hostKey);
                writer.Write(session._actorKey);
                writer.Write(session._actorNonce);
                hello = stream.ToArray();
            }
            return true;
        }

        internal static bool StartHost(ClientIdentity local, Guid world, byte[] pinnedActor, byte[] hello,
            out ClassicLanCarrierAuth session, out byte[] proof)
        {
            session = null; proof = null;
            if (world == Guid.Empty || !Bytes(pinnedActor, KeyBytes) || !Bytes(hello, HelloBytes) ||
                !HasValidIdentity(local) || Equal(pinnedActor, local.PublicKey)) return false;
            byte[] actorNonce;
            using (var stream = new MemoryStream(hello, false))
            using (var reader = new BinaryReader(stream))
            {
                if (reader.ReadInt32() != Protocol.ClassicP2PVersion || new Guid(reader.ReadBytes(16)) != world ||
                    !Equal(reader.ReadBytes(KeyBytes), local.PublicKey) || !Equal(reader.ReadBytes(KeyBytes), pinnedActor))
                    return false;
                actorNonce = reader.ReadBytes(KeyBytes);
            }
            session = new ClassicLanCarrierAuth(true, world, local, local.PublicKey, pinnedActor, actorNonce)
            {
                _state = State.AwaitActor,
            };
            byte[] hostNonce = Nonce();
            session._channel = session.Transcript(hostNonce);
            byte[] signature = session.Sign(RoleDomain.HostProof);
            proof = new byte[KeyBytes + SignatureBytes];
            Buffer.BlockCopy(hostNonce, 0, proof, 0, KeyBytes);
            Buffer.BlockCopy(signature, 0, proof, KeyBytes, SignatureBytes);
            return true;
        }

        internal bool ProveActor(byte[] hostProof, out byte[] actorProof)
        {
            actorProof = null;
            if (_host || _state != State.AwaitHost || !Bytes(hostProof, KeyBytes + SignatureBytes)) return false;
            _channel = Transcript(Cut(hostProof, 0, KeyBytes));
            if (!Verify(RoleDomain.HostProof, _hostKey, Cut(hostProof, KeyBytes, SignatureBytes)))
            {
                _channel = null;
                return false;
            }
            actorProof = Sign(RoleDomain.ActorProof);
            _state = State.AwaitReady;
            return true;
        }

        internal bool FinishHost(byte[] actorProof, out byte[] readyProof)
        {
            readyProof = null;
            if (!_host || _state != State.AwaitActor || !Verify(RoleDomain.ActorProof, _actorKey, actorProof)) return false;
            readyProof = Sign(RoleDomain.ReadyProof);
            _state = State.Ready;
            return true;
        }

        internal bool FinishActor(byte[] readyProof)
        {
            if (_host || _state != State.AwaitReady || !Verify(RoleDomain.ReadyProof, _hostKey, readyProof)) return false;
            _state = State.Ready;
            return true;
        }

        private byte[] Transcript(byte[] hostNonce)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Domain);
                writer.Write(Protocol.ClassicP2PVersion);
                writer.Write(_world.ToByteArray());
                writer.Write(_hostKey);
                writer.Write(_actorKey);
                writer.Write(_actorNonce);
                writer.Write(hostNonce);
                return Hash(stream.ToArray());
            }
        }

        private static byte[] Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return sha.ComputeHash(bytes);
        }

        private byte[] StepHash(RoleDomain purpose, byte[] body = null)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Domain);
                writer.Write((byte)purpose);
                writer.Write(_channel);
                if (body != null) writer.Write(body);
                return Hash(stream.ToArray());
            }
        }

        private byte[] Sign(RoleDomain purpose) => IdentityCrypto.Sign(_privateKey, StepHash(purpose));

        private bool Verify(RoleDomain purpose, byte[] key, byte[] proof) =>
            _channel != null && Bytes(proof, SignatureBytes) && IdentityCrypto.Verify(key, StepHash(purpose), proof);

        private static bool Direction(ClassicCarrierStep step, bool fromHost) => fromHost
            ? step == ClassicCarrierStep.Offer || step == ClassicCarrierStep.Saving ||
              step == ClassicCarrierStep.Declined || step == ClassicCarrierStep.Committed || step == ClassicCarrierStep.Refunded
            : step == ClassicCarrierStep.Quote || step == ClassicCarrierStep.Confirm ||
              step == ClassicCarrierStep.Status || step == ClassicCarrierStep.Cancel;

        // false from enqueue is reserved for a definite no-send. If any bytes
        // might have been queued, never reuse that sequence on this channel.
        internal bool TrySend(ClassicCarrierMessage order, Func<byte[], bool> enqueue)
        {
            if (enqueue == null || !TrySeal(order, out var frame)) return false;
            try
            {
                if (!enqueue(frame)) return false;
                _sent++;
                return true;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private bool TrySeal(ClassicCarrierMessage order, out byte[] frame)
        {
            frame = null;
            if (!Authenticated || _sent == ulong.MaxValue || order == null || !order.Valid || !order.Personal ||
                order.World != _world || !Direction(order.Step, _host)) return false;
            byte[] payload = order.Encode().Payload;
            if (!Bytes(payload, Cap)) return false;
            byte[] body;
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(_sent + 1);
                writer.Write(payload);
                body = stream.ToArray();
            }
            byte[] seal = IdentityCrypto.Sign(_privateKey, StepHash(_host ? RoleDomain.HostFrame : RoleDomain.ActorFrame, body));
            frame = new byte[body.Length + SignatureBytes];
            Buffer.BlockCopy(body, 0, frame, 0, body.Length);
            Buffer.BlockCopy(seal, 0, frame, body.Length, SignatureBytes);
            return true;
        }

        internal bool TryOpen(byte[] frame, out ClassicCarrierMessage order)
        {
            order = null;
            if (!Authenticated || !Bytes(frame, SequenceBytes + Cap + SignatureBytes) || _received == ulong.MaxValue)
                return false;
            using (var reader = new BinaryReader(new MemoryStream(frame, false)))
                if (reader.ReadUInt64() != _received + 1) return false;
            var parsed = ClassicCarrierMessage.Decode(new WorldAdminEnvelopeMsg
            {
                SubType = (ushort)WorldAdminSubType.ClassicCarrierTransactions,
                Payload = Cut(frame, SequenceBytes, Cap)
            });
            if (parsed?.Personal != true || parsed.World != _world || !Direction(parsed.Step, !_host)) return false;
            if (!IdentityCrypto.Verify(_host ? _actorKey : _hostKey,
                StepHash(_host ? RoleDomain.ActorFrame : RoleDomain.HostFrame, Cut(frame, 0, SequenceBytes + Cap)),
                Cut(frame, SequenceBytes + Cap, SignatureBytes))) return false;
            _received++;
            order = parsed;
            return true;
        }
    }
}
