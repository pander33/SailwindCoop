using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        partial void RegisterAdminObserve(AdminWorkbenchRegistry registry)
        {
            registry.AddRead("observe.camera", (_, request) => request.Payload != null && request.Payload.Length == 0
                ? new AdminWorkbenchReply(AdminWorkbenchCode.Ok) : new AdminWorkbenchReply(AdminWorkbenchCode.Invalid, "Camera capability has no payload."));
            registry.AddRead("observe.map", QueryObservationMap);
            registry.AddRead("observe.inspect", InspectObservationTarget);
        }

        private AdminWorkbenchReply QueryObservationMap(WorldClientSession viewer, AdminWorkbenchRequest request)
        {
            if (!AdminObservationWire.TryReadQuery(request.Payload, out var query))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid, "Invalid observation page.");
            long stamp = Math.Max(0, CurrentLogicMs());
            var rows = new List<AdminObservationEntry>();
            // Admin request only. No subscription, simulation wake-up, modified state, or world/player file reads.
            switch (query.Kind)
            {
                case AdminObservationKind.Player:
                    foreach (var active in _sessionsByNetId.Values)
                    {
                        var row = MakeObservationPlayer(viewer, active, stamp);
                        if (row != null) rows.Add(row);
                    }
                    rows.Sort((x,y) => x.NetId.CompareTo(y.NetId)); break;
                case AdminObservationKind.Vessel: return QueryObservationVessels(viewer, query.Page, stamp);
                case AdminObservationKind.Bubble:
                    foreach (var bubble in Clusterer.CurrentBubbles.Values)
                    {
                        var row = MakeObservationBubble(viewer, bubble);
                        if (row != null) rows.Add(row);
                    }
                    rows.Sort((x,y) => x.BubbleId.CompareTo(y.BubbleId)); break;
            }
            int start = Math.Min(rows.Count, query.Page * AdminObservationWire.MaxEntries);
            int count = Math.Min(AdminObservationWire.MaxEntries, rows.Count-start);
            var page = new AdminObservationEntry[count];
            rows.CopyTo(start,page,0,count);
            return ObservationReply(stamp, page, start+count<rows.Count && query.Page<AdminObservationWire.MaxPage);
        }

        private AdminWorkbenchReply QueryObservationVessels(WorldClientSession viewer, ushort page, long stamp)
        {
            // Collect record references only, not a row/name/encoding allocation for every vessel.
            // Requests are explicit and globally rate limited by AWB; only the selected 24 rows are projected.
            var eligible = new List<VesselRecord>();
            foreach (var vessel in Database.Vessels.Values)
                if (ValidObservationVessel(vessel)) eligible.Add(vessel);
            eligible.Sort((left,right) => left.BoatIndex.CompareTo(right.BoatIndex));
            int start = Math.Min(eligible.Count, page * AdminObservationWire.MaxEntries);
            int count = Math.Min(AdminObservationWire.MaxEntries, eligible.Count-start);
            var rows = new AdminObservationEntry[count];
            for (int i=0;i<count;i++) rows[i] = MakeObservationVessel(viewer,eligible[start+i]);
            return ObservationReply(stamp,rows,start+count<eligible.Count && page<AdminObservationWire.MaxPage);
        }
        private AdminWorkbenchReply InspectObservationTarget(WorldClientSession viewer, AdminWorkbenchRequest request)
        {
            if (!AdminObservationWire.TryReadTarget(request.Payload, out var target))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid, "Invalid observation target.");
            long stamp = Math.Max(0, CurrentLogicMs());
            AdminObservationEntry row = null;
            switch (target.Kind)
            {
                case AdminObservationKind.Player:
                    if (_sessionsByNetId.TryGetValue(target.NetId, out var active) && active.PlayerId == target.Id)
                        row = MakeObservationPlayer(viewer, active, stamp);
                    break;
                case AdminObservationKind.Vessel:
                    if (Database.Vessels.TryGetValue(target.Id, out var vessel) && vessel.BoatIndex==target.BoatIndex && vessel.Generation==target.Generation)
                        row = MakeObservationVessel(viewer, vessel);
                    break;
                case AdminObservationKind.Bubble:
                    if (Clusterer.CurrentBubbles.TryGetValue(target.BubbleId, out var bubble) && bubble.BubbleEpoch==target.Epoch)
                        row = MakeObservationBubble(viewer, bubble);
                    break;
            }
            return row != null ? ObservationReply(stamp,new[]{row},false) : new AdminWorkbenchReply(AdminWorkbenchCode.Conflict, "Target left or changed. Refresh the map.");
        }

        private static AdminWorkbenchReply ObservationReply(long stamp, AdminObservationEntry[] entries, bool more)
            => new AdminWorkbenchReply(AdminWorkbenchCode.Ok, "Observation snapshot", AdminObservationWire.EncodeMap(new AdminObservationMap { StampMs=stamp, Entries=entries, More=more }));

        private static AdminObservationEntry MakeObservationPlayer(WorldClientSession viewer, WorldClientSession subject, long stamp)
        {
            if (subject == null || subject.Stage!=PeerJoinStage.Playing || subject.NetId<=1 || subject.PlayerId==Guid.Empty || !IsReasonablePos(subject.Routing.RealPos)) return null;
            // Cached pose is not a promise of availability on the observer's Unity scene.
            bool live = subject.HasMirrorPose && subject.MirrorPoseAt <= stamp && stamp-subject.MirrorPoseAt<=5000 &&
                subject.MirrorPoseBubble==subject.Routing.BubbleId && subject.MirrorPoseEpoch==subject.Routing.BubbleEpoch && subject.Routing.BubbleId!=0;
            bool same = subject.Routing.BubbleId==viewer.Routing.BubbleId && subject.Routing.BubbleEpoch==viewer.Routing.BubbleEpoch;
            Vector3 p=subject.Routing.RealPos;
            return new AdminObservationEntry { Kind=AdminObservationKind.Player, Source=live?(same?AdminObservationSource.LocalLive:AdminObservationSource.RemoteLive):AdminObservationSource.LastKnown,
                Id=subject.PlayerId,NetId=subject.NetId,Name=AdminObservationWire.BoundName(subject.PlayerName),BubbleId=subject.Routing.BubbleId,Epoch=subject.Routing.BubbleEpoch,
                X=p.x,Y=p.y,Z=p.z };
        }

        private static bool ValidObservationVessel(VesselRecord vessel) => vessel!=null && !vessel.IsStored && vessel.VesselId!=Guid.Empty &&
            vessel.BoatIndex!=0 && vessel.BoatIndex!=ushort.MaxValue && vessel.Generation!=0 && IsReasonablePos(vessel.RealPos);

        private AdminObservationEntry MakeObservationVessel(WorldClientSession viewer, VesselRecord vessel)
        {
            if(!ValidObservationVessel(vessel))return null;
            var source=AdminObservationSource.LastKnown;
            uint bubbleEpoch=0;
            if(Clusterer.CurrentBubbles.TryGetValue(vessel.AssignedBubbleId,out var ownerBubble) && ownerBubble.SimulatedBoatIndices.Contains(vessel.BoatIndex))
            { bubbleEpoch=ownerBubble.BubbleEpoch; source=ownerBubble.BubbleId==viewer.Routing.BubbleId && ownerBubble.BubbleEpoch==viewer.Routing.BubbleEpoch?AdminObservationSource.LocalLive:AdminObservationSource.RemoteLive; }
            if(source!=AdminObservationSource.LocalLive && Clusterer.CurrentBubbles.TryGetValue(viewer.Routing.BubbleId,out var viewerBubble) && viewerBubble.BubbleEpoch==viewer.Routing.BubbleEpoch)
            {
                if(viewerBubble.HorizonBoatIndices.Contains(vessel.BoatIndex))source=AdminObservationSource.Horizon;
                else if(viewerBubble.PrewarmBoatIndices.Contains(vessel.BoatIndex))source=AdminObservationSource.Prewarm;
            }
            Vector3 p=vessel.RealPos;
            return new AdminObservationEntry { Kind=AdminObservationKind.Vessel, Source=source, Id=vessel.VesselId,BoatIndex=vessel.BoatIndex,Generation=vessel.Generation,
                BubbleId=vessel.AssignedBubbleId,Epoch=bubbleEpoch,Name=AdminObservationWire.BoundName(string.IsNullOrEmpty(vessel.CustomName)?"Vessel #"+vessel.BoatIndex:vessel.CustomName),X=p.x,Y=p.y,Z=p.z };
        }

        private static AdminObservationEntry MakeObservationBubble(WorldClientSession viewer,ActiveBubble bubble)
        {
            if(bubble==null||bubble.BubbleId==0||bubble.BubbleEpoch==0||!IsReasonablePos(bubble.Centroid))return null;
            Vector3 p=bubble.Centroid;
            return new AdminObservationEntry { Kind=AdminObservationKind.Bubble,Source=bubble.BubbleId==viewer.Routing.BubbleId && bubble.BubbleEpoch==viewer.Routing.BubbleEpoch?AdminObservationSource.LocalLive:AdminObservationSource.RemoteLive,
                BubbleId=bubble.BubbleId,Epoch=bubble.BubbleEpoch,NetId=bubble.LeaderNetId,Count=(ushort)Math.Min(ushort.MaxValue,bubble.MemberNetIds.Count),Name="Bubble #"+bubble.BubbleId,X=p.x,Y=p.y,Z=p.z };
        }
    }
}
