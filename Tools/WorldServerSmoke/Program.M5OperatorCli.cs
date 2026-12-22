using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using SailwindCoop.Server;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void M5OperatorCliDelivery(string root)
    {
        var world = new M5OwnedPackFixture(root);
        string parent = Path.Combine(root, "cli-out-" + Guid.NewGuid().ToString("N"));
        string other = Path.Combine(root, "cli-other-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parent); Directory.CreateDirectory(other);
        byte[] key = File.ReadAllBytes(world.OwnerKey);
        var original = M4FileSnapshot(world.Source);
        (int exit, string text) Cmd(string verb, string where, string owner, params string[] tail)
        {
            using var output = new StringWriter(); using var errors = new StringWriter();
            var args = new[] { "--world-pack", verb, "--source", world.Source,
                verb == "inspect" ? "--destination" : "--under", where, "--owner-key", owner }.Concat(tail).ToArray();
            int rc = StoppedWorldPackCli.Run(args, output, errors);
            return (rc, rc == 0 ? output.ToString() : errors.ToString());
        }
        JsonElement Good((int exit, string text) response)
        {
            Assert(response.exit == 0, "CLI delivery: " + response.text);
            using var doc = JsonDocument.Parse(response.text); return doc.RootElement.Clone();
        }
        var preview = Good(Cmd("plan-dedicated", parent, world.OwnerKey));
        var attempt = preview.GetProperty("attempt").GetString();
        var token = preview.GetProperty("confirmation").GetString();
        var locator = preview.GetProperty("locator").GetString();
        Assert(preview.GetProperty("world").GetGuid() == world.WorldId && preview.GetProperty("owner").GetGuid() == world.Owner &&
            preview.GetProperty("pendingRecipient").GetGuid() == world.Recipient &&
            Good(Cmd("plan-dedicated", parent, world.OwnerKey, "--attempt", attempt)).GetProperty("confirmation").GetString() == token &&
            !Directory.EnumerateFileSystemEntries(parent).Any(), "The stable plan creates no file or directory under the selected output.");
        string[] go = { "--attempt", attempt, "--confirm", token };
        Assert(Cmd("deliver-dedicated", other, world.OwnerKey, go).exit == 1 &&
            Cmd("deliver-dedicated", parent, world.OtherKey, go).exit == 1 &&
            Cmd("deliver-dedicated", parent, world.OwnerKey, "--confirm", token).exit == 2 &&
            Cmd("deliver-dedicated", parent, world.OwnerKey, "--attempt", Guid.NewGuid().ToString("N"), "--confirm", token).exit == 1 &&
            !Directory.EnumerateFileSystemEntries(parent).Any() && !Directory.EnumerateFileSystemEntries(other).Any(),
            "Authority, selected location and attempt are preconditions before reserving any new name.");
        string previousParent = parent + "-original";
        using (StoppedWorldPackOutputParent.Open(parent))
        {
            bool held = false;
            try { Directory.Move(parent, previousParent); } catch (IOException) { held = true; }
            Assert(held && Directory.Exists(parent), "Live custody retains the selected parent against an ordinary move.");
        }
        Directory.Move(parent, previousParent);
        Directory.CreateDirectory(parent);
        string replacementPlan = Good(Cmd("plan-dedicated", parent, world.OwnerKey, "--attempt", attempt)).GetProperty("confirmation").GetString();
        Assert(replacementPlan != token && Cmd("deliver-dedicated", parent, world.OwnerKey, go).exit == 1 &&
            !Directory.EnumerateFileSystemEntries(parent).Any(), "Another directory at the same name needs its own consent before the first write.");
        Directory.Move(parent, previousParent + "-different");
        Directory.Move(previousParent, parent);
        string reserved = Path.Combine(other, ".world-pack-stage-" + Guid.NewGuid().ToString("N"));
        StoppedWorldPackProof.CreateExclusiveOfflineDirectory(reserved);
        bool collided = false;
        try { StoppedWorldPackProof.CreateExclusiveOfflineDirectory(reserved); } catch (IOException) { collided = true; }
        Assert(collided && !Directory.EnumerateFileSystemEntries(reserved).Any(), "Even an empty existing stage cannot be adopted.");
        var delivered = Good(Cmd("deliver-dedicated", parent, world.OwnerKey, go));
        string destination = delivered.GetProperty("destination").GetString();
        var id = delivered.GetProperty("delivery").GetGuid();
        Assert(Path.GetDirectoryName(Path.GetDirectoryName(destination)) == parent && Path.GetFileName(destination) == world.WorldId.ToString("N") &&
            File.ReadAllText(locator) == destination + "\n" && id != Guid.Empty && delivered.GetProperty("next").GetString() == "inspect" &&
            M4SameFiles(world.Source, original) && key.SequenceEqual(File.ReadAllBytes(world.OwnerKey)) &&
            !File.Exists(Path.Combine(world.Source, StoppedWorldPackProof.RetirementMarker)) &&
            !File.Exists(Path.Combine(destination, StoppedWorldPackProof.ActivatedMarker)),
            "Delivery leaves the original playable, publishes a distinct fenced copy, and durably locates it without copying any private key.");
        var outputContents = M4FileSnapshot(parent);
        Assert(Cmd("deliver-dedicated", parent, world.OwnerKey, go).exit == 1 &&
            Good(Cmd("inspect", destination, world.OwnerKey)).GetProperty("delivery").GetGuid() == id && M4SameFiles(parent, outputContents),
            "Lost output is recoverable from the known local path via ordinary proof inspection; retry never creates another result.");
        string foreign = Guid.NewGuid().ToString("N");
        string occupied = Path.Combine(parent, ".world-pack-operator-" + foreign + ".path");
        File.WriteAllText(occupied, "preexisting locator is not authority");
        Assert(Cmd("plan-dedicated", parent, world.OwnerKey, "--attempt", foreign).exit == 1 &&
            File.ReadAllText(occupied) == "preexisting locator is not authority",
            "A preexisting unrelated locator is not overwritten or interpreted as a grant.");

        // The separate, author-approved transfer cannot use the older copy-of-an-inert-stage route.
        using var a = StoppedWorldPackDeliveryArea.CreateUnder(other);
        string nextStage = a.CreateEmptyStage();
        string nextTarget = Path.Combine(a.DirectoryPath, world.WorldId.ToString("N"));
        bool refused = false;
        try
        {
            using var invalid = StoppedWorldPackPreparation.CreateVerifiedActiveSourceStage(destination, nextStage, nextTarget,
                StoppedWorldPackPreparation.TargetShell.Dedicated, world.Fingerprint, world.OwnerKey);
        }
        catch (InvalidDataException) { refused = true; }
        Assert(refused && !Directory.EnumerateFileSystemEntries(nextStage).Any() && !Directory.Exists(nextTarget),
            "A destination already fenced before re-opening the original cannot become the source of a user transfer.");

        using var live = StoppedWorldPackPreparation.CreateVerifiedActiveSourceStage(world.Source, nextStage, nextTarget,
            StoppedWorldPackPreparation.TargetShell.Dedicated, world.Fingerprint, world.OwnerKey);
        live.BeforeFencedDeliveryRenameForTest = ignored => File.WriteAllText(Path.Combine(world.Source,
            StoppedWorldPackProof.RetirementMarker), "fixture: external marker appeared after staged verification");
        refused = false;
        try { live.DeliverFenced(a, live.Preview); }
        catch (InvalidDataException) { refused = true; }
        Assert(refused && !Directory.Exists(nextTarget), "The commit point rechecks the original writer fence after copying.");
    }

    private static void M5OperatorCli(string root)
    {
        var f = new M5RetirementFixture(root);
        var original = M4FileSnapshot(f.World.Source);
        var target = M4FileSnapshot(f.Destination);
        (int exit, string text) Cmd(string verb, string confirmation = null, string key = null, params string[] extra)
        {
            var args = new[] { "--world-pack", verb, "--source", f.World.Source, "--destination", f.Destination,
                "--owner-key", key ?? f.World.OwnerKey }.Concat(confirmation == null ? Array.Empty<string>() :
                new[] { "--confirm", confirmation }).Concat(extra).ToArray();
            using var output = new StringWriter(); using var errors = new StringWriter();
            int rc = StoppedWorldPackCli.Run(args, output, errors);
            return (rc, rc == 0 ? output.ToString() : errors.ToString());
        }
        JsonElement Good(string verb, string confirmation = null)
        {
            var reply = Cmd(verb, confirmation);
            Assert(reply.exit == 0, "CLI " + verb + ": " + reply.text);
            using var doc = JsonDocument.Parse(reply.text);
            return doc.RootElement.Clone();
        }

        var p = Good("inspect");
        Assert(p.GetProperty("delivery").GetGuid() == f.Delivery && p.GetProperty("world").GetGuid() == f.World.WorldId &&
            p.GetProperty("owner").GetGuid() == f.World.Owner && p.GetProperty("pendingRecipient").GetGuid() == f.World.Recipient &&
            p.GetProperty("next").GetString() == "retire" && p.GetProperty("state").GetString() == "destination-fenced",
            "The read-only presentation must show the exact cut, owner, private recipient and recover the lost delivery ID.");
        string retire = p.GetProperty("confirmation").GetString();
        Assert(Cmd("activate", retire).exit == 1 && Cmd("retire", "other").exit == 1 && Cmd("retire").exit == 2 &&
            Cmd("inspect", retire).exit == 2 && Cmd("inspect", null, f.World.OtherKey).exit == 1 &&
            Cmd("inspect", null, null, "--config", f.World.OwnerKey).exit == 2 &&
            Cmd("inspect", null, null, "--source", f.World.Source).exit == 2,
            "No implicit retirement, activation, alternate owner, duplicate flag or online option is accepted.");
        Assert(M4SameFiles(f.World.Source, original) && M4SameFiles(f.Destination, target),
            "Read-only inspection and all refusals leave both complete trees byte-identical.");

        var retired = Good("retire", retire);
        Assert(retired.GetProperty("next").GetString() == "inspect" && retired.GetProperty("confirmation").ValueKind == JsonValueKind.Null &&
            File.Exists(Path.Combine(f.World.Source, StoppedWorldPackProof.RetirementMarker)) &&
            !File.Exists(Path.Combine(f.Destination, StoppedWorldPackProof.ActivatedMarker)) && M4SameFiles(f.Destination, target),
            "Retiring the source must leave the published destination fenced; do not generate or run its next action.");
        var reopened = Good("inspect");
        string activate = reopened.GetProperty("confirmation").GetString();
        Assert(activate != retire && reopened.GetProperty("next").GetString() == "activate" &&
            reopened.GetProperty("delivery").GetGuid() == f.Delivery && Cmd("retire", retire).exit == 1 &&
            Cmd("activate", retire).exit == 1 && !File.Exists(Path.Combine(f.Destination, StoppedWorldPackProof.ActivatedMarker)),
            "A fresh verified intent is required across the durable source retirement; old consent cannot activate.");
        Assert(Good("activate", activate).GetProperty("state").GetString() == "activated" &&
            Good("activate", activate).GetProperty("state").GetString() == "already-activated" &&
            Good("inspect").GetProperty("next").ValueKind == JsonValueKind.Null,
            "A completed reply can be recovered without a second write grant.");
    }
}