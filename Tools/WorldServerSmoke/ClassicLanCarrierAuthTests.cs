using System;
using System.IO;
using System.Collections.Generic;
using SailwindCoop.Sync;
using System.Linq;
using System.Text.Json;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static bool Seal(ClassicLanCarrierAuth auth, ClassicCarrierMessage message, out byte[] frame)
    {
        byte[] captured = null;
        bool sent = auth.TrySend(message, payload => { captured = payload; return true; });
        frame = captured;
        return sent;
    }

    private static void TestClassicLanCartPayments(string root)
    {
        string hostFile = Path.Combine(root, "paired-lan", "host.key");
        string guestFile = Path.Combine(root, "paired-lan", "guest.key");
        string own = ClassicLanCarrierPair.Provision(hostFile);
        string actor = ClassicLanCarrierPair.Provision(guestFile);
        Assert(ClassicLanCarrierPair.Provision(hostFile) == own && own != actor &&
            ClassicLanCarrierPair.Load(hostFile, own, "") == null, "key setup rotates or silently pairs an account");
        try { ClassicLanCarrierPair.Load(hostFile, own, own); throw new Exception("self pair accepted"); }
        catch (InvalidDataException) { }
        try { ClassicLanCarrierPair.Load(hostFile, own, actor.Substring(1)); throw new Exception("short pin accepted"); }
        catch (InvalidDataException) { }

        var world = Guid.NewGuid();
        string alternateSlot = Path.Combine(root, "paired-lan", "guest-slot2.key");
        string alternatePin = ClassicLanCarrierPair.Provision(alternateSlot);
        var originalPair = ClassicLanCarrierPair.Load(guestFile, actor, own);
        Assert(!originalPair.Start(alternateSlot, world, null, out _, out _),
            "cached pairing can sign after switching the active profile slot");
        try { ClassicLanCarrierPair.Load(alternateSlot, actor, own); throw new Exception("old pin accepted on a different profile"); }
        catch (InvalidDataException) { }
        var freshPair = ClassicLanCarrierPair.Load(alternateSlot, alternatePin, own);
        Assert(freshPair.Start(alternateSlot, world, null, out var otherProfile, out _),
            "explicitly paired alternate profile refused");
        using (otherProfile) Assert(otherProfile.ActorKey == alternatePin && otherProfile.ActorKey != actor,
            "alternate profile did not use its own pinned key");
        string profileFile = Path.Combine(root, "paired-lan", "guest-character.json");
        var profile = new Dictionary<string, string>();
        var ledger = new Dictionary<string, string>();
        var wallet = new[] { 70, 0, 0, 0 };
        var escrow = new ClassicCarrierEscrow();
        bool Save()
        {
            profile.Clear();
            escrow.SaveProfile(profile);
            profile.Add("wallet", wallet[0].ToString());
            AtomicSaveFile.Write(profileFile, stream => JsonSerializer.Serialize(stream, profile), preserveBackup: false);
            return true;
        }

        void Connect(out ClassicLanCarrierAuth host, out ClassicLanCarrierAuth guest)
        {
            var h = ClassicLanCarrierPair.Load(hostFile, own, actor);
            var g = ClassicLanCarrierPair.Load(guestFile, actor, own);
            Assert(g.Start(guestFile, world, null, out guest, out var hello), "failed guest start");
            Assert(h.Start(hostFile, world, hello, out host, out var challenge), "failed host start");
            Assert(guest.ProveActor(challenge, out var auth), "failed guest proof");
            Assert(host.FinishHost(auth, out var ack) && guest.FinishActor(ack), "failed mutual proof");
        }

        var party = ClassicCarrierAccount.Pair(own, actor);
        string another = actor.Substring(0, 63) + (actor[63] == '0' ? "1" : "0");
        var stranger = ClassicCarrierAccount.Pair(own, another);
        var wrongHost = ClassicCarrierAccount.Pair(another, actor);
        foreach (bool refund in new[] { false, true })
        {
            Connect(out var host, out var guest);
            var quote = new ClassicCarrierMessage
            {
                Step = ClassicCarrierStep.Quote, World = world, Order = Guid.NewGuid(),
                Item = 8, Prefab = 5, Carrier = 6, Coin = 0, Personal = true,
            };
            var offer = quote.Copy(ClassicCarrierStep.Offer);
            offer.Token = Guid.NewGuid();
            offer.Fee = 20;
            int initialBalance = wallet[0];
            Assert(Seal(guest, quote, out var quoted) && host.TryOpen(quoted, out var request) &&
                request.SameOrder(offer), "guest cannot request a signed quote");
            ClassicCarrierJournal.RecordPersonal(ledger, party, offer, ClassicCarrierStep.Offer);
            Assert(Seal(host, offer, out var bytes), "host cannot send saved offer");
            Assert(guest.TryOpen(bytes, out var received), "guest rejected authenticated offer");
            Assert(!escrow.Reserve(party, received, wallet, () => false) && wallet[0] == initialBalance &&
                escrow.Reserve(party, received, wallet, Save) && !escrow.Reserve(party, received, wallet, Save) &&
                wallet[0] == initialBalance - offer.Fee, "failed reservation, rollback or duplicate debit");
            var pending = escrow.Find(party, world);
            Assert(pending.SamePayment(offer) && Seal(guest, pending, out var confirm) &&
                host.TryOpen(confirm, out var approved) && approved.SamePayment(offer) &&
                !host.TryOpen(confirm, out _), "confirmation lost terms or replay accepted");
            if (!refund) ClassicCarrierJournal.RecordPersonal(ledger, party, offer, ClassicCarrierStep.Committed);
            host.Dispose();
            guest.Dispose();

            // Simulated restart: neither endpoint retains live orders or keys.
            escrow = new ClassicCarrierEscrow();
            profile = AtomicSaveFile.Read(profileFile, stream => JsonSerializer.Deserialize<Dictionary<string, string>>(stream), out _);
            escrow.LoadProfile(profile);
            wallet[0] = int.Parse(profile["wallet"]);
            ledger = new Dictionary<string, string>(ledger);
            Assert(escrow.Find(ClassicCarrierAccount.Pair(own, alternatePin), world) == null &&
                !escrow.Finish(ClassicCarrierAccount.Pair(own, alternatePin), offer.Copy(ClassicCarrierStep.Refunded), wallet, Save),
                "alternate profile can settle the old profile's saved reservation");
            Connect(out host, out guest);
            Assert(escrow.Find(stranger, world) == null && escrow.Find(wrongHost, world) == null &&
                escrow.Find(party, Guid.NewGuid()) == null &&
                ClassicCarrierJournal.Find(ledger, world, stranger, quote.Order) == null &&
                ClassicCarrierJournal.Find(ledger, world, wrongHost, quote.Order) == null &&
                !escrow.Reserve(party, offer, wallet, Save), "actor, host or pending order crossed on reconnect");
            var cancel = escrow.Find(party, world).Copy(ClassicCarrierStep.Cancel);
            Assert(!guest.TrySend(cancel, payload => false), "suppressed recovery request reported as sent");
            Assert(Seal(guest, cancel, out var poll) && host.TryOpen(poll, out var recovery) &&
                offer.SamePayment(recovery), "exact reconciliation request lost");
            if (refund) ClassicCarrierJournal.RecordPersonal(ledger, party, offer, ClassicCarrierStep.Refunded);
            var saved = ClassicCarrierJournal.Find(ledger, world, party, offer.Order);
            Assert(!ClassicCarrierJournal.CanTransitionPersonal(ledger, party, offer, ClassicCarrierStep.Refunded) &&
                !ClassicCarrierJournal.CanTransitionPersonal(ledger, party, offer, ClassicCarrierStep.Committed),
                "terminal can change after commit");
            Assert(!host.TrySend(saved, payload => false), "suppressed terminal reported as sent");
            Assert(Seal(host, saved, out var result), "terminal could not be signed after transport recovered");
            Assert(guest.TryOpen(result, out var answer), "terminal did not arrive on new channel");
            var altered = answer.Copy(answer.Step);
            altered.Fee++;
            Assert(!escrow.Finish(party, altered, wallet, Save) && !escrow.Finish(stranger, answer, wallet, Save) &&
                !escrow.Finish(party, answer, wallet, () => false) && wallet[0] == initialBalance - offer.Fee &&
                escrow.Finish(party, answer, wallet, Save) && !escrow.Finish(party, answer, wallet, Save) &&
                wallet[0] == initialBalance - (refund ? 0 : offer.Fee), "terminal mismatch, repeat refund or lost debit");
            try
            {
                host.TrySend(saved, payload => throw new IOException("Synthetic uncertain send."));
                throw new Exception("Uncertain send was not reported.");
            }
            catch (IOException) { }
            Assert(!host.Authenticated && !Seal(host, saved, out _),
                "uncertain send left the signed channel usable");
            escrow.LoadProfile(profile);
            Assert(escrow.Find(party, world) == null && !escrow.Finish(party, answer, wallet, Save),
                "cleared reservation resurrected");
            host.Dispose();
            guest.Dispose();
        }
        var pendingAtLimit = new ClassicCarrierMessage
        {
            Step = ClassicCarrierStep.Offer, World = world, Order = Guid.NewGuid(), Token = Guid.NewGuid(),
            Item = 8, Prefab = 5, Carrier = 6, Coin = 0, Fee = 1, Personal = true,
        };
        ClassicCarrierJournal.RecordPersonal(ledger, party, pendingAtLimit, ClassicCarrierStep.Offer);
        string prefix = "SailwindCoop.ClassicCarrier.v1." + world.ToString("N") + "." + party.Scope + ".";
        while (ledger.Count < ClassicCarrierJournal.Limit) ledger.Add(prefix + Guid.NewGuid().ToString("N"), "reserved");
        Assert(!ClassicCarrierJournal.Available(ledger, world, true) && ClassicCarrierJournal.Available(ledger, world) &&
            ClassicCarrierJournal.CanTransitionPersonal(ledger, party, pendingAtLimit, ClassicCarrierStep.Refunded),
            "LAN capacity can block recovery or exhaust Steam checkout");
        Assert(ClassicCarrierJournal.StripFromGuestSnapshot(ledger) && ledger.Count == 0,
            "guest snapshot exposes a host identity or personal receipt");
    }

    private static void TestClassicLanCarrierAuth(string tempRoot)
    {
        Guid world = Guid.NewGuid();
        string keyFile = Path.Combine(tempRoot, "classic-lan-auth", "host.key");
        string absent = Path.Combine(tempRoot, "classic-lan-auth", "absent.key");
        var hostKey = IdentityCrypto.LoadOrCreateKeyFile(keyFile); // isolated test credentials only
        var actorKey = IdentityCrypto.GenerateIdentity();
        var otherKey = IdentityCrypto.GenerateIdentity();
        try
        {
            ClassicLanCarrierAuth.ReadPinnedLocalIdentity(absent, hostKey.PublicKey);
            throw new Exception("missing paired key could be silently provisioned");
        }
        catch (AggregateException) { }
        Assert(!File.Exists(absent) && !File.Exists(absent + ".bak"), "key reader wrote to a missing path");
        try
        {
            ClassicLanCarrierAuth.ReadPinnedLocalIdentity(keyFile, otherKey.PublicKey);
            throw new Exception("local host key mismatch was accepted");
        }
        catch (InvalidDataException) { }
        File.Copy(keyFile, keyFile + ".bak");
        File.WriteAllBytes(keyFile, new byte[] { 1, 2, 3 });
        var restoredHost = ClassicLanCarrierAuth.ReadPinnedLocalIdentity(keyFile, hostKey.PublicKey);
        Assert(restoredHost.PublicKey.SequenceEqual(hostKey.PublicKey) && File.ReadAllBytes(keyFile).Length == 3,
            "backup recovered a different key or silently replaced the primary key");
        File.Delete(keyFile + ".bak");
        try
        {
            ClassicLanCarrierAuth.ReadPinnedLocalIdentity(keyFile, hostKey.PublicKey);
            throw new Exception("corrupted key could be silently re-issued");
        }
        catch (AggregateException) { }

        Assert(!ClassicLanCarrierAuth.StartActor(actorKey, world, null, out _, out _) &&
            !ClassicLanCarrierAuth.StartActor(actorKey, Guid.Empty, hostKey.PublicKey, out _, out _) &&
            !ClassicLanCarrierAuth.StartActor(actorKey, world, actorKey.PublicKey, out _, out _),
            "LAN checkout accepted no host pin, no world, or self-pair");
        Assert(ClassicLanCarrierAuth.StartActor(actorKey, world, hostKey.PublicKey, out var actor, out byte[] hello),
            "could not start paired actor");
        using (actor)
        {
            Assert(!ClassicLanCarrierAuth.StartHost(restoredHost, world, null, hello, out _, out _) &&
                !ClassicLanCarrierAuth.StartHost(restoredHost, world, otherKey.PublicKey, hello, out _, out _) &&
                !ClassicLanCarrierAuth.StartHost(otherKey, world, actorKey.PublicKey, hello, out _, out _) &&
                !ClassicLanCarrierAuth.StartHost(restoredHost, Guid.NewGuid(), actorKey.PublicKey, hello, out _, out _) &&
                !ClassicLanCarrierAuth.StartHost(restoredHost, world, actorKey.PublicKey, hello.Take(hello.Length-1).ToArray(), out _, out _),
                "LAN checkout accepted empty/other actor pin, wrong local host pin, mismatched world or incomplete hello");
            var wrongVersion = (byte[])hello.Clone();
            wrongVersion[0] ^= 1;
            Assert(!ClassicLanCarrierAuth.StartHost(restoredHost, world, actorKey.PublicKey, wrongVersion, out _, out _),
                "LAN checkout accepted different Classic protocol");
            Assert(ClassicLanCarrierAuth.StartHost(restoredHost, world, actorKey.PublicKey, hello, out var host, out byte[] challenge),
                "could not start pinned host");
            using (host)
            {
                var order = new ClassicCarrierMessage
                {
                    Step = ClassicCarrierStep.Confirm, World = world, Order = Guid.NewGuid(), Token = Guid.NewGuid(),
                    Item = 219, Prefab = 5, Carrier = 6, Coin = 2, Fee = 35, Personal = true,
                };
                Assert(!Seal(actor, order, out _) && !Seal(host, order.Copy(ClassicCarrierStep.Offer), out _),
                    "order traffic was accepted before mutual authentication");
                var badHostProof = (byte[])challenge.Clone();
                badHostProof[0] ^= 1;
                Assert(!actor.ProveActor(badHostProof, out _), "changed host nonce passed");
                Assert(actor.ProveActor(challenge, out byte[] actorProof), "correct pinned host proof failed");
                Assert(!host.FinishHost(challenge.Skip(32).ToArray(), out _), "reflected host proof impersonated actor");
                Assert(host.FinishHost(actorProof, out byte[] ack) && !actor.FinishActor(actorProof) &&
                    actor.FinishActor(ack) && actor.Authenticated && host.Authenticated, "mutual proof failed");
                Assert(actor.HostKey == host.HostKey && actor.ActorKey == host.ActorKey &&
                    actor.HostKey == IdentityCrypto.ToHex(hostKey.PublicKey) &&
                    actor.ActorKey == IdentityCrypto.ToHex(actorKey.PublicKey),
                    "durable scope was shortened or derived from unverified transport metadata");
                Assert(!Seal(actor, order.Copy(ClassicCarrierStep.Refunded), out _) &&
                    !Seal(host, order, out _), "an actor can sign a host result or vice versa");
                var offer = order.Copy(ClassicCarrierStep.Offer);
                var wrongWorld = order.Copy(ClassicCarrierStep.Confirm);
                wrongWorld.World = Guid.NewGuid();
                var legacy = order.Copy(ClassicCarrierStep.Confirm);
                legacy.Personal = false;
                Assert(!Seal(actor, wrongWorld, out _) && !Seal(actor, legacy, out _), "wrong world or legacy lane was accepted");
                Assert(Seal(actor, order, out byte[] first), "cannot sign confirm");
                var edited = (byte[])first.Clone();
                edited[8 + 61] ^= 1;
                Assert(!host.TryOpen(edited, out _) && !host.TryOpen(first.Take(first.Length - 1).ToArray(), out _) &&
                    !actor.TryOpen(first, out _), "changed terms, truncated packet or wrong direction accepted");
                Assert(Seal(actor, order.Copy(ClassicCarrierStep.Cancel), out byte[] second) &&
                    !host.TryOpen(second, out _) && host.TryOpen(first, out var decoded) &&
                    decoded.SamePayment(order) && !host.TryOpen(first, out _) && host.TryOpen(second, out _),
                    "ordered channel accepts replay/gap or corrupts exact terms");
                Assert(Seal(host, offer, out byte[] offered) && actor.TryOpen(offered, out _),
                    "host could not send a signed receipt to the paired actor");
                var terminal = order.Copy(ClassicCarrierStep.Refunded);
                Assert(Seal(host, terminal, out byte[] obsolete), "could not sign terminal fixture");

                Assert(ClassicLanCarrierAuth.StartActor(actorKey, world, restoredHost.PublicKey, out var freshActor, out byte[] freshHello),
                    "reconnected actor could not start");
                using (freshActor)
                {
                    Assert(ClassicLanCarrierAuth.StartHost(restoredHost, world, actorKey.PublicKey, freshHello,
                        out var freshHost, out byte[] freshChallenge), "reconnected host could not start");
                    using (freshHost)
                    {
                        Assert(!freshActor.ProveActor(challenge, out _) && freshActor.ProveActor(freshChallenge, out var freshProof) &&
                            !freshHost.FinishHost(actorProof, out _) && freshHost.FinishHost(freshProof, out var freshAck) &&
                            freshActor.FinishActor(freshAck), "old handshake replayed across reconnect");
                        Assert(!freshActor.TryOpen(obsolete, out _) && !freshHost.TryOpen(first, out _) &&
                            Seal(freshHost, terminal, out byte[] freshTerminal) &&
                            freshActor.TryOpen(freshTerminal, out var recovered) && recovered.SamePayment(terminal),
                            "old session refund replayed or authenticated host cannot reissue exact durable result");
                    }
                }
                Assert(!Seal(freshActor, order, out _), "closed actor still signs frames");
            }
        }
    }
}
