using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace SailwindCoop.WorldServer
{
    internal sealed class IdleStarterSweepCandidate
    {
        public Guid VesselId;
        public ushort BoatIndex;
        public string Hull = "";
        public string VesselName = "";
        public string OwnerName = "";
        public string CrewName = "";
        public byte StarterRegion;
        public int AttachedItemCount;
        public double InactiveDays;
        public string Status = "eligible"; // eligible | already_stored | left_harbour | owner_recent | crew_online | busy | single_crew
        public uint Generation;
        public byte StorageKind;
        public bool HasLeftStarterHarbour;
        public long LastManualRestoreUtcMs;
    }

    public sealed partial class WorldServerHost
    {
        private const int MaxBatchVessels = 10;
        private const int MaxBatchItems = 50;
        private const double BatchLiveTickBudgetMs = 8.0;

        private static bool HasLeftStarterHarbourReadOnly(VesselRecord vr)
        {
            if (vr == null) return true;
            if (vr.HasLeftStarterHarbour) return true;
            int region = Math.Max(0, Math.Min(2, (int)vr.StarterRegion));
            WorldDatabase.GetRegionStarterSpec(region, out _, out Vector3 pierBoatPos, out _, out _, out _, out _, out _, out _, out _, out _);
            return (vr.RealPos - pierBoatPos).sqrMagnitude > StarterHarbourRadiusMeters * StarterHarbourRadiusMeters;
        }

        internal static List<IdleStarterSweepCandidate> CollectIdleStarterSweepCandidates(
            WorldDatabase db,
            ServerConfig config,
            IReadOnlyDictionary<uint, WorldClientSession> sessions,
            HandoverCoordinator handovers,
            VesselCatalogService vesselCatalog,
            long wallNowMs,
            int? overrideDays = null)
        {
            var result = new List<IdleStarterSweepCandidate>();
            if (db == null) return result;
            vesselCatalog = vesselCatalog ?? VesselCatalogService.Default;
            int effectiveDays = overrideDays.HasValue
                ? Math.Max(1, overrideDays.Value)
                : Math.Max(0, config != null ? config.StoreIdleStarterBoatAfterDays : 0);
            long thresholdMs = (long)effectiveDays * 86400000L;
            bool isSingleCrew = config != null && config.IsSingleCrewMode;

            // Precount attached items per vessel in O(items).
            var attachedCounts = new Dictionary<Guid, int>();
            foreach (ItemRecord it in db.Items.Values)
            {
                if (it == null || it.Placement == ItemPlacementKind.Tombstone || it.VesselId == Guid.Empty) continue;
                if (attachedCounts.TryGetValue(it.VesselId, out int c)) attachedCounts[it.VesselId] = c + 1;
                else attachedCounts[it.VesselId] = 1;
            }

            foreach (VesselRecord v in db.Vessels.Values.OrderBy(x => x.BoatIndex))
            {
                if (v == null || !v.IsStarterVessel) continue;

                string ownerName = v.OriginalOwnerPlayerId != Guid.Empty && db.Players.TryGetValue(v.OriginalOwnerPlayerId, out PlayerRecord op) && op != null ? (op.Name ?? "") : "";
                string crewName = v.OwnerCrewId != Guid.Empty && db.Crews.TryGetValue(v.OwnerCrewId, out CrewRecord oc) && oc != null ? (oc.Name ?? "") : "";
                bool leftHarbour = HasLeftStarterHarbourReadOnly(v);
                attachedCounts.TryGetValue(v.VesselId, out int itemCount);

                var cand = new IdleStarterSweepCandidate
                {
                    VesselId = v.VesselId,
                    BoatIndex = v.BoatIndex,
                    Hull = vesselCatalog.DescribeHull(v.PrefabIndex),
                    VesselName = !string.IsNullOrWhiteSpace(v.CustomName) ? v.CustomName : vesselCatalog.DescribeHull(v.PrefabIndex),
                    OwnerName = ownerName,
                    CrewName = crewName,
                    StarterRegion = v.StarterRegion,
                    AttachedItemCount = itemCount,
                    Generation = v.Generation,
                    StorageKind = v.StorageKind,
                    HasLeftStarterHarbour = leftHarbour,
                    LastManualRestoreUtcMs = v.LastManualRestoreUtcMs,
                };

                if (isSingleCrew)
                {
                    cand.Status = "single_crew";
                    result.Add(cand);
                    continue;
                }
                if (v.IsStored)
                {
                    cand.Status = "already_stored";
                    result.Add(cand);
                    continue;
                }
                if (leftHarbour)
                {
                    cand.Status = "left_harbour";
                    result.Add(cand);
                    continue;
                }
                if (v.OwnerCrewId == Guid.Empty || !db.Crews.TryGetValue(v.OwnerCrewId, out CrewRecord ownerCrew) || ownerCrew == null || ownerCrew.IsGlobalSingleCrew)
                {
                    cand.Status = "busy";
                    result.Add(cand);
                    continue;
                }
                if (v.ActiveYardVisitId != Guid.Empty || (handovers != null && handovers.HasActiveHandover(v.BoatIndex)))
                {
                    cand.Status = "busy";
                    result.Add(cand);
                    continue;
                }

                long latestActivityMs = VesselActivityMs(db, sessions, v, out bool anyMemberOnline);
                if (latestActivityMs > 0L && wallNowMs > latestActivityMs)
                    cand.InactiveDays = Math.Round((wallNowMs - latestActivityMs) / 86400000.0, 2);

                if (anyMemberOnline)
                    cand.Status = "crew_online";
                else if (effectiveDays <= 0 || latestActivityMs <= 0L || wallNowMs - latestActivityMs < thresholdMs)
                    cand.Status = "owner_recent";
                else
                    cand.Status = "eligible";

                result.Add(cand);
            }
            return result;
        }

        // ------------------------------------------------------------------
        // Stage 4.1: entity == "sweep" (deterministic idle starter sweep)
        // ------------------------------------------------------------------

        private static Row SweepAdmin(
            WorldDatabase db,
            WorldServerHost host,
            ServerConfig cfg,
            Row req,
            PortCatalogService portCatalogOverride,
            VesselCatalogService vesselCatalogOverride,
            bool skipAdminBaseline)
        {
            VesselCatalogService vesselCatalog = host?.VesselCatalog ?? vesselCatalogOverride ?? VesselCatalogService.Default;
            ServerConfig effectiveCfg = host?.Config ?? cfg ?? new ServerConfig();
            string mode = Field(req, "mode").Trim().ToLowerInvariant();
            string op = Field(req, "operationId");
            string expected = Field(req, "fingerprint");
            long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            if (mode == "apply")
            {
                if (!Guid.TryParseExact(op, "N", out _)) return AdminError("operation");
                string prior = EconomyEngine.FindAdminReceipt(db, op);
                if (prior != null)
                    return prior == expected ? new Row { ["applied"] = true, ["operationId"] = op } : AdminError("conflict");
            }

            Row targetObj = SubObj(req, "target");
            int rawDays = targetObj != null ? SimpleJson.GetInt(targetObj, "inactiveDays", -1) : SimpleJson.GetInt(req, "inactiveDays", -1);
            int? overrideDays = rawDays >= 1 ? (int?)Math.Min(365, rawDays) : null;
            var liveSessions = (host != null && !host._offlineMaintenanceMode) ? host._sessionsById : null;
            var handovers = (host != null && !host._offlineMaintenanceMode) ? host.Handovers : null;

            var all = CollectIdleStarterSweepCandidates(db, effectiveCfg, liveSessions, handovers, vesselCatalog, nowUtcMs, overrideDays);

            Row CandidateRow(IdleStarterSweepCandidate c) => new Row
            {
                ["id"] = c.VesselId.ToString("N"),
                ["boat"] = c.BoatIndex,
                ["hull"] = c.Hull,
                ["name"] = c.VesselName,
                ["owner"] = c.OwnerName,
                ["crew"] = c.CrewName,
                ["starterRegion"] = ServerConfig.FormatRegionName(c.StarterRegion),
                ["attachedItems"] = c.AttachedItemCount,
                ["inactiveDays"] = c.InactiveDays,
                ["status"] = c.Status,
            };

            if (mode == "list")
            {
                int eligible = all.Count(x => x.Status == "eligible");
                return new Row
                {
                    ["world"] = db.WorldId,
                    ["configuredDays"] = effectiveCfg.StoreIdleStarterBoatAfterDays,
                    ["effectiveDays"] = overrideDays ?? effectiveCfg.StoreIdleStarterBoatAfterDays,
                    ["eligibleCount"] = eligible,
                    ["total"] = all.Count,
                    ["rows"] = all.Select(CandidateRow).ToList(),
                };
            }

            if (mode != "preview" && mode != "apply") return AdminError("invalid");

            var requestedIds = StringList(req, "ids");
            var targetCandidates = new List<IdleStarterSweepCandidate>();
            if (requestedIds.Count > 0)
            {
                var byId = all.ToDictionary(c => c.VesselId);
                var seen = new HashSet<Guid>();
                for (int i = 0; i < requestedIds.Count; i++)
                {
                    if (Guid.TryParse(requestedIds[i], out Guid vid) && seen.Add(vid) && byId.TryGetValue(vid, out var cand))
                        targetCandidates.Add(cand);
                }
            }
            else if (mode == "preview")
            {
                targetCandidates.AddRange(all.Where(c => c.Status == "eligible"));
            }
            else
            {
                // Apply MUST specify explicit vessel IDs from preview so newly-eligible boats are never swept silently!
                return AdminError("invalid");
            }

            targetCandidates.Sort((a, b) => a.BoatIndex.CompareTo(b.BoatIndex));
            var blocked = new List<string>();
            if (effectiveCfg.IsSingleCrewMode) blocked.Add("single_crew");
            if (targetCandidates.Count == 0) blocked.Add("empty");

            var eligibleTargets = targetCandidates.Where(c => c.Status == "eligible").ToList();
            if (eligibleTargets.Count == 0 && targetCandidates.Count > 0) blocked.Add("none_eligible");

            var facts = new List<string>(targetCandidates.Count);
            var fixedIds = new List<string>(targetCandidates.Count);
            for (int i = 0; i < targetCandidates.Count; i++)
            {
                var c = targetCandidates[i];
                fixedIds.Add(c.VesselId.ToString("N"));
                facts.Add($"{c.VesselId:N}/{c.Generation}/{c.StorageKind}/{c.HasLeftStarterHarbour}/{c.LastManualRestoreUtcMs}/{c.Status}");
            }
            string fingerprint = ComputeSha256Fingerprint(new Row
            {
                ["world"] = db.WorldId,
                ["entity"] = "sweep",
                ["inactiveDays"] = overrideDays ?? effectiveCfg.StoreIdleStarterBoatAfterDays,
                ["facts"] = facts,
            });

            if (mode == "preview")
            {
                return new Row
                {
                    ["world"] = db.WorldId,
                    ["ids"] = fixedIds,
                    ["eligibleCount"] = eligibleTargets.Count,
                    ["skippedCount"] = targetCandidates.Count - eligibleTargets.Count,
                    ["rows"] = targetCandidates.Select(CandidateRow).ToList(),
                    ["blocked"] = blocked.Distinct().ToArray(),
                    ["fingerprint"] = fingerprint,
                };
            }

            if (blocked.Count > 0 || fingerprint != expected) return AdminError("conflict");
            if (host == null) return new Row { ["ready"] = true };

            if (!skipAdminBaseline && !host._offlineMaintenanceMode)
                host.WriteAndPruneCheckpoint(adminBaseline: true);

            var results = new List<Row>(targetCandidates.Count);
            int appliedCount = 0;
            for (int i = 0; i < targetCandidates.Count; i++)
            {
                var c = targetCandidates[i];
                if (c.Status != "eligible")
                {
                    results.Add(new Row { ["id"] = c.VesselId.ToString("N"), ["boat"] = c.BoatIndex, ["status"] = "skipped", ["reason"] = c.Status });
                    continue;
                }
                if (!db.Vessels.TryGetValue(c.VesselId, out VesselRecord v) || v == null || v.IsStored)
                {
                    results.Add(new Row { ["id"] = c.VesselId.ToString("N"), ["boat"] = c.BoatIndex, ["status"] = "skipped", ["reason"] = "already_stored" });
                    continue;
                }
                var attached = CollectRestoredVesselItemsParentFirst(db, v.VesselId);
                if (!host.Economy.StoreIdleStarterVessel(v.VesselId, nowUtcMs, out VesselRecord storedVr) || storedVr == null)
                {
                    results.Add(new Row { ["id"] = c.VesselId.ToString("N"), ["boat"] = c.BoatIndex, ["status"] = "skipped", ["reason"] = "failed" });
                    continue;
                }
                appliedCount++;
                if (host._sessionsById.Count > 0)
                {
                    host.InvalidateRefitLeasesForBoat(storedVr.BoatIndex);
                    host.ResetVesselPoseHead(storedVr.BoatIndex);
                    host.Handovers.CancelBoat(storedVr.BoatIndex);
                    host.Clusterer.ResetVesselBubbleAffinity(storedVr.BoatIndex);
                    foreach (var bubble in host.Clusterer.CurrentBubbles.Values) bubble.SimulatedBoatIndices.Remove(storedVr.BoatIndex);
                    host.PublishItemUpdate(new VesselLifecycleStateMsg
                    {
                        Kind = VesselLifecycleStateMsg.KindRemovedSoldVessel,
                        Succeeded = true,
                        BoatIndex = storedVr.BoatIndex,
                        VesselId = storedVr.VesselId,
                        OwnerCrewId = storedVr.OwnerCrewId,
                        ErrorReason = "stored",
                    });
                    for (int k = attached.Count - 1; k >= 0; k--)
                        host.PublishItemUpdate(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = unchecked((int)attached[k]) });
                    host.PublishVesselLifecycleEvent("stored", storedVr);
                }
                results.Add(new Row { ["id"] = c.VesselId.ToString("N"), ["boat"] = c.BoatIndex, ["status"] = "applied", ["items"] = attached.Count });
            }

            if (appliedCount > 0 && host._sessionsById.Count > 0)
            {
                host.StepClustering(host.CurrentLogicMs(), forceRun: true);
                host.BroadcastCrewRosterToAllPlaying();
            }
            host.Economy.CommitAdminReceiptOnly(op, fingerprint, nowUtcMs);

            return new Row
            {
                ["applied"] = true,
                ["operationId"] = op,
                ["world"] = db.WorldId,
                ["appliedCount"] = appliedCount,
                ["results"] = results,
            };
        }

        // ------------------------------------------------------------------
        // Stage 4.2: entity == "batch" (<= 10 vessels or <= 50 items)
        // ------------------------------------------------------------------

        // Preview ancestors first. A damaged container may be removed alone. In that case
        // its selected children become roots, but still cover their own descendants.
        private static Dictionary<string, string> PreviewBatchRoots(WorldDatabase db, List<string> ids,
            bool includeChildren, Func<string, bool> previewRootOnly)
        {
            var covered = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var selected = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
            var trimmed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var planned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<uint>();
            do
            {
                bool retry = false;
                foreach (string id in ids)
                {
                    if (planned.Contains(id)) continue;
                    string outer = null;
                    if (includeChildren && uint.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint uid))
                    {
                        seen.Clear();
                        uint cur = uid;
                        while (seen.Add(cur) && db.Items.TryGetValue(cur, out var item) && item != null && item.ParentItemId != 0)
                        {
                            cur = item.ParentItemId;
                            if (cur == uid) { outer = null; break; }
                            string parent = cur.ToString(CultureInfo.InvariantCulture);
                            if (selected.Contains(parent) && !trimmed.Contains(parent) &&
                                db.Items.TryGetValue(cur, out var ancestor) && ancestor != null && ancestor.Placement != ItemPlacementKind.Tombstone)
                                outer = parent;
                        }
                    }
                    if (outer != null) { covered[id] = outer; continue; }
                    covered.Remove(id);
                    planned.Add(id);
                    if (previewRootOnly(id)) { trimmed.Add(id); retry = true; }
                }
                if (!retry) return covered;
            } while (true);
        }

        private static Row BatchAdmin(
            WorldDatabase db,
            WorldServerHost host,
            ServerConfig cfg,
            Row req,
            PortCatalogService portCatalogOverride,
            VesselCatalogService vesselCatalogOverride,
            ItemCatalogService itemCatalogOverride)
        {
            string mode = Field(req, "mode").Trim().ToLowerInvariant();
            if (mode != "preview" && mode != "apply") return AdminError("invalid");

            string op = Field(req, "operationId");
            string expected = Field(req, "fingerprint");
            if (mode == "apply")
            {
                if (!Guid.TryParseExact(op, "N", out _)) return AdminError("operation");
                string prior = EconomyEngine.FindAdminReceipt(db, op);
                if (prior != null)
                    return prior == expected ? new Row { ["applied"] = true, ["operationId"] = op } : AdminError("conflict");
            }

            Row targetObj = SubObj(req, "target") ?? new Row();
            string targetEntity = Field(targetObj, "entity").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(targetEntity)) targetEntity = Field(req, "targetEntity").Trim().ToLowerInvariant();
            if (targetEntity != "vessel" && targetEntity != "item") return AdminError("invalid");

            string action = Field(req, "action").Trim().ToLowerInvariant();
            // "7" and "07" are one item.
            string Plain(string id) => targetEntity == "item" && uint.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint number)
                ? number.ToString(CultureInfo.InvariantCulture) : id;
            var ids = StringList(req, "ids").Select(Plain).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
            if (ids.Count == 0) return AdminError("invalid");
            int maxAllowed = targetEntity == "vessel" ? MaxBatchVessels : MaxBatchItems;
            if (ids.Count > maxAllowed) return AdminError("batchLimit");

            bool isOffline = host == null || host._offlineMaintenanceMode;
            bool requiresBackup = (targetEntity == "item" && action == "delete") || (targetEntity == "vessel" && action == "purge");
            if (requiresBackup && !isOffline) return AdminError("offlineOnly");

            bool includeChildren = targetEntity == "item" && (action == "delete" || action == "trash" || action == "move" ||
                action == "set-owner" && SimpleJson.GetBool(targetObj, "applyToChildren", false));

            // Detect if a vessel hide batch removes ALL active vessels of any crew (last-ship confirmation safety).
            bool hidesLastVessel = false;
            if (targetEntity == "vessel" && (action == "quarantine" || action == "trash"))
            {
                var selectedVessels = new HashSet<Guid>();
                for (int i = 0; i < ids.Count; i++)
                    if (Guid.TryParse(ids[i], out Guid vg)) selectedVessels.Add(vg);
                var crewsTouched = new HashSet<Guid>();
                foreach (Guid vg in selectedVessels)
                    if (db.Vessels.TryGetValue(vg, out VesselRecord vr) && vr != null && !vr.AdminStored && vr.OwnerCrewId != Guid.Empty)
                        crewsTouched.Add(vr.OwnerCrewId);
                foreach (Guid cid in crewsTouched)
                {
                    bool anyRemaining = db.Vessels.Values.Any(v => v != null && !v.AdminStored && v.OwnerCrewId == cid && !selectedVessels.Contains(v.VesselId));
                    if (!anyRemaining) { hidesLastVessel = true; break; }
                }
            }

            if (targetEntity == "item" && action != "delete")
                return ItemBatch(db, host, cfg, req, targetObj, action, ids, includeChildren, portCatalogOverride, vesselCatalogOverride, itemCatalogOverride);

            string note = Field(req, "note");
            int port = SimpleJson.GetInt(req, "port", -1);
            var fpById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var rowById = new Dictionary<string, Row>(StringComparer.OrdinalIgnoreCase);
            var blocked = new List<string>();
            int readyCount = 0, cargoItems = 0, cargoForeign = 0, cargoMissions = 0;
            var pierPlaces = new List<Vector3>();

            bool PreviewTarget(string tid)
            {
                var subReq = new Row
                {
                    ["version"] = 1,
                    ["entity"] = targetEntity,
                    ["mode"] = "preview",
                    ["action"] = action,
                    ["id"] = tid,
                    ["port"] = port,
                    ["note"] = note,
                    ["target"] = targetObj,
                };
                Row subPrev = DispatchBuiltInAdminRpc(db, host, cfg, subReq, portCatalogOverride, vesselCatalogOverride, itemCatalogOverride,
                    skipAdminBaseline: true, reservedPositions: pierPlaces);
                if (subPrev.TryGetValue("error", out object errObj))
                {
                    string errStr = Convert.ToString(errObj) ?? "invalid";
                    fpById[tid] = tid + ":ERR:" + errStr;
                    rowById[tid] = new Row { ["id"] = tid, ["error"] = errStr, ["ready"] = false };
                    return false;
                }
                string subFp = Field(subPrev, "fingerprint");
                var subBlocked = subPrev.TryGetValue("blocked", out object bObj) && bObj is string[] arr ? arr : Array.Empty<string>();
                string blockedSig = string.Join(",", subBlocked.Distinct().OrderBy(s => s, StringComparer.Ordinal));
                fpById[tid] = tid + ":" + subFp + ":" + blockedSig;
                bool canRun = subBlocked.Length == 0;
                if (canRun) readyCount++;
                if (targetEntity == "vessel")
                {
                    cargoItems += SimpleJson.GetInt(subPrev, "items", 0);
                    cargoForeign += SimpleJson.GetInt(subPrev, "foreign", 0);
                    cargoMissions += SimpleJson.GetInt(subPrev, "missions", 0);
                }
                rowById[tid] = new Row
                {
                    ["id"] = tid,
                    ["ready"] = canRun,
                    ["blocked"] = subBlocked,
                    ["fingerprint"] = subFp,
                    ["layoutWarning"] = Field(subPrev, "layoutWarning"),
                    ["cargoPortName"] = Field(subPrev, "cargoPortName"),
                };
                return canRun && SimpleJson.GetBool(subPrev, "brokenNodeOnly", false);
            }

            var coveredByParent = PreviewBatchRoots(db, ids, includeChildren, PreviewTarget);
            for (int i = 0; i < ids.Count; i++)
            {
                if (!coveredByParent.TryGetValue(ids[i], out string outer)) continue;
                Row parentRow = rowById[outer];
                bool parentReady = SimpleJson.GetBool(parentRow, "ready", false);
                fpById[ids[i]] = ids[i] + ":COVERED:" + outer + ":" + (parentReady ? "1" : "0");
                var childRow = new Row(parentRow) { ["id"] = ids[i], ["fingerprint"] = "" };
                if (parentReady)
                {
                    childRow["coveredByParent"] = true;
                    readyCount++;
                }
                rowById[ids[i]] = childRow;
            }
            var perTargetFingerprints = ids.Select(id => fpById[id]).ToList();
            var previewRows = ids.Select(id => rowById[id]).ToList();

            if (readyCount == 0) blocked.Add("none_ready");

            string combinedFingerprint = ComputeSha256Fingerprint(new Row
            {
                ["world"] = db.WorldId,
                ["entity"] = "batch",
                ["targetEntity"] = targetEntity,
                ["action"] = action,
                ["note"] = note,
                ["hidesLastVessel"] = hidesLastVessel,
                ["items"] = perTargetFingerprints,
            });

            bool needsConfirm = requiresBackup ||
                                hidesLastVessel ||
                                (targetEntity == "vessel" && ids.Count > 1);
            string confirmText = requiresBackup ? "DELETE" : (needsConfirm ? "CONFIRM" : "");

            if (mode == "preview")
            {
                return new Row
                {
                    ["world"] = db.WorldId,
                    ["targetEntity"] = targetEntity,
                    ["action"] = action,
                    ["total"] = ids.Count,
                    ["readyCount"] = readyCount,
                    ["blockedCount"] = ids.Count - readyCount,
                    ["hidesLastVessel"] = hidesLastVessel,
                    ["items"] = cargoItems, ["foreign"] = cargoForeign, ["missions"] = cargoMissions,
                    ["rows"] = previewRows,
                    ["blocked"] = blocked.ToArray(),
                    ["requiresBackup"] = requiresBackup,
                    ["offlineOnly"] = requiresBackup,
                    ["confirmText"] = confirmText,
                    ["fingerprint"] = combinedFingerprint,
                };
            }

            if (blocked.Count > 0 || combinedFingerprint != expected) return AdminError("conflict");
            if (needsConfirm)
            {
                string confirm = Field(req, "confirm").Trim();
                if (!string.Equals(confirm, confirmText, StringComparison.OrdinalIgnoreCase))
                    return AdminError("conflict");
            }
            if (requiresBackup && string.IsNullOrWhiteSpace(Field(req, "backupId")))
                return AdminError("backupRequired");
            if (host == null) return new Row { ["ready"] = true };

            // Single admin baseline checkpoint for the entire batch (instead of N checkpoints!).
            if (!host._offlineMaintenanceMode)
                host.WriteAndPruneCheckpoint(adminBaseline: true);

            var results = new List<Row>(ids.Count);
            int appliedCount = 0;
            int skippedCount = 0;
            bool budgetExceeded = false;
            var sw = Stopwatch.StartNew();

            for (int i = 0; i < ids.Count; i++)
            {
                Row pRow = previewRows[i];
                if (coveredByParent.ContainsKey(ids[i]))
                {
                    if (SimpleJson.GetBool(pRow, "coveredByParent", false))
                    {
                        results.Add(new Row { ["id"] = ids[i], ["status"] = "covered_by_parent" });
                        appliedCount++;
                    }
                    else
                    {
                        results.Add(new Row { ["id"] = ids[i], ["status"] = "skipped", ["reason"] = pRow.ContainsKey("error") ? Field(pRow, "error") : "blocked" });
                        skippedCount++;
                    }
                    continue;
                }
                if (!host._offlineMaintenanceMode && appliedCount > 0 && sw.Elapsed.TotalMilliseconds >= BatchLiveTickBudgetMs)
                {
                    budgetExceeded = true;
                    results.Add(new Row { ["id"] = ids[i], ["status"] = "deferred", ["reason"] = "tick_budget" });
                    skippedCount++;
                    continue;
                }

                // A retry can contain only deferred rows. Bind the receipt to the target.
                string subOp = targetEntity == "vessel" && Guid.TryParse(ids[i], out var vesselId)
                    ? DeriveSubOperationId(op, vesselId.ToString("N")) : DeriveSubOperationId(op, ids[i]);
                if (EconomyEngine.FindAdminReceipt(db, subOp) != null)
                {
                    results.Add(new Row { ["id"] = ids[i], ["status"] = "applied", ["idempotent"] = true });
                    appliedCount++;
                    continue;
                }

                if (!SimpleJson.GetBool(pRow, "ready", false))
                {
                    results.Add(new Row { ["id"] = ids[i], ["status"] = "skipped", ["reason"] = pRow.ContainsKey("error") ? Field(pRow, "error") : "blocked" });
                    skippedCount++;
                    continue;
                }

                // Re-preview immediately before applying so benign side effects of earlier items in this same atomic batch
                // (e.g. mooring removal bumping neighbor Generation, or last-ship flag flipping on a confirmed crew batch)
                // still compute a fresh fingerprint while re-checking all safety blocks!
                var freshPrev = DispatchBuiltInAdminRpc(db, host, cfg, new Row
                {
                    ["version"] = 1,
                    ["entity"] = targetEntity,
                    ["mode"] = "preview",
                    ["action"] = action,
                    ["id"] = ids[i],
                    ["port"] = port,
                    ["note"] = note,
                    ["target"] = targetObj,
                }, portCatalogOverride, vesselCatalogOverride, itemCatalogOverride, skipAdminBaseline: true);
                if (freshPrev.ContainsKey("error") ||
                    (freshPrev.TryGetValue("blocked", out object fbObj) && fbObj is string[] fbArr && fbArr.Length > 0))
                {
                    skippedCount++;
                    results.Add(new Row { ["id"] = ids[i], ["status"] = "skipped", ["reason"] = freshPrev.ContainsKey("error") ? Field(freshPrev, "error") : "blocked" });
                    continue;
                }
                string freshFp = Field(freshPrev, "fingerprint");
                // Removing a selected child can bring a damaged tree back under the
                // traversal limit. Never expand a confirmed one-row delete to the full tree.
                if (targetEntity == "item" && freshFp != Field(pRow, "fingerprint"))
                {
                    skippedCount++;
                    results.Add(new Row { ["id"] = ids[i], ["status"] = "skipped", ["reason"] = "conflict" });
                    continue;
                }
                string subConfirm = Field(freshPrev, "confirmText");

                var subApply = new Row
                {
                    ["version"] = 1,
                    ["entity"] = targetEntity,
                    ["mode"] = "apply",
                    ["action"] = action,
                    ["id"] = ids[i],
                    ["port"] = port,
                    ["note"] = note,
                    ["target"] = targetObj,
                    ["operationId"] = subOp,
                    ["fingerprint"] = freshFp,
                    ["confirm"] = subConfirm,
                    ["backupId"] = Field(req, "backupId"),
                };
                Row subRes = DispatchBuiltInAdminRpc(db, host, cfg, subApply, portCatalogOverride, vesselCatalogOverride, itemCatalogOverride, skipAdminBaseline: true);
                if (SimpleJson.GetBool(subRes, "applied", false))
                {
                    appliedCount++;
                    results.Add(new Row { ["id"] = ids[i], ["status"] = "applied" });
                }
                else
                {
                    skippedCount++;
                    results.Add(new Row { ["id"] = ids[i], ["status"] = "skipped", ["reason"] = Field(subRes, "error") });
                }
            }

            // A covered ID may sort before its root. Only a successful root covered it.
            foreach (var pair in coveredByParent)
            {
                Row child = results[ids.IndexOf(pair.Key)], parent = results[ids.IndexOf(pair.Value)];
                if (Field(child, "status") != "covered_by_parent" || Field(parent, "status") == "applied") continue;
                child["status"] = Field(parent, "status");
                child["reason"] = Field(parent, "reason");
                appliedCount--;
                skippedCount++;
            }
            if (!budgetExceeded)
                host.Economy.CommitAdminReceiptOnly(op, combinedFingerprint, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

            return new Row
            {
                ["applied"] = appliedCount > 0,
                ["partial"] = budgetExceeded,
                ["settled"] = true, // every row is final: a deferred one was not touched
                ["operationId"] = op,
                ["world"] = db.WorldId,
                ["appliedCount"] = appliedCount,
                ["skippedCount"] = skippedCount,
                ["results"] = results,
            };
        }

        private static string DeriveSubOperationId(string batchOp, int index)
            => DeriveSubOperationId(batchOp, index.ToString(CultureInfo.InvariantCulture));

        private static string DeriveSubOperationId(string batchOp, string key)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(batchOp + "#" + key));
                byte[] g = new byte[16];
                Buffer.BlockCopy(hash, 0, g, 0, 16);
                return new Guid(g).ToString("N");
            }
        }

        // ------------------------------------------------------------------
        // Stage 5.1: entity == "house" (vanilla houses 201..206)
        // ------------------------------------------------------------------

        private static Row HouseAdmin(
            WorldDatabase db,
            WorldServerHost host,
            Row req,
            VesselCatalogService vesselCatalogOverride,
            bool skipAdminBaseline)
        {
            VesselCatalogService vesselCatalog = host?.VesselCatalog ?? vesselCatalogOverride ?? VesselCatalogService.Default;
            string mode = Field(req, "mode").Trim().ToLowerInvariant();
            string action = Field(req, "action").Trim().ToLowerInvariant();
            string note = Field(req, "note");
            string op = Field(req, "operationId");
            string expected = Field(req, "fingerprint");

            if (mode == "apply")
            {
                if (!Guid.TryParseExact(op, "N", out _)) return AdminError("operation");
                string prior = EconomyEngine.FindAdminReceipt(db, op);
                if (prior != null)
                    return prior == expected ? new Row { ["applied"] = true, ["operationId"] = op } : AdminError("conflict");
            }

            // Count items per house sceneIndex ("parent:<idx>" or "obj:<idx>")
            var houseItems = new Dictionary<int, int>();
            foreach (ItemRecord it in db.Items.Values)
            {
                if (it == null || it.Placement == ItemPlacementKind.Tombstone) continue;
                ItemGraphAnalyzer.DecodeSceneMetadata(it.SceneKey, out int parentObj, out _);
                if (parentObj > 0 && vesselCatalog.IsHouseSceneIndex((ushort)parentObj))
                {
                    if (houseItems.TryGetValue(parentObj, out int c)) houseItems[parentObj] = c + 1;
                    else houseItems[parentObj] = 1;
                }
            }

            var catalogHouses = vesselCatalog.GetAllVessels()
                .Where(e => e.IsHouse)
                .OrderBy(e => e.SceneIndex)
                .ToList();

            Row BuildHouseRow(VesselCatalogEntry h)
            {
                ushort key = (ushort)h.SceneIndex;
                db.OwnedHouses.TryGetValue(key, out Guid ownerCrewId);
                db.OwnedHouseOriginalBuyers.TryGetValue(key, out Guid origBuyerId);
                string crewName = ownerCrewId != Guid.Empty && db.Crews.TryGetValue(ownerCrewId, out CrewRecord c) && c != null ? (c.Name ?? "") : "";
                string buyerName = origBuyerId != Guid.Empty && db.Players.TryGetValue(origBuyerId, out PlayerRecord p) && p != null ? (p.Name ?? "") : "";
                houseItems.TryGetValue(h.SceneIndex, out int ic);
                return new Row
                {
                    ["id"] = h.SceneIndex.ToString(CultureInfo.InvariantCulture),
                    ["sceneIndex"] = h.SceneIndex,
                    ["name"] = h.Name,
                    ["region"] = ServerConfig.FormatRegionName(h.Region),
                    ["owned"] = ownerCrewId != Guid.Empty,
                    ["crewId"] = ownerCrewId != Guid.Empty ? ownerCrewId.ToString("N") : "",
                    ["crew"] = crewName,
                    ["buyerId"] = origBuyerId != Guid.Empty ? origBuyerId.ToString("N") : "",
                    ["buyer"] = buyerName,
                    ["items"] = ic,
                };
            }

            if (mode == "list")
            {
                return new Row
                {
                    ["world"] = db.WorldId,
                    ["total"] = catalogHouses.Count,
                    ["rows"] = catalogHouses.Select(BuildHouseRow).ToList(),
                    ["crews"] = db.Crews.Values.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Select(c => new Row
                    {
                        ["id"] = c.CrewId.ToString("N"),
                        ["name"] = c.Name ?? "",
                        ["members"] = c.MemberPlayerIds.Count,
                    }).ToList(),
                };
            }

            if ((mode != "preview" && mode != "apply") || note.Length > 240) return AdminError("invalid");
            if (!int.TryParse(Field(req, "id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int sceneIndex) ||
                sceneIndex <= 0 || sceneIndex > ushort.MaxValue ||
                !vesselCatalog.TryGetVessel(sceneIndex, out VesselCatalogEntry houseEntry) || !houseEntry.IsHouse)
                return AdminError("invalid");

            if (action != "unclaim" && action != "reassign") return AdminError("invalid");

            ushort houseKey = (ushort)sceneIndex;
            db.OwnedHouses.TryGetValue(houseKey, out Guid curCrewId);
            db.OwnedHouseOriginalBuyers.TryGetValue(houseKey, out Guid curBuyerId);
            houseItems.TryGetValue(sceneIndex, out int itemCount);

            var blocked = new List<string>();
            Guid targetCrewId = Guid.Empty;
            Guid targetBuyerId = Guid.Empty;
            string targetCrewName = "";

            if (action == "unclaim")
            {
                if (curCrewId == Guid.Empty) blocked.Add("not_owned");
            }
            else
            {
                Row targetObj = SubObj(req, "target");
                string rawCrew = targetObj != null ? Field(targetObj, "crewId") : Field(req, "targetCrewId");
                if (!Guid.TryParse(rawCrew, out targetCrewId) || !db.Crews.TryGetValue(targetCrewId, out CrewRecord dstCrew) || dstCrew == null)
                    blocked.Add("target_crew");
                else if (targetCrewId == curCrewId)
                    blocked.Add("same_crew");
                else
                {
                    targetCrewName = dstCrew.Name ?? "";
                    if (dstCrew.LeaderPlayerId != Guid.Empty) targetBuyerId = dstCrew.LeaderPlayerId;
                    else if (dstCrew.MemberPlayerIds.Count > 0) targetBuyerId = dstCrew.MemberPlayerIds[0];
                }
            }

            string fingerprint = ComputeSha256Fingerprint(new Row
            {
                ["world"] = db.WorldId,
                ["entity"] = "house",
                ["sceneIndex"] = sceneIndex,
                ["action"] = action,
                ["curCrew"] = curCrewId.ToString("N"),
                ["curBuyer"] = curBuyerId.ToString("N"),
                ["targetCrew"] = targetCrewId.ToString("N"),
                ["items"] = itemCount,
                ["note"] = note,
            });

            if (mode == "preview")
            {
                return new Row
                {
                    ["world"] = db.WorldId,
                    ["house"] = BuildHouseRow(houseEntry),
                    ["items"] = itemCount,
                    ["targetCrewName"] = targetCrewName,
                    ["blocked"] = blocked.Distinct().ToArray(),
                    ["fingerprint"] = fingerprint,
                };
            }

            if (blocked.Count > 0 || fingerprint != expected) return AdminError("conflict");
            if (host == null) return new Row { ["ready"] = true };

            if (!skipAdminBaseline && !host._offlineMaintenanceMode)
                host.WriteAndPruneCheckpoint(adminBaseline: true);

            long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            host.Economy.CommitAdminHouse(op, fingerprint, nowUtcMs, houseKey, action == "unclaim", targetCrewId, targetBuyerId);
            if (host._sessionsById.Count > 0)
            {
                host.BroadcastHouseOwnershipSyncToAll(0u, 0u, houseKey);
                host.BroadcastCrewRosterToAllPlaying();
            }

            return new Row
            {
                ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId,
                ["sceneIndex"] = sceneIndex, ["action"] = action, ["items"] = itemCount,
            };
        }

        // ------------------------------------------------------------------
        // Stage 5.2 & 5.5: entity == "player" (evacuate & offline purge)
        // ------------------------------------------------------------------

        private static Row PlayerRow(WorldDatabase db, WorldServerHost host, PlayerRecord p, bool online)
        {
            string crewName = p.CrewId != Guid.Empty && db.Crews.TryGetValue(p.CrewId, out CrewRecord c) && c != null ? (c.Name ?? "") : "";
            ushort aboardBoat = p.SupportKind == SupportAnchorKind.Vessel ? p.SupportBoatIndex : (ushort)0;
            if (online && host != null && host._onlineSessionByPlayerId.TryGetValue(p.PlayerId, out uint sid) &&
                host._sessionsById.TryGetValue(sid, out WorldClientSession sess) && sess != null && sess.AboardBoatIndex != 0)
                aboardBoat = sess.AboardBoatIndex;

            return new Row
            {
                ["id"] = p.PlayerId.ToString("N"),
                ["name"] = p.Name ?? "",
                ["online"] = online,
                ["crewId"] = p.CrewId != Guid.Empty ? p.CrewId.ToString("N") : "",
                ["crew"] = crewName,
                ["supportKind"] = p.SupportKind.ToString(),
                ["supportBoat"] = aboardBoat,
                ["supportVesselId"] = p.SupportVesselId != Guid.Empty ? p.SupportVesselId.ToString("N") : "",
                ["lastVisitedPort"] = p.LastVisitedPort,
                ["lastSeenUtcMs"] = p.LastSeenUtcMs,
            };
        }

        /// <summary>Where the player is in the world. SupportPos aboard is a point inside the hull, so the boat's own position is used.</summary>
        private static bool TryPlayerRealPos(WorldDatabase db, WorldServerHost host, PlayerRecord p, out Vector3 pos)
        {
            pos = default;
            if (host != null && host._onlineSessionByPlayerId.TryGetValue(p.PlayerId, out uint sid) &&
                host._sessionsById.TryGetValue(sid, out WorldClientSession s) && s != null && s.Stage == PeerJoinStage.Playing &&
                IsFinite(s.Routing.RealPos) && s.Routing.RealPos != Vector3.zero)
            {
                pos = s.Routing.RealPos;
                return true;
            }
            if (p.SupportKind == SupportAnchorKind.Vessel)
            {
                if (!db.Vessels.TryGetValue(p.SupportVesselId, out VesselRecord v) || v == null || v.IsStored || !IsFinite(v.RealPos))
                    return false;
                pos = v.RealPos;
                return true;
            }
            if (p.SupportKind != SupportAnchorKind.Shore || !IsFinite(p.SupportPos) || p.SupportPos == Vector3.zero) return false;
            pos = p.SupportPos;
            return true;
        }

        private static bool TryEvacuationPose(PlayerRecord player, VesselRecord vessel, out Vector3 pos, out Quaternion rot)
        {
            if (player.SupportKind == SupportAnchorKind.Vessel && player.SupportVesselId == vessel.VesselId &&
                IsFinite(player.SupportPos) && player.SupportPos.sqrMagnitude < 400f)
            {
                pos = player.SupportPos;
                rot = WorldPortCatalog.NormalizeOrIdentity(player.SupportRot);
                return true;
            }
            rot = Quaternion.identity;
            return WorldPortCatalog.TryGetVanillaDeckStandPose(vessel.PrefabIndex, out pos);
        }

        private static bool RescueCrewMember(PlayerRecord player, VesselRecord vessel)
            => player.PlayerId == vessel.OriginalOwnerPlayerId ||
                (vessel.OwnerCrewId != Guid.Empty && player.CrewId == vessel.OwnerCrewId);

        private static Row PlayerAdmin(
            WorldDatabase db,
            WorldServerHost host,
            Row req,
            PortCatalogService portCatalogOverride,
            VesselCatalogService vesselCatalogOverride,
            bool skipAdminBaseline)
        {
            PortCatalogService ports = host?.Ports ?? portCatalogOverride;
            bool isOffline = host == null || host._offlineMaintenanceMode;
            string mode = Field(req, "mode").Trim().ToLowerInvariant();
            string action = Field(req, "action").Trim().ToLowerInvariant();
            string note = Field(req, "note");
            string op = Field(req, "operationId");
            string expected = Field(req, "fingerprint");

            if (action == "move.with.vessel" || mode == "move.vessels")
                return host==null?AdminError("onlineOnly"):host.PlayerMoveRpc(req,mode);

            if (mode == "apply")
            {
                if (!Guid.TryParseExact(op, "N", out _)) return AdminError("operation");
                string prior = EconomyEngine.FindAdminReceipt(db, op);
                if (prior != null)
                    return prior == expected ? new Row { ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId } : AdminError("conflict");
                Row given = FindGrant(db, op, Field(req, "id"), expected);
                if (given != null) return given;
            }

            var onlinePlayers = BuildOnlinePlayerSet(host);
            bool IsPlayerOnline(Guid pid) => onlinePlayers != null && onlinePlayers.Contains(pid);

            Row BuildPlayerRow(PlayerRecord p) => PlayerRow(db, host, p, IsPlayerOnline(p.PlayerId));

            if (mode == "list" && action == "catalog")
            {
                if (host == null || isOffline) return AdminError("onlineOnly");
                return Guid.TryParse(Field(req, "id"), out Guid recipient) && db.Players.TryGetValue(recipient, out PlayerRecord to) && to != null
                    ? host.PlayerItemCatalog(req, to) : AdminError("invalid");
            }

            if (mode == "list")
            {
                string q = Field(req, "q").Trim();
                int offset = Math.Max(0, SimpleJson.GetInt(req, "offset", 0));
                int limit = Math.Max(1, Math.Min(50, SimpleJson.GetInt(req, "limit", 50)));
                var rows = new List<Row>();
                int total = 0;
                foreach (PlayerRecord p in db.Players.Values.OrderByDescending(x => IsPlayerOnline(x.PlayerId)).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (p == null) continue;
                    Row r = BuildPlayerRow(p);
                    if (q.Length > 0 &&
                        Convert.ToString(r["name"]).IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 &&
                        Convert.ToString(r["id"]).IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 &&
                        Convert.ToString(r["crew"]).IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    if (total++ >= offset && rows.Count < limit) rows.Add(r);
                }
                return new Row
                {
                    ["world"] = db.WorldId,
                    ["total"] = total,
                    ["offset"] = offset,
                    ["limit"] = limit,
                    ["rows"] = rows,
                    ["ports"] = (ports?.GetAllPorts() ?? WorldPortCatalog.Ports)
                        .Where(p => TryResolvePortPierDropPos(ports, p, out _))
                        .Select(p => new Row { ["id"] = p.PortIndex, ["name"] = p.Name })
                        .ToList(),
                };
            }

            if ((mode != "preview" && mode != "apply") || note.Length > 240 ||
                !Guid.TryParse(Field(req, "id"), out Guid playerId) ||
                !db.Players.TryGetValue(playerId, out PlayerRecord player) || player == null)
                return AdminError("invalid");

            if (action == "wallet") return PlayerWallet(db, host, req, player, mode);
            if (action == "grant") return isOffline ? AdminError("onlineOnly") : host.PlayerGrant(req, player, mode);
            if (action != "evacuate" && action != "purge") return AdminError("invalid");
            if (action == "purge" && !isOffline) return AdminError("offlineOnly");

            Row targetObj = SubObj(req, "target") ?? new Row();
            var blocked = new List<string>();
            bool onlineNow = IsPlayerOnline(playerId);

            if (action == "evacuate" && targetObj.ContainsKey("vesselId"))
            {
                if (!Guid.TryParse(Field(targetObj, "vesselId"), out var vid) || !db.Vessels.TryGetValue(vid, out var vessel))
                    return AdminError("target_vessel");
                if (onlineNow) blocked.Add("online");
                if (vessel.IsStored) blocked.Add("target_stored");
                if (vessel.WaterLevel >= .95f || vessel.RealPos.y < -5f) blocked.Add("vessel_sunk");
                bool force = SimpleJson.GetBool(targetObj, "forceForeign", false);
                if (!force && !RescueCrewMember(player, vessel)) blocked.Add("foreign_vessel");
                if (!TryEvacuationPose(player, vessel, out var pos, out var rot)) blocked.Add("unsupported_deck_frame");

                var plan = new Row
                {
                    ["world"] = db.WorldId, ["action"] = action, ["note"] = note, ["playerId"] = playerId.ToString("N"),
                    ["supportKind"] = (byte)player.SupportKind, ["supportVesselId"] = player.SupportVesselId.ToString("N"),
                    ["targetVesselId"] = vid.ToString("N"), ["targetBoat"] = vessel.BoatIndex,
                    ["targetVesselName"] = string.IsNullOrEmpty(vessel.CustomName) ?
                        (host?.VesselCatalog ?? vesselCatalogOverride ?? VesselCatalogService.Default).DescribeHull(vessel.PrefabIndex) : vessel.CustomName,
                    ["generation"] = vessel.Generation, ["forceForeign"] = force,
                    ["hullLocalX"] = pos.x, ["hullLocalY"] = pos.y, ["hullLocalZ"] = pos.z,
                    ["rotation"] = new[] { rot.x, rot.y, rot.z, rot.w },
                    ["crewId"] = player.CrewId.ToString("N"), ["ownerCrewId"] = vessel.OwnerCrewId.ToString("N")
                };
                string fingerprint = ComputeSha256Fingerprint(plan);
                if (mode == "preview")
                {
                    plan["fingerprint"] = fingerprint;
                    plan["blocked"] = blocked.ToArray();
                    plan["player"] = BuildPlayerRow(player);
                    plan["online"] = onlineNow;
                    return plan;
                }
                if (blocked.Count != 0 || fingerprint != expected) return AdminError("conflict");
                if (host == null) return new Row { ["ready"] = true };
                if (!skipAdminBaseline && !isOffline) host.WriteAndPruneCheckpoint(adminBaseline: true);
                host.Economy.CommitAdminPlayerEvacuateToVessel(op, fingerprint, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    playerId, vid, vessel.BoatIndex, pos, rot);
                return new Row { ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId };
            }

            if (action == "evacuate")
            {
                if (host != null && host._onlineSessionByPlayerId.TryGetValue(playerId, out uint flightSid) &&
                    host._sessionsById.TryGetValue(flightSid, out var moving) && host.PanelPlacementBlock(moving) is string placementBlock)
                    blocked.Add(placementBlock);
                int portId = SimpleJson.GetInt(targetObj, "portId", SimpleJson.GetInt(req, "port", -1));
                PlayerRecord near = null;
                string nearId = Field(targetObj, "nearPlayerId");
                if (nearId.Length > 0 && (!Guid.TryParse(nearId, out Guid nearGuid) ||
                    !db.Players.TryGetValue(nearGuid, out near) || near == null))
                    return AdminError("invalid");
                bool knownPos = TryPlayerRealPos(db, host, near ?? player, out Vector3 distancePos);
                PortCatalogEntry portEntry;
                bool foundPort;
                if (near != null)
                {
                    if (near.PlayerId == playerId) blocked.Add("self");
                    else if (!knownPos) blocked.Add("targetPosition");
                    int nearest = NearestPierPort(ports, distancePos);
                    foundPort = ports != null ? ports.TryGetPort(nearest, out portEntry) : WorldPortCatalog.TryGetPort(nearest, out portEntry);
                    if (!foundPort)
                    {
                        portEntry = WorldPortCatalog.Ports[0];
                        blocked.Add("port");
                    }
                }
                else if (portId >= 0)
                {
                    foundPort = ports != null ? ports.TryGetPort(portId, out portEntry) : WorldPortCatalog.TryGetPort(portId, out portEntry);
                    if (!foundPort) blocked.Add("port");
                }
                else
                {
                    Vector3 refPos = player.SupportPos;
                    if (onlineNow && host != null && host._onlineSessionByPlayerId.TryGetValue(playerId, out uint sid) &&
                        host._sessionsById.TryGetValue(sid, out WorldClientSession s) && s != null && IsFinite(s.Routing.RealPos))
                        refPos = s.Routing.RealPos;
                    else if (player.SupportKind == SupportAnchorKind.Vessel && db.Vessels.TryGetValue(player.SupportVesselId, out VesselRecord vr) && vr != null && IsFinite(vr.RealPos))
                        refPos = vr.RealPos;
                    int nearest = NearestPierPort(ports, refPos);
                    foundPort = ports != null ? ports.TryGetPort(nearest, out portEntry) : WorldPortCatalog.TryGetPort(nearest, out portEntry);
                    if (!foundPort) blocked.Add("port");
                }

                if (!TryResolvePortPierDropPos(ports, portEntry, out Vector3 shorePos)) blocked.Add("port");
                string sceneKey = portEntry.Region == 1 ? "Emerald" : portEntry.Region == 2 ? "Aestrin" : "AlAnkh";
                double distance = knownPos
                    ? Math.Sqrt(Math.Pow(distancePos.x - (double)shorePos.x, 2) + Math.Pow(distancePos.z - (double)shorePos.z, 2)) : -1;

                string fingerprint = ComputeSha256Fingerprint(new Row
                {
                    ["world"] = db.WorldId,
                    ["entity"] = "player",
                    ["action"] = "evacuate",
                    ["playerId"] = playerId.ToString("N"),
                    ["supportKind"] = (byte)player.SupportKind,
                    ["supportVesselId"] = player.SupportVesselId.ToString("N"),
                    ["portId"] = portEntry.PortIndex,
                    ["nearPlayerId"] = near != null ? near.PlayerId.ToString("N") : "",
                    ["note"] = note,
                });

                if (mode == "preview")
                {
                    return new Row
                    {
                        ["world"] = db.WorldId,
                        ["player"] = BuildPlayerRow(player),
                        ["portId"] = portEntry.PortIndex,
                        ["portName"] = portEntry.Name,
                        ["distanceMeters"] = Math.Round(distance),
                        ["distanceFrom"] = near != null ? "target" : "player",
                        ["nearPlayer"] = near?.Name ?? "",
                        ["online"] = onlineNow,
                        ["blocked"] = blocked.Distinct().ToArray(),
                        ["fingerprint"] = fingerprint,
                    };
                }

                if (blocked.Count > 0 || fingerprint != expected) return AdminError("conflict");
                if (host == null) return new Row { ["ready"] = true };

                if (!skipAdminBaseline && !host._offlineMaintenanceMode)
                    host.WriteAndPruneCheckpoint(adminBaseline: true);

                long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                host.Economy.CommitAdminPlayerEvacuate(op, fingerprint, nowUtcMs, playerId, (short)portEntry.PortIndex, sceneKey, shorePos);

                if (onlineNow && host._onlineSessionByPlayerId.TryGetValue(playerId, out uint sessId) &&
                    host._sessionsById.TryGetValue(sessId, out WorldClientSession liveSess) && liveSess != null)
                {
                    if (liveSess.CanAcceptLivePanelEvacuation)
                    {
                        long logicNowMs = host.CurrentLogicMs();
                        host.ApplyPlayerShoreRecovery(player, liveSess, portEntry, shorePos, logicNowMs);
                        liveSess.AwaitingPanelLanding = true;
                        // Notify the client before StepClustering so relocation begins before
                        // any new destination bubble assignment or leader election.
                        host._transport.SendToPeer(liveSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                        {
                            Kind = VesselLifecycleStateMsg.KindRecoveredVesselTeleport,
                            PoseEpoch = liveSess.PlayerPoseEpoch,
                            DestinationPortIndex = (short)portEntry.PortIndex,
                            Succeeded = true,
                            BoatIndex = 0,
                            RealPos = shorePos,
                        });
                        host.StepClustering(logicNowMs, forceRun: true);
                        host.BroadcastCrewRosterToAllPlaying();
                    }
                    else
                    {
                        // Connecting / pre-SpawnGrant session: update its routing position without
                        // advancing PlayerPoseEpoch or setting AwaitingPanelLanding so bootstrap
                        // lands cleanly at the evacuated port without deadlocking poses.
                        liveSess.Routing.RealPos = shorePos;
                        liveSess.AboardBoatIndex = 0;
                    }
                }

                return new Row
                {
                    ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId,
                    ["playerId"] = playerId.ToString("N"), ["portId"] = portEntry.PortIndex, ["portName"] = portEntry.Name, ["online"] = onlineNow,
                };
            }

            // action == "purge" (Stage 5.5: offline-only profile purge with verified backup)
            if (onlineNow) blocked.Add("online");
            if (HostCrewRecord.Read(db)?.OwnerPlayerId == playerId) blocked.Add("hostCrewOwner");

            bool includeTrashClones = SimpleJson.GetBool(targetObj, "includeTrashClones", false);
            bool disbandsCrew = false;
            CrewRecord crew = null;
            if (player.CrewId != Guid.Empty && db.Crews.TryGetValue(player.CrewId, out crew) && crew != null && !crew.IsGlobalSingleCrew)
            {
                disbandsCrew = crew.MemberPlayerIds.All(m => m == playerId);
            }
            if (RentalWal.HasActiveLease(db, playerId, disbandsCrew && crew != null ? crew.CrewId : Guid.Empty))
                blocked.Add("activeRental");

            var purgeVessels = new List<Guid>();
            var unclaimVessels = new List<Guid>();
            var tombstoneItems = new HashSet<uint>();
            int storedBlocked = 0;

            foreach (VesselRecord v in db.Vessels.Values)
            {
                if (v == null) continue;
                bool related = v.OriginalOwnerPlayerId == playerId || (disbandsCrew && crew != null && v.OwnerCrewId == crew.CrewId);
                if (!related) continue;
                if (v.AdminStored)
                {
                    if (includeTrashClones && v.StorageKind == 3 && v.IsDynamicClone)
                    {
                        purgeVessels.Add(v.VesselId);
                    }
                    else
                    {
                        storedBlocked++;
                    }
                }
                else if (disbandsCrew && crew != null && v.OwnerCrewId == crew.CrewId)
                {
                    bool otherAnchored = db.Players.Values.Any(o => o != null && o.PlayerId != playerId && o.SupportKind == SupportAnchorKind.Vessel && o.SupportVesselId == v.VesselId);
                    if (!otherAnchored && v.IsDynamicClone)
                        purgeVessels.Add(v.VesselId);
                    else
                        unclaimVessels.Add(v.VesselId);
                }
            }
            if (storedBlocked > 0) blocked.Add("admin_stored");

            // Collect items to tombstone: player's belt/hand items, attached items on purged vessels, and Personal items owned solely by this player.
            var purgedVesselSet = new HashSet<Guid>(purgeVessels);
            foreach (ItemRecord it in db.Items.Values)
            {
                if (it == null || it.Placement == ItemPlacementKind.Tombstone) continue;
                bool heldByTarget = ((it.Placement == ItemPlacementKind.PlayerBelt || it.Placement == ItemPlacementKind.PlayerHand) && it.HolderPlayerId == playerId) ||
                    (CargoCarrierIndex(it) >= 0 && it.CargoCarrierOwnerPlayerId == playerId);
                bool onPurgedVessel = false;
                foreach (Guid pv in purgedVesselSet)
                    if (db.IsItemAttachedToVessel(it, pv)) { onPurgedVessel = true; break; }
                if (heldByTarget || onPurgedVessel)
                    tombstoneItems.Add(it.ItemId);
            }
            if (player.BeltItemIds != null)
            {
                for (int i = 0; i < player.BeltItemIds.Length; i++)
                    if (player.BeltItemIds[i] != 0u && db.Items.ContainsKey(player.BeltItemIds[i]))
                        tombstoneItems.Add(player.BeltItemIds[i]);
            }
            // Also collect descendants of tombstoned items.
            bool added;
            do
            {
                added = false;
                foreach (ItemRecord it in db.Items.Values)
                {
                    if (it != null && it.Placement != ItemPlacementKind.Tombstone && it.ParentItemId != 0u &&
                        !tombstoneItems.Contains(it.ItemId) && tombstoneItems.Contains(it.ParentItemId))
                    {
                        tombstoneItems.Add(it.ItemId);
                        added = true;
                    }
                }
            } while (added);

            int ownedHouses = disbandsCrew && crew != null ? db.OwnedHouses.Values.Count(c => c == crew.CrewId) : 0;
            int activeContracts = db.Contracts.Values.Count(c => c != null && !c.Completed && !c.Abandoned &&
                ((disbandsCrew && crew != null && c.CrewId == crew.CrewId) || (c.OwnerPlayerId == playerId && !c.IsCrewContract)));

            purgeVessels.Sort();
            unclaimVessels.Sort();
            var tombstoneList = tombstoneItems.OrderBy(x => x).ToList();
            if (tombstoneList.Count > EconomyEngine.MaxAdminPurgeItems || purgeVessels.Count > EconomyEngine.MaxAdminPurgeVessels ||
                unclaimVessels.Count > EconomyEngine.MaxAdminPurgeVessels) blocked.Add("storage");

            bool nativeFixtureBlocked = false;
            var purgeBoatSet = new HashSet<ushort>();
            for (int i = 0; i < purgeVessels.Count; i++)
            {
                Guid pvid = purgeVessels[i];
                if (db.NativeLampSocketOwnership.HasVessel(pvid) ||
                    (host != null && host.BlocksPendingNativeLampVessel(pvid)))
                {
                    nativeFixtureBlocked = true;
                    break;
                }
                if (db.Vessels.TryGetValue(pvid, out VesselRecord pvr) && pvr != null && pvr.BoatIndex != 0)
                    purgeBoatSet.Add(pvr.BoatIndex);
            }
            if (!nativeFixtureBlocked && purgeBoatSet.Count > 0)
            {
                foreach (var surviving in db.Vessels.Values)
                {
                    if (surviving == null || surviving.Moorings == null || purgeVessels.Contains(surviving.VesselId)) continue;
                    bool mooredToPurged = false;
                    for (int m = 0; m < surviving.Moorings.Count; m++)
                    {
                        var rope = surviving.Moorings[m];
                        if (rope != null && rope.IsVesselTarget && purgeBoatSet.Contains(rope.TargetBoatIndex))
                        {
                            mooredToPurged = true;
                            break;
                        }
                    }
                    if (mooredToPurged &&
                        (db.NativeLampSocketOwnership.HasVessel(surviving.VesselId) ||
                         (host != null && host.BlocksPendingNativeLampVessel(surviving.VesselId))))
                    {
                        nativeFixtureBlocked = true;
                        break;
                    }
                }
            }
            if (!nativeFixtureBlocked)
            {
                for (int i = 0; i < tombstoneList.Count; i++)
                {
                    uint tid = tombstoneList[i];
                    if (db.IsNativeLampSocketEndpoint(tid) ||
                        (db.Items.TryGetValue(tid, out var ti) && ti != null &&
                         (ti.NativeWall.HasValue || ti.NativeSocket != NativeSocketKind.None)))
                    {
                        nativeFixtureBlocked = true;
                        break;
                    }
                }
            }
            if (nativeFixtureBlocked) blocked.Add("nativeFixture");

            string purgeFp = ComputeSha256Fingerprint(new Row
            {
                ["world"] = db.WorldId,
                ["entity"] = "player",
                ["action"] = "purge",
                ["playerId"] = playerId.ToString("N"),
                ["disbandsCrew"] = disbandsCrew,
                ["includeTrashClones"] = includeTrashClones,
                ["purgeVessels"] = purgeVessels.Select(g => g.ToString("N")).ToList(),
                ["unclaimVessels"] = unclaimVessels.Select(g => g.ToString("N")).ToList(),
                ["tombstoneCount"] = tombstoneList.Count,
                ["houses"] = ownedHouses,
                ["contracts"] = activeContracts,
                ["note"] = note,
            });

            if (mode == "preview")
            {
                return new Row
                {
                    ["world"] = db.WorldId,
                    ["player"] = BuildPlayerRow(player),
                    ["disbandsCrew"] = disbandsCrew,
                    ["purgeVessels"] = purgeVessels.Count,
                    ["unclaimVessels"] = unclaimVessels.Count,
                    ["tombstoneItems"] = tombstoneList.Count,
                    ["houses"] = ownedHouses,
                    ["contracts"] = activeContracts,
                    ["storedBlocked"] = storedBlocked,
                    ["blocked"] = blocked.Distinct().ToArray(),
                    ["requiresBackup"] = true,
                    ["offlineOnly"] = true,
                    ["confirmText"] = "PURGE",
                    ["fingerprint"] = purgeFp,
                };
            }

            string providedConfirm = Field(req, "confirm").Trim();
            if (blocked.Count > 0 || purgeFp != expected) return AdminError("conflict");
            if (!string.Equals(providedConfirm, "PURGE", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(providedConfirm, "DELETE", StringComparison.OrdinalIgnoreCase))
                return AdminError("conflict");
            if (string.IsNullOrWhiteSpace(Field(req, "backupId"))) return AdminError("backupRequired");
            if (host == null) return new Row { ["ready"] = true };

            var purgedVesselRefs = new List<KeyValuePair<Guid, ushort>>();
            for (int i = 0; i < purgeVessels.Count; i++)
                if (db.Vessels.TryGetValue(purgeVessels[i], out VesselRecord pv) && pv != null)
                    purgedVesselRefs.Add(new KeyValuePair<Guid, ushort>(pv.VesselId, pv.BoatIndex));

            long purgeNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            host.Economy.CommitAdminPlayerPurge(op, purgeFp, purgeNowMs, playerId, purgeVessels, unclaimVessels, tombstoneList);
            for (int i = 0; i < tombstoneList.Count; i++) host._liveMissionCargoItemIds.Remove(tombstoneList[i]);
            host.ModApi?.PruneOrphanedState(db);
            if (host.ModCompat != null)
            {
                if (purgedVesselRefs.Count > 0)
                {
                    for (int i = 0; i < purgedVesselRefs.Count; i++)
                        host.ModCompat.PruneDeletedEntities(
                            purgedVesselRefs[i].Value,
                            i == 0 ? tombstoneList : null,
                            purgedVesselRefs[i].Key,
                            i == 0 ? playerId : Guid.Empty);
                }
                else
                {
                    host.ModCompat.PruneDeletedEntities(0, tombstoneList, Guid.Empty, playerId);
                }
            }
            if (host._sessionsById.Count > 0)
            {
                host.BroadcastHouseOwnershipSyncToAll(0u, 0u);
                host.BroadcastCrewRosterToAllPlaying();
            }

            return new Row
            {
                ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId,
                ["playerId"] = playerId.ToString("N"), ["purgedVessels"] = purgeVessels.Count,
                ["unclaimedVessels"] = unclaimVessels.Count, ["tombstoneItems"] = tombstoneList.Count,
            };
        }

        // ------------------------------------------------------------------
        // Stage 5.4: entity == "dice" (live-only stuck table inspection & close)
        // ------------------------------------------------------------------

        private static Row DiceAdmin(WorldDatabase db, WorldServerHost host, Row req)
        {
            bool isLive = host != null && !host._offlineMaintenanceMode;
            string mode = Field(req, "mode").Trim().ToLowerInvariant();
            string action = Field(req, "action").Trim().ToLowerInvariant();
            string op = Field(req, "operationId");
            string expected = Field(req, "fingerprint");

            if (!isLive)
            {
                if (mode == "list")
                    return new Row { ["world"] = db.WorldId, ["total"] = 0, ["rows"] = new List<Row>(), ["liveOnly"] = true };
                return AdminError("unsupported");
            }

            if (mode == "apply")
            {
                if (!Guid.TryParseExact(op, "N", out _)) return AdminError("operation");
                string prior = EconomyEngine.FindAdminReceipt(db, op);
                if (prior != null)
                    return prior == expected ? new Row { ["applied"] = true, ["operationId"] = op } : AdminError("conflict");
            }

            var tables = host.Dice.ListTables();
            string PlayerName(Guid pid) => pid != Guid.Empty && db.Players.TryGetValue(pid, out var p) && p != null ? (p.Name ?? "") : "";

            Row BuildTableRow(DiceTableAdminSnapshot t) => new Row
            {
                ["id"] = t.TableId.ToString(CultureInfo.InvariantCulture),
                ["tableId"] = t.TableId,
                ["boat"] = t.BoatIndex,
                ["bubbleId"] = t.BubbleId,
                ["ownerId"] = t.OwnerPlayerId != Guid.Empty ? t.OwnerPlayerId.ToString("N") : "",
                ["owner"] = PlayerName(t.OwnerPlayerId),
                ["phase"] = t.Phase,
                ["stake"] = t.Stake,
                ["currency"] = t.CurrencyRegion,
                ["stakesPaid"] = t.StakesPaid,
                ["seats"] = t.SeatNames.ToArray(),
            };

            if (mode == "list")
            {
                return new Row
                {
                    ["world"] = db.WorldId,
                    ["total"] = tables.Count,
                    ["rows"] = tables.Select(BuildTableRow).ToList(),
                };
            }

            if ((mode != "preview" && mode != "apply") || action != "close") return AdminError("invalid");
            if (!uint.TryParse(Field(req, "id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint tableId) || tableId == 0u)
                return AdminError("invalid");

            var target = tables.FirstOrDefault(t => t.TableId == tableId);
            if (target == null) return AdminError("invalid");

            string fp = ComputeSha256Fingerprint(new Row
            {
                ["world"] = db.WorldId,
                ["entity"] = "dice",
                ["tableId"] = target.TableId,
                ["revision"] = target.Revision,
                ["phase"] = target.Phase,
                ["stakesPaid"] = target.StakesPaid,
            });

            if (mode == "preview")
            {
                return new Row
                {
                    ["world"] = db.WorldId,
                    ["table"] = BuildTableRow(target),
                    ["willRefund"] = target.StakesPaid && target.Stake > 0,
                    ["blocked"] = Array.Empty<string>(),
                    ["fingerprint"] = fp,
                };
            }

            if (fp != expected) return AdminError("conflict");

            long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!host.Dice.AdminCloseTable(tableId, nowUtcMs, out uint affectedBubbleId, out List<Guid> refunded))
                return AdminError("conflict");

            // Broadcast updated DiceBaselineMsg to the affected bubble (or all playing peers if bubbleId == 0).
            if (affectedBubbleId != 0u && host.Clusterer.CurrentBubbles.TryGetValue(affectedBubbleId, out ActiveBubble bubble) && bubble != null)
            {
                var baseline = new DiceBaselineMsg
                {
                    Revision = host.Dice.MaxRevision,
                    Tables = host.Dice.GetBubbleTableIds(affectedBubbleId),
                };
                for (int i = 0; i < bubble.MemberNetIds.Count; i++)
                {
                    if (host._sessionsByNetId.TryGetValue(bubble.MemberNetIds[i], out WorldClientSession mSess) &&
                        mSess != null && mSess.Stage == PeerJoinStage.Playing)
                    {
                        host._transport.SendToPeer(mSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, baseline);
                    }
                }
            }
            else
            {
                foreach (WorldClientSession peer in host._sessionsById.Values)
                {
                    if (peer == null || peer.Stage != PeerJoinStage.Playing) continue;
                    host._transport.SendToPeer(peer.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new DiceBaselineMsg
                    {
                        Revision = host.Dice.MaxRevision,
                        Tables = host.Dice.GetBubbleTableIds(peer.Routing.BubbleId),
                    });
                }
            }

            if (refunded != null && refunded.Count > 0)
            {
                for (int i = 0; i < refunded.Count; i++)
                {
                    host.BroadcastWalletStateToCrew(refunded[i], excludeSessionId: 0u);
                    if (host._onlineSessionByPlayerId.TryGetValue(refunded[i], out uint rSid) &&
                        host._sessionsById.TryGetValue(rSid, out WorldClientSession rSess) &&
                        rSess != null && rSess.Stage == PeerJoinStage.Playing)
                    {
                        host.SendPersonalWalletSnapshot(rSess);
                    }
                }
            }

            host.Economy.CommitAdminReceiptOnly(op, fp, nowUtcMs);

            return new Row
            {
                ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId,
                ["tableId"] = tableId, ["refundedCount"] = refunded != null ? refunded.Count : 0,
            };
        }
    }
}
