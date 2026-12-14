using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        internal static bool SupportsVessel(WorldDatabase db, PlayerRecord player, VesselRecord vessel, out bool conflict)
        {
            conflict = false;
            if (player.SupportKind != SupportAnchorKind.Vessel) return false;
            bool hasId = player.SupportVesselId != Guid.Empty && db.Vessels.ContainsKey(player.SupportVesselId);
            bool hasIndex = db.VesselByBoatIndex.TryGetValue(player.SupportBoatIndex, out Guid indexed)
                && db.Vessels.ContainsKey(indexed);
            if (hasId && hasIndex && player.SupportVesselId != indexed)
            {
                conflict = player.SupportVesselId == vessel.VesselId || indexed == vessel.VesselId;
                return false;
            }
            return hasId ? player.SupportVesselId == vessel.VesselId : hasIndex && indexed == vessel.VesselId;
        }

        internal void CommitAdminVessel(VesselRecord vessel, string action, string operation,
            string fingerprint, string note, Vector3 berth, Vector3 shore, long now)
        {
            lock (_txLock)
            {
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(vessel.VesselId.ToByteArray());
                    w.Write(action);
                    w.Write(operation);
                    w.Write(fingerprint);
                    w.Write(note);
                    w.Write(now);
                    w.Write(berth.x); w.Write(berth.y); w.Write(berth.z);
                    w.Write(shore.x); w.Write(shore.y); w.Write(shore.z);
                });
                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.AdminVessel, now, w => w.Write(facts), () =>
                {
                    using (var reader = new BinaryReader(new MemoryStream(facts)))
                        ApplyAdminVessel(reader);
                });
            }
        }

        private void ApplyAdminVessel(BinaryReader reader)
        {
            var id = new Guid(reader.ReadBytes(16));
            string action = reader.ReadString();
            string operation = reader.ReadString();
            string fingerprint = reader.ReadString();
            string note = reader.ReadString();
            long now = reader.ReadInt64();
            var berth = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var shore = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            if (FindAdminReceipt(_db, operation) != null) return;
            var v = _db.Vessels[id];
            bool hide = action == "trash" || action == "quarantine";
            bool move = action == "restore" || action == "recover";
            if (hide || move)
            {
                v.Moorings.Clear();
                foreach (var other in _db.Vessels.Values)
                    if (other.Moorings.RemoveAll(m => m != null && m.IsVesselTarget && m.TargetBoatIndex == v.BoatIndex) > 0)
                        other.Generation++;
                v.SimState = VesselSimState.Parked;
                v.AssignedBubbleId = 0;
                v.LinearVel = v.AngularVel = Vector3.zero;
                v.NeedsInitialDockMooring = false;
                v.StorageKind = hide ? (byte)(action == "trash" ? 3 : 2) : (byte)0;
                v.StoredAtUtcMs = hide ? now : 0;
                v.StorageNote = hide ? note : "";
                if (hide)
                {
                    foreach (var player in _db.Players.Values)
                    {
                        if (!SupportsVessel(_db, player, v, out _)) continue;
                        player.SupportKind = SupportAnchorKind.Shore;
                        player.SupportVesselId = Guid.Empty;
                        player.SupportBoatIndex = 0;
                        player.SupportPos = shore;
                        if (WorldPortCatalog.FindNearestPort(shore, out var port, out _))
                            player.SupportSceneKey = port.Region == 1 ? "Emerald" : port.Region == 2 ? "Aestrin" : "AlAnkh";
                        player.SupportRot = Quaternion.identity;
                    }
                }
                else
                {
                    if (action == "restore" && v.IsStarterVessel) v.LastManualRestoreUtcMs = now;
                    v.RealPos = berth;
                    v.Rot = Quaternion.identity;
                    v.AnchorSet = true;
                    v.AnchorHeld = false;
                    v.AnchorLength = 0.35f;
                }
            }
            if (action == "repair") v.HullDamage = 0;
            if (action == "drain" || action == "recover") v.WaterLevel = 0;
            if (action == "level")
            {
                v.Rot = Quaternion.identity;
                v.LinearVel = v.AngularVel = Vector3.zero;
            }
            v.Generation++;
            v.AdminOperation = operation;
            RecordAdminReceipt(_db, operation, fingerprint);
        }

        internal static void RecordAdminReceipt(WorldDatabase db, string operation, string fingerprint)
        {
            if (db == null || string.IsNullOrEmpty(operation)) return;
            // Keep a bounded, checkpointed history even after journal rotation.
            string history = AdminHistory(db);
            int cut = history.Length > 0 ? history.LastIndexOf('\n', Math.Min(history.Length - 1, 131072)) : -1;
            db.Sidecars["world_admin_receipts"] = Encoding.UTF8.GetBytes(operation + ":" + (fingerprint ?? "") + "\n" +
                (cut < 0 ? "" : history.Substring(0, cut + 1)));
        }

        private static string AdminHistory(WorldDatabase db) =>
            db.Sidecars.TryGetValue("world_admin_receipts", out var data) ? Encoding.UTF8.GetString(data) : "";

        internal static string FindAdminReceipt(WorldDatabase db, string id)
        {
            foreach (string line in AdminHistory(db).Split('\n'))
                if (line.StartsWith(id + ":", StringComparison.Ordinal)) return line.Substring(id.Length + 1);
            return null;
        }
    }
}
