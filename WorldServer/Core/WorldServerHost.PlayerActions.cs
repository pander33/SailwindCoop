using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace SailwindCoop.WorldServer
{
    // Player card of the web panel: money and items given by the operator.
    public sealed partial class WorldServerHost
    {
        private static bool WholeNumber(Row row, string key, out int value)
        {
            value = 0;
            if (row == null || !row.TryGetValue(key, out object raw) || raw == null || raw is string || raw is bool) return false;
            double number;
            try { number = Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture); }
            catch (Exception ex) when (ex is InvalidCastException || ex is FormatException || ex is OverflowException) { return false; }
            if (number != Math.Floor(number) || number < int.MinValue || number > int.MaxValue) return false;
            value = (int)number;
            return true;
        }

        private static Row PlayerWallet(WorldDatabase db, WorldServerHost host, Row req, PlayerRecord player, string mode)
        {
            Row target = SubObj(req, "target");
            if (!WholeNumber(target, "currency", out int currency) || currency < 0 || currency >= 4 ||
                !WholeNumber(target, "delta", out int delta) || delta == 0)
                return AdminError("invalid");
            if (host == null || host._offlineMaintenanceMode) return AdminError("onlineOnly");

            lock(host.WalTx.SyncRoot)
            {
                // The common preview/recompute path and engine share the same writer
                // lock. A new receipt must still fit when the actual Apply arrives.
                int[] wallet = host.Economy.ResolveActiveWallet(player, out CrewRecord crew);
                int before = wallet[currency];
                long after = (long)before + delta;
                host._onlineSessionByPlayerId.TryGetValue(player.PlayerId, out uint sessionId);
                host._sessionsById.TryGetValue(sessionId, out WorldClientSession session);

                var blocked = new List<string>();
                if (!host.Economy.CanPrepareAdminWallet) blocked.Add("world");
                else if (!host.Economy.AdminWalletReceiptRoom) blocked.Add("receiptsFull");
                if (after < 0) blocked.Add("insufficient");
                if (after > int.MaxValue) blocked.Add("overflow");
                // A rescue in progress has set this balance aside and will write it back.
                if (session?.NativeRescue?.HoldingWallet == true || session?.NativeRescue?.WaitingForShore == true ||
                    host.IsSharedCheckoutWalletRecovering(player.PlayerId))
                    blocked.Add("recovering");

                string fingerprint = ComputeSha256Fingerprint(new Row
                {
                    ["world"] = db.WorldId,
                    ["entity"] = "player",
                    ["action"] = "wallet",
                    ["playerId"] = player.PlayerId.ToString("N"),
                    ["walletCrew"] = (crew?.CrewId ?? Guid.Empty).ToString("N"),
                    ["currency"] = currency,
                    ["before"] = before,
                    ["delta"] = delta,
                    ["note"] = Field(req, "note"),
                });

                if (mode == "preview")
                    return new Row
                    {
                        ["world"] = db.WorldId,
                        ["player"] = PlayerRow(db, host, player, session != null),
                        ["currency"] = currency,
                        ["delta"] = delta,
                        ["before"] = before,
                        ["after"] = after,
                        ["shared"] = crew != null,
                        ["crew"] = crew?.Name ?? "",
                        ["online"] = session != null,
                        ["blocked"] = blocked.ToArray(),
                        ["fingerprint"] = fingerprint,
                    };

                string op = Field(req, "operationId");
                if (blocked.Count > 0 || fingerprint != Field(req, "fingerprint")) return AdminError("conflict");
                if (!host.Economy.CommitAdminWallet(op, fingerprint, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    player.PlayerId, currency, delta, out _))
                    return AdminError("conflict");
                // The ordinary Crew menu reads a separate roster snapshot, not
                // the native wallet. Refresh only those actually affected.
                host.BroadcastWalletStateToCrew(player.PlayerId, excludeSessionId: 0u, refreshRoster: true);
                return new Row
                {
                    ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId, ["playerId"] = player.PlayerId.ToString("N"),
                    ["currency"] = currency, ["delta"] = delta, ["after"] = after,
                };
            }
        }

        // The spawn ledger keeps a run id with every operation. Taken from the fingerprint, it ties the receipt to what was confirmed.
        private static Guid GrantRun(string fingerprint)
        {
            byte[] hash;
            try { hash = Convert.FromBase64String(fingerprint); }
            catch (FormatException) { return Guid.Empty; }
            return hash.Length == 32 ? new Guid(hash.Take(16).ToArray()) : Guid.Empty;
        }

        private static Row GrantReply(WorldDatabase db, AdminSpawnLedger.Receipt receipt) => new Row
        {
            ["applied"] = true, ["operationId"] = receipt.OperationId.ToString("N"), ["world"] = db.WorldId,
            ["playerId"] = receipt.Actor.ToString("N"), ["items"] = receipt.Ids.Length, ["itemIds"] = receipt.Ids.Select(id => (long)id).ToArray(),
        };

        /// <summary>The answer to an operation that was applied before, or null. It does not need the player online, nor any check.</summary>
        private static Row FindGrant(WorldDatabase db, string operation, string player, string fingerprint)
        {
            if (!Guid.TryParseExact(operation, "N", out Guid op) || !AdminSpawnLedger.TryGet(db, op, out var receipt)) return null;
            return Guid.TryParse(player, out Guid actor) && receipt.Actor == actor && receipt.RunId == GrantRun(fingerprint)
                ? GrantReply(db, receipt) : AdminError("conflict");
        }

        private WorldClientSession PlayingSession(PlayerRecord player)
            => _onlineSessionByPlayerId.TryGetValue(player.PlayerId, out uint id) && _sessionsById.TryGetValue(id, out WorldClientSession session) &&
               session?.Stage == PeerJoinStage.Playing ? session : null;

        // The panel places physical cargo beside a character or relocates their body.
        // Neither operation can consume a mid-flight or staging pose as a landing.
        // Wallet, notices, the player's own controls and completed receipts are independent.
        private string PanelPlacementBlock(WorldClientSession session,bool includePlayerMove=true)
        {
            if (session == null) return null;
            if(includePlayerMove&&(session.AdminPlayerMoveToken!=Guid.Empty||session.AdminPlayerMoveLanding))return "waitForVesselRelocation";
            // The panel evacuation itself keeps its landing fence until an accepted
            // destination pose; the direct teleport has already proved its anchor
            // and filters early poses only for its existing short timeout.
            if (session.AdminDirectTeleportPending || session.AdminDeckTravelFence || session.AwaitingPanelLanding ||
                (session.AwaitingAdminDirectLanding && CurrentLogicMs() < session.AdminDirectLandingUntil))
                return "waitForAdminTeleportFirst";
            if (session.AdminBodyFlight != null) return "returnFromAdminFlightFirst";
            return FreeBodySupportHeld(session) ? "waitForAdminLandingFirst" : null;
        }

        private Row PlayerGrant(Row req, PlayerRecord player, string mode)
        {
            Row target = SubObj(req, "target");
            string key = Field(target, "key"), ownerName = Field(target, "owner"), note = Field(req, "note");
            var requested = ownerName == "personal" ? AdminSpawnOwner.Personal : ownerName == "crew" ? AdminSpawnOwner.Crew : AdminSpawnOwner.Public;
            if (key.Length == 0 || key.Length > 160 || !WholeNumber(target, "count", out int count) || count < 1 || count > AdminSpawnWire.MaxBatch ||
                requested == AdminSpawnOwner.Public && ownerName != "public")
                return AdminError("invalid");

            lock (WalTx.SyncRoot)
            {
                var blocked = new List<string>();
                string reason = "", label = key, proof = "";
                VesselRecord vessel = null;
                Vector3 anchor = default;
                AdminSpawnCatalogEntry entry = null;
                Vector3[] places = null;

                WorldClientSession session = PlayingSession(player);
                if (!Database.IsDurableCommandWorld || (Database.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) != 0) blocked.Add("world");
                else if (!AdminSpawnLedger.HasRoom(Database, AdminSpawnLedger.Read(Database))) blocked.Add("history");
                if (IsPaused) blocked.Add("paused");
                string placementBlock = PanelPlacementBlock(session);
                if (placementBlock != null) blocked.Add(placementBlock);
                bool owned = TryAdminSpawnOwnership(player, requested, out Guid owner, out Guid crew, out ItemAccessMode access);
                if (!owned) blocked.Add("noCrew");

                if (session == null) blocked.Add("offline");
                else
                {
                    entry = CurrentAdminSpawnCatalog(session).SingleOrDefault(e => e.Key == key);
                    if (entry != null) { label = entry.Label; proof = entry.Proof; }
                    if (entry == null || !entry.CanSpawn || entry.Kind != AdminSpawnKind.Item)
                    {
                        blocked.Add("item");
                        reason = entry?.BlockedReason ?? "The item is not in the catalog.";
                    }
                    else if (count > entry.MaxCount) blocked.Add("tooMany");

                    if (placementBlock == null && !TryAdminSpawnAnchor(session, out _, out vessel, out anchor, out string where))
                    {
                        // A paused world has its own code; its positions are always out of date.
                        if (where == ShoreSpawnReason) blocked.Add("farFromPort");
                        else if (!IsPaused) blocked.Add("position");
                    }
                    else if (placementBlock == null && entry != null)
                    {
                        Guid deck = vessel?.VesselId ?? Guid.Empty;
                        places = AdminSpawnLayout.Find(anchor, vessel != null, count, entry.Footprint,
                            pos => !EconomyEngine.ValidSpawnPosition(pos) || SpawnSlotTaken(deck, pos));
                        if (places == null) blocked.Add("space");
                    }
                }

                // Without the positions: the player may walk between the preview and the confirmation.
                string fingerprint = ComputeSha256Fingerprint(new Row
                {
                    ["world"] = Database.WorldId,
                    ["entity"] = "player",
                    ["action"] = "grant",
                    ["playerId"] = player.PlayerId.ToString("N"),
                    ["key"] = key,
                    ["proof"] = proof,
                    ["count"] = count,
                    ["owner"] = ownerName,
                    ["ownerCrew"] = crew.ToString("N"),
                    ["vessel"] = (vessel?.VesselId ?? Guid.Empty).ToString("N"),
                    ["generation"] = (long)(vessel?.Generation ?? 0u),
                    // Same player may walk while confirming, but a reconnect or a
                    // new teleport epoch is a different physical placement context.
                    ["sessionStamp"] = (session?.MirrorSessionStamp ?? Guid.Empty).ToString("N"),
                    ["poseEpoch"] = (long)(session?.PlayerPoseEpoch ?? 0u),
                    ["note"] = note,
                });

                if (mode == "preview")
                    return new Row
                    {
                        ["world"] = Database.WorldId,
                        ["player"] = PlayerRow(Database, this, player, session != null),
                        ["key"] = key,
                        ["label"] = label,
                        ["count"] = count,
                        ["owner"] = ownerName,
                        ["place"] = places == null ? "unavailable" : vessel != null ? "deck" : "shore",
                        ["boat"] = vessel == null ? "" : !string.IsNullOrWhiteSpace(vessel.CustomName) ? vessel.CustomName : VesselCatalog.DescribeHull(vessel.PrefabIndex),
                        ["blocked"] = blocked.ToArray(),
                        ["reason"] = reason,
                        ["fingerprint"] = fingerprint,
                    };

                Guid run = GrantRun(fingerprint);
                if (blocked.Count > 0 || fingerprint != Field(req, "fingerprint") || run == Guid.Empty) return AdminError("conflict");
                var plan = new AdminSpawnPlan(entry, vessel == null ? ItemPlacementKind.WorldShore : ItemPlacementKind.VesselDeck,
                    vessel?.VesselId ?? Guid.Empty, vessel?.Generation ?? 0u, owner, crew, access, places);
                if (!Wal.CanWriteDurableFeature(DurableWorldFeatures.AdminWorkbenchV1))
                    Checkpoints.FenceOptionalFeature(Database, DurableWorldFeatures.AdminWorkbenchV1);
                if (!Economy.CommitAdminSpawnBatch(player.PlayerId, run, Guid.ParseExact(Field(req, "operationId"), "N"), plan,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out var receipt, out bool created, out _))
                    return AdminError("conflict");
                if (created) PublishSpawnedItems(receipt.Ids, vessel);
                return GrantReply(Database, receipt);
            }
        }

        /// <summary>What can be given to this player now; with <c>all</c> also the blocked rows and why.</summary>
        private Row PlayerItemCatalog(Row req, PlayerRecord player)
        {
            string q = Field(req, "q").Trim(), category = Field(req, "category").Trim();
            int offset = SimpleJson.GetInt(req, "offset", 0), limit = SimpleJson.GetInt(req, "limit", 50);
            if (offset < 0 || limit < 1 || limit > 50 || q.Length > 120 || category.Length > 120) return AdminError("invalid");
            bool all = SimpleJson.GetBool(req, "all", false);
            lock (WalTx.SyncRoot)
            {
                WorldClientSession session = PlayingSession(player);
                var items = session == null ? new List<AdminSpawnCatalogEntry>()
                    : CurrentAdminSpawnCatalog(session).Where(e => e.NativeId >= 0 && (all || e.CanSpawn)).ToList();
                bool Has(string text) => (text ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
                var found = items.Where(e => (category.Length == 0 || e.Category == category) &&
                    (q.Length == 0 || Has(e.Label) || Has(e.Category) || e.NativeId.ToString(System.Globalization.CultureInfo.InvariantCulture) == q))
                    .OrderBy(e => e.Label, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.NativeId).ThenBy(e => e.Key, StringComparer.Ordinal).ToList();
                return new Row
                {
                    ["world"] = Database.WorldId,
                    ["total"] = found.Count,
                    ["offset"] = offset,
                    ["limit"] = limit,
                    ["categories"] = items.Select(e => e.Category).Distinct().OrderBy(c => c, StringComparer.Ordinal).ToArray(),
                    ["blocked"] = session == null ? new[] { "offline" } : Array.Empty<string>(),
                    ["rows"] = found.Skip(offset).Take(limit).Select(e => new Row
                    {
                        ["key"] = e.Key, ["label"] = e.Label ?? "", ["category"] = e.Category ?? "", ["prefab"] = e.NativeId, ["provider"] = e.Provider ?? "",
                        ["maxCount"] = e.MaxCount, ["canGive"] = e.CanSpawn, ["reason"] = e.BlockedReason ?? "",
                    }).ToList(),
                };
            }
        }
    }
}
