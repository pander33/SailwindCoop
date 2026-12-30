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

        // Only in a detached generation-zero conversion of a pinned local Solo slot. The native
        // wallet already reflects these deeds; a purchase or an adoption request would charge twice
        // or let the first connecting guest claim a house.
        internal static void SeedVerifiedSolo(WorldDatabase db, Guid buyer, IEnumerable<string> ids)
        {
            if (db == null || buyer == Guid.Empty || db.LastOperationId != 0 || db.WorldEpoch != 1 ||
                !VittlesNativeSave.ValidSoloFeatures(db,DedicatedWorldProfile.RequiredFeatures))
                throw new InvalidDataException("A fresh, owner-bound Solo import is required for Player Home deeds.");
            var rows = new ModStateStore(db);
            if (rows.EnumerateKeys(PlayerHomeDeed.Mod).Count != 0 || !ReadLegacy(db,out var legacy) || legacy.Count != 0)
                throw new InvalidDataException("Player Home deeds already exist in the selected world.");
            var titles = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in ids)
                if (!PlayerHomeDeed.ValidId(id) || !titles.Add(id) || titles.Count > PlayerHomeStateMsg.MaxIds ||
                    !rows.TryWriteState(PlayerHomeDeed.Mod,ModStateScope.Scene,PlayerHomeDeed.Key,Guid.Empty,0,
                        PlayerHomeDeed.Scene(id), PlayerHomeDeed.Encode(id,buyer,0,true), ModVisibility.Public,
                        ModWritePolicy.TransactionalCasOnly,true,false,out uint revision) || revision == 0)
                    throw new InvalidDataException("The selected Solo Player Home deed could not be preserved.");
            if (titles.Count == 0) throw new InvalidDataException("No Solo deed to seed.");
            rows.SaveToSidecar(db);
            db.InitializeDurableCommandWorld(db.RequiredDurableFeatures | Features);
            if (!MatchesSoloTitles(db,buyer,titles)) throw new InvalidDataException("Player Home deed verification failed.");
        }

        // Do not infer native state from a feature bit or an empty/corrupt mod table: the exact
        // owner and complete case-sensitive set of native titles must still agree.
        internal static bool MatchesSoloTitles(WorldDatabase db, Guid owner, IEnumerable<string> expected)
        {
            var ids = new HashSet<string>(expected, StringComparer.Ordinal);
            if (owner == Guid.Empty || !ReadLegacy(db,out var legacy) || legacy.Count != 0) return false;
            var rows = new ModStateStore(db);
            var keys = rows.EnumerateKeys(PlayerHomeDeed.Mod);
            if (ids.Count != keys.Count || ((db.RequiredDurableFeatures & DurableWorldFeatures.PlayerHomeDeedsV1) != 0) != (keys.Count > 0))
                return false;
            foreach (var key in keys)
                if (key.Scope != ModStateScope.Scene || key.KeyId != PlayerHomeDeed.Key || !key.Persistent ||
                    key.Visibility != ModVisibility.Public || key.WritePolicy != ModWritePolicy.TransactionalCasOnly ||
                    !rows.TryGetScene(key.SceneKey,PlayerHomeDeed.Mod,PlayerHomeDeed.Key,out byte[] value,out _) ||
                    !PlayerHomeDeed.Read(value,out var id,out var buyer,out _,out _) || buyer != owner ||
                    PlayerHomeDeed.Scene(id) != key.SceneKey || !ids.Remove(id)) return false;
            return ids.Count == 0;
        }

        internal static bool SameSeededSoloTitles(WorldDatabase old, WorldDatabase fresh, Guid owner)
        {
            if ((old.RequiredDurableFeatures & DurableWorldFeatures.PlayerHomeDeedsV1) == 0 ||
                (fresh.RequiredDurableFeatures & DurableWorldFeatures.PlayerHomeDeedsV1) == 0 ||
                !ValidSoloGenesis(fresh, owner)) return false;
            var rows = new ModStateStore(fresh);
            var ids = new List<string>();
            foreach (var key in rows.EnumerateKeys(PlayerHomeDeed.Mod))
            {
                if (!rows.TryGetScene(key.SceneKey,PlayerHomeDeed.Mod,PlayerHomeDeed.Key,out var value,out _) ||
                    !PlayerHomeDeed.Read(value,out var id,out _,out _,out _)) return false;
                ids.Add(id);
            }
            return MatchesSoloTitles(old, owner, ids);
        }

        internal static bool ValidSoloGenesis(WorldDatabase db, Guid owner)
        {
            var baseline = DedicatedWorldProfile.RequiredFeatures;
            var actual = db.RequiredDurableFeatures;
            var home = (actual & DurableWorldFeatures.PlayerHomeDeedsV1) != 0 ? Features : DurableWorldFeatures.None;
            var lure = actual & DurableWorldFeatures.SwapLureV1;
            return VittlesNativeSave.ValidSoloFeatures(db, baseline | home | lure) &&
                SwapLureWal.IsPrivateSoloGenesis(db, baseline | lure) && ValidSoloHomeFeatures(db, owner, baseline | home);
        }

        internal static bool ValidSoloHomeFeatures(WorldDatabase db, Guid owner, DurableWorldFeatures features)
        {
            // A different valid optional domain must not hide unmarked typed deeds. Ordinary
            // pre-deed ownerless compatibility rows remain governed by their existing policy.
            var rows = new ModStateStore(db);
            if (features == DedicatedWorldProfile.RequiredFeatures) return rows.EnumerateKeys(PlayerHomeDeed.Mod).Count==0;
            if (owner == Guid.Empty || features != (DedicatedWorldProfile.RequiredFeatures | Features)) return false;
            var ids = new List<string>();
            foreach (var key in rows.EnumerateKeys(PlayerHomeDeed.Mod))
            {
                if (!rows.TryGetScene(key.SceneKey,PlayerHomeDeed.Mod,PlayerHomeDeed.Key,out var value,out _) ||
                    !PlayerHomeDeed.Read(value,out var id,out _,out int cost,out bool imported) || !imported || cost != 0)
                    return false;
                ids.Add(id);
            }
            return ids.Count > 0 && ids.Count <= PlayerHomeStateMsg.MaxIds && MatchesSoloTitles(db,owner,ids);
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
