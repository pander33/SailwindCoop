using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using SailwindCoop.Server;
using SailwindCoop.WorldServer;

internal static partial class Program
{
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