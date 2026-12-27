using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private void RegisterAdminWeather(AdminWorkbenchRegistry registry)
        {
            registry.AddRead(AdminWeatherWire.Read, ReadAdminWeather);
            registry.AddWrite(AdminWeatherWire.VerifiedStorm, true, PrepareVerifiedStorm, ApplyVerifiedStorm,
                waitForNativeAck: true);
            registry.AddWrite(AdminWeatherWire.WindSeed, true, PrepareWindSeed, ApplyVerifiedStorm,
                waitForNativeAck: true);
        }

        // Exactly the same current playing-leader boundary as the existing relay,
        // with no action required from the operator for an observational query.
        private bool TryWeatherBubble(WorldClientSession s,out ActiveBubble bubble,out WorldClientSession leader)
        {
            bubble=null; leader=null;
            return s!=null && s.Stage==PeerJoinStage.Playing &&
                Clusterer.CurrentBubbles.TryGetValue(s.Routing.BubbleId,out bubble) && bubble!=null &&
                s.Routing.BubbleEpoch==bubble.BubbleEpoch && bubble.MemberNetIds.Contains(s.NetId) &&
                _sessionsByNetId.TryGetValue(bubble.LeaderNetId,out leader) && leader!=null &&
                leader.Stage==PeerJoinStage.Playing && leader.Routing.IsBubbleLeader &&
                leader.Routing.BubbleId==bubble.BubbleId && leader.Routing.BubbleEpoch==bubble.BubbleEpoch &&
                bubble.MemberNetIds.Contains(leader.NetId) &&
                _sessionsById.TryGetValue(leader.SessionId,out var current) && ReferenceEquals(current,leader);
        }

        private static int WeatherAge(long now,long tick) => (int)Math.Min(int.MaxValue,Math.Max(0,now-tick));

        private AdminWorkbenchReply ReadAdminWeather(WorldClientSession s,AdminWorkbenchRequest req)
        {
            if(!NoEnvironmentPayload(req)) return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"No payload expected.");
            var snapshot=new AdminWeatherSnapshot();
            if(TryWeatherBubble(s,out var bubble,out var leader))
            {
                snapshot.Bubble=bubble.BubbleId; snapshot.Epoch=bubble.BubbleEpoch; snapshot.Leader=leader.NetId;
                long now=CurrentLogicMs();
                if(_bubbleWaveStateByBubbleId.TryGetValue(bubble.BubbleId,out var sample) &&
                    sample!=null && sample.ProducerNetId==leader.NetId)
                {
                    if(sample.HasWind && sample.AdminEnvEpoch==bubble.BubbleEpoch && sample.AdminEnvLink==leader.SessionId)
                    {
                        snapshot.EnvironmentAgeMs=WeatherAge(now,sample.LastWindLogicMs);
                        snapshot.Wind=sample.LiveWind;
                        snapshot.HasWaves=sample.AdminHasWaves;
                        snapshot.WavesMagnitude=sample.AdminWavesMagnitude;
                        snapshot.WavesInertia=sample.AdminWavesInertia;
                        snapshot.HasCrest=sample.AdminHasCrest;
                        snapshot.CrestMultiplier=sample.AdminCrestMultiplier;
                    }
                    if(sample.AdminHasStorm && sample.AdminStormEpoch==bubble.BubbleEpoch && sample.AdminStormLink==leader.SessionId)
                    {
                        snapshot.StormAgeMs=WeatherAge(now,sample.AdminStormSampleLogicMs);
                        snapshot.StormCount=sample.AdminStormCount; snapshot.ActiveStorms=sample.AdminActiveStorms;
                        snapshot.StormDistance=sample.AdminStormDistance;
                    }
                }
                // Do not infer native write support from an observed value.
                snapshot.VerifiedStormAvailable=AdminLabFence.IsLab(Database) && !_paused &&
                    QualifiesWeatherLeader(leader) && !_adminStormInFlight.ContainsKey(bubble.BubbleId);
            }
            return new AdminWorkbenchReply(AdminWorkbenchCode.Ok,
                "Last accepted report from your current bubble leader, not a local weather forecast. Sustained wind, wave changes, rain/fog and physics steps are not qualified.",
                AdminWeatherWire.Encode(snapshot));
        }

        // Read-only, bounded sampling on the game's normal storm stream. It must
        // not block or force a gameplay update; a resting stream can become stale.
        private void CaptureAdminWeatherStorm(ActiveBubble bubble,WorldClientSession s,ArraySegment<byte> payload)
        {
            try
            {
                if(payload.Array==null || payload.Count<=0)return;
                var r=new NetDataReader(payload.Array,payload.Offset,payload.Offset+payload.Count);
                var msg=Protocol.ReadBody(MsgType.StormState,r) as StormStateMsg;
                long receiveNow=CurrentLogicMs();
                if(msg==null || !r.EndOfData || msg.Pos==null || msg.Active==null || msg.Pos.Length!=msg.Active.Length ||
                    msg.Pos.Length>255 || !IsFinite(msg.Distance) || !IsFinite(msg.TotemAttraction) ||
                    !NpcBoatRouting.IsRecentCaptureTick(msg.Tick,receiveNow,AdminWeatherWire.FreshMs,CrestCaptureMaxLeadMs))
                    return;
                int active=0;
                for(int i=0;i<msg.Pos.Length;i++)
                {
                    if(!AdminWeatherWire.Reasonable(msg.Pos[i]))return;
                    if(msg.Active[i])active++;
                }
                var state=GetOrCreateLeaderWaveState(bubble);
                if(state.AdminHasStorm && state.AdminStormEpoch==bubble.BubbleEpoch && state.AdminStormLink==s.SessionId &&
                    msg.Tick<=state.AdminStormTick)return;
                state.AdminHasStorm=true; state.AdminStormEpoch=bubble.BubbleEpoch; state.AdminStormLink=s.SessionId;
                // Retain the raw producer tick for ordering, not for the display clock.
                // A tolerated future clock skew must not keep weather looking newly captured.
                state.AdminStormTick=msg.Tick; state.AdminStormSampleLogicMs=Math.Min(receiveNow,msg.Tick);
                state.AdminStormDistance=msg.Distance;
                state.AdminStormCount=(byte)msg.Pos.Length; state.AdminActiveStorms=(byte)active;
            }
            catch(Exception) { /* Observational decode cannot interfere with gameplay relay. */ }
        }

        // One transient in-flight command per bubble. All actual receipts and
        // deduplication are in the existing AWB controller, not a parallel history.
        private sealed class AdminStormDirectivePlan
        {
            internal AdminStormPlan Scope;
            internal WorldClientSession Actor, Leader;
            internal uint ActorSubscription,LeaderSubscription;
            internal ScopedJoinKey ActorJoin,LeaderJoin;
            internal ulong Acl;
            internal Guid Run,Operation,Nonce;
            internal long Until;
            internal string Action;
            internal byte Kind;
            internal Vector3 Target;
        }
        private readonly Dictionary<uint,AdminStormDirectivePlan> _adminStormInFlight =
            new Dictionary<uint,AdminStormDirectivePlan>();

        private const ModFeatures ConflictingWeather = ModFeatures.BetterStorm|ModFeatures.RandomEncounters|ModFeatures.Climate;
        private bool QualifiesWeatherLeader(WorldClientSession leader) => leader!=null &&
            leader.SupportsAdminWorkbenchV1 && leader.AdminWeatherReceiver &&
            (leader.ModFeatures & ConflictingWeather)==0 &&
            ((ModCompat?.GetEffectiveModFeatures() ?? ModFeatures.None) & ConflictingWeather)==0;

        private bool TryVerifiedStormScope(WorldClientSession actor,out AdminStormPlan plan,out WorldClientSession leader)
        {
            plan=null; leader=null;
            if(!CanEditEnvironment || !TryStormScope(actor,out plan) ||
                !TryWeatherBubble(actor,out _,out leader) || !QualifiesWeatherLeader(leader))return false;
            return !RequiresScopedAuthorityV1 ||
                leader.ScopedGrantSent && !leader.ScopedResnapshotSent && VerifyScopedJoinScope(leader);
        }

        private AdminWorkbenchPrepared PrepareVerifiedStorm(WorldClientSession actor,AdminWorkbenchRequest req)
        {
            if(!AdminWeatherWire.TryIntent(req.Payload,false,out var expected,out _))
                return EnvironmentReject(AdminWorkbenchCode.Invalid,"Expected displayed weather scope.");
            return PrepareNativeWeather(actor,AdminWeatherWire.StormDirective,Vector3.zero,expected);
        }

        private AdminWorkbenchPrepared PrepareWindSeed(WorldClientSession actor,AdminWorkbenchRequest req)
        {
            if(!AdminWeatherWire.TryIntent(req.Payload,true,out var expected,out var target))
                return EnvironmentReject(AdminWorkbenchCode.Invalid,"Choose a supported initial wind seed in the displayed scope.");
            return PrepareNativeWeather(actor,AdminWeatherWire.WindDirective,target,expected);
        }

        private AdminWorkbenchPrepared PrepareNativeWeather(WorldClientSession actor,byte kind,Vector3 target,AdminWeatherScope expected)
        {
            if(!WorkbenchLabActive())return EnvironmentReject(AdminWorkbenchCode.Denied,"Requires a fresh private LAB.");
            if(!TryVerifiedStormScope(actor,out var plan,out var leader))
                return EnvironmentReject(AdminWorkbenchCode.Conflict,"Resume the world and use a qualified vanilla 1.0.7 bubble leader.");
            if(!expected.Equals(new AdminWeatherScope(plan.Bubble,plan.Epoch,plan.Leader)))
                return EnvironmentReject(AdminWorkbenchCode.Conflict,"Weather scope changed; refresh the report.");
            if(_adminStormInFlight.ContainsKey(plan.Bubble))
                return EnvironmentReject(AdminWorkbenchCode.Conflict,"A weather request is already in flight in this bubble.");
            bool storm=kind==AdminWeatherWire.StormDirective;
            return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,
                storm ? "Move the nearest existing native storm to your position (bubble #"+plan.Bubble+"). "+
                "This is a one-off native storm request, not a rain preset or a reversible weather override." :
                "Set initial wind toward east (vector "+target.x+") in bubble #"+plan.Bubble+
                ". Native weather will evolve immediately; this does not hold a steady breeze."),
                new AdminStormDirectivePlan { Scope=plan, Kind=kind, Target=storm?plan.Position:target,
                    Action=storm?AdminWeatherWire.VerifiedStorm:AdminWeatherWire.WindSeed,
                    Actor=actor, Leader=leader, ActorSubscription=actor.SubscriptionId,
                    LeaderSubscription=leader.SubscriptionId, ActorJoin=actor.ScopedJoin, LeaderJoin=leader.ScopedJoin,
                    Acl=Identity.WorkbenchAclRevision });
        }

        private bool StillOwnsStormPlan(AdminStormDirectivePlan p,bool checkPosition)
        {
            if(!TryVerifiedStormScope(p.Actor,out var current,out var leader) ||
                !ReferenceEquals(leader,p.Leader) || p.Actor.SubscriptionId!=p.ActorSubscription ||
                p.Leader.SubscriptionId!=p.LeaderSubscription || !p.Actor.ScopedJoin.Equals(p.ActorJoin) ||
                !p.Leader.ScopedJoin.Equals(p.LeaderJoin) || p.Acl!=Identity.WorkbenchAclRevision ||
                ResolveWorkbenchRole(p.Actor)<AdminWorkbenchRole.Operator ||
                current.Bubble!=p.Scope.Bubble || current.Epoch!=p.Scope.Epoch ||
                current.Leader!=p.Scope.Leader || current.LeaderSession!=p.Scope.LeaderSession)
                return false;
            return !checkPosition || (current.Position-p.Scope.Position).sqrMagnitude<=25f;
        }

        private AdminWorkbenchReply ApplyVerifiedStorm(WorldClientSession actor,AdminWorkbenchRequest req,object state)
        {
            if(!(state is AdminStormDirectivePlan p)||req.ActionId!=p.Action||!ReferenceEquals(actor,p.Actor)||!WorkbenchLabActive()||
                !StillOwnsStormPlan(p,p.Kind==AdminWeatherWire.StormDirective)||_adminStormInFlight.ContainsKey(p.Scope.Bubble))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Weather target, leader or LAB grant changed. Refresh.");
            p.Run=req.RunId; p.Operation=req.OperationId; p.Nonce=Guid.NewGuid(); p.Until=ClockMs+AdminWeatherWire.TimeoutMs;
            _adminStormInFlight.Add(p.Scope.Bubble,p);
            _transport.SendToPeer(p.Scope.LeaderSession,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                AdminWeatherWire.Directive(p.Nonce,p.Scope.Bubble,p.Scope.Epoch,
                    CurrentLogicMs()+AdminWeatherWire.TimeoutMs,p.Target,p.Kind));
            return new AdminWorkbenchReply(AdminWorkbenchCode.Pending,"Weather requested; waiting for a later native observation.");
        }

        private bool ConsumeEnvironmentControl(WorldClientSession s,AdminWorkbenchRequest req)
        {
            if(req.RunId!=AdminWeatherWire.Family || req.Phase!=AdminWorkbenchPhase.Query ||
                req.ActionId!=AdminWeatherWire.Peer && req.ActionId!=AdminWeatherWire.Ack)return false;
            if(s==null || s.Stage!=PeerJoinStage.Playing || !_sessionsById.TryGetValue(s.SessionId,out var current) ||
                !ReferenceEquals(current,s) || !_onlineSessionByPlayerId.TryGetValue(s.PlayerId,out var bound) || bound!=s.SessionId ||
                RequiresScopedAuthorityV1 && (!s.ScopedGrantSent || s.ScopedResnapshotSent || !VerifyScopedJoinScope(s)))return true;
            if(req.ActionId==AdminWeatherWire.Peer)
            {
                // A renderer offer, not an operator grant. A normal peer may lead.
                if(req.Payload.Length==0)s.AdminWeatherReceiver=true;
                return true;
            }
            if(!s.AdminWeatherReceiver || !AdminWeatherWire.TryAck(req.Payload,out Guid nonce,out byte result) ||
                !_adminStormInFlight.TryGetValue(s.Routing.BubbleId,out var p) ||
                p.Nonce!=nonce || !ReferenceEquals(p.Leader,s))return true;
            if(ClockMs>=p.Until || !StillOwnsStormPlan(p,false) || !WorkbenchLabActive())
                ResolveAdminStorm(p,AdminWorkbenchCode.Unknown,"Weather effect not confirmed: the operation or authority expired.");
            else if(result==AdminWeatherWire.Observed)
                ResolveAdminStorm(p,AdminWorkbenchCode.Applied,p.Kind==AdminWeatherWire.StormDirective ?
                    "Native active storm was observed at the target by the current leader. Guest rendering is not independently confirmed." :
                    "Initial wind observed near the requested vector by the current leader. Native evolution continues; guest rendering is not independently confirmed.");
            else if(result==AdminWeatherWire.NotApplied)
                ResolveAdminStorm(p,AdminWorkbenchCode.Failed,"The native leader could not apply the request.");
            else
                ResolveAdminStorm(p,AdminWorkbenchCode.Unknown,"Native result could not be observed; inspect the world, do not repeat blindly.");
            return true;
        }

        private void ResolveAdminStorm(AdminStormDirectivePlan p,AdminWorkbenchCode code,string text)
        {
            _adminStormInFlight.Remove(p.Scope.Bubble);
            _adminWorkbench?.TryResolvePending(p.Run,p.Operation,p.Actor,p.Action,ClockMs,
                ResolveWorkbenchRole(p.Actor),WorkbenchLabActive(),Identity.WorkbenchAclRevision,
                new AdminWorkbenchReply(code,text));
        }

        private void TickAdminStormDirectives(long now)
        {
            if(_adminStormInFlight.Count==0)return;
            List<AdminStormDirectivePlan> expired=null;
            foreach(var p in _adminStormInFlight.Values)
                if(now>=p.Until || !StillOwnsStormPlan(p,false))
                    (expired??=new List<AdminStormDirectivePlan>()).Add(p);
            if(expired==null)return;
            foreach(var p in expired)
                ResolveAdminStorm(p,AdminWorkbenchCode.Unknown,"Weather effect not confirmed before timeout or authority change. Inspect the world.");
        }
    }
}