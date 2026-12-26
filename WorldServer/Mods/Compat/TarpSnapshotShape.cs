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
        private const string MutationField = "sailwindCoopMutations";
        private const string RevisionField = "sailwindCoopTarpRevisions";
        private const string RequestField = "sailwindCoopTarpRequest", ResultField = "sailwindCoopTarpResult";
        private const string AppliedField = "sailwindCoopTarpApplied";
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
            internal bool ExplicitRemovals, ExplicitMutations;
            internal readonly List<Mutation> Mutations = new List<Mutation>();
            internal List<string> Revisions;
            internal string Request; internal int Result; // 0=accepted, 1=conflict, 2=blocked
            internal List<int> Applied;
        }

        internal sealed class Mutation
        {
            // Previous local record (null only for a newly attached tarp), and the
            // exact row in the submitted ordinary full snapshot (-1 for untie).
            internal Row Before, After;
            internal string Revision; internal bool Seed;
        }

        // Match the native adapter's geometric and wear tolerances. Compare all
        // remaining metadata, including colour, nailed and unknown vendor fields.
        internal static bool SameState(Row a, Row b)
        {
            if (!a.SameAnchors(b) || a.Fields.Count != b.Fields.Count) return false;
            foreach(var pair in a.Fields)
            {
                if (!b.Fields.TryGetValue(pair.Key,out var value)) return false;
                switch(pair.Key)
                {
                    case "ship": case "corners": break; // caller has proved a stable vessel/shore anchor
                    case "wear":
                        if(!FiniteNumber(pair.Value,out float aw) || !FiniteNumber(value,out float bw) ||
                            Math.Abs(aw-bw)>2f) return false;
                        break;
                    case "turns":
                        if (!(pair.Value is List<object> aq) || !(value is List<object> bq) || aq.Count!=bq.Count) return false;
                        for(int i=0;i<aq.Count;i+=4)
                        {
                            float dot=0;
                            for(int j=0;j<4;j++)
                            {
                                if(!FiniteNumber(aq[i+j],out float av) || !FiniteNumber(bq[i+j],out float bv)) return false;
                                dot+=av*bv;
                            }
                            if(Math.Abs(dot)<0.999f) return false;
                        }
                        break;
                    default:
                        if(Compact(SimpleJson.SerializeObject(new Dictionary<string,object>{{"v",pair.Value}},false))!=
                            Compact(SimpleJson.SerializeObject(new Dictionary<string,object>{{"v",value}},false))) return false;
                        break;
                }
            }
            return true;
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
                if(set.ExplicitRemovals && !ReadRows(root,RemovalField,false,set.Removed)) return false;
                if(root.TryGetValue(RevisionField,out var rawRevisions))
                {
                    if(!(rawRevisions is List<object> revisions) || revisions.Count!=set.Rows.Count) return false;
                    set.Revisions=new List<string>(revisions.Count);
                    foreach(var raw in revisions)
                    {
                        if(!(raw is string token) || !Guid.TryParseExact(token,"N",out var revision) || revision==Guid.Empty) return false;
                        set.Revisions.Add(token);
                    }
                }
                if(root.TryGetValue(RequestField,out var rawRequest))
                {
                    if(!(rawRequest is string request) || !Guid.TryParseExact(request,"N",out var id) || id==Guid.Empty) return false;
                    set.Request=request;
                    if(root.TryGetValue(ResultField,out var rawResult))
                    {
                        if(!(rawResult is long result) || result<0 || result>2) return false;
                        set.Result=(int)result;
                    }
                }
                else if(root.ContainsKey(ResultField)) return false;
                if(root.TryGetValue(AppliedField,out var rawApplied))
                {
                    if(set.Request==null || set.Revisions==null || !(rawApplied is List<object> applied) || applied.Count>4096) return false;
                    set.Applied=new List<int>(applied.Count); var seen=new HashSet<int>();
                    foreach(var raw in applied)
                    {
                        if(!(raw is long index) || index<0 || index>=4096 || !seen.Add((int)index)) return false;
                        set.Applied.Add((int)index);
                    }
                }
                set.ExplicitMutations=root.TryGetValue(MutationField,out var rawChanges);
                if(!set.ExplicitMutations) return true;
                if(!(rawChanges is List<object> changes) || changes.Count>4096) return false;
                var used=new HashSet<int>();
                foreach(var change in changes)
                {
                    if(!(change is Dictionary<string,object> fields) || !fields.TryGetValue("old",out var prior) ||
                        !fields.TryGetValue("row",out var rawIndex) || !(rawIndex is long index) ||
                        index < -1 || index>=set.Rows.Count || (index>=0 && !used.Add((int)index))) return false;
                    Row before=null, after=index>=0 ? set.Rows[(int)index] : null;
                    if(prior!=null && !TryRecord(prior,false,out before)) return false;
                    if(before==null && after==null || before!=null && after!=null &&
                        (before.Ship!=after.Ship || !before.SameAnchors(after))) return false;
                    string token=null;
                    if(fields.TryGetValue("revision",out var observed) && observed!=null)
                    {
                        if(!(observed is string value) || !Guid.TryParseExact(value,"N",out var revision) || revision==Guid.Empty || before==null) return false;
                        token=value;
                    }
                    bool seed=false;
                    if(fields.TryGetValue("seed",out var rawSeed))
                    {
                        if(!(rawSeed is bool flag)) return false;
                        seed=flag;
                    }
                    if(seed && (before!=null || after==null || token!=null)) return false;
                    set.Mutations.Add(new Mutation {Before=before,After=after,Revision=token,Seed=seed});
                }
                return true;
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
        internal static string Write(IList<Row> rows, List<object> removals=null, List<object> mutations=null, List<string> revisions=null, string request=null, int? result=null, List<int> applied=null)
        {
            var a=new List<object>(); var b=new List<object>();
            for(int i=0;i<rows.Count;i++) (rows[i].Four ? a : b).Add(rows[i].Fields);
            var root=new Dictionary<string,object> { {"cargo",Array.Empty<object>()},{"otherTarps",b},
                {"removedCargo",Array.Empty<object>()},{"savedHour",0},{"tarps",a},{"version",1} };
            if (removals!=null) root.Add(RemovalField,removals);
            if (mutations!=null) root.Add(MutationField,mutations);
            if (revisions!=null) root.Add(RevisionField,revisions);
            if (request!=null) root.Add(RequestField,request);
            if (result.HasValue) root.Add(ResultField,result.Value);
            if (applied!=null) root.Add(AppliedField,applied);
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
        // Always carry the original full vendor snapshot for older p149 servers.
        // On current servers only a locally witnessed change may update/add/remove
        // a row: merely retaining a stale snapshot of another tarp is not a write.
        internal static string MarkMutations(string before,string after,string observed=null,string request=null)
        {
            if(!TryRead(before,out var prior) || !TryRead(after,out var current)) return null;
            var mutations=new List<object>(); var removals=new List<object>();
            TryRead(observed,out var view);
            string Revision(Row row)
            {
                if(row==null || view?.Revisions==null) return null;
                string result=null;
                for(int i=0;i<view.Rows.Count;i++)
                    if(view.Rows[i].Ship==row.Ship && view.Rows[i].SameAnchors(row))
                    {
                        if(result!=null) return null; // ambiguous prior identity
                        result=view.Revisions[i];
                    }
                return result;
            }
            var matched=new HashSet<Row>();
            for(int i=0;i<current.Rows.Count;i++)
            {
                var row=current.Rows[i]; Row old=null;
                foreach(var candidate in prior.Rows)
                    if(candidate.Ship==row.Ship && candidate.SameAnchors(row))
                    {
                        if(old!=null || matched.Contains(candidate)) return null;
                        old=candidate;
                    }
                if(old!=null) matched.Add(old);
                if(old==null || !SameState(old,row))
                    mutations.Add(new Dictionary<string,object>{{"old",old?.Fields},{"row",i},{"revision",Revision(old)}});
                else if(Revision(old)==null)
                    mutations.Add(new Dictionary<string,object>{{"old",null},{"row",i},{"seed",true}});
            }
            foreach(var old in prior.Rows)
                if(!matched.Contains(old))
                {
                    removals.Add(old.Fields);
                    mutations.Add(new Dictionary<string,object>{{"old",old.Fields},{"row",-1},{"revision",Revision(old)}});
                }
            return Write(current.Rows,removals,mutations,request:request);
        }

        internal static string MarkSeed(string current,string request)
        {
            if(!TryRead(current,out var snapshot)) return null;
            var seeds=new List<object>();
            for(int i=0;i<snapshot.Rows.Count;i++)
                seeds.Add(new Dictionary<string,object>{{"old",null},{"row",i},{"seed",true}});
            // No legacy removal member: old p149 servers respond to this ordinary
            // full snapshot even when every local row is already known.
            return Write(snapshot.Rows,mutations:seeds,request:request);
        }

        internal static string Receipt(string canonical,string request,int result,List<int> applied=null)
        {
            if(request==null) return canonical;
            if(TryRead(canonical,out var view) && view.Revisions!=null)
            {
                string payload=Write(view.Rows,revisions:view.Revisions,request:request,result:result,applied:applied);
                if(TarpStateMsg.Fits(payload)) return payload;
            }
            // No safe canonical projection fits. This is a blocked notification,
            // not an empty replacement: the client preserves its local scene.
            return Write(Array.Empty<Row>(),revisions:new List<string>(),request:request,result:2);
        }

        internal static string RebaseObserved(string observed,string sent,string receipt)
        {
            if(!TryRead(sent,out var operation) || operation.Request==null ||
                !TryRead(receipt,out var ack) || ack.Request!=operation.Request || ack.Applied==null || ack.Revisions==null) return observed;
            TryRead(observed,out var previous);
            var rows=new List<Row>(); var revisions=new List<string>();
            if(previous?.Revisions!=null)
            { rows.AddRange(previous.Rows); revisions.AddRange(previous.Revisions); }

            // Only tokens explicitly vouched for by our own successful mutation
            // may advance before the full canonical view has actually been applied.
            // A foreign detach+reattach of identical X appearing in our Y receipt
            // must NOT grant the locally queued edit of old X its new generation.
            bool Matches(Row a,Row b)=>a.Ship==b.Ship && a.SameAnchors(b);
            foreach(int index in ack.Applied)
            {
                if(index>=operation.Mutations.Count) return observed;
                var m=operation.Mutations[index];
                var anchor=m.After ?? m.Before;
                int prior=-1;
                for(int i=0;i<rows.Count;i++)
                    if(Matches(rows[i],anchor))
                    {
                        if(prior>=0) return observed;
                        prior=i;
                    }
                int fresh=-1;
                if(m.After!=null)
                {
                    for(int i=0;i<ack.Rows.Count;i++)
                        if(Matches(ack.Rows[i],m.After) && SameState(ack.Rows[i],m.After))
                        {
                            if(fresh>=0) return observed;
                            fresh=i;
                        }
                    if(fresh<0) continue;
                }
                if(prior>=0) {rows.RemoveAt(prior); revisions.RemoveAt(prior);}
                if(fresh>=0) {rows.Add(ack.Rows[fresh]); revisions.Add(ack.Revisions[fresh]);}
            }
            // Write groups four-corner rows before other shapes; the revision
            // sequence must follow the same grouping.
            var ordered=new List<string>(rows.Count);
            for(int i=0;i<rows.Count;i++) if(rows[i].Four) ordered.Add(revisions[i]);
            for(int i=0;i<rows.Count;i++) if(!rows[i].Four) ordered.Add(revisions[i]);
            return Write(rows,revisions:ordered);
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
    // Pure client mutation sequencer shared with headless smoke. One in-flight
    // mutation on a current server: remote full views cannot overwrite a
    // locally queued edit, whose next before/after pair is rebased on our ACK.
    internal sealed class TarpMutationQueue
    {
        private string _before,_after,_observed,_incoming,_outstanding,_sent;
        private bool _queued,_initial,_initialOutstanding,_modern,_legacy;
        private float _deadline;
        internal string Failure {get; private set;}
        internal bool Blocked => Failure!=null;
        internal bool NeedsInitial => !_initial && !Blocked;
        internal bool NeedsBefore => _before==null && !Blocked;
        internal void CaptureBefore(string snapshot) { if(NeedsBefore) _before=snapshot; }
        internal void CaptureAfter(string snapshot) { if(!Blocked){_after=snapshot; _queued=true;} }
        internal void EndIdleFrame() { if(!_queued) _before=null; }
        private void ClearEdit() { _before=_after=null; _queued=false; }

        internal string Next(float now,Func<string> native)
        {
            if(Blocked) return null;
            if(_outstanding!=null)
            {
                if(now<_deadline) return null;
                if(_modern)
                { Failure="The server did not acknowledge a tarp change; local tarps were retained."; return null; }
                // A genuinely old server has no request ACK. Its initial seed
                // normally provokes a legacy canonical reply; even if missing,
                // bounded fallback resumes the ordinary full-snapshot pathway.
                _outstanding=null; _sent=null; _legacy=true;
            }
            if(!_initial)
            {
                if(_queued && _before==null)
                { Failure="The initial local tarp action had no before snapshot; local tarps were retained."; return null; }
                string request=Guid.NewGuid().ToString("N");
                string seed=TarpSnapshotShape.MarkSeed(_before??native(),request);
                if(seed==null || !TarpStateMsg.Fits(seed))
                { Failure="Unable to seed the existing local tarp scene; it was retained."; return null; }
                _initial=true; _initialOutstanding=true; _outstanding=request; _sent=seed; _deadline=now+(_modern?15f:8f);
                return seed;
            }
            if(!_queued) return null;
            string id=_legacy&&!_modern?null:Guid.NewGuid().ToString("N");
            string payload=TarpSnapshotShape.MarkMutations(_before,_after,_observed,id);
            if(payload==null || !TarpStateMsg.Fits(payload))
            { Failure="Unable to publish a witnessed local tarp change; local tarps were retained."; return null; }
            ClearEdit();
            if(id==null) _incoming=null; // old server may omit its own full-snapshot echo
            _initialOutstanding=false; _outstanding=id; _sent=id==null?null:payload; _deadline=now+15f;
            return payload;
        }

        internal void Receive(string canonical)
        {
            if(!TarpSnapshotShape.TryRead(canonical,out var view)) return;
            if(view.Revisions!=null) { _modern=true; _legacy=false; }
            _incoming=canonical;
            if(_outstanding!=null)
            {
                if(view.Request==_outstanding)
                {
                    bool seeding=_initialOutstanding;
                    _outstanding=null;
                    if(view.Result==2)
                    { Failure="The server could not preserve this tarp change; local tarps were retained."; return; }
                    // Do not rebase later edits onto a rejected incarnation.
                    // Initial seed conflicts are resolved by the queued witnessed
                    // action itself (unknown rows cannot revive tombstones).
                    if(view.Result==1 && !seeding) ClearEdit();
                    _observed=TarpSnapshotShape.RebaseObserved(_observed,_sent,canonical);
                    _sent=null;
                }
                else if(!_modern && view.Revisions==null)
                { _legacy=true; _outstanding=null; _sent=null; _observed=canonical; }
                // An unrelated modern canonical while our own ACK is pending is
                // not an acknowledgement, and must not overwrite our local edit.
            }
            else if(view.Request!=null && view.Result==2)
                Failure="The server could not preserve this tarp change; local tarps were retained.";
        }

        internal string TakeCanonical()
        {
            if(Blocked || !_initial || _outstanding!=null || _queued) return null;
            string canonical=_incoming; _incoming=null;
            // Receiving a view is not proof that the vendor actually accepted it.
            return canonical;
        }
        internal void ConfirmApplied(string canonical,bool applied)
        {
            if(!applied)
            {
                Failure="The vendor could not apply the canonical tarp scene; further local synchronization was paused.";
                return;
            }
            _observed=canonical; _before=null;
        }

    }

}
