using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Vendor v1 DataContractJsonSerializer: ship is a save scene index, or -1 for real-world
    // corners. Keep the ENTIRE record including optional colour/nailed and unknown vendor fields.
    internal static class TarpSnapshotShape
    {
        internal const string RemovalField = "sailwindCoopUntied";
        internal sealed class Row
        {
            internal bool Four; internal int Ship; internal float X, Z;
            internal Dictionary<string,object> Fields;
            internal float[] Corners;
            internal bool SameAnchors(Row other)
            {
                if (Corners.Length != other.Corners.Length) return false;
                for(int i=0;i<Corners.Length;i++) if(Math.Abs(Corners[i]-other.Corners[i])>0.05f) return false;
                return true; // matches the native adapter's five-centimetre tolerance
            }
            internal string Geometry; // physical anchors, excluding wear, colour and other mutable fields
        }
        internal sealed class Set
        {
            internal readonly List<Row> Rows = new List<Row>(), Removed = new List<Row>();
            internal bool ExplicitRemovals;
        }

        private static bool FiniteNumber(object value, out float f)
        {
            f = value is long i ? i : value is double d ? (float)d : float.NaN;
            return !float.IsNaN(f) && !float.IsInfinity(f);
        }

        internal static bool TryRecord(object value, bool four, out Row row)
        {
            row = null;
            if (!(value is Dictionary<string,object> fields) || !fields.TryGetValue("ship",out var shipValue) ||
                !(shipValue is long ship) || ship < -1 || ship > ushort.MaxValue ||
                !fields.TryGetValue("corners",out var rawCorners) || !(rawCorners is List<object> corners) ||
                corners.Count < 9 || corners.Count % 3 != 0 || (four && corners.Count != 12) ||
                !fields.TryGetValue("turns",out var rawTurns) || !(rawTurns is List<object> turns) ||
                turns.Count != (corners.Count / 3)*4) return false;
            var key = new StringBuilder(corners.Count*8);
            float x=0, z=0; var positions=new float[corners.Count];
            for (int i=0; i<corners.Count; i++)
            {
                if (!FiniteNumber(corners[i],out float n)) return false;
                positions[i]=n;
                if (i==0) x=n; if(i==2) z=n;
                key.Append(n.ToString("R",CultureInfo.InvariantCulture)).Append(';');
            }
            foreach (var n in turns) if (!FiniteNumber(n,out _)) return false;
            if (fields.TryGetValue("wear",out var wear) && !FiniteNumber(wear,out _)) return false;
            row = new Row { Four=four, Ship=(int)ship, X=x, Z=z, Fields=fields, Corners=positions, Geometry=key.ToString() };
            return true;
        }

        // SimpleJson is shared with config readers. Vendor packets never contain comments, and
        // nesting is bounded here before handing a network string to its recursive reader.
        internal static bool SafeJson(string text)
        {
            if (string.IsNullOrEmpty(text) || !TarpStateMsg.Fits(text)) return false;
            int depth=0; bool quoted=false, escaped=false;
            foreach(char c in text)
            {
                if (quoted)
                {
                    if (escaped) escaped=false;
                    else if (c=='\\') escaped=true;
                    else if (c=='"') quoted=false;
                    continue;
                }
                if(c=='"') quoted=true;
                else if(c=='/' || c=='#') return false;
                else if(c=='{' || c=='[') { if(++depth>9) return false; }
                else if(c=='}' || c==']') { if(--depth<0) return false; }
            }
            return !quoted && depth==0;
        }
        internal static bool TryRead(string text, out Set set)
        {
            set = new Set();
            if (!SafeJson(text)) return false;
            try
            {
                var root = SimpleJson.ParseObject(text);
                if (!root.TryGetValue("version",out var ver) || !(ver is long v) || v!=1 ||
                    !root.TryGetValue("cargo",out var c) || !(c is List<object> cargo) || cargo.Count!=0 ||
                    !root.TryGetValue("removedCargo",out var rc) || !(rc is List<object> removedCargo) || removedCargo.Count!=0 ||
                    !root.TryGetValue("savedHour",out var h) || !FiniteNumber(h,out float hour) || hour!=0 ||
                    !ReadRows(root,"tarps",true,set.Rows) || !ReadRows(root,"otherTarps",false,set.Rows)) return false;
                set.ExplicitRemovals = root.ContainsKey(RemovalField);
                return !set.ExplicitRemovals || ReadRows(root,RemovalField,false,set.Removed);
            }
            catch(Exception e) when (e is IOException || e is FormatException || e is ArgumentException || e is OverflowException) { return false; }
        }
        private static bool ReadRows(Dictionary<string,object> root, string key, bool four, List<Row> target)
        {
            if (!root.TryGetValue(key,out var raw) || !(raw is List<object> list) || list.Count > 4096-target.Count) return false;
            foreach(var value in list)
            {
                if (!TryRecord(value,four,out var row)) return false;
                target.Add(row);
            }
            return true;
        }
        internal static string Write(IList<Row> rows, List<object> removals=null)
        {
            var a=new List<object>(); var b=new List<object>();
            for(int i=0;i<rows.Count;i++) (rows[i].Four ? a : b).Add(rows[i].Fields);
            var root=new Dictionary<string,object> { {"cargo",Array.Empty<object>()},{"otherTarps",b},
                {"removedCargo",Array.Empty<object>()},{"savedHour",0},{"tarps",a},{"version",1} };
            if (removals!=null) root.Add(RemovalField,removals);
            return Compact(SimpleJson.SerializeObject(root,false));
        }
        internal static string Compact(string json)
        {
            var s=new StringBuilder(json.Length); bool quoted=false, escaped=false;
            foreach(var c in json)
            {
                if(!quoted && char.IsWhiteSpace(c)) continue;
                s.Append(c);
                if(escaped) escaped=false;
                else if(quoted && c=='\\') escaped=true;
                else if(c=='"') quoted=!quoted;
            }
            return s.ToString();
        }
        internal static string MarkRemovals(string before, string after)
        {
            if (!TryRead(after,out var current)) return after;
            var removed=new List<object>();
            if (before!=null && TryRead(before,out var prior))
            {
                var kept = new HashSet<string>(StringComparer.Ordinal);
                foreach(var r in current.Rows) kept.Add(r.Ship.ToString(CultureInfo.InvariantCulture)+":"+r.Geometry);
                foreach(var r in prior.Rows)
                    if(!kept.Contains(r.Ship.ToString(CultureInfo.InvariantCulture)+":"+r.Geometry) &&
                        !current.Rows.Exists(n=>n.Ship==r.Ship && n.SameAnchors(r))) removed.Add(r.Fields);
            }
            // Optional JSON member, understood even by the previous vendor reader (ignored).
            // No new packet type, extra bytes following the packet, or assumed peer capability.
            return Write(current.Rows,removed);
        }
    }
}
