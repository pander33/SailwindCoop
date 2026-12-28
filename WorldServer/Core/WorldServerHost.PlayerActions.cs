using System;
using System.Collections.Generic;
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

            int[] wallet = host.Economy.ResolveActiveWallet(player, out CrewRecord crew);
            int before = wallet[currency];
            long after = (long)before + delta;
            host._onlineSessionByPlayerId.TryGetValue(player.PlayerId, out uint sessionId);
            host._sessionsById.TryGetValue(sessionId, out WorldClientSession session);

            var blocked = new List<string>();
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
            host.BroadcastWalletStateToCrew(player.PlayerId, excludeSessionId: 0u);
            return new Row
            {
                ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId, ["playerId"] = player.PlayerId.ToString("N"),
                ["currency"] = currency, ["delta"] = delta, ["after"] = after,
            };
        }
    }
}
