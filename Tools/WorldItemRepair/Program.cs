using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace SailwindCoop.Tools
{
    internal static class Program
    {
        private const string Usage =
            "WorldItemRepair <world directory> [--config <server.config.json>] [--apply]\n" +
            "Without --apply it only prints the plan. Stop the server first. --apply copies the world directory\n" +
            "next to itself before it changes anything. Thrown away copies can be restored from the panel's trash.";

        private static int Main(string[] args)
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            bool apply = args.Contains("--apply");
            int at = Array.IndexOf(args, "--config");
            string config = at >= 0 && at + 1 < args.Length ? Path.GetFullPath(args[at + 1]) : null;
            if (args.Length == 0 || args[0].StartsWith("--") || at >= 0 && config == null ||
                args.Length != 1 + (apply ? 1 : 0) + (at >= 0 ? 2 : 0)) { Console.Error.WriteLine(Usage); return 2; }
            string world = Path.GetFullPath(args[0]).TrimEnd(Path.DirectorySeparatorChar);
            if (!File.Exists(Path.Combine(world, "current.manifest"))) { Console.Error.WriteLine("Not a world directory: " + world); return 2; }

            config = config ?? Path.Combine(Path.GetDirectoryName(world), "server.config.json");
            if (!ServerConfig.TryLoadReadOnlyForWorld(config, world, Path.GetDirectoryName(config), out var cfg, out string error))
            { Console.Error.WriteLine("Cannot read the server configuration " + config + ": " + error); return 2; }

            string target = world;
            string scratch = null;
            try
            {
                // Opening a world replays its journal and may write. A dry run gets its own copy.
                if (!apply)
                {
                    scratch = Path.Combine(Path.GetTempPath(), "world-item-repair-" + Guid.NewGuid().ToString("N"));
                    Copy(world, scratch);
                    target = scratch;
                }
                using (var writer = new CheckpointWriter(target))
                {
                    try { writer.AcquireWorldLock(); }
                    catch (IOException) { Console.Error.WriteLine("The world is in use. Stop the server first."); return 3; }
                    if (apply)
                    {
                        string backup = world + ".before-item-repair-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
                        Copy(world, backup);
                        Console.WriteLine("Backup: " + backup);
                    }
                    return Run(target, cfg, writer, apply);
                }
            }
            finally { if (scratch != null) try { Directory.Delete(scratch, true); } catch (IOException) { } }
        }

        // A dry run goes through the same operations on its copy, so it also reports what would be refused.
        private static int Run(string world, ServerConfig cfg, CheckpointWriter writer, bool apply)
        {
            var host = new WorldServerHost(world, new NoTransport(), cfg, writer, offlineMaintenanceMode: true, standardStandaloneWorlds: true);
            try
            {
                var db = host.Database;
                var plan = ItemRepairPlan.Build(db);
                string Name(uint id) => id + " " + host.ItemCatalog.DescribeItem(db.Items[id].PrefabIndex);
                string Ship(Guid id) => db.Vessels.TryGetValue(id, out var v) ? "#" + v.BoatIndex + " " + v.CustomName : id.ToString("N");
                int failed = 0, done = 0;

                foreach (var move in plan.Moves)
                {
                    Row to = move.Crate != 0 ? new Row { ["kind"] = "container", ["parentItemId"] = (int)move.Crate }
                        : move.Vessel != Guid.Empty ? new Row { ["kind"] = "vessel_deck", ["vesselId"] = move.Vessel.ToString("N") }
                        : new Row { ["kind"] = "port_pier", ["portId"] = move.Port, ["allBerths"] = true };
                    string where = move.Crate != 0 ? "crate " + Name(move.Crate) + " on " + Ship(db.Items[move.Crate].VesselId)
                        : move.Vessel != Guid.Empty ? "deck of " + Ship(move.Vessel) : "pier of port " + move.Port;
                    Report("MOVE  " + Name(move.Item) + " -> " + where + " (" + move.Why + ")", Admin(host, move.Item, "move", to));
                }
                foreach (var pair in plan.Duplicates)
                {
                    var copy = db.Items[pair.Key];
                    var kept = db.Items[pair.Value];
                    Report($"TRASH {Name(pair.Key)} on {Ship(copy.VesselId)}: copy of {pair.Value}" +
                        (kept.MissionIndex >= 0 ? " (mission cargo)" : "") + $" [amount {copy.Amount}/{kept.Amount}, health {copy.Health}/{kept.Health}]",
                        Admin(host, pair.Key, "trash", null));
                }
                if (plan.Unhook.Count > 0)
                {
                    host.ModCompat.ReleaseHooks(plan.Unhook, new NoTransport(), Array.Empty<ModCompatSenderContext>());
                    Console.WriteLine("UNHOOK " + string.Join(", ", plan.Unhook));
                }
                foreach (string note in plan.Notes) Console.WriteLine("NOTE  " + note);

                host.WriteEmbeddedCheckpoint();
                var rest = ItemRepairPlan.Build(db);
                Console.WriteLine($"{(apply ? "Applied" : "Dry run")}: {done} done, {failed} refused, {plan.Unhook.Count} hook links dropped. " +
                    $"Still to repair: {rest.Moves.Count} moves, {rest.Duplicates.Count} copies, {rest.Unhook.Count} hook links.");
                return failed == 0 ? 0 : 1;

                void Report(string what, string refused)
                {
                    if (refused == null) done++; else failed++;
                    Console.WriteLine(what + (refused == null ? "" : "  REFUSED: " + refused));
                }
            }
            finally { host.SimulateCrashDispose(); } // the checkpoint above is the last write
        }

        /// <summary>Null when the operation went through, otherwise the reason.</summary>
        private static string Admin(WorldServerHost host, uint id, string action, Row target)
        {
            Row Request(string mode, string fingerprint, string operation) => new Row
            {
                ["entity"] = "item", ["mode"] = mode, ["action"] = action, ["id"] = id.ToString(), ["note"] = "item repair",
                ["target"] = target ?? new Row(), ["fingerprint"] = fingerprint, ["operationId"] = operation
            };
            Row Send(Row request) => WorldServerHost.DispatchBuiltInAdminRpc(host.Database, host, host.Config, request, skipAdminBaseline: true);
            var preview = Send(Request("preview", "", ""));
            if (!(preview.TryGetValue("blocked", out object raw) && raw is string[] blocked)) return SimpleJson.SerializeObject(preview, false);
            if (blocked.Length != 0) return string.Join(", ", blocked);
            if (preview["warnings"] is string[] warnings && warnings.Length != 0) return string.Join(", ", warnings);
            var result = Send(Request("apply", SimpleJson.GetString(preview, "fingerprint", ""), Guid.NewGuid().ToString("N")));
            return SimpleJson.GetBool(result, "applied", false) ? null : SimpleJson.SerializeObject(result, false);
        }

        private static void Copy(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string directory in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, directory)));
            foreach (string file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
                if (Path.GetFileName(file) != "world.lock") File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
        }

        private sealed class NoTransport : IWorldServerTransport
        {
            public void SendToPeer(uint peer, byte channel, LiteNetLib.DeliveryMethod method, INetMessage msg) { }
            public void SendRawEnvelope(uint peer, byte channel, LiteNetLib.DeliveryMethod method, uint bubble, uint epoch, uint sender, MsgType type, ArraySegment<byte> payload) { }
            public void SendRawDirect(uint peer, byte channel, LiteNetLib.DeliveryMethod method, MsgType type, ArraySegment<byte> payload) { }
            public void DisconnectPeer(uint peer, RejectReason reason, string detail) { }
        }
    }
}
