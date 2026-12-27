using System;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private long _adminWeatherHelloTicket=long.MinValue,_adminWeatherQualificationTicket=long.MinValue;
        private bool _adminWeatherQualified;
        private Guid _adminWeatherLastNonce;
        private long _adminWeatherNonceTicket=long.MinValue;
        private WanderingStorm _adminStormObject;
        private Guid _adminStormNonce;
        private uint _adminStormBubble,_adminStormEpoch;
        private long _adminStormDeadline,_adminStormTicket;
        private int _adminStormFrame;
        private Vector3 _adminStormTarget;
        private byte _adminWeatherKind;

        // Only advertise an exact, previously surveyed binary and the native
        // storm path. Presence of read-only weather fields does not qualify a
        // setter, nor does the legacy game-version label qualify a patched DLL.
        private static bool QualifiedNativeStorm()
        {
            var profile=NativeSailwindBuild.ObservedExactProfile;
            if(profile?.AssemblySha256!=SailwindBuildProfile.Assembly107)return false;
            var mods=BepInEx.Bootstrap.Chainloader.PluginInfos;
            return !mods.ContainsKey(BetterStormCompat.Guid) && !mods.ContainsKey(RandomEncountersCompat.Guid) &&
                !mods.ContainsKey(ClimateCompat.Guid);
        }

        private void ResetAdminWeather()
        {
            _adminWeatherHelloTicket=_adminWeatherNonceTicket=_adminWeatherQualificationTicket=long.MinValue;
            _adminWeatherQualified=false;
            _adminWeatherLastNonce=_adminStormNonce=Guid.Empty;
            _adminStormObject=null;
        }

        private void TickAdminWeather()
        {
            if(!SupportsAdminWorkbenchV1 || !HasPublishedWorldSession || !IsConnected)
            {
                _adminStormNonce=Guid.Empty; _adminStormObject=null;
                return;
            }
            if(_adminWeatherQualificationTicket!=JoinTicket)
            {
                _adminWeatherQualificationTicket=JoinTicket;
                _adminWeatherQualified=QualifiedNativeStorm();
            }
            if(_adminWeatherHelloTicket!=JoinTicket && _adminWeatherQualified &&
                SendWorkbenchEnvelope(AdminWeatherWire.Hello()))_adminWeatherHelloTicket=JoinTicket;

            if(_adminStormNonce==Guid.Empty || Time.frameCount==_adminStormFrame)return;
            Guid nonce=_adminStormNonce; _adminStormNonce=Guid.Empty;
            WanderingStorm storm=_adminStormObject; _adminStormObject=null;
            byte result=AdminWeatherWire.Uncertain;
            try
            {
                if(_adminStormTicket==JoinTicket && CurrentStormScope(_adminStormBubble,_adminStormEpoch,_adminStormDeadline) &&
                    (_adminWeatherKind==AdminWeatherWire.StormDirective ?
                        storm!=null && storm.active && (CoordSpace.LocalToReal(storm.transform.position)-_adminStormTarget).sqrMagnitude<=25f :
                        AdminWeatherWire.Finite(global::Wind.currentWind) && (global::Wind.currentWind-_adminStormTarget).sqrMagnitude<=2.25f))
                    result=AdminWeatherWire.Observed;
            }
            catch(Exception) { /* Assignment may already have applied: never report a definite rejection. */ }
            if(_adminStormTicket==JoinTicket)
                SendWorkbenchEnvelope(AdminWeatherWire.Acknowledge(nonce,result));
        }

        private bool CurrentStormScope(uint bubble,uint epoch,long deadline) =>
            _clock!=null && GameState.playing && !GameState.currentlyLoading && CoordSpace.Ready &&
            CoopBehaviour.Instance?.Dedicated==this && SessionGateway.IsGameplayConnected() &&
            CoopBehaviour.Instance?.WorldGameplayPaused!=true &&
            AdminWeatherWire.CanApply(bubble,epoch,deadline,_authority.ActiveBubbleId,_authority.ActiveBubbleEpoch,
                _authority.HasBubbleAssignment && _authority.IsBubbleLeader,_clock.HasSample,_clock.ServerTick);

        private void ReceiveAdminWeatherDirective(WorldAdminEnvelopeMsg packet)
        {
            if(!SupportsAdminWorkbenchV1 || !HasPublishedWorldSession ||
                !AdminWeatherWire.TryDirective(packet.Payload,out Guid nonce,out uint bubble,out uint epoch,out long deadline,out Vector3 target,out byte kind))
                return;
            if(_adminWeatherNonceTicket!=JoinTicket)
            { _adminWeatherNonceTicket=JoinTicket; _adminWeatherLastNonce=Guid.Empty; }
            if(nonce==_adminWeatherLastNonce || _adminStormNonce!=Guid.Empty)return;
            _adminWeatherLastNonce=nonce;
            // An unsupported or obsolete directive never changes the native scene.
            if(_adminWeatherHelloTicket!=JoinTicket || !QualifiedNativeStorm() || !CurrentStormScope(bubble,epoch,deadline))
            { SendWorkbenchEnvelope(AdminWeatherWire.Acknowledge(nonce,AdminWeatherWire.NotApplied)); return; }
            try
            {
                WanderingStorm storm=null;
                bool applied;
                if(kind==AdminWeatherWire.StormDirective)
                    applied=WeatherStormSync.ForceStormAtLocalPosition(CoordSpace.RealToLocal(target),out storm);
                else
                {
                    // Exact 1.0.7 code: ForceNewWind sets initial currentWind and reseeds
                    // native wind/gust targets; UpdateWind resumes without an override.
                    var wind=global::Wind.instance;
                    applied=wind!=null && wind.enabled && Weather.instance!=null && Weather.instance.currentRegion!=null &&
                        FloatingOriginManager.instance!=null && Refs.observerMirror!=null &&
                        AdminWeatherWire.Finite(wind.minimumMagnitude) && AdminWeatherWire.Finite(wind.maximumMagnitude) &&
                        target.x>=wind.minimumMagnitude && target.x<=wind.maximumMagnitude;
                    if(applied)wind.ForceNewWind(target);
                }
                if(!applied)
                { SendWorkbenchEnvelope(AdminWeatherWire.Acknowledge(nonce,AdminWeatherWire.NotApplied)); return; }
                _adminWeatherKind=kind;
                _adminStormNonce=nonce; _adminStormObject=storm; _adminStormTarget=target;
                _adminStormBubble=bubble; _adminStormEpoch=epoch; _adminStormDeadline=deadline;
                _adminStormTicket=JoinTicket; _adminStormFrame=Time.frameCount;
            }
            catch(Exception)
            { SendWorkbenchEnvelope(AdminWeatherWire.Acknowledge(nonce,AdminWeatherWire.Uncertain)); }
        }
    }
}