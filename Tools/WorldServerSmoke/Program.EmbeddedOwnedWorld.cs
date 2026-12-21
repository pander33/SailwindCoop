using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void RunEmbeddedOwnedWorldTests(string root)
    {
        Test("M3 ordinary loopback accepts only the selected owner across New and cold Continue",
            () => M3OwnerLoopbackRestart(root));
        Test("M3 prepared owner access and catalog cannot mutate a denied or obsolete world",
            () => M3PreparedOwnerAccessRules(root));
        Test("M4 owned Embedded New and a fresh disk-selected Continue use one writer and no permanent grant",
            () => M4OwnedRestart(root));
        Test("M4 an interrupted New does not advertise an owner-bound Continue",
            () => M4InterruptedOwnedNew(root));
        Test("M4 foreign owner, wrong root or switched local profile cannot reuse an owned world",
            () => M4OwnedOwnerBinding(root));
        Test("M4 owned Continue refuses its exact backup, changed cut at the same generation and a successor",
            () => M4OwnedCurrentOnly(root));
        Test("M4 owned Continue pins exact regular primary configuration and never consumes access from .bak",
            () => M4OwnedPrimaryConfig(root));
        Test("M4 owned Continue only opens private regular journals and still repairs an ordinary torn tail",
            () => M4OwnedWalPaths(root));
        Test("M4 owned Continue rejects numeric WAL aliases but leaves unrelated files alone",
            () => M4OwnedWalNames(root));
    }

    private static void M3OwnerLoopbackRestart(string root)
    {
        string worlds = Path.Combine(root, "owner-loopback");
        string key = M4LocalOwner(root, out Guid player);
        var identity = IdentityCrypto.ReadExistingKeyFile(key);
        string publicKey = IdentityCrypto.ToHex(identity.PublicKey);
        var choice = EmbeddedOwnedWorld.SelectNew(worlds, key);
        Guid id = Guid.Parse(choice.WorldId);
        using var candidates = new EmbeddedStartCandidates();
        EmbeddedStartCandidates.Ticket previous = null;
        try
        {
            foreach (bool newWorld in new[] { true, false })
            {
                string passcode = newWorld ? "" : "inert-owner-passcode";
                if (!newWorld)
                {
                    string persistedConfig = Path.Combine(choice.WorldDirectory, "server.config.json");
                    var config = ServerConfig.FromJson(File.ReadAllText(persistedConfig));
                    config.Passcode = passcode;
                    File.WriteAllText(persistedConfig, config.ToJson());
                    choice = EmbeddedOwnedWorld.SelectCurrent(worlds, id, key);
                }
                Assert(candidates.TryPrepare(choice.WorldDirectory, PlayableWorldSelection.ForOwnedWorld(choice), out var ticket) &&
                    candidates.CanUseSelectedOwnerAccess(ticket, key, player, publicKey) &&
                    !candidates.CanUseSelectedOwnerAccess(ticket, key + ".other", player, publicKey) &&
                    candidates.TryOpen(ticket) && candidates.HasLiveSelectedOwnerAccess(ticket, player, publicKey),
                    "open only the selected prepared profile under its unchanged ordinary access rules");
                Assert(!candidates.TryPrepareOwnerCatalog(ticket, catalog => SetupM3InertOwnerCatalog(catalog, Path.Combine(root, "no-such-plugin-root"))) &&
                    candidates.TryPrepareOwnerCatalog(ticket, catalog => SetupM3InertOwnerCatalog(catalog, root)),
                    "a provider failure is not an empty-but-valid stock owner catalog");
                M4OwnedRefuses(() => candidates.TryBindOwnerLoopback(ticket, Guid.NewGuid(), publicKey, out _),
                    "matching Embedded origin");
                Assert(candidates.TryBindOwnerLoopback(ticket, player, publicKey, out int port) && port > 0 &&
                    !candidates.TryBindOwnerLoopback(ticket, player, publicKey, out _), "one listener per candidate");
                Assert(!candidates.TryPollOwner(previous, () => throw new Exception("old attempt ran")) &&
                    !candidates.TryCancel(previous), "an earlier ticket cannot pump or retire the new world");
                Assert(candidates.TryPollOwner(ticket, () => !candidates.TryPollOwner(ticket, () => true)),
                    "the network pump cannot nest");

                void Join(ClientIdentity who, bool compareMods, bool accept, string password)
                {
                    using var client = new TestUdpClient(who)
                    {
                        SupportsInteractiveSpawn = true, PendingGameBuild = "1.0.5",
                        PendingNativeDomains = NativeDomainContract.All, PendingDeckCharts = true,
                        PendingCompleteNativeConsumption = true,
                        PendingPasscode = password,
                        AuthRequestedMode = (byte)(1 | (compareMods ? HelloExtMsg.ModeFlagModCheck : 0)),
                        PendingCoreFeatures = ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
                            HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.ExactMoneyOffers |
                            HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.ScopedItemStreamsV1
                    };
                    Assert(client.Net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), "client loopback");
                    client.Peer = client.Net.Connect(new IPEndPoint(IPAddress.Loopback, port),
                        LiteNetLibWorldTransport.ConnectionKey);
                    void Wait(Func<bool> done)
                    {
                        var timer = System.Diagnostics.Stopwatch.StartNew();
                        while (!done() && !client.WasDisconnected && timer.ElapsedMilliseconds < 5000)
                        {
                            Assert(candidates.TryPollOwner(ticket, () => true), "owner world still live");
                            client.Net.PollEvents();
                            System.Threading.Thread.Sleep(3);
                        }
                        Assert(done() || client.WasDisconnected, "owner UDP handshake timed out");
                    }
                    Wait(() => client.Peer.ConnectionState == ConnectionState.Connected);
                    Assert(!client.WasDisconnected, "ordinary transport should accept before identity check");
                    client.SendHello(choice.WorldId, "Owner probe", "");
                    Wait(() => client.AssignedNetId != 0);
                    Assert(accept ? client.AssignedNetId != 0 && !client.WasDisconnected :
                        client.WasDisconnected && client.LastRejectReason == RejectReason.SessionLocked &&
                        client.AssignedNetId == 0, "unexpected owner authentication result: " + client.LastRejectReason);
                }

                Join(IdentityCrypto.GenerateIdentity(), true, false, passcode);
                Join(identity, false, false, passcode);
                if (!newWorld) Join(identity, true, false, "");
                Join(identity, true, true, passcode);
                Assert(!candidates.TryPollOwner(ticket, () => candidates.TryCancel(ticket)) && !candidates.HasCandidate,
                    "retiring the candidate during a poll must release its socket and writer");
                previous = ticket;
            }
            Assert(EmbeddedOwnedWorld.SelectCurrent(worlds, id, key).Generation > choice.Generation,
                "reopened world retains the same owner after shutdown");
        }
        finally { Array.Clear(identity.PrivateKey, 0, identity.PrivateKey.Length); }
    }

    private static void M4OwnedRestart(string root)
    {
        string worlds = Path.Combine(root, "restart-worlds");
        string key = M4LocalOwner(root, out Guid owner);
        Guid id;
        ulong epoch;
        long lastGeneration;
        using (var first = M4SeedOwnedWorld(worlds, key, out id))
        {
            epoch = first.Database.WorldEpoch;
            Assert(first.Database.WorldId == id.ToString("N") && first.Config.AdminIds.Count == 0 &&
                first.Config.WhitelistIds.Count == 0 && first.ActiveBubbleCount == 0,
                "Origin is stable; it grants neither permanent operators nor network admission.");
            try
            {
                EmbeddedOwnedWorld.SelectCurrent(worlds, id, key);
                throw new Exception("Found an available world behind a live writer lock.");
            }
            catch (IOException) { }
            Assert(first.TryFinalizeShutdown(out var error), "Could not stop the synthetic New world: " + error);
            lastGeneration = first.Checkpoints.CurrentGeneration;
        }

        string directory = Path.Combine(worlds, id.ToString("N"));
        var before = M4FileSnapshot(directory);
        // No New descriptor or in-memory continuation is reused.
        var choice = EmbeddedOwnedWorld.SelectCurrent(worlds, id, key);
        var prepared = M4PrepareOwned(choice);
        Assert(choice.Generation == lastGeneration && M4SameFiles(directory, before),
            "Selecting and preparing against a stopped world only reads its exact published generation.");
        var competing = M4PrepareOwned(EmbeddedOwnedWorld.SelectCurrent(worlds, id, key));
        using (var resumed = prepared.Open(new NullTransport()))
        {
            Assert(resumed.Database.WorldId == id.ToString("N") && resumed.Database.WorldEpoch == epoch &&
                resumed.Checkpoints.CurrentGeneration == lastGeneration && resumed.Config.AdminIds.Count == 0 &&
                resumed.Config.ImportOwnerPlayerId == Guid.Empty &&
                resumed.Database.Sidecars.TryGetValue(EmbeddedWorldOrigin.SidecarKey, out byte[] originBytes) &&
                EmbeddedWorldOrigin.TryDecode(originBytes, out var origin) && origin.OwnerPlayerId == owner,
                "Continue reloads origin, world and epoch, not a synthetic profile or new operator.");
            try
            {
                using var second = competing.Open(new NullTransport());
                throw new Exception("A competing writer opened the owned directory.");
            }
            catch (IOException) { }
            Assert(resumed.TryFinalizeShutdown(out _), "A fresh Continue can save normally.");
        }
        Assert(EmbeddedOwnedWorld.SelectCurrent(worlds, id, key).Generation > lastGeneration,
            "The same registered identity can select the newly saved checkpoint.");
    }

    private static void M4InterruptedOwnedNew(string root)
    {
        string worlds = Path.Combine(root, "interrupted-worlds");
        string key = M4LocalOwner(root, out _);
        var selected = EmbeddedOwnedWorld.SelectNew(worlds, key);
        var prepared = M4PrepareOwned(selected);
        Assert(!Directory.Exists(selected.WorldDirectory), "New preparation must not create even a staging directory.");

        // Invalid content is detected after the common genesis checkpoint exists.
        Directory.CreateDirectory(selected.WorldDirectory);
        File.WriteAllText(Path.Combine(selected.WorldDirectory, WorldContentCatalog.FileName), "{invalid");
        M4OwnedRefuses(() => { using var failure = prepared.Open(new NullTransport()); });
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(selected.WorldDirectory, out var db, out _, out _) &&
            !db.Sidecars.ContainsKey(EmbeddedWorldOrigin.SidecarKey),
            "A failed startup may leave a recoverable baseline, never a published origin.");
        var before = M4FileSnapshot(selected.WorldDirectory);
        M4OwnedRefuses(() => EmbeddedOwnedWorld.SelectCurrent(worlds, Guid.Parse(selected.WorldId), key), "matching Embedded origin");
        Assert(M4SameFiles(selected.WorldDirectory, before), "A rejected Continue must not initialize or repair the world.");

        var spare = EmbeddedOwnedWorld.SelectNew(worlds, key);
        var pinned = M4PrepareOwned(spare);
        File.Copy(M4LocalOwner(root, out _), key, overwrite: true);
        M4OwnedRefuses(() => { using var wrong = pinned.Open(new NullTransport()); }, "local profile changed");
        Assert(!Directory.Exists(spare.WorldDirectory), "A switched profile before opening New must not create even the world directory.");
    }

    private static void M4OwnedOwnerBinding(string root)
    {
        string worlds = Path.Combine(root, "identity-worlds");
        string key = M4LocalOwner(root, out _);
        string other = M4LocalOwner(root, out Guid otherId);
        Guid world;
        using (var seed = M4SeedOwnedWorld(worlds, key, out world))
            Assert(seed.TryFinalizeShutdown(out _), "Managed seed stopped.");
        string dir = Path.Combine(worlds, world.ToString("N"));
        string configPath = Path.Combine(dir, "server.config.json");
        var config = ServerConfig.FromJson(File.ReadAllText(configPath));
        config.AdminIds.Add(otherId.ToString("D"));
        config.WhitelistIds.Add(otherId.ToString("D"));
        File.WriteAllText(configPath, config.ToJson());
        var before = M4FileSnapshot(dir);
        M4OwnedRefuses(() => EmbeddedOwnedWorld.SelectCurrent(worlds, world, other), "matching Embedded origin");
        var chosen = EmbeddedOwnedWorld.SelectCurrent(worlds, world, key);
        var selectedIdentity = IdentityCrypto.ReadExistingKeyFile(key);
        string selectedKey = IdentityCrypto.ToHex(selectedIdentity.PublicKey);
        Array.Clear(selectedIdentity.PrivateKey, 0, selectedIdentity.PrivateKey.Length);
        Assert(chosen.MatchesSelectedIdentity(key, selectedIdentity.PlayerId, selectedKey) &&
            !chosen.MatchesSelectedIdentity(other, selectedIdentity.PlayerId, selectedKey) &&
            !chosen.MatchesSelectedIdentity(key, otherId, selectedKey) &&
            !chosen.MatchesSelectedIdentity(key, selectedIdentity.PlayerId, selectedKey + " ") &&
            !chosen.MatchesSelectedIdentity(" ", selectedIdentity.PlayerId, selectedKey),
            "Runtime can compare the exact selected key path, actor and public identity without exposing any credentials.");
        M4OwnedRefuses(() => PlayableWorldStartup.PrepareEmbedded(Path.Combine(root, "foreign", world.ToString("N")),
            PlayableWorldSelection.ForOwnedWorld(chosen)), "redirected");
        var prepared = M4PrepareOwned(chosen);
        File.Copy(other, key, overwrite: true);
        M4OwnedRefuses(() => { using var invalid = prepared.Open(new NullTransport()); }, "local profile changed");
        Assert(M4SameFiles(dir, before), "Rejected ownership leaves the config, current, WAL and lock marker unchanged.");
    }

    private static void M4OwnedCurrentOnly(string root)
    {
        string worlds = Path.Combine(root, "manifest-worlds");
        string key = M4LocalOwner(root, out _);
        Guid id;
        using (var seed = M4SeedOwnedWorld(worlds, key, out id))
            Assert(seed.TryFinalizeShutdown(out _), "Managed seed stopped.");
        var selected = EmbeddedOwnedWorld.SelectCurrent(worlds, id, key);
        var waitingBackup = M4PrepareOwned(selected);
        var waitingSameNumber = M4PrepareOwned(selected);
        var waitingWrongConfig = M4PrepareOwned(selected);
        waitingWrongConfig.Config.WorldId = Guid.NewGuid().ToString("N");
        var beforeConfig = M4FileSnapshot(selected.WorldDirectory);
        M4OwnedRefuses(() => { using var invalid = waitingWrongConfig.Open(new NullTransport()); }, "configuration does not match");
        Assert(M4SameFiles(selected.WorldDirectory, beforeConfig), "The mutable launch configuration cannot change the selected world.");
        string directory = selected.WorldDirectory;
        string pointer = Path.Combine(directory, "current.manifest");
        byte[] current = File.ReadAllBytes(pointer);
        File.Copy(pointer, pointer + ".bak", overwrite: true);
        File.WriteAllText(pointer, "broken");
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(directory, out _, out _, out var tolerant) &&
            tolerant.Generation == selected.Generation, "An ordinary recovery reader really can find the exact backup.");
        var before = M4FileSnapshot(directory);
        M4OwnedRefuses(() => EmbeddedOwnedWorld.SelectCurrent(worlds, id, key), "verified current checkpoint");
        M4OwnedRefuses(() => { using var invalid = waitingBackup.Open(new NullTransport()); }, "verified current checkpoint");
        Assert(M4SameFiles(directory, before), "No automatic fallback or writer marker on a damaged current.");
        File.Delete(pointer);
        before = M4FileSnapshot(directory);
        M4OwnedRefuses(() => EmbeddedOwnedWorld.SelectCurrent(worlds, id, key), "verified current checkpoint");
        Assert(M4SameFiles(directory, before), "A missing primary never promotes its exact backup.");

        var manifest = GenerationManifest.FromJson(System.Text.Encoding.UTF8.GetString(current));
        string template = CheckpointWriter.TemplatePath(directory);
        byte[] priorTemplate = File.ReadAllBytes(template);
        byte[] different = System.Text.Encoding.UTF8.GetBytes("SYNTHETIC checkpoint template, alternate cut");
        File.WriteAllBytes(template, different);
        manifest.TemplateSha256 = CheckpointWriter.ComputeSha256Hex(different);
        File.WriteAllText(pointer, manifest.ToJson());
        Assert(EmbeddedOwnedWorld.SelectCurrent(worlds, id, key).Generation == selected.Generation,
            "A freshly selected cut can still be valid at exactly the old generation number.");
        before = M4FileSnapshot(directory);
        M4OwnedRefuses(() => { using var invalid = waitingSameNumber.Open(new NullTransport()); }, "Embedded world changed");
        Assert(M4SameFiles(directory, before), "The old selection must not accept changed bytes at the same generation.");

        File.WriteAllBytes(template, priorTemplate);
        File.WriteAllBytes(pointer, current);
        var waitingSuccessor = M4PrepareOwned(selected);
        using (var successful = M4PrepareOwned(selected).Open(new NullTransport()))
            Assert(successful.TryFinalizeShutdown(out _), "New current saved.");
        before = M4FileSnapshot(directory);
        M4OwnedRefuses(() => { using var invalid = waitingSuccessor.Open(new NullTransport()); }, "Embedded world changed");
        Assert(M4SameFiles(directory, before), "An old selection cannot reopen a successor or rewrite its files.");
    }

    private static WorldServerHost M4SeedOwnedWorld(string root, string key, out Guid id)
    {
        var selected = EmbeddedOwnedWorld.SelectNew(root, key);
        id = Guid.Parse(selected.WorldId);
        return M4PrepareOwned(selected).Open(new NullTransport());
    }

    private static PlayableWorldStartup M4PrepareOwned(EmbeddedOwnedWorld owned) =>
        PlayableWorldStartup.PrepareEmbedded(owned.WorldDirectory, PlayableWorldSelection.ForOwnedWorld(owned));

    private static string M4LocalOwner(string root, out Guid id)
    {
        string path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".key");
        var fixture = IdentityCrypto.LoadOrCreateKeyFile(path);
        id = fixture.PlayerId;
        Array.Clear(fixture.PrivateKey, 0, fixture.PrivateKey.Length);
        return path;
    }

    private static void M4OwnedRefuses(Action attempt, string contains = null)
    {
        try { attempt(); }
        catch (InvalidDataException e)
        {
            if (contains != null) Assert(e.Message.Contains(contains), "Unexpected refusal: " + e.Message);
            return;
        }
        throw new Exception("The invalid owned Embedded operation was accepted.");
    }

    private static Dictionary<string, string> M4FileSnapshot(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(p => Path.GetRelativePath(root, p), p => CheckpointWriter.ComputeSha256Hex(File.ReadAllBytes(p)));

    private static bool M4SameFiles(string root, Dictionary<string, string> before)
    {
        var after = M4FileSnapshot(root);
        return before.Count == after.Count && before.All(p => after.TryGetValue(p.Key, out string hash) && hash == p.Value);
    }
}
