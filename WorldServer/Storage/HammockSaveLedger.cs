using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Private world-scoped save projection. In contrast to legacy compat:itemdetails,
    // a known empty value is an explicit unhang, not absence of an observation.
    internal static class HammockSaveLedger
    {
        internal const string Key = "compat:hammock-save-v1";
        private const string PrefixKey = "vanilla:hammock-prefix-v1";
        internal const string IncompleteKey = "compat:hammock-save-incomplete";
        private const uint Magic = 0x314d4148; // HAM1
        private const int MaxBytes = 16 * 1024 * 1024; // WST sidecar bound
        internal sealed class Row
        {
            internal int Prefab;
            internal string State;
        }

        internal static Dictionary<uint,Row> Read(WorldDatabase db)
        {
            var rows = new Dictionary<uint,Row>();
            if (!db.Sidecars.TryGetValue(Key, out var bytes)) return rows;
            if (bytes == null || bytes.Length < 8 || bytes.Length > MaxBytes)
                throw new InvalidDataException("Invalid Hanging Hammocks save projection.");
            using var r = new BinaryReader(new MemoryStream(bytes, false), new UTF8Encoding(false,true));
            if (r.ReadUInt32() != Magic) throw new InvalidDataException("Invalid Hanging Hammocks save projection.");
            int count=r.ReadInt32();
            if (count < 0 || count > (bytes.Length - 8) / 9)
                throw new InvalidDataException("Invalid Hanging Hammocks save projection count.");
            for (int i=0;i<count;i++)
            {
                uint id=r.ReadUInt32(); int prefab=r.ReadInt32(); string state=r.ReadString();
                if (id==0 || id>int.MaxValue || prefab<=0 || state.Length>ItemDetails.MaxHammockLength || rows.ContainsKey(id))
                    throw new InvalidDataException("Invalid Hanging Hammocks save projection row.");
                rows.Add(id,new Row{Prefab=prefab,State=state});
            }
            if (r.BaseStream.Position != r.BaseStream.Length)
                throw new InvalidDataException("Unexpected Hanging Hammocks save projection data.");
            return rows;
        }

        internal static void Write(WorldDatabase db, Dictionary<uint,Row> rows)
        {
            if (db.Sidecars.ContainsKey(IncompleteKey)) return;
            using var stream=new MemoryStream();
            using var w=new BinaryWriter(stream,new UTF8Encoding(false,true));
            w.Write(Magic); w.Write(rows.Count);
            foreach(var pair in rows)
            {
                w.Write(pair.Key); w.Write(pair.Value.Prefab); w.Write(pair.Value.State);
                if(stream.Length>MaxBytes)
                {
                    // Preserve the last complete projection and never publish a lossy vanilla save.
                    // Ordinary live item synchronization can keep running.
                    db.Sidecars[IncompleteKey]=new byte[]{1};
                    return;
                }
            }
            db.Sidecars[Key]=stream.ToArray();
        }

        internal static void CaptureNativePrefix(WorldDatabase db,string prefix)
        {
            if (string.IsNullOrEmpty(prefix)) return;
            if (prefix.Length>256) throw new InvalidDataException("Unsupported Hanging Hammocks save namespace.");
            db.Sidecars[PrefixKey]=new UTF8Encoding(false,true).GetBytes(prefix);
        }

        // Seed only exact native instance keys from the trusted Solo source.
        // No arbitrary vendor namespace or private modData is copied to guests.
        internal static Dictionary<string,string> SeedForSolo(WorldDatabase db, string prefix,
            Dictionary<string,string> source, Dictionary<uint,int> nativeItems)
        {
            var publicGeometry=new Dictionary<string,string>(StringComparer.Ordinal);
            CaptureNativePrefix(db,prefix);
            if (string.IsNullOrEmpty(prefix) || source==null) return publicGeometry;
            var rows=new Dictionary<uint,Row>();
            foreach(var pair in nativeItems)
            {
                string key=prefix+pair.Key.ToString(CultureInfo.InvariantCulture);
                if (!source.TryGetValue(key,out var state) || string.IsNullOrEmpty(state)) continue;
                if (state.Length>ItemDetails.MaxHammockLength)
                    throw new InvalidDataException("Imported Hanging Hammocks state exceeds its supported size.");
                rows.Add(pair.Key,new Row{Prefab=pair.Value,State=state});
                publicGeometry.Add(key,state);
            }
            if(rows.Count>0)
            {
                Write(db,rows);
                if(db.Sidecars.ContainsKey(IncompleteKey))
                    throw new InvalidDataException("Imported Hanging Hammocks projection exceeds its supported size.");
            }
            return publicGeometry;
        }

        internal static void ApplyNative(WorldDatabase db, Dictionary<string,string> data,
            Dictionary<uint,int> nativeItems, string loadedPrefix)
        {
            if (db.Sidecars.ContainsKey(IncompleteKey))
                throw new InvalidDataException("Hanging Hammocks projection exceeded its durable bound. Native save was not replaced.");
            var rows=Read(db);
            if(rows.Count==0) return;
            string prefix=loadedPrefix;
            if (db.Sidecars.TryGetValue(PrefixKey,out byte[] stored))
            {
                if(stored==null || stored.Length>1024) throw new InvalidDataException("Invalid stored Hanging Hammocks save namespace.");
                string imported=new UTF8Encoding(false,true).GetString(stored);
                if(!string.IsNullOrEmpty(prefix) && prefix!=imported)
                    throw new InvalidDataException("Hanging Hammocks save namespace changed; use the matching mod before saving.");
                prefix=imported;
            }
            if(string.IsNullOrEmpty(prefix) || prefix.Length>256)
                throw new InvalidDataException("Cannot safely publish Hanging Hammocks save data without its original mod namespace. Re-enable the matching mod and retry.");
            foreach(var pair in rows)
            {
                string key=prefix+pair.Key.ToString(CultureInfo.InvariantCulture);
                // Old records must never be permitted to overwrite the key of another prefab.
                bool present=nativeItems.TryGetValue(pair.Key,out int prefab);
                if(present && prefab!=pair.Value.Prefab) continue;
                if(!present || pair.Value.State.Length==0) data.Remove(key);
                else data[key]=pair.Value.State;
            }
        }
    }
}
