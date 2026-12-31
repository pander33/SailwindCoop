using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // Trash, move and set-owner for up to 50 items. One graph serves the whole request, and an apply
        // commits the plans of its own preview: the chosen trees do not overlap and nothing runs in between.
        private static Row ItemBatch(WorldDatabase db, WorldServerHost host, Row req, Row target, string action, List<string> ids,
            Dictionary<string, string> coveredBy, PortCatalogService portCatalogOverride, VesselCatalogService vesselCatalogOverride,
            ItemCatalogService itemCatalogOverride)
        {
            string note = Field(req, "note"), op = Field(req, "operationId");
            var graph = ItemGraphAnalyzer.Build(db, host?.Ports ?? portCatalogOverride,
                host?.VesselCatalog ?? vesselCatalogOverride ?? VesselCatalogService.Default, host?._liveMissionCargoItemIds, BuildOnlinePlayerSet(host));
            var reserved = new List<Vector3>();
            var trash = action == "trash" ? new TrashPlan(db, host) : null;
            var plans = new Dictionary<string, Action<string, long>>(StringComparer.OrdinalIgnoreCase);
            var rows = new Dictionary<string, Row>(StringComparer.OrdinalIgnoreCase);
            var fingerprints = new List<string>(ids.Count);
            var warnings = new HashSet<string>(StringComparer.Ordinal);
            int affected = 0;

            foreach (string id in ids)
            {
                if (coveredBy.ContainsKey(id)) { fingerprints.Add(id + ":COVERED"); continue; }
                var planned = new List<Action<string, long>>();
                Row one = ItemAdmin(db, host, new Row
                {
                    ["mode"] = "preview", ["action"] = action, ["id"] = id, ["note"] = note, ["target"] = target,
                    ["port"] = SimpleJson.GetInt(req, "port", -1),
                }, portCatalogOverride, vesselCatalogOverride, itemCatalogOverride,
                    reservedPositions: reserved, sharedGraph: graph, plannedMoves: planned, plannedTrash: trash);
                string error = Field(one, "error"), fingerprint = Field(one, "fingerprint");
                if (error.Length > 0)
                {
                    fingerprints.Add(id + ":ERR:" + error);
                    rows[id] = new Row { ["id"] = id, ["ready"] = false, ["error"] = error };
                    continue;
                }
                fingerprints.Add(id + ":" + fingerprint);
                var why = (string[])one["blocked"];
                if (why.Length == 0)
                {
                    affected += SimpleJson.GetInt(one, "affectedCount", 0);
                    warnings.UnionWith((string[])one["warnings"]);
                    if (planned.Count > 0) plans[id] = planned[0];
                }
                rows[id] = new Row
                {
                    ["id"] = id, ["ready"] = why.Length == 0, ["blocked"] = why, ["fingerprint"] = fingerprint,
                    ["layoutWarning"] = Field(one, "layoutWarning"),
                };
            }
            // An item inside a chosen one shares its fate.
            foreach (var pair in coveredBy)
            {
                var row = new Row(rows[pair.Value]) { ["id"] = pair.Key, ["fingerprint"] = "" };
                if ((bool)row["ready"]) row["coveredByParent"] = true;
                rows[pair.Key] = row;
            }

            int ready = rows.Values.Count(r => (bool)r["ready"]);
            string combined = ComputeSha256Fingerprint(new Row
            {
                ["world"] = db.WorldId, ["entity"] = "batch", ["targetEntity"] = "item", ["action"] = action, ["note"] = note, ["items"] = fingerprints,
            });
            string confirmText = ids.Count > 10 ? "CONFIRM" : "";
            if (Field(req, "mode").Trim().ToLowerInvariant() == "preview")
                return new Row
                {
                    ["world"] = db.WorldId, ["targetEntity"] = "item", ["action"] = action,
                    ["total"] = ids.Count, ["readyCount"] = ready, ["blockedCount"] = ids.Count - ready, ["affectedCount"] = affected,
                    ["rows"] = ids.Select(id => rows[id]).ToList(), ["warnings"] = warnings.ToArray(),
                    ["blocked"] = ready == 0 ? new[] { "none_ready" } : Array.Empty<string>(),
                    ["requiresBackup"] = false, ["offlineOnly"] = false, ["confirmText"] = confirmText, ["fingerprint"] = combined,
                };
            if (ready == 0 || combined != Field(req, "fingerprint") ||
                confirmText.Length > 0 && !string.Equals(Field(req, "confirm").Trim(), confirmText, StringComparison.OrdinalIgnoreCase))
                return AdminError("conflict");
            if (host == null) return new Row { ["ready"] = true };

            bool live = !host._offlineMaintenanceMode;
            var status = new Dictionary<string, Row>(StringComparer.OrdinalIgnoreCase);
            bool deferred = false;
            if (trash != null)
                host.TrashItems(op, combined, trash.Entries);
            else
            {
                if (live) host.WriteAndPruneCheckpoint(adminBaseline: true);
                var clock = Stopwatch.StartNew();
                bool any = false;
                foreach (string id in ids)
                {
                    if (!plans.TryGetValue(id, out var commit)) continue;
                    // Named by the item, not by its place in the list: the rest of a deferred batch comes back as a shorter list.
                    string step = DeriveSubOperationId(op, unchecked((int)uint.Parse(id, CultureInfo.InvariantCulture)));
                    if (EconomyEngine.FindAdminReceipt(db, step) != null) continue;
                    if (live && any && clock.Elapsed.TotalMilliseconds >= BatchLiveTickBudgetMs)
                    {
                        deferred = true;
                        status[id] = new Row { ["id"] = id, ["status"] = "deferred", ["reason"] = "tick_budget" };
                        continue;
                    }
                    commit(step, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    any = true;
                }
                if (!deferred) host.Economy.CommitAdminReceiptOnly(op, combined, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }

            var results = new List<Row>(ids.Count);
            int applied = 0;
            foreach (string id in ids)
            {
                Row row = rows[id];
                if (!(bool)row["ready"])
                    row = new Row { ["id"] = id, ["status"] = "skipped", ["reason"] = Field(row, "error").Length > 0 ? Field(row, "error") : "blocked",
                        ["blocked"] = row.TryGetValue("blocked", out object why) ? why : Array.Empty<string>() };
                else if (status.TryGetValue(coveredBy.TryGetValue(id, out string outer) ? outer : id, out Row put))
                    row = new Row(put) { ["id"] = id };
                else
                {
                    row = new Row { ["id"] = id, ["status"] = outer != null ? "covered_by_parent" : "applied" };
                    applied++;
                }
                results.Add(row);
            }
            return new Row
            {
                ["applied"] = applied > 0, ["partial"] = deferred, ["settled"] = true, ["operationId"] = op, ["world"] = db.WorldId,
                ["appliedCount"] = applied, ["skippedCount"] = ids.Count - applied, ["results"] = results,
            };
        }
    }
}
