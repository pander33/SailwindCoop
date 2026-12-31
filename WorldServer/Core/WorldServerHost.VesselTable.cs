using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace SailwindCoop.WorldServer
{
    // What an admin sees about every ship at a glance: where it is, when it was used and what is aboard.
    public sealed partial class WorldServerHost
    {
        private static Dictionary<Guid, int> CountAttachedItems(WorldDatabase db)
        {
            var counts = new Dictionary<Guid, int>();
            foreach (ItemRecord item in db.Items.Values)
            {
                Guid vessel = db.AttachedVessel(item);
                if (vessel == Guid.Empty) continue;
                counts.TryGetValue(vessel, out int n);
                counts[vessel] = n + 1;
            }
            return counts;
        }

        /// <summary>When somebody of the crew was here last, 0 if nobody knows. Sessions are null for a stopped world.</summary>
        private static long VesselActivityMs(WorldDatabase db, IReadOnlyDictionary<uint, WorldClientSession> sessions,
            VesselRecord v, out bool online)
        {
            online = false;
            if (sessions != null)
            {
                foreach (WorldClientSession s in sessions.Values)
                {
                    if (s == null) continue;
                    if (s.AboardBoatIndex == v.BoatIndex) { online = true; break; }
                    if (s.PlayerId != Guid.Empty && db.Players.TryGetValue(s.PlayerId, out PlayerRecord spr) && spr != null &&
                        (v.OwnerCrewId != Guid.Empty && spr.CrewId == v.OwnerCrewId ||
                         spr.SupportKind == SupportAnchorKind.Vessel && spr.SupportVesselId == v.VesselId))
                    {
                        online = true;
                        break;
                    }
                }
            }

            long latest = 0L;
            if (v.OriginalOwnerPlayerId != Guid.Empty && db.Players.TryGetValue(v.OriginalOwnerPlayerId, out PlayerRecord owner) &&
                owner != null && owner.CrewId == v.OwnerCrewId)
            {
                if (sessions != null && owner.IsOnline) online = true;
                latest = Math.Max(latest, owner.LastSeenUtcMs);
            }
            if (v.OwnerCrewId != Guid.Empty && db.Crews.TryGetValue(v.OwnerCrewId, out CrewRecord crew) && crew != null)
            {
                for (int m = 0; m < crew.MemberPlayerIds.Count; m++)
                {
                    if (!db.Players.TryGetValue(crew.MemberPlayerIds[m], out PlayerRecord member) || member == null) continue;
                    if (sessions != null && member.IsOnline) { online = true; break; }
                    if (member.LastSeenUtcMs > latest) latest = member.LastSeenUtcMs;
                }
            }
            return Math.Max(latest, v.LastManualRestoreUtcMs);
        }

        private static void AddVesselTableFields(Row row, WorldDatabase db, WorldServerHost host, PortCatalogService ports,
            VesselRecord v, IReadOnlyDictionary<Guid, int> itemCounts)
        {
            string portName = "";
            object distance = null;
            if (IsFinite(v.RealPos) && (ports != null ? ports.FindNearestPort(v.RealPos, out PortCatalogEntry port, out float metres)
                : WorldPortCatalog.FindNearestPort(v.RealPos, out port, out metres)))
            {
                portName = port.Name;
                distance = (double)metres;
            }
            itemCounts.TryGetValue(v.VesselId, out int items);
            row["portName"] = portName;
            row["portDistance"] = distance;
            row["lastActivityUtcMs"] = VesselActivityMs(db, LiveSessions(host), v, out bool online);
            row["crewOnline"] = online;
            row["items"] = items;
            row["privateControls"] = v.PrivateControls;
        }

        private static IReadOnlyDictionary<uint, WorldClientSession> LiveSessions(WorldServerHost host) =>
            host == null || host._offlineMaintenanceMode ? null : host._sessionsById;

        /// <summary>Null for an order that does not exist. Equal ships stay in the order of their numbers.</summary>
        private static List<VesselRecord> SortVessels(WorldDatabase db, WorldServerHost host, string sort,
            IReadOnlyDictionary<Guid, int> itemCounts)
        {
            var byNumber = db.Vessels.Values.OrderBy(v => v.BoatIndex);
            double Worst(float f) => IsFinite(f) ? f : double.MaxValue;
            switch (sort)
            {
                case "":
                case "boat":
                    return byNumber.ToList();
                case "activity":
                    return byNumber.OrderBy(v =>
                    {
                        long ms = VesselActivityMs(db, LiveSessions(host), v, out bool online);
                        return online ? long.MaxValue : ms;
                    }).ToList();
                case "items":
                    return byNumber.OrderByDescending(v => itemCounts.TryGetValue(v.VesselId, out int n) ? n : 0).ToList();
                case "water":
                    return byNumber.OrderByDescending(v => Worst(v.WaterLevel)).ToList();
                case "damage":
                    return byNumber.OrderByDescending(v => Worst(v.HullDamage)).ToList();
                default:
                    return null;
            }
        }
    }
}
