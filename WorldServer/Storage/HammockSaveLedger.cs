using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Private world-scoped projection: empty is an explicit unhang, not absence.
    // One reserved checkpoint slot holds the namespace, rows and fail-closed bit.
    internal static class HammockSaveLedger
    {
        internal const string Guid = "fluffyjesus.sailwind.hanginghammock";
        internal const string Key = "compat:hammock-save-v1";
        private const string LegacyPrefixKey = "vanilla:hammock-prefix-v1";
        private const string LegacyIncompleteKey = "compat:hammock-save-incomplete";
        private const uint MagicV1 = 0x314d4148; // HAM1
        private const uint Magic = 0x324d4148; // HAM2
        private const int MaxBytes = 16 * 1024 * 1024;
        internal const string CapacityError = "Hanging Hammocks requires a free checkpoint sidecar slot. No native save was replaced.";
        internal sealed class Row
        {
            internal int Prefab;
            internal string State;
        }

        private sealed class Snapshot
        {
            internal string Prefix = "";
            internal bool Incomplete;
            internal Dictionary<uint,Row> Rows = new Dictionary<uint,Row>();
        }

        internal static Dictionary<uint,Row> Read(WorldDatabase db) => ReadSnapshot(db).Rows;

        private static Snapshot ReadSnapshot(WorldDatabase db)
        {
            var result=new Snapshot();
            if(db.Sidecars.TryGetValue(LegacyPrefixKey,out byte[] stored))
            {
                if(stored==null || stored.Length>1024) throw Invalid();
                result.Prefix=new UTF8Encoding(false,true).GetString(stored);
            }
            result.Incomplete=db.Sidecars.ContainsKey(LegacyIncompleteKey);
            if (!db.Sidecars.TryGetValue(Key, out var bytes)) return result;
            if (bytes == null || bytes.Length < 8 || bytes.Length > MaxBytes) throw Invalid();
            using var r = new BinaryReader(new MemoryStream(bytes, false), new UTF8Encoding(false,true));
            uint magic=r.ReadUInt32();
            if(magic==Magic)
            {
                result.Incomplete |= r.ReadBoolean();
                string prefix=r.ReadString();
                if(!string.IsNullOrEmpty(result.Prefix) && !string.IsNullOrEmpty(prefix) && result.Prefix!=prefix) throw Invalid();
                if(!string.IsNullOrEmpty(prefix)) result.Prefix=prefix;
            }
            else if(magic!=MagicV1) throw Invalid();
            if(result.Prefix.Length>256) throw Invalid();
            int count=r.ReadInt32();
            if (count < 0 || count > (bytes.Length-r.BaseStream.Position)/9) throw Invalid();
            for (int i=0;i<count;i++)
            {
                uint id=r.ReadUInt32(); int prefab=r.ReadInt32(); string state=r.ReadString();
                if (id==0 || id>int.MaxValue || prefab<=0 || state.Length>ItemDetails.MaxHammockLength || result.Rows.ContainsKey(id))
                    throw Invalid();
                result.Rows.Add(id,new Row{Prefab=prefab,State=state});
            }
            if (r.BaseStream.Position != r.BaseStream.Length) throw Invalid();
            return result;
        }

        private static InvalidDataException Invalid() => new InvalidDataException("Invalid Hanging Hammocks save projection.");

        internal static bool NeedsReservation(WorldDatabase db, ModCapabilityEntry[] capabilities) =>
            !db.Sidecars.ContainsKey(Key) && Array.Exists(capabilities ?? Array.Empty<ModCapabilityEntry>(),
                row => row != null && string.Equals(row.Guid, Guid, StringComparison.OrdinalIgnoreCase));

        internal static bool HasRoom(WorldDatabase db) => db.Sidecars.ContainsKey(Key) || CheckpointWriter.HasSidecarRoom(db,1);

        internal static bool TryReserve(WorldDatabase db)
        {
            if(db.Sidecars.ContainsKey(Key)) return true;
            if(!HasRoom(db)) return false;
            var prior=ReadSnapshot(db);
            return Store(db,prior);
        }

        internal static bool Write(WorldDatabase db, Dictionary<uint,Row> rows)
        {
            if(!HasRoom(db)) return false;
            var prior=ReadSnapshot(db);
            if(prior.Incomplete) return false;
            var next=new Snapshot{Prefix=prior.Prefix,Rows=rows};
            if(Store(db,next)) return true;
            // Keep the prior complete rows and mark the same reserved slot incomplete.
            // Never consume an additional sidecar when capacity is exactly exhausted.
            if(db.Sidecars.TryGetValue(Key,out byte[] bytes) && BitConverter.ToUInt32(bytes,0)==Magic)
            {
                var flagged=(byte[])bytes.Clone();
                flagged[4]=1;
                db.Sidecars[Key]=flagged;
            }
            else
            {
                prior.Incomplete=true;
                if(!Store(db,prior)) Store(db,new Snapshot{Prefix=prior.Prefix,Incomplete=true});
            }
            return false;
        }

        private static bool Store(WorldDatabase db,Snapshot snapshot)
        {
            if(!HasRoom(db)) return false;
            using var stream=new MemoryStream();
            using var w=new BinaryWriter(stream,new UTF8Encoding(false,true));
            w.Write(Magic); w.Write(snapshot.Incomplete); w.Write(snapshot.Prefix); w.Write(snapshot.Rows.Count);
            foreach(var pair in snapshot.Rows)
            {
                w.Write(pair.Key); w.Write(pair.Value.Prefab); w.Write(pair.Value.State);
                if(stream.Length>MaxBytes) return false;
            }
            db.Sidecars[Key]=stream.ToArray();
            db.Sidecars.Remove(LegacyPrefixKey);
            db.Sidecars.Remove(LegacyIncompleteKey);
            return true;
        }

        internal static void CaptureNativePrefix(WorldDatabase db,string prefix)
        {
            if (string.IsNullOrEmpty(prefix)) return;
            if (prefix.Length>256) throw Invalid();
            var prior=ReadSnapshot(db);
            if(!string.IsNullOrEmpty(prior.Prefix) && prefix!=prior.Prefix)
                throw new InvalidDataException("Hanging Hammocks save namespace changed.");
            prior.Prefix=prefix;
            if(!Store(db,prior)) throw new InvalidDataException(CapacityError);
        }

        // Seed exact public geometry into the current server baseline, NEVER the
        // immutable neutral template. Every later rejoin must see current state.
        internal static void SeedForSolo(WorldDatabase db, string prefix,
            Dictionary<string,string> source, Dictionary<uint,int> nativeItems)
        {
            CaptureNativePrefix(db,prefix);
            if (string.IsNullOrEmpty(prefix) || source==null) return;
            var rows=new Dictionary<uint,Row>();
            foreach(var pair in nativeItems)
            {
                string key=prefix+pair.Key.ToString(CultureInfo.InvariantCulture);
                if (!source.TryGetValue(key,out var state) || string.IsNullOrEmpty(state)) continue;
                if (state.Length>ItemDetails.MaxHammockLength)
                    throw new InvalidDataException("Imported Hanging Hammocks state exceeds its supported size.");
                rows.Add(pair.Key,new Row{Prefab=pair.Value,State=state});
            }
            if(rows.Count>0 && !Write(db,rows))
                throw new InvalidDataException("Imported Hanging Hammocks projection exceeds its supported size.");
        }

        // A legacy positive describes an attached world-space geometry, not an
        // item tucked away in inventory or a crate. Shared by rejoin and export.
        internal static bool LegacyHammockPlacement(ItemPlacementKind placement) =>
            placement == ItemPlacementKind.WorldShore || placement == ItemPlacementKind.VesselDeck || placement == ItemPlacementKind.Fixture;

        internal static void ApplyNative(WorldDatabase db, Dictionary<string,string> data,
            Dictionary<uint,int> nativeItems, string loadedPrefix, Dictionary<uint,int> sourceItems = null)
        {
            var snapshot=ReadSnapshot(db);
            if(snapshot.Incomplete)
                throw new InvalidDataException("Hanging Hammocks projection exceeded its durable bound. Native save was not replaced.");
            if(!db.Sidecars.ContainsKey(Key) && !string.IsNullOrEmpty(loadedPrefix) && !HasRoom(db))
                throw new InvalidDataException(CapacityError);
            // Legacy evidence is positive only. A retired adapter with no verified
            // namespace cannot claim any of the owner's opaque native keys.
            bool legacy = db.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarItemDetails) &&
                (!string.IsNullOrEmpty(loadedPrefix) || !string.IsNullOrEmpty(snapshot.Prefix));
            string prefix = null;
            if (legacy)
            {
                foreach (var pair in ServerModCompatCoordinator.ReadStoredItemDetails(db))
                {
                    uint id = pair.Key;
                    if (pair.Value.Hammock == null || snapshot.Rows.ContainsKey(id) ||
                        !nativeItems.TryGetValue(id, out int prefab) || prefab != pair.Value.LegacyHammockPrefab ||
                        (sourceItems != null && sourceItems.TryGetValue(id, out int original) && original != prefab))
                        continue;
                    // Rejoin publishes legacy positive geometry only for a world-space item.
                    // An omitted or stowed item is not proof of a historical unhang.
                    var placement = db.Items[id].Placement;
                    if (!LegacyHammockPlacement(placement))
                        continue;
                    prefix ??= ResolveNativePrefix(snapshot.Prefix, loadedPrefix);
                    data[prefix + id.ToString(CultureInfo.InvariantCulture)] = pair.Value.Hammock;
                }
            }
            if (snapshot.Rows.Count == 0) return;
            prefix ??= ResolveNativePrefix(snapshot.Prefix, loadedPrefix);
            foreach(var pair in snapshot.Rows)
            {
                string key=prefix+pair.Key.ToString(CultureInfo.InvariantCulture);
                bool present=nativeItems.TryGetValue(pair.Key,out int prefab);
                if(present && prefab!=pair.Value.Prefab) continue;
                // A current matching native row is authoritative. When it was
                // omitted or despawned, do not erase a retained key belonging to
                // another (or ambiguous) source prefab, even after HAM2 migration.
                if (!present && sourceItems != null && sourceItems.TryGetValue(pair.Key, out int originalPrefab) &&
                    originalPrefab != pair.Value.Prefab) continue;
                bool stowed=db.Items.TryGetValue(pair.Key,out var item) && item!=null &&
                    (item.Placement==ItemPlacementKind.PlayerBelt || item.Placement==ItemPlacementKind.Container);
                if(!present || stowed || pair.Value.State.Length==0) data.Remove(key);
                else data[key]=pair.Value.State;
            }
        }

        private static string ResolveNativePrefix(string saved, string loaded)
        {
            if (!string.IsNullOrEmpty(saved) && !string.IsNullOrEmpty(loaded) && saved != loaded)
                throw new InvalidDataException("Hanging Hammocks save namespace changed; use the matching mod before saving.");
            string prefix = string.IsNullOrEmpty(saved) ? loaded : saved;
            if (string.IsNullOrEmpty(prefix) || prefix.Length > 256)
                throw new InvalidDataException("Cannot safely publish Hanging Hammocks save data without its original mod namespace. Re-enable the matching mod and retry.");
            return prefix;
        }
    }
}
