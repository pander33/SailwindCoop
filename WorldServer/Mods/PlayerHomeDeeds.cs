using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using Wire = SailwindCoop.Net.ModWorldOperationWire;

namespace SailwindCoop.WorldServer
{
    internal static class PlayerHomeDeeds
    {
        internal const string PortableRefusal = "Portable JSON cannot preserve Player Home deeds. Use a full World Pack.";
        internal const DurableWorldFeatures Features = DurableWorldFeatures.PlayerHomeDeedsV1 | DurableWorldFeatures.ModWorldOperationsV1;

        // Old SMC1 lists contain neither a buyer nor item payloads. Treat the entire legacy file as
        // read-only evidence: a corrupt/partial file may not turn a previously paid home into a sale.
        internal static bool ReadLegacy(WorldDatabase db, out HashSet<string> ids)
        {
            ids = new HashSet<string>(StringComparer.Ordinal);
            if (!db.Sidecars.TryGetValue(ServerModCompatCoordinator.SidecarPlayerHome, out var raw)) return true;
            if (raw == null || raw.Length < 9 || raw.Length > 140000) return false;
            try
            {
                using var s = new MemoryStream(raw, false); using var r = new BinaryReader(s, new UTF8Encoding(false, true));
                if (r.ReadUInt32() != 0x534D4331u) return false;
                byte initialized = r.ReadByte(); int n = r.ReadInt32();
                if (initialized > 1 || n < 0 || n > PlayerHomeStateMsg.MaxIds || initialized == 0 && n != 0) return false;
                var all = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < n; ++i)
                {
                    var id = r.ReadString();
                    if (!PlayerHomeDeed.ValidId(id) || !all.Add(id)) return false;
                }
                if (s.Position != s.Length) return false;
                ids = all; return true;
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is FormatException) { return false; }
        }

        // Checked under the same world lock as balance selection, state CAS and WAL append. An old
        // owner-less row only accepts explicit adoption, never another charge or automatic assignment.
        internal static string Check(WorldDatabase db, Guid actor, ushort schema, Wire.Request q)
        {
            if (schema != PlayerHomeDeed.Schema || q.Consumed.Length != 0 || q.Updated.Length != 0 ||
                q.Created.Length != 0 || q.States.Length != 1 || q.States[0]?.CreatedIndex != null)
                return "Invalid home deed operation.";
            var op = q.States[0]?.Write;
            if (op == null || op.Scope != ModStateScope.Scene || op.KeyId != PlayerHomeDeed.Key ||
                op.WritePolicy != ModWritePolicy.TransactionalCasOnly || op.Visibility != ModVisibility.Public ||
                op.OpFlags != (ModStateOpFlags.CheckExpectedRevision | ModStateOpFlags.Persistent) || op.ExpectedRevision != 0 ||
                !PlayerHomeDeed.Read(op.Value, out string id, out Guid buyer, out int price, out bool adopt) ||
                buyer != actor || !string.Equals(PlayerHomeDeed.Scene(id), op.EntitySceneKey, StringComparison.Ordinal) ||
                q.ChargeAmount != price || q.ChargeRegion != (price == 0 ? -1 : 3))
                return "The selected deed and wallet charge do not match.";
            if (!ReadLegacy(db, out var old)) return "The old house list is unreadable. No deed or money was changed.";
            if (old.Contains(id) != adopt) return "The selected home needs a different deed. Nothing was charged.";
            return null;
        }
    }
}
