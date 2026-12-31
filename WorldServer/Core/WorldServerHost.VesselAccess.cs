using System;
using System.Collections.Generic;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private bool _checkpointRequested;

        /// <summary>Saves the world on the next free tick. A save that is already running does not count:
        /// it may have started before the change.</summary>
        internal void RequestCheckpoint()
        {
            // A stopped server saves by itself after the action.
            if (!_offlineMaintenanceMode) _checkpointRequested = true;
        }

        /// <summary>The first check of every apply: a repeated operation is answered from its receipt.
        /// Null means that the operation is new.</summary>
        private static Row AdminReplayReply(WorldDatabase db, Row req)
        {
            string op = Field(req, "operationId");
            if (!Guid.TryParseExact(op, "N", out _)) return AdminError("operation");
            string prior = EconomyEngine.FindAdminReceipt(db, op);
            if (prior == null) return null;
            return prior == Field(req, "fingerprint")
                ? new Row { ["world"] = db.WorldId, ["applied"] = true, ["operationId"] = op }
                : AdminError("conflict");
        }

        // Who may use the ship: the owner only, or the whole crew. Works for hidden ships too.
        private static Row VesselAccessAdmin(WorldDatabase db, WorldServerHost host, ServerConfig cfg, Row req)
        {
            string mode = Field(req, "mode").Trim().ToLowerInvariant();
            string note = Field(req, "note");
            if (mode == "apply")
            {
                Row replay = AdminReplayReply(db, req);
                if (replay != null) return replay;
            }
            Row target = SubObj(req, "target");
            if ((mode != "preview" && mode != "apply") || note.Length > 240 || target == null ||
                !target.TryGetValue("restricted", out object wanted) || !(wanted is bool restricted) ||
                !Guid.TryParse(Field(req, "id"), out Guid id) || !db.Vessels.TryGetValue(id, out VesselRecord vessel))
                return AdminError("invalid");

            db.Crews.TryGetValue(vessel.OwnerCrewId, out CrewRecord crew);
            db.Players.TryGetValue(vessel.OriginalOwnerPlayerId, out PlayerRecord owner);
            var blocked = new List<string>();
            if ((host?.Config ?? cfg)?.IsSingleCrewMode == true) blocked.Add("single_crew");
            if (restricted && (vessel.OriginalOwnerPlayerId == Guid.Empty || owner == null)) blocked.Add("no_owner");
            if (vessel.PrivateControls == restricted) blocked.Add("unchanged");

            string fingerprint = ComputeSha256Fingerprint(new Row
            {
                ["world"] = db.WorldId, ["entity"] = "vessel", ["action"] = "access", ["note"] = note,
                ["vessel"] = id.ToString("N"), ["restricted"] = restricted, ["before"] = vessel.PrivateControls,
                ["owner"] = vessel.OriginalOwnerPlayerId.ToString("N"), ["crew"] = vessel.OwnerCrewId.ToString("N"),
            });
            if (mode == "preview")
                return new Row
                {
                    ["world"] = db.WorldId, ["blocked"] = blocked.ToArray(), ["confirmText"] = "",
                    ["requiresBackup"] = false, ["offlineOnly"] = false, ["fingerprint"] = fingerprint,
                    ["vessel"] = new Row
                    {
                        ["id"] = id.ToString("N"), ["boat"] = vessel.BoatIndex, ["name"] = vessel.CustomName ?? "",
                        ["storage"] = vessel.StorageKind,
                    },
                    ["restrictedBefore"] = vessel.PrivateControls, ["restricted"] = restricted,
                    ["owner"] = owner?.Name ?? "", ["crew"] = crew?.Name ?? "", ["members"] = crew?.MemberPlayerIds.Count ?? 0,
                };
            if (blocked.Count != 0 || fingerprint != Field(req, "fingerprint")) return AdminError("conflict");
            if (host == null) return new Row { ["ready"] = true };

            string op = Field(req, "operationId");
            host.Economy.CommitAdminVesselAccess(op, fingerprint, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), id, restricted);
            host.RequestCheckpoint();
            if (host._sessionsById.Count != 0) host.BroadcastCrewRosterToAllPlaying();
            return new Row
            {
                ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId, ["affected"] = 1,
                ["boat"] = vessel.BoatIndex, ["restricted"] = restricted,
            };
        }
    }
}
