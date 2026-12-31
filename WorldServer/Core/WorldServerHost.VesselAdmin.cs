using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private readonly HashSet<Guid> _pendingRestoredVesselItems = new HashSet<Guid>();
        private readonly Dictionary<Guid, HashSet<uint>> _pendingRestoredItemIdsByVessel = new Dictionary<Guid, HashSet<uint>>();

        internal static List<string> GetWorldAdminCapabilities() => new List<string>
        {
            "vessels.v1",
            "vessels.detail",
            "vessels.refloat",
            "vessels.pier-berth",
            "vessels.teleport",
            "vessels.rescue-bundle",
            "vessels.purge.offline",
            "vessels.transfer",
            "vessels.cargo-choice",
            "vessels.table",
            "vessels.access",
            "attention.v1",
            "items.inspect",
            "items.nearby",
            "players.evacuate-vessel",
            "items.move",
            "items.delete.offline",
            "items.trash",
            "missions.v1",
            "sweep.preview",
            "batch.v1",
            "houses.v1",
            "players.evacuate",
            "players.move.with.vessel",
            "players.purge.offline",
            "dice.close",
            "checkpoint.sync",
        };

        internal static Row AdminError(string error) => new Row { ["error"] = error };
        private static string Field(Row r, string key) => r == null ? "" : SimpleJson.GetString(r, key, "");

        private static Dictionary<string, object> SubObj(Row r, string key)
            => r != null && r.TryGetValue(key, out object v) && v is Dictionary<string, object> d ? d : null;

        private static List<string> StringList(Row r, string key)
        {
            var list = new List<string>();
            if (r == null || !r.TryGetValue(key, out object v) || !(v is List<object> raw))
                return list;
            for (int i = 0; i < raw.Count; i++)
            {
                string s = Convert.ToString(raw[i])?.Trim();
                if (!string.IsNullOrEmpty(s)) list.Add(s);
            }
            return list;
        }

        private static bool IsBuiltInAdminEntity(string entity)
        {
            switch (entity)
            {
                case "vessel":
                case "item":
                case "sweep":
                case "batch":
                case "house":
                case "player":
                case "dice":
                case "attention":
                case "trash":
                case "mission":
                    return true;
                default:
                    return false;
            }
        }

        internal static Row OfflineVesselAdmin(string world, ServerConfig cfg, Row request)
        {
            if (string.Equals(Field(request, "entity").Trim(), "workbench", StringComparison.OrdinalIgnoreCase)) return AdminError("unsupported");
            if (!Directory.Exists(world)) return AdminError("missingWorld");
            string mode = Field(request, "mode");
            if (mode != "apply")
                return InspectWorldOfflineObject(world, cfg, "", request);
            using (var writer = new CheckpointWriter(world))
            {
                try { writer.AcquireWorldLock(); }
                catch (IOException) { return AdminError("locked"); }
                // A reader-only layout may be inspected or archived, but
                // legacy admin writes do not preserve its typed bond graph.
                if (CheckpointWriter.RequiresNativeSocketMutationFence(world))
                    return AdminError("nativeLampSocketsReadOnly");
                var read = InspectWorldOfflineObject(world, cfg, "", request);
                if (!read.ContainsKey("ready")) return read;
                using (var host = new WorldServerHost(world, new OfflineNoOpTransport(), cfg, writer, offlineMaintenanceMode: true, standardStandaloneWorlds: true))
                {
                    host._skipShutdownCheckpoint = true;
                    host.Database.ReadOfflineAdminCatalogs(world);
                    var result = DispatchBuiltInAdminRpc(host.Database, host, host.Config, request);
                    if (result.ContainsKey("applied")) host.WriteAndPruneCheckpoint();
                    return result;
                }
            }
        }

        private readonly Dictionary<string, Func<Row, Row>> _customPanelRpcHandlers =
            new Dictionary<string, Func<Row, Row>>(StringComparer.OrdinalIgnoreCase);

        internal void RegisterPanelRpcHandler(string actionName, Func<Row, Row> handler)
        {
            if (string.IsNullOrWhiteSpace(actionName) || handler == null) return;
            _customPanelRpcHandlers[actionName.Trim()] = handler;
        }

        internal void UnregisterPanelRpcHandler(string actionName)
        {
            if (string.IsNullOrWhiteSpace(actionName)) return;
            _customPanelRpcHandlers.Remove(actionName.Trim());
        }

        internal Row RunPanelRpc(Row request)
        {
            if (RequiresStorageRecovery) return AdminError("storageRecoveryRequired");
            if (IsDraining) return AdminError("busy");
            return Field(request, "mode").Trim().Equals("apply", StringComparison.OrdinalIgnoreCase)
                ? WithoutAdminHistory(() => RoutePanelRpc(request)) : RoutePanelRpc(request);
        }

        private Row RoutePanelRpc(Row request)
        {
            string mode = Field(request, "mode").Trim().ToLowerInvariant();
            string entity = Field(request, "entity").Trim().ToLowerInvariant();
            string action = Field(request, "action").Trim();

            // The dedicated local panel workbench never falls through to a generic
            // built-in mode, plugin or legacy command. It has no offline or game route.
            if (entity == "workbench")
            {
#if HEADLESS_SERVER
                return RunPanelWorkbench(request);
#else
                return AdminError("unsupported");
#endif
            }
#if HEADLESS_SERVER
            // A queued local panel request must never outlive a LAB proof loss,
            // including by choosing an older built-in or plugin route.
            if (!PanelRpcLabHealthy()) return AdminError("busy");
#endif
            // A1: Route built-in entities and modes BEFORE custom plugin RPC handlers so no plugin can shadow them.
            if (mode == "checkpoint")
                return DispatchBuiltInAdminRpc(Database, this, Config, request);

            if (!string.IsNullOrEmpty(entity))
            {
                if (IsBuiltInAdminEntity(entity))
                {
                    var result=DispatchBuiltInAdminRpc(Database, this, Config, request);
#if HEADLESS_SERVER
                    return AddPanelEntityTargets(result,entity,mode);
#else
                    return result;
#endif
                }
                return AdminError("unsupported");
            }

            if (!string.IsNullOrEmpty(action) &&
                !PanelExtensionService.IsReservedPanelRpcAction(action) &&
                _customPanelRpcHandlers.TryGetValue(action, out Func<Row, Row> custom))
            {
                try { return custom(request) ?? new Row { ["ok"] = true }; }
                catch (Exception ex) { return AdminError(ex.Message ?? "failed"); }
            }

            return DispatchBuiltInAdminRpc(Database, this, Config, request);
        }

        internal Row RunVesselAdmin(Row request)
            => RequiresStorageRecovery ? AdminError("storageRecoveryRequired") :
                IsDraining ? AdminError("busy") : DispatchBuiltInAdminRpc(Database, this, Config, request);

        internal static Row DispatchBuiltInAdminRpc(
            WorldDatabase db,
            WorldServerHost host,
            ServerConfig cfg,
            Row req,
            PortCatalogService portCatalogOverride = null,
            VesselCatalogService vesselCatalogOverride = null,
            ItemCatalogService itemCatalogOverride = null,
            bool skipAdminBaseline = false, List<Vector3> reservedPositions = null)
        {
            if (host?.History != null && Field(req, "mode").Trim().Equals("apply", StringComparison.OrdinalIgnoreCase))
                return host.WithoutAdminHistory(() => DispatchBuiltInAdminRpcCore(db, host, cfg, req, portCatalogOverride,
                    vesselCatalogOverride, itemCatalogOverride, skipAdminBaseline, reservedPositions));
            return DispatchBuiltInAdminRpcCore(db, host, cfg, req, portCatalogOverride,
                vesselCatalogOverride, itemCatalogOverride, skipAdminBaseline, reservedPositions);
        }

        private static Row DispatchBuiltInAdminRpcCore(WorldDatabase db, WorldServerHost host, ServerConfig cfg, Row req,
            PortCatalogService portCatalogOverride, VesselCatalogService vesselCatalogOverride,
            ItemCatalogService itemCatalogOverride, bool skipAdminBaseline, List<Vector3> reservedPositions)
        {
            if (db == null || req == null) return AdminError("invalid");
            string mode = Field(req, "mode").Trim().ToLowerInvariant();
            if (mode == "apply" && db.RequiresNativeLampSockets) return AdminError("nativeLampSocketsReadOnly");
            string entity = Field(req, "entity").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(entity)) entity = "vessel";

            if (mode == "checkpoint")
            {
                if (host == null || host._offlineMaintenanceMode) return AdminError("unsupported");
                host.WriteAndPruneCheckpoint();
                return new Row
                {
                    ["ok"] = true,
                    ["world"] = db.WorldId,
                    ["generation"] = host.Checkpoints != null ? host.Checkpoints.CurrentGeneration : 0,
                    ["lastOperationId"] = db.LastOperationId,
                };
            }

            if(mode=="operation"&&entity=="player"&&Field(req,"action")=="move.with.vessel")
                return PlayerMoveOperationStatus(db,host,req);

            if (mode == "operation")
            {
                string op = Field(req, "operationId");
                if (!Guid.TryParseExact(op, "N", out _)) return AdminError("operation");
                string prior = EconomyEngine.FindAdminReceipt(db, op);
                if (prior != null || AdminSpawnLedger.TryGet(db, Guid.ParseExact(op, "N"), out _))
                    return new Row { ["applied"] = true, ["operationId"] = op };
                return AdminError("unknown");
            }

            switch (entity)
            {
                case "vessel":
                    if (Field(req, "action").Trim().ToLowerInvariant() == "access" && (mode == "preview" || mode == "apply"))
                        return VesselAccessAdmin(db, host, cfg, req);
                    return VesselAdmin(db, host, req, portCatalogOverride, vesselCatalogOverride, skipAdminBaseline, reservedPositions: reservedPositions);
                case "item":
                    return ItemAdmin(db, host, req, portCatalogOverride, vesselCatalogOverride, itemCatalogOverride, skipAdminBaseline, cfgOverride: cfg);
                case "sweep":
                    return SweepAdmin(db, host, cfg, req, portCatalogOverride, vesselCatalogOverride, skipAdminBaseline);
                case "batch":
                    return BatchAdmin(db, host, cfg, req, portCatalogOverride, vesselCatalogOverride, itemCatalogOverride);
                case "house":
                    return HouseAdmin(db, host, req, vesselCatalogOverride, skipAdminBaseline);
                case "player":
                    return PlayerAdmin(db, host, req, portCatalogOverride, vesselCatalogOverride, skipAdminBaseline);
                case "dice":
                    return DiceAdmin(db, host, req);
                case "trash":
                    return ItemTrashAdmin(db, host, req, portCatalogOverride, vesselCatalogOverride, itemCatalogOverride);
                case "mission":
                    return MissionAdmin(db, host, cfg, req, portCatalogOverride, vesselCatalogOverride, itemCatalogOverride);
                case "attention":
                    return AttentionAdmin(db, host, cfg, req, portCatalogOverride, vesselCatalogOverride, itemCatalogOverride);
                default:
                    return AdminError("unsupported");
            }
        }

        private static bool HasAnchorage(PortCatalogService ports, int port)
            => ports?.HasAnySurveyedAnchorage(port) ?? VesselSpawnService.HasAnySurveyedAnchorage(port);

        private static bool HasPier(PortCatalogService ports, int port)
            => ports?.HasAnySurveyedBerth(port) ?? VesselSpawnService.HasAnySurveyedBerth(port);

        // Managed yaw construction also works in the dedicated math shim.
        private static Quaternion LevelYaw(double radians)
            => new Quaternion(0, (float)Math.Sin(radians / 2), 0, (float)Math.Cos(radians / 2));

        internal static Quaternion ExtractLevelYaw(Quaternion rot)
        {
            rot = WorldPortCatalog.NormalizeOrIdentity(rot);
            Vector3 forward = rot * Vector3.forward;
            forward.y = 0;
            if (forward.sqrMagnitude <= 1e-4f)
                forward = Vector3.Cross(rot * Vector3.right, Vector3.up);
            return forward.sqrMagnitude > 1e-4f ? LevelYaw(Math.Atan2(forward.x, forward.z)) : Quaternion.identity;
        }

        private static bool TryAdminPoint(Row target, string xKey, string zKey, out Vector3 point, double limit = float.MaxValue)
        {
            point = new Vector3(SimpleJson.GetFloat(target, xKey, float.NaN), -0.6f,
                SimpleJson.GetFloat(target, zKey, float.NaN));
            return IsFinite(point) &&
                   Math.Abs(Convert.ToDouble(target[xKey], System.Globalization.CultureInfo.InvariantCulture)) <= limit &&
                   Math.Abs(Convert.ToDouble(target[zKey], System.Globalization.CultureInfo.InvariantCulture)) <= limit;
        }

        private static string ComputeSha256Fingerprint(Row signature)
        {
            using (var hash = SHA256.Create())
                return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(SimpleJson.SerializeObject(signature, false))));
        }

        private static bool PendingTradeTouchesVessel(WorldDatabase db,Guid vesselId)
        {
            // Ordinary committed cargo is unaffected. Only if an optimistic trade is pending
            // do we compare the exact projection that adminBaseline will publish on disk.
            if(!db.Items.Values.Any(i=>i!=null && (i.UnpaidPurchase || i.BeforeSale!=null)))return false;
            WorldDatabase committed=db.CloneCommittedSnapshot();
            bool Attached(WorldDatabase source,ItemRecord i)=>i!=null && source.IsItemAttachedToVessel(i,vesselId);
            bool Mentions(ItemRecord i)=>i!=null && (i.VesselId==vesselId ||
                i.LastConfirmedKind==SupportAnchorKind.Vessel && i.LastConfirmedVesselId==vesselId);
            foreach(var pair in db.Items)
            {
                var live=pair.Value;
                if(live==null) continue;
                committed.Items.TryGetValue(pair.Key,out ItemRecord saved);
                bool liveAttached=Attached(db,live), savedAttached=Attached(committed,saved);
                if(liveAttached!=savedAttached)return true;
                if(live.UnpaidPurchase || live.BeforeSale!=null)
                {
                    if(liveAttached || savedAttached || Mentions(live) || Mentions(live.BeforeSale) ||
                        Attached(db,live.BeforeSale) || Attached(committed,live.BeforeSale))return true;
                }
                // Omission of an unpaid parent can release a committed child to its last
                // support even when the child itself has no pending wallet leg.
                if(saved!=null && (liveAttached || savedAttached || Mentions(live) || Mentions(saved)) &&
                    (live.ParentItemId!=saved.ParentItemId || live.Placement!=saved.Placement ||
                     live.VesselId!=saved.VesselId || live.HolderPlayerId!=saved.HolderPlayerId))return true;
            }
            return false;
        }

        private static Row ClimateStorm(WorldDatabase db, Vector3 pos)
        {
            if (!IsFinite(pos) || !db.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarClimate)) return null;
            ClimateStateMsg state;
            try { state = ClimateSaveBaseline.ForExport(db); }
            catch (Exception e) when (e is IOException || e is InvalidDataException || e is ArgumentException ||
                                      e is IndexOutOfRangeException) { return null; }
            if (state == null) return null;
            double lat = 36 + pos.z / 9000.0, lon = pos.x / 9000.0;
            double nearest = double.MaxValue;
            float radius = 0, nearestIntensity = 0, nearestMoisture = 0;
            float? localIntensity = null;
            float localMoisture = 0;
            foreach (var cell in state.Cells)
            {
                if (cell.Intensity >= 0 || cell.Radius < 0) continue;
                long age = (long)db.GameDay - cell.SpawnDay;
                if (cell.LifespanDays > 0 && (age < 0 || age > cell.LifespanDays)) continue;
                // Climate.PressureCell stores latitude first and advances by whole game days.
                if (cell.LifespanDays <= 0) age = 0;
                double dy = lat - cell.Origin.x - cell.Velocity.x * age;
                double dx = lon - cell.Origin.y - cell.Velocity.y * age;
                double distance = Math.Sqrt(dx * dx + dy * dy);
                if (distance < nearest)
                {
                    nearest = distance;
                    radius = cell.Radius;
                    nearestIntensity = cell.Intensity;
                    nearestMoisture = cell.MoistureDelta;
                }
                if (distance <= cell.Radius && (!localIntensity.HasValue || cell.Intensity < localIntensity))
                {
                    localIntensity = cell.Intensity;
                    localMoisture = cell.MoistureDelta;
                }
            }
            return nearest == double.MaxValue ? null : new Row
            {
                ["lat"] = lat, ["lon"] = lon, ["minIntensity"] = localIntensity ?? nearestIntensity,
                ["nearestDistanceDeg"] = nearest, ["nearestRadiusDeg"] = radius,
                ["moisture"] = localIntensity.HasValue ? localMoisture : nearestMoisture,
                ["covered"] = localIntensity.HasValue
            };
        }

        private static Row VesselAdmin(
            WorldDatabase db,
            WorldServerHost host,
            Row req,
            PortCatalogService portCatalogOverride = null,
            VesselCatalogService vesselCatalogOverride = null,
            bool skipAdminBaseline = false, bool previewRidersMayTravel = false, bool bundleStep = false,
            List<Vector3> reservedPositions = null)
        {
            PortCatalogService ports = host?.Ports ?? portCatalogOverride;
            VesselCatalogService vesselCatalog = host?.VesselCatalog ?? vesselCatalogOverride ?? VesselCatalogService.Default;
            bool isOffline = host == null || host._offlineMaintenanceMode;
            string mode = Field(req, "mode").Trim().ToLowerInvariant();
            string action = Field(req, "action").Trim().ToLowerInvariant();
            string note = Field(req, "note");
            if (action == "rescue_bundle" && (mode == "apply" || mode == "preview"))
            {
                if (skipAdminBaseline) return AdminError("unsupported");
                if (host == null) return VesselRescue(db, null, req, ports, vesselCatalog, mode);
                lock (host.WalTx.SyncRoot) return VesselRescue(db, host, req, ports, vesselCatalog, mode);
            }
            // Unloading is planned from item rows and committed before the hull, as a WAL record of its own.
            string cargoChoice = action == "trash" || action == "quarantine" || action == "purge"
                ? Field(SubObj(req, "target") ?? new Row(), "cargo") : "";
            if (cargoChoice != "" && cargoChoice != "with" && cargoChoice != "ashore") return AdminError("invalid");
            if (cargoChoice == "ashore" && host != null && !System.Threading.Monitor.IsEntered(host.WalTx.SyncRoot))
                lock (host.WalTx.SyncRoot)
                    return VesselAdmin(db, host, req, portCatalogOverride, vesselCatalogOverride, skipAdminBaseline, previewRidersMayTravel, bundleStep, reservedPositions);
            string op = Field(req, "operationId"), expected = Field(req, "fingerprint");
            if (mode == "apply")
            {
                if (!Guid.TryParseExact(op, "N", out _)) return AdminError("operation");
                string prior = EconomyEngine.FindAdminReceipt(db, op);
                if (prior != null)
                    return prior == expected ? new Row { ["world"] = db.WorldId, ["applied"] = true, ["operationId"] = op } : AdminError("conflict");
            }
            string Player(Guid pid) => db.Players.TryGetValue(pid, out var p) ? p.Name : "";
            object Coord(float f) => IsFinite(f) ? (object)f : null;
            bool IsRemote(Vector3 pos)
            {
                bool found = ports != null ? ports.FindNearestPort(pos, out _, out float distance)
                    : WorldPortCatalog.FindNearestPort(pos, out _, out distance);
                return !found || distance > 130000;
            }
            Row Summary(VesselRecord v) => new Row
            {
                ["id"] = v.VesselId.ToString("N"), ["boat"] = v.BoatIndex,
                ["name"] = v.CustomName ?? "", ["hull"] = vesselCatalog.DescribeHull(v.PrefabIndex), ["generation"] = v.Generation,
                ["owner"] = Player(v.OriginalOwnerPlayerId), ["ownerId"] = v.OriginalOwnerPlayerId.ToString("N"),
                ["crew"] = db.Crews.TryGetValue(v.OwnerCrewId, out var c) ? c.Name : "",
                ["crewId"] = v.OwnerCrewId.ToString("N"), ["storage"] = v.StorageKind, ["note"] = v.StorageNote,
                ["x"] = Coord(v.RealPos.x), ["y"] = Coord(v.RealPos.y), ["z"] = Coord(v.RealPos.z),
                ["damage"] = Coord(v.HullDamage), ["water"] = Coord(v.WaterLevel), ["moorings"] = v.Moorings.Count,
                ["outlier"] = !IsFinite(v.RealPos.x) || !IsFinite(v.RealPos.y) || !IsFinite(v.RealPos.z) ||
                    !IsFinite(v.Rot) || Math.Abs(v.RealPos.y) > 1000 || IsRemote(v.RealPos),
                ["clone"] = v.IsDynamicClone,
                ["starter"] = v.IsStarterVessel,
            };
            if (mode == "list")
            {
                string query = Field(req, "q").Trim();
                int offset = Math.Max(0, SimpleJson.GetInt(req, "offset", 0));
                int limit = Math.Max(1, Math.Min(50, SimpleJson.GetInt(req, "limit", 50)));
                int storage = SimpleJson.GetInt(req, "storage", -1);
                var itemCounts = CountAttachedItems(db);
                var sorted = SortVessels(db, host, Field(req, "sort").Trim().ToLowerInvariant(), itemCounts);
                if (sorted == null) return AdminError("invalid");
                var rows = new List<Row>();
                int count = 0;
                foreach (var v in sorted)
                {
                    if (storage >= 0 && storage != v.StorageKind) continue;
                    var row = Summary(v);
                    if (query.Length > 0 && !new[] { "id", "boat", "name", "hull", "owner", "ownerId", "crew", "crewId" }
                        .Any(k => Convert.ToString(row[k]).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)) continue;
                    if (count++ < offset || rows.Count >= limit) continue;
                    AddVesselTableFields(row, db, host, ports, v, itemCounts);
                    rows.Add(row);
                }
                return new Row
                {
                    ["rows"] = rows,
                    ["total"] = count,
                    ["world"] = db.WorldId,
                    ["capabilities"] = GetWorldAdminCapabilities(),
                    ["ports"] = (ports?.GetAllPorts() ?? WorldPortCatalog.Ports)
                        .Where(p => HasAnchorage(ports, p.PortIndex) || HasPier(ports, p.PortIndex))
                        .Select(p => new Row
                        {
                            ["id"] = p.PortIndex, ["name"] = p.Name,
                            ["hasAnchorage"] = HasAnchorage(ports, p.PortIndex), ["hasPier"] = HasPier(ports, p.PortIndex)
                        }).ToList(),
                    ["crews"] = db.Crews.Values.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Select(c => new Row
                    {
                        ["id"] = c.CrewId.ToString("N"),
                        ["name"] = c.Name ?? "",
                        ["members"] = c.MemberPlayerIds.Count,
                        ["isGlobal"] = c.IsGlobalSingleCrew,
                    }).ToList(),
                };
            }
            if (mode == "detail")
            {
                if (!Guid.TryParse(Field(req, "id"), out Guid detailId) || !db.Vessels.TryGetValue(detailId, out var detailVessel))
                    return AdminError("invalid");
                var detail = Summary(detailVessel);
                AddVesselTableFields(detail, db, host, ports, detailVessel, CountAttachedItems(db));
                detail["attachedItems"] = detail["items"];
                detail["generation"] = detailVessel.Generation;
                detail["prefabIndex"] = detailVessel.PrefabIndex;
                detail["activeYardVisit"] = detailVessel.ActiveYardVisitId != Guid.Empty;
                detail["hasLeftStarterHarbour"] = detailVessel.HasLeftStarterHarbour;
                detail["storedAtUtcMs"] = detailVessel.StoredAtUtcMs;
                Quaternion rot = WorldPortCatalog.NormalizeOrIdentity(detailVessel.Rot);
                detail["pitchDeg"] = -Math.Asin(Math.Max(-1, Math.Min(1, (rot * Vector3.forward).y))) * 180 / Math.PI;
                detail["rollDeg"] = Math.Atan2((rot * Vector3.right).y, (rot * Vector3.up).y) * 180 / Math.PI;
                detail["tiltDeg"] = VesselIncidentMonitor.Tilt(rot);
                detail["velY"] = Coord(detailVessel.LinearVel.y);
                detail["hasCustomRig"] = detailVessel.HasCustomRig;
                detail["sailCount"] = detailVessel.Sails?.Length ?? 0;
                var graph = ItemGraphAnalyzer.Build(db, ports, vesselCatalog, host?._liveMissionCargoItemIds, BuildOnlinePlayerSet(host));
                var nearby = graph.Nodes.Values.Where(n => IsLooseShore(n) && n.Item.ParentItemId == 0 &&
                    AdminDistance(n.RealPos, detailVessel.RealPos) <= 100).ToList();
                detail["nearbyLooseItemCount"] = nearby.Count;
                detail["underwaterItemCount"] = nearby.Count(IsUnderwater);
                detail["recentAlerts"] = host?.Incidents.Recent(detailVessel.BoatIndex) ?? new List<object>();
                detail["climateStorm"] = ClimateStorm(db, detailVessel.RealPos);
                return new Row { ["world"] = db.WorldId, ["vessel"] = detail };
            }
            if ((mode != "preview" && mode != "apply") || note.Length > 240 ||
                !Guid.TryParse(Field(req, "id"), out Guid id) || !db.Vessels.TryGetValue(id, out var vessel)) return AdminError("invalid");

            bool hide = action == "trash" || action == "quarantine";
            bool portMove = action == "restore" || action == "recover";
            bool move = portMove || action == "refloat" || action == "teleport";
            bool purge = action == "purge";
            bool transfer = action == "transfer";

            if (purge)
            {
                if (!isOffline) return AdminError("offlineOnly");
                if (!vessel.IsDynamicClone || vessel.StorageKind != 3)
                    return AdminError("transition");
            }
            else if (transfer)
            {
                if (vessel.IsStored) return AdminError("transition");
            }
            else if (!(action == "trash" && vessel.StorageKind != 3 ||
                  action == "quarantine" && vessel.StorageKind <= 1 ||
                  action == "restore" && vessel.IsStored ||
                  action == "refloat" || action == "teleport" ||
                  !vessel.IsStored && (action == "recover" || action == "level" || action == "repair" || action == "drain")))
            {
                return AdminError("transition");
            }

            var blocked = new List<string>();
            if (move && action != "restore" && vessel.IsStored) blocked.Add("transition");
            if (action == "refloat" && !IsReasonablePos(vessel.RealPos)) blocked.Add("pose");
            string quarantineBlock=AdminQuarantineVault.HullMutationBlock(db,vessel,action);
            if(quarantineBlock.Length!=0) blocked.Add(quarantineBlock);
            if(host!=null && !host._offlineMaintenanceMode && PendingTradeTouchesVessel(db,id))
                blocked.Add("pending_trade");
            var aboard = new List<string>();
            var offline = new List<string>();
            var facts = new List<string>();
            ushort boat = vessel.BoatIndex;
            if (!db.VesselByBoatIndex.TryGetValue(boat, out var mapped) || mapped != id ||
                db.Vessels.Values.Any(x => x.BoatIndex == boat && x.VesselId != id)) blocked.Add("index");
            if (!hide && !move && !purge && (!IsFinite(vessel.RealPos) || !IsFinite(vessel.Rot))) blocked.Add("pose");
            if (vessel.ActiveYardVisitId != Guid.Empty) blocked.Add("yard");
            if ((hide || transfer || purge) && RentalWal.IsLeased(db, id)) blocked.Add("activeRental");
            bool nativeFixtureBlocked = db.NativeLampSocketOwnership.HasVessel(id) ||
                                        (host != null && host.BlocksPendingNativeLampVessel(id));
            if (!nativeFixtureBlocked && (hide || move || purge))
            {
                foreach (var other in db.Vessels.Values)
                {
                    if (other == null || other.VesselId == id || other.Moorings == null) continue;
                    bool mooredToTarget = false;
                    for (int m = 0; m < other.Moorings.Count; m++)
                    {
                        var rope = other.Moorings[m];
                        if (rope != null && rope.IsVesselTarget && rope.TargetBoatIndex == boat)
                        {
                            mooredToTarget = true;
                            break;
                        }
                    }
                    if (mooredToTarget &&
                        (db.NativeLampSocketOwnership.HasVessel(other.VesselId) ||
                         (host != null && host.BlocksPendingNativeLampVessel(other.VesselId))))
                    {
                        nativeFixtureBlocked = true;
                        break;
                    }
                }
            }
            if (nativeFixtureBlocked) blocked.Add("nativeFixture");
            if (host != null && !host._offlineMaintenanceMode)
            {
                if (host.Handovers.HasActiveHandover(boat)) blocked.Add("handover");
                if (host.Dice.HasTableOn(boat)) blocked.Add("dice");
                foreach (var s in host._sessionsById.Values)
                    if (s.AboardBoatIndex == boat) aboard.Add(s.PlayerName);
            }
            foreach (var p in db.Players.Values)
            {
                if (!EconomyEngine.SupportsVessel(db, p, vessel, out bool conflict))
                {
                    if (conflict) blocked.Add("support");
                    continue;
                }
                if (host != null && !host._offlineMaintenanceMode && host._sessionsById.Values.Any(s => s.PlayerId == p.PlayerId)) aboard.Add(p.Name);
                else offline.Add(p.Name);
                facts.Add($"p{p.PlayerId}/{p.CrewId}/{p.SupportVesselId}/{p.SupportBoatIndex}");
            }
            if (aboard.Count != 0 && !(mode == "preview" && action == "recover" && previewRidersMayTravel)) blocked.Add("aboard");
            if (purge && offline.Count != 0) blocked.Add("offline");

            // A damaged crate may have lost its slot while the journal still lists its ID.
            var cargo = MissionCargo.TakenByOthers(db, Guid.Empty, -1);
            var belts = new HashSet<uint>(db.Players.Values.SelectMany(p => p.BeltItemIds ?? Array.Empty<uint>()));
            var items = new Dictionary<uint, int>();
            int foreign = 0, missions = 0;
            var visited = new HashSet<uint>();
            foreach (var item in db.Items.Values)
            {
                if (item.Placement == ItemPlacementKind.Tombstone) continue;
                var cur = item;
                bool related = false, bad = false, held = false;
                visited.Clear();
                while (true)
                {
                    related |= cur.VesselId == id;
                    if (!visited.Add(cur.ItemId) || visited.Count > 64 || cur.Placement == ItemPlacementKind.Tombstone)
                    { bad = true; break; }
                    if (cur.Placement == ItemPlacementKind.PlayerHand || cur.Placement == ItemPlacementKind.PlayerBelt || belts.Contains(cur.ItemId))
                    { held = true; break; }
                    if (cur.ParentItemId == 0) break;
                    if (!db.Items.TryGetValue(cur.ParentItemId, out cur)) { bad = true; break; }
                }
                if (held)
                {
                    if (related && cur.Placement != ItemPlacementKind.PlayerHand && cur.Placement != ItemPlacementKind.PlayerBelt)
                        blocked.Add("container");
                    continue;
                }
                if (bad || visited.Count > 8)
                {
                    if (related || item.LastConfirmedVesselId == id) blocked.Add("container");
                    continue;
                }
                bool validRoot = cur.Placement == ItemPlacementKind.WorldShore
                    ? cur.VesselId == Guid.Empty
                    : cur.Placement == ItemPlacementKind.VesselDeck
                        ? cur.VesselId != Guid.Empty && db.Vessels.ContainsKey(cur.VesselId)
                        : (cur.Placement == ItemPlacementKind.Container || cur.Placement == ItemPlacementKind.Fixture) &&
                          (cur.VesselId == Guid.Empty || db.Vessels.ContainsKey(cur.VesselId));
                if (!validRoot)
                {
                    if (related) blocked.Add("container");
                    continue;
                }
                if (cur.VesselId != id || cur.Placement == ItemPlacementKind.WorldShore)
                    continue;
                items.Add(item.ItemId, visited.Count);
                facts.Add($"i{item.ItemId}/{item.ParentItemId}/{item.LifecycleRevision}/{item.OwnerPlayerId}/{item.OwnerCrewId}/{item.AccessMode}");
                if (cargo.Contains(item.ItemId) || item.MissionIndex >= 0 || host?._liveMissionCargoItemIds.Contains(item.ItemId) == true) missions++;
                if ((item.OwnerPlayerId != Guid.Empty && item.OwnerPlayerId != vessel.OriginalOwnerPlayerId) ||
                    (item.OwnerCrewId != Guid.Empty && item.OwnerCrewId != vessel.OwnerCrewId) ||
                    (item.AccessMode == ItemAccessMode.Personal && item.OwnerPlayerId == Guid.Empty) ||
                    (item.AccessMode == ItemAccessMode.Crew && item.OwnerCrewId == Guid.Empty)) foreign++;
            }
            // Other people's and mission cargo needs an explicit choice. A purge cannot be undone,
            // so it never deletes the cargo of an active mission.
            if ((hide || purge) && cargoChoice == "" && foreign > 0) blocked.Add("foreign");
            if (purge && cargoChoice != "ashore" && items.Count > EconomyEngine.MaxAdminPurgeItems) blocked.Add("storage");
            if ((cargoChoice == "" && hide || cargoChoice != "ashore" && purge) && missions > 0) blocked.Add("mission");

            // Transfer target validation (Stage 5.3)
            Guid targetCrewId = Guid.Empty;
            Guid targetOwnerPlayerId = Guid.Empty;
            Guid fallbackVesselId = Guid.Empty; VesselRecord fallbackVessel = null;
            string targetCrewName = "";
            if (transfer)
            {
                Row targetObj = SubObj(req, "target");
                string rawCrewId = targetObj != null ? Field(targetObj, "crewId") : Field(req, "targetCrewId");
                string rawOwnerId = targetObj != null ? Field(targetObj, "ownerPlayerId") : Field(req, "targetOwnerPlayerId");
                if (!Guid.TryParse(rawCrewId, out targetCrewId) || !db.Crews.TryGetValue(targetCrewId, out CrewRecord dstCrew) || dstCrew == null)
                    blocked.Add("target_crew");
                else if (targetCrewId == vessel.OwnerCrewId)
                    blocked.Add("same_crew");
                else
                {
                    targetCrewName = dstCrew.Name ?? "";
                    if (!string.IsNullOrEmpty(rawOwnerId))
                    {
                        if (!Guid.TryParse(rawOwnerId, out targetOwnerPlayerId) || !dstCrew.MemberPlayerIds.Contains(targetOwnerPlayerId))
                            blocked.Add("target_owner");
                    }
                    else if (!dstCrew.UseSharedTreasury && dstCrew.MemberPlayerIds.Count == 1)
                    {
                        targetOwnerPlayerId = dstCrew.MemberPlayerIds[0];
                    }
                    if (vessel.OwnerCrewId != Guid.Empty && db.Crews.TryGetValue(vessel.OwnerCrewId, out CrewRecord srcCrew) && srcCrew != null)
                    {
                        foreach (Guid ovid in srcCrew.OwnedVesselIds)
                        {
                            if (ovid != id && db.Vessels.TryGetValue(ovid, out VesselRecord fb) && fb != null && !fb.IsStored &&
                                fb.OwnerCrewId==vessel.OwnerCrewId && db.VesselByBoatIndex.TryGetValue(fb.BoatIndex,out Guid mappedFallback) &&
                                mappedFallback==fb.VesselId)
                            {
                                fallbackVesselId = ovid; fallbackVessel=fb;
                                break;
                            }
                        }
                    }
                }
            }

            var target = SubObj(req, "target") ?? new Row();
            int portId = SimpleJson.GetInt(req, "port", SimpleJson.GetInt(target, "portId", -1));
            string placement = portMove ? SimpleJson.GetString(target, "placement", "anchorage") : "";
            string resolvedPlacement = placement, fallbackReason = "";
            int berthIndex = -1;
            ushort? conflictBoat = null;
            double? conflictDistance = null;
            Vector3 berth = Vector3.zero;
            Quaternion targetRot = Quaternion.identity;
            bool repair = SimpleJson.GetBool(target, "repair", action == "refloat");
            bool drain = (!bundleStep && action != "teleport") || SimpleJson.GetBool(target, "drain", true);
            bool sailsWarning = vessel.RopeLengths?.Any(length => length > 0.05f) == true;
            if (move)
            {
                float clearance = vesselCatalog.GetHullAnchorageClearance(vessel.PrefabIndex);
                if (action == "refloat")
                {
                    if (IsReasonablePos(vessel.RealPos)) berth = new Vector3(vessel.RealPos.x, -0.6f, vessel.RealPos.z);
                    targetRot = ExtractLevelYaw(vessel.Rot);
                }
                else if (action == "teleport")
                {
                    if (!TryAdminPoint(target, "x", "z", out berth, 300000)) return AdminError("invalid");
                    float yaw = SimpleJson.GetFloat(target, "yawDeg", float.NaN);
                    if (target.ContainsKey("yawDeg") && !IsFinite(yaw)) return AdminError("invalid");
                    targetRot = IsFinite(yaw) ? LevelYaw((yaw % 360) * Math.PI / 180) : ExtractLevelYaw(vessel.Rot);
                }
                else if (placement != "anchorage" && placement != "pier") return AdminError("invalid");
                else if (!(ports?.TryGetPort(portId, out _) ?? WorldPortCatalog.TryGetPort(portId, out _)))
                    blocked.Add("port");
                else
                {
                    Vector3? avoidShowcase = VesselSpawnService.TryGetUnownedStarterShowcasePos(db, portId, out var showcasePos)
                        ? (Vector3?)showcasePos
                        : null;
                    if (placement == "pier" && VesselSpawnService.TryFindFreePierBerthForAdmin(
                        db, portId, out var dock, out berthIndex, out fallbackReason, id, clearance, ports,
                        avoidShowcase, avoidShowcase.HasValue ? Math.Max(VesselSpawnService.PierBerthOccupancyRadius, 7.5f) : 0f,
                        vesselCatalog))
                    {
                        berth = dock.BoatPos;
                        targetRot = dock.BoatRot;
                    }
                    else if (VesselSpawnService.TryFindSurveyedAnchoragePose(db, portId, clearance, out berth,
                        out targetRot, avoidPos: avoidShowcase, excludeVesselId: id, portCatalog: ports, vesselCatalog: vesselCatalog))
                        resolvedPlacement = "anchorage";
                    else blocked.Add(placement == "pier" ? "no_free_berth" : "port_no_anchorage");
                }

                // A pier uses the surveyed berth radius. Open water uses both hull clearances.
                if (action == "teleport" || (resolvedPlacement == "anchorage" && HasAnchorage(ports, portId)))
                {
                    foreach (var other in db.Vessels.Values)
                    {
                        if (other.IsStored || other.VesselId == id) continue;
                        float required = Math.Max(clearance, vesselCatalog.GetHullAnchorageClearance(other.PrefabIndex));
                        float dx = other.RealPos.x - berth.x, dz = other.RealPos.z - berth.z;
                        if (dx * dx + dz * dz >= required * required || !IsFinite(other.RealPos)) continue;
                        blocked.Add("occupied");
                        conflictBoat = other.BoatIndex;
                        conflictDistance = Math.Sqrt(dx * dx + dz * dz);
                        break;
                    }
                }
            }
            bool last = hide && !vessel.AdminStored && !db.Vessels.Values.Any(x => x.VesselId != id && !x.AdminStored && x.OwnerCrewId == vessel.OwnerCrewId);
            var linked = new HashSet<VesselRecord>();
            int incoming = 0, outgoing = 0;
            if (hide || move || purge)
            {
                var writer = new NetDataWriter();
                foreach (var x in db.Vessels.Values)
                foreach (var m in x.Moorings)
                {
                    if (m == null || (x != vessel && !(m.IsVesselTarget && m.TargetBoatIndex == boat))) continue;
                    if (x == vessel) outgoing++;
                    else
                    {
                        incoming++;
                        if (linked.Add(x) && host != null && !host._offlineMaintenanceMode && host.Handovers.HasActiveHandover(x.BoatIndex))
                            blocked.Add("handover");
                    }
                    writer.Reset();
                    m.Write(writer);
                    facts.Add($"m{x.VesselId}/{x.Generation}/{Convert.ToBase64String(writer.Data, 0, writer.Length)}");
                }
            }
            if (purge && incoming > 0) blocked.Add("moorings");

            facts.Sort(StringComparer.Ordinal);
            Vector3 shore = db.DefaultSpawnPos;
            if (shore == Vector3.zero || !IsReasonablePos(shore))
            {
                int region = Math.Max(0, Math.Min(2, db.StartRegion));
                WorldDatabase.GetRegionStarterSpec(region, out _, out _, out _, out shore, out _, out _, out _, out _, out _, out _);
            }
            int cargoPortId = -1;
            string cargoPortName = "";
            var unload = new List<EconomyEngine.ShoreMove>();
            var unloadFacts = new List<string>();
            if (cargoChoice == "ashore" && items.Count != 0)
            {
                cargoPortId = NearestPierPort(ports, IsReasonablePos(vessel.RealPos) ? vessel.RealPos : shore);
                if (ports != null ? ports.TryGetPort(cargoPortId, out var cargoPort) : WorldPortCatalog.TryGetPort(cargoPortId, out cargoPort))
                    cargoPortName = cargoPort.Name;
                var graph = ItemGraphAnalyzer.Build(db, ports, vesselCatalog, host?._liveMissionCargoItemIds, BuildOnlinePlayerSet(host));
                // Ships of one batch share the pier. A blocked ship takes no place on it.
                var reserved = reservedPositions != null ? new List<Vector3>(reservedPositions) : new List<Vector3>();
                foreach (uint root in items.Where(i => i.Value == 1).Select(i => i.Key).OrderBy(i => i))
                {
                    var plan = ItemAdmin(db, host, new Row
                    {
                        ["mode"] = "preview", ["action"] = "move", ["id"] = root.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["target"] = new Row { ["kind"] = "port_pier", ["portId"] = cargoPortId, ["allBerths"] = true },
                    }, ports, vesselCatalog, reservedPositions: reserved, sharedGraph: graph, plannedAshore: unload);
                    if (plan.ContainsKey("error")) { blocked.Add(Field(plan, "error")); continue; }
                    blocked.AddRange((string[])plan["blocked"]);
                    unloadFacts.Add(Field(plan, "fingerprint"));
                }
            }
            int displacedOffline=0;
            if(transfer)
                displacedOffline=db.Players.Values.Count(p=>p!=null && p.SupportKind==SupportAnchorKind.Vessel &&
                    p.SupportVesselId==id && p.CrewId==vessel.OwnerCrewId);
            else if(hide) displacedOffline=offline.Count;
            var signature = new Row
            {
                ["world"] = db.WorldId, ["vessel"] = id.ToString("N"), ["generation"] = vessel.Generation,
                ["owner"] = vessel.OriginalOwnerPlayerId.ToString(), ["crew"] = vessel.OwnerCrewId.ToString(),
                ["boat"] = boat, ["state"] = vessel.StorageKind, ["last"] = last, ["action"] = action, ["note"] = note,
                ["port"] = portId, ["items"] = facts, ["shoreX"] = shore.x, ["shoreY"] = shore.y, ["shoreZ"] = shore.z,
                ["x"] = Math.Round(berth.x, 2), ["y"] = Math.Round(berth.y, 2), ["z"] = Math.Round(berth.z, 2),
                ["placement"] = placement, ["resolvedPlacement"] = resolvedPlacement, ["berthIndex"] = berthIndex,
                ["targetRot"] = new[] { targetRot.x, targetRot.y, targetRot.z, targetRot.w },
                ["repair"] = repair, ["drain"] = drain, ["sailsWarning"] = sailsWarning,
                ["fallbackVessel"] = fallbackVesselId.ToString("N"), ["fallbackGeneration"] = fallbackVessel?.Generation ?? 0,
                ["fallbackBoat"] = fallbackVessel?.BoatIndex ?? 0,
                ["fallbackLocalY"] = fallbackVessel == null ? 0f : 1.8f, ["displacedOffline"] = displacedOffline,
                ["targetCrew"] = targetCrewId.ToString("N"), ["targetOwner"] = targetOwnerPlayerId.ToString("N"),
                ["cargo"] = cargoChoice, ["unload"] = unloadFacts,
            };
            string fingerprint = ComputeSha256Fingerprint(signature);
            string expectedConfirm = purge ? ("PURGE " + boat) : (last ? boat.ToString() : "");
            if (mode == "preview" && blocked.Count == 0) reservedPositions?.AddRange(unload.Select(m => m.Pos));
            if (mode == "preview")
                return new Row
                {
                    ["world"] = db.WorldId,
                    ["vessel"] = Summary(vessel),
                    ["blocked"] = blocked.Distinct().ToArray(),
                    ["portName"] = (ports != null ? ports.TryGetPort(portId, out var selectedPort) : WorldPortCatalog.TryGetPort(portId, out selectedPort)) ? selectedPort.Name : "—",
                    ["targetCrewName"] = targetCrewName, ["targetOwnerPlayerId"] = targetOwnerPlayerId.ToString("N"),
                    ["fallbackVesselId"] = fallbackVesselId.ToString("N"), ["fallbackBoat"] = fallbackVessel?.BoatIndex ?? 0,
                    ["fallbackShoreX"] = shore.x, ["fallbackShoreY"] = shore.y, ["fallbackShoreZ"] = shore.z,
                    ["displacedOffline"] = displacedOffline,
                    ["incomingMoorings"] = incoming,
                    ["outgoingMoorings"] = outgoing,
                    ["items"] = items.Count,
                    ["foreign"] = foreign,
                    ["missions"] = missions,
                    ["cargo"] = cargoChoice, ["cargoPortId"] = cargoPortId, ["cargoPortName"] = cargoPortName,
                    ["last"] = last,
                    ["requiresBackup"] = purge,
                    ["offlineOnly"] = purge,
                    ["confirmText"] = expectedConfirm,
                    ["aboard"] = aboard.Distinct().ToArray(),
                    ["placement"] = placement, ["resolvedPlacement"] = resolvedPlacement,
                    ["fallbackReason"] = fallbackReason, ["berthIndex"] = berthIndex, ["sailsWarning"] = sailsWarning,
                    ["targetX"] = berth.x, ["targetY"] = berth.y, ["targetZ"] = berth.z,
                    ["targetPos"] = new[] { berth.x, berth.y, berth.z }, ["targetRot"] = signature["targetRot"],
                    ["repair"] = repair, ["drain"] = drain,
                    ["conflictBoatIndex"] = conflictBoat, ["conflictDistanceMeters"] = conflictDistance,
                    ["berthX"] = berth.x, ["berthY"] = berth.y, ["berthZ"] = berth.z,
                    ["offline"] = offline,
                    ["fingerprint"] = fingerprint,
                };
            string providedConfirm = Field(req, "confirm").Trim();
            if (blocked.Count > 0 || fingerprint != expected) return AdminError("conflict");
            // A previous attempt can have committed its unload but not the hull change.
            // Never reuse its receipt for cargo added to that hull since then.
            if (unload.Count > 0 && EconomyEngine.FindAdminReceipt(db, DeriveSubOperationId(op, 0)) != null)
                return AdminError("conflict");
            if (purge)
            {
                if (!string.Equals(providedConfirm, "PURGE " + boat, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(providedConfirm, boat.ToString(), StringComparison.Ordinal))
                    return AdminError("conflict");
                if (string.IsNullOrWhiteSpace(Field(req, "backupId")))
                    return AdminError("backupRequired");
            }
            else if (last && providedConfirm != boat.ToString())
            {
                return AdminError("conflict");
            }
            if (host == null) return new Row { ["ready"] = true };

            long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // Cargo goes first: an interrupted operation leaves it on the pier and the hull in place.
            void Unload()
            {
                if (unload.Count == 0) return;
                host.Economy.CommitAdminItemsAshore(DeriveSubOperationId(op, 0), fingerprint, nowUtcMs, unload);
                host.ReleaseHooks(unload.SelectMany(m => m.Subtree).ToList());
                foreach (var move in unload) host.RespawnItems(move.Subtree, null, move.Pos, removeOldFirst: true);
            }
            if (purge)
            {
                Unload();
                var itemList = cargoChoice == "ashore" ? new List<uint>() : items.Keys.OrderBy(k => k).ToList();
                host.Economy.CommitAdminVesselPurge(op, fingerprint, nowUtcMs, id, boat, itemList);
                for (int i = 0; i < itemList.Count; i++) host._liveMissionCargoItemIds.Remove(itemList[i]);
                host.ModApi?.PruneOrphanedState(db);
                host.ModCompat?.PruneDeletedEntities(boat, itemList, id);
                return new Row
                {
                    ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId,
                    ["boat"] = boat, ["items"] = itemList.Count, ["purged"] = true,
                };
            }

            if (transfer)
            {
                if (!skipAdminBaseline && !host._offlineMaintenanceMode)
                    host.WriteAndPruneCheckpoint(adminBaseline: true);
                host.Economy.CommitAdminVesselTransfer(op, fingerprint, nowUtcMs, id, targetCrewId, targetOwnerPlayerId, vessel.OwnerCrewId, fallbackVesselId, shore);
                if (host._sessionsById.Count != 0)
                {
                    host.BroadcastCrewRosterToAllPlaying();
                    host.PublishVesselLifecycleEvent("transferred", vessel);
                }
                return new Row
                {
                    ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId,
                    ["boat"] = boat, ["targetCrewId"] = targetCrewId.ToString("N"), ["targetCrewName"] = targetCrewName,
                };
            }

            // Live movement and container transfers are not journalled. Persist the exact
            // validated graph before the WAL can refer to it, even if the process dies immediately.
            if (!skipAdminBaseline)
                host.WriteAndPruneCheckpoint(adminBaseline: true);
            Unload();
            if (move)
            {
                var flags = AdminRelocationFlags(resolvedPlacement, drain, repair);
                if (action == "restore") flags |= AdminVesselV2Flags.ClearStored;
                host.Economy.CommitAdminVesselV2(vessel, action, op, fingerprint, note, berth, targetRot, flags, nowUtcMs);
            }
            else host.Economy.CommitAdminVessel(vessel, action, op, fingerprint, note, berth, shore, nowUtcMs);
            if (host._sessionsById.Count != 0)
                foreach (var source in linked)
                {
                    if (source.IsStored) continue;
                    host.PublishItemUpdate(new VesselLifecycleStateMsg
                    {
                        Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone, ErrorReason = "admin-moorings",
                        BoatIndex = source.BoatIndex, VesselId = source.VesselId, OwnerCrewId = source.OwnerCrewId,
                        Manifest = host.BuildVesselManifest(source)
                    });
                }
            // Unloaded items were already moved for the players and must not vanish with the hull.
            host.NotifyAdminVessel(vessel, cargoChoice == "ashore" ? new List<uint>() :
                items.OrderBy(i => i.Value).ThenBy(i => i.Key).Select(i => i.Key).ToList(), action, portMove ? portId : -1);
            return new Row
            {
                ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId, ["port"] = portId,
                ["items"] = items.Count, ["offline"] = offline.Count, ["incomingMoorings"] = incoming, ["outgoingMoorings"] = outgoing,
            };
        }

        // Both WAL writers must use the resolved placement, including pier-to-anchorage fallback.
        private static AdminVesselV2Flags AdminRelocationFlags(string resolvedPlacement, bool drain, bool repair)
        {
            var flags = AdminVesselV2Flags.SetPos | AdminVesselV2Flags.SetRot | AdminVesselV2Flags.ZeroVelocity |
                AdminVesselV2Flags.ClearMoorings | AdminVesselV2Flags.ResetBubble;
            flags |= resolvedPlacement == "pier"
                ? AdminVesselV2Flags.ClearAnchor | AdminVesselV2Flags.InitialDockMooring
                : AdminVesselV2Flags.SetAnchor;
            if (drain) flags |= AdminVesselV2Flags.Drain;
            if (repair) flags |= AdminVesselV2Flags.Repair;
            return flags;
        }

        private void NotifyAdminVessel(VesselRecord v, List<uint> items, string action, int portId = -1)
        {
            if (!v.IsStored) ObserveIncident(v);
            if (_sessionsById.Count == 0) return;
            bool maintenance = action == "repair" || action == "drain" || action == "level";
            if (!maintenance)
            {
                InvalidateRefitLeasesForBoat(v.BoatIndex);
                ResetVesselPoseHead(v.BoatIndex);
                Handovers.CancelBoat(v.BoatIndex);
                Clusterer.ResetVesselBubbleAffinity(v.BoatIndex);
                foreach (var bubble in Clusterer.CurrentBubbles.Values) bubble.SimulatedBoatIndices.Remove(v.BoatIndex);
                v.SuppressPoseUpdatesUntilLogicMs = CurrentLogicMs() + 3000;
            }
            var notice = new VesselLifecycleStateMsg
            {
                Kind = v.IsStored ? VesselLifecycleStateMsg.KindRemovedSoldVessel :
                    action == "restore" || maintenance ? VesselLifecycleStateMsg.KindSpawnedPurchasedClone : VesselLifecycleStateMsg.KindRecoveredVesselTeleport,
                Succeeded = true, BoatIndex = v.BoatIndex, VesselId = v.VesselId, OwnerCrewId = v.OwnerCrewId,
                RecoveryFlags = !v.IsStored && !maintenance && v.NeedsInitialDockMooring
                    ? VesselLifecycleStateMsg.RecoveryFlagUsedPierBerth
                    : VesselLifecycleStateMsg.RecoveryFlagNone,
                DestinationPortIndex = !v.IsStored && !maintenance && portId >= 0 && portId <= short.MaxValue
                    ? (short)portId
                    : (short)-1,
                ErrorReason = v.IsStored ? "stored" : action == "restore" ? "restored" : maintenance ? "admin-" + action : "",
                RealPos = v.IsStored ? Vector3.zero : v.RealPos, Rot = v.IsStored ? Quaternion.identity : v.Rot
            };
            if (!v.IsStored)
            {
                notice.Manifest = BuildVesselManifest(v);
                if (action != "restore")
                {
                    foreach (var peer in new List<WorldClientSession>(_sessionsById.Values))
                    {
                        if (peer.Stage == PeerJoinStage.Playing || peer.Stage == PeerJoinStage.WaitingCatchUpAck)
                            SendManifestItemOwnerships(peer, enqueueIfLoading: false, notice.Manifest);
                        else if (peer.Stage == PeerJoinStage.LoadingBootstrap)
                            SendManifestItemOwnerships(peer, enqueueIfLoading: true, notice.Manifest);
                    }
                }
            }
            PublishItemUpdate(notice);
            if (v.IsStored)
            {
                _pendingRestoredVesselItems.Remove(v.VesselId);
                _pendingRestoredItemIdsByVessel.Remove(v.VesselId);
                for (int i = items.Count - 1; i >= 0; i--)
                    PublishItemUpdate(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)items[i] });
            }
            else if (action == "restore")
            {
                // Defer nested item snapshots until a bubble actually wakes the hull so far-away
                // clients cannot later resurrect items consumed or moved in another bubble.
                _pendingRestoredVesselItems.Add(v.VesselId);
            }
            if (!maintenance)
            {
                StepClustering(CurrentLogicMs(), forceRun: true);
                BroadcastCrewRosterToAllPlaying();
                string lifecycleKind = v.IsStored ? "stored" : (action == "restore" ? "restored" : (action == "recover" ? "recovered" : action));
                PublishVesselLifecycleEvent(lifecycleKind, v);
            }
        }

        private void QueueTargetedRestoredVesselItems(Guid vesselId, IList<uint> itemIds)
        {
            if (vesselId == Guid.Empty || itemIds == null || itemIds.Count == 0) return;
            if (!_pendingRestoredItemIdsByVessel.TryGetValue(vesselId, out HashSet<uint> set))
            {
                set = new HashSet<uint>();
                _pendingRestoredItemIdsByVessel[vesselId] = set;
            }
            for (int i = 0; i < itemIds.Count; i++) set.Add(itemIds[i]);
        }

        private void FlushPendingRestoredVesselItems()
        {
            if (_pendingRestoredVesselItems.Count == 0 && _pendingRestoredItemIdsByVessel.Count == 0) return;
            if (_sessionsById.Count == 0)
            {
                _pendingRestoredVesselItems.Clear();
                _pendingRestoredItemIdsByVessel.Clear();
                return;
            }
            List<Guid> completed = null;
            foreach (Guid vesselId in _pendingRestoredVesselItems)
            {
                if (!Database.Vessels.TryGetValue(vesselId, out VesselRecord v) || v == null || v.IsStored)
                {
                    (completed ?? (completed = new List<Guid>())).Add(vesselId);
                    continue;
                }
                if (v.AssignedBubbleId == 0u ||
                    !Clusterer.CurrentBubbles.TryGetValue(v.AssignedBubbleId, out ActiveBubble bubble) ||
                    bubble == null || !bubble.SimulatedBoatIndices.Contains(v.BoatIndex))
                    continue;

                var recipients = CollectBubbleRecipients(bubble);
                if (recipients.Count == 0) continue;

                var ordered = CollectRestoredVesselItemsParentFirst(Database, vesselId);
                SendRestoredItemSnapshots(v, ordered, recipients);
                (completed ?? (completed = new List<Guid>())).Add(vesselId);
            }
            if (completed != null)
            {
                for (int i = 0; i < completed.Count; i++)
                {
                    _pendingRestoredVesselItems.Remove(completed[i]);
                    _pendingRestoredItemIdsByVessel.Remove(completed[i]);
                }
            }

            if (_pendingRestoredItemIdsByVessel.Count > 0)
            {
                List<Guid> targetedDone = null;
                foreach (var kv in _pendingRestoredItemIdsByVessel)
                {
                    Guid vesselId = kv.Key;
                    if (!Database.Vessels.TryGetValue(vesselId, out VesselRecord v) || v == null || v.IsStored)
                    {
                        (targetedDone ?? (targetedDone = new List<Guid>())).Add(vesselId);
                        continue;
                    }
                    if (v.AssignedBubbleId == 0u ||
                        !Clusterer.CurrentBubbles.TryGetValue(v.AssignedBubbleId, out ActiveBubble bubble) ||
                        bubble == null || !bubble.SimulatedBoatIndices.Contains(v.BoatIndex))
                        continue;

                    var recipients = CollectBubbleRecipients(bubble);
                    if (recipients.Count == 0) continue;

                    var allOrdered = CollectRestoredVesselItemsParentFirst(Database, vesselId);
                    var filtered = new List<uint>();
                    for (int i = 0; i < allOrdered.Count; i++)
                    {
                        if (kv.Value.Contains(allOrdered[i]))
                            filtered.Add(allOrdered[i]);
                    }
                    if (filtered.Count > 0)
                        SendRestoredItemSnapshots(v, filtered, recipients);
                    (targetedDone ?? (targetedDone = new List<Guid>())).Add(vesselId);
                }
                if (targetedDone != null)
                {
                    for (int i = 0; i < targetedDone.Count; i++)
                        _pendingRestoredItemIdsByVessel.Remove(targetedDone[i]);
                }
            }
        }

        private List<WorldClientSession> CollectBubbleRecipients(ActiveBubble bubble)
        {
            var recipients = new List<WorldClientSession>();
            foreach (uint netId in bubble.MemberNetIds)
                if (_sessionsByNetId.TryGetValue(netId, out WorldClientSession peer) && peer != null)
                    recipients.Add(peer);
            return recipients;
        }

        private void SendRestoredItemSnapshots(VesselRecord v, List<uint> ordered, List<WorldClientSession> recipients)
        {
            // DeckItems is capped and cannot represent crate membership. Direct server
            // snapshots use body-local poses, in parent-first order on the lifecycle channel.
            foreach (uint itemId in ordered)
            {
                if (!Database.Items.TryGetValue(itemId, out ItemRecord item) || item == null || item.Placement == ItemPlacementKind.Tombstone)
                    continue;
                var spawn = BuildDirectItemSpawnMsg(item, v);
                var ownership = BuildOwnershipMessage(item);
                for (int r = 0; r < recipients.Count; r++)
                {
                    WorldClientSession peer = recipients[r];
                    if (!_sessionsById.ContainsKey(peer.SessionId)) continue;
                    SendItemMessageToPeer(peer, spawn, ownership);
                }
            }
        }

        private SpawnObjectMsg BuildDirectItemSpawnMsg(ItemRecord item, VesselRecord vessel)
        {
            bool onBoat = vessel != null;
            var msg = new SpawnObjectMsg
            {
                Kind = (byte)NetObjKind.Item,
                IsSnapshot = true,
                IsBaselineItem = true,
                InstanceId = unchecked((int)item.ItemId),
                PrefabIndex = item.PrefabIndex,
                Revision = item.ItemRevision,
                Frame = onBoat ? CoordFrame.Boat : CoordFrame.World,
                BoatIndex = onBoat ? vessel.BoatIndex : (ushort)0,
                Pos = item.LocalPos,
                Rot = item.LocalRot,
                CrateId = unchecked((int)item.ParentItemId),
                Attached = item.Placement == ItemPlacementKind.Fixture,
                CargoPort = TryExtractCargoInventorySlot(item.SceneKey, out int slot) && slot >= 100 ? slot - 100 : -1,
                MissionIndex = LegacyMissionCargoFence.ProjectSlot(Database, item),
                Sold = item.IsSold,
                Nailed = item.Nailed,
                Health = item.Health,
                Amount = item.Amount,
                Extras = item.ExtraValues ?? Array.Empty<float>(),
            };
            if (ModCompat != null && ModCompat.TryGetCompatItemDetails(item.ItemId, out string hammock, out byte ovenDoor))
            {
                if (hammock != null) msg.Details.Hammock = hammock;
                if (ovenDoor != 0) msg.Details.OvenDoor = ovenDoor;
            }
            return msg;
        }

        private static List<uint> CollectRestoredVesselItemsParentFirst(WorldDatabase db, Guid vesselId)
        {
            var items = new Dictionary<uint, int>();
            var visited = new HashSet<uint>();
            foreach (var item in db.Items.Values)
            {
                if (item == null || item.Placement == ItemPlacementKind.Tombstone) continue;
                var cur = item;
                bool skip = false;
                visited.Clear();
                while (true)
                {
                    if (!visited.Add(cur.ItemId) || visited.Count > 8 ||
                        cur.Placement == ItemPlacementKind.Tombstone ||
                        cur.Placement == ItemPlacementKind.PlayerHand ||
                        cur.Placement == ItemPlacementKind.PlayerBelt)
                    { skip = true; break; }
                    if (cur.ParentItemId == 0u) break;
                    if (!db.Items.TryGetValue(cur.ParentItemId, out cur) || cur == null) { skip = true; break; }
                }
                if (skip || cur.Placement == ItemPlacementKind.WorldShore || cur.VesselId != vesselId) continue;
                items[item.ItemId] = visited.Count;
            }
            return items.OrderBy(i => i.Value).ThenBy(i => i.Key).Select(i => i.Key).ToList();
        }
    }
}
