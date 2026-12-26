using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;
using static SailwindCoop.Net.ScopedPageMirrorWire;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // Everything here is ephemeral. In particular no body enters a Sidecar,
        // ItemRecord, mod state store, checkpoint, log, or plugin.
        private const long MirrorLeaseMs = 2500, MirrorPoseMs = 1000, MirrorSendIntervalMs = 200;
        private const int MirrorReaders = 256, MirrorWatchers = 512, MirrorWatchPerPeer = 8, MirrorWatchPerReader = 16;
        private const float MirrorDistanceSq = 12f * 12f;
        private const int MirrorGlobalBytesPerSecond=2*1024*1024, MirrorWriterBytesPerSecond=256*1024;
        private sealed class MirrorSession
        {
            internal WorldClientSession Peer;
            internal ulong Challenge, ProbeNonce;
            internal uint Bubble, Epoch;
        }
        private sealed class MirrorWriter
        {
            internal MirrorSession Source;
            internal ItemRecord Row;
            internal uint Life;
            internal ItemPlacementKind Kind;
            internal Guid Holder, Vessel;
            internal OpenGroundScroll Ground;
            internal ulong Token;
            internal long Until, OutputWindow;
            internal int OutputBytes;
            internal uint Seq;
            internal byte[] Body;
            internal readonly Dictionary<uint, MirrorWatch> Watches = new Dictionary<uint, MirrorWatch>();
        }
        private sealed class MirrorWatch
        {
            internal MirrorSession Receiver;
            internal MirrorWriter Writer;
            internal ulong Token;
            internal long Until, NextSend, AckUntil;
            internal uint InFlight, Received;
        }
        private readonly Dictionary<uint, MirrorSession> _mirrorSessions = new Dictionary<uint, MirrorSession>();
        private readonly Dictionary<uint, MirrorWriter> _mirrorWriters = new Dictionary<uint, MirrorWriter>(); // item id
        private ulong _mirrorToken;
        private int _mirrorWatchCount;
        private long _nextMirrorSweep, _mirrorOutputWindow;
        private int _mirrorOutputBytes;

        private bool MirrorPeer(WorldClientSession s) =>
            !IsDraining && s != null && s.Stage == PeerJoinStage.Playing &&
            s.PendingTeleportVesselId == Guid.Empty && s.PendingTeleportGuardUntilMs == 0 &&
            _sessionsByNetId.TryGetValue(s.NetId, out var actual) && ReferenceEquals(actual,s) &&
            _onlineSessionByPlayerId.TryGetValue(s.PlayerId,out uint sid) && sid==s.SessionId &&
            (!RequiresScopedAuthorityV1 || s.ScopedGrantSent && !s.ScopedResnapshotSent) &&
            s.ModApis != null && Array.Exists(s.ModApis, IsRegistration);

        private bool MirrorRoute(MirrorSession m) =>
            m != null && MirrorPeer(m.Peer) && m.Peer.Routing.BubbleId==m.Bubble && m.Peer.Routing.BubbleEpoch==m.Epoch &&
            Clusterer.CurrentBubbles.TryGetValue(m.Bubble, out var b) && b.BubbleEpoch==m.Epoch &&
            b.MemberNetIds.Contains(m.Peer.NetId);

        private bool MirrorFreshPose(WorldClientSession s,long now,out Vector3 pos)
        {
            pos=Vector3.zero;
            if(!s.HasMirrorPose || now<s.MirrorPoseAt || now-s.MirrorPoseAt>MirrorPoseMs ||
                s.MirrorPoseBubble!=s.Routing.BubbleId || s.MirrorPoseEpoch!=s.Routing.BubbleEpoch) return false;
            if(s.MirrorPoseVessel==Guid.Empty) pos=s.MirrorPose;
            else
            {
                if(!Database.Vessels.TryGetValue(s.MirrorPoseVessel,out var vessel) || vessel.IsStored ||
                    vessel.Generation!=s.MirrorPoseGeneration || vessel.AssignedBubbleId!=s.Routing.BubbleId ||
                    !Clusterer.CurrentBubbles.TryGetValue(s.Routing.BubbleId,out var b) || !b.SimulatedBoatIndices.Contains(vessel.BoatIndex) ||
                    Handovers.HasActiveHandover(vessel.BoatIndex)) return false;
                // The observer can stand still on a sailing boat. Always compute the
                // latest real position from its accepted hull-local pose and current vessel.
                if(!TryResolveVesselHullLocalToWorldPos(vessel,s.MirrorPose,out pos)) return false;
            }
            return IsReasonablePos(pos);
        }
        private bool MirrorNear(WorldClientSession s,Vector3 pos,long now) =>
            MirrorFreshPose(s,now,out var p) && (p-pos).sqrMagnitude <= MirrorDistanceSq;

        private bool MirrorItem(MirrorSession source, ItemRecord row, long now, out Vector3 pos, out OpenGroundScroll ground)
        {
            pos=Vector3.zero; ground=null;
            if (!MirrorRoute(source) || row==null || row.LifecycleRevision==0 || row.ItemRevision==0 || !row.IsSold ||
                !TryGroundScrollProduct(row.PrefabIndex,out var product) ||
                !Clusterer.CurrentBubbles.TryGetValue(source.Bubble,out var b) ||
                !IsScrollPeer(source.Peer,b,product.Mod.Registration.ModId) ||
                !IsItemInBubbleScope(row,b) || IsDeckAuthorityPending(itemId:row.ItemId)) return false;
            if (row.Placement == ItemPlacementKind.PlayerHand)
            {
                if (row.HolderPlayerId!=source.Peer.PlayerId || row.ParentItemId!=0 || row.Nailed ||
                    !TryMirrorOpenHand(source.Peer,row,b,now,out pos)) return false;
            }
            else
            {
                if (!IsFreeGroundScroll(row) || !_openGroundScrolls.TryGetValue(row.ItemId,out ground) ||
                    !ground.Matches(row) || ground.OpenerStamp!=source.Peer.MirrorSessionStamp) return false;
                if (row.Placement==ItemPlacementKind.WorldShore) pos=row.LocalPos;
                else if (row.Placement==ItemPlacementKind.VesselDeck &&
                    Database.Vessels.TryGetValue(row.VesselId,out var v) && !v.IsStored && !Handovers.HasActiveHandover(v.BoatIndex))
                {
                    // Free VesselDeck items already store body-local coordinates; do not apply a hull shift.
                    if (!TryResolveVesselBodyLocalToWorldPos(v,row.LocalPos,out pos)) return false;
                }
                else return false;
                if (!IsReasonablePos(pos) || !MirrorNear(source.Peer,pos,now)) return false;
            }
            return true;
        }

        // The accepted public hand sample proves the native page is actually open.
        // ItemRecord itself intentionally does not store a live hand/scroll visual.
        private bool TryMirrorOpenHand(WorldClientSession holder,ItemRecord row,ActiveBubble bubble,long now,out Vector3 pos)
        {
            pos=Vector3.zero;
            if (holder.PublicHands==null || !MirrorFreshPose(holder,now,out var holderPos)) return false;
            foreach(var sample in holder.PublicHands)
            {
                var st=sample.State;
                if(st==null || st.InstanceId!=(int)row.ItemId || sample.Producer!=bubble.LeaderNetId ||
                    !ReferenceEquals(sample.MirrorRow,row) || sample.MirrorLife!=row.LifecycleRevision ||
                    st.Details==null || !st.Details.HasScroll || !st.Details.ScrollOpen ||
                    !TryResolvePublicHandCustody(holder,sample,out var current) || !ReferenceEquals(current,row)) continue;
                if (sample.VesselId==Guid.Empty && st.Frame==CoordFrame.World) pos=st.Pos;
                else if (sample.VesselId!=Guid.Empty && st.Frame==CoordFrame.Boat &&
                    Database.Vessels.TryGetValue(sample.VesselId,out var v) && v.Generation==sample.VesselGeneration && !v.IsStored &&
                    bubble.SimulatedBoatIndices.Contains(v.BoatIndex) && !Handovers.HasActiveHandover(v.BoatIndex) &&
                    TryResolveVesselHullLocalToWorldPos(v,st.Pos,out pos)) // accepted hand packet is hull-local
                { }
                else return false;
                // Client hand motion is trusted; a stale position on the far side of the map is not a visible page.
                return IsReasonablePos(pos) && (pos-holderPos).sqrMagnitude <= 4f*4f;
            }
            return false;
        }

        private bool MirrorWriterCurrent(MirrorWriter w,long now,out Vector3 pos)
        {
            pos=Vector3.zero;
            return w!=null && now<w.Until && Database.Items.TryGetValue(w.Row.ItemId,out var row) &&
                ReferenceEquals(w.Row,row) && row.LifecycleRevision==w.Life && row.Placement==w.Kind &&
                row.HolderPlayerId==w.Holder && row.VesselId==w.Vessel &&
                MirrorItem(w.Source,row,now,out pos,out var g) && ReferenceEquals(g,w.Ground);
        }

        private bool MirrorWatchCurrent(MirrorWatch watch,long now,Vector3 pos)
        {
            var w=watch.Writer; var s=watch.Receiver;
            return now<watch.Until && (watch.InFlight==0 || now<watch.AckUntil) && MirrorRoute(s) &&
                s.Bubble==w.Source.Bubble && s.Epoch==w.Source.Epoch &&
                MirrorNear(s.Peer,pos,now) && TryGroundScrollProduct(w.Row.PrefabIndex,out var product) &&
                Clusterer.CurrentBubbles.TryGetValue(s.Bubble,out var b) && IsScrollPeer(s.Peer,b,product.Mod.Registration.ModId);
        }

        private Frame MirrorFrame(MirrorSession m, Kind op, MirrorWriter w=null, ulong token=0, uint seq=0, byte[] body=null)
            => new Frame { Op=op,World=Database.WorldEpoch,Challenge=m.Challenge,Bubble=m.Bubble,Epoch=m.Epoch,
                Item=w?.Row.ItemId??0,Prefab=w?.Row.PrefabIndex??0,Revision=w?.Row.ItemRevision??0,Life=w?.Life??0,
                Token=token,Seq=seq,Actor=w?.Source.Peer.NetId??0,Body=body??Array.Empty<byte>() };

        private void MirrorSend(MirrorSession m, Frame f)
        {
            if (m==null || !MirrorPeer(m.Peer)) return;
            _transport.SendToPeer(m.Peer.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                new ModPacketReliableMsg { ModId=ModId,MessageId=ResponseId,RoutingTarget=ModRoutingTarget.ToSpecificPlayer,
                    PeerNetId=1u,Flags=0,BubbleEpoch=m.Epoch,Payload=f.Pack() });
        }

        private void MirrorDemand(MirrorWriter w,bool demand) =>
            MirrorSend(w.Source,MirrorFrame(w.Source,Kind.Demand,w,w.Token,demand?1u:0u));

        private void MirrorRemoveWatch(MirrorWatch watch, bool writerRetiring=false)
        {
            MirrorWriter w=watch.Writer;
            if (!w.Watches.Remove(watch.Receiver.Peer.NetId)) return;
            _mirrorWatchCount--;
            MirrorSend(watch.Receiver,MirrorFrame(watch.Receiver,Kind.Revoke,w,watch.Token));
            if (w.Watches.Count==0)
            {
                w.Body=null;
                if (!writerRetiring) MirrorDemand(w,false);
            }
        }

        private void MirrorRemoveWriter(MirrorWriter w)
        {
            if (!_mirrorWriters.Remove(w.Row.ItemId)) return;
            foreach (var watch in w.Watches.Values.ToArray()) MirrorRemoveWatch(watch,true);
            w.Body=null;
            MirrorSend(w.Source,MirrorFrame(w.Source,Kind.Revoke,w,w.Token));
        }

        private void MirrorFlush(MirrorWatch v,long now)
        {
            var w=v.Writer;
            if (w.Body==null || v.InFlight!=0 || v.Received==w.Seq || now<v.NextSend ||
                !MirrorWriterCurrent(w,now,out var pos) || !MirrorWatchCurrent(v,now,pos)) return;
            if (now-_mirrorOutputWindow>=1000) { _mirrorOutputWindow=now; _mirrorOutputBytes=0; }
            if (now-w.OutputWindow>=1000) { w.OutputWindow=now; w.OutputBytes=0; }
            int cost=ScopedPageMirrorWire.Header+w.Body.Length;
            if (cost>MirrorGlobalBytesPerSecond-_mirrorOutputBytes || cost>MirrorWriterBytesPerSecond-w.OutputBytes) return;
            _mirrorOutputBytes+=cost; w.OutputBytes+=cost;
            v.InFlight=w.Seq; v.AckUntil=now+MirrorLeaseMs; v.NextSend=now+MirrorSendIntervalMs;
            MirrorSend(v.Receiver,MirrorFrame(v.Receiver,Kind.Snapshot,w,v.Token,w.Seq,w.Body));
        }

        private void PumpMirror(long now,bool force=false,bool deliver=true)
        {
            if (!force && now<_nextMirrorSweep) return;
            // A stream of request-side prunes must not postpone the periodic
            // sender indefinitely under concurrent readers.
            if(deliver) _nextMirrorSweep=now+100;
            foreach (var w in _mirrorWriters.Values.ToArray())
            {
                if (!MirrorWriterCurrent(w,now,out var pos)) { MirrorRemoveWriter(w); continue; }
                foreach (var v in w.Watches.Values.ToArray())
                    if (!MirrorWatchCurrent(v,now,pos)) MirrorRemoveWatch(v);
                    else if(deliver) MirrorFlush(v,now);
            }
            foreach (var m in _mirrorSessions.Values.ToArray())
                if (!MirrorRoute(m)) _mirrorSessions.Remove(m.Peer.NetId);
        }

        private void MirrorRetirePhysical(uint item) { if (_mirrorWriters.TryGetValue(item,out var w)) MirrorRemoveWriter(w); }

        private void RetireMirrorEndpoint(WorldClientSession peer)
        {
            if(peer==null) return;
            foreach(var w in _mirrorWriters.Values.ToArray())
                if(ReferenceEquals(w.Source.Peer,peer)) MirrorRemoveWriter(w);
                else if(w.Watches.TryGetValue(peer.NetId,out var watch) && ReferenceEquals(watch.Receiver.Peer,peer)) MirrorRemoveWatch(watch);
            if(_mirrorSessions.TryGetValue(peer.NetId,out var m) && ReferenceEquals(m.Peer,peer)) _mirrorSessions.Remove(peer.NetId);
        }

        private void RetireMirrorPeer(WorldClientSession peer)
        {
            if(peer==null) return;
            RetireMirrorEndpoint(peer);
            foreach(var ground in _openGroundScrolls.Values)
                if(ground.OpenerStamp==peer.MirrorSessionStamp) ground.OpenerStamp=Guid.Empty;
        }

        private void ClearMirrorMemory()
        {
            foreach(var w in _mirrorWriters.Values) { w.Body=null; w.Watches.Clear(); }
            _mirrorWriters.Clear(); _mirrorSessions.Clear(); _mirrorWatchCount=0;
        }

        private void MirrorObservePlacement(ItemRecord row)
        {
            if (row!=null && _mirrorWriters.TryGetValue(row.ItemId,out var w) &&
                (!ReferenceEquals(w.Row,row) || row.LifecycleRevision!=w.Life || row.Placement!=w.Kind || row.HolderPlayerId!=w.Holder || row.VesselId!=w.Vessel))
                MirrorRemoveWriter(w);
        }

        private void MirrorObserveHeld(ItemRecord row,ItemDetails details)
        {
            if (row!=null && details!=null && details.HasScroll && !details.ScrollOpen && row.Placement==ItemPlacementKind.PlayerHand)
                MirrorRetirePhysical(row.ItemId);
        }

        private void HandleMirrorPacket(WorldClientSession s,Frame f,long now)
        {
            if (!MirrorPeer(s)) return;
            if (f.Op==Kind.Probe)
            {
                if (s.Routing.BubbleId==0 || s.Routing.BubbleEpoch==0 ||
                    !Clusterer.CurrentBubbles.TryGetValue(s.Routing.BubbleId,out var b) || !b.MemberNetIds.Contains(s.NetId) ||
                    !TryGroundScrollProduct(0,out var product) || !IsScrollPeer(s,b,product.Mod.Registration.ModId)) return;
                // Retire/cut old endpoint state before any pending private page
                // can be delivered. Periodic sweeps may send; intent pruning cannot.
                PumpMirror(now,true,deliver:false);
                if (!_mirrorSessions.TryGetValue(s.NetId,out var probe) || !MirrorRoute(probe) || probe.ProbeNonce!=f.Challenge)
                {
                    // Same nonce is a reliable retry; a new nonce is a new
                    // client session even if world/bubble did not change.
                    // Keep the accepted native ground opener, not private view state.
                    RetireMirrorEndpoint(s);
                    if (_mirrorSessions.Count>=MirrorReaders || _mirrorToken==ulong.MaxValue) return;
                    probe=new MirrorSession { Peer=s,Bubble=s.Routing.BubbleId,Epoch=s.Routing.BubbleEpoch,Challenge=++_mirrorToken,ProbeNonce=f.Challenge };
                    _mirrorSessions[s.NetId]=probe;
                }
                var answer=MirrorFrame(probe,Kind.Ready,token:probe.Challenge);
                answer.Challenge=f.Challenge; MirrorSend(probe,answer); return;
            }
            if (!_mirrorSessions.TryGetValue(s.NetId,out var m) || !ReferenceEquals(m.Peer,s) || !MirrorRoute(m) ||
                f.World!=Database.WorldEpoch || f.Challenge!=m.Challenge || f.Bubble!=m.Bubble || f.Epoch!=m.Epoch) return;
            PumpMirror(now,true,deliver:false);
            if (!Database.Items.TryGetValue(f.Item,out var row) || row.PrefabIndex!=f.Prefab) return;
            _mirrorWriters.TryGetValue(f.Item,out var w);
            if (f.Op==Kind.Begin)
            {
                if (f.Revision!=row.ItemRevision || !MirrorItem(m,row,now,out _,out var ground)) return;
                if (w!=null)
                {
                    if (!ReferenceEquals(w.Source,m)) return;
                    w.Until=now+MirrorLeaseMs;
                    MirrorSend(m,MirrorFrame(m,Kind.ReaderGrant,w,w.Token,f.Seq));
                    MirrorDemand(w,w.Watches.Count!=0); return;
                }
                if (_mirrorWriters.Count>=MirrorReaders || _mirrorWriters.Values.Any(x=>ReferenceEquals(x.Source,m)) || _mirrorToken==ulong.MaxValue) return;
                w=new MirrorWriter { Source=m,Row=row,Life=row.LifecycleRevision,
                    Holder=row.HolderPlayerId,Vessel=row.VesselId,Kind=row.Placement,Ground=ground,Token=++_mirrorToken,Until=now+MirrorLeaseMs };
                _mirrorWriters.Add(row.ItemId,w);
                MirrorSend(m,MirrorFrame(m,Kind.ReaderGrant,w,w.Token,f.Seq)); return;
            }
            if (w==null || !MirrorWriterCurrent(w,now,out var pos)) return;
            if (f.Op==Kind.Watch)
            {
                if (f.Revision!=row.ItemRevision || ReferenceEquals(w.Source,m) || m.Bubble!=w.Source.Bubble || m.Epoch!=w.Source.Epoch ||
                    !MirrorNear(s,pos,now) || !TryGroundScrollProduct(row.PrefabIndex,out var product) ||
                    !Clusterer.CurrentBubbles.TryGetValue(m.Bubble,out var b) || !IsScrollPeer(s,b,product.Mod.Registration.ModId)) return;
                if (!w.Watches.TryGetValue(s.NetId,out var watch))
                {
                    if (_mirrorWatchCount>=MirrorWatchers || w.Watches.Count>=MirrorWatchPerReader ||
                        _mirrorWriters.Values.Count(x=>x.Watches.ContainsKey(s.NetId))>=MirrorWatchPerPeer || _mirrorToken==ulong.MaxValue) return;
                    watch=new MirrorWatch { Receiver=m,Writer=w,Token=++_mirrorToken,Until=now+MirrorLeaseMs };
                    w.Watches.Add(s.NetId,watch); _mirrorWatchCount++;
                    if (w.Watches.Count==1) MirrorDemand(w,true);
                }
                watch.Until=now+MirrorLeaseMs;
                MirrorSend(m,MirrorFrame(m,Kind.WatchGrant,w,watch.Token,f.Seq)); MirrorFlush(watch,now); return;
            }
            if (f.Life!=w.Life) return;
            if (ReferenceEquals(w.Source,m) && f.Token==w.Token)
            {
                if (f.Op==Kind.End) { MirrorRemoveWriter(w); return; }
                if (f.Op==Kind.Touch) { w.Until=now+MirrorLeaseMs; return; }
                if (f.Op==Kind.Snapshot && f.Seq>w.Seq)
                {
                    w.Seq=f.Seq; w.Until=now+MirrorLeaseMs;
                    if (w.Watches.Count==0) { w.Body=null; return; }
                    w.Body=f.Body; // newest only; no queued history
                    foreach (var v in w.Watches.Values) MirrorFlush(v,now);
                }
                return;
            }
            if (!w.Watches.TryGetValue(s.NetId,out var v2) || !ReferenceEquals(v2.Receiver,m) || f.Token!=v2.Token ||
                !MirrorWatchCurrent(v2,now,pos)) return;
            if (f.Op==Kind.Unwatch) { MirrorRemoveWatch(v2); return; }
            if (f.Op==Kind.Touch) { v2.Until=now+MirrorLeaseMs; return; }
            if (f.Op==Kind.Ack && v2.InFlight==f.Seq)
            {
                v2.Received=f.Seq; v2.InFlight=0; v2.Until=now+MirrorLeaseMs; MirrorFlush(v2,now);
            }
        }
    }
}