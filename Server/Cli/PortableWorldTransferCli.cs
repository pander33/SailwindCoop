using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Server
{
    internal static class PortableWorldTransferCli
    {
        private const string Format = "sailwind-world-transfer.v1";
        private const int MaxOutputBytes = 64 * 1024 * 1024;
        private const int MaxItems = 50000;
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { MaxDepth = 24 };
        private static float[] V(Vector3 p) => new[] { p.x, p.y, p.z };
        private static float[] Q(Quaternion r) => new[] { r.x, r.y, r.z, r.w };

        internal static int Run(ServerCliOptions options)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(options.WorldArg) || !options.TransferWorldOnly)
                    throw new ArgumentException("Supply an explicit --world directory and --world-only for the v1 partial handoff.");
                if (options.RpcId != null || options.ResetPlayerArg != null || options.ImportSaveArg != null ||
                    options.InspectSavePath != null || options.InspectSaveJsonPath != null ||
                    options.InspectWorldJsonDir != null || options.SmokeBoot)
                    throw new ArgumentException("--export-transfer cannot be combined with a server, import, or maintenance action.");
                string configPath = options.ConfigArg ?? Path.Combine(options.WorldArg, "server.config.json");
                if (!File.Exists(configPath) ||
                    !ServerConfig.TryLoadReadOnlyFromFile(configPath, out ServerConfig config, out _))
                    throw new InvalidDataException("The effective source configuration is required. Pass --config if it is outside the world.");
                WriteWorldOnly(options.WorldArg, options.ExportTransferPath, config);
                Console.WriteLine("Verified partial world handoff written to " + options.ExportTransferPath +
                    ". This is not a vanilla save and contains no player profiles.");
                return 0;
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException ||
                ex is InvalidOperationException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                Console.Error.WriteLine("Transfer export failed: " + ex.Message);
                return 3;
            }
        }

        private static string ResolveOutput(string source, string destination)
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
            string full = Path.GetFullPath(destination);
            if (!string.Equals(Path.GetExtension(full), ".json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("A new .json path outside the world directory is required.");
            string relative = Path.GetRelativePath(root, full);
            if (!Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new ArgumentException("Transfer output must be outside the source world directory.");
            if (File.Exists(full) || Directory.Exists(full))
                throw new IOException("The transfer destination already exists.");
            // Do not write through links or Windows junctions. The parent must already exist.
            for (DirectoryInfo p = new DirectoryInfo(Path.GetDirectoryName(full)); p != null; p = p.Parent)
            {
                if (!p.Exists || (p.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Transfer parent folders must exist and must not be links.");
            }
            return full;
        }

        internal static void WriteWorldOnly(string source, string destination, ServerConfig config)
        {
            string full = ResolveOutput(source, destination);
            var snapshot = PortableWorldTransfer.ReadSnapshot(source, config);
            var db = snapshot.Database;

            if (db.Items.Count > MaxItems || db.Vessels.Count > 8192 || db.Markets.Count > 1024)
                throw new InvalidDataException("World exceeds v1 transfer limits.");
            var ships = db.Vessels.Values.Where(v => v != null && !v.IsStored && !v.PrivateControls &&
                v.BoatIndex < WorldDatabase.FirstClonedBoatIndex &&
                string.IsNullOrEmpty(v.ModRig) && VesselCatalogService.Default.TryGetVessel(v.PrefabIndex, out var hull) &&
                !hull.IsHouse).OrderBy(v => v.BoatIndex).ToArray();
            if (ships.Any(v => (v.Moorings?.Count ?? 0) > 256 || (v.Sails?.Length ?? 0) > 256 ||
                (v.PartLayout?.Length ?? 0) > 256 || (v.HullColors?.Length ?? 0) > 256) ||
                db.Markets.Values.Any(m => m.Goods.Count > 1024))
                throw new InvalidDataException("A vessel or market exceeds v1 transfer limits.");
            var shipIds = new HashSet<Guid>(ships.Select(v => v.VesselId));
            var items = db.Items.Values.Where(i => IsWorldItem(i, db, shipIds)).OrderBy(i => i.ItemId).ToArray();
            int omittedDockLinks = ships.Sum(s => s.Moorings.Count(m => m != null && m.IsActive && m.IsVesselTarget));
            bool hasCargoLedger = config?.AuthoritativeCargoTrade == true ||
                db.Sidecars.Keys.Any(k => k.StartsWith("cargo.v1.stock.", StringComparison.Ordinal));
            var vanillaMarket = hasCargoLedger ? null : ServerModCompatCoordinator.ReadVanillaMarketForExport(db);
            var payload = new
            {
                worldId = db.WorldId,
                worldEpoch = db.WorldEpoch,
                sourceSchema = snapshot.Manifest.VerifiedWorldStateVersion,
                checkpointGeneration = snapshot.Manifest.Generation,
                checkpointTick = snapshot.Manifest.ServerTick,
                throughOperationId = snapshot.ThroughOperationId,
                day = db.GameDay,
                timeOfDay = db.TimeOfDay,
                fx = db.CurrencyRates == null ? null : new { db.CurrencyRates.FxDay, db.CurrencyRates.Rates },
                ships = ships.Select(v => new
                {
                    v.VesselId, v.BoatIndex, v.PrefabIndex,
                    realPosition = V(v.RealPos), orientation = Q(v.Rot),
                    v.AnchorSet, v.AnchorLength, v.HullDamage, v.WaterLevel, v.Oakum,
                    PartLayout = v.PartLayout ?? Array.Empty<int>(), HullColors = v.HullColors ?? Array.Empty<int>(), v.HasCustomRig,
                    sails = (v.Sails ?? Array.Empty<SailwindCoop.Net.NetSailConfiguration>()).Where(s => s != null).Select(s => new
                        { s.Prefab, s.Mast, s.Color, s.Height, s.MinAngle, s.MaxAngle, s.Health, s.ScaleY, s.ScaleZ }),
                    dockMoorings = v.Moorings.Where(m => m != null && m.IsActive && !m.IsVesselTarget)
                        .Select(m => new { m.MooringIndex, m.TargetDockId, m.SpringLength, target = V(m.TargetRealPos) }),
                }),
                items = items.Select(i => new
                {
                    i.ItemId, i.PrefabIndex, i.Placement, i.VesselId, i.ParentItemId,
                    position = V(i.LocalPos), orientation = Q(i.LocalRot), i.Nailed,
                    i.Health, i.Amount, i.IsSold, i.DaysInStorage,
                }),
                markets = vanillaMarket?.Ports.OrderBy(m => m.Port).Select(m => new { m.Port, m.Supply }),
                marketState = hasCargoLedger ? "omitted: authoritative cargo ledger" :
                    vanillaMarket != null ? "saved vanilla market quantities, not a quote" : "omitted: no verified vanilla market snapshot",
                omissions = new
                {
                    vesselsExcluded = db.Vessels.Count - ships.Length,
                    crossVesselMooringsExcluded = omittedDockLinks,
                    itemsExcluded = db.Items.Count - items.Length,
                    domains = new[]
                    {
                        "profiles, wallets, ownership, houses, private items, missions and contracts",
                        "mods, custom rigs, plugin files, scene props, chart drawings, logs and receipts",
                        "vessel control transients, weather, event and shelf state, item extras and scene metadata",
                    },
                },
            };
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
            if (data.Length > MaxOutputBytes)
                throw new InvalidDataException("Transfer output exceeds 64 MiB.");

            string stage = full + ".stage-" + Guid.NewGuid().ToString("N");
            bool stageCreated = false;
            try
            {
                using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stageCreated = true;
                    using (var writer = new Utf8JsonWriter(stream))
                    {
                        writer.WriteStartObject();
                        writer.WriteString("format", Format);
                        writer.WriteString("mode", "world-only-partial");
                        writer.WriteString("payloadSha256", Convert.ToHexString(SHA256.HashData(data)));
                        writer.WritePropertyName("payload");
                        writer.WriteRawValue(data, skipInputValidation: false);
                        writer.WriteEndObject();
                    }
                    stream.Flush(flushToDisk: true);
                }
                using (var stream = new FileStream(stage, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var check = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 28 }))
                {
                    var envelope = check.RootElement;
                    if (envelope.GetProperty("format").GetString() != Format ||
                        !SHA256.HashData(Encoding.UTF8.GetBytes(envelope.GetProperty("payload").GetRawText()))
                            .SequenceEqual(SHA256.HashData(data)) ||
                        envelope.GetProperty("payloadSha256").GetString() != Convert.ToHexString(SHA256.HashData(data)))
                        throw new InvalidDataException("Staged transfer validation failed.");
                }
                File.Move(stage, full); // Same-directory atomic publication, never overwrite.
            }
            finally
            {
                if (stageCreated && File.Exists(stage)) File.Delete(stage);
            }
        }

        private static bool IsWorldItem(ItemRecord item, WorldDatabase db, HashSet<Guid> ships)
        {
            ItemRecord current = item;
            for (int depth = 0; depth < 16; depth++)
            {
                if (current == null || !ItemCatalogService.Default.TryGetItem(current.PrefabIndex, out _) ||
                    current.AccessMode != ItemAccessMode.Public || current.OwnerPlayerId != Guid.Empty ||
                    current.OwnerCrewId != Guid.Empty || current.HolderPlayerId != Guid.Empty ||
                    current.MissionIndex >= 0 ||
                    (current.VesselId != Guid.Empty && !ships.Contains(current.VesselId)))
                    return false;
                switch (current.Placement)
                {
                    case ItemPlacementKind.WorldShore:
                        return string.IsNullOrEmpty(current.SceneKey);
                    case ItemPlacementKind.VesselDeck:
                        return ships.Contains(current.VesselId);
                    case ItemPlacementKind.Container:
                        if (!db.Items.TryGetValue(current.ParentItemId, out current)) return false;
                        break;
                    default: return false;
                }
            }
            return false; // Cyclic/unsupported container chain is deliberately omitted.
        }
    }
}
