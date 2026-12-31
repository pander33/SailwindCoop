using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private static int NearestPierPort(PortCatalogService ports, Vector3 from)
            => (ports?.GetAllPorts() ?? WorldPortCatalog.Ports).Where(p => HasPier(ports, p.PortIndex))
                .OrderBy(p => AdminDistance(from, new Vector3(p.X, 0, p.Z))).ThenBy(p => p.PortIndex)
                .Select(p => p.PortIndex).DefaultIfEmpty(-1).First();

        // Called with the WAL writer lock, or against an offline inspection snapshot.
        private static Row VesselRescue(WorldDatabase db, WorldServerHost host, Row request,
            PortCatalogService ports, VesselCatalogService vessels, string mode)
        {
            string op = Field(request, "operationId"), expected = Field(request, "fingerprint");
            if (mode == "apply")
            {
                if (!Guid.TryParseExact(op, "N", out _)) return AdminError("operation");
                string prior = EconomyEngine.FindAdminReceipt(db, op);
                if (prior != null)
                    return prior == expected ? new Row { ["world"] = db.WorldId, ["applied"] = true,
                        ["operationId"] = op, ["idempotent"] = true } : AdminError("conflict");
            }

            var target = SubObj(request, "target");
            if (target == null || !Guid.TryParse(Field(request, "id"), out Guid id) ||
                !db.Vessels.TryGetValue(id, out var vessel)) return AdminError("invalid");
            string action = Field(target, "mode") switch
            {
                "refloat" => "refloat", "port" => "recover", "point" => "teleport", _ => ""
            };
            bool crew = SimpleJson.GetBool(target, "includeOfflineCrew", false);
            bool cargo = SimpleJson.GetBool(target, "includeNearbyItems", false);
            string crewDest = SimpleJson.GetString(target, "crewDestination", "deck");
            string itemDest = SimpleJson.GetString(target, "itemDestination", "deck");
            if (action == "" || (crewDest != "pier" && crewDest != "deck") ||
                (itemDest != "pier" && itemDest != "deck")) return AdminError("invalid");
            int portId = SimpleJson.GetInt(target, "portId", -1);
            var vesselRequest = new Row(request)
            {
                ["action"] = action, ["mode"] = "preview", ["port"] = portId
            };
            var vesselPlan = VesselAdmin(db, host, vesselRequest, ports, vessels, skipAdminBaseline: true, bundleStep: true);
            if (vesselPlan.ContainsKey("error")) return vesselPlan;
            var blocked = new List<string>((string[])vesselPlan["blocked"]);
            var warnings = new List<string>();
            if ((bool)vesselPlan["sailsWarning"]) warnings.Add("sails");
            if (Field(vesselPlan, "fallbackReason").Length != 0) warnings.Add(Field(vesselPlan, "fallbackReason"));

            PortCatalogEntry port = default;
            Vector3 dock = default;
            if ((crew && crewDest == "pier") || (cargo && itemDest == "pier"))
            {
                if (portId < 0 && action != "recover")
                {
                    // In-place and map rescues may not specify a port. Use the nearest surveyed pier to the destination.
                    var dest = new Vector3((float)vesselPlan["targetX"], 0, (float)vesselPlan["targetZ"]);
                    portId = NearestPierPort(ports, dest);
                }
                if (!HasPier(ports, portId) ||
                    !(ports != null ? ports.TryGetPort(portId, out port) : WorldPortCatalog.TryGetPort(portId, out port)))
                    blocked.Add("port");
                else dock = ResolvePortPierDropPos(ports, port);
            }

            var players = new List<Row>();
            var items = new List<Row>();
            var steps = new List<Action<string, long>>();
            var online = BuildOnlinePlayerSet(host);
            if (crew)
            {
                foreach (var player in db.Players.Values.OrderBy(p => p.PlayerId))
                {
                    if (online?.Contains(player.PlayerId) == true || !RescueCrewMember(player, vessel)) continue;
                    bool aboard = player.SupportKind == SupportAnchorKind.Vessel && player.SupportVesselId == id;
                    if (!aboard && (!TryPlayerRealPos(db, host, player, out var source) ||
                        !(AdminDistance(source, vessel.RealPos) <= 500))) continue;

                    Vector3 pos = dock;
                    Quaternion rot = Quaternion.identity;
                    if (crewDest == "deck")
                    {
                        if (!TryEvacuationPose(player, vessel, out pos, out rot)) blocked.Add("unsupported_deck_frame");
                        if (!(bool)vesselPlan["drain"] && vessel.WaterLevel >= .95f) blocked.Add("vessel_sunk");
                    }
                    var row = new Row
                    {
                        ["id"] = player.PlayerId.ToString("N"), ["name"] = player.Name, ["destination"] = crewDest,
                        ["sourceKind"] = (byte)player.SupportKind, ["sourceVessel"] = player.SupportVesselId.ToString("N"),
                        ["crewId"] = player.CrewId.ToString("N"), ["portId"] = crewDest == "pier" ? portId : -1,
                        ["targetX"] = pos.x, ["targetY"] = pos.y, ["targetZ"] = pos.z,
                        ["rotation"] = new[] { rot.x, rot.y, rot.z, rot.w }
                    };
                    players.Add(row);
                    string playerFingerprint = ComputeSha256Fingerprint(row);
                    if (crewDest == "deck")
                        steps.Add((key, now) => host.Economy.CommitAdminPlayerEvacuateToVessel(key, playerFingerprint,
                            now, player.PlayerId, id, vessel.BoatIndex, pos, rot));
                    else
                    {
                        string scene = port.Region == 1 ? "Emerald" : port.Region == 2 ? "Aestrin" : "AlAnkh";
                        steps.Add((key, now) => host.Economy.CommitAdminPlayerEvacuate(key, playerFingerprint,
                            now, player.PlayerId, (short)portId, scene, pos));
                    }
                }
            }

            float radius = AdminRadius(target, "itemRadiusMeters");
            var itemIds = new List<string>();
            bool truncated = false;
            if (cargo)
            {
                HashSet<uint> selection = null;
                if (target.TryGetValue("itemIds", out var raw) && raw != null)
                {
                    if (!(raw is System.Collections.IEnumerable sequence) || raw is string) return AdminError("invalid");
                    selection = new HashSet<uint>();
                    foreach (object value in sequence)
                    {
                        if (!uint.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.None,
                            CultureInfo.InvariantCulture, out uint itemId) || itemId == 0 || !selection.Add(itemId))
                            return AdminError("invalid");
                        if (selection.Count > MaxBatchItems) return AdminError("batchLimit");
                    }
                }

                var graph = ItemGraphAnalyzer.Build(db, ports, vessels, host?._liveMissionCargoItemIds, online);
                var nearby = graph.Nodes.Values.Where(n => IsLooseShore(n) && n.Item.ParentItemId == 0 &&
                    n.Item.Placement == ItemPlacementKind.WorldShore && AdminDistance(n.RealPos, vessel.RealPos) <= radius)
                    .OrderBy(n => AdminDistance(n.RealPos, vessel.RealPos)).ThenBy(n => n.ItemId);
                var reserved = new List<Vector3>();
                var itemTarget = new Row { ["kind"] = itemDest == "pier" ? "port_pier" : "vessel_deck",
                    ["vesselId"] = id.ToString("N"), ["portId"] = portId };
                foreach (var node in nearby)
                {
                    if (selection != null && !selection.Contains(node.ItemId)) continue;
                    if (itemIds.Count == MaxBatchItems) { truncated = true; break; }
                    string itemId = node.ItemId.ToString(CultureInfo.InvariantCulture);
                    itemIds.Add(itemId);
                    var sub = new Row { ["mode"] = "preview", ["action"] = "move", ["id"] = itemId,
                        ["target"] = itemTarget, ["note"] = Field(request, "note") };
                    // Capture the validated slot and ordered subtree now. The boat's generation
                    // will change before cargo commits, so do not re-plan from a half-moved world.
                    var plan = ItemAdmin(db, host, sub, ports, vessels, reservedPositions: reserved,
                        sharedGraph: graph, plannedMoves: steps);
                    if (plan.ContainsKey("error")) { blocked.Add(Field(plan, "error")); continue; }
                    blocked.AddRange((string[])plan["blocked"]);
                    if (Field(plan, "layoutWarning").Length > 0) warnings.Add(Field(plan, "layoutWarning"));
                    if (graph.CollectSubtreeParentFirst(node.ItemId, out _, out _, out _).Any(k =>
                        db.Items[k].UnpaidPurchase || db.Items[k].BeforeSale != null)) blocked.Add("pending_trade");
                    items.Add(new Row
                    {
                        ["id"] = itemId, ["name"] = ((Row)plan["item"])["name"], ["childCount"] = node.DirectChildCount,
                        ["distanceMeters"] = AdminDistance(node.RealPos, vessel.RealPos), ["underwater"] = IsUnderwater(node),
                        ["x"] = node.RealPos.x, ["y"] = node.RealPos.y, ["z"] = node.RealPos.z,
                        ["destination"] = itemDest, ["targetX"] = plan["targetX"], ["targetY"] = plan["targetY"],
                        ["targetZ"] = plan["targetZ"], ["fingerprint"] = plan["fingerprint"]
                    });
                }
                if (selection != null && selection.Count != itemIds.Count) blocked.Add("item_selection");
            }

            var signature = new Row
            {
                ["action"] = "rescue_bundle", ["vessel"] = vesselPlan["fingerprint"], ["portId"] = portId,
                ["crew"] = crew, ["crewDestination"] = crewDest, ["players"] = players,
                ["cargo"] = cargo, ["itemDestination"] = itemDest, ["radius"] = radius, ["items"] = items
            };
            string fingerprint = ComputeSha256Fingerprint(signature);
            if (mode == "preview")
                return new Row
                {
                    ["world"] = db.WorldId, ["vesselPlan"] = vesselPlan, ["players"] = players,
                    ["items"] = items, ["itemIds"] = itemIds, ["truncatedItems"] = truncated, ["portId"] = portId,
                    ["warnings"] = warnings.Distinct().ToArray(), ["blocked"] = blocked.Distinct().ToArray(),
                    ["fingerprint"] = fingerprint
                };
            if (blocked.Count > 0 || expected != fingerprint) return AdminError("conflict");
            if (host == null) return new Row { ["ready"] = true };
            for (int i = 0; i <= steps.Count; i++)
                if (EconomyEngine.FindAdminReceipt(db, DeriveSubOperationId(op, i)) != null) return AdminError("conflict");
            if (host.WriteAndPruneCheckpoint(adminBaseline: true) == null) return AdminError("failed");
            vesselRequest["mode"] = "apply";
            vesselRequest["operationId"] = DeriveSubOperationId(op, 0);
            vesselRequest["fingerprint"] = vesselPlan["fingerprint"];
            var applied = VesselAdmin(db, host, vesselRequest, ports, vessels, skipAdminBaseline: true, bundleStep: true);
            if (!SimpleJson.GetBool(applied, "applied", false)) return applied;
            long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (int i = 0; i < steps.Count; i++) steps[i](DeriveSubOperationId(op, i + 1), nowUtcMs);
            host.Economy.CommitAdminReceiptOnly(op, fingerprint, nowUtcMs);
            return new Row { ["world"] = db.WorldId, ["applied"] = true, ["operationId"] = op,
                ["boat"] = vessel.BoatIndex, ["players"] = players.Count, ["items"] = items.Count };
        }
    }
}
