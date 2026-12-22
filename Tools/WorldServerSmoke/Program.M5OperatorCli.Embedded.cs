using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using SailwindCoop.Server;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void M5OperatorCliEmbeddedDelivery(string root)
    {
        var world = new M5OwnedPackFixture(root, gameProfileSlot: 2);
        // Produce an actual activated Dedicated successor and advance its checkpoint.
        var first = new M5RetirementFixture(root, world);
        M5RetireForActivation(first);
        using (var a = M5PrepareActivation(first)) a.Activate(a.Preview);
        M5OpenActivatedDestination(first);
        string source = first.Destination, key = world.OwnerKey;
        string config = Path.Combine(world.Root, "cfg");
        string owned = EmbeddedLocalProfilePaths.WorldsUnder(config);
        Directory.CreateDirectory(owned);
        string id = world.WorldId.ToString("N"), destination = Path.Combine(owned, id);
        byte[] keyBefore = File.ReadAllBytes(key);
        var sourceBefore = M4FileSnapshot(source);

        (int code, string text) Cmd(string verb, string where, string owner, params string[] tail)
        {
            bool delivery = verb.StartsWith("plan-") || verb.StartsWith("deliver-");
            string[] args = new[] { "--world-pack", verb, "--source", source,
                delivery ? "--under" : "--destination", where, "--owner-key", owner }.Concat(tail).ToArray();
            using var output = new StringWriter(); using var errors = new StringWriter();
            int rc = StoppedWorldPackCli.Run(args, output, errors);
            return (rc, rc == 0 ? output.ToString() : errors.ToString());
        }
        JsonElement Good(string verb, string where, params string[] tail)
        {
            var reply = Cmd(verb, where, key, tail);
            Assert(reply.code == 0, "CLI Embedded " + verb + ": " + reply.text);
            using var json = JsonDocument.Parse(reply.text);
            return json.RootElement.Clone();
        }
        void Bad(string verb, string where, string k, params string[] tail)
        {
            var reply = Cmd(verb, where, k, tail);
            Assert(reply.code != 0, "Unexpected accepted Embedded transfer: " + verb);
        }

        string other = Directory.CreateDirectory(Path.Combine(world.Root, "wrong-root")).FullName;
        Bad("plan-embedded", other, key);
        Bad("plan-embedded", Path.Combine(Path.GetDirectoryName(owned), "EMBEDDED-WORLDS"), key);
        Bad("plan-embedded", owned, Path.Combine(config, "sailwindcoop", Path.GetFileName(key)));
        string renamed = Path.Combine(Path.GetDirectoryName(key), "coop_identity.02.key");
        File.Copy(key, renamed); Bad("plan-embedded", owned, renamed);
        Bad("plan-embedded", owned, world.OtherKey);
        Directory.CreateDirectory(key + ".bak");
        Bad("plan-embedded", owned, key);
        Directory.Move(key + ".bak", Path.Combine(other, "synthetic-invalid-profile-backup"));
        string configPath = Path.Combine(source, "server.config.json");
        byte[] savedConfig = File.ReadAllBytes(configPath);
        try
        {
            M5OwnedPackFixture.RewriteConfig(source, c => c.EnableServerPlugins = true);
            Bad("plan-embedded", owned, key);
            File.WriteAllBytes(configPath, savedConfig);
            M5OwnedPackFixture.RewriteConfig(source, c => c.RequireVerifiedSteamIdentity = true);
            Bad("plan-embedded", owned, key);
            File.WriteAllBytes(configPath, savedConfig);
            M5OwnedPackFixture.RewriteConfig(source, c => c.WhitelistIds.Add(world.Recipient.ToString("D")));
            Bad("plan-embedded", owned, key);
            Assert(!Directory.EnumerateFileSystemEntries(owned).Any(), "An incompatible shell or owner access policy must fail before any locator or stage.");
        }
        finally { File.WriteAllBytes(configPath, savedConfig); }
        // A retired predecessor is still someone's retained data. Never invent
        // a sibling name, remove it, or reuse its directory even when empty.
        Directory.CreateDirectory(destination);
        string collision = Path.Combine(destination, StoppedWorldPackProof.RetirementMarker);
        File.WriteAllText(collision, "retained predecessor, leave me here");
        Bad("plan-embedded", owned, key);
        Assert(File.ReadAllText(collision) == "retained predecessor, leave me here" &&
            Directory.GetFileSystemEntries(owned).Length == 1, "An occupied UUID is preserved exactly.");
        Directory.Move(destination, Path.Combine(other, "synthetic-collision"));

        var p = Good("plan-embedded", owned);
        string attempt = p.GetProperty("attempt").GetString(), token = p.GetProperty("confirmation").GetString();
        string[] go = { "--attempt", attempt, "--confirm", token };
        Assert(p.GetProperty("targetShell").GetString() == "Embedded" &&
            p.GetProperty("destination").GetString() == destination && p.GetProperty("owner").GetGuid() == world.Owner &&
            p.GetProperty("pendingRecipient").GetGuid() == world.Recipient &&
            Good("plan-embedded", owned, "--attempt", attempt).GetProperty("confirmation").GetString() == token &&
            M4SameFiles(source, sourceBefore) && !Directory.EnumerateFileSystemEntries(owned).Any(),
            "Planning binds actual free browser UUID, real owner/recipient and no disk changes.");
        Bad("deliver-dedicated", other, key, go);
        string differentAttempt = Guid.NewGuid().ToString("N");
        Bad("deliver-embedded", owned, key, "--attempt", differentAttempt, "--confirm", token);
        Assert(!Directory.EnumerateFileSystemEntries(owned).Any(), "Another target shell or attempt cannot create a locator.");
        // Simulate a competing world creation after preparation, not just an
        // occupied preview. The exact native sibling-rename must fail without
        // moving the parent or overwriting that new user's files.
        using (var heldParent = StoppedWorldPackOutputParent.Open(owned))
        using (var area = StoppedWorldPackDeliveryArea.ForOwnedWorld(heldParent, key, world.WorldId))
        using (var candidate = StoppedWorldPackPreparation.CreateVerifiedActiveSourceStage(source,
            area.CreateEmptyStage(), destination, StoppedWorldPackPreparation.TargetShell.Embedded,
            p.GetProperty("fingerprint").GetString(), key))
        {
            string[] fillers = Enumerable.Range(0, 255).Select(_ => Directory.CreateDirectory(
                Path.Combine(owned, Guid.NewGuid().ToString("N"))).FullName).ToArray();
            var competing = EmbeddedOwnedWorld.SelectNew(owned, key);
            var newLaunch = M4PrepareOwned(competing);
            bool parentMoved = false, collisionRefused = false, newRefused = false;
            candidate.BeforeFencedDeliveryRenameForTest = selected =>
            {
                // The verified pack still owns the last slot, not the root lock.
                using (new FileStream(Path.Combine(owned, ".owned-delivery-capacity.lease"), FileMode.CreateNew,
                    FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose)) { }
                M4OwnedRefuses(() => { using var stop = newLaunch.Open(new NullTransport()); }, "world list is full");
                newRefused = !Directory.Exists(competing.WorldDirectory);
                Directory.Delete(fillers[0], recursive: false); // free another slot for the unrelated native collision test below
                try { Directory.Move(owned, Path.Combine(other, "unexpected-parent-move")); parentMoved = true; }
                catch (IOException) { }
                Directory.CreateDirectory(selected);
                File.WriteAllText(Path.Combine(selected, "kept.txt"), "preserve");
            };
            try { candidate.DeliverFenced(area, candidate.Preview); }
            catch (IOException) { collisionRefused = true; }
            Assert(newRefused && !parentMoved && collisionRefused && Directory.GetFileSystemEntries(destination).Length == 1 &&
                File.ReadAllText(Path.Combine(destination, "kept.txt")) == "preserve" && M4SameFiles(source, sourceBefore),
                "A prepared New cannot claim the last slot; even an unrelated late collision is never replaced.");
            foreach (string filler in fillers.Skip(1)) Directory.Delete(filler, recursive: false);
        }
        Directory.Move(destination, Path.Combine(other, "synthetic-late-collision"));
        var lastSlot = Enumerable.Range(0, 255).Select(_ => Directory.CreateDirectory(
            Path.Combine(owned, Guid.NewGuid().ToString("N"))).FullName).ToArray();
        var delivered = Good("deliver-embedded", owned, go);
        var delivery = delivered.GetProperty("delivery").GetGuid();
        Assert(delivery != Guid.Empty && delivered.GetProperty("destination").GetString() == destination &&
            File.ReadAllText(p.GetProperty("locator").GetString()) == destination + "\n" &&
            Directory.GetDirectories(owned).Count(x => Path.GetFileName(x) == id) == 1 && M4SameFiles(source, sourceBefore),
            "Only the selected browser location is published, and the original Dedicated writer remains unchanged.");
        Assert(M5VerifiedRecovery(source, owned, key, attempt).GetProperty("delivery").GetGuid() == delivery,
            "Recovering the exact prior pack receipt at 256 never allocates another slot.");
        foreach (string filler in lastSlot) Directory.Delete(filler, recursive: false);
        var fenced = EmbeddedOwnedWorld.ListSummaries(owned, key).Single();
        Assert(fenced.WorldGuid == world.WorldId && !fenced.CanContinue, "A delivered UUID must not be a playable second writer.");
        M5StageRefuses(() => EmbeddedOwnedWorld.SelectCurrent(owned, world.WorldId, key), "staged offline");
        Assert(M5OrdinaryStartup(source).WorldDirectory == source, "Before retirement the source is the playable Dedicated endpoint.");
        Bad("deliver-embedded", owned, key, go);
        Assert(M5VerifiedRecovery(source, owned, key, attempt).GetProperty("delivery").GetGuid() == delivery,
            "An Embedded locator resolves to its exact profile root, not a random spool.");
        var beforeRetire = Good("inspect", destination);
        Assert(beforeRetire.GetProperty("delivery").GetGuid() == delivery, "Ordinary inspect recovers the delivered pair after a lost reply.");
        Good("retire", destination, "--confirm", beforeRetire.GetProperty("confirmation").GetString());
        M5StageRefuses(() => M5OrdinaryStartup(source), "retired for transfer");
        Assert(!EmbeddedOwnedWorld.ListSummaries(owned, key).Single().CanContinue, "Retirement alone does not activate the new UUID.");
        var activate = Good("inspect", destination);
        Good("activate", destination, "--confirm", activate.GetProperty("confirmation").GetString());
        string originalName = ServerConfig.FromJson(File.ReadAllText(configPath)).WorldName;
        var summary = EmbeddedOwnedWorld.ListSummaries(owned, key).Single();
        var selection = EmbeddedOwnedWorld.SelectCurrent(owned, world.WorldId, key);
        Assert(summary.WorldGuid == world.WorldId && summary.WorldName == originalName && summary.CanContinue && summary.IsWorldPackTransfer &&
            selection.WorldDirectory == destination, "The ordinary Owned browser selects the activated real world, not a transfer spool.");
        using var played = PlayableWorldStartup.PrepareEmbedded(selection.WorldDirectory,
            PlayableWorldSelection.ForOwnedWorld(selection)).Open(new NullTransport());
        Assert(played.Database.WorldId == id && played.Database.WorldEpoch == world.Epoch &&
            VanillaOwnerImport.ReadPendingPrivateRecipientForTransfer(played.Database) == world.Recipient &&
            !played.Config.AdminIds.Contains(world.Owner.ToString("D")) &&
            keyBefore.SequenceEqual(File.ReadAllBytes(key)), "Continue preserves world, epoch, pending private recipient and exact key.");
        Assert(played.TryFinalizeShutdown(out var error), "Could not checkpoint the activated Embedded world: " + error);
        M5StageRefuses(() => M5OrdinaryStartup(source), "retired for transfer");
    }
}
