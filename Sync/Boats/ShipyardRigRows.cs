using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SailwindCoop.Sync
{
    // SE indexes by mast number and then by list position, NOT by the sail prefab it stores.
    // Prove the association before its loader gets a chance to change the wrong sail.
    internal static class ShipyardRigRows
    {
        private static bool Int(string s, out int n) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n);
        private static bool Number(string s, out float n) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out n) &&
            !float.IsInfinity(n) && !float.IsNaN(n);

        private sealed class Rig
        {
            internal readonly List<int> Order = new List<int>();
            internal readonly Dictionary<int,List<string>> Rows = new Dictionary<int,List<string>>();
            internal string Stamp;
        }

        private static Rig Parse(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > ShipyardExpansionRig.MaxChars) return null;
            var rig = new Rig();
            int bar = text.IndexOf('|'), end = bar < 0 ? text.Length : bar;
            rig.Stamp = bar < 0 ? "" : text.Substring(bar);
            if (bar >= 0 && !Version.TryParse(text.Substring(bar + 1), out _)) return null;
            for (int i = 0; i < end;)
            {
                int open = text.IndexOf('(',i), close = open < 0 ? -1 : text.IndexOf(')', open + 1);
                if (open <= i || close <= open + 1 || close >= end || !Int(text.Substring(i,open-i),out int mast) || mast < 0 || rig.Rows.ContainsKey(mast))
                    return null;
                var rows = new List<string>();
                for (int k=open+1;k<close;)
                {
                    int stop=text.IndexOf(']',k);
                    if (stop <= k || stop >= close) return null;
                    string row=text.Substring(k,stop-k); string[] f=row.Split(',');
                    if (f.Length<4 || f.Length>6 || !Int(f[0],out int p) || p<0 || !Number(f[1],out _) || !Number(f[2],out _) ||
                        !Number(f[3],out _) || (f.Length>=5 && !bool.TryParse(f[4],out _))) return null;
                    rows.Add(row); k=stop+1;
                }
                rig.Rows.Add(mast, rows); rig.Order.Add(mast); i=close+1;
            }
            return rig;
        }

        // Match every source row, including unpaid rows, before filtering the two representations identically.
        internal static string Project(string text, int[] masts, int[] prefabs, bool[] selected)
        {
            var rig=Parse(text);
            if (rig==null || masts==null || prefabs==null || selected==null || masts.Length!=prefabs.Length || prefabs.Length!=selected.Length) return null;
            var consumed=new Dictionary<int,int>(); var kept=new Dictionary<int,StringBuilder>();
            for(int i=0;i<masts.Length;i++)
            {
                int m=masts[i]; consumed.TryGetValue(m,out int index);
                if(!rig.Rows.TryGetValue(m,out var group) || index>=group.Count) return null;
                string row=group[index]; if(!Int(row.Substring(0,row.IndexOf(',')),out int id) || id!=prefabs[i]) return null;
                consumed[m]=index+1;
                if(selected[i])
                {
                    if(!kept.TryGetValue(m,out var b)) kept[m]=b=new StringBuilder();
                    b.Append(row).Append(']');
                }
            }
            var output=new StringBuilder();
            foreach(int m in rig.Order)
            {
                if(!consumed.TryGetValue(m,out int n) || n!=rig.Rows[m].Count) return null;
                if(kept.TryGetValue(m,out var b)) output.Append(m.ToString(CultureInfo.InvariantCulture)).Append('(').Append(b).Append(')');
            }
            return output.Append(rig.Stamp).ToString();
        }

        // A newer SE can re-encode an older entry: compare represented fields, never stamp or spelling.
        internal static bool Matches(string wanted,string actual)
        {
            var a=Parse(wanted); var b=Parse(actual);
            if(a==null || b==null || a.Rows.Count!=b.Rows.Count) return false;
            foreach(var pair in a.Rows)
            {
                if(!b.Rows.TryGetValue(pair.Key,out var g) || g.Count!=pair.Value.Count) return false;
                for(int i=0;i<g.Count;i++)
                {
                    var x=pair.Value[i].Split(',');var y=g[i].Split(',');
                    if(!Int(x[0],out int xp)||!Int(y[0],out int yp)||xp!=yp) return false;
                    for(int j=1;j<=3;j++)
                        if(!Number(x[j],out float xf)||!Number(y[j],out float yf)||Math.Abs(xf-yf)>0.0001f) return false;
                    if(x.Length>4 && (y.Length<=4 || bool.Parse(x[4])!=bool.Parse(y[4]))) return false;
                    if(x.Length>5 && (y.Length<=5 || x[5]!=y[5])) return false;
                }
            }
            return true;
        }
    }
}
