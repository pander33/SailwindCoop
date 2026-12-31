using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace SailwindCoop.WorldServer
{
    // Missions of all crews, and the way out when one cannot be finished in the game.
    public sealed partial class WorldServerHost
    {
        private const int MaxMissionCandidates = 50;

        private static string MissionKind(MissionEntry m) => m.PostalKind != 0 ? "postal" : m.ModFlags != 0 || m.ModModifiers != 0 || m.ModOffered != 0 ? "modded" : "native";

        private sealed class MissionView
        {
            internal CrewRecord Crew;
            internal MissionEntry Entry;
            internal string Id, Kind;
            internal bool Arriving; // the port is still putting its crates on the pier
            internal MissionCargo.State Cargo;
            internal string[] Problems;
        }

        private static MissionView ViewMission(WorldDatabase db, WorldServerHost host, ServerConfig cfg, CrewRecord crew, MissionEntry entry,
            IReadOnlyList<ItemRecord> slotted = null)
        {
            var view = new MissionView
            {
                Crew = crew, Entry = entry, Kind = MissionKind(entry), Arriving = host != null && host.IsFreightArriving(crew.CrewId, entry.MissionIndex),
                Id = crew.CrewId.ToString("N") + ":" + entry.MissionIndex.ToString(CultureInfo.InvariantCulture),
                Cargo = MissionCargo.Look(db, crew, entry, slotted),
            };
            view.Problems = MissionCargo.Problems(db, view.Cargo, entry, crew, view.Kind == "native", view.Arriving, cfg.MissionTimerMode != ServerConfig.NoDeadline);
            return view;
        }

        private bool IsFreightArriving(Guid crew, int slot) => slot < CrewMissionStateMsg.MaxMissions && _sessionsById.Values.Any(s =>
            s.SpawningFreight[slot].Crew == crew && s.SpawningFreight[slot].OwnsIssue(s, s.SpawningFreight[slot].Id) &&
            Database.ServerTick < s.SpawningFreight[slot].WaitUntilTick);

        private bool IsMissionBusy(Guid crew, int slot, IEnumerable<uint> crates)
        {
            if (IsFreightArriving(crew, slot)) return true;
            var ids = new HashSet<uint>(crates);
            return _deliveries.Values.Any(d => d.Crew == crew && d.BoundJournal?.MissionIndex == slot || d.Item > 0 && ids.Contains((uint)d.Item)) ||
                ids.Any(BlocksLegacyAtomicBoundMission);
        }

        private static Row MissionAdmin(WorldDatabase db, WorldServerHost host, ServerConfig cfg, Row req, PortCatalogService portCatalogOverride,
            VesselCatalogService vesselCatalogOverride, ItemCatalogService itemCatalogOverride)
        {
            PortCatalogService ports = host?.Ports ?? portCatalogOverride;
            VesselCatalogService vessels = host?.VesselCatalog ?? vesselCatalogOverride ?? VesselCatalogService.Default;
            ItemCatalogService names = host?.ItemCatalog ?? itemCatalogOverride ?? ItemCatalogService.Default;
            cfg = host?.Config ?? cfg ?? new ServerConfig();
            string mode = Field(req, "mode").Trim().ToLowerInvariant(), action = Field(req, "action").Trim().ToLowerInvariant();
            if (mode == "apply")
            {
                Row replay = AdminReplayReply(db, req);
                if (replay != null) return replay;
            }
            bool deadlines = cfg.MissionTimerMode != ServerConfig.NoDeadline;
            bool TryPort(int id, out PortCatalogEntry port) => ports != null ? ports.TryGetPort(id, out port) : WorldPortCatalog.TryGetPort(id, out port);
            string PortName(int id) => TryPort(id, out PortCatalogEntry port) ? port.Name : "#" + id;
            string PlayerName(Guid id) => db.Players.TryGetValue(id, out PlayerRecord p) ? p.Name ?? "" : "";

            Row MissionRow(MissionView m) => new Row
            {
                ["id"] = m.Id, ["crew"] = m.Crew.Name ?? "", ["crewId"] = m.Crew.CrewId.ToString("N"), ["kind"] = m.Kind, ["source"] = "journal",
                ["good"] = names.DescribeItem(m.Entry.GoodPrefabIndex), ["delivered"] = m.Entry.DeliveredGoods, ["total"] = m.Entry.GoodCount,
                ["from"] = PortName(m.Entry.OriginPort), ["to"] = PortName(m.Entry.DestinationPort),
                ["dueDay"] = m.Entry.DueDay, ["daysLeft"] = deadlines ? (object)(m.Entry.DueDay - db.GameDay) : null, ["price"] = m.Entry.TotalPrice,
                ["crates"] = new Row { ["live"] = m.Cargo.Live, ["held"] = m.Cargo.Held, ["hidden"] = m.Cargo.Hidden, ["missing"] = m.Cargo.Missing },
                ["problems"] = m.Problems,
            };
            Row ContractRow(ContractRecord c)
            {
                bool hasPhysicalCargo = c.CargoItemIds != null && c.CargoItemIds.Count > 0;
                int live = 0, held = 0, hidden = 0;
                if (hasPhysicalCargo)
                    foreach (uint itemId in c.CargoItemIds.Distinct())
                    {
                        if (!db.Items.TryGetValue(itemId, out ItemRecord item) || item == null || item.Placement == ItemPlacementKind.Tombstone) continue;
                        if (MissionCargo.IsHeld(db, MissionCargo.Outermost(db, item), out _)) held++;
                        else if (db.IsItemAnchoredToStoredVessel(item)) hidden++;
                        else live++;
                    }
                return new Row
                {
                    ["id"] = c.ContractId.ToString("N"), ["crew"] = db.Crews.TryGetValue(c.CrewId, out CrewRecord owner) ? owner.Name ?? "" : PlayerName(c.OwnerPlayerId),
                    ["crewId"] = c.CrewId == Guid.Empty ? "" : c.CrewId.ToString("N"), ["kind"] = "contract", ["source"] = "contract",
                    ["good"] = names.DescribeItem(c.GoodPrefabIndex), ["delivered"] = c.DeliveredCount, ["total"] = c.GoodCount,
                    ["from"] = PortName(c.OriginPortId), ["to"] = PortName(c.DestinationPortId),
                    ["dueDay"] = c.DueDay, ["daysLeft"] = deadlines ? (object)(c.DueDay - db.GameDay) : null, ["price"] = c.TotalPrice,
                    ["crates"] = new Row
                    {
                        ["live"] = hasPhysicalCargo ? (object)live : null,
                        ["held"] = hasPhysicalCargo ? (object)held : null,
                        ["hidden"] = hasPhysicalCargo ? (object)hidden : null,
                        ["missing"] = hasPhysicalCargo ? (object)Math.Max(0, c.GoodCount - c.DeliveredCount - live - held - hidden) : null,
                    },
                    ["problems"] = Array.Empty<string>(),
                };
            }

            if (mode == "list")
            {
                int offset = Math.Max(0, SimpleJson.GetInt(req, "offset", 0)), limit = Math.Max(1, Math.Min(50, SimpleJson.GetInt(req, "limit", 50)));
                bool problemsOnly = SimpleJson.GetBool(req, "problemsOnly", false);
                Guid.TryParse(Field(req, "crewId"), out Guid only);
                List<ItemRecord> slotted = MissionCargo.Slotted(db);
                var rows = db.Crews.Values.Where(c => c != null && (only == Guid.Empty || c.CrewId == only))
                    .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.CrewId)
                    .SelectMany(c => c.SavedMissions.OrderBy(m => m.MissionIndex).Select(m => ViewMission(db, host, cfg, c, m, slotted)))
                    .Where(m => !problemsOnly || m.Problems.Length > 0).Select(MissionRow).ToList();
                if (!problemsOnly)
                    rows.AddRange(db.Contracts.Values.Where(c => c != null && !c.Completed && !c.Abandoned && (only == Guid.Empty || c.CrewId == only))
                        .OrderBy(c => c.ContractId).Select(ContractRow));
                return new Row
                {
                    ["world"] = db.WorldId, ["total"] = rows.Count, ["offset"] = offset, ["limit"] = limit, ["rows"] = rows.Skip(offset).Take(limit).ToList(),
                    ["crews"] = db.Crews.Values.Where(c => c != null && c.SavedMissions.Count > 0).OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(c => new Row { ["id"] = c.CrewId.ToString("N"), ["name"] = c.Name ?? "" }).ToList(),
                };
            }

            if (mode != "detail" && mode != "preview" && mode != "apply" || Field(req, "note").Length > 240 ||
                mode != "detail" && action != "rebind" && action != "settle" && action != "cancel") return AdminError("invalid");
            string id = Field(req, "id");
            if (Guid.TryParseExact(id, "N", out Guid contractId) && db.Contracts.TryGetValue(contractId, out ContractRecord contract) && contract != null)
                return mode == "apply" ? AdminError("conflict") : new Row
                {
                    ["world"] = db.WorldId, ["mission"] = ContractRow(contract), ["blocked"] = new[] { "unsupported_mission" }, ["warnings"] = Array.Empty<string>(),
                    ["crates"] = new List<Row>(), ["candidates"] = new List<Row>(), ["free"] = 0, ["fingerprint"] = "",
                };
            string[] parts = id.Split(':');
            if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out Guid crewId) || !db.Crews.TryGetValue(crewId, out CrewRecord crew) ||
                !byte.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out byte slot)) return AdminError("invalid");
            int at = crew.SavedMissions.FindIndex(m => m.MissionIndex == slot);
            if (at < 0) return AdminError(mode == "apply" ? "conflict" : "invalid");

            MissionView view = ViewMission(db, host, cfg, crew, crew.SavedMissions[at]);
            MissionEntry entry = view.Entry;
            bool recorded = EconomyEngine.TryFreight(db, crewId, entry, out Guid freightId, out uint[] listed, out bool fits);
            var blocked = new List<string>();
            if (view.Kind != "native" || entry.GoodCount <= 0 || !fits) blocked.Add("unsupported_mission");
            if (HasCargoCreditRules(db, host, cfg)) blocked.Add("mod_rules");
            if (host != null && host.IsMissionBusy(crewId, slot, view.Cargo.Crates.Select(c => c.ItemId))) blocked.Add("delivery_pending");
            // A record that forgot a delivered crate must not make room for one more.
            int free = Math.Min(view.Cargo.Missing, recorded ? EconomyEngine.FreeFreightPlaces(db, entry, listed) : view.Cargo.Missing);
            HashSet<uint> taken = null;
            ServerModCompatCoordinator compat = host?.ModCompat;
            if (compat == null && (cfg?.OwnerBoundFinancedCargo == true || db.Sidecars.ContainsKey("compat:owner_bound_cargo.v1")))
                compat = new ServerModCompatCoordinator(db, cfg ?? new ServerConfig());

            List<string> CrateBlocks(ItemRecord item)
            {
                var why = new List<string>();
                if (item == null || item.Placement == ItemPlacementKind.Tombstone) { why.Add("invalid"); return why; }
                taken = taken ?? MissionCargo.TakenByOthers(db, crewId, slot);
                if (item.PrefabIndex != entry.GoodPrefabIndex) why.Add("wrong_good");
                if (!listed.Contains(item.ItemId) && (taken.Contains(item.ItemId) ||
                    item.MissionIndex >= 0 && MissionCargo.TryOpenMission(db, item, out Guid owner, out byte other) && (owner != crewId || other != slot))) why.Add("other_mission");
                bool held = MissionCargo.IsHeld(db, item, out Guid holder);
                if (held && host != null && host._sessionsById.Values.Any(s => s.PlayerId == holder)) why.Add("held_online");
                else if (held || item.Placement != ItemPlacementKind.WorldShore && item.Placement != ItemPlacementKind.VesselDeck ||
                    item.ParentItemId != 0 || item.Nailed || !IsFinite(item.LocalPos) || !IsFinite(item.LocalRot) ||
                    item.Placement == ItemPlacementKind.VesselDeck && (!db.Vessels.TryGetValue(item.VesselId, out VesselRecord shipCheck) || shipCheck == null)) why.Add("not_loose");
                if (db.IsItemAnchoredToStoredVessel(item)) why.Add("target_stored");
                if (!item.IsSold || item.UnpaidPurchase || item.BeforeSale != null) why.Add("pending_trade");
                if (IsCarrierProtected(db, host, cfg, item)) why.Add("carrier");
                if (IsCreditProtected(db, host, cfg, item.ItemId, compat)) why.Add("credit");
                if (host != null && !host._offlineMaintenanceMode && host.IsDeckAuthorityPending(itemId: item.ItemId)) why.Add("authority");
                return why;
            }
            Row PlaceRow(ItemRecord item)
            {
                ItemRecord root = MissionCargo.Outermost(db, item);
                bool held = MissionCargo.IsHeld(db, root, out Guid holder);
                VesselRecord ship = null;
                if (!held && root.VesselId != Guid.Empty && root.Placement != ItemPlacementKind.WorldShore) db.Vessels.TryGetValue(root.VesselId, out ship);
                Vector3 pos = ship != null ? ship.RealPos : root.LocalPos;
                return new Row
                {
                    ["id"] = item.ItemId, ["name"] = names.DescribeItem(item.PrefabIndex),
                    ["owner"] = item.AccessMode == ItemAccessMode.Personal ? PlayerName(item.OwnerPlayerId) :
                        item.AccessMode == ItemAccessMode.Crew && db.Crews.TryGetValue(item.OwnerCrewId, out CrewRecord c) ? c.Name ?? "" : "",
                    ["holder"] = held ? PlayerName(holder) : "", ["boat"] = ship != null ? (object)ship.BoatIndex : null,
                    ["ship"] = ship == null ? "" : !string.IsNullOrWhiteSpace(ship.CustomName) ? ship.CustomName : vessels.DescribeHull(ship.PrefabIndex),
                    ["hidden"] = ship != null && ship.IsStored, ["place"] = held || !IsFinite(pos) ? "" : WorldPortCatalog.FormatLocationHint(pos),
                };
            }

            if (mode == "detail")
            {
                TryPort(entry.DestinationPort, out PortCatalogEntry goal);
                var candidates = new List<KeyValuePair<double, Row>>();
                if (blocked.Count == 0 || blocked.Count == 1 && blocked[0] == "delivery_pending")
                    foreach (ItemRecord item in db.Items.Values)
                    {
                        if (item == null || item.PrefabIndex != entry.GoodPrefabIndex || item.Placement == ItemPlacementKind.Tombstone) continue;
                        bool mine = listed.Contains(item.ItemId);
                        if (mine && MissionCargo.IsUsable(db, item, crew, slot) || !recorded && MissionCargo.IsUsable(db, item, crew, slot) || CrateBlocks(item).Count > 0) continue;
                        VesselRecord ship = null;
                        if (item.Placement == ItemPlacementKind.VesselDeck) db.Vessels.TryGetValue(item.VesselId, out ship);
                        bool own = ship != null && ship.OwnerCrewId == crewId;
                        Row row = PlaceRow(item);
                        row["reason"] = mine ? "wrong_owner" : own ? "own_ship" : "nearby";
                        double far = AdminDistance(ship != null ? ship.RealPos : item.LocalPos, new Vector3(goal.X, 0, goal.Z));
                        candidates.Add(new KeyValuePair<double, Row>((mine ? 0 : own ? 1e9 : 2e9) + (far < 1e8 ? far : 1e8), row));
                    }
                return new Row
                {
                    ["world"] = db.WorldId, ["mission"] = MissionRow(view), ["blocked"] = blocked.ToArray(), ["free"] = free,
                    ["crates"] = view.Cargo.Crates.Select(item =>
                    {
                        Row row = PlaceRow(item);
                        row["problem"] = MissionCargo.IsUsable(db, item, crew, slot) ? "" : "crate_access";
                        return row;
                    }).ToList(),
                    ["candidates"] = candidates.OrderBy(c => c.Key).ThenBy(c => (uint)c.Value["id"]).Take(MaxMissionCandidates).Select(c => c.Value).ToList(),
                };
            }

            if (action != "rebind")
                return CloseMission(db, host, cfg, req, mode, action, view, listed, freightId, ports ?? new PortCatalogService(), blocked, MissionRow);

            // Attach cargo.
            List<string> wanted = StringList(SubObj(req, "target"), "items");
            var chosen = new List<uint>();
            foreach (string text in wanted)
                if (uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out uint item) && item != 0 && !chosen.Contains(item)) chosen.Add(item);
            if (chosen.Count == 0 || chosen.Count != wanted.Count || chosen.Count > MaxBatchItems) return AdminError("invalid");
            bool supported = !blocked.Contains("unsupported_mission"); // no other reason matters then
            var facts = new List<string>();
            var added = new List<uint>();
            var changed = new List<ItemRecord>();
            foreach (uint item in chosen)
            {
                db.Items.TryGetValue(item, out ItemRecord crate);
                if (supported) blocked.AddRange(CrateBlocks(crate));
                if (crate == null) continue;
                facts.Add(string.Join("/", item, crate.PrefabIndex, (byte)crate.Placement, crate.VesselId.ToString("N"), (byte)crate.AccessMode,
                    crate.OwnerPlayerId.ToString("N"), crate.OwnerCrewId.ToString("N"), crate.MissionIndex, crate.ItemRevision, crate.LifecycleRevision));
                bool there = recorded ? listed.Contains(item) : MissionCargo.IsUsable(db, crate, crew, slot);
                if (there && MissionCargo.IsUsable(db, crate, crew, slot)) continue;
                if (!there) added.Add(item);
                changed.Add(crate);
            }
            if (supported && added.Count > free) blocked.Add("count");
            if (changed.Count == 0 && blocked.Count == 0) blocked.Add("unchanged");
            string fingerprint = ComputeSha256Fingerprint(new Row
            {
                ["world"] = db.WorldId, ["entity"] = "mission", ["action"] = action, ["id"] = id, ["note"] = Field(req, "note"),
                ["entry"] = MissionText(entry), ["freight"] = freightId.ToString("N"), ["listed"] = listed.Select(i => (object)(long)i).ToList(), ["crates"] = facts,
            });
            if (mode == "preview")
                return new Row
                {
                    ["world"] = db.WorldId, ["mission"] = MissionRow(view), ["affectedCount"] = changed.Count, ["free"] = free, ["warnings"] = Array.Empty<string>(),
                    ["blocked"] = blocked.Distinct().ToArray(), ["requiresBackup"] = false, ["offlineOnly"] = false, ["confirmText"] = "", ["fingerprint"] = fingerprint,
                };
            if (blocked.Count != 0 || fingerprint != Field(req, "fingerprint")) return AdminError("conflict");
            if (host == null) return new Row { ["ready"] = true };

            string op = Field(req, "operationId");
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var after = changed.Select(crate =>
            {
                ItemRecord row = crate.Clone();
                row.MissionIndex = slot;
                ItemAccessPolicyEngine.SetAccess(row, ItemAccessMode.Crew, crewId);
                row.ItemRevision++;
                row.LifecycleRevision++;
                row.LastTickUtcMs = now;
                return row;
            }).ToArray();
            host.Economy.CommitAdminMissionChange(op, fingerprint, now, new AdminMissionChange
            {
                Kind = AdminMissionChange.Rebind, Crew = crewId, Slot = slot, Journal = crew.SavedMissions.ToArray(),
                Freight = EconomyEngine.FreightWith(db, crewId, slot, added), Rows = after, Release = after.Select(r => r.ItemId).ToArray(),
            });
            host.RequestCheckpoint();
            foreach (ItemRecord row in after) host._liveMissionCargoItemIds.Add(row.ItemId);
            // The journal first: a client looks up the slot when the crate appears.
            host.BroadcastCrewMissions(crewId, 0u, false, 0, 0, 0, 0, false);
            foreach (ItemRecord row in after)
            {
                VesselRecord ship = null;
                if (row.Placement == ItemPlacementKind.VesselDeck) db.Vessels.TryGetValue(row.VesselId, out ship);
                host.RespawnItems(WithContents(db, row.ItemId), ship, row.LocalPos, removeOldFirst: true);
            }
            return new Row { ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId, ["id"] = id, ["affected"] = after.Length };
        }

        // "settle" pays what the crew would get for handing in the rest today, "cancel" pays and costs nothing. Both take the crates away.
        private static Row CloseMission(WorldDatabase db, WorldServerHost host, ServerConfig cfg, Row req, string mode, string action, MissionView view,
            uint[] listed, Guid freightId, PortCatalogService ports, List<string> blocked, Func<MissionView, Row> missionRow)
        {
            CrewRecord crew = view.Crew;
            MissionEntry entry = view.Entry;
            bool pays = action == "settle";
            Row target = SubObj(req, "target");
            string wanted = Field(target, "playerId");
            Guid payee = Guid.Empty;
            if (target != null && target.Keys.Any(k => !pays || k != "playerId") || wanted.Length > 0 && !Guid.TryParseExact(wanted, "N", out payee)) return AdminError("invalid");

            var facts = new List<string>();
            var ids = new HashSet<uint>(view.Cargo.Crates.Select(c => c.ItemId));
            var why = new List<string>();
            ServerModCompatCoordinator compat = host?.ModCompat;
            if (compat == null && (cfg?.OwnerBoundFinancedCargo == true || db.Sidecars.ContainsKey("compat:owner_bound_cargo.v1")))
                compat = new ServerModCompatCoordinator(db, cfg ?? new ServerConfig());
            foreach (ItemRecord crate in view.Cargo.Crates)
            {
                facts.Add(crate.ItemId + "/" + crate.ItemRevision + "/" + crate.LifecycleRevision + "/" + (byte)crate.Placement);
                ItemRecord root = MissionCargo.Outermost(db, crate);
                if (MissionCargo.IsHeld(db, root, out Guid holder) && host != null && host._sessionsById.Values.Any(s => s.PlayerId == holder)) why.Add("held_online");
                if (IsCarrierProtected(db, host, cfg, crate)) why.Add("carrier");
                if (IsCreditProtected(db, host, cfg, crate.ItemId, compat)) why.Add("credit");
                if (host != null && !host._offlineMaintenanceMode && host.IsDeckAuthorityPending(itemId: crate.ItemId)) why.Add("authority");
            }
            if (db.Items.Values.Any(i => i != null && i.ParentItemId != 0 && i.Placement != ItemPlacementKind.Tombstone && ids.Contains(i.ParentItemId))) why.Add("container");

            int money = 0, rep = 0, late = 0, currency = -1, balance = 0;
            string recipient = "";
            CrewRecord treasury = null;
            PlayerRecord player = null;
            var regions = new List<int>();
            if (pays)
            {
                if (!PreparedMissionPorts.TryResolve(ports, entry.OriginPort, true, out PortCatalogEntry from) ||
                    !PreparedMissionPorts.TryResolve(ports, entry.DestinationPort, true, out PortCatalogEntry to)) why.Add("port");
                else
                {
                    currency = to.Region;
                    regions.Add(to.Region);
                    if (from.Region != to.Region) regions.Add(from.Region);
                }
                if (!EconomyEngine.TryPreparedFreightRewardInputs(entry, out int price, out float baseRep)) why.Add("reward");
                else
                {
                    // Crate by crate, as in a normal delivery: rounding the sum once would pay something else.
                    late = cfg.MissionTimerMode == ServerConfig.NoDeadline ? 0 : (int)Math.Max(0L, Math.Min(10L, (long)db.GameDay - entry.DueDay));
                    EconomyEngine.CalculatePreparedFreightRewardV1(price, baseRep, late, out int each, out int eachRep);
                    long left = Math.Max(0, entry.GoodCount - entry.DeliveredGoods);
                    money = (int)Math.Min(int.MaxValue, left * each);
                    rep = (int)Math.Min(int.MaxValue, left * eachRep);
                }
                db.Players.TryGetValue(crew.LeaderPlayerId, out PlayerRecord leader);
                if (leader == null || leader.CrewId != crew.CrewId)
                    leader = crew.MemberPlayerIds.Select(m => db.Players.TryGetValue(m, out PlayerRecord p) ? p : null).FirstOrDefault(p => p != null);
                if (leader != null && EconomyEngine.SharesTreasury(crew, cfg.IsSingleCrewMode)) treasury = crew;
                if (treasury != null) { recipient = treasury.Name ?? ""; player = leader; }
                else if (payee != Guid.Empty && crew.MemberPlayerIds.Contains(payee) && db.Players.TryGetValue(payee, out player) && player != null) recipient = player.Name ?? "";
                else { player = null; why.Add("recipient"); }
                if (player != null && host != null && IsWalletHeld(host, player.PlayerId)) why.Add("recovering");
                if (currency >= 0 && player != null) balance = (treasury?.Treasury ?? player.Currencies)[currency];
            }
            if (!blocked.Contains("unsupported_mission")) blocked.AddRange(why); // no other reason matters then

            AdminMissionChange.ReputationAfter[] plannedRep = pays
                ? EconomyEngine.ReputationWith(db, crew, rep, regions)
                : Array.Empty<AdminMissionChange.ReputationAfter>();
            List<object> repFacts = plannedRep
                .OrderBy(r => r.Player.ToString("N"), StringComparer.Ordinal).ThenBy(r => r.Region)
                .Select(r => (object)(r.Player.ToString("N") + ":" + r.Region + ":" + r.Value))
                .ToList();

            string fingerprint = ComputeSha256Fingerprint(new Row
            {
                ["world"] = db.WorldId, ["entity"] = "mission", ["action"] = action, ["id"] = view.Id, ["note"] = Field(req, "note"),
                ["entry"] = MissionText(entry), ["freight"] = freightId.ToString("N"), ["listed"] = listed.Select(i => (object)(long)i).ToList(), ["crates"] = facts,
                ["money"] = money, ["reputation"] = rep, ["currency"] = currency, ["balance"] = balance, ["repAfter"] = repFacts,
                ["treasury"] = (treasury?.CrewId ?? Guid.Empty).ToString("N"), ["player"] = (treasury == null && player != null ? player.PlayerId : Guid.Empty).ToString("N"),
            });
            if (mode == "preview")
            {
                var reply = new Row
                {
                    ["world"] = db.WorldId, ["mission"] = missionRow(view), ["cratesRemoved"] = ids.Count, ["warnings"] = Array.Empty<string>(),
                    ["blocked"] = blocked.Distinct().ToArray(), ["requiresBackup"] = false, ["offlineOnly"] = false, ["confirmText"] = "", ["fingerprint"] = fingerprint,
                };
                if (!pays) return reply;
                reply["money"] = money; reply["currency"] = currency; reply["reputation"] = rep; reply["daysLate"] = late;
                reply["shared"] = treasury != null; reply["recipient"] = recipient;
                reply["recipients"] = treasury != null ? new List<Row>() : crew.MemberPlayerIds.Where(m => db.Players.ContainsKey(m)).Select(m => new Row
                {
                    ["id"] = m.ToString("N"), ["name"] = db.Players[m].Name ?? "", ["online"] = host != null && host._sessionsById.Values.Any(s => s.PlayerId == m),
                }).ToList();
                return reply;
            }
            if (blocked.Count != 0 || fingerprint != Field(req, "fingerprint")) return AdminError("conflict");
            if (host == null) return new Row { ["ready"] = true };

            string op = Field(req, "operationId");
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            MissionEntry[] journal = crew.SavedMissions.Where(m => m.MissionIndex != entry.MissionIndex).ToArray();
            host.Economy.CommitAdminMissionChange(op, fingerprint, now, new AdminMissionChange
            {
                Kind = pays ? AdminMissionChange.Settle : AdminMissionChange.Cancel, Crew = crew.CrewId, Slot = entry.MissionIndex, Journal = journal,
                Rows = EconomyEngine.CloseCrates(db, listed, view.Cargo.Crates, pays ? "MissionDeliver" : "MissionAbandon", now),
                Treasury = treasury?.CrewId ?? Guid.Empty, Player = pays && treasury == null ? player.PlayerId : Guid.Empty,
                Currency = currency, Balance = pays ? WalFactsCodec.SaturatingAdd(balance, money) : 0,
                Reputation = pays ? EconomyEngine.ReputationWith(db, crew, rep, regions) : Array.Empty<AdminMissionChange.ReputationAfter>(),
            });
            host.RequestCheckpoint();
            host.ReleaseHooks(ids);
            foreach (WorldClientSession s in host._sessionsById.Values)
                if (freightId != Guid.Empty && s.SpawningFreight[entry.MissionIndex].Id == freightId) s.SpawningFreight[entry.MissionIndex] = default;
            foreach (uint id in ids)
            {
                host._liveMissionCargoItemIds.Remove(id);
                host.ClearAllPeersEvictedLiveItem(id);
                host.RetireMissionRelease(id, pays ? "The mission was counted as delivered." : "Mission abandoned.");
                host.PublishItemUpdate(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = unchecked((int)id) });
            }
            if (pays)
            {
                host.BroadcastWalletStateToCrew(player.PlayerId, 0u, refreshRoster: true);
                // It also keeps an old client from sending its old reputation back.
                host.BroadcastPreparedMissionCommit(crew, journal, now, (byte)currency, money, regions.Count > 1 ? regions[1] : -1, rep, complete: true);
            }
            else host.BroadcastCrewMissions(crew.CrewId, 0u, false, 0, 0, 0, 0, false);
            return new Row
            {
                ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId, ["id"] = view.Id, ["affected"] = ids.Count,
                ["money"] = money, ["currency"] = currency, ["recipient"] = recipient,
            };
        }

        // A rescue in progress has set this balance aside and will write it back.
        private static bool IsWalletHeld(WorldServerHost host, Guid player)
        {
            WorldClientSession session = null;
            if (host._onlineSessionByPlayerId.TryGetValue(player, out uint id)) host._sessionsById.TryGetValue(id, out session);
            return session?.NativeRescue?.HoldingWallet == true || session?.NativeRescue?.WaitingForShore == true || host.IsSharedCheckoutWalletRecovering(player);
        }

        /// <summary>The item and everything inside it, the container first.</summary>
        private static List<uint> WithContents(WorldDatabase db, uint root)
        {
            var found = new List<uint> { root };
            for (int i = 0; i < found.Count; i++)
                found.AddRange(db.Items.Values.Where(x => x != null && x.ParentItemId == found[i] && x.Placement != ItemPlacementKind.Tombstone && !found.Contains(x.ItemId))
                    .Select(x => x.ItemId).ToList());
            return found;
        }

        private static string MissionText(MissionEntry entry)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                WorldDatabase.WriteSavedMission(writer, entry);
                writer.Flush();
                return Convert.ToBase64String(stream.ToArray());
            }
        }

        private static void AddBlockedMissions(List<Row> rows, WorldDatabase db, WorldServerHost host, ServerConfig cfg, ItemCatalogService names)
        {
            List<ItemRecord> slotted = null;
            foreach (CrewRecord crew in db.Crews.Values)
                foreach (MissionEntry entry in crew.SavedMissions)
                {
                    if (MissionKind(entry) != "native") continue;
                    slotted = slotted ?? MissionCargo.Slotted(db);
                    MissionView view = ViewMission(db, host, cfg, crew, entry, slotted);
                    if (view.Problems.Any(p => p != "overdue"))
                        rows.Add(AttentionRow("mission_blocked", view.Id, names.DescribeItem(entry.GoodPrefabIndex), null, crew.Name, null));
                }
        }
    }
}
