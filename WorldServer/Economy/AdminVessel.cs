using System;
using System.IO;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    [Flags]
    internal enum AdminVesselV2Flags : ushort
    {
        SetPos = 1 << 0, SetRot = 1 << 1, ZeroVelocity = 1 << 2, ClearMoorings = 1 << 3,
        SetAnchor = 1 << 4, Drain = 1 << 5, Repair = 1 << 6, ClearStored = 1 << 7, ResetBubble = 1 << 8,
        ClearAnchor = 1 << 9, InitialDockMooring = 1 << 10
    }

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

        internal void CommitAdminVesselV2(VesselRecord vessel, string action, string operation,
            string fingerprint, string note, Vector3 pos, Quaternion rot, AdminVesselV2Flags flags, long now)
        {
            lock (_txLock)
            {
                if (FindAdminReceipt(_db, operation) != null) return;
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(vessel.VesselId.ToByteArray());
                    w.Write(action);
                    w.Write(operation);
                    w.Write(fingerprint);
                    w.Write(note ?? "");
                    w.Write(now);
                    w.Write(pos.x); w.Write(pos.y); w.Write(pos.z);
                    w.Write(rot.x); w.Write(rot.y); w.Write(rot.z); w.Write(rot.w);
                    w.Write((ushort)flags);
                });
                CommitCrewMutation(Guid.Empty, CrewMutationSubOp.AdminVesselV2, now, w => w.Write(facts), () =>
                {
                    using (var reader = new BinaryReader(new MemoryStream(facts)))
                        ApplyAdminVesselV2(reader);
                });
            }
        }

        private void ApplyAdminVesselV2(BinaryReader reader)
        {
            var id = new Guid(reader.ReadBytes(16));
            string action = reader.ReadString();
            string operation = reader.ReadString();
            string fingerprint = reader.ReadString();
            reader.ReadString(); // operator note
            long now = reader.ReadInt64();
            var pos = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var rot = new Quaternion(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var flags = (AdminVesselV2Flags)reader.ReadUInt16();
            if (FindAdminReceipt(_db, operation) != null) return;
            var v = _db.Vessels[id];
            if ((flags & AdminVesselV2Flags.SetPos) != 0) v.RealPos = pos;
            if ((flags & AdminVesselV2Flags.SetRot) != 0) v.Rot = WorldPortCatalog.NormalizeOrIdentity(rot);
            if ((flags & AdminVesselV2Flags.ZeroVelocity) != 0) v.LinearVel = v.AngularVel = Vector3.zero;
            if ((flags & AdminVesselV2Flags.ClearMoorings) != 0)
            {
                v.Moorings.Clear();
                foreach (var other in _db.Vessels.Values)
                    if (other.Moorings.RemoveAll(m => m != null && m.IsVesselTarget && m.TargetBoatIndex == v.BoatIndex) > 0)
                        other.Generation++;
            }
            if ((flags & AdminVesselV2Flags.ClearAnchor) != 0)
            {
                v.AnchorSet = false;
                v.AnchorHeld = false;
                v.AnchorLength = 0f;
            }
            if ((flags & AdminVesselV2Flags.SetAnchor) != 0)
            {
                v.AnchorSet = true;
                v.AnchorHeld = false;
                v.AnchorLength = 0.35f;
            }
            if ((flags & AdminVesselV2Flags.Drain) != 0) v.WaterLevel = 0;
            if ((flags & AdminVesselV2Flags.Repair) != 0) v.HullDamage = 0;
            if ((flags & AdminVesselV2Flags.ClearStored) != 0)
            {
                v.StorageKind = 0;
                v.StoredAtUtcMs = 0;
                v.StorageNote = "";
                if (action == "restore" && v.IsStarterVessel) v.LastManualRestoreUtcMs = now;
            }
            if ((flags & AdminVesselV2Flags.ResetBubble) != 0)
            {
                v.SimState = VesselSimState.Parked;
                v.AssignedBubbleId = 0;
                v.NeedsInitialDockMooring = (flags & AdminVesselV2Flags.InitialDockMooring) != 0;
            }
            v.Generation++;
            v.AdminOperation = operation;
            RecordAdminReceipt(_db, operation, fingerprint);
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
                if (hide) v.StoreCabinDoors();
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

        internal const string AdminReceiptHistoryKey = "world_admin_receipts";
        private const int AdminHistoryLimit = 131072;
        // The largest canonical added row is UUID:spawn/<sha256>/<vessel UUID>/<ushort>\n.
        private const int AdminHistoryMaxBytes = AdminHistoryLimit + 1 + 143;

        // This legacy sidecar is safe to coexist with the item vault only in its
        // actual bounded receipt format. Ordinary receipts contain an opaque SHA256;
        // native spawn receipts name only a vessel UUID and a cloned BOAT index.
        // Never treat arbitrary content under this reserved key as a harmless receipt.
        internal static bool IsCanonicalAdminReceiptHistory(byte[] data)
        {
            if (data == null || data.Length == 0 || data.Length > AdminHistoryMaxBytes ||
                data[data.Length-1] != (byte)'\n') return false;
            foreach (byte value in data)
                if (value > 127) return false;
            string[] lines = Encoding.ASCII.GetString(data).Split('\n');
            // Legacy RPC keys are case-sensitive N-format strings, not parsed GUID equality.
            // Its long-standing producer even accepted the all-zero N-format key.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i=0;i<lines.Length-1;i++)
            {
                string line=lines[i];
                if (line.Length < 34 || line.Length > 142 || line[32]!=':') return false;
                string op=line.Substring(0,32);
                if (!Guid.TryParseExact(op,"N",out var operation)||!seen.Add(op)) return false;
                string receipt=line.Substring(33);
                if (receipt.StartsWith("spawn/",StringComparison.Ordinal))
                {
                    var fields=receipt.Split('/');
                    // The native spawn producer has a separate, strictly canonical UUID key.
                    if (operation==Guid.Empty||operation.ToString("N")!=op||fields.Length!=4||fields[1].Length!=64||
                        !Guid.TryParseExact(fields[2],"N",out var vessel)||vessel==Guid.Empty||
                        vessel.ToString("N")!=fields[2]||
                        !ushort.TryParse(fields[3],NumberStyles.None,CultureInfo.InvariantCulture,out var boat)||
                        boat<Net.BoatSlots.LegacyStart||boat==ushort.MaxValue||
                        boat.ToString(CultureInfo.InvariantCulture)!=fields[3]) return false;
                    foreach (char c in fields[1])
                        if (!(c>='0'&&c<='9'||c>='a'&&c<='f')) return false;
                }
                else
                {
                    if (receipt.Length!=44) return false;
                    try
                    {
                        byte[] digest=Convert.FromBase64String(receipt);
                        if (digest.Length!=32||Convert.ToBase64String(digest)!=receipt) return false;
                    }
                    catch (FormatException) { return false; }
                }
            }
            return lines.Length>1;
        }

        internal static void RecordAdminReceipt(WorldDatabase db, string operation, string fingerprint)
        {
            if (db == null || string.IsNullOrEmpty(operation)) return;
            // Keep a bounded, checkpointed history even after journal rotation.
            string history = AdminHistory(db);
            int cut = history.Length > 0 ? history.LastIndexOf('\n', Math.Min(history.Length - 1, AdminHistoryLimit)) : -1;
            db.Sidecars[AdminReceiptHistoryKey] = Encoding.UTF8.GetBytes(operation + ":" + (fingerprint ?? "") + "\n" +
                (cut < 0 ? "" : history.Substring(0, cut + 1)));
        }

        private static string AdminHistory(WorldDatabase db) =>
            db.Sidecars.TryGetValue(AdminReceiptHistoryKey, out var data) ? Encoding.UTF8.GetString(data) : "";

        internal static string FindAdminReceipt(WorldDatabase db, string id)
        {
            foreach (string line in AdminHistory(db).Split('\n'))
                if (line.StartsWith(id + ":", StringComparison.Ordinal)) return line.Substring(id.Length + 1);
            return null;
        }
    }
}
