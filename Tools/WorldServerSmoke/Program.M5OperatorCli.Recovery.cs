using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SailwindCoop.Server;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static (int exit, string text) M5RecoveryCli(params string[] args)
    {
        using var output = new StringWriter(); using var errors = new StringWriter();
        int result = StoppedWorldPackCli.Run(new[] { "--world-pack" }.Concat(args).ToArray(), output, errors);
        return (result, result == 0 ? output.ToString() : errors.ToString());
    }

    private static JsonElement M5RecoveryGood(params string[] args)
    {
        var reply = M5RecoveryCli(args);
        Assert(reply.exit == 0, "CLI " + args[0] + ": " + reply.text);
        using var json = JsonDocument.Parse(reply.text);
        return json.RootElement.Clone();
    }

    private static JsonElement M5VerifiedRecovery(string source, string under, string key, string attempt) =>
        M5RecoveryGood("recover", "--source", source, "--under", under, "--owner-key", key, "--attempt", attempt);

    private static void M5OperatorCliLostReply(string root)
    {
        var f = new M5OwnedPackFixture(root);
        string parent = Directory.CreateDirectory(Path.Combine(root, "locator-" + Guid.NewGuid().ToString("N"))).FullName;
        var arg = new[] { "--source", f.Source, "--under", parent, "--owner-key", f.OwnerKey };
        JsonElement Run(string verb, params string[] tail) =>
            M5RecoveryGood(new[] { verb }.Concat(arg).Concat(tail).ToArray());
        var plan = Run("plan-dedicated");
        string attempt = plan.GetProperty("attempt").GetString();
        string locator = plan.GetProperty("locator").GetString();
        string[] chosen = { "--attempt", attempt };
        var original = M4FileSnapshot(f.Source);
        Assert(M5RecoveryCli(new[] { "recover" }.Concat(arg).Concat(chosen).ToArray()).exit == 1 &&
            !File.Exists(locator) && !Directory.EnumerateFileSystemEntries(parent).Any() &&
            M4SameFiles(f.Source, original), "A missing locator is not a negative delivery proof and is never created.");
        var delivery = Run("deliver-dedicated", "--attempt", attempt, "--confirm", plan.GetProperty("confirmation").GetString());
        string dest = delivery.GetProperty("destination").GetString();
        Guid id = delivery.GetProperty("delivery").GetGuid();
        var published = M4FileSnapshot(parent);
        JsonElement State(string expected, string expectedNext)
        {
            var r = M5VerifiedRecovery(f.Source, parent, f.OwnerKey, attempt);
            Assert(r.GetProperty("state").GetString() == expected && r.GetProperty("world").GetGuid() == f.WorldId &&
                r.GetProperty("owner").GetGuid() == f.Owner && r.GetProperty("pendingRecipient").GetGuid() == f.Recipient &&
                r.GetProperty("delivery").GetGuid() == id && r.GetProperty("destination").GetString() == dest &&
                r.GetProperty("locatorAttempt").GetString() == attempt && !r.GetProperty("attemptProven").GetBoolean() &&
                !r.TryGetProperty("confirmation", out _) && r.GetProperty("next").GetString() == expectedNext,
                "Recovery reports only the independently proved pair and phase, never consent for another action.");
            return r;
        }
        State("destination-fenced", "inspect");
        Assert(M4SameFiles(parent, published) && M4SameFiles(f.Source, original),
            "Lost-reply recovery cannot write either the stopped world, the locator or the destination.");
        var conflict = M5RecoveryCli("recover", "--source", f.Source, "--under", parent,
            "--owner-key", f.OtherKey, "--attempt", attempt);
        Assert(conflict.exit == 1 && M5RecoveryCli(new[] { "recover" }.Concat(arg).Concat(chosen)
            .Concat(new[] { "--confirm", "anything" }).ToArray()).exit == 2, "Another owner/action input cannot authorize a recovery.");

        string alternate = Guid.NewGuid().ToString("N");
        string alternative = Path.Combine(parent, ".world-pack-operator-" + alternate + ".path");
        var utf = new UTF8Encoding(false);
        void Refuse(byte[] malformed)
        {
            File.WriteAllBytes(alternative, malformed);
            var reply = M5RecoveryCli("recover", "--source", f.Source, "--under", parent,
                "--owner-key", f.OwnerKey, "--attempt", alternate);
            Assert(reply.exit == 1 && File.ReadAllBytes(alternative).SequenceEqual(malformed) &&
                !File.Exists(Path.Combine(f.Source, StoppedWorldPackProof.RetirementMarker)),
                "Malformed/incomplete/unrelated locator must not be used, rewritten or reported absent.");
        }
        Refuse(Array.Empty<byte>());
        Refuse(new byte[100000]);
        Refuse(new byte[] { 0xC0, 0xAF, 0x0A });
        foreach (var bad in new [] { dest, dest + "\r\n", dest + "\n" + dest + "\n", "\uFEFF" + dest + "\n",
            f.Source + "\n", Path.Combine(parent, "..", Path.GetFileName(parent), Path.GetFileName(dest)) + "\n",
            Path.Combine(parent, ".world-pack-stage-" + alternate, f.WorldId.ToString("N")) + "\n",
            Path.Combine(Path.GetDirectoryName(dest), Guid.NewGuid().ToString("N")) + "\n" })
            Refuse(utf.GetBytes(bad));
        File.WriteAllBytes(alternative, utf.GetBytes(dest + "\n"));
        var hinted = M5VerifiedRecovery(f.Source, parent, f.OwnerKey, alternate);
        Assert(hinted.GetProperty("delivery").GetGuid() == id && !hinted.GetProperty("attemptProven").GetBoolean() &&
            !hinted.TryGetProperty("confirmation", out _), "Even a copied valid hint proves the pair, never the creating attempt.");
        File.Delete(alternative);
        if (M4TryFixtureLink(() => File.CreateSymbolicLink(alternative, locator), "file"))
        {
            var linked = M5RecoveryCli("recover", "--source", f.Source, "--under", parent, "--owner-key", f.OwnerKey, "--attempt", alternate);
            Assert(linked.exit == 1, "Do not follow a locator link, even when it points at a genuine local receipt hint.");
            File.Delete(alternative);
        }
        Assert(M4SameFiles(parent, published) && M4SameFiles(f.Source, original),
            "All probes leave the actual locator, proof, source and payload unchanged.");
        var transferArgs = new[] { "--source", f.Source, "--destination", dest, "--owner-key", f.OwnerKey };
        JsonElement Pair(string verb, params string[] tail) =>
            M5RecoveryGood(new[] { verb }.Concat(transferArgs).Concat(tail).ToArray());
        Pair("retire", "--confirm", Pair("inspect").GetProperty("confirmation").GetString());
        var retired = M4FileSnapshot(f.Source);
        State("source-retired", "inspect");
        Assert(M4SameFiles(f.Source, retired) && M4SameFiles(parent, published),
            "Read-only recovery must not activate a target just because the source was separately retired.");
        Pair("activate", "--confirm", Pair("inspect").GetProperty("confirmation").GetString());
        var activated = M4FileSnapshot(parent);
        State("activated", null);
        Assert(M4SameFiles(parent, activated) && M4SameFiles(f.Source, retired), "Recovering a completed pair does not replay either mutation.");
    }
}
