using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        private sealed class AnchoredTarp
        {
            internal Guid Vessel; // Empty iff this is a real-world shore record
            internal TarpSnapshotShape.Row Row;
            internal string Json;
            internal readonly string Revision=Guid.NewGuid().ToString("N");
        }
        private sealed class ScopeView
        {
            internal uint Bubble; internal byte[] Pet;
            // Keep the last actually delivered presentation separate from today's unprojectable set.
            // A null projected singleton does not imply the guest currently has no visible animals.
            internal bool MayShowPet;
            internal List<AnchoredTarp> Tarps = new List<AnchoredTarp>();
            internal List<int> Addresses = new List<int>();
            internal bool SameTarps(ScopeView other)
            {
                if (other == null || Tarps.Count != other.Tarps.Count) return false;
                for(int i=0;i<Tarps.Count;i++) if (!ReferenceEquals(Tarps[i],other.Tarps[i]) || Addresses[i]!=other.Addresses[i]) return false;
                return true;
            }
        }
        internal const string StableTarpTombstones = "compat:tarp-untied-v1";
        // An older full-snapshot publisher cannot prove it newly attached an
        // anchor after untie. Preserve this fence across a checkpoint/restart.
        private readonly SortedDictionary<string,AnchoredTarp> _tarpTombstones = new SortedDictionary<string,AnchoredTarp>(StringComparer.Ordinal);
        private readonly SortedDictionary<string,AnchoredTarp> _tarpRecords = new SortedDictionary<string,AnchoredTarp>(StringComparer.Ordinal);
        private readonly Dictionary<uint,ScopeView> _views = new Dictionary<uint,ScopeView>();

        private uint RouteForShore(float x, float z)
        {
            if (_scopePeers == null) return 0;
            uint bubble = 0;
            for (int i=0; i<_scopePeers.Count; i++)
            {
                var p=_scopePeers[i]; if(p==null || !p.IsPlaying || p.BubbleId==0) continue;
                double dx=(double)p.RealPos.x-x, dz=(double)p.RealPos.z-z;
                if (dx*dx+dz*dz > BubbleClusterer.MergeBaseMeters*BubbleClusterer.MergeBaseMeters) continue;
                if (bubble != 0 && bubble != p.BubbleId) return 0; // overlapping witness, never guess one
                bubble=p.BubbleId;
            }
            return bubble;
        }

        private int TarpScene(AnchoredTarp tarp) =>
            tarp.Vessel!=Guid.Empty && _db.Vessels.TryGetValue(tarp.Vessel,out var vessel) ? vessel.BoatIndex : -1;
        private uint TarpRoute(AnchoredTarp tarp)
        {
            if (tarp.Vessel == Guid.Empty) return RouteForShore(tarp.Row.X,tarp.Row.Z);
            return _db.Vessels.TryGetValue(tarp.Vessel,out var v) && !v.IsStored && _scopeBoats != null &&
                _scopeBoats.TryGetValue(v.BoatIndex,out uint bubble) ? bubble : 0;
        }

        private bool TryTarpAnchor(TarpSnapshotShape.Row row, uint bubble, out Guid vessel, out string key)
        {
            vessel=Guid.Empty; key=null;
            if (bubble==0) return false;
            if(row.Ship != -1)
            {
                if(!_db.TryGetVesselByBoatIndex((ushort)row.Ship,out var v) || !VesselVisible(v.VesselId,bubble)) return false;
                vessel=v.VesselId;
            }
            else if(RouteForShore(row.X,row.Z)!=bubble) return false;
            key=StableTarpKey(vessel,row);
            return true;
        }

        private static string StableTarpKey(Guid vessel,TarpSnapshotShape.Row row) => vessel.ToString("N")+":"+row.Geometry;

        private bool ResolveStoredAnchor(SortedDictionary<string,AnchoredTarp> store, Guid vessel, TarpSnapshotShape.Row row, string exact, out string found)
        {
            found=null;
            if(store.ContainsKey(exact)) { found=exact; return true; }
            foreach(var kv in store)
            {
                var old=kv.Value;
                if(old.Vessel!=vessel || Math.Abs(old.Row.X-row.X)>0.05f || Math.Abs(old.Row.Z-row.Z)>0.05f ||
                    !old.Row.SameAnchors(row)) continue;
                if(found!=null)
                { ScopeWarning("tarp-near","Two stored tarps match these anchors; neither was overwritten."); return false; }
                found=kv.Key;
            }
            return true;
        }

        private bool ApplyStableTarps(TarpStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> peers)
        {

            if (!TarpSnapshotShape.TryRead(msg.Payload,out var input))
            {
                ScopeWarning("tarp-shape","Unknown Tent and Plank snapshot shape; refusing to replace anchored tarps.");
                return false;
            }
            bool Reject()
            {
                if(transport!=null)
                {
                    ComposeTarps(VisibleTarps(sender.BubbleId),out string previous);
                    string reply=TarpSnapshotShape.Receipt(previous,input.Request,2);
                    if(reply!=null) transport.SendToPeer(sender.SessionId,PeerExt.ChannelFor(msg.Type),DeliveryMethod.ReliableOrdered,new TarpStateMsg{Payload=reply});
                }
                return false;
            }
            if (_tarpStoreBlocked || sender.BubbleId==0) return Reject();

            var puts=new Dictionary<string,AnchoredTarp>(StringComparer.Ordinal);
            var drops=new HashSet<string>(StringComparer.Ordinal);
            var matched=new HashSet<string>(StringComparer.Ordinal);
            var tombstonePuts=new Dictionary<string,AnchoredTarp>(StringComparer.Ordinal);

            bool reconciled=false;

            // Old p149 peers have no local before/after witness. Their current rows
            // may update an existing anchor or introduce an unseen anchor, but must
            // not resurrect one which another player explicitly untied.
            var writes=new List<TarpSnapshotShape.Mutation>();
            if(input.ExplicitMutations) writes.AddRange(input.Mutations);
            else
            {
                foreach(var row in input.Rows) writes.Add(new TarpSnapshotShape.Mutation {After=row});
                foreach(var row in input.Removed) writes.Add(new TarpSnapshotShape.Mutation {Before=row});
            }

            var applied=new List<int>();
            for(int writeIndex=0;writeIndex<writes.Count;writeIndex++)
            {
                var mutation=writes[writeIndex];
                var row=mutation.After ?? mutation.Before;
                if(!TryTarpAnchor(row,sender.BubbleId,out var vessel,out string key))
                { if(!mutation.Seed) reconciled=true; continue; } // out-of-scope vendor scene records aren't ours to change
                if(!ResolveStoredAnchor(_tarpRecords,vessel,row,key,out string oldKey) ||
                    !ResolveStoredAnchor(_tarpTombstones,vessel,row,key,out string tombstoneKey)) return Reject();
                if(oldKey!=null && !matched.Add(oldKey))
                { ScopeWarning("tarp-ambiguous","Overlapping identical tarp anchors cannot be distinguished; original state was retained."); return Reject(); }

                // A legacy full writer cannot distinguish a re-attached identical
                // anchor from the earlier incarnation either. Leave that anchor
                // fenced for old clients until they upgrade; other anchors work.
                if(!input.ExplicitMutations && tombstoneKey!=null)
                { reconciled=true; continue; }

                if(mutation.Seed)
                {
                    // Initial native scene adoption is not a new attach action.
                    // It may introduce only a proven, previously unknown anchor
                    // and can NEVER overwrite a known row or revive a tombstone.
                    if(tombstoneKey!=null || oldKey!=null && !TarpSnapshotShape.SameState(_tarpRecords[oldKey].Row,row))
                    { reconciled=true; continue; }
                    if(oldKey!=null) { applied.Add(writeIndex); continue; }
                }

                bool adoptUnknown=input.ExplicitMutations && mutation.Before!=null && mutation.Revision==null &&
                    oldKey==null && tombstoneKey==null;
                if(mutation.After==null)
                {
                    if(adoptUnknown)
                    {
                        tombstonePuts[key]=new AnchoredTarp{Vessel=vessel,Row=row,
                            Json=TarpSnapshotShape.Compact(SimpleJson.SerializeObject(row.Fields,false))};
                        applied.Add(writeIndex); continue;
                    }
                    if(oldKey==null) { reconciled=true; continue; }
                    var previous=_tarpRecords[oldKey];
                    // An explicit deletion must identify the locally observed row;
                    // a stale re-attachment or update is not a deletion of today's row.
                    if(input.ExplicitMutations && mutation.Revision!=previous.Revision || !TarpSnapshotShape.SameState(previous.Row,mutation.Before))
                    { reconciled=true; continue; }
                    drops.Add(oldKey);
                    if(tombstoneKey==null) tombstonePuts[oldKey]=previous;
                    applied.Add(writeIndex); continue;
                }

                if(input.ExplicitMutations)
                {
                    bool freshAttach=mutation.Before==null;
                    if(freshAttach ? oldKey!=null :
                        !adoptUnknown && (oldKey==null || mutation.Revision!=_tarpRecords[oldKey].Revision || !TarpSnapshotShape.SameState(_tarpRecords[oldKey].Row,mutation.Before)))
                    { reconciled=true; continue; }
                    // A witnessed fresh attach may reuse the physical anchor.
                    // Keep the tombstone even while live to fence old full writers.
                }

                if(puts.ContainsKey(key))
                { ScopeWarning("tarp-ambiguous","Overlapping identical tarp anchors cannot be distinguished; original state was retained."); return Reject(); }
                if(oldKey!=null && oldKey!=key) drops.Add(oldKey);
                string json=TarpSnapshotShape.Compact(SimpleJson.SerializeObject(row.Fields,false));
                // No-op legacy replay preserves the exact revision the clients saw.
                puts[key]=oldKey==key && _tarpRecords.TryGetValue(key,out var existing) &&
                    existing.Json==json && existing.Row.Four==row.Four ? existing :
                    new AnchoredTarp{ Vessel=vessel, Row=row, Json=json };
                applied.Add(writeIndex);
            }
            if(reconciled) ScopeWarning("tarp-stale","A stale or out-of-scope Tent and Plank change was ignored; the publisher receives the current canonical tarps.");
            if(!input.ExplicitRemovals && _tarpRecords.Count!=0)
                ScopeWarning("tarp-legacy-writer","Legacy Tent and Plank sender: additions and updates are supported; unconfirmed removals do not erase stored tarps. Update the co-op client to sync unties and reattachments.");

            bool changed=false; long bytes=0; int total=0;
            void Count(AnchoredTarp v) { bytes+=Encoding.UTF8.GetByteCount(v.Json)+24; total++; }
            foreach(var kv in _tarpRecords)
            {
                if(drops.Contains(kv.Key)) { changed=true; continue; }
                if(!puts.ContainsKey(kv.Key)) Count(kv.Value);
            }
            foreach(var kv in puts)
            {
                Count(kv.Value);
                if(!_tarpRecords.TryGetValue(kv.Key,out var old) || old.Json!=kv.Value.Json || old.Row.Four!=kv.Value.Row.Four) changed=true;
            }
            foreach(var kv in _tarpTombstones)
                if(!tombstonePuts.ContainsKey(kv.Key)) Count(kv.Value);
            foreach(var row in tombstonePuts.Values) Count(row);
            bool tombstonesChanged=tombstonePuts.Count!=0;
            int sidecars=(changed && !_db.Sidecars.ContainsKey(StableTarps)?1:0)+(tombstonesChanged && !_db.Sidecars.ContainsKey(StableTarpTombstones)?1:0);
            if(bytes>MaxStableBytes || total>MaxEntriesPerMap || !CheckpointWriter.HasSidecarRoom(_db,sidecars))
            {
                ScopeWarning("tarp-full","Scoped tarp storage is full; previous snapshots and untie fences were preserved.");
                return Reject();
            }
            var rows=new List<AnchoredTarp>();
            foreach(var kv in _tarpRecords)
                if(!drops.Contains(kv.Key) && !puts.ContainsKey(kv.Key) && TarpRoute(kv.Value)==sender.BubbleId)
                    rows.Add(kv.Value);
            foreach(var kv in puts) rows.Add(kv.Value);
            // Validate the entire prospective projection BEFORE changing any durable state.
            if(!ComposeTarps(rows,out string current)) return Reject();
            if (changed)
            {
                foreach(string k in drops) _tarpRecords.Remove(k);
                foreach(var kv in puts)
                    if(!_tarpRecords.TryGetValue(kv.Key,out var old) || old.Json!=kv.Value.Json || old.Row.Four!=kv.Value.Row.Four)
                        _tarpRecords[kv.Key]=kv.Value;
                SaveStableTarps();
            }
            if(tombstonesChanged)
            {
                foreach(var kv in tombstonePuts) _tarpTombstones[kv.Key]=kv.Value;
                SaveTarpStore(StableTarpTombstones,_tarpTombstones);
            }
            // Recompose one canonical full set. Replaying several per-ship packets would make
            // the vendor's replace-all receiver erase the preceding ship on a merge.
            rows=VisibleTarps(sender.BubbleId);
            if(peers!=null) foreach(var p in peers)
                if(p!=null && p.IsPlaying && p.BubbleId==sender.BubbleId && (p.ModFeatures & ModFeatures.TentandPlank)!=0)
                {
                    var view=ScopeViewFor(p); view.Tarps=rows; view.Addresses=rows.ConvertAll(TarpScene);
                }
            var canonical = new TarpStateMsg {Payload=current};
            BroadcastInBubble(transport,peers,sender,ModFeatures.TentandPlank,canonical);
                        if(transport!=null && (input.Request!=null || reconciled || input.ExplicitMutations || !input.ExplicitRemovals || input.Rows.Count!=puts.Count || puts.Count!=rows.Count))
                transport.SendToPeer(sender.SessionId,PeerExt.ChannelFor(canonical.Type),DeliveryMethod.ReliableOrdered,
                    new TarpStateMsg{Payload=TarpSnapshotShape.Receipt(current,input.Request,reconciled?1:0,input.ExplicitMutations?applied:null)});
            return true;
        }

        private ScopeView ScopeViewFor(ModCompatSenderContext p)
        {
            if (!_views.TryGetValue(p.SessionId,out var v))
                _views[p.SessionId]=v=new ScopeView();
            v.Bubble=p.BubbleId;
            return v;
        }
        private void MarkLivePetView(uint bubble,byte[] delivered,IReadOnlyList<ModCompatSenderContext> peers)
        {
            if(peers==null || bubble==0) return;
            if(!TryStablePetBaseline(bubble,out var frame) || !SamePetContents(frame,delivered)) frame=null;
            // Do not echo a simulator's own full world at the next cluster tick. Applying its
            // own vendor singleton can destroy and recreate an animal it is already simulating.
            bool mayShow=!ReadPetAnchor(delivered,out int index) || index>=0;
            foreach(var p in peers)
                if(p!=null && p.IsPlaying && p.BubbleId==bubble && (p.ModFeatures & ModFeatures.FurstMate)!=0)
                {
                    var view=ScopeViewFor(p); view.Pet=frame; view.MayShowPet=mayShow;
                }
        }

        private List<AnchoredTarp> VisibleTarps(uint bubble)
        {
            var list=new List<AnchoredTarp>();
            if(bubble!=0) foreach(var v in _tarpRecords.Values) if(TarpRoute(v)==bubble) list.Add(v);
            return list;
        }
        private bool ComposeTarps(List<AnchoredTarp> source, out string result)
        {
            var rows=new List<TarpSnapshotShape.Row>(source.Count);
            foreach(var v in source)
            {
                var row=v.Row;
                if(v.Vessel!=Guid.Empty && _db.Vessels.TryGetValue(v.Vessel,out var ship) && row.Ship!=ship.BoatIndex)
                {
                    var fields=new Dictionary<string,object>(row.Fields,StringComparer.Ordinal) {["ship"]=(long)ship.BoatIndex};
                    row=new TarpSnapshotShape.Row{Fields=fields, Four=row.Four};
                }
                rows.Add(row);
            }
            // Write splits four-corner rows before other shapes; revisions follow
            // exactly that projected ordering. Rebinding only a scene index does
            // not change the durable incarnation. Reload generates fresh tokens,
            // invalidating every pre-restart writer witness.
            var revisions=new List<string>(source.Count);
            foreach(var v in source) if(v.Row.Four) revisions.Add(v.Revision);
            foreach(var v in source) if(!v.Row.Four) revisions.Add(v.Revision);
            result=TarpSnapshotShape.Write(rows,revisions:revisions);
            if(TarpStateMsg.Fits(result)) return true;
            ScopeWarning("tarp-wire-cap","The combined visible tarp set exceeds one vendor packet; no partial replacing baseline was sent.");
            result=null; return false;
        }
        private bool TryStableTarpBaseline(uint bubble,out string result)
        {
            result=null;
            if(_tarpRecords.Count==0 || bubble==0) return false;
            var rows=VisibleTarps(bubble);
            return rows.Count!=0 && ComposeTarps(rows,out result);
        }

        private void RefreshStableViews(IWorldServerTransport transport)
        {
            if (_scopePeers==null || _scopePeers.Count==0) { _views.Clear(); return; }
            if (_vesselPets.Count==0 && _livePets.Count==0 && _tarpRecords.Count==0 && _views.Count==0) return;
            // A stable bubble can sail past a shore anchor or exchange vessels without changing
            // BubbleId. Watch its actual visible resources, not just join/leave notifications.
            var byBubble=new Dictionary<uint,ScopeView>(); var sessions=new HashSet<uint>();
            foreach(var p in _scopePeers)
                if(p!=null && p.IsPlaying && p.BubbleId!=0 && (p.ModFeatures & (ModFeatures.FurstMate|ModFeatures.TentandPlank))!=0)
                {
                    sessions.Add(p.SessionId);
                    if(!byBubble.ContainsKey(p.BubbleId)) byBubble[p.BubbleId]=new ScopeView { Bubble=p.BubbleId };
                }
            foreach(var t in _tarpRecords.Values)
                if(byBubble.TryGetValue(TarpRoute(t),out var view)) { view.Tarps.Add(t); view.Addresses.Add(TarpScene(t)); }
            foreach(var v in byBubble.Values)
                if(TryStablePetBaseline(v.Bubble,out var pet)) v.Pet=pet;
            foreach(var p in _scopePeers)
            {
                if(p==null || !sessions.Contains(p.SessionId)) continue;
                var next=byBubble[p.BubbleId];
                var prev=ScopeViewFor(p);
                if (transport==null) continue;
                if ((p.ModFeatures & ModFeatures.FurstMate)!=0)
                {
                    if (next.Pet!=null && !ReferenceEquals(next.Pet,prev.Pet))
                    {
                        transport.SendToPeer(p.SessionId,PeerExt.ChannelFor(MsgType.PetState),DeliveryMethod.ReliableOrdered,
                            new PetStateMsg {Data=(byte[])next.Pet.Clone()});
                        prev.Pet=next.Pet; prev.MayShowPet=!ReadPetAnchor(next.Pet,out int index) || index>=0;
                    }
                    else if (next.Pet==null && !HasUnprojectablePets(next.Bubble))
                    {
                        if(prev.MayShowPet) transport.SendToPeer(p.SessionId,PeerExt.ChannelFor(MsgType.PetState),DeliveryMethod.ReliableOrdered,
                            new PetStateMsg {Data=(byte[])EmptyPetView.Clone()});
                        prev.Pet=null; prev.MayShowPet=false;
                    }
                    // Ambiguous merge / opaque live state: the presentation has not changed.
                }
                if ((p.ModFeatures & ModFeatures.TentandPlank)!=0 && !next.SameTarps(prev) &&
                    (next.Tarps.Count!=0 || prev.Tarps.Count!=0) && ComposeTarps(next.Tarps,out var payload))
                {
                    transport.SendToPeer(p.SessionId,PeerExt.ChannelFor(MsgType.TarpState),DeliveryMethod.ReliableOrdered,new TarpStateMsg {Payload=payload});
                    prev.Tarps=next.Tarps; prev.Addresses=next.Addresses;
                }
            }
            if (_views.Count!=sessions.Count)
                foreach(uint id in new List<uint>(_views.Keys)) if(!sessions.Contains(id)) _views.Remove(id);
        }

        private void SaveStableTarps()=>SaveTarpStore(StableTarps,_tarpRecords);

        private void SaveTarpStore(string key,SortedDictionary<string,AnchoredTarp> store)=>WriteSidecar(key,w=>
        {
            w.Write(store.Count);
            foreach(var row in store.Values)
            { w.Write(row.Vessel.ToByteArray()); w.Write(row.Row.Four); w.Write(row.Json); }
        });
        private bool LoadTarpStore(string key,SortedDictionary<string,AnchoredTarp> target)
        {
            if(!_db.Sidecars.ContainsKey(key)) return true;
            bool readable=false;
            ReadSidecar(key,r=>
            {
                if(r.BaseStream.Length>MaxStableBytes+16) return;
                int count=ReadBoundedCount(r,MaxEntriesPerMap); var rows=new Dictionary<string,AnchoredTarp>(StringComparer.Ordinal);
                for(int i=0;i<count;i++)
                {
                    var id=new Guid(ExactBytes(r,16)); bool four=r.ReadBoolean(); string json=r.ReadString();
                    if(!TarpSnapshotShape.SafeJson(json) || !TarpSnapshotShape.TryRecord(SimpleJson.ParseObject(json),four,out var row) ||
                        (id==Guid.Empty)!=(row.Ship<0)) return;
                    rows.Add(StableTarpKey(id,row),new AnchoredTarp{Vessel=id,Row=row,Json=json});
                }
                if(r.BaseStream.Position!=r.BaseStream.Length) return;
                foreach(var kv in rows) target.Add(kv.Key,kv.Value);
                readable=true;
            });
            return readable;
        }
        private void LoadTarps()
        {
            bool liveReadable=LoadTarpStore(StableTarps,_tarpRecords);
            bool untiedReadable=LoadTarpStore(StableTarpTombstones,_tarpTombstones);
            _tarpStoreBlocked=!liveReadable || !untiedReadable;
            ReportStableScopeWarnings();
        }
    }
}
