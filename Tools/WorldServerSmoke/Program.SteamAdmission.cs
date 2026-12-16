using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestVerifiedSteamAdmission()
    {
        const string world = "steam-admission-fixture";
        const ulong deniedAccount = 76561197960265729UL;
        const ulong allowedAccount = 76561197960265730UL;
        string deniedText = deniedAccount.ToString(CultureInfo.InvariantCulture);
        var cfg = new ServerConfig
        {
            WorldId = world,
            Passcode = deniedText,
            BlacklistIds = new List<string> { " " + deniedText + " " },
        };
        var store = new IdentityStore(cfg);
        Assert(store.IsVerifiedSteamAccountBanned(deniedAccount), "configured Steam account was not rejected");
        Assert(!store.IsVerifiedSteamAccountBanned(allowedAccount), "another Steam account was rejected");
        Assert(!store.IsVerifiedSteamAccountBanned(0UL), "missing transport identity was rejected");

        // A valid UDP join proves only its key and passcode. The passcode is
        // intentionally numeric to ensure it is not read as a Steam account.
        byte[] challenge = new byte[32];
        challenge[0] = 4;
        ClientIdentity identity = IdentityCrypto.GenerateIdentity();
        var hello = new HelloExtMsg
        {
            ProtocolVersion = Protocol.Version,
            RequestedMode = 1,
            WorldId = world,
            PlayerName = "Local Sailor",
            IdentityPubKey = identity.PublicKey,
            Passcode = deniedText,
            AuthSignature = IdentityCrypto.Sign(identity.PrivateKey,
                IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, world, identity.PublicKey, challenge)),
        };
        Assert(store.AuthorizeJoin(hello, world, Protocol.Version, challenge, out Guid admitted, out _, out _) &&
               admitted == identity.PlayerId, "valid key and passcode were treated as a blocked Steam identity");
        store.Ban(identity.PlayerId.ToString("N"));
        Assert(!store.AuthorizeJoin(hello, world, Protocol.Version, challenge, out _, out RejectReason reason, out _) &&
               reason == RejectReason.SessionLocked, "verified key ban was bypassed");

        Assert(store.Unban(deniedText) && !store.IsVerifiedSteamAccountBanned(deniedAccount),
            "Steam account pardon did not take effect");
        store.Ban(deniedText);
        Assert(store.IsVerifiedSteamAccountBanned(deniedAccount), "updated account rule was ignored");

        var strictConfig = new ServerConfig
        {
            WorldId = world,
            Passcode = deniedText,
            RequireVerifiedSteamIdentity = true,
            BlacklistIds = new List<string> { deniedText },
        };
        bool missingProviderRejected = false;
        try
        {
            string fixturePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sailwind-steam-auth-" + Guid.NewGuid().ToString("N"));
            using var unused = new WorldServerHost(fixturePath, new NullTransport(), strictConfig);
        }
        catch (InvalidOperationException failure) when (failure.Message.Contains("no trusted verification provider"))
        {
            missingProviderRejected = true;
        }
        Assert(missingProviderRejected, "strict standalone server must not start without a trusted provider");
        var missingProvider = new IdentityStore(strictConfig);
        Assert(!missingProvider.AuthorizeJoin(hello, world, Protocol.Version, challenge, out _, out _, out _),
            "strict identity admission fell back to passcode-only");

        var resolver = new SyntheticVerifiedSteamResolver();
        var strict = new IdentityStore(strictConfig, resolver);
        Assert(!strict.AuthorizeJoin(hello, world, Protocol.Version, challenge, out _, out _, out _),
            "strict identity admission fell back to a valid local key");

        byte[] SteamChallenge(int n)
        {
            var nonce = new byte[32];
            nonce[0] = (byte)n;
            return nonce;
        }

        HelloExtMsg AttestedHello(ClientIdentity accountKey, ulong account, byte[] nonce)
        {
            byte[] binding = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, world, accountKey.PublicKey, nonce);
            return new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 1,
                WorldId = world,
                PlayerName = "Steam Sailor",
                IdentityPubKey = accountKey.PublicKey,
                AuthSignature = IdentityCrypto.Sign(accountKey.PrivateKey, binding),
                Passcode = deniedText,
                SteamTicketOpt = resolver.IssueAtTrustedBoundary(account, binding),
            };
        }

        var firstKey = IdentityCrypto.GenerateIdentity();
        byte[] firstNonce = SteamChallenge(5);
        var firstJoin = AttestedHello(firstKey, allowedAccount, firstNonce);
        Assert(!missingProvider.AuthorizeJoin(firstJoin, world, Protocol.Version, firstNonce, out _, out _, out _),
            "having evidence bytes alone must not replace the verification provider");
        var otherTrustBoundary = new IdentityStore(strictConfig, new SyntheticVerifiedSteamResolver());
        Assert(!otherTrustBoundary.AuthorizeJoin(firstJoin, world, Protocol.Version, firstNonce, out _, out _, out _),
            "evidence not recognized by the configured provider must not authenticate");
        Assert(strict.AuthorizeJoin(firstJoin, world, Protocol.Version, firstNonce, out Guid steamId, out _, out _) &&
               steamId == firstKey.PlayerId && !strict.IsAdmin(steamId), "verified join failed or changed key privileges");
        strict.Ban(allowedAccount.ToString(CultureInfo.InvariantCulture));
        Assert(strict.IsBanned(steamId), "accepted player key was not linked to the verified account");
        Assert(strict.Unban(allowedAccount.ToString(CultureInfo.InvariantCulture)), "verified account ban was not removed");

        byte[] otherNonce = SteamChallenge(6);
        var alternateAccount = AttestedHello(firstKey, allowedAccount + 1UL, otherNonce);
        Assert(!strict.AuthorizeJoin(alternateAccount, world, Protocol.Version, otherNonce, out _, out _, out _),
            "a different verified account reassigned an established player key");

        var bannedNewKey = IdentityCrypto.GenerateIdentity();
        byte[] newKeyNonce = SteamChallenge(7);
        var bannedJoin = AttestedHello(bannedNewKey, deniedAccount, newKeyNonce);
        var restoredConfig = ServerConfig.FromJson(strictConfig.ToJson());
        Assert(restoredConfig.RequireVerifiedSteamIdentity, "strict identity requirement was lost after config round-trip");
        var restarted = new IdentityStore(restoredConfig, resolver);
        Assert(!restarted.AuthorizeJoin(bannedJoin, world, Protocol.Version, newKeyNonce, out _, out RejectReason banned, out _) &&
               banned == RejectReason.SessionLocked, "persisted Steam blacklist did not apply to a new key after restart");
    }

    private sealed class SyntheticVerifiedSteamResolver : IVerifiedSteamAccountResolver
    {
        private readonly Dictionary<Guid, (ulong Account, byte[] Binding)> _attestations =
            new Dictionary<Guid, (ulong, byte[])>();

        internal byte[] IssueAtTrustedBoundary(ulong account, byte[] binding)
        {
            Guid token = Guid.NewGuid();
            _attestations.Add(token, (account, (byte[])binding.Clone()));
            return token.ToByteArray();
        }

        public bool TryResolveAccount(byte[] evidence, byte[] helloBindingHash, out ulong verifiedSteamId64)
        {
            verifiedSteamId64 = 0UL;
            if (evidence.Length != 16 || !_attestations.TryGetValue(new Guid(evidence), out var attestation) ||
                !attestation.Binding.SequenceEqual(helloBindingHash))
                return false;
            verifiedSteamId64 = attestation.Account;
            return true;
        }
    }
}
