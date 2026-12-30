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
    internal static partial class PortableWorldTransferCli
    {
        private const string Format = "sailwind-world-transfer.v1";
        private const string Format2 = "sailwind-world-transfer.v2";
        private const int MaxOutputBytes = 64 * 1024 * 1024;
        private const int MaxItems = 50000;
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { MaxDepth = 24 };
        private static float[] V(Vector3 p) => new[] { p.x, p.y, p.z };
        private static float[] Q(Quaternion r) => new[] { r.x, r.y, r.z, r.w };

        internal static int Run(ServerCliOptions options)
        {
            try
            {
                bool ownerMode = options.TransferOwner != Guid.Empty;
                if (string.IsNullOrWhiteSpace(options.WorldArg) || options.TransferWorldOnly == ownerMode)
                    throw new ArgumentException("Supply --world and exactly one of --world-only or --owner-copy <verified UUID>.");
                if (options.RpcId != null || options.ResetPlayerArg != null || options.ImportSaveArg != null ||
                    options.InspectSavePath != null || options.InspectSaveJsonPath != null ||
                    options.InspectWorldJsonDir != null || options.SmokeBoot)
                    throw new ArgumentException("--export-transfer cannot be combined with a server, import, or maintenance action.");
                string configPath = options.ConfigArg ?? Path.Combine(options.WorldArg, "server.config.json");
                if (!File.Exists(configPath) ||
                    !ServerConfig.TryLoadReadOnlyForWorld(configPath, options.WorldArg, null, out ServerConfig config, out _))
                    throw new InvalidDataException("The effective source configuration is required. Pass --config if it is outside the world.");
                WriteCopy(options.WorldArg, options.ExportTransferPath, config, options.TransferOwner);
                Console.WriteLine(ownerMode
                    ? "Private owner handoff written to " + options.ExportTransferPath + ". Keep it private. Preview with the same owner's offline client."
                    : "Verified partial world handoff written to " + options.ExportTransferPath +
                        ". This is not a vanilla save and contains no player profiles.");
                return 0;
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is ArgumentException ||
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
            if ((OperatingSystem.IsWindows() && Path.GetFileName(full).Contains(':')) ||
                !string.Equals(Path.GetExtension(full), ".json", StringComparison.OrdinalIgnoreCase))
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
            => WriteCopy(source, destination, config, Guid.Empty);

        internal static void WriteCopy(string source, string destination, ServerConfig config, Guid requestedOwner)
        {
            string full = ResolveOutput(source, destination);
            if (requestedOwner != Guid.Empty && config?.ImportOwnerPlayerId != requestedOwner)
                throw new InvalidDataException("The selected player must match the configured ImportOwnerPlayerId.");
            var snapshot = ReadSource();
            PortableWorldTransfer.Snapshot ReadSource()
            {
                // The physical fence can lead the checkpoint after the first batch. Hold the same
                // stopped-world lease for this check and snapshot; full WorldPack uses its own path.
                using var stopped = CheckpointWriter.OpenExistingStoppedWorld(source);
                if (stopped.HasDurableCommandLayout && (DurableWorldLayout.Decode(CheckpointWriter.ReadVerifiedDurableCommandMarker(source)) &
                        DurableWorldFeatures.RadKnifeWoodV1) != 0)
                    throw new InvalidDataException(RadKnifeWoodCut.PortableRefusal);
                if (stopped.HasDurableCommandLayout && (DurableWorldLayout.Decode(CheckpointWriter.ReadVerifiedDurableCommandMarker(source)) &
                        DurableWorldFeatures.CargoBatchCreditV1) != 0)
                    throw new InvalidDataException(EconomyEngine.BatchCreditTransferRefusal);
                return PortableWorldTransfer.ReadSnapshotLocked(stopped, config, includeCatalogEvidence: false);
            }
            var db = snapshot.Database;
            if ((db.RequiredDurableFeatures & DurableWorldFeatures.RadKnifeWoodV1) != 0)
                throw new InvalidDataException(RadKnifeWoodCut.PortableRefusal);
            if ((db.RequiredDurableFeatures & DurableWorldFeatures.PlayerHomeDeedsV1) != 0)
                throw new InvalidDataException(PlayerHomeDeeds.PortableRefusal);
            EconomyEngine.RequireNativeCreditExportable(db, Guid.Empty, projected: false); // A legacy single loan has no CB1 marker either.
            if ((db.RequiredDurableFeatures & RentalWal.Feature) != 0)
                throw new InvalidDataException("Portable JSON cannot preserve rental leases, hulls and payments; use a full WorldPack.");
            DurableWorldLayout.RequireRepresentableCrew(db.RequiredDurableFeatures);
            if ((db.RequiredDurableFeatures & DurableWorldFeatures.SwapLureV1) != 0)
                throw new InvalidDataException("Portable JSON cannot preserve the atomic lure slot and receipt history; use a full WorldPack.");
            if ((db.RequiredDurableFeatures & DurableWorldFeatures.SealCrateV1) != 0)
                throw new InvalidDataException("Portable JSON cannot preserve atomic seal receipts; use a full WorldPack.");
            if ((db.RequiredDurableFeatures & DurableWorldFeatures.AdminWorkbenchV1) != 0)
                throw new InvalidDataException("Portable JSON cannot preserve admin workbench receipts and provenance; use a full WorldPack.");
            if (snapshot.HasVittlesItemBindings || (db.RequiredDurableFeatures & DurableWorldFeatures.GalleyPotV1) != 0)
                throw new InvalidDataException("Portable JSON cannot preserve Vittles item details or galley serving receipts; use a full WorldPack.");
            var owner = requestedOwner == Guid.Empty ? null : new OwnerSelection(db, requestedOwner);
            bool v2 = owner != null || db.IsDurableCommandWorld;
            string format = v2 ? Format2 : Format;
            string mode = owner != null ? "owner-copy" : "world-only-partial";

            if (db.Items.Count > MaxItems || db.Vessels.Count > 8192 || db.Markets.Count > 1024)
                throw new InvalidDataException("World exceeds transfer limits.");
            var ships = db.Vessels.Values.Where(v => v != null && !v.IsStored &&
                (owner != null ? owner.IncludeVessel(v) : !v.PrivateControls && !v.IsDynamicClone) &&
                string.IsNullOrEmpty(v.ModRig) &&
                // The reader needs a scene number. Old records can lack one.
                v.PrefabIndex > 0 && v.PrefabIndex < WorldDatabase.FirstClonedBoatIndex &&
                (!VesselCatalogService.Default.TryGetVessel(v.PrefabIndex, out var hull) || !hull.IsHouse)).OrderBy(v => v.BoatIndex).ToArray();
            if (ships.Any(v => (v.Moorings?.Count ?? 0) > 256 || (v.Sails?.Length ?? 0) > 256 ||
                (v.PartLayout?.Length ?? 0) > 256 || (v.HullColors?.Length ?? 0) > 256) ||
                db.Markets.Values.Any(m => m.Goods.Count > 1024))
                throw new InvalidDataException("A vessel or market exceeds transfer limits.");
            var shipIds = new HashSet<Guid>(ships.Select(v => v.VesselId));
            var items = owner != null ? owner.SelectItems(shipIds)
                : db.Items.Values.Where(i => IsWorldItem(i, db, shipIds)).OrderBy(i => i.ItemId).ToArray();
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
                    domains = owner != null ? PortableTransferReader.OwnerOmissions : new[]
                    {
                        "profiles, wallets, ownership, houses, private items, missions and contracts",
                        "mods, custom rigs, plugin files, scene props, chart drawings, logs and receipts",
                        "vessel control transients, weather, event and shelf state, item extras and scene metadata",
                    },
                },
            };
            byte[] data = v2 ? JsonSerializer.SerializeToUtf8Bytes(new
            {
                requiredFeatures = (int)db.RequiredDurableFeatures,
                world = payload,
                owner = owner?.BuildMetadata(items),
            }, Json) : JsonSerializer.SerializeToUtf8Bytes(payload, Json);
            if (data.Length > MaxOutputBytes)
                throw new InvalidDataException("Transfer output exceeds 64 MiB.");

            string stage = full + ".stage-" + Guid.NewGuid().ToString("N");
            bool stageCreated = false;
            try
            {
                var creation = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (owner != null && !OperatingSystem.IsWindows())
                    creation.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var stream = new FileStream(stage, creation))
                {
                    stageCreated = true;
                    using (var writer = new Utf8JsonWriter(stream))
                    {
                        writer.WriteStartObject();
                        writer.WriteString("format", format);
                        writer.WriteString("mode", mode);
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
                    if (envelope.GetProperty("format").GetString() != format ||
                        !SHA256.HashData(Encoding.UTF8.GetBytes(envelope.GetProperty("payload").GetRawText()))
                            .SequenceEqual(SHA256.HashData(data)) ||
                        envelope.GetProperty("payloadSha256").GetString() != Convert.ToHexString(SHA256.HashData(data)))
                        throw new InvalidDataException("Staged transfer validation failed.");
                }
                // Re-read with the same bounded grammar and semantic checks used by the game.
                var checkTransfer = PortableTransferReader.Parse(File.ReadAllBytes(stage));
                checkTransfer.RequireOwner(requestedOwner);
                if (checkTransfer.HasOwner != (owner != null) || checkTransfer.RequiredFeatures != db.RequiredDurableFeatures)
                    throw new InvalidDataException("Staged transfer scope differs from the requested copy.");
                File.Move(stage, full); // Same-directory atomic publication, never overwrite.
            }
            finally
            {
                if (stageCreated && File.Exists(stage)) File.Delete(stage);
            }
        }

        // A mounted hook may itself look like an ordinary nailed deck object.
        // Never flatten either endpoint, including one hidden behind a public child.
        private static bool IsPinned(ItemRecord item, WorldDatabase db) =>
            item.NativeWall.HasValue || item.NativeSocket != NativeSocketKind.None ||
            db.IsNativeLampSocketEndpoint(item.ItemId);

        private static bool IsWorldItem(ItemRecord item, WorldDatabase db, HashSet<Guid> ships, OwnerSelection owner = null)
        {
            ItemRecord current = item;
            for (int depth = 0; depth < 16; depth++)
            {
                if (current == null || IsPinned(current, db) || current.HolderPlayerId != Guid.Empty ||
                    SailwindCoop.Net.CoopGuideScrollPolicy.IsGuide(current.PrefabIndex, current.Amount) ||
                    PortableItemCatalog103.ItemType(current.PrefabIndex) == null ||
                    (owner == null && !PortableItemCatalog103.IsMissionGood(current.PrefabIndex)) ||
                    !string.IsNullOrEmpty(current.SceneKey) ||
                    (current.VesselId != Guid.Empty && !ships.Contains(current.VesselId))) return false;
                bool own = owner != null && owner.IsOurs(current);
                if (own ? !current.IsSold : current.AccessMode != ItemAccessMode.Public ||
                    current.OwnerPlayerId != Guid.Empty || current.OwnerCrewId != Guid.Empty || current.MissionIndex >= 0)
                    return false;
                switch (current.Placement)
                {
                    case ItemPlacementKind.WorldShore:
                        return current.ParentItemId == 0 && current.VesselId == Guid.Empty;
                    case ItemPlacementKind.VesselDeck:
                        return current.ParentItemId == 0 && ships.Contains(current.VesselId);
                    case ItemPlacementKind.Container:
                        if (current.ParentItemId == 0 || !db.Items.TryGetValue(current.ParentItemId, out var parent) ||
                            parent == null || !PortableItemCatalog103.IsCrate(parent.PrefabIndex) ||
                            parent.VesselId != current.VesselId) return false;
                        current = parent;
                        break;
                    default: return false;
                }
            }
            return false; // Cyclic/unsupported container chain is deliberately omitted.
        }
    }
}
