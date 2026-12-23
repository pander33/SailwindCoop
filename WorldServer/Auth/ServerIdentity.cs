using System;
using System.IO;
using SailwindCoop.Net;
using SailwindCoop.Net.Secure;

namespace SailwindCoop.WorldServer
{
    // The permanent key players remember, and the temporary key signed with it. Used from the server tick only.
    internal sealed class ServerIdentity
    {
        internal const string FileName = "server_identity.key";
        internal const long EphemeralLifetimeMs = 600000;

        private readonly ClientIdentity _key;
        private string _worldId;
        private long _createdAtMs;
        private byte[] _ephemeralPrivate;
        private byte[] _ephemeralPublic;
        private byte[] _signature;

        private ServerIdentity(ClientIdentity key) => _key = key;

        internal byte[] PublicKey => _key.PublicKey;

        // For servers nobody has to recognise later: tests and private fixtures.
        internal static ServerIdentity CreateTemporary() => new ServerIdentity(IdentityCrypto.GenerateIdentity());

        // A damaged file stops the start. A silent replacement would look like an impostor to every player.
        internal static ServerIdentity LoadOrCreate(string keyPath)
        {
            if (!File.Exists(keyPath) && !File.Exists(keyPath + ".bak"))
            {
                IdentityCrypto.LoadOrCreateKeyFile(keyPath);
#if HEADLESS_SERVER
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
#endif
            }
            try { return new ServerIdentity(IdentityCrypto.ReadExistingKeyFile(keyPath)); }
            catch (Exception failure)
            {
                throw new InvalidDataException("Cannot read the server key \"" + keyPath + "\": " + failure.Message +
                    " Restore this file from a copy. If there is none, delete it: every player will then be asked to trust the new key.", failure);
            }
        }

        // The signature is reused for ten minutes, so a connection costs the server no signing.
        internal SecureOfferMsg CreateOffer(string worldId, byte[] challenge, long nowMs, out byte[] ephemeralPrivate)
        {
            if (_signature == null || _worldId != worldId || nowMs - _createdAtMs >= EphemeralLifetimeMs)
            {
                _ephemeralPrivate = X25519.GeneratePrivateKey();
                _ephemeralPublic = X25519.PublicKey(_ephemeralPrivate);
                _signature = IdentityCrypto.Sign(_key.PrivateKey, SecureHandshake.ServerPayload(worldId, _key.PublicKey, _ephemeralPublic));
                _worldId = worldId;
                _createdAtMs = nowMs;
            }
            ephemeralPrivate = _ephemeralPrivate;
            return new SecureOfferMsg
            {
                ServerPublicKey = _key.PublicKey,
                EphemeralPublicKey = _ephemeralPublic,
                WorldId = worldId ?? "",
                Signature = _signature,
                Challenge = challenge,
            };
        }
    }
}
